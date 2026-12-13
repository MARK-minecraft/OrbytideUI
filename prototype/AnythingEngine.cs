using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Owns the two AnythingLLM child processes (server + collector) and their lifecycle.
///
/// This is the authoritative runtime for the knowledge engine. <see cref="AnythingManager"/>
/// is a thin compatibility layer over it so the existing bridge and probes keep working.
///
/// Hard invariants, matching work order 03:
/// - both children bind 127.0.0.1 only and run under a kill-on-close job object;
/// - secrets (JWT_SECRET, SIG_KEY, SIG_SALT, API key) are generated at first run, protected
///   with the profile key or DPAPI CurrentUser, passed only through the child environment or a
///   controlled bootstrap stdout, and never logged or sent over IPC;
/// - STORAGE_DIR points at the user data directory, so the install dir stays clean;
/// - startup is single-flight with a bounded retry, explicit cancellation and a timeout;
/// - shutdown tries a controlled stop first, then kills the whole process tree.
/// </summary>
internal sealed class AnythingEngine : IDisposable
{
    private const int HealthTimeoutSeconds = 2;
    private const int MaxStartAttempts = 3;
    private const string DataKeyAad = "OrbytideUI/anythingllm/api-key/v1";

    private readonly string dataRoot;
    private readonly string serviceRoot;
    private readonly string serverRoot;
    private readonly string collectorRoot;
    private readonly byte[]? profileKey;
    private readonly object gate = new();

    private readonly ProcessJob serverJob;
    private readonly ProcessJob collectorJob;
    private readonly ProcessJob bootstrapJob;

    private Process? serverProcess;
    private Process? collectorProcess;
    private Process? bootstrapProcess;

    private int serverPort;
    private int collectorPort;
    private string apiKey = string.Empty;
    private bool apiKeyLoaded;

    private AnythingStatus status;
    private int attempts;
    private bool disposed;

    // Single-flight startup guard.
    private Task<AnythingStatus>? startInFlight;
    private CancellationTokenSource? startCts;

    private string ServerLogPath => Path.Combine(LogDirectory, "anything-server.log");
    private string CollectorLogPath => Path.Combine(LogDirectory, "anything-collector.log");

    public AnythingEngine(string dataRoot, string serviceRoot, byte[]? profileKey = null)
    {
        this.dataRoot = dataRoot;
        this.serviceRoot = serviceRoot;
        this.profileKey = profileKey;
        serverRoot = Path.Combine(serviceRoot, "server");
        collectorRoot = Path.Combine(serviceRoot, "collector");

        EnsureDirectoryTree();

        serverJob = ChildProcesses.Create();
        collectorJob = ChildProcesses.Create();
        bootstrapJob = ChildProcesses.Create();

        status = AnythingStatus.Initial(LogDirectory);
    }

    /// <summary>
    /// Where the native embedder downloads its model from when it is not cached yet.
    ///
    /// The upstream default is the Hugging Face hub, which is unreachable on some networks.
    /// The host can point the download at a mirror that serves the same
    /// <c>/{model}/resolve/{revision}/</c> layout; the model itself always lands in the user
    /// data root, so it is only downloaded once. Empty means "use the upstream default".
    ///
    /// Until the embedding settings page owns this value the host honours
    /// <c>ORBYTIDE_EMBEDDING_MODEL_HOST</c>, so an installation behind a blocked hub is not
    /// silently unable to embed. It is an explicit escape hatch, not a hidden default: the
    /// engine only forwards it when the variable is actually set.
    /// </summary>
    public string EmbeddingModelHost { get; set; } =
        Environment.GetEnvironmentVariable("ORBYTIDE_EMBEDDING_MODEL_HOST") ?? string.Empty;

    // ---- public surface -----------------------------------------------------

    public AnythingStatus Status
    {
        get { lock (gate) return status; }
    }

    public string ApiKey
    {
        get
        {
            lock (gate)
            {
                if (!apiKeyLoaded)
                {
                    apiKey = LoadKey();
                    apiKeyLoaded = true;
                }
                return apiKey;
            }
        }
    }

    public string ServerBaseUrl => $"http://127.0.0.1:{serverPort}/api/v1";
    public string CollectorBaseUrl => $"http://127.0.0.1:{collectorPort}";

    public string LogDirectory
    {
        get
        {
            var dir = Path.Combine(dataRoot, "logs");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    /// <summary>Data directories created on first use; install dir is never written.</summary>
    public string RuntimeDir => Path.Combine(dataRoot, "knowledge", "runtime");

    /// <summary>
    /// The storage root the upstream server is told about.
    ///
    /// The upstream resolves several locations relative to STORAGE_DIR with
    /// <c>path.resolve</c>, which is a pure string operation and does not follow the
    /// junction. The collector, for one, watches a folder the server writes to as
    /// <c>resolve(STORAGE_DIR, "../../collector/hotdir")</c>; those two only agree when
    /// STORAGE_DIR keeps the upstream shape of two levels below the tree the collector
    /// lives in. This path sits two levels below the collector's hotdir, so the server and
    /// the collector meet in the user data root and the install tree is never written to.
    /// </summary>
    public string StorageDir => Path.Combine(dataRoot, "knowledge", "anythingllm", "storage");

    public string DocumentsDir => Path.Combine(StorageDir, "documents");
    public string VectorCacheDir => Path.Combine(dataRoot, "knowledge", "vector-cache");
    public string CollectorHotDir => Path.Combine(dataRoot, "knowledge", "collector", "hotdir");
    /// <summary>
    /// Where the native embedder keeps its ONNX weights. This is the shared resource root, not
    /// the engine's storage folder: the model is downloaded once, is the largest file the app
    /// owns, and a test run must be able to reuse it (patch P-010 teaches the embedder to read
    /// <c>EMBEDDING_MODEL_DIR</c>, because upstream hard-codes <c>STORAGE_DIR/models</c>).
    /// </summary>
    public string ModelsDir => ResourceRoot.Models(dataRoot);

    /// <summary>
    /// Where the Prisma database lives. The upstream schema used a path relative to the
    /// install tree (<c>file:../storage/anythingllm.db</c>), which a desktop build may not
    /// be able to write to. The vendored schema now reads the location from DATABASE_URL and
    /// the host hands it an absolute path inside the user data root.
    ///
    /// The format matters: Prisma wants <c>file:</c> followed by the absolute path with
    /// forward slashes and no authority component. <c>file:///C:/…</c> and backslashes are
    /// rejected by the 5.3.1 CLI on Windows.
    /// </summary>
    public string DatabaseUrl
    {
        get
        {
            var path = Path.Combine(StorageDir, "anythingllm.db").Replace('\\', '/');
            return "file:" + path;
        }
    }

    // ---- directory + secret bootstrap --------------------------------------

    private void EnsureDirectoryTree()
    {
        // A model downloaded by an older build sits under the engine's storage tree. Move it
        // into the shared root once, before the engine is told where to look.
        ResourceRoot.Adopt(Path.Combine(StorageDir, "models"), ModelsDir, "the embedding model");
        foreach (var dir in new[]
        {
            RuntimeDir, StorageDir, DocumentsDir, VectorCacheDir, CollectorHotDir, ModelsDir, LogDirectory
        })
        {
            try { Directory.CreateDirectory(dir); } catch { /* reported at use time */ }
        }
    }

    /// <summary>
    /// Everything the upstream writes now lives under the user data root, so the install tree
    /// is only ever read. Two things made that possible:
    ///
    /// - the upstream schema reads the database location from <c>DATABASE_URL</c>, which the
    ///   host points at an absolute path inside the data root (patch P-007);
    /// - everything else already followed <c>STORAGE_DIR</c>, which points at the same root.
    ///
    /// An earlier design used a directory junction at <c>server/storage</c> instead. It worked,
    /// but it wrote to the install tree, needed the ability to create links there, and left a
    /// link that had to be replaced whenever the data root moved — and replacing a junction is
    /// exactly the operation Windows refuses when the old target is gone.
    /// </summary>
    private void EnsureInstallTreeIsUntouched()
    {
        var installStorage = Path.Combine(serverRoot, "storage");
        try
        {
            if (!Directory.Exists(installStorage)) return;

            // Never delete a link: the target may be the user's real data, and .NET's
            // recursive delete is not something to point at a reparse point.
            var attributes = File.GetAttributes(installStorage);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return;

            // A leftover from a run before patch P-007, or from an upstream run that ignored
            // STORAGE_DIR. It is untracked build output, so removing it is safe.
            PrototypeLog.Write("Removing the leftover install-tree storage directory.");
            Directory.Delete(installStorage, recursive: true);
        }
        catch (Exception exception)
        {
            // Not fatal: the upstream no longer reads from that path. It is logged so a stale
            // directory is visible instead of silently lingering.
            PrototypeLog.Write($"Cleaning the install-tree storage directory failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Guarantees the engine can start: verifies Node and the bundled tree, then runs a one-shot
    /// bootstrap that migrates Prisma and hands back a fresh internal API key over its stdout.
    /// The key is protected before it ever touches a log or a file in plaintext.
    /// </summary>
    public async Task<AnythingStatus> EnsureInitialisedAsync(CancellationToken cancellationToken)
    {
        lock (gate) SetStatus(AnythingState.Initializing, "正在准备知识引擎…");

        var node = FindNode();
        if (node is null)
        {
            // 这一行必须落在启动日志里：知识库"用不了"最常见的原因就是它，
            // 而页面上的状态消息关掉窗口就没了，日志才是事后能查的证据。
            PrototypeLog.Write("Node runtime missing. " + NodeMissingMessage());
            lock (gate) SetStatus(AnythingState.Unavailable, NodeMissingMessage());
            return Status;
        }
        PrototypeLog.Write($"Node runtime: {node}");

        if (!Directory.Exists(Path.Combine(serverRoot, "node_modules")) ||
            !File.Exists(Path.Combine(serverRoot, "package.json")))
        {
            PrototypeLog.Write($"Knowledge engine tree incomplete: {serverRoot}");
            lock (gate) SetStatus(AnythingState.Unavailable, "知识引擎依赖未安装（server/node_modules 缺失）");
            return Status;
        }

        lock (gate) SetStatus(AnythingState.Migrating, "正在迁移数据库…");

        try
        {
            EnsureInstallTreeIsUntouched();
            var key = await RunBootstrapAsync(node, cancellationToken);
            if (string.IsNullOrWhiteSpace(key))
            {
                lock (gate) SetStatus(AnythingState.Failed, "知识引擎初始化未返回 API Key");
                return Status;
            }
            SetApiKey(key);
        }
        catch (OperationCanceledException)
        {
            lock (gate) SetStatus(AnythingState.Unavailable, "知识引擎初始化已取消");
            return Status;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"AnythingLLM bootstrap failed: {exception.Message}");
            lock (gate) SetStatus(AnythingState.Failed, $"知识引擎初始化失败：{exception.Message}");
            return Status;
        }

        return Status;
    }

    /// <summary>
    /// Runs <c>node prisma/seed-bootstrap.mjs</c> style one-shot: applies migrations idempotently
    /// and emits <c>{"apiKey":"…"}</c> as the single last stdout line. The key is created inside
    /// Prisma so it already exists server-side; the host just records it.
    /// </summary>
    private async Task<string?> RunBootstrapAsync(string node, CancellationToken cancellationToken)
    {
        var script = Path.Combine(serverRoot, "prisma", "seed-bootstrap.mjs");
        if (!File.Exists(script))
        {
            // Fallback to migrate deploy + seed without key creation; the key path still works
            // because the host generates one and writes it into the DB on next boot.
            script = Path.Combine(serverRoot, "prisma", "seed.js");
        }

        var psi = BaseProcessInfo(node, serverRoot);
        psi.ArgumentList.Add(script);
        ApplyCommonEnvironment(psi);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(3));

        var captured = new StringBuilder();
        var child = Process.Start(psi) ?? throw new InvalidOperationException("无法启动初始化进程");
        lock (gate) bootstrapProcess = child;
        if (bootstrapJob.IsValid) bootstrapJob.Assign(child);

        try
        {
            var outputTask = child.StandardOutput.ReadToEndAsync(cts.Token);
            var errorTask = child.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(outputTask, errorTask);
            var stdout = await outputTask;
            var stderr = await errorTask;

            if (child.ExitCode != 0)
            {
                throw new InvalidOperationException($"bootstrap exited {child.ExitCode}: {LastLine(stderr)}");
            }

            // The key is the last non-empty line; parse only if it looks like our JSON envelope.
            foreach (var line in stdout.Split('\n').Select(l => l.TrimEnd()).Reverse())
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!line.TrimStart().StartsWith('{')) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line.Trim());
                    if (doc.RootElement.TryGetProperty("apiKey", out var key) &&
                        key.ValueKind == JsonValueKind.String)
                    {
                        return key.GetString();
                    }
                }
                catch (JsonException) { }
                break; // only the envelope line is JSON; don't scan the whole tail
            }

            return null;
        }
        finally
        {
            lock (gate) bootstrapProcess = null;
            child.Dispose();
        }
    }

    // ---- startup ------------------------------------------------------------

    /// <summary>Single-flight start with bounded retry. Returns the latest status.</summary>
    public Task<AnythingStatus> StartAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (startInFlight is not null)
            {
                return startInFlight;
            }
            startCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startInFlight = StartCoreAsync(startCts.Token);
            return startInFlight;
        }
    }

    private async Task<AnythingStatus> StartCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Initialisation is idempotent; after the first success it is a cheap no-op.
            var init = await EnsureInitialisedAsync(cancellationToken);
            if (init.State is AnythingState.Failed or AnythingState.Unavailable)
            {
                return init;
            }

            for (attempts = 0; attempts < MaxStartAttempts; attempts++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (gate)
                {
                    status = status with { State = AnythingState.Starting, Message = $"正在启动知识引擎（第 {attempts + 1} 次）…", Attempts = attempts + 1 };
                }

                var started = TryStartChildren(cancellationToken);
                if (started.ok)
                {
                    var healthy = await WaitForHealthAsync(cancellationToken);
                    if (healthy is not null)
                    {
                        lock (gate)
                        {
                            var state = healthy.Value.server && healthy.Value.collector
                                ? AnythingState.Ready
                                : AnythingState.Degraded;
                            status = status with
                            {
                                State = state,
                                Message = state == AnythingState.Ready ? "知识引擎就绪" : "知识引擎降级：文档处理不可用",
                                ServerHealthy = healthy.Value.server,
                                CollectorHealthy = healthy.Value.collector
                            };
                        }
                        return Status;
                    }
                }

                StopChildren();
                // Bounded exponential backoff before retrying.
                var delay = TimeSpan.FromMilliseconds(250 * (1 << attempts));
                await Task.Delay(delay, cancellationToken);
            }

            lock (gate) SetStatus(AnythingState.Failed, "知识引擎多次启动失败，请查看日志后重试");
            return Status;
        }
        catch (OperationCanceledException)
        {
            StopChildren();
            lock (gate) SetStatus(AnythingState.Unavailable, "知识引擎启动已取消");
            return Status;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"AnythingLLM start failed: {exception.Message}");
            StopChildren();
            lock (gate) SetStatus(AnythingState.Failed, $"知识引擎启动失败：{exception.Message}");
            return Status;
        }
        finally
        {
            lock (gate) { startInFlight = null; startCts?.Dispose(); startCts = null; }
        }
    }

    private (bool ok, string? message) TryStartChildren(CancellationToken cancellationToken)
    {
        var node = FindNode();
        if (node is null) return (false, NodeMissingMessage());

        serverPort = FindFreePort();
        collectorPort = FindFreePort();
        PrototypeLog.Write($"AnythingLLM starting: server={serverPort} collector={collectorPort}");

        // Start collector first: the server probes it on boot.
        var collector = StartCollector(node, cancellationToken);
        if (collector is null) return (false, "collector 启动失败");
        PrototypeLog.Write($"AnythingLLM collector started pid={collector.Id}");

        var server = StartServer(node, cancellationToken);
        if (server is null)
        {
            try { collector.Kill(entireProcessTree: true); } catch { }
            return (false, "server 启动失败");
        }
        PrototypeLog.Write($"AnythingLLM server started pid={server.Id}");

        lock (gate)
        {
            serverProcess = server;
            collectorProcess = collector;
        }
        return (true, null);
    }

    private Process? StartServer(string node, CancellationToken cancellationToken)
    {
        var psi = BaseProcessInfo(node, serverRoot);
        psi.ArgumentList.Add(Path.Combine(serverRoot, "index.js"));
        ApplyCommonEnvironment(psi);
        psi.Environment["SERVER_PORT"] = serverPort.ToString();
        psi.Environment["COLLECTOR_PORT"] = collectorPort.ToString();

        return StartTracked(psi, serverJob, ServerLogPath, "server", cancellationToken);
    }

    private Process? StartCollector(string node, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(collectorRoot, "index.js"))) return null;

        var psi = BaseProcessInfo(node, collectorRoot);
        psi.ArgumentList.Add(Path.Combine(collectorRoot, "index.js"));
        ApplyCommonEnvironment(psi);
        psi.Environment["COLLECTOR_PORT"] = collectorPort.ToString();
        // The collector watches this folder; the server writes uploads to
        // resolve(STORAGE_DIR, "../../collector/hotdir"), which is the same path because
        // StorageDir sits two levels below it. Neither writes into the install tree.
        psi.Environment["COLLECTOR_HOTDIR"] = CollectorHotDir;

        return StartTracked(psi, collectorJob, CollectorLogPath, "collector", cancellationToken);
    }

    private Process? StartTracked(
        ProcessStartInfo psi, ProcessJob job, string logPath, string name, CancellationToken cancellationToken)
    {
        try
        {
            var child = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {name}");
            if (job.IsValid) job.Assign(child);
            _ = DrainAsync(child, logPath, name);
            return child;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Starting AnythingLLM {name} failed: {exception.Message}");
            return null;
        }
    }

    private ProcessStartInfo BaseProcessInfo(string node, string workingDirectory) => new(node)
    {
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };

    private void ApplyCommonEnvironment(ProcessStartInfo psi)
    {
        // The child is an independent Node process; it must not inherit host tooling that
        // would change its behaviour or crash it (a sandbox shim via NODE_OPTIONS, extra CA
        // bundles, or proxy variables are all host concerns, not the engine's). Remove them
        // outright: an empty value can still be parsed by node.
        foreach (var name in new[] { "NODE_OPTIONS", "NODE_EXTRA_CA_CERTS", "NODE_ENV_EXTRA", "ELECTRON_RUN_AS_NODE", "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "ALL_PROXY", "all_proxy" })
        {
            psi.Environment.Remove(name);
        }

        // Secrets travel only via this controlled environment; never via command line.
        var key = ApiKey;
        if (!string.IsNullOrEmpty(key)) psi.Environment["ANYTHING_API_KEY_BOOTSTRAP"] = key;

        psi.Environment["NODE_ENV"] = "production";
        psi.Environment["HEADLESS"] = "true";
        psi.Environment["DISABLE_TELEMETRY"] = "true";
        psi.Environment["DISABLE_SWAGGER_DOCS"] = "true";
        psi.Environment["SERVER_HOST"] = "127.0.0.1";
        psi.Environment["COLLECTOR_HOST"] = "127.0.0.1";
        psi.Environment["VECTOR_DB"] = "lancedb";
        psi.Environment["STORAGE_DIR"] = StorageDir;
        // Patch P-010: upstream resolves the embedding cache as STORAGE_DIR/models, which would
        // bury the weights inside the engine's private storage tree. The host owns that folder
        // so the model survives an engine reset and can be shared with automated runs.
        psi.Environment["EMBEDDING_MODEL_DIR"] = ModelsDir;
        // The vendored schema reads the database location from DATABASE_URL (patch P-007).
        // Without it the CLI and the client would fall back to the install-tree path.
        psi.Environment["DATABASE_URL"] = DatabaseUrl;
        // Patch P-008 lets the native embedder use a mirror when the Hugging Face hub is
        // unreachable. An empty value leaves the upstream default in place.
        if (!string.IsNullOrWhiteSpace(EmbeddingModelHost))
        {
            psi.Environment["EMBEDDING_MODEL_HOST"] = EmbeddingModelHost;
        }
        // 07: whatever the user picked in the embedding block becomes engine env — provider,
        // model, base path and the key that belongs to that provider. The registry writes
        // nothing when the config is still the default, because upstream then needs no extra
        // variables at all. Keys travel only through this dictionary, never argv or logs.
        new EmbeddingRegistry(dataRoot).ApplyToEnvironment(psi.Environment);
        psi.Environment["JWT_SECRET"] = EnsureSecret("jwt", 64);
        psi.Environment["SIG_KEY"] = EnsureSecret("sigkey", 32);
        psi.Environment["SIG_SALT"] = EnsureSecret("sigsalt", 32);
    }

    /// <summary>Secrets live beside the API key, protected the same way; they are never logged.</summary>
    private string EnsureSecret(string name, int bytes)
    {
        var path = Path.Combine(RuntimeDir, $"secret-{name}.bin");
        try
        {
            if (File.Exists(path))
            {
                var ciphertext = File.ReadAllBytes(path);
                if (ciphertext.Length > 0)
                {
                    // The stored blob is DPAPI-protected; decrypt it back to the plaintext hex
                    // secret. A previous build mistakenly returned the raw encrypted bytes here,
                    // which broke JWT/SIG handshakes on the second run.
                    return Encoding.UTF8.GetString(
                        ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser));
                }
            }
        }
        catch { /* corrupt or foreign-user blob: regenerate below */ }

        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes));
        try
        {
            Directory.CreateDirectory(RuntimeDir);
            File.WriteAllBytes(path, ProtectedData.Protect(
                Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Protecting secret {name} failed: {exception.Message}");
        }
        return secret;
    }

    // ---- health -------------------------------------------------------------

    private async Task<(bool server, bool collector)?> WaitForHealthAsync(CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler { UseProxy = false, Proxy = null };
        using var localClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(HealthTimeoutSeconds) };

        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var server = await PingAsync(localClient, $"http://127.0.0.1:{serverPort}/api/ping", cancellationToken);
            var collector = collectorPort > 0
                ? await PingAsync(localClient, $"http://127.0.0.1:{collectorPort}/accepts", cancellationToken)
                : false;

            if (server && collector) { PrototypeLog.Write("AnythingLLM health: server+collector up"); return (true, true); }
            if (server && DateTime.UtcNow > deadline.AddSeconds(-10)) { PrototypeLog.Write("AnythingLLM health: server up, collector down"); return (true, false); }

            await Task.Delay(500, cancellationToken);
        }
        PrototypeLog.Write($"AnythingLLM health timed out: server={PingAsync(localClient, $"http://127.0.0.1:{serverPort}/api/ping", CancellationToken.None).Result}");
        return null;
    }

    private static async Task<bool> PingAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(url, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    // ---- stop / dispose -----------------------------------------------------

    /// <summary>Controlled stop: graceful signal where supported, then kill the whole tree.</summary>
    public void Stop()
    {
        lock (gate) SetStatus(AnythingState.Stopping, "正在停止知识引擎…");
        StopChildren();
        lock (gate) SetStatus(AnythingState.Unavailable, "知识引擎已停止");
    }

    private void StopChildren()
    {
        Process? server;
        Process? collector;
        lock (gate)
        {
            server = serverProcess;
            collector = collectorProcess;
            serverProcess = null;
            collectorProcess = null;
        }

        foreach (var child in new[] { server, collector })
        {
            if (child is null) continue;
            try
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(2000);
                }
            }
            catch { /* best effort */ }
            child.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        startCts?.Cancel();
        StopChildren();
        client?.Dispose();
        client = null;
        serverJob.Dispose();
        collectorJob.Dispose();
        bootstrapJob.Dispose();
        lock (gate)
        {
            CryptographicOperations.ZeroMemory(Encoding.UTF8.GetBytes(apiKey));
            apiKey = string.Empty;
        }
    }

    // ---- helpers ------------------------------------------------------------

    private void SetStatus(AnythingState state, string message)
    {
        status = status with { State = state, Message = message, UpdatedAt = DateTimeOffset.Now };
    }

    private static string LastLine(string text)
    {
        var lines = text.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        return lines.Length == 0 ? "(empty)" : lines[^1].Trim();
    }

    private static int FindFreePort()
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
        catch (SocketException)
        {
            return 3001;
        }
    }

    private string? FindNode()
    {
        var candidates = NodeCandidates().ToList();
        foreach (var root in candidates)
        {
            if (!string.IsNullOrWhiteSpace(root) && File.Exists(root)) return root;
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "node.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed PATH */ }
        }
        // 失败必须留下痕迹：事后查"知识库为什么用不了"只有这一个证据源。
        // 只记查找位置，不记 PATH 全文——PATH 里常有用户名等隐私。
        PrototypeLog.Write(
            "Node not found. Checked: " + string.Join("; ", candidates) + "; then PATH ("
            + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Length + " entries)");
        return null;
    }

    /// <summary>Where <see cref="FindNode"/> looks, in order, before it gives up on PATH.</summary>
    private IEnumerable<string> NodeCandidates()
    {
        yield return Path.Combine(serviceRoot, "node.exe");
        yield return Path.Combine(AppContext.BaseDirectory, "node.exe");
        // Per-user installs (the installer's "only for me" option) never touch Program Files.
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "nodejs", "node.exe");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "nodejs", "node.exe");
    }

    /// <summary>
    /// "找不到 Node.js" is not something a user can act on. A published build ships node.exe
    /// next to the exe (publish-stage.ps1 / launch-fresh.ps1 put it there), so the honest
    /// message names the exact place the bundled copy belongs.
    /// </summary>
    private string NodeMissingMessage()
        => $"找不到 Node.js。安装包应自带 node.exe（应在 {Path.Combine(AppContext.BaseDirectory, "node.exe")}）；"
         + "把它放回该位置，或安装 Node.js LTS 后重试。";

    /// <summary>Streams child output into a per-component log, redacting secrets on the way.</summary>
    private async Task DrainAsync(Process child, string logPath, string name)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await using var writer = new StreamWriter(logPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteLineAsync($"--- {DateTimeOffset.Now:O} {name} pid={child.Id} ---");

            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            await Task.WhenAll(output, error);

            await writer.WriteLineAsync(Redact(await output));
            await writer.WriteLineAsync(Redact(await error));
        }
        catch { /* best effort */ }
    }

    /// <summary>Strips anything that looks like a bearer token, API key or the SIG secrets.</summary>
    private static string Redact(string text)
    {
        var redacted = System.Text.RegularExpressions.Regex.Replace(text,
            @"(Authorization\s*:\s*Bearer\s+)\S+", "$1[redacted]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        redacted = System.Text.RegularExpressions.Regex.Replace(redacted,
            @"(apiKey[""']?\s*[:=]\s*[""']?)[^""'\s,;]+", "$1[redacted]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return redacted;
    }

    // ---- API key protection -------------------------------------------------

    private string KeyStorePath => Path.Combine(RuntimeDir, "anything-key.json");

    private void SetApiKey(string value)
    {
        var plaintext = Encoding.UTF8.GetBytes(value ?? string.Empty);
        var dataKey = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(dataKey, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(DataKeyAad));
            var payload = new
            {
                nonce = Convert.ToBase64String(nonce),
                tag = Convert.ToBase64String(tag),
                ciphertext = Convert.ToBase64String(ciphertext),
                dataKey = ProtectDataKey(dataKey)
            };
            Directory.CreateDirectory(RuntimeDir);
            File.WriteAllText(KeyStorePath, JsonSerializer.Serialize(payload));
            lock (gate) { apiKey = value ?? string.Empty; apiKeyLoaded = true; }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    private string LoadKey()
    {
        if (!File.Exists(KeyStorePath)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(KeyStorePath));
            var root = doc.RootElement;
            var nonce = Convert.FromBase64String(root.GetProperty("nonce").GetString()!);
            var tag = Convert.FromBase64String(root.GetProperty("tag").GetString()!);
            var ciphertext = Convert.FromBase64String(root.GetProperty("ciphertext").GetString()!);
            var dataKey = UnprotectDataKey(root.GetProperty("dataKey").GetString()!);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(dataKey, 16);
                aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(DataKeyAad));
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Loading AnythingLLM API key failed: {exception.Message}");
            return string.Empty;
        }
    }

    private string ProtectDataKey(byte[] key)
    {
        if (profileKey is not null)
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[key.Length];
            var tag = new byte[16];
            try
            {
                using var aes = new AesGcm(profileKey, 16);
                aes.Encrypt(nonce, key, ciphertext, tag,
                    Encoding.UTF8.GetBytes("OrbytideUI/profile-settings/data-key/v1"));
                return Convert.ToBase64String([.. nonce, .. tag, .. ciphertext]);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(nonce);
                CryptographicOperations.ZeroMemory(ciphertext);
                CryptographicOperations.ZeroMemory(tag);
            }
        }
        return Convert.ToBase64String(ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
    }

    private byte[] UnprotectDataKey(string value)
    {
        if (profileKey is not null)
        {
            var bytes = Convert.FromBase64String(value);
            var nonce = bytes[..12];
            var tag = bytes[12..28];
            var ciphertext = bytes[28..];
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(profileKey, 16);
                aes.Decrypt(nonce, ciphertext, tag, plaintext,
                    Encoding.UTF8.GetBytes("OrbytideUI/profile-settings/data-key/v1"));
                return plaintext;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(plaintext);
                throw;
            }
        }
        return ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
    }

    // ---- API helpers --------------------------------------------------------

    private AnythingClient? client;

    /// <summary>
    /// The single typed client for the running engine. It shares one <see cref="HttpClient"/> for
    /// the engine's lifetime (never one per call) and reads the API key lazily, so it stays
    /// correct across a key rotation. Created on first use, after the server is up.
    /// </summary>
    public AnythingClient Client
    {
        get
        {
            // Live URL, not a snapshot: this property is first touched before the engine has a
            // port (the ingestion service takes it at construction), and a snapshot froze that
            // first access at http://127.0.0.1:0 for the rest of the session.
            client ??= new AnythingClient(() => ServerBaseUrl, () => ApiKey);
            return client;
        }
    }
}
