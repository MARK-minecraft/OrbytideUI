using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// Persists the proxy configuration in %LocalAppData%\OrbytideUI\proxy.json.
/// Credentials (password / uuid) are wrapped with DPAPI for the current user, so the
/// file is useless when copied to another account or machine.
/// </summary>
internal sealed class ProxyStore
{
    private const int SchemaVersion = 1;
    private readonly string path;

    public ProxyStore(string dataRoot)
    {
        Directory.CreateDirectory(dataRoot);
        path = System.IO.Path.Combine(dataRoot, "proxy.json");
    }

    public string Path => path;

    public ProxyConfig Load()
    {
        if (!File.Exists(path))
        {
            return new ProxyConfig();
        }

        try
        {
            var serialized = JsonSerializer.Deserialize<PersistedProxy>(
                                 File.ReadAllText(path),
                                 new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                             ?? new PersistedProxy();
            if (serialized.SchemaVersion is > SchemaVersion)
            {
                PrototypeLog.Write($"proxy.json uses a newer schema ({serialized.SchemaVersion}); ignoring it.");
                return new ProxyConfig();
            }

            var config = new ProxyConfig
            {
                Enabled = serialized.Enabled,
                AutoStart = serialized.AutoStart,
                MixedPort = serialized.MixedPort is > 0 and < 65536 ? serialized.MixedPort : 7890,
                AllowLan = serialized.AllowLan,
                Mode = string.Equals(serialized.Mode, "global", StringComparison.OrdinalIgnoreCase) ? "global" : "rule",
                TunEnabled = serialized.TunEnabled,
                UseSystemProxy = serialized.UseSystemProxy,
                SelectedNodeId = serialized.SelectedNodeId ?? string.Empty,
                SubscriptionUrl = serialized.SubscriptionUrl ?? string.Empty
            };

            foreach (var node in serialized.Nodes ?? [])
            {
                if (string.IsNullOrWhiteSpace(node.Server) || node.Port <= 0)
                {
                    continue;
                }

                config.Nodes.Add(new ProxyNode
                {
                    Id = string.IsNullOrWhiteSpace(node.Id) ? Guid.NewGuid().ToString("N") : node.Id,
                    Name = node.Name ?? string.Empty,
                    Type = string.IsNullOrWhiteSpace(node.Type) ? "shadowsocks" : node.Type,
                    Server = node.Server,
                    Port = node.Port,
                    Password = SecretBox.Unprotect(node.ProtectedPassword),
                    Uuid = SecretBox.Unprotect(node.ProtectedUuid),
                    Cipher = node.Cipher ?? "aes-128-gcm",
                    Security = node.Security ?? "auto",
                    AlterId = node.AlterId,
                    Flow = node.Flow ?? string.Empty,
                    Network = node.Network ?? "tcp",
                    Path = node.Path ?? string.Empty,
                    Host = node.Host ?? string.Empty,
                    ServiceName = node.ServiceName ?? string.Empty,
                    Tls = node.Tls,
                    Insecure = node.Insecure,
                    Sni = node.Sni ?? string.Empty,
                    Alpn = node.Alpn ?? string.Empty,
                    Fingerprint = node.Fingerprint ?? string.Empty,
                    PublicKey = node.PublicKey ?? string.Empty,
                    ShortId = node.ShortId ?? string.Empty,
                    UpMbps = node.UpMbps,
                    DownMbps = node.DownMbps,
                    Obfs = node.Obfs ?? string.Empty,
                    ObfsPassword = node.ObfsPassword ?? string.Empty,
                    RawJson = node.RawJson ?? string.Empty,
                    Source = node.Source ?? string.Empty
                });
            }

            return config;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Loading proxy.json failed: {exception}");
            return new ProxyConfig();
        }
    }

    public void Save(ProxyConfig config)
    {
        var serialized = new PersistedProxy
        {
            SchemaVersion = SchemaVersion,
            Enabled = config.Enabled,
            AutoStart = config.AutoStart,
            MixedPort = config.MixedPort,
            AllowLan = config.AllowLan,
            Mode = config.Mode,
            TunEnabled = config.TunEnabled,
            UseSystemProxy = config.UseSystemProxy,
            SelectedNodeId = config.SelectedNodeId,
            SubscriptionUrl = config.SubscriptionUrl,
            Nodes = config.Nodes.Select(node => new PersistedNode
            {
                Id = node.Id,
                Name = node.Name,
                Type = node.Type,
                Server = node.Server,
                Port = node.Port,
                ProtectedPassword = SecretBox.Protect(node.Password),
                ProtectedUuid = SecretBox.Protect(node.Uuid),
                Cipher = node.Cipher,
                Security = node.Security,
                AlterId = node.AlterId,
                Flow = node.Flow,
                Network = node.Network,
                Path = node.Path,
                Host = node.Host,
                ServiceName = node.ServiceName,
                Tls = node.Tls,
                Insecure = node.Insecure,
                Sni = node.Sni,
                Alpn = node.Alpn,
                Fingerprint = node.Fingerprint,
                PublicKey = node.PublicKey,
                ShortId = node.ShortId,
                UpMbps = node.UpMbps,
                DownMbps = node.DownMbps,
                Obfs = node.Obfs,
                ObfsPassword = node.ObfsPassword,
                RawJson = node.RawJson,
                Source = node.Source
            }).ToList()
        };

        var directory = System.IO.Path.GetDirectoryName(path)
                        ?? throw new InvalidOperationException("The proxy settings directory could not be determined.");
        Directory.CreateDirectory(directory);
        var temporaryPath = path + ".tmp";
        File.WriteAllText(
            temporaryPath,
            JsonSerializer.Serialize(serialized, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private sealed class PersistedProxy
    {
        public int? SchemaVersion { get; set; }
        public bool Enabled { get; set; }
        public bool AutoStart { get; set; } = true;
        public int MixedPort { get; set; } = 7890;
        public bool AllowLan { get; set; }
        public string? Mode { get; set; } = "rule";
        public bool TunEnabled { get; set; }
        public bool UseSystemProxy { get; set; } = true;
        public string? SelectedNodeId { get; set; }
        public string? SubscriptionUrl { get; set; }
        public List<PersistedNode>? Nodes { get; set; }
    }

    private sealed class PersistedNode
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Type { get; set; }
        public string? Server { get; set; }
        public int Port { get; set; }
        public string? ProtectedPassword { get; set; }
        public string? ProtectedUuid { get; set; }
        public string? Cipher { get; set; }
        public string? Security { get; set; }
        public int AlterId { get; set; }
        public string? Flow { get; set; }
        public string? Network { get; set; }
        public string? Path { get; set; }
        public string? Host { get; set; }
        public string? ServiceName { get; set; }
        public bool Tls { get; set; }
        public bool Insecure { get; set; }
        public string? Sni { get; set; }
        public string? Alpn { get; set; }
        public string? Fingerprint { get; set; }
        public string? PublicKey { get; set; }
        public string? ShortId { get; set; }
        public int UpMbps { get; set; }
        public int DownMbps { get; set; }
        public string? Obfs { get; set; }
        public string? ObfsPassword { get; set; }
        public string? RawJson { get; set; }
        public string? Source { get; set; }
    }
}

/// <summary>Minimal DPAPI wrapper (current user scope) for proxy credentials.</summary>
internal static class SecretBox
{
    public static string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        try
        {
            return Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(value), protect: true));
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Protecting a proxy credential failed: {exception}");
            return string.Empty;
        }
    }

    public static string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        try
        {
            return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(value), protect: false));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inputHandle = Marshal.AllocHGlobal(input.Length);
        Marshal.Copy(input, 0, inputHandle, input.Length);
        var inputBlob = new DataBlob { Size = input.Length, Data = inputHandle };
        DataBlob outputBlob = default;

        try
        {
            var succeeded = protect
                ? CryptProtectData(ref inputBlob, "OrbytideUI proxy credential", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, out outputBlob);
            if (!succeeded)
            {
                throw new CryptographicException($"DPAPI failure ({Marshal.GetLastWin32Error()}).");
            }

            var result = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, result, 0, outputBlob.Size);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            Marshal.FreeHGlobal(inputHandle);
            if (outputBlob.Data != IntPtr.Zero)
            {
                LocalFree(outputBlob.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
