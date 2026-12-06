using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// The two WebView2 hosts: which profile they share, what they are allowed to navigate to, and
/// the order the chat page, the IDE and the background services come up in.
/// </summary>
public sealed partial class MainWindow
{
    private const string WebHostName = "orbytide.local";

    private async void MainWindow_Loaded(object sender, RoutedEventArgs args)
    {
        PrototypeLog.Write("MainWindow_Loaded entered");
        try
        {
            // WebView2 profile lives NEXT TO THIS EXE, never in the shared AppData folder.
            // A hung predecessor can hold the old profile's lock; renaming the exe and
            // moving to a fresh folder then gives this instance a clean, unlocked profile.
            // Both WebView2 hosts share it, so cookies / IDE login stay stable on restart.
            var webViewData = Environment.GetEnvironmentVariable("ORBYTIDE_WEBVIEW_PROFILE")
                              ?? Path.Combine(AppContext.BaseDirectory, "webview2-profile");
            Directory.CreateDirectory(webViewData);
            PrototypeLog.Write($"Creating WebView2 env at {webViewData}");
            var webViewEnvironment = await CoreWebView2Environment.CreateAsync(
                null, webViewData, new CoreWebView2EnvironmentOptions());
            PrototypeLog.Write("WebView2 env created");

            PrototypeLog.Write("Ensuring assistant core...");
            await AssistantWebView.EnsureCoreWebView2Async(webViewEnvironment);
            PrototypeLog.Write("Assistant core ready");
            coreWebView = AssistantWebView.CoreWebView2;
            coreWebView.Settings.IsStatusBarEnabled = false;
            coreWebView.Settings.AreDefaultContextMenusEnabled = false;
            coreWebView.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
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
            // Attachment previews are served straight from the workspace folder.
            coreWebView.SetVirtualHostNameToFolderMapping(
                WorkspaceStore.PreviewHost,
                workspace.Root,
                CoreWebView2HostResourceAccessKind.DenyCors);
            coreWebView.Navigate($"https://{WebHostName}/index.html");
            PrototypeLog.Write("WebView2 host initialized");

            // 代码工作区是第二个 WebView2。它的初始化曾经排在这一行之前：只要它慢一步或者
            // 卡住，聊天页就永远不导航——窗口在、输入框不出现、连关窗口都要等很久。
            // 现在聊天先上线，工作区在后台自己准备，失败也只影响工作区。
            _ = WarmIdeHostAsync(webViewEnvironment);
            _ = StartProxyOnLaunchAsync();
            _ = WarmIdeAsync();
            SendAnythingState();
            _ = StartAnythingAsync();
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Initializing WebView2 failed: {exception}");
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
}
