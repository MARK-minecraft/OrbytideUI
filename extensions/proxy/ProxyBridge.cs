using System.Diagnostics;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Proxy configuration, node subscription and the sing-box process, as seen from the chat window.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Some subscription endpoints reject the default .NET agent; these two are known to work.</summary>
    private static readonly string[] SubscriptionUserAgents =
    [
        "OrbytideUI/1.0 (sing-box 1.14.4)",
        "OrbytideUI/1.0"
    ];

    /// <summary>sing-box 与主程序同启停：应用启动时按配置拉起，退出时在线程里强杀。</summary>
    private async Task StartProxyOnLaunchAsync()
    {
        try
        {
            if (!ProxyExtensions.Available)
            {
                // Still publish a state so the page can hide the entry instead of showing a
                // control that can never do anything.
                Post("proxy.state", ProxyPayload());
                return;
            }

            if (!proxyConfig.Enabled || !proxyConfig.AutoStart)
            {
                Post("proxy.state", ProxyPayload());
                return;
            }

            await singBox.StartAsync(proxyConfig);
            Post("proxy.state", ProxyPayload());
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Starting the proxy on launch failed: {exception}");
        }
    }

    private object ProxyPayload() => new
    {
        available = ProxyExtensions.Available,
        config = new
        {
            enabled = proxyConfig.Enabled,
            autoStart = proxyConfig.AutoStart,
            mixedPort = proxyConfig.MixedPort,
            allowLan = proxyConfig.AllowLan,
            mode = proxyConfig.Mode,
            tunEnabled = proxyConfig.TunEnabled,
            useSystemProxy = proxyConfig.UseSystemProxy,
            subscriptionUrl = proxyConfig.SubscriptionUrl,
            selectedNodeId = proxyConfig.SelectedNodeId,
            nodes = proxyConfig.Nodes.Select(NodePayloadFor).ToArray()
        },
        status = ProxyStatusPayload()
    };

    private object ProxyStatusPayload()
    {
        var status = singBox.Status;
        var running = singBox.IsRunning && ProxyExtensions.Available;
        return new
        {
            available = ProxyExtensions.Available,
            installed = status.Installed && ProxyExtensions.Available,
            running,
            pid = running ? status.Pid : 0,
            restarts = status.Restarts,
            version = status.Version,
            binaryPath = status.BinaryPath,
            mixedPort = status.MixedPort,
            clashPort = status.ClashPort,
            mode = status.Mode,
            selectedTag = status.SelectedTag,
            lastError = status.LastError,
            upTotal = status.UpTotal,
            downTotal = status.DownTotal,
            elevated = IsElevated()
        };
    }

    private static object NodePayloadFor(ProxyNode node) => new
    {
        id = node.Id,
        name = node.Name,
        type = node.Type,
        typeLabel = node.TypeLabel,
        displayName = node.DisplayName,
        server = node.Server,
        port = node.Port,
        hasPassword = node.Password.Length > 0,
        hasUuid = node.Uuid.Length > 0,
        cipher = node.Cipher,
        security = node.Security,
        alterId = node.AlterId,
        flow = node.Flow,
        network = node.Network,
        path = node.Path,
        host = node.Host,
        serviceName = node.ServiceName,
        tls = node.Tls,
        insecure = node.Insecure,
        sni = node.Sni,
        alpn = node.Alpn,
        fingerprint = node.Fingerprint,
        publicKey = node.PublicKey,
        shortId = node.ShortId,
        upMbps = node.UpMbps,
        downMbps = node.DownMbps,
        obfs = node.Obfs,
        obfsPassword = node.ObfsPassword.Length > 0,
        rawJson = node.RawJson,
        source = node.Source
    };

    private async Task SaveProxyConfigAsync(JsonElement message)
    {
        try
        {
            if (!message.TryGetProperty("config", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                Send("error", new { message = "代理配置格式不正确。" });
                return;
            }

            var next = proxyConfig.Clone();
            next.Enabled = GetBool(payload, "enabled");
            next.AutoStart = GetBool(payload, "autoStart");
            next.AllowLan = GetBool(payload, "allowLan");
            next.TunEnabled = GetBool(payload, "tunEnabled");
            next.UseSystemProxy = GetBool(payload, "useSystemProxy");
            next.Mode = string.Equals(GetString(payload, "mode"), "global", StringComparison.OrdinalIgnoreCase) ? "global" : "rule";
            next.SubscriptionUrl = GetString(payload, "subscriptionUrl").Trim();
            next.SelectedNodeId = GetString(payload, "selectedNodeId");

            var port = GetInt32(payload, "mixedPort");
            if (port is > 0 and < 65536 && port != next.MixedPort)
            {
                next.MixedPort = port;
            }

            if (payload.TryGetProperty("nodes", out var nodesElement) && nodesElement.ValueKind == JsonValueKind.Array)
            {
                var existing = proxyConfig.Nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
                var list = new List<ProxyNode>();
                foreach (var item in nodesElement.EnumerateArray())
                {
                    var id = GetString(item, "id");
                    var node = existing.TryGetValue(id, out var stored) ? stored.Clone() : new ProxyNode();
                    if (id.Length > 0)
                    {
                        node.Id = id;
                    }

                    node.Name = GetString(item, "name").Trim();
                    node.Type = NormalizeNodeType(GetString(item, "type"));
                    node.Server = GetString(item, "server").Trim();
                    var nodePort = GetInt32(item, "port");
                    if (nodePort is > 0 and < 65536)
                    {
                        node.Port = nodePort;
                    }

                    var password = GetString(item, "password");
                    if (password.Length > 0)
                    {
                        node.Password = password;
                    }

                    var uuid = GetString(item, "uuid");
                    if (uuid.Length > 0)
                    {
                        node.Uuid = uuid;
                    }

                    node.Cipher = GetString(item, "cipher") is { Length: > 0 } cipher ? cipher : node.Cipher;
                    node.Security = GetString(item, "security") is { Length: > 0 } security ? security : node.Security;
                    node.AlterId = GetInt32(item, "alterId");
                    node.Flow = GetString(item, "flow").Trim();
                    node.Network = GetString(item, "network") is { Length: > 0 } network ? network : "tcp";
                    node.Path = GetString(item, "path").Trim();
                    node.Host = GetString(item, "host").Trim();
                    node.ServiceName = GetString(item, "serviceName").Trim();
                    node.Tls = GetBool(item, "tls");
                    node.Insecure = GetBool(item, "insecure");
                    node.Sni = GetString(item, "sni").Trim();
                    node.Alpn = GetString(item, "alpn").Trim();
                    node.Fingerprint = GetString(item, "fingerprint").Trim();
                    node.PublicKey = GetString(item, "publicKey").Trim();
                    node.ShortId = GetString(item, "shortId").Trim();
                    node.UpMbps = GetInt32(item, "upMbps");
                    node.DownMbps = GetInt32(item, "downMbps");
                    node.Obfs = GetString(item, "obfs").Trim();
                    node.ObfsPassword = GetString(item, "obfsPassword");
                    node.RawJson = GetString(item, "rawJson");

                    if (node.Server.Length == 0 && node.RawJson.Length == 0)
                    {
                        continue;
                    }

                    if (node.Port <= 0 && node.RawJson.Length == 0)
                    {
                        throw new InvalidDataException($"节点「{node.DisplayName}」缺少端口。");
                    }

                    if (node.RawJson.Length > 0)
                    {
                        try
                        {
                            using var _ = JsonDocument.Parse(node.RawJson);
                        }
                        catch (JsonException)
                        {
                            throw new InvalidDataException($"节点「{node.DisplayName}」的自定义 JSON 不是合法 JSON。");
                        }
                    }

                    list.Add(node);
                }

                next.Nodes = list;
            }

            proxyConfig = next;
            proxyStore.Save(next);

            if (next.Enabled && next.TunEnabled && !IsElevated())
            {
                Send("net.notice", new { level = "warn", message = "TUN 模式需要以管理员身份运行，否则内核会启动失败。" });
            }

            if (!next.Enabled)
            {
                if (singBox.IsRunning)
                {
                    await singBox.StopAsync();
                }
            }
            else if (singBox.IsRunning)
            {
                await singBox.RestartAsync();
            }
            else
            {
                await singBox.StartAsync(next);
            }

            Send("proxy.state", ProxyPayload());
            Send("proxy.saved", new { message = "代理配置已保存" });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Saving proxy configuration failed: {exception}");
            Send("error", new { message = exception.Message });
        }
    }

    private async Task ToggleProxyAsync(bool enabled)
    {
        try
        {
            proxyConfig.Enabled = enabled;
            proxyStore.Save(proxyConfig);
            if (enabled)
            {
                if (!singBox.IsRunning)
                {
                    await singBox.StartAsync(proxyConfig);
                }
            }
            else if (singBox.IsRunning)
            {
                await singBox.StopAsync();
            }

            Send("proxy.state", ProxyPayload());
        }
        catch (Exception exception)
        {
            Send("error", new { message = exception.Message });
        }
    }

    private async Task RestartProxyAsync()
    {
        try
        {
            if (singBox.IsRunning)
            {
                await singBox.RestartAsync();
            }
            else
            {
                proxyConfig.Enabled = true;
                proxyStore.Save(proxyConfig);
                await singBox.StartAsync(proxyConfig);
            }

            Send("proxy.state", ProxyPayload());
        }
        catch (Exception exception)
        {
            Send("error", new { message = exception.Message });
        }
    }

    private async Task SelectProxyNodeAsync(string nodeId)
    {
        if (proxyConfig.FindNode(nodeId) is null)
        {
            Send("error", new { message = "节点不存在。" });
            return;
        }

        proxyConfig.SelectedNodeId = nodeId;
        proxyStore.Save(proxyConfig);
        if (singBox.IsRunning)
        {
            await singBox.SelectNodeAsync(nodeId);
        }

        Send("proxy.state", ProxyPayload());
    }

    private async Task TestProxyDelaysAsync()
    {
        if (!singBox.IsRunning)
        {
            Send("proxy.delays", new { delays = new Dictionary<string, int>(), message = "代理未运行，先启动再测速。" });
            return;
        }

        Send("proxy.delays", new { pending = true, message = "正在测试节点延迟…" });
        try
        {
            var tested = 0;
            var total = proxyConfig.Nodes.Count;
            var delays = await singBox.TestDelaysAsync((nodeId, delay) =>
            {
                var done = Interlocked.Increment(ref tested);
                // Push each result immediately so the list fills in instead of appearing frozen.
                Send("proxy.delays", new
                {
                    delays = new Dictionary<string, int> { [nodeId] = delay },
                    partial = true,
                    message = $"正在测试节点延迟… {done}/{total}"
                });
            });
            Send("proxy.delays", new { delays });
        }
        catch (Exception exception)
        {
            Send("proxy.delays", new { delays = new Dictionary<string, int>(), message = exception.Message });
        }
    }

    private async Task ImportProxyLinksAsync(string text, string url)
    {
        try
        {
            List<ProxyNode> parsed;
            List<string> ignored;
            if (!string.IsNullOrWhiteSpace(url))
            {
                (parsed, ignored) = await FetchSubscriptionAsync(url.Trim());
            }
            else
            {
                parsed = ProxyLinkParser.ParseMany(text, out ignored);
            }

            if (parsed.Count == 0)
            {
                var schemes = ignored.Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
                Send("proxy.imported", new
                {
                    added = 0,
                    skipped = 0,
                    message = schemes.Length > 0
                        ? $"没有解析到可用节点，订阅里的 {string.Join(" / ", schemes)} 协议暂不支持。"
                        : "没有解析到可用节点，请检查链接或订阅格式。"
                });
                return;
            }

            var existing = proxyConfig.Nodes
                .Select(DuplicateKey)
                .ToHashSet();
            var added = 0;
            var skipped = 0;
            foreach (var node in parsed)
            {
                if (!existing.Add(DuplicateKey(node)))
                {
                    skipped++;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(node.Source))
                {
                    node.Source = string.IsNullOrWhiteSpace(url) ? "粘贴导入" : "订阅";
                }

                proxyConfig.Nodes.Add(node);
                added++;
            }

            if (added > 0 && string.IsNullOrEmpty(proxyConfig.SelectedNodeId))
            {
                proxyConfig.SelectedNodeId = proxyConfig.Nodes[0].Id;
            }

            // Remember the subscription so the field is still filled in next launch.
            if (!string.IsNullOrWhiteSpace(url))
            {
                proxyConfig.SubscriptionUrl = url.Trim();
            }

            proxyStore.Save(proxyConfig);
            if (singBox.IsRunning)
            {
                await singBox.RestartAsync();
            }

            Send("proxy.imported", new
            {
                added,
                skipped,
                message = added > 0
                    ? $"已导入 {added} 个节点" + (skipped > 0 ? $"，跳过 {skipped} 个重复" : string.Empty)
                    : "全部节点都已存在，没有新增。"
            });
            Send("proxy.state", ProxyPayload());
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Importing proxy nodes failed: {exception}");
            Send("proxy.imported", new { added = 0, skipped = 0, message = $"导入失败：{exception.Message}" });
        }
    }

    /// <summary>
    /// Identity used for de-duplication. A single host:port can legitimately carry several nodes
    /// (CDN entries differ by ws path / Host header / SNI), so those fields are part of the key.
    /// </summary>
    private static string DuplicateKey(ProxyNode node)
        => $"{node.Type}|{node.Server}|{node.Port}|{node.Path}|{node.Host}|{node.Sni}|{node.ServiceName}|{node.Uuid}"
            .ToLowerInvariant();

    /// <summary>
    /// Downloads a subscription. Providers answer with different documents depending on the
    /// User-Agent, and the sing-box flavour is the richest one (single file, anytls included),
    /// so try that first and fall back to a neutral agent for plain share-link lists.
    /// </summary>
    private static async Task<(List<ProxyNode> Nodes, List<string> Ignored)> FetchSubscriptionAsync(string url)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        foreach (var agent in SubscriptionUserAgents)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", agent);
                using var response = await client.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync();
                var nodes = ProxyLinkParser.ParseMany(body, out var ignored);
                if (nodes.Count > 0)
                {
                    return (nodes, ignored);
                }

                if (agent == SubscriptionUserAgents[^1])
                {
                    return (nodes, ignored);
                }
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Fetching subscription with agent '{agent}' failed: {exception.Message}");
                if (agent == SubscriptionUserAgents[^1])
                {
                    throw;
                }
            }
        }

        return ([], []);
    }

    private async Task DeleteProxyNodeAsync(string nodeId)
    {
        var node = proxyConfig.FindNode(nodeId);
        if (node is null)
        {
            return;
        }

        proxyConfig.Nodes.Remove(node);
        if (string.Equals(proxyConfig.SelectedNodeId, nodeId, StringComparison.OrdinalIgnoreCase))
        {
            proxyConfig.SelectedNodeId = proxyConfig.Nodes.FirstOrDefault()?.Id ?? string.Empty;
        }

        proxyStore.Save(proxyConfig);
        if (singBox.IsRunning)
        {
            await singBox.RestartAsync();
        }

        Send("proxy.state", ProxyPayload());
    }

    private void DeleteProxyNode(string nodeId) => _ = DeleteProxyNodeAsync(nodeId);

    private static string NormalizeNodeType(string type) => type switch
    {
        "shadowsocks" or "ss" => "shadowsocks",
        "vmess" => "vmess",
        "vless" => "vless",
        "trojan" => "trojan",
        "anytls" => "anytls",
        "hysteria2" or "hy2" => "hysteria2",
        "tuic" => "tuic",
        "socks" or "socks5" => "socks",
        "http" => "http",
        "raw" => "raw",
        _ => "shadowsocks"
    };

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /* ---------- /compact 上下文压缩 ---------- */
}
