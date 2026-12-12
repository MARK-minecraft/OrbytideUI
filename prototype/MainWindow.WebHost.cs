using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// The two WebView2 hosts: which profile they share, what they are allowed to navigate to, and
/// the order the chat page, the IDE and the background services come up in.
/// </summary>
public sealed partial class MainWindow
{
    private const string WebHostName = "orbytide.local";

    /// <summary>这一轮是否已降到兼容渲染（关沙箱/GPU）。只降一次，避免来回重建。</summary>
    private bool renderCompat;
    private bool renderRebuilt;
    private bool pageNavigated;
    private bool servicesStarted;

    private async void MainWindow_Loaded(object sender, RoutedEventArgs args)
    {
        PrototypeLog.Write("MainWindow_Loaded entered");
        // --shot-dir= 的调试启动：置顶放大窗口，等自检通过后把画面写成 PNG（见 MainWindow.Shot.cs）。
        ConfigureShots();
        // 刚启动的窗口很容易被浏览器或别的应用压在底下：用户点开 exe 看不到自己开的东西。
        // Topmost 短暂置顶再取消，是把窗口拉到最前又不永远压住别人的标准做法。
        try
        {
            Activate();
            Topmost = true;
            Topmost = false;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Could not raise the window: {exception.Message}");
        }
        try
        {
            await StartAssistantHostAsync(compat: false);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Initializing WebView2 failed: {exception}");
            ShowBootFailure($"界面没能启动：{exception.Message}");
        }
    }

    /// <summary>
    /// 把聊天页放上屏幕。<paramref name="compat"/> 决定浏览器参数与 profile 目录：
    /// 有些机器上 Chromium 的渲染进程一启动就崩（RenderProcessExited），页面永远到不了
    /// 屏幕，用户看到的只是一块背景色。这时换一个独立 profile、关掉沙箱与 GPU 再试一次。
    /// </summary>
    private async Task StartAssistantHostAsync(bool compat)
    {
        renderCompat = compat;
        pageNavigated = false;
        var profileName = compat ? "webview2-profile-compat" : "webview2-profile";
        var webViewData = Environment.GetEnvironmentVariable("ORBYTIDE_WEBVIEW_PROFILE")
                          ?? Path.Combine(AppContext.BaseDirectory, profileName);
        Directory.CreateDirectory(webViewData);
        PrototypeLog.Write($"Creating WebView2 env at {webViewData} compat={compat}");
        var options = new CoreWebView2EnvironmentOptions();
        if (compat)
        {
            options.AdditionalBrowserArguments = "--no-sandbox --disable-gpu";
        }

        var webViewEnvironment = await CoreWebView2Environment.CreateAsync(null, webViewData, options);
        PrototypeLog.Write("WebView2 env created");

        PrototypeLog.Write("Ensuring assistant core...");
        await AssistantWebView.EnsureCoreWebView2Async(webViewEnvironment);
        PrototypeLog.Write("Assistant core ready");
        coreWebView = AssistantWebView.CoreWebView2;
        coreWebView.Settings.IsStatusBarEnabled = false;
        coreWebView.Settings.AreDefaultContextMenusEnabled = false;
        coreWebView.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
        coreWebView.Settings.AreDefaultScriptDialogsEnabled = false;
        coreWebView.WebMessageReceived += CoreWebView_WebMessageReceived;
        coreWebView.NavigationStarting += (_, navigationArgs) =>
        {
            if (!IsAllowedUri(navigationArgs.Uri))
            {
                navigationArgs.Cancel = true;
            }
        };

        var webDirectory = Path.Combine(AppContext.BaseDirectory, "web");
        if (!Directory.Exists(webDirectory))
        {
            throw new DirectoryNotFoundException($"The local Web UI directory was not published: {webDirectory}");
        }

        coreWebView.SetVirtualHostNameToFolderMapping(
            WebHostName,
            webDirectory,
            CoreWebView2HostResourceAccessKind.DenyCors);
        coreWebView.SetVirtualHostNameToFolderMapping(
            WorkspaceStore.PreviewHost,
            workspace.Root,
            CoreWebView2HostResourceAccessKind.DenyCors);

        // 页面出错时，宿主这边只能看到一个空隙——所以既要把页面自己的话记进日志，
        // 也要在页面真的空白时把原因写成一句人话，而不是留一块黑。
        _ = RegisterPageErrorCollectorAsync(coreWebView);
        coreWebView.ProcessFailed += OnAssistantProcessFailed;
        coreWebView.NavigationCompleted += async (_, completed) =>
        {
            PrototypeLog.Write($"Navigation completed success={completed.IsSuccess} status={completed.WebErrorStatus}");
            if (!completed.IsSuccess)
            {
                // 首轮崩溃引起的 ConnectionAborted 由 OnAssistantProcessFailed 接管（它已经在
                // 帮人话了）。只有兼容重试也失败时，这里才写自己的原因。
                if (renderCompat)
                {
                    ShowBootFailure($"界面没能加载：{completed.WebErrorStatus}");
                }
                return;
            }

            pageNavigated = true;
            await Task.Delay(1200);
            try
            {
                var report = await coreWebView.ExecuteScriptAsync(
                    "JSON.stringify({state:(document.getElementById('app')||{}).dataset&&document.getElementById('app').dataset.state,"
                    + "text:((document.body&&document.body.innerText)||'').length,"
                    + "kids:document.body?document.body.children.length:-1,"
                    + "bg:getComputedStyle(document.body).backgroundColor,"
                    + "errs:window.__errs||[]})");
                PrototypeLog.Write($"Page self-check: {report}");
                // ExecuteScriptAsync 给的是"JSON 字符串的 JSON 字符串"，要解两次才看得见字段。
                var inner = report is null ? string.Empty : JsonSerializer.Deserialize<string>(report) ?? string.Empty;
                if (inner.Contains("\"text\":0") || inner.Length < 40)
                {
                    ShowBootFailure("界面加载完成，但页面是空的。");
                }
                else
                {
                    HideBootVeil();
                    _ = CaptureShotsAsync();
                }
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Page self-check failed: {exception.Message}");
                ShowBootFailure($"界面自检失败：{exception.Message}");
            }
        };

        coreWebView.Navigate($"https://{WebHostName}/index.html");
        PrototypeLog.Write("WebView2 host initialized");

        if (servicesStarted) return;
        servicesStarted = true;

        // 代码工作区是第二个 WebView2。它的初始化曾经排在这一行之前：只要它慢一步或者
        // 卡住，聊天页就永远不导航——窗口在、输入框不出现、连关窗口都要等很久。
        // 兼容渲染下先不起它：同一台机器上再开一个渲染进程，多半是再崩一次。
        if (!compat)
        {
            _ = WarmIdeHostAsync(webViewEnvironment);
        }
        _ = StartProxyOnLaunchAsync();
        _ = WarmIdeAsync();
        SendAnythingState();
        _ = StartAnythingAsync();
    }

    /// <summary>
    /// 渲染进程崩了，页面就永远到不了屏幕。首轮崩溃时降级重试一次：换 profile、
    /// 关沙箱与 GPU。这不是"优化"，是让界面在受限机器上还能被看见。
    /// </summary>
    private void OnAssistantProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs failed)
    {
        PrototypeLog.Write($"WebView2 process failed: {failed.ProcessFailedKind} {failed.Reason}");
        if (!string.Equals(failed.ProcessFailedKind.ToString(), "RenderProcessExited", StringComparison.Ordinal))
        {
            return;
        }

        if (pageNavigated || renderRebuilt) return;
        renderRebuilt = true;
        Dispatcher.Invoke(async () =>
        {
            BootVeil.Visibility = Visibility.Visible;
            BootVeilTitle.Text = "界面进程崩了，正在切换兼容渲染…";
            BootVeilNote.Text = "这台机器上 Chromium 的渲染进程起不来；已换独立 profile 并关闭沙箱与 GPU，重试一次。";
            await Task.Delay(250);
            await RebuildAssistantHostAsync();
        });
    }

    /// <summary>
    /// WebView2 控件一旦创建了 core 就不能换环境参数，所以兼容重试要换一个控件实例；
    /// 旧的 profile 目录还锁在旧环境手里，因此兼容模式走自己的目录（见 StartAssistantHostAsync）。
    /// </summary>
    private async Task RebuildAssistantHostAsync()
    {
        try
        {
            coreWebView = null;
            if (AssistantWebView.Parent is Grid host)
            {
                host.Children.Remove(AssistantWebView);
                var fresh = new Microsoft.Web.WebView2.Wpf.WebView2();
                // 第 0 层是代码工作区，最后一层是兜底遮罩；新的聊天页放回中间。
                host.Children.Insert(1, fresh);
                AssistantWebView = fresh;
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Rebuilding the chat host failed: {exception.Message}");
            ShowBootFailure($"兼容渲染也没能重建：{exception.Message}");
            return;
        }

        try
        {
            await StartAssistantHostAsync(compat: true);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Compatibility host failed: {exception}");
            ShowBootFailure($"兼容渲染仍然失败：{exception.Message}");
        }
    }

    /// <summary>
    /// Creates the second WebView2 after the chat page is already on screen. A collapsed
    /// WebView2 may not have a HWND yet, so it is made visible for the duration and hidden
    /// again in <c>finally</c> — a failed warm-up must not leave an empty white pane on top.
    /// </summary>
    private async Task WarmIdeHostAsync(CoreWebView2Environment environment)
    {
        try
        {
            PrototypeLog.Write("Warming the code-workspace WebView2");
            IdeWebView.Visibility = Visibility.Visible;
            _ = HideIdePaneIfItNeverStartsAsync();
            await IdeWebView.EnsureCoreWebView2Async(environment);
            ideCoreWebView = IdeWebView.CoreWebView2;
            ideCoreWebView.Settings.IsStatusBarEnabled = false;
            ideCoreWebView.Settings.AreDefaultContextMenusEnabled = false;
            ideCoreWebView.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
            ideCoreWebView.WebMessageReceived += IdeWebView_WebMessageReceived;
            ideCoreWebView.NavigationStarting += (_, navigationArgs) =>
            {
                if (!IsAllowedUri(navigationArgs.Uri))
                {
                    navigationArgs.Cancel = true;
                }
            };
            // The floating ball only belongs to the IDE document. The chat document keeps
            // running underneath and never receives (or needs) the injected overlay.
            await ideCoreWebView.AddScriptToExecuteOnDocumentCreatedAsync(IdeOverlay.Script);
            PrototypeLog.Write("Code-workspace WebView2 ready");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Code-workspace WebView2 failed to start: {exception.Message}");
            try
            {
                Post("ide.state", new { running = false, installing = false, message = "代码工作区未能启动，聊天与知识库不受影响。" });
            }
            catch (Exception)
            {
                // The page may not be loaded yet; the log line above is the durable record.
            }
        }
        finally
        {
            IdeWebView.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// A WebView2 that never finishes creating its core would leave the IDE pane sitting visible
    /// on top of the chat. Twenty seconds is far longer than a healthy start and short enough
    /// that nobody stares at a white rectangle.
    /// </summary>
    private async Task HideIdePaneIfItNeverStartsAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (ideCoreWebView is not null) return;
        PrototypeLog.Write("Code-workspace WebView2 did not start within 20s; hiding its pane");
        IdeWebView.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Only the packaged UI, the workspace file host and the loopback IDE are reachable.
    /// Leaving the IDE port open is what makes the "code workspace" view possible.
    /// </summary>
    private bool IsAllowedUri(string uri)
    {
        if (uri.StartsWith($"https://{WebHostName}/", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith($"https://{WorkspaceStore.PreviewHost}/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
               && parsed.Host is "localhost" or "127.0.0.1"
               && parsed.Port >= IdeServer.DefaultPort
               && parsed.Port < IdeServer.DefaultPort + 12;
    }

    /// <summary>
    /// 页面自己的报错收集器：注入失败只意味着少一条记录，绝不能挡住导航，
    /// 所以这里不等待、不抛。
    /// </summary>
    private static async Task RegisterPageErrorCollectorAsync(CoreWebView2 view)
    {
        try
        {
            await view.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.__errs=[];"
                + "window.addEventListener('error',function(e){window.__errs.push(String(e.message)+' @ '+String(e.filename||'').split('/').pop()+':'+e.lineno);});"
                + "window.addEventListener('unhandledrejection',function(e){window.__errs.push('rej: '+String((e.reason&&e.reason.message)||e.reason));});");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Page error collector not installed: {exception.Message}");
        }
    }

    /// <summary>
    /// 内容没出来时，窗口不能只是一块背景色。这一层盖在 WebView2 上面，
    /// 只有在页面确实有内容之后才被撤掉——所以它出现就意味着这里该写原因。
    /// </summary>
    private void ShowBootFailure(string reason)
    {
        PrototypeLog.Write($"Boot veil kept: {reason}");
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => ShowBootFailure(reason));
            return;
        }

        BootVeil.Visibility = Visibility.Visible;
        BootVeilTitle.Text = "界面没有起来";
        BootVeilNote.Text = reason;
        BootVeilHint.Text = "日志：app-data\\logs\\launch-*.log";
    }

    private void HideBootVeil()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(HideBootVeil);
            return;
        }

        PrototypeLog.Write("Boot veil lifted: the page has content");
        BootVeil.Visibility = Visibility.Collapsed;
    }
}
