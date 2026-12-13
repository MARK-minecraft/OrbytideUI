using Microsoft.Web.WebView2.Core;

namespace NativeAssistantPrototype;

/// <summary>
/// The window's composition root: fields, construction order, and the teardown that runs when
/// it closes. Everything else lives in a file named after what it does — the WebView2 host,
/// the shell behaviour, the IPC channel, the data paths, and the export.
/// </summary>
public sealed partial class MainWindow : System.Windows.Window
{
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
            // 一把解不开的密钥和一把没填的密钥，在界面上长得一模一样，但修法完全不同。
            // 只记有无，不记内容：这一行是排查「发送没反应」的第一手证据。
            foreach (var connection in settings.Connections)
            {
                PrototypeLog.Write(
                    $"  provider {connection.Name} ({connection.Vendor}) " +
                    $"key={(string.IsNullOrWhiteSpace(connection.ApiKey) ? "absent" : "present")} " +
                    $"base={connection.BaseUrl}");
            }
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
        ConfigureAnythingProbe();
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
}
