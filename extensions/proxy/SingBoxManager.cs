using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

internal sealed record NetSample(long UpPerSecond, long DownPerSecond, long UpTotal, long DownTotal, int Connections);

internal sealed class SingBoxStatus
{
    public bool Installed { get; set; }
    public bool Running { get; set; }
    public int Pid { get; set; }
    public int Restarts { get; set; }
    public int MixedPort { get; set; }
    public int ClashPort { get; set; }
    public string Version { get; set; } = string.Empty;
    public string BinaryPath { get; set; } = string.Empty;
    public string Mode { get; set; } = "rule";
    public string SelectedTag { get; set; } = string.Empty;
    public string LastError { get; set; } = string.Empty;
    public long UpTotal { get; set; }
    public long DownTotal { get; set; }
}

/// <summary>
/// Runs the bundled sing-box core as a *separate* process (never linked, never re-implemented),
/// keeps it alive with a watchdog and exposes the Clash API for traffic stats and node switching.
/// </summary>
internal sealed class SingBoxManager : IDisposable
{
    private const int MaxRestartsPerMinute = 5;
    private const string SelectorTag = "proxy";

    private readonly string dataRoot;
    private readonly string appBase;
    private readonly string runDirectory;
    private readonly string configPath;
    private readonly string logPath;
    private readonly string binaryPath;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private readonly ConcurrentQueue<string> stderr = new();
    private readonly SemaphoreSlim gate = new(1, 1);

    private Process? process;
    private ProcessJob? job;
    private System.Threading.Timer? watchdog;
    private CancellationTokenSource? statsCancellation;
    private ProxyConfig? activeConfig;
    private Dictionary<string, string> tagByNodeId = new(StringComparer.OrdinalIgnoreCase);
    private string clashSecret = string.Empty;
    private int clashPort;
    private bool intentionalStop;
    private bool disposed;
    private long lastUpTotal;
    private long lastDownTotal;
    private DateTime lastSampleAt = DateTime.MinValue;
    private int statsFailures;
    private readonly Queue<DateTime> restartTimeline = new();
    private Task? pendingRestart;

    public SingBoxManager(string dataRoot, string appBase)
    {
        this.dataRoot = dataRoot;
        this.appBase = appBase;
        runDirectory = Path.Combine(dataRoot, "singbox");
        Directory.CreateDirectory(runDirectory);
        configPath = Path.Combine(runDirectory, "config.json");
        logPath = Path.Combine(runDirectory, "sing-box.log");
        binaryPath = ResolveBinary();
        // 即使主程序崩溃/被强杀，job 句柄关闭时内核也会被系统一并结束，不会留下孤儿进程。
        job = ChildProcesses.Create();
        Status = new SingBoxStatus
        {
            Installed = File.Exists(binaryPath),
            BinaryPath = binaryPath,
            MixedPort = 7890
        };
    }

    public SingBoxStatus Status { get; }

    public event Action<NetSample>? Sample;
    public event Action<string, string>? Notice;
    public event Action? StateChanged;

    public ProxyConfig? ActiveConfig => activeConfig;

    public bool IsRunning => process is { HasExited: false };

    private string ResolveBinary()
    {
        var candidates = new[]
        {
            Path.Combine(appBase, "singbox", "sing-box.exe"),
            Path.Combine(appBase, "sing-box.exe"),
            Path.Combine(runDirectory, "sing-box.exe")
        };

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public async Task<bool> StartAsync(ProxyConfig config)
    {
        await gate.WaitAsync();
        try
        {
            return await StartCoreAsync(config);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> StartCoreAsync(ProxyConfig config)
    {
        await StopCoreAsync(markIntentional: true);
        intentionalStop = false;
        Status.LastError = string.Empty;

        if (!File.Exists(binaryPath))
        {
            Status.Installed = false;
            Status.LastError = $"未找到 sing-box 内核：{binaryPath}";
            Notice?.Invoke("error", "未找到 sing-box 内核，请把 sing-box.exe 放到程序目录的 singbox 文件夹。");
            StateChanged?.Invoke();
            return false;
        }

        Status.Installed = true;
        activeConfig = config.Clone();

        if (config.Nodes.Count == 0)
        {
            Status.LastError = "还没有添加节点";
            Notice?.Invoke("warn", "代理已开启，但还没有节点。请先在设置 → 代理里导入订阅或添加节点。");
        }

        if (!IsPortFree(config.MixedPort))
        {
            Status.LastError = $"端口 {config.MixedPort} 已被占用";
            Notice?.Invoke("error", $"端口 {config.MixedPort} 已被其它程序占用，请换一个端口。");
            StateChanged?.Invoke();
            return false;
        }

        clashPort = FindFreePort(19090);
        clashSecret = Guid.NewGuid().ToString("N");
        Status.ClashPort = clashPort;
        Status.MixedPort = config.MixedPort;
        Status.Mode = config.Mode;

        var (json, tags) = SingBoxConfigBuilder.Build(config, logPath, clashPort, clashSecret);
        tagByNodeId = tags;
        await File.WriteAllTextAsync(configPath, json, new UTF8Encoding(false));

        Status.Version = await ReadVersionAsync();

        var (started, exitCode) = await LaunchAsync();
        if (!started)
        {
            Status.LastError = exitCode is null
                ? "启动失败：" + LastLogLine()
                : $"sing-box 启动后立即退出（代码 {exitCode}）：{LastLogLine()}";
            Notice?.Invoke("error", Status.LastError);
            StateChanged?.Invoke();
            return false;
        }

        Status.Running = true;
        Status.Pid = process?.Id ?? 0;
        Status.SelectedTag = DefaultSelectedTag(config);
        SyncProxyEndpoint();
        StartWatchdog();
        StartStatsLoop();
        Notice?.Invoke("info", "代理已启动");
        StateChanged?.Invoke();
        return true;
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            await StopCoreAsync(markIntentional: true);
            Notice?.Invoke("info", "代理已停止");
            StateChanged?.Invoke();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> RestartAsync()
    {
        await gate.WaitAsync();
        try
        {
            var config = activeConfig;
            if (config is null)
            {
                return false;
            }

            Status.Restarts = 0;
            restartTimeline.Clear();
            return await StartCoreAsync(config);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task StopCoreAsync(bool markIntentional)
    {
        if (markIntentional)
        {
            intentionalStop = true;
        }

        watchdog?.Dispose();
        watchdog = null;

        statsCancellation?.Cancel();
        statsCancellation?.Dispose();
        statsCancellation = null;

        var local = process;
        process = null;
        Status.Running = false;
        Status.Pid = 0;
        SyncProxyEndpoint();

        if (local is null)
        {
            return;
        }

        try
        {
            if (!local.HasExited)
            {
                local.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await local.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Stopping sing-box failed: {exception}");
        }
        finally
        {
            local.Dispose();
        }
    }

    private async Task<(bool Started, int? ExitCode)> LaunchAsync()
    {
        try
        {
            var info = new ProcessStartInfo(binaryPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = runDirectory
            };
            info.ArgumentList.Add("run");
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(configPath);
            info.ArgumentList.Add("--disable-color");

            var started = new Process { StartInfo = info };
            started.OutputDataReceived += (_, args) => Capture(args.Data);
            started.ErrorDataReceived += (_, args) => Capture(args.Data);
            started.Start();
            started.BeginOutputReadLine();
            started.BeginErrorReadLine();
            job?.Assign(started);
            process = started;

            // Give the core a moment: either the Clash API answers or the process dies.
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(150);
                if (started.HasExited)
                {
                    var code = started.ExitCode;
                    started.Dispose();
                    process = null;
                    return (false, code);
                }

                if (await PingClashApiAsync())
                {
                    return (true, null);
                }
            }

            // Still alive but the API is not answering yet; treat as started and let the
            // watchdog decide. Some platforms need a few extra seconds for the listener.
            return (!started.HasExited, null);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Launching sing-box failed: {exception}");
            Status.LastError = exception.Message;
            return (false, null);
        }
    }

    private async Task<bool> PingClashApiAsync()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{clashPort}/version");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {clashSecret}");
            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> ReadVersionAsync()
    {
        try
        {
            var info = new ProcessStartInfo(binaryPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add("version");
            using var probe = Process.Start(info);
            if (probe is null)
            {
                return string.Empty;
            }

            var text = await probe.StandardOutput.ReadToEndAsync();
            await probe.WaitForExitAsync();
            var line = text.Split('\n').FirstOrDefault(item => item.Contains("version", StringComparison.OrdinalIgnoreCase));
            return (line ?? string.Empty).Trim().Replace("sing-box version", string.Empty).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void Capture(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        stderr.Enqueue(line.Trim());
        while (stderr.Count > 200)
        {
            stderr.TryDequeue(out _);
        }
    }

    private string LastLogLine()
    {
        if (stderr.Count > 0)
        {
            return stderr.Last();
        }

        try
        {
            var tail = TailLog(1);
            return string.IsNullOrWhiteSpace(tail) ? "（无日志）" : tail;
        }
        catch
        {
            return "（无日志）";
        }
    }

    public string TailLog(int lines)
    {
        try
        {
            if (!File.Exists(logPath))
            {
                return string.Join('\n', stderr.TakeLast(lines));
            }

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var all = new Queue<string>();
            while (reader.ReadLine() is { } line)
            {
                all.Enqueue(line);
                while (all.Count > Math.Max(lines, 1))
                {
                    all.Dequeue();
                }
            }

            return string.Join('\n', all);
        }
        catch (Exception exception)
        {
            return $"读取日志失败：{exception.Message}";
        }
    }

    private void StartWatchdog()
    {
        watchdog?.Dispose();
        watchdog = new System.Threading.Timer(_ => WatchdogTick(), null, 2000, 2000);
    }

    private void WatchdogTick()
    {
        if (disposed || intentionalStop)
        {
            return;
        }

        var local = process;
        if (local is null || !local.HasExited)
        {
            return;
        }

        var exitCode = -1;
        try
        {
            // HasExited can be true before the exit code is materialised; give it a moment.
            local.WaitForExit(1000);
            exitCode = local.ExitCode;
        }
        catch
        {
            // ignored
        }

        HandleCrash(exitCode);
    }

    private void HandleCrash(int exitCode)
    {
        if (disposed || intentionalStop)
        {
            return;
        }

        watchdog?.Dispose();
        watchdog = null;
        statsCancellation?.Cancel();
        statsCancellation = null;

        var local = process;
        process = null;
        Status.Running = false;
        Status.Pid = 0;
        SyncProxyEndpoint();
        local?.Dispose();

        var reason = LastLogLine();
        var exitText = exitCode >= 0 ? $"代码 {exitCode}" : "无法获取退出码";
        Status.LastError = $"sing-box 异常退出（{exitText}）：{reason}";
        PrototypeLog.Write($"sing-box exited unexpectedly ({exitText}). Last log: {reason}");

        var now = DateTime.UtcNow;
        while (restartTimeline.Count > 0 && (now - restartTimeline.Peek()).TotalSeconds > 60)
        {
            restartTimeline.Dequeue();
        }

        restartTimeline.Enqueue(now);
        if (restartTimeline.Count > MaxRestartsPerMinute)
        {
            Status.LastError = "sing-box 一分钟内连续崩溃 5 次，已停止自动重启";
            Notice?.Invoke("error", "sing-box 反复崩溃，已停止自动重启。请检查节点配置或查看日志。");
            StateChanged?.Invoke();
            return;
        }

        var attempt = restartTimeline.Count;
        Status.Restarts++;
        Notice?.Invoke("warn", $"sing-box 异常退出（{exitText}），正在第 {attempt} 次自动重启…");
        StateChanged?.Invoke();

        pendingRestart = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000 * attempt, 6000)));
            if (disposed || intentionalStop)
            {
                return;
            }

            await gate.WaitAsync();
            try
            {
                if (disposed || intentionalStop || IsRunning)
                {
                    return;
                }

                var config = activeConfig;
                if (config is null)
                {
                    return;
                }

                Status.Restarts = 0;
                var ok = await StartCoreAsync(config);
                Status.Restarts = attempt;
                if (ok)
                {
                    Notice?.Invoke("info", "sing-box 已自动重启，代理恢复正常");
                }
                else
                {
                    Notice?.Invoke("error", "sing-box 重启失败：" + Status.LastError);
                }

                StateChanged?.Invoke();
            }
            finally
            {
                gate.Release();
            }
        });
    }

    /// <summary>
    /// Keeps the app's own HTTP egress in sync with the core: while sing-box runs, outbound API
    /// calls (chat, /model discovery, LiteLLM catalog) go through the mixed port; afterwards they
    /// go direct again. Loopback targets always bypass it.
    /// </summary>
    private void SyncProxyEndpoint()
    {
        if (IsRunning && Status.MixedPort is > 0 and < 65536)
        {
            ProxyHttp.SetEndpoint($"http://127.0.0.1:{Status.MixedPort}");
            if (activeConfig?.UseSystemProxy != false)
            {
                // Without this the core only serves apps that are told to use the port, which is
                // why "proxy enabled" used to look like nothing happened.
                SystemProxy.Apply(Status.MixedPort);
            }
            else
            {
                SystemProxy.Restore();
            }
        }
        else
        {
            ProxyHttp.SetEndpoint(null);
            SystemProxy.Restore();
        }
    }

    private void StartStatsLoop()
    {
        statsCancellation?.Cancel();
        statsCancellation = new CancellationTokenSource();
        var token = statsCancellation.Token;
        lastUpTotal = 0;
        lastDownTotal = 0;
        lastSampleAt = DateTime.MinValue;
        statsFailures = 0;
        _ = Task.Run(() => StatsLoopAsync(token), token);
    }

    private async Task StatsLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var totals = await ReadTotalsAsync(token);
                if (totals is { } value)
                {
                    statsFailures = 0;
                    var now = DateTime.UtcNow;
                    var seconds = lastSampleAt == DateTime.MinValue
                        ? 1d
                        : Math.Max(0.2, (now - lastSampleAt).TotalSeconds);
                    var up = (long)Math.Max(0, (value.Up - lastUpTotal) / seconds);
                    var down = (long)Math.Max(0, (value.Down - lastDownTotal) / seconds);
                    lastUpTotal = value.Up;
                    lastDownTotal = value.Down;
                    lastSampleAt = now;
                    Status.UpTotal = value.Up;
                    Status.DownTotal = value.Down;
                    Sample?.Invoke(new NetSample(up, down, value.Up, value.Down, value.Connections));
                }
                else if (++statsFailures == 3)
                {
                    Notice?.Invoke("warn", "读取不到流量统计（Clash API 无响应），曲线会保持为 0。");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Reading sing-box traffic failed: {exception.Message}");
            }

            try
            {
                await Task.Delay(1000, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<(long Up, long Down, int Connections)?> ReadTotalsAsync(CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{clashPort}/connections");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {clashSecret}");
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = document.RootElement;
            var up = root.TryGetProperty("uploadTotal", out var upElement) ? upElement.GetInt64() : 0;
            var down = root.TryGetProperty("downloadTotal", out var downElement) ? downElement.GetInt64() : 0;
            var count = root.TryGetProperty("connections", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.GetArrayLength()
                : 0;
            return (up, down, count);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Measures latency for every node through the Clash API (-1 means timeout). Runs in parallel
    /// batches and reports each result as soon as it lands, so a 40+ node subscription does not
    /// look frozen for minutes.
    /// </summary>
    public async Task<Dictionary<string, int>> TestDelaysAsync(Action<string, int>? onMeasured = null)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!IsRunning)
        {
            return result;
        }

        var gate = new SemaphoreSlim(MaxDelayConcurrency, MaxDelayConcurrency);
        var tasks = tagByNodeId.Select(async pair =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var delay = await TestSingleDelayAsync(pair.Value).ConfigureAwait(false);
                lock (result)
                {
                    result[pair.Key] = delay;
                }

                onMeasured?.Invoke(pair.Key, delay);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        gate.Dispose();
        return result;
    }

    private const int MaxDelayConcurrency = 8;

    public async Task<int> TestSingleDelayAsync(string tag)
    {
        try
        {
            var url = $"http://127.0.0.1:{clashPort}/proxies/{Uri.EscapeDataString(tag)}/delay"
                      + "?timeout=3000&url=" + Uri.EscapeDataString("http://www.gstatic.com/generate_204");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {clashSecret}");
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return -1;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);
            return document.RootElement.TryGetProperty("delay", out var delay) && delay.TryGetInt32(out var value)
                ? value
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    public async Task<bool> SelectNodeAsync(string nodeId)
    {
        if (!IsRunning)
        {
            return false;
        }

        if (!tagByNodeId.TryGetValue(nodeId, out var tag))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{clashPort}/proxies/{SelectorTag}")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { name = tag }), Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {clashSecret}");
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            Status.SelectedTag = tag;
            if (activeConfig is not null)
            {
                activeConfig.SelectedNodeId = nodeId;
            }

            StateChanged?.Invoke();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> GetSelectedTagAsync()
    {
        if (!IsRunning)
        {
            return string.Empty;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{clashPort}/proxies/{SelectorTag}");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {clashSecret}");
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return string.Empty;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);
            if (document.RootElement.TryGetProperty("now", out var now) && now.ValueKind == JsonValueKind.String)
            {
                var tag = now.GetString() ?? string.Empty;
                Status.SelectedTag = tag;
                return tag;
            }
        }
        catch
        {
            // ignored
        }

        return string.Empty;
    }

    public string NodeIdForTag(string tag) =>
        tagByNodeId.FirstOrDefault(pair => string.Equals(pair.Value, tag, StringComparison.OrdinalIgnoreCase)).Key ?? string.Empty;

    private string DefaultSelectedTag(ProxyConfig config)
    {
        if (!string.IsNullOrEmpty(config.SelectedNodeId) && tagByNodeId.TryGetValue(config.SelectedNodeId, out var tag))
        {
            return tag;
        }

        return config.Nodes.Count > 0 ? "auto" : string.Empty;
    }

    public static int FindFreePort(int preferred)
    {
        for (var port = preferred; port < preferred + 60; port++)
        {
            if (IsPortFree(port))
            {
                return port;
            }
        }

        return preferred;
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        intentionalStop = true;
        watchdog?.Dispose();
        watchdog = null;
        statsCancellation?.Cancel();
        statsCancellation?.Dispose();
        statsCancellation = null;

        var local = process;
        process = null;
        Status.Running = false;
        Status.Pid = 0;
        SyncProxyEndpoint();

        if (local is null)
        {
            job?.Dispose();
            job = null;
            http.Dispose();
            return;
        }

        try
        {
            if (!local.HasExited)
            {
                local.Kill(entireProcessTree: true);
                local.WaitForExit(4000);
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Killing sing-box on exit failed: {exception}");
        }
        finally
        {
            local.Dispose();
            job?.Dispose();
            job = null;
            http.Dispose();
        }
    }
}
