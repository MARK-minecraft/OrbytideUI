using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// AnythingLLM knowledge-base host. Launches the bundled server on demand, keeps it in a
/// kill-on-close job, and exposes the small subset of the REST API the UI needs.
///
/// Design notes:
/// - npm dependency resolution is extremely slow, so a ready.flag short-circuits the check.
/// - port 3001 is often taken by dev tools: a TcpListener probe picks a free port and the
///   same value is used both for the child process and for every API request.
/// - the API key is stored with AES-GCM + DPAPI, reusing profile-key protection patterns
///   from ChatSettingsStore; it never lands on disk in plaintext.
/// </summary>
internal sealed class AnythingManager : IDisposable
{
    private const int DefaultPort = 3001;
    private const int PortScanWindow = 32;
    private const string ReadyFlag = "ready.flag";

    private readonly string dataRoot;
    private readonly string serviceRoot;
    private readonly string serverRoot;
    private readonly string logPath;
    private readonly ProcessJob job = ChildProcesses.Create();
    private readonly object gate = new();
    private readonly byte[]? profileKey;
    private Process? process;
    private int port;
    private string apiKey = string.Empty;
    private bool disposed;

    public AnythingManager(string dataRoot, string serviceRoot, byte[]? profileKey = null)
    {
        this.serviceRoot = serviceRoot;
        this.profileKey = profileKey;
        serverRoot = Path.Combine(serviceRoot, "server");
        // A hung predecessor may hold %LOCALAPPDATA%\OrbytideUI\ hostage. If the shared
        // data root is not writable, fall back to a folder next to this exe so a fresh
        // launch can still construct the manager and show a window.
        this.dataRoot = TryCreate(dataRoot)
            ? dataRoot
            : Path.Combine(AppContext.BaseDirectory, "anything-data");
        Directory.CreateDirectory(this.dataRoot);
        logPath = Path.Combine(this.dataRoot, "anythingllm.log");
    }

    private static bool TryCreate(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".write-probe-{Environment.ProcessId}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    public bool IsReady => File.Exists(Path.Combine(dataRoot, ReadyFlag));
    public bool IsRunning
    {
        get
        {
            lock (gate) return process is { HasExited: false };
        }
    }
    public int Port => port;
    public string BaseUrl => $"http://127.0.0.1:{port}/api/v1";
    public bool HasApiKey => !string.IsNullOrEmpty(ApiKey);
    public string ApiKey
    {
        get
        {
            if (!string.IsNullOrEmpty(apiKey)) return apiKey;
            apiKey = LoadKey();
            return apiKey;
        }
    }

    private string KeyStorePath => Path.Combine(dataRoot, "anything-key.json");

    /// <summary>Marks npm dependencies as installed. Checked once, then skipped on startup.</summary>
    public bool EnsureReady()
    {
        if (IsReady) return true;
        var nodeModules = Path.Combine(serverRoot, "node_modules");
        if (!Directory.Exists(nodeModules) || !File.Exists(Path.Combine(serverRoot, "package.json")))
        {
            return false;
        }
        File.WriteAllText(Path.Combine(dataRoot, ReadyFlag),
            $"{DateTimeOffset.Now:O}\n{nodeModules}\n");
        return true;
    }

    /// <summary>Probes 3001..3032 with TcpListener and returns the first free port.</summary>
    public static int FindFreePort()
    {
        for (var candidate = DefaultPort; candidate < DefaultPort + PortScanWindow; candidate++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, candidate);
                listener.Start();
                listener.Stop();
                return candidate;
            }
            catch (SocketException) { /* occupied */ }
        }
        // Fallback: let the OS pick, then hand it to the child.
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var assigned = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return assigned;
        }
        catch (SocketException)
        {
            return DefaultPort;
        }
    }

    public Task<(bool ok, string message)> StartAsync(CancellationToken cancellationToken)
    {
        if (IsRunning) return Task.FromResult<(bool, string)>((true, $"已在 {BaseUrl} 运行"));
        if (!EnsureReady()) return Task.FromResult<(bool, string)>((false, "AnythingLLM 依赖未安装（server/node_modules 缺失）"));

        port = FindFreePort();
        var node = FindNode();
        if (node is null) return Task.FromResult<(bool, string)>((false, "找不到 Node.js，无法启动 AnythingLLM"));

        var psi = new ProcessStartInfo(node)
        {
            WorkingDirectory = serverRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["NODE_ENV"] = "production";
        psi.Environment["SERVER_PORT"] = port.ToString();
        psi.ArgumentList.Add(Path.Combine(serverRoot, "index.js"));

        try
        {
            var child = Process.Start(psi)
                        ?? throw new InvalidOperationException("无法启动 AnythingLLM 进程");
            lock (gate) process = child;
            if (job.IsValid) job.Assign(child);
            _ = DrainAsync(child);
            _ = WaitForHealthAsync(cancellationToken);
            return Task.FromResult<(bool, string)>((true, $"AnythingLLM 启动中 · 端口 {port}"));
        }
        catch (Exception exception)
        {
            return Task.FromResult<(bool, string)>((false, $"启动失败：{exception.Message}"));
        }
    }

    private async Task WaitForHealthAsync(CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < 40 && !cancellationToken.IsCancellationRequested; i++)
        {
            try
            {
                var response = await client.GetAsync($"http://127.0.0.1:{port}/api/ping", cancellationToken);
                if (response.IsSuccessStatusCode) return;
            }
            catch { /* not up yet */ }
            await Task.Delay(500, cancellationToken);
        }
    }

    private async Task DrainAsync(Process child)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await using var writer = new StreamWriter(logPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteLineAsync($"--- {DateTimeOffset.Now:O} port={port} ---");
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            await Task.WhenAll(output, error);
            await writer.WriteLineAsync(await output);
            await writer.WriteLineAsync(await error);
        }
        catch { /* best effort */ }
    }

    private string? FindNode()
    {
        var roots = new List<string?>
        {
            Path.Combine(serviceRoot, "node.exe"),
            Path.Combine(AppContext.BaseDirectory, "node.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "nodejs", "node.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy", "binaries", "node", "versions")
        };
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (File.Exists(root)) return root;
            // WorkBuddy keeps versioned node folders: versions/<ver>/node.exe
            if (Directory.Exists(root))
            {
                var found = Directory.EnumerateFiles(root, "node.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null) return found;
            }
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
        return null;
    }

    /// <summary>Stores the API key encrypted with AES-GCM; data key protected by DPAPI/profile key.</summary>
    public void SetApiKey(string value)
    {
        var plaintext = Encoding.UTF8.GetBytes(value ?? string.Empty);
        var dataKey = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        try
        {
            using (var aes = new AesGcm(dataKey, 16))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag,
                    Encoding.UTF8.GetBytes("OrbytideUI/anythingllm/api-key/v1"));
            }
            var payload = new
            {
                nonce = Convert.ToBase64String(nonce),
                tag = Convert.ToBase64String(tag),
                ciphertext = Convert.ToBase64String(ciphertext),
                dataKey = ProtectDataKey(dataKey)
            };
            File.WriteAllText(KeyStorePath, JsonSerializer.Serialize(payload));
            apiKey = value ?? string.Empty;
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
                aes.Decrypt(nonce, ciphertext, tag, plaintext,
                    Encoding.UTF8.GetBytes("OrbytideUI/anythingllm/api-key/v1"));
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
        return Convert.ToBase64String(ProtectedData.Protect(key, null, DataProtectionScope.LocalMachine));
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
        return ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.LocalMachine);
    }

    private HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        if (!string.IsNullOrEmpty(ApiKey)) client.DefaultRequestHeaders.Add("Authorization", $"Bearer {ApiKey}");
        return client;
    }

    public async Task<string> ListWorkspacesAsync(CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var response = await client.GetAsync($"{BaseUrl}/workspaces", cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<string> VectorSearchAsync(string slug, string query, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var body = JsonSerializer.Serialize(new { query, topN = 4 });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"{BaseUrl}/workspace/{Uri.EscapeDataString(slug)}/vector-search", content, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>Uploads a local file and embeds it into the named workspace.</summary>
    public async Task<string> UploadAsync(string filePath, string workspace, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(filePath);
        using var fileContent = new StreamContent(stream);
        form.Add(fileContent, "file", Path.GetFileName(filePath));
        if (!string.IsNullOrWhiteSpace(workspace)) form.Add(new StringContent(workspace), "addToWorkspaces");
        var response = await client.PostAsync($"{BaseUrl}/document/upload", form, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lock (gate)
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); }
                catch { /* best effort */ }
            }
            process?.Dispose();
            process = null;
        }
        job.Dispose();
        CryptographicOperations.ZeroMemory(System.Text.Encoding.UTF8.GetBytes(apiKey));
        apiKey = string.Empty;
    }
}
