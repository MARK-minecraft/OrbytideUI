using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

public sealed partial class MainWindow : System.Windows.Window
{
    private const string WebHostName = "orbytide.local";
    private readonly string dataRoot;
    private readonly ChatHistoryStore historyStore;
    private readonly ChatSettingsStore settingsStore;
    private readonly ModelCatalog catalog;
    private readonly ProxyStore proxyStore;
    private readonly SingBoxManager singBox;
    private readonly SessionStore sessions;
    private readonly WorkspaceStore workspace;
    private readonly WorkspaceFileService workspaceFiles;
    private readonly IdeServer ide;
    private readonly AnythingManager anything;
    private readonly IngestionService ingestion;
    private readonly List<StoredConversation> conversations = [];
    private readonly List<OllamaChatTurn> turns = [];
    private ChatSettings settings;
    private readonly ToolPermission permissions;
    private readonly Dictionary<string, TaskCompletionSource<ToolDecision>> approvals = new(StringComparer.Ordinal);
    private ProxyConfig proxyConfig;
    private IReadOnlyList<string> installedModels = [];
    private CoreWebView2? coreWebView;
    private CoreWebView2? ideCoreWebView;
    private readonly SemaphoreSlim generationGate = new(1, 1);
    private string lastIdeUrl = string.Empty;
    private string activeMode = "chat";
    private CancellationTokenSource? generationCancellation;
    private string? activeConversationId;
    private string activeConversationTitle = string.Empty;
    private bool localConnected;
    private string? localError;
    private bool historyNoticeSent;

    // W1-4: what each finished request actually did, so a retry cannot repeat side effects.
    private readonly RequestLedger ledger = new();
    // W1-3: filled once at startup, refreshed on demand from the settings page.
    private IReadOnlyList<ProbeResult> probes = [];
    // W1-5: true when the context window is a fallback rather than a real value.
    private bool budgetEstimated;
    // W1-2: a crash report from a previous run, shown once.
    private string? startupCrashLog;

    // Running totals for the conversation currently on screen.
    private long sessionInputTokens;
    private long sessionOutputTokens;
    private long sessionCachedTokens;
    private double sessionCostUsd;

    public MainWindow()
    {
        PrototypeLog.Write("MainWindow ctor: InitializeComponent");
        InitializeComponent();
        PrototypeLog.Write("MainWindow ctor: XAML ready");
        // Resolution (and the fallback migration) lives in DataRoot because the single-instance
        // check needs the same answer before any window exists.
        dataRoot = DataRoot.Resolve();
        FeatureFlags.Load(dataRoot);
        historyStore = new ChatHistoryStore(dataRoot);
        settingsStore = new ChatSettingsStore(dataRoot);
        catalog = new ModelCatalog(dataRoot);
        catalog.LoadCache();
        // Every chat owns a timestamped folder that holds its transcript and its workspace.
        // A restart reopens the newest one instead of dumping everything in a shared root.
        sessions = new SessionStore(dataRoot);
        // Deletions land in sessions/.trash for a week; a restart is the only chance to reap them
        // before the folder grows without bound.
        var reaped = sessions.PurgeTrash(TimeSpan.FromDays(7));
        if (reaped > 0)
        {
            PrototypeLog.Write($"Purged {reaped} expired session(s) from trash.");
        }

        var bootSession = sessions.Ensure("__workspace__", "默认工作区");
        // WorkspaceStore appends "workspace" to whatever root it is given.
        workspace = new WorkspaceStore(bootSession);
        workspaceFiles = new WorkspaceFileService(workspace.Root);
        ide = new IdeServer(dataRoot, workspace.Root);
        ide.StateChanged += () => Post("ide.state", ide.StatusPayload());
        // The engine appends `knowledge/` to everything it owns (RuntimeDir, StorageDir,
        // CollectorHotDir), exactly like DocumentIndex and IngestionJobStore do, so it takes
        // the user data root. Handing it KnowledgeRoot() buried the whole tree one level
        // deeper (knowledge\knowledge\…) and moved the model cache to a folder the resource
        // helper never looks at, so the settings page and the engine disagreed about where
        // the models live. KnowledgeRoot() still runs: it performs the one-time migration of
        // the pre-2026-11 anythingllm/ layout.
        _ = KnowledgeRoot(dataRoot);
        anything = new AnythingManager(
            dataRoot,
            FindAnythingServiceRoot());
        // Import jobs outlive the window: they are written next to the other user data and
        // read back on the next launch, so a job interrupted by a restart is visible as such.
        ingestion = new IngestionService(anything.Client, SendIngestionJobsChanged);
        proxyStore = new ProxyStore(dataRoot);
        proxyConfig = proxyStore.Load();
        // A previous hard kill could have left the user's system proxy pointing at a dead port.
        // Only touch the system setting when the extension can actually restore it.
        if (ProxyExtensions.Available)
        {
            SystemProxy.HealStale();
        }
        singBox = new SingBoxManager(dataRoot, AppContext.BaseDirectory);
        singBox.Sample += sample => Post("net.stats", new
        {
            up = sample.UpPerSecond,
            down = sample.DownPerSecond,
            upTotal = sample.UpTotal,
            downTotal = sample.DownTotal,
            connections = sample.Connections
        });
        singBox.Notice += (level, message) => Post("net.notice", new { level, message });
        singBox.StateChanged += () => Post("proxy.state.changed", ProxyStatusPayload());
        try
        {
            settings = settingsStore.Load();
            PrototypeLog.Write(
                $"Settings loaded: {settings.Connections.Count} providers, " +
                $"selected={settings.GetSelectedConnection()?.Name ?? "(none)"}, " +
                $"model={settings.SelectedModelId}");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Loading DPAPI-protected chat settings failed: {exception}");
            settings = ChatSettingsStore.CreateDefaultSettings();
        }

        // Writes and terminal commands pass through the user's approval before they run. Reads
        // never ask: a prompt on every list_dir trains people to click through blindly.
        permissions = new ToolPermission(settings, () =>
        {
            var error = settingsStore.TrySave(settings);
            if (error is not null)
            {
                PrototypeLog.Write($"Saving the tool approval failed: {error}");
            }
        });
        workspaceFiles.Authorize = AuthorizeToolAsync;

        // A crash report from the previous run is surfaced once, then acknowledged.
        startupCrashLog = CrashReporter.Unseen();
        CrashReporter.Context = DescribeRuntimeState;
        probes = Diagnostics.Run(dataRoot, workspace.Root);
        PrototypeLog.Write($"Startup probes: {probes.Count(item => item.Writable)}/{probes.Count} writable");

        AssistantWebView.Loaded += MainWindow_Loaded;
        Closed += (_, _) =>
        {
            DenyPendingApprovals();
            generationCancellation?.Cancel();
            singBox.Dispose();
            ide.Dispose();
            anything.Dispose();
            if (ProxyExtensions.Available)
            {
                SystemProxy.Restore();
            }
            historyStore.Dispose();
        };
    }

    /// <summary>
    /// A second launch hands over an "activate" line on the named pipe. Arriving here means the
    /// user double-clicked the icon and expects the window in front of them, not behind a
    /// full-screen app and not on a monitor that is no longer connected.
    /// </summary>
    public void ActivateFromOtherInstance()
    {
        try
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Show();
            EnsureOnScreen();
            Activate();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(hwnd);
                if (!IsActive)
                {
                    // SetForegroundWindow is refused while the user is typing in another
                    // window; a momentary topmost flip is the documented way around it.
                    Topmost = true;
                    Topmost = false;
                    Activate();
                }
            }

            PrototypeLog.Write("Window activated by a second launch");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Activation from a second launch failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Keeps the window on a monitor that still exists. A remembered position on a
    /// disconnected display opens the window off-screen, which looks exactly like a crash.
    /// </summary>
    public void EnsureOnScreen()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && MonitorFromWindow(hwnd, MonitorDefaultToNull) != IntPtr.Zero)
            {
                return;
            }

            var area = SystemParameters.WorkArea;
            var width = ActualWidth > 0 ? ActualWidth : Width;
            var height = ActualHeight > 0 ? ActualHeight : Height;
            Left = area.Left + Math.Max(0, (area.Width - width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - height) / 2);
            PrototypeLog.Write("Window re-centred on the primary work area");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Placing the window failed: {exception.Message}");
        }
    }

    /// <summary>Reports a handled UI exception without ending the session.</summary>
    public void NotifyInternalError(string? logPath)
    {
        Post("app.error", new
        {
            message = "界面出现异常，已写入崩溃日志；可以继续使用。若反复出现，请把日志目录发给我。",
            path = logPath ?? string.Empty
        });
    }

    private void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Opening {path} failed: {exception.Message}");
            Post("app.error", new { message = $"打开目录失败：{exception.Message}", path = string.Empty });
        }
    }

    private IReadOnlyList<ProbeResult> RefreshProbes()
    {
        probes = Diagnostics.Run(dataRoot, workspace.Root);
        return probes;
    }

    /// <summary>Licence texts ship beside the exe, not inside the data root: they belong to the build.</summary>
    private static string LicensesDirectory => Path.Combine(AppContext.BaseDirectory, "licenses");

    private void OpenLicenses()
    {
        // OpenFolder would silently create an empty directory, which would look like the build
        // shipped no licences at all. Say so instead.
        if (!Directory.Exists(LicensesDirectory))
        {
            Post("app.error", new { message = "这个构建没有附带 licenses 目录。", path = string.Empty });
            return;
        }

        OpenFolder(LicensesDirectory);
    }

    /// <summary>Context window for the selected model, plus whether it is only a guess.</summary>
    private object ContextPayload()
    {
        var model = settings.GetSelectedModel();
        var max = TokenBudget.ContextFor(model?.MaxInputTokens ?? 0, out var estimated);
        return new { maxInputTokens = max, budgetEstimated = estimated };
    }

    /// <summary>Extra lines for a crash report: what the app was doing when it died.</summary>
    private string DescribeRuntimeState()
    {
        var active = conversations.FirstOrDefault(item => item.Id == activeConversationId);
        return string.Join(Environment.NewLine,
            $"session      : {activeConversationId ?? "(none)"}",
            $"title        : {activeConversationTitle}",
            $"mode         : {activeMode}",
            $"turns        : {turns.Count}",
            $"workspace    : {workspace.Root}",
            $"ide running  : {ide.IsRunning}",
            $"knowledge up : {anything.IsRunning}",
            $"providers    : {settings.Connections.Count}",
            $"model        : {settings.SelectedModelId}",
            $"budget est.  : {budgetEstimated}",
            $"probes       : {string.Join(", ", probes.Select(item => $"{item.Label}={(item.Writable ? "ok" : "fail")}"))}");
    }

    /// <summary>
    /// Knowledge base data lives next to the chat sessions so one folder holds everything
    /// worth migrating. The pre-2026-11 layout kept it in <c>anythingllm/</c>; move it once.
    /// </summary>
    private static string KnowledgeRoot(string dataRoot)
    {
        var knowledge = Path.Combine(dataRoot, "knowledge");
        var legacy = Path.Combine(dataRoot, "anythingllm");
        try
        {
            if (Directory.Exists(legacy) && !Directory.Exists(knowledge))
            {
                Directory.CreateDirectory(knowledge);
                foreach (var file in Directory.EnumerateFiles(legacy))
                {
                    var target = Path.Combine(knowledge, Path.GetFileName(file));
                    if (!File.Exists(target)) File.Copy(file, target, overwrite: false);
                }
                PrototypeLog.Write("Moved AnythingLLM data into knowledge/");
            }
            Directory.CreateDirectory(knowledge);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Preparing the knowledge folder failed: {exception.Message}");
        }
        return knowledge;
    }

    /// <summary>Locates the bundled AnythingLLM repository next to the source tree.</summary>
    /// <summary>
    /// Locates the knowledge engine. The repository carries it at services/anythingllm and a
    /// published build puts the same folder beside the exe. The old anything-llm-master
    /// checkout is only a development fallback, never a requirement.
    /// </summary>
    private static string FindAnythingServiceRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        var bundled = Path.Combine(baseDir, "services", "anythingllm");
        if (File.Exists(Path.Combine(bundled, "server", "package.json"))) return bundled;

        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "services", "anythingllm");
            if (File.Exists(Path.Combine(candidate, "server", "package.json"))) return candidate;
        }
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var reference = Path.Combine(dir.FullName, "anything-llm-master");
            if (File.Exists(Path.Combine(reference, "server", "package.json"))) return reference;
        }
        return bundled;
    }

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

            // A collapsed WebView2 may not have a HWND yet, so make it visible briefly while
            // the core is created. The chat view sits above it and hides this during startup.
            IdeWebView.Visibility = Visibility.Visible;
            await IdeWebView.EnsureCoreWebView2Async(webViewEnvironment);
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
            IdeWebView.Visibility = Visibility.Collapsed;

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

    private const string SearchModePrompt = "\n\n## SEARCH MODE (highest priority)\n" +
        "If you do not know where the code is, SEARCH FIRST — never blindly call read_file. " +
        "Use list_dir to map the tree and grep_search (regex) to locate symbols, strings and files. " +
        "Search repeatedly with refined patterns until you have evidence; do not guess paths. " +
        "Prefer several cheap searches over one huge read. Cite file:line for every claim. " +
        "If a search returns nothing, change the pattern or directory instead of repeating it.";

    /// <summary>Exports the current conversation through the native Windows Save dialog.</summary>
    private async Task ExportConversationAsync()
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出对话",
                Filter = "Markdown (*.md)|*.md",
                FileName = $"OrbytideUI-{DateTime.Now:yyyyMMdd-HHmm}.md",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dialog.ShowDialog() != true) return;
            await File.WriteAllTextAsync(dialog.FileName, BuildMarkdownExport(), new UTF8Encoding(false));
            Send("conversation.exported", new { path = dialog.FileName, message = "对话已导出为 Markdown" });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Exporting conversation failed: {exception}");
            Send("error", new { message = $"导出失败：{exception.Message}" });
        }
    }

    private string BuildMarkdownExport()
    {
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(string.IsNullOrWhiteSpace(activeConversationTitle)
            ? "OrbytideUI 对话" : activeConversationTitle);
        builder.AppendLine();
        builder.Append("> 导出时间：").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
               .Append(" · 模型：").Append(settings.SelectedModelId)
               .Append(" · 服务商：").AppendLine(settings.GetSelectedConnection().Name);
        builder.AppendLine("---").AppendLine();
        foreach (var turn in turns)
        {
            builder.AppendLine(turn.Role switch
            {
                "user" => "## 你",
                "assistant" => "## OrbytideUI",
                _ => "## 系统"
            });
            builder.AppendLine();
            builder.AppendLine(AgentTools.StripToolBlocks(turn.Content));
            builder.AppendLine();
        }
        return builder.ToString();
    }

    private void EnsureSelection()
    {
        var connection = settings.FindConnection(settings.SelectedConnectionId) ?? settings.Connections.FirstOrDefault();
        if (connection is null)
        {
            return;
        }

        settings.SelectedConnectionId = connection.Id;
        if (connection.Models.All(model => !string.Equals(model.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase)))
        {
            settings.SelectedModelId = connection.Models.FirstOrDefault()?.Id ?? string.Empty;
        }

        if (string.IsNullOrEmpty(settings.SelectedModelId))
        {
            settings.SelectedModelId = connection.Models.FirstOrDefault()?.Id ?? string.Empty;
        }
    }

    /// <summary>Sends a bridge message, marshalling to the UI thread when called from a worker.</summary>
    private void Post(string type, object payload)
    {
        if (Dispatcher.CheckAccess())
        {
            Send(type, payload);
            return;
        }

        Dispatcher.Invoke(() => Send(type, payload));
    }

    private bool Send(string type, object payload)
    {
        if (coreWebView is null)
        {
            return false;
        }

        try
        {
            coreWebView.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, payload }));
            return true;
        }
        catch (COMException exception)
        {
            PrototypeLog.Write($"WebView2 message channel is unavailable: {exception.Message}");
            coreWebView = null;
            generationCancellation?.Cancel();
            return false;
        }
    }

    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static string GetString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static bool GetBool(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind is JsonValueKind.True or JsonValueKind.False
        && property.GetBoolean();

    private static int GetInt32(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var value)
            ? value
            : 0;

    /// <summary>
    /// Reads an optional integer. A missing or non-numeric value yields null, which the
    /// knowledge code reads as "the caller did not ask for a specific page".
    /// </summary>
    private static int? GetInt(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(propertyName, out var property)) return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value)) return value;
        if (property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out var parsed)) return parsed;
        return null;
    }

    /// <summary>
    /// Reads a list of strings. Both a JSON array and a single string are accepted, so the
    /// page may send one workspace slug or several.
    /// </summary>
    private static List<string> GetStringList(JsonElement element, string propertyName)
    {
        var values = new List<string>();
        if (element.ValueKind != JsonValueKind.Object) return values;
        if (!element.TryGetProperty(propertyName, out var property)) return values;

        if (property.ValueKind == JsonValueKind.String)
        {
            var single = property.GetString();
            if (!string.IsNullOrWhiteSpace(single)) values.Add(single!);
            return values;
        }

        if (property.ValueKind != JsonValueKind.Array) return values;
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var value = item.GetString();
            if (!string.IsNullOrWhiteSpace(value)) values.Add(value!);
        }
        return values;
    }

    private static long GetInt64(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt64(out var value)
            ? value
            : 0;

    private static string NormalizeMode(string mode) => mode switch
    {
        "agent" => "agent",
        "search" => "search",
        _ => "chat"
    };

    private static IReadOnlyList<string> GetStringArray(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Array
            ? property.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .Where(value => value.Length > 0)
                .ToArray()
            : Array.Empty<string>();

    private const int MonitorDefaultToNull = 0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);

    private sealed class ProviderPayload
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Vendor { get; set; }
        public string? ApiType { get; set; }
        public string? BaseUrl { get; set; }
        public string? ApiKey { get; set; }
        public List<ModelPayload>? Models { get; set; }
    }

    private sealed class ModelPayload
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Url { get; set; }
        public bool ToolCalling { get; set; }
        public bool Vision { get; set; }
        public int MaxInputTokens { get; set; }
        public int MaxOutputTokens { get; set; }
        public double InputPricePerMTok { get; set; }
        public double OutputPricePerMTok { get; set; }
        public double CacheReadPricePerMTok { get; set; }
        public double CacheWritePricePerMTok { get; set; }
    }
}
