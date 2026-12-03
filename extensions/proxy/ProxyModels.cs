using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>
/// Everything the user can configure for the bundled sing-box core. Kept in its own
/// file (proxy.json) so the encrypted chat settings schema stays untouched.
/// </summary>
internal sealed class ProxyConfig
{
    public bool Enabled { get; set; }
    public bool AutoStart { get; set; } = true;
    public int MixedPort { get; set; } = 7890;
    public bool AllowLan { get; set; }
    public string Mode { get; set; } = "rule";
    public bool TunEnabled { get; set; }

    /// <summary>Point the Windows per-user proxy at the mixed port while the core runs.</summary>
    public bool UseSystemProxy { get; set; } = true;

    public string SelectedNodeId { get; set; } = string.Empty;
    public List<ProxyNode> Nodes { get; set; } = [];
    public string SubscriptionUrl { get; set; } = string.Empty;

    public ProxyNode? FindNode(string? id) => id is null
        ? null
        : Nodes.FirstOrDefault(node => string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase));

    public ProxyConfig Clone() => new()
    {
        Enabled = Enabled,
        AutoStart = AutoStart,
        MixedPort = MixedPort,
        AllowLan = AllowLan,
        Mode = Mode,
        TunEnabled = TunEnabled,
        UseSystemProxy = UseSystemProxy,
        SelectedNodeId = SelectedNodeId,
        SubscriptionUrl = SubscriptionUrl,
        Nodes = Nodes.Select(node => node.Clone()).ToList()
    };
}

internal sealed class ProxyNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;

    /// <summary>shadowsocks | vmess | vless | trojan | anytls | hysteria2 | tuic | socks | http | raw</summary>
    public string Type { get; set; } = "shadowsocks";

    public string Server { get; set; } = string.Empty;
    public int Port { get; set; }
    public string Password { get; set; } = string.Empty;
    public string Uuid { get; set; } = string.Empty;
    public string Cipher { get; set; } = "aes-128-gcm";

    // vmess / vless
    public string Security { get; set; } = "auto";
    public int AlterId { get; set; }
    public string Flow { get; set; } = string.Empty;

    // transport
    public string Network { get; set; } = "tcp";
    public string Path { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;

    // tls / reality / utls
    public bool Tls { get; set; }
    public bool Insecure { get; set; }
    public string Sni { get; set; } = string.Empty;
    public string Alpn { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string ShortId { get; set; } = string.Empty;

    // hysteria2 / tuic
    public int UpMbps { get; set; }
    public int DownMbps { get; set; }
    public string Obfs { get; set; } = string.Empty;
    public string ObfsPassword { get; set; } = string.Empty;

    /// <summary>Escape hatch: a complete sing-box outbound object pasted by the user.</summary>
    public string RawJson { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? (string.IsNullOrWhiteSpace(Server) ? Type : $"{Server}:{Port}")
        : Name;

    public string TypeLabel => Type switch
    {
        "shadowsocks" => "SS",
        "vmess" => "VMess",
        "vless" => "VLESS",
        "trojan" => "Trojan",
        "anytls" => "AnyTLS",
        "hysteria2" => "HY2",
        "tuic" => "TUIC",
        "socks" => "SOCKS",
        "http" => "HTTP",
        "raw" => "自定义",
        _ => Type.ToUpperInvariant()
    };

    public ProxyNode Clone()
    {
        var copy = (ProxyNode)MemberwiseClone();
        return copy;
    }
}

/// <summary>
/// Parses share links (ss / vmess / vless / trojan / anytls / hysteria2 / tuic / socks / http),
/// base64 link lists, sing-box JSON configs and Clash style subscriptions.
/// </summary>
internal static class ProxyLinkParser
{
    public static List<ProxyNode> ParseMany(string text) => ParseMany(text, out _);

    /// <summary>
    /// Auto-detects the subscription payload format. Providers serve different documents depending on
    /// the User-Agent (share links for generic clients, a whole sing-box config for sing-box), so every
    /// known shape has to be accepted here.
    /// </summary>
    public static List<ProxyNode> ParseMany(string text, out List<string> ignoredSchemes)
    {
        var nodes = new List<ProxyNode>();
        ignoredSchemes = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return nodes;
        }

        var candidate = text.Trim().Trim('\uFEFF');

        // 1) sing-box / generic JSON config document.
        if (candidate.StartsWith('{'))
        {
            nodes.AddRange(ParseSingBoxConfig(candidate));
            if (nodes.Count > 0)
            {
                return nodes;
            }
        }

        // 2) Clash / Clash.Meta YAML subscription. The document may contain "https://" inside
        //    geox-url or dns settings, so detection keys off the proxies section instead.
        if (!candidate.Contains("://", StringComparison.Ordinal) || HasProxiesSection(candidate))
        {
            nodes.AddRange(ClashSubscriptionParser.Parse(candidate));
            if (nodes.Count > 0)
            {
                return nodes;
            }
        }

        // 3) Base64 of a newline separated link list (the most common subscription shape).
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            var decoded = TryDecodeBase64(candidate.Replace("\r", string.Empty).Replace("\n", string.Empty));
            if (decoded is not null)
            {
                candidate = decoded;
            }
        }

        // 4) Plain link list.
        foreach (var rawLine in candidate.Split('\n'))
        {
            var line = rawLine.Trim().Trim('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var node = TryParse(line);
            if (node is not null)
            {
                nodes.Add(node);
                continue;
            }

            var scheme = SchemeOf(line);
            if (scheme.Length > 0)
            {
                ignoredSchemes.Add(scheme);
            }
        }

        return nodes;
    }

    private static bool HasProxiesSection(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (line.Trim().Equals("proxies:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string SchemeOf(string line)    {
        var index = line.IndexOf("://", StringComparison.Ordinal);
        if (index <= 0)
        {
            return string.Empty;
        }

        var scheme = line[..index].Trim().ToLowerInvariant();
        return scheme.All(character => char.IsLetterOrDigit(character) || character is '+' or '-' or '.') ? scheme : string.Empty;
    }

    public static ProxyNode? TryParse(string line)
    {
        try
        {
            var value = line.Trim();
            if (value.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseShadowsocks(value[5..]);
            }

            if (value.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseVmess(value[8..]);
            }

            if (value.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "trojan", value[9..]);
            }

            if (value.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "vless", value[8..]);
            }

            if (value.StartsWith("anytls://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "anytls", value[9..]);
            }

            if (value.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "hysteria2", value[12..]);
            }

            if (value.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "hysteria2", value[6..]);
            }

            if (value.StartsWith("tuic://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "tuic", value[7..]);
            }

            if (value.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("socks://", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUriStyle(Uri.UnescapeDataString(value), "socks", value[(value.IndexOf("://", StringComparison.Ordinal) + 3)..]);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static ProxyNode ParseShadowsocks(string rest)
    {
        var name = string.Empty;
        var hash = rest.IndexOf('#');
        if (hash >= 0)
        {
            name = Uri.UnescapeDataString(rest[(hash + 1)..]);
            rest = rest[..hash];
        }

        var query = string.Empty;
        var question = rest.IndexOf('?');
        if (question >= 0)
        {
            query = rest[(question + 1)..];
            rest = rest[..question];
        }

        string userinfo;
        string hostPort;
        var at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            userinfo = rest[..at];
            hostPort = rest[(at + 1)..];
        }
        else
        {
            var decoded = TryDecodeBase64(rest) ?? throw new FormatException("ss link payload is not base64");
            var inner = decoded.LastIndexOf('@');
            if (inner < 0)
            {
                throw new FormatException("ss link has no host");
            }

            userinfo = decoded[..inner];
            hostPort = decoded[(inner + 1)..];
        }

        string method;
        string password;
        if (userinfo.Contains(':'))
        {
            var parts = userinfo.Split(':', 2);
            method = parts[0];
            password = Uri.UnescapeDataString(parts[1]);
        }
        else
        {
            var decoded = TryDecodeBase64(userinfo) ?? throw new FormatException("ss credentials are not base64");
            var parts = decoded.Split(':', 2);
            if (parts.Length != 2)
            {
                throw new FormatException("ss credentials are malformed");
            }

            method = parts[0];
            password = parts[1];
        }

        var (host, port) = SplitHostPort(hostPort);
        var node = new ProxyNode
        {
            Type = "shadowsocks",
            Name = string.IsNullOrWhiteSpace(name) ? $"{host}:{port}" : name,
            Server = host,
            Port = port,
            Cipher = method,
            Password = password
        };

        var parameters = ParseQuery(query);
        if (parameters.TryGetValue("plugin", out var plugin) && !string.IsNullOrWhiteSpace(plugin))
        {
            node.Source = $"plugin:{plugin}";
        }

        return node;
    }

    private static ProxyNode? ParseVmess(string payload)
    {
        var decoded = TryDecodeBase64(payload);
        if (decoded is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(decoded);
        var root = document.RootElement;
        string Text(params string[] names)
        {
            foreach (var name in names)
            {
                if (!root.TryGetProperty(name, out var value))
                {
                    continue;
                }

                return value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString() ?? string.Empty,
                    JsonValueKind.Number => value.ToString(),
                    _ => string.Empty
                };
            }

            return string.Empty;
        }

        var host = Text("add");
        var portText = Text("port");
        if (host.Length == 0 || !int.TryParse(portText, out var port) || port <= 0)
        {
            return null;
        }

        var network = Text("net");
        var tls = Text("tls");
        var node = new ProxyNode
        {
            Type = "vmess",
            Server = host,
            Port = port,
            Uuid = Text("id"),
            AlterId = int.TryParse(Text("aid"), out var aid) ? aid : 0,
            Security = string.IsNullOrWhiteSpace(Text("scy")) ? "auto" : Text("scy"),
            Network = string.IsNullOrWhiteSpace(network) ? "tcp" : network,
            Path = Text("path"),
            Host = Text("host"),
            Sni = Text("sni"),
            Tls = tls.Equals("tls", StringComparison.OrdinalIgnoreCase) || tls == "1" || tls == "true",
            Fingerprint = Text("fp")
        };
        node.Name = string.IsNullOrWhiteSpace(Text("ps")) ? $"{host}:{port}" : Text("ps");
        if (node.Sni.Length == 0 && node.Host.Length > 0)
        {
            node.Sni = node.Host;
        }

        return node;
    }

    private static ProxyNode? ParseUriStyle(string line, string type, string rest)
    {
        var hash = rest.IndexOf('#');
        var name = string.Empty;
        if (hash >= 0)
        {
            name = Uri.UnescapeDataString(rest[(hash + 1)..]);
            rest = rest[..hash];
        }

        var query = string.Empty;
        var question = rest.IndexOf('?');
        if (question >= 0)
        {
            query = rest[(question + 1)..];
            rest = rest[..question];
        }

        var at = rest.LastIndexOf('@');
        if (at < 0)
        {
            return null;
        }

        var credentials = Uri.UnescapeDataString(rest[..at].TrimStart('/'));
        var (host, port) = SplitHostPort(rest[(at + 1)..]);
        if (host.Length == 0 || port <= 0)
        {
            return null;
        }

        var parameters = ParseQuery(query);
        string Param(string key) => parameters.TryGetValue(key, out var value) ? value : string.Empty;

        var node = new ProxyNode
        {
            Type = type,
            Server = host,
            Port = port,
            Name = string.IsNullOrWhiteSpace(name) ? $"{host}:{port}" : name,
            Network = Param("type") is { Length: > 0 } network ? network : "tcp",
            Path = Param("path"),
            Host = Param("host"),
            Sni = Param("sni") is { Length: > 0 } sni ? sni : Param("peer"),
            ServiceName = Param("serviceName"),
            Flow = Param("flow"),
            Fingerprint = Param("fp"),
            PublicKey = Param("pbk"),
            ShortId = Param("sid"),
            Alpn = Param("alpn"),
            Insecure = Param("allowInsecure") == "1" || Param("insecure") == "1",
            Obfs = Param("obfs"),
            ObfsPassword = Param("obfs-password"),
            Tls = type is "trojan" or "hysteria2" or "tuic" or "anytls"
        };

        var security = Param("security");
        if (security.Equals("tls", StringComparison.OrdinalIgnoreCase) || security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            node.Tls = true;
        }

        if (security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            node.Fingerprint = node.Fingerprint.Length > 0 ? node.Fingerprint : "chrome";
        }

        if (node.Sni.Length == 0 && node.Host.Length > 0)
        {
            node.Sni = node.Host;
        }

        switch (type)
        {
            case "vless":
                node.Uuid = credentials;
                break;
            case "tuic":
            {
                var parts = credentials.Split(':', 2);
                node.Uuid = parts[0];
                node.Password = parts.Length > 1 ? parts[1] : string.Empty;
                break;
            }
            default:
                node.Password = credentials;
                break;
        }

        if (int.TryParse(Param("upmbps"), out var up))
        {
            node.UpMbps = up;
        }

        if (int.TryParse(Param("downmbps"), out var down))
        {
            node.DownMbps = down;
        }

        return node;
    }

    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return map;
        }

        foreach (var pair in query.Split('&'))
        {
            if (pair.Length == 0)
            {
                continue;
            }

            var index = pair.IndexOf('=');
            if (index < 0)
            {
                map[Uri.UnescapeDataString(pair)] = string.Empty;
            }
            else
            {
                map[Uri.UnescapeDataString(pair[..index])] = Uri.UnescapeDataString(pair[(index + 1)..]);
            }
        }

        return map;
    }

    internal static (string Host, int Port) SplitHostPort(string value)
    {
        var text = value.Trim().TrimEnd('/');
        if (text.StartsWith('['))
        {
            var end = text.IndexOf(']');
            if (end > 0)
            {
                var host6 = text[1..end];
                var after = text[(end + 1)..].TrimStart(':');
                return (host6, int.TryParse(after, out var port6) ? port6 : 0);
            }
        }

        var colon = text.LastIndexOf(':');
        if (colon <= 0)
        {
            return (text, 0);
        }

        return int.TryParse(text[(colon + 1)..], out var port)
            ? (text[..colon], port)
            : (text, 0);
    }

    /// <summary>
    /// Extracts proxy outbounds from a sing-box config document. Providers that recognise the
    /// sing-box User-Agent answer with a full config, which is the only document that carries
    /// every node (anytls included).
    /// </summary>
    public static List<ProxyNode> ParseSingBoxConfig(string json)
    {
        var nodes = new List<ProxyNode>();
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["outbounds"] is not JsonArray outbounds)
            {
                return nodes;
            }

            foreach (var item in outbounds)
            {
                if (item is not JsonObject outbound)
                {
                    continue;
                }

                var node = FromSingBoxOutbound(outbound);
                if (node is not null)
                {
                    nodes.Add(node);
                }
            }
        }
        catch
        {
            // Not a sing-box document - the caller falls back to the link parsers.
        }

        return nodes;
    }

    private static ProxyNode? FromSingBoxOutbound(JsonObject outbound)
    {
        var type = Text(outbound, "type").ToLowerInvariant();
        var server = Text(outbound, "server");
        var port = Int(outbound, "server_port");
        if (port <= 0)
        {
            port = Int(outbound, "port");
        }

        if (server.Length == 0 || port <= 0)
        {
            return null;
        }

        ProxyNode? node = type switch
        {
            "shadowsocks" => new ProxyNode
            {
                Type = "shadowsocks",
                Cipher = Text(outbound, "method") is { Length: > 0 } method ? method : "aes-128-gcm",
                Password = Text(outbound, "password")
            },
            "vmess" => new ProxyNode
            {
                Type = "vmess",
                Uuid = Text(outbound, "uuid"),
                Security = Text(outbound, "security") is { Length: > 0 } security ? security : "auto",
                AlterId = Int(outbound, "alter_id")
            },
            "vless" => new ProxyNode
            {
                Type = "vless",
                Uuid = Text(outbound, "uuid"),
                Flow = Text(outbound, "flow")
            },
            "trojan" => new ProxyNode { Type = "trojan", Password = Text(outbound, "password") },
            "anytls" => new ProxyNode { Type = "anytls", Password = Text(outbound, "password") },
            "hysteria2" or "hy2" => new ProxyNode
            {
                Type = "hysteria2",
                Password = Text(outbound, "password"),
                UpMbps = Int(outbound, "up_mbps"),
                DownMbps = Int(outbound, "down_mbps")
            },
            "tuic" => new ProxyNode
            {
                Type = "tuic",
                Uuid = Text(outbound, "uuid"),
                Password = Text(outbound, "password")
            },
            "socks" => new ProxyNode
            {
                Type = "socks",
                Uuid = Text(outbound, "username"),
                Password = Text(outbound, "password")
            },
            "http" => new ProxyNode
            {
                Type = "http",
                Uuid = Text(outbound, "username"),
                Password = Text(outbound, "password")
            },
            _ => null
        };

        if (node is null)
        {
            return null;
        }

        node.Server = server;
        node.Port = port;
        node.Name = Text(outbound, "tag") is { Length: > 0 } tag ? tag : $"{server}:{port}";

        if (node.Type == "hysteria2" && outbound["obfs"] is JsonObject obfs)
        {
            node.Obfs = Text(obfs, "type");
            node.ObfsPassword = Text(obfs, "password");
        }

        var requiresTls = node.Type is "trojan" or "anytls" or "hysteria2" or "tuic";
        if (outbound["tls"] is JsonObject tls)
        {
            node.Tls = Flag(tls, "enabled") || requiresTls;
            node.Insecure = Flag(tls, "insecure");
            node.Sni = Text(tls, "server_name");

            if (tls["alpn"] is JsonArray alpn)
            {
                node.Alpn = string.Join(',', alpn
                    .Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty)
                    .Where(text => text.Length > 0));
            }

            if (tls["utls"] is JsonObject utls && Flag(utls, "enabled"))
            {
                node.Fingerprint = Text(utls, "fingerprint");
            }

            if (tls["reality"] is JsonObject reality && Flag(reality, "enabled"))
            {
                node.PublicKey = Text(reality, "public_key");
                node.ShortId = Text(reality, "short_id");
            }
        }
        else if (requiresTls)
        {
            node.Tls = true;
        }

        if (outbound["transport"] is JsonObject transport)
        {
            node.Network = Text(transport, "type") is { Length: > 0 } network ? network : "tcp";
            node.Path = Text(transport, "path");
            node.ServiceName = Text(transport, "service_name");
            if (transport["headers"] is JsonObject headers)
            {
                node.Host = Text(headers, "Host") is { Length: > 0 } host ? host : Text(headers, "host");
            }
            else if (transport["host"] is JsonArray hosts)
            {
                node.Host = string.Join(',', hosts
                    .Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty)
                    .Where(text => text.Length > 0));
            }
        }

        if (node.Sni.Length == 0 && node.Host.Length > 0)
        {
            node.Sni = node.Host;
        }

        return node;
    }

    internal static string Text(JsonObject? obj, string key)
    {
        if (obj is null || obj[key] is not JsonValue value)
        {
            return string.Empty;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return text;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag ? "true" : "false";
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        return value.TryGetValue<double>(out var real) ? real.ToString(CultureInfo.InvariantCulture) : string.Empty;
    }

    internal static int Int(JsonObject? obj, string key)
        => int.TryParse(Text(obj, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    internal static bool Flag(JsonObject? obj, string key)
        => Text(obj, key).Equals("true", StringComparison.OrdinalIgnoreCase) || Text(obj, key) == "1";

    internal static string? TryDecodeBase64(string value)
    {
        var text = value.Trim().Replace('-', '+').Replace('_', '/');
        switch (text.Length % 4)
        {
            case 2: text += "=="; break;
            case 3: text += "="; break;
            case 1: return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(text);
            var decoded = Encoding.UTF8.GetString(bytes);
            return decoded.All(character => character is >= ' ' or '\n' or '\r' or '\t') ? decoded : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Minimal reader for the "proxies:" section of Clash / Clash.Meta subscriptions. Only the fields
/// sing-box needs are mapped; everything else in the document is ignored on purpose.
/// </summary>
internal static class ClashSubscriptionParser
{
    public static List<ProxyNode> Parse(string yaml)
    {
        var nodes = new List<ProxyNode>();
        try
        {
            foreach (var block in ReadProxyBlocks(yaml))
            {
                var trimmed = block.TrimStart();
                var entry = trimmed.StartsWith('{')
                    ? ParseFlowBlock(block)
                    : ParseIndentBlock(block);

                if (entry.Count == 0)
                {
                    continue;
                }

                var node = ToNode(entry);
                if (node is not null)
                {
                    nodes.Add(node);
                }
            }
        }
        catch
        {
            // Malformed YAML must never take the importer down; other formats still get a chance.
        }

        return nodes;
    }

    private static List<string> ReadProxyBlocks(string yaml)
    {
        var lines = yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var start = -1;
        for (var index = 0; index < lines.Length; index++)
        {
            if (lines[index].Trim().Equals("proxies:", StringComparison.OrdinalIgnoreCase))
            {
                start = index + 1;
                break;
            }
        }

        var blocks = new List<string>();
        if (start < 0)
        {
            return blocks;
        }

        StringBuilder? current = null;
        for (var index = start; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var indent = line.Length - line.TrimStart().Length;
            var trimmed = line.TrimStart();
            if (indent == 0 && !trimmed.StartsWith('-'))
            {
                break;
            }

            if (trimmed.StartsWith('-'))
            {
                if (current is not null)
                {
                    blocks.Add(current.ToString());
                }

                current = new StringBuilder();
                current.Append(new string(' ', indent)).Append(trimmed[1..].TrimStart()).Append('\n');
            }
            else if (current is not null)
            {
                current.Append(line).Append('\n');
            }
        }

        if (current is not null)
        {
            blocks.Add(current.ToString());
        }

        return blocks;
    }

    /// <summary>Handles the compact "type: ss, server: ..., port: 443" form Clash.Meta emits.</summary>
    private static Dictionary<string, string> ParseFlowBlock(string block)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = block.IndexOf('{');
        if (start < 0)
        {
            return map;
        }

        var index = start;
        ParseFlowMap(block, ref index, string.Empty, map);
        return map;
    }

    private static void ParseFlowMap(string text, ref int index, string prefix, Dictionary<string, string> map)
    {
        if (index < text.Length && text[index] == '{')
        {
            index++;
        }

        while (index < text.Length)
        {
            SkipSpaces(text, ref index);
            if (index >= text.Length)
            {
                return;
            }

            if (text[index] is '}' or ',')
            {
                index++;
                continue;
            }

            var key = ReadScalar(text, ref index, ':');
            SkipSpaces(text, ref index);
            if (index < text.Length && text[index] == ':')
            {
                index++;
            }

            SkipSpaces(text, ref index);
            if (key.Length == 0)
            {
                if (index < text.Length)
                {
                    index++;
                }

                continue;
            }

            var path = prefix.Length == 0 ? key : $"{prefix}.{key}";
            if (index < text.Length && text[index] == '{')
            {
                ParseFlowMap(text, ref index, path, map);
            }
            else if (index < text.Length && text[index] == '[')
            {
                map[path] = ReadFlowList(text, ref index);
            }
            else
            {
                map[path] = ReadScalar(text, ref index, ',', '}');
            }
        }
    }

    private static string ReadFlowList(string text, ref int index)
    {
        if (index < text.Length && text[index] == '[')
        {
            index++;
        }

        var items = new List<string>();
        while (index < text.Length)
        {
            SkipSpaces(text, ref index);
            if (index >= text.Length)
            {
                break;
            }

            if (text[index] is ']' or ',')
            {
                if (text[index] == ']')
                {
                    index++;
                    break;
                }

                index++;
                continue;
            }

            var item = ReadScalar(text, ref index, ',', ']');
            if (item.Length > 0)
            {
                items.Add(item);
            }
        }

        return string.Join(',', items);
    }

    /// <summary>Handles the classic indented block form.</summary>
    private static Dictionary<string, string> ParseIndentBlock(string block)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var prefixes = new List<(int Indent, string Key)>();
        foreach (var rawLine in block.Split('\n'))
        {
            if (rawLine.Trim().Length == 0 || rawLine.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var indent = rawLine.Length - rawLine.TrimStart().Length;
            var content = rawLine.Trim();
            while (prefixes.Count > 0 && prefixes[^1].Indent >= indent)
            {
                prefixes.RemoveAt(prefixes.Count - 1);
            }

            if (content.StartsWith('-'))
            {
                var item = content[1..].Trim();
                if (item.Length == 0)
                {
                    continue;
                }

                var listKey = prefixes.Count > 0 ? prefixes[^1].Key : string.Empty;
                if (listKey.Length > 0)
                {
                    map[listKey] = map.TryGetValue(listKey, out var existing) && existing.Length > 0
                        ? $"{existing},{item}"
                        : item;
                }

                continue;
            }

            var separator = content.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            var key = content[..separator].Trim();
            var value = content[(separator + 1)..].Trim();
            var path = prefixes.Count > 0 ? $"{prefixes[^1].Key}.{key}" : key;
            if (value.Length == 0)
            {
                prefixes.Add((indent, path));
                continue;
            }

            map[path] = Unquote(value);
        }

        return map;
    }

    private static void SkipSpaces(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }
    }

    private static string ReadScalar(string text, ref int index, params char[] stops)
    {
        SkipSpaces(text, ref index);
        if (index < text.Length && text[index] is '\'' or '"')
        {
            var quote = text[index++];
            var builder = new StringBuilder();
            while (index < text.Length)
            {
                var character = text[index];
                if (character == '\\' && index + 1 < text.Length)
                {
                    builder.Append(text[index + 1]);
                    index += 2;
                    continue;
                }

                index++;
                if (character == quote)
                {
                    break;
                }

                builder.Append(character);
            }

            return builder.ToString().Trim();
        }

        var begin = index;
        while (index < text.Length && Array.IndexOf(stops, text[index]) < 0)
        {
            index++;
        }

        return Unquote(text[begin..index].Trim());
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == value[^1] && value[0] is '\'' or '"')
        {
            return value[1..^1];
        }

        return value;
    }

    private static ProxyNode? ToNode(Dictionary<string, string> entry)
    {
        string Get(params string[] keys)
        {
            foreach (var key in keys)
            {
                if (entry.TryGetValue(key, out var value) && value.Length > 0 && !value.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }

            return string.Empty;
        }

        var type = Get("type").ToLowerInvariant();
        var server = Get("server");
        if (!int.TryParse(Get("port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port <= 0 || server.Length == 0)
        {
            return null;
        }

        ProxyNode? node = type switch
        {
            "ss" or "shadowsocks" => new ProxyNode
            {
                Type = "shadowsocks",
                Cipher = Get("cipher") is { Length: > 0 } cipher ? cipher : "aes-128-gcm",
                Password = Get("password")
            },
            "vmess" => new ProxyNode
            {
                Type = "vmess",
                Uuid = Get("uuid"),
                Security = Get("cipher") is { Length: > 0 } security ? security : "auto",
                AlterId = int.TryParse(Get("alterId", "alterid"), out var alterId) ? alterId : 0
            },
            "vless" => new ProxyNode { Type = "vless", Uuid = Get("uuid"), Flow = Get("flow") },
            "trojan" => new ProxyNode { Type = "trojan", Password = Get("password") },
            "anytls" => new ProxyNode { Type = "anytls", Password = Get("password") },
            "hysteria2" or "hy2" => new ProxyNode
            {
                Type = "hysteria2",
                Password = Get("password", "auth"),
                Obfs = Get("obfs"),
                ObfsPassword = Get("obfs-password"),
                UpMbps = int.TryParse(Get("up"), out var up) ? up : 0,
                DownMbps = int.TryParse(Get("down"), out var down) ? down : 0
            },
            "tuic" => new ProxyNode { Type = "tuic", Uuid = Get("uuid"), Password = Get("password") },
            "socks5" or "socks" => new ProxyNode { Type = "socks", Uuid = Get("username"), Password = Get("password") },
            "http" => new ProxyNode { Type = "http", Uuid = Get("username"), Password = Get("password") },
            _ => null
        };

        if (node is null)
        {
            return null;
        }

        node.Server = server;
        node.Port = port;
        node.Name = Get("name") is { Length: > 0 } name ? name : $"{server}:{port}";
        node.Network = Get("network", "net") is { Length: > 0 } network ? network : "tcp";
        node.Path = Get("ws-opts.path", "ws-path", "http-opts.path");
        node.Host = Get("ws-opts.headers.Host", "ws-opts.headers.host", "h2-opts.host", "host");
        node.ServiceName = Get("grpc-opts.grpc-service-name", "grpc-opts.service-name");
        node.Sni = Get("sni", "servername", "peer", "ws-opts.headers.Host");
        node.Alpn = Get("alpn");
        node.Fingerprint = Get("client-fingerprint");
        node.PublicKey = Get("reality-opts.public-key");
        node.ShortId = Get("reality-opts.short-id");
        node.Insecure = Get("skip-cert-verify").Equals("true", StringComparison.OrdinalIgnoreCase);
        node.Tls = Get("tls").Equals("true", StringComparison.OrdinalIgnoreCase)
            || type is "trojan" or "anytls" or "hysteria2" or "hy2" or "tuic"
            || Get("sni", "servername", "peer").Length > 0;
        return node;
    }
}

/// <summary>Builds a sing-box 1.11+ config document from the user's settings.</summary>
internal static class SingBoxConfigBuilder
{
    public static (string Json, Dictionary<string, string> Tags) Build(ProxyConfig config, string logPath, int clashPort, string secret)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var outbounds = new JsonArray();
        var nodeTags = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "proxy", "auto", "direct", "block" };

        foreach (var node in config.Nodes)
        {
            var tag = UniqueTag(node.DisplayName, used);
            var outbound = BuildOutbound(node, tag);
            if (outbound is null)
            {
                continue;
            }

            tags[node.Id] = tag;
            nodeTags.Add(tag);
            outbounds.Add(outbound);
        }

        if (nodeTags.Count > 0)
        {
            var auto = new JsonObject
            {
                ["type"] = "urltest",
                ["tag"] = "auto",
                ["outbounds"] = new JsonArray(nodeTags.Select(tag => (JsonNode)JsonValue.Create(tag)!).ToArray()),
                ["url"] = "https://www.gstatic.com/generate_204",
                ["interval"] = "3m",
                ["tolerance"] = 60
            };
            outbounds.Add(auto);

            var selectorMembers = new JsonArray { "auto" };
            foreach (var tag in nodeTags)
            {
                selectorMembers.Add(tag);
            }

            selectorMembers.Add("direct");

            var defaultTag = "auto";
            if (!string.IsNullOrEmpty(config.SelectedNodeId) && tags.TryGetValue(config.SelectedNodeId, out var selectedTag))
            {
                defaultTag = selectedTag;
            }

            outbounds.Add(new JsonObject
            {
                ["type"] = "selector",
                ["tag"] = "proxy",
                ["outbounds"] = selectorMembers,
                ["default"] = defaultTag
            });
        }

        outbounds.Add(new JsonObject { ["type"] = "direct", ["tag"] = "direct" });
        outbounds.Add(new JsonObject { ["type"] = "block", ["tag"] = "block" });

        var hasProxy = nodeTags.Count > 0;
        var inbound = new JsonObject
        {
            ["type"] = "mixed",
            ["tag"] = "mixed-in",
            ["listen"] = config.AllowLan ? "0.0.0.0" : "127.0.0.1",
            ["listen_port"] = config.MixedPort
        };

        var inbounds = new JsonArray { inbound };
        if (config.TunEnabled)
        {
            inbounds.Add(new JsonObject
            {
                ["type"] = "tun",
                ["tag"] = "tun-in",
                ["address"] = new JsonArray("172.19.0.1/30", "fdfe:dcba:9876::1/126"),
                ["mtu"] = 9000,
                ["auto_route"] = true,
                ["strict_route"] = true,
                ["stack"] = "mixed"
            });
        }

        var route = new JsonObject
        {
            ["auto_detect_interface"] = true,
            ["final"] = hasProxy ? "proxy" : "direct"
        };

        var rules = new JsonArray
        {
            new JsonObject
            {
                ["action"] = "route",
                ["ip_is_private"] = true,
                ["outbound"] = "direct"
            }
        };

        if (!string.Equals(config.Mode, "global", StringComparison.OrdinalIgnoreCase))
        {
            route["rules"] = rules;
        }

        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["level"] = "info",
                ["timestamp"] = true,
                ["output"] = logPath
            },
            ["experimental"] = new JsonObject
            {
                ["clash_api"] = new JsonObject
                {
                    ["external_controller"] = $"127.0.0.1:{clashPort}",
                    ["secret"] = secret,
                    ["default_mode"] = string.Equals(config.Mode, "global", StringComparison.OrdinalIgnoreCase) ? "global" : "rule"
                }
            },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["route"] = route
        };

        if (config.TunEnabled)
        {
            // sing-box 1.14 removed the legacy "address" string form; the typed form is required.
            root["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "https",
                        ["tag"] = "dns-remote",
                        ["server"] = "1.1.1.1",
                        ["detour"] = hasProxy ? "proxy" : "direct"
                    },
                    new JsonObject
                    {
                        ["type"] = "udp",
                        ["tag"] = "dns-local",
                        ["server"] = "223.5.5.5",
                        ["detour"] = "direct"
                    }
                },
                ["rules"] = new JsonArray
                {
                    new JsonObject { ["ip_is_private"] = true, ["server"] = "dns-local" }
                },
                ["final"] = "dns-remote",
                ["strategy"] = "prefer_ipv4"
            };

            // Required by sing-box 1.12+: outbounds without an explicit resolver need a default.
            route["default_domain_resolver"] = "dns-local";
        }

        return (root.ToJsonString(IndentedOptions), tags);
    }

    private static readonly JsonSerializerOptions IndentedOptions = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static JsonObject? BuildOutbound(ProxyNode node, string tag)
    {
        if (!string.IsNullOrWhiteSpace(node.RawJson))
        {
            var parsed = ParseRaw(node.RawJson, tag);
            if (parsed is not null)
            {
                return parsed;
            }
        }

        if (string.IsNullOrWhiteSpace(node.Server) || node.Port <= 0)
        {
            return null;
        }

        var outbound = new JsonObject
        {
            ["type"] = node.Type switch
            {
                "shadowsocks" => "shadowsocks",
                "vmess" => "vmess",
                "vless" => "vless",
                "trojan" => "trojan",
                "anytls" => "anytls",
                "hysteria2" => "hysteria2",
                "tuic" => "tuic",
                "socks" => "socks",
                "http" => "http",
                _ => "shadowsocks"
            },
            ["tag"] = tag,
            ["server"] = node.Server,
            ["server_port"] = node.Port
        };

        switch (node.Type)
        {
            case "shadowsocks":
                outbound["method"] = string.IsNullOrWhiteSpace(node.Cipher) ? "aes-128-gcm" : node.Cipher;
                outbound["password"] = node.Password;
                break;
            case "vmess":
                outbound["uuid"] = node.Uuid;
                outbound["security"] = string.IsNullOrWhiteSpace(node.Security) ? "auto" : node.Security;
                outbound["alter_id"] = Math.Max(node.AlterId, 0);
                ApplyTls(outbound, node);
                ApplyTransport(outbound, node);
                break;
            case "vless":
                outbound["uuid"] = node.Uuid;
                if (!string.IsNullOrWhiteSpace(node.Flow))
                {
                    outbound["flow"] = node.Flow;
                }

                ApplyTls(outbound, node);
                ApplyTransport(outbound, node);
                break;
            case "trojan":
                outbound["password"] = node.Password;
                ApplyTls(outbound, node, force: true);
                ApplyTransport(outbound, node);
                break;
            case "anytls":
                outbound["password"] = node.Password;
                ApplyTls(outbound, node, force: true);
                break;
            case "hysteria2":
                outbound["password"] = node.Password;
                if (node.UpMbps > 0)
                {
                    outbound["up_mbps"] = node.UpMbps;
                }

                if (node.DownMbps > 0)
                {
                    outbound["down_mbps"] = node.DownMbps;
                }

                if (!string.IsNullOrWhiteSpace(node.Obfs))
                {
                    outbound["obfs"] = new JsonObject
                    {
                        ["type"] = node.Obfs,
                        ["password"] = node.ObfsPassword
                    };
                }

                ApplyTls(outbound, node, force: true);
                break;
            case "tuic":
                outbound["uuid"] = node.Uuid;
                outbound["password"] = node.Password;
                outbound["congestion_control"] = "bbr";
                outbound["udp_relay_mode"] = "native";
                ApplyTls(outbound, node, force: true);
                break;
            case "socks":
                outbound["version"] = "5";
                if (!string.IsNullOrWhiteSpace(node.Password))
                {
                    outbound["username"] = node.Uuid;
                    outbound["password"] = node.Password;
                }

                break;
            case "http":
                if (!string.IsNullOrWhiteSpace(node.Password))
                {
                    outbound["username"] = node.Uuid;
                    outbound["password"] = node.Password;
                }

                break;
        }

        return outbound;
    }

    private static void ApplyTls(JsonObject outbound, ProxyNode node, bool force = false)
    {
        if (!node.Tls && !force)
        {
            return;
        }

        var tls = new JsonObject
        {
            ["enabled"] = true,
            ["insecure"] = node.Insecure
        };

        if (!string.IsNullOrWhiteSpace(node.Sni))
        {
            tls["server_name"] = node.Sni;
        }

        if (!string.IsNullOrWhiteSpace(node.Alpn))
        {
            tls["alpn"] = new JsonArray(node.Alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(item => (JsonNode)JsonValue.Create(item)!).ToArray());
        }

        if (!string.IsNullOrWhiteSpace(node.Fingerprint))
        {
            tls["utls"] = new JsonObject
            {
                ["enabled"] = true,
                ["fingerprint"] = node.Fingerprint
            };
        }

        if (!string.IsNullOrWhiteSpace(node.PublicKey))
        {
            tls["reality"] = new JsonObject
            {
                ["enabled"] = true,
                ["public_key"] = node.PublicKey,
                ["short_id"] = node.ShortId
            };
        }

        outbound["tls"] = tls;
    }

    private static void ApplyTransport(JsonObject outbound, ProxyNode node)
    {
        var network = string.IsNullOrWhiteSpace(node.Network) ? "tcp" : node.Network.ToLowerInvariant();
        if (network is "tcp")
        {
            return;
        }

        var transport = new JsonObject { ["type"] = network };
        switch (network)
        {
            case "ws":
            case "httpupgrade":
                if (!string.IsNullOrWhiteSpace(node.Path))
                {
                    transport["path"] = node.Path;
                }

                if (!string.IsNullOrWhiteSpace(node.Host))
                {
                    transport["headers"] = new JsonObject { ["Host"] = node.Host };
                }

                break;
            case "grpc":
                transport["service_name"] = node.ServiceName;
                break;
            case "http":
            case "h2":
                transport["type"] = "http";
                if (!string.IsNullOrWhiteSpace(node.Host))
                {
                    transport["host"] = new JsonArray(node.Host);
                }

                if (!string.IsNullOrWhiteSpace(node.Path))
                {
                    transport["path"] = node.Path;
                }

                break;
            case "quic":
                break;
            default:
                return;
        }

        outbound["transport"] = transport;
    }

    private static JsonObject? ParseRaw(string raw, string tag)
    {
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is not JsonObject outbound)
            {
                return null;
            }

            outbound["tag"] = tag;
            return outbound;
        }
        catch
        {
            return null;
        }
    }

    private static string UniqueTag(string candidate, HashSet<string> used)
    {
        var baseTag = new string((candidate ?? string.Empty)
            .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-')
            .ToArray()).Trim('-');
        if (baseTag.Length == 0)
        {
            baseTag = "node";
        }

        if (baseTag.Length > 40)
        {
            baseTag = baseTag[..40];
        }

        var tag = baseTag;
        var index = 2;
        while (!used.Add(tag))
        {
            tag = $"{baseTag}-{index++}";
        }

        return tag;
    }
}
