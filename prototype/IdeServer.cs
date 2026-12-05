using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

internal enum IdeFlavor
{
    None,
    CodeServer,
    OpenVsCodeServer,
    CodiumServeWeb
}

/// <summary>
/// Runs an unbranded, browser-based VS Code (code-server / openvscode-server / VSCodium
/// serve-web) as a child process. Everything is self-contained: the IDE is downloaded into
/// the user's data folder, never linked into OrbytideUI, and is stopped with the app.
/// </summary>
internal sealed class IdeServer : IDisposable
{
    public const int DefaultPort = 3000;
    public const string Version = "4.145.2";
    /// <summary>
    /// Self-contained Windows build (bundles Node + VS Code web assets, no install step).
    /// The mirror goes first because GitHub release downloads are heavily throttled in CN;
    /// the upstream URL is kept as a fallback for other networks.
    /// </summary>
    public static readonly string[] DownloadSources =
    [
        "https://gh-proxy.com/https://github.com/coder/code-server/releases/download/v4.145.2/code-server-4.145.2-windows-amd64.tar.gz",
        "https://github.com/coder/code-server/releases/download/v4.145.2/code-server-4.145.2-windows-amd64.tar.gz"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string dataRoot;
    private readonly string installRoot;
    private readonly string sourceConfigPath;
    private readonly string settingsPath;
    private readonly string logPath;
    private readonly ProcessJob job = ChildProcesses.Create();
    private readonly object gate = new();
    private Process? process;
    private string? externalRoot;
    private string message = string.Empty;
    private bool installing;
    private bool installPaused;
    private long installBytes;
    private long installTotal;
    private CancellationTokenSource? installCts;
    private int port = DefaultPort;

    public IdeServer(string dataRoot, string workspaceRoot)
    {
        this.dataRoot = dataRoot;
        WorkspaceRoot = workspaceRoot;
        // The bundle lives in the shared resource root (see ResourceRoot): a test run can point
        // ORBYTIDE_RESOURCE_ROOT at a prepared folder and skip a 100 MB download entirely.
        installRoot = ResourceRoot.IdeBundle(dataRoot);
        ResourceRoot.Adopt(Path.Combine(dataRoot, "ide", "code-server"), installRoot, "the IDE bundle");
        sourceConfigPath = Path.Combine(dataRoot, "ide", "source.json");
        settingsPath = Path.Combine(dataRoot, "ide", "settings.json");
        logPath = Path.Combine(dataRoot, "ide", "ide.log");
        Directory.CreateDirectory(Path.Combine(dataRoot, "ide"));
        LoadSettings();
        LoadExternalRoot();
    }

    /// <summary>Start the IDE in the background at app launch so opening the workspace is instant.</summary>
    public bool AutoStart { get; private set; } = true;
    public bool IsInstalled => FindExecutable().executable is not null;

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (document.RootElement.TryGetProperty("autoStart", out var value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                AutoStart = value.GetBoolean();
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading IDE settings failed: {exception.Message}");
        }
    }

    public void SetAutoStart(bool enabled)
    {
        AutoStart = enabled;
        try
        {
            File.WriteAllText(settingsPath,
                JsonSerializer.Serialize(new { autoStart = enabled }, JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Writing IDE settings failed: {exception.Message}");
        }
        Notify(enabled ? "已开启启动预加载 IDE" : "已关闭启动预加载 IDE");
    }

    public string WorkspaceRoot { get; private set; }

    /// <summary>Points the IDE (and Explorer) at another session workspace.</summary>
    public void SetWorkspaceRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        WorkspaceRoot = Path.GetFullPath(root);
        Notify($"工作区已切换到 {WorkspaceRoot}");
    }
    public string InstallRoot => externalRoot ?? installRoot;
    public int Port => port;
    public bool IsInstalling => installing;
    public bool IsRunning => process is { HasExited: false };
    public string Message => message;

    public event Action? StateChanged;

    private void Notify(string? text = null)
    {
        if (text is not null) message = text;
        StateChanged?.Invoke();
    }

    public object StatusPayload() => new
    {
        installed = FindExecutable().executable is not null,
        running = IsRunning,
        installing,
        port,
        url = $"http://localhost:{port}/",
        flavor = FindExecutable().flavor.ToString(),
        root = InstallRoot,
        workspace = WorkspaceRoot,
        version = Version,
        progress = installTotal > 0 ? (int)(100L * installBytes / Math.Max(1, installTotal)) : 0,
        installBytes,
        installTotal,
        paused = installPaused,
        autoStart = AutoStart,
        message
    };

    private void LoadExternalRoot()
    {
        try
        {
            if (!File.Exists(sourceConfigPath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(sourceConfigPath));
            var candidate = document.RootElement.TryGetProperty("root", out var value)
                ? value.GetString() : null;
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            {
                externalRoot = Path.GetFullPath(candidate);
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading the IDE source failed: {exception.Message}");
        }
    }

    /// <summary>Lets the user point at an already extracted openvscode-server / code-server folder.</summary>
    public string UseExternalInstallation(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException("目录不存在，请填写已解压的 IDE 根目录。");
        }

        var full = Path.GetFullPath(folder);
        var previous = externalRoot;
        externalRoot = full;
        var found = FindExecutable();
        if (found.executable is null)
        {
            externalRoot = previous;
            throw new InvalidOperationException(
                "该目录里没有找到 code-server / openvscode-server 入口（bin 目录下应有启动脚本）。");
        }

        File.WriteAllText(sourceConfigPath,
            JsonSerializer.Serialize(new { root = full, flavor = found.flavor.ToString() }, JsonOptions),
            new UTF8Encoding(false));
        Notify($"已切换 IDE 目录：{full}");
        return full;
    }

    public void ClearExternalInstallation()
    {
        externalRoot = null;
        try { if (File.Exists(sourceConfigPath)) File.Delete(sourceConfigPath); }
        catch { /* best effort */ }
        Notify("已恢复使用内置 IDE");
    }

    private (string? executable, IdeFlavor flavor) FindExecutable()
    {
        foreach (var root in new[] { externalRoot, installRoot }.Where(value => value is not null).Distinct())
        {
            var candidates = new[]
            {
                ("bin/code-server.cmd", IdeFlavor.CodeServer),
                ("bin/code-server", IdeFlavor.CodeServer),
                // openvscode-server is plain Node.js: its server entry can be launched with
                // any node.exe, which is exactly what makes an extracted folder work on Windows.
                ("out/vs/server/main.js", IdeFlavor.OpenVsCodeServer),
                ("out/server-main.js", IdeFlavor.OpenVsCodeServer),
                ("bin/openvscode-server.cmd", IdeFlavor.OpenVsCodeServer),
                ("openvscode-server.cmd", IdeFlavor.OpenVsCodeServer),
                ("bin/openvscode-server", IdeFlavor.OpenVsCodeServer),
                ("bin/codium.cmd", IdeFlavor.CodiumServeWeb),
                ("bin/code.cmd", IdeFlavor.CodiumServeWeb),
                ("bin/codium", IdeFlavor.CodiumServeWeb)
            };
            foreach (var (relative, flavor) in candidates)
            {
                var path = Path.Combine(root!, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) return (path, flavor);
            }

            // Some archives keep one extra wrapper directory.
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(root!).Take(4))
                {
                    foreach (var (relative, flavor) in candidates)
                    {
                        var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(path)) return (path, flavor);
                    }
                }
            }
            catch { /* ignore unreadable directories */ }
        }

        return (null, IdeFlavor.None);
    }

    // ------------------------------------------------------------- installation

    /// <summary>True while the user paused the download; the partial archive is kept.</summary>
    public bool IsInstallPaused => installPaused;

    public void PauseInstall()
    {
        if (!installing) return;
        installPaused = true;
        installCts?.Cancel();
        Notify("下载已暂停，可随时继续。");
    }

    public void CancelInstall()
    {
        installPaused = false;
        installCts?.Cancel();
        TryDelete(Path.Combine(dataRoot, "ide", "code-server-windows-amd64.tar.gz"));
        installBytes = 0;
        installTotal = 0;
        Notify("安装已取消");
    }

    public async Task<bool> EnsureInstalledAsync(CancellationToken cancellationToken)
    {
        if (FindExecutable().executable is not null) return true;
        lock (gate)
        {
            if (installing) return false;
            installing = true;
            installPaused = false;
            installBytes = 0;
            installTotal = 0;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        installCts = linked;
        Notify("正在下载 VS Code Server…");

        var archive = Path.Combine(dataRoot, "ide", "code-server-windows-amd64.tar.gz");
        var token = linked.Token;
        try
        {
            var downloaded = false;
            Exception? lastError = null;
            foreach (var source in DownloadSources)
            {
                try
                {
                    // Resume a paused download instead of starting over.
                    var offset = File.Exists(archive) ? new FileInfo(archive).Length : 0;
                    using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                    using var request = new HttpRequestMessage(HttpMethod.Get, source);
                    if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                    using var response = await client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, token);
                    response.EnsureSuccessStatusCode();

                    var resumed = response.StatusCode == HttpStatusCode.PartialContent && offset > 0;
                    if (!resumed) offset = 0;
                    installTotal = (response.Content.Headers.ContentLength ?? 0) + offset;
                    installBytes = offset;

                    await using var input = await response.Content.ReadAsStreamAsync(token);
                    await using var output = new FileStream(
                        archive,
                        resumed ? FileMode.Append : FileMode.Create,
                        FileAccess.Write,
                        FileShare.None);
                    var buffer = new byte[128 * 1024];
                    var lastNotify = 0L;
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, token);
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        installBytes += read;
                        if (installBytes - lastNotify > 2 * 1024 * 1024)
                        {
                            lastNotify = installBytes;
                            Notify($"正在下载 VS Code Server… {installBytes / 1024 / 1024} MB" +
                                   (installTotal > 0 ? $" / {installTotal / 1024 / 1024} MB" : string.Empty));
                        }
                    }
                    output.Flush();
                    if (installTotal <= 0 || installBytes >= installTotal)
                    {
                        downloaded = true;
                        break;
                    }
                    lastError = new IOException($"下载不完整：{installBytes}/{installTotal} 字节（可继续下载）");
                }
                catch (OperationCanceledException)
                {
                    // Pause/cancel is the user's decision, not a broken mirror.
                    throw;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                    PrototypeLog.Write($"IDE download source failed: {source} -> {exception.Message}");
                }
            }

            if (!downloaded) throw lastError ?? new IOException("所有下载源都失败了");

            Notify("正在解压 VS Code Server…");
            await Task.Run(() => ExtractArchive(archive, installRoot), cancellationToken);
            TryDelete(archive);
            var found = FindExecutable();
            if (found.executable is null)
            {
                Notify("解压完成但没有找到启动入口，请手动指定 IDE 目录。");
                return false;
            }

            Notify($"VS Code Server 已就绪（{found.flavor}）");
            return true;
        }
        catch (OperationCanceledException)
        {
            if (installPaused)
            {
                Notify("下载已暂停，可随时继续。");
            }
            else
            {
                TryDelete(archive);
                installBytes = 0;
                installTotal = 0;
                Notify("安装已取消");
            }
            return false;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Installing VS Code Server failed: {exception}");
            Notify($"安装失败：{exception.Message}");
            return false;
        }
        finally
        {
            lock (gate) installing = false;
            installCts = null;
            Notify();
        }
    }

    private static void ExtractArchive(string archive, string destinationRoot)
    {
        Directory.CreateDirectory(destinationRoot);
        // bsdtar ships with Windows 10 1803+ and handles long node_modules paths far better
        // than the managed tar reader. Fall back to System.Formats.Tar when it is unavailable.
        var systemTar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
        if (File.Exists(systemTar))
        {
            var staging = destinationRoot + "-staging";
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                Directory.CreateDirectory(staging);
                var psi = new ProcessStartInfo(systemTar)
                {
                    Arguments = $"-xzf \"{archive}\" -C \"{staging}\" --strip-components=1",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                using var extractor = Process.Start(psi);
                var stderr = extractor?.StandardError.ReadToEnd();
                var stdout = extractor?.StandardOutput.ReadToEnd();
                extractor?.WaitForExit(180_000);
                if (extractor is { ExitCode: 0 } && Directory.EnumerateFileSystemEntries(staging).Any())
                {
                    CopyTree(staging, destinationRoot);
                    Directory.Delete(staging, recursive: true);
                    return;
                }
                PrototypeLog.Write($"System tar could not extract the IDE: {stderr} {stdout}");
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"System tar extraction failed: {exception.Message}");
            }
        }

        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (reader.GetNextEntry() is { } entry)
        {
            var name = entry.Name.Replace('\\', '/');
            var parts = name.Split('/', 2);
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1])) continue;
            var relative = parts[1];
            if (relative.Contains("..", StringComparison.Ordinal)) continue;
            var target = Path.GetFullPath(Path.Combine(destinationRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            var normalized = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
            {
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            entry.DataStream.CopyTo(output);
        }
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }

    // ------------------------------------------------------------------- runtime

    private static string? FindNode(params string[] roots)
    {
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var relative in new[] { "node.exe", "lib/node.exe", "bin/node.exe" })
            {
                var candidate = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate)) return candidate;
            }
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "node.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* ignore malformed PATH entries */ }
        }

        var common = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        return File.Exists(common) ? common : null;
    }

    public async Task<(bool ok, string url)> StartAsync(CancellationToken cancellationToken)
    {
        if (IsRunning) return (true, Url());

        var found = FindExecutable();
        if (found.executable is null)
        {
            Notify("尚未安装 VS Code Server，请先安装。");
            return (false, string.Empty);
        }

        port = FindFreePort();
        var userData = Path.Combine(dataRoot, "ide", "user-data");
        var extensions = Path.Combine(dataRoot, "ide", "extensions");
        Directory.CreateDirectory(userData);
        Directory.CreateDirectory(extensions);

        var arguments = found.flavor switch
        {
            IdeFlavor.CodeServer =>
                $"--bind-addr 127.0.0.1:{port} --auth none --disable-telemetry --disable-update-check " +
                $"--user-data-dir \"{userData}\" --extensions-dir \"{extensions}\"",
            IdeFlavor.OpenVsCodeServer =>
                $"--host 127.0.0.1 --port {port} --without-connection-token --disable-telemetry " +
                $"--user-data-dir \"{userData}\" --extensions-dir \"{extensions}\"",
            _ =>
                $"serve-web --host 127.0.0.1 --port {port} --without-connection-token --disable-telemetry " +
                $"--user-data-dir \"{userData}\" --extensions-dir \"{extensions}\""
        };

        try
        {
            var bundledNode = Path.Combine(InstallRoot, "lib", "node.exe");
            var bundledEntry = Path.Combine(InstallRoot, "out", "node", "entry.js");
            var extension = Path.GetExtension(found.executable);
            ProcessStartInfo startInfo;
            if (found.flavor == IdeFlavor.CodeServer && File.Exists(bundledNode) && File.Exists(bundledEntry))
            {
                // The standalone Windows release bundles node.exe. Calling it directly avoids
                // cmd.exe quote mangling and keeps the process tree at a single child.
                startInfo = new ProcessStartInfo(bundledNode)
                {
                    Arguments = $"\"{bundledEntry}\" {arguments}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
            }
            else if (extension.Equals(".js", StringComparison.OrdinalIgnoreCase))
            {
                var node = FindNode(InstallRoot, installRoot, AppContext.BaseDirectory);
                if (node is null)
                {
                    Notify("没有找到 Node.js，无法启动 openvscode-server。请安装 Node.js 或改用内置 code-server。");
                    return (false, string.Empty);
                }
                startInfo = new ProcessStartInfo(node)
                {
                    Arguments = $"\"{found.executable}\" {arguments}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
            }
            else if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                startInfo = new ProcessStartInfo("cmd.exe")
                {
                    Arguments = $"/d /s /c \"\"{found.executable}\" {arguments}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
            }
            else
            {
                startInfo = new ProcessStartInfo(found.executable)
                {
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
            }
            startInfo.WorkingDirectory = InstallRoot;
            startInfo.Environment["VSCODE_DISABLE_TELEMETRY"] = "1";

            var child = Process.Start(startInfo)
                        ?? throw new InvalidOperationException("无法启动 IDE 进程。");
            lock (gate) process = child;
            job.Assign(child);
            _ = DrainAsync(child);
            Notify("正在启动 IDE…");

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            for (var attempt = 0; attempt < 60; attempt++)
            {
                if (child.HasExited)
                {
                    Notify($"IDE 启动失败（退出码 {child.ExitCode}），详见 ide.log。");
                    return (false, string.Empty);
                }
                try
                {
                    using var response = await client.GetAsync($"http://127.0.0.1:{port}/", cancellationToken);
                    if ((int)response.StatusCode < 500)
                    {
                        Notify($"IDE 已就绪 · localhost:{port}");
                        return (true, Url());
                    }
                }
                catch { /* still starting */ }
                await Task.Delay(500, cancellationToken);
            }

            Notify("IDE 启动超时，详见 ide.log。");
            return (false, string.Empty);
        }
        catch (OperationCanceledException)
        {
            Notify("启动已取消");
            return (false, string.Empty);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Starting the IDE failed: {exception}");
            Notify($"IDE 启动失败：{exception.Message}");
            return (false, string.Empty);
        }
    }

    /// <summary>
    /// VS Code Web expects a URI-style folder on Windows (/C:/Users/...). Passing a raw
    /// C:\ path makes code-server strip the drive letter and show an unreadable
    /// "\Users\..." root, which is why files appeared in the explorer but could not be opened.
    /// </summary>
    private string Url()
    {
        var folder = "/" + WorkspaceRoot.Replace('\\', '/').TrimStart('/');
        return $"http://localhost:{port}/?folder={Uri.EscapeDataString(folder)}";
    }

    private static int FindFreePort()
    {
        for (var candidate = DefaultPort; candidate < DefaultPort + 12; candidate++)
        {
            try
            {
                using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, candidate);
                listener.Start();
                listener.Stop();
                return candidate;
            }
            catch { /* occupied */ }
        }
        return DefaultPort;
    }

    private async Task DrainAsync(Process child)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            using var writer = new StreamWriter(logPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            await Task.WhenAll(output, error);
            await writer.WriteLineAsync($"--- {DateTimeOffset.Now:O} ---");
            await writer.WriteLineAsync(await output);
            await writer.WriteLineAsync(await error);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading IDE output failed: {exception.Message}");
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(process, child)) process = null;
            }
            Notify("IDE 已停止");
        }
    }

    public void Stop()
    {
        Process? child;
        lock (gate)
        {
            child = process;
            process = null;
        }
        if (child is null) return;
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(4000);
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Stopping the IDE failed: {exception.Message}");
        }
        finally
        {
            child.Dispose();
            Notify("IDE 已停止");
        }
    }

    public void OpenWorkspaceInExplorer()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{WorkspaceRoot}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Opening the workspace folder failed: {exception.Message}");
        }
    }

    public void Dispose()
    {
        Stop();
        job.Dispose();
    }
}
