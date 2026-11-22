using System.Globalization;
using System.Text.Json;

namespace NativeAssistantPrototype;

internal sealed record CatalogEntry(
    string Key,
    int MaxInputTokens,
    int MaxOutputTokens,
    double InputPerMTok,
    double OutputPerMTok,
    double CacheReadPerMTok,
    double CacheWritePerMTok,
    string Provider,
    bool SupportsVision,
    bool SupportsToolCalling);

// Downloads BerriAI/litellm's model metadata table and uses it to fill in context windows and
// per-million-token prices. The official raw.githubusercontent host is blocked in some networks,
// so the jsDelivr mirrors are tried as fallbacks.
internal sealed class ModelCatalog
{
    private static readonly string[] Sources =
    [
        "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json",
        "https://fastly.jsdelivr.net/gh/BerriAI/litellm@main/model_prices_and_context_window.json",
        "https://cdn.jsdelivr.net/gh/BerriAI/litellm@main/model_prices_and_context_window.json"
    ];

    private readonly string cachePath;
    private Dictionary<string, CatalogEntry> entries = new(StringComparer.OrdinalIgnoreCase);

    public ModelCatalog(string dataRoot)
    {
        cachePath = Path.Combine(dataRoot, "model-catalog.json");
    }

    public int Count => entries.Count;

    public DateTimeOffset? SyncedAt { get; private set; }

    public string? Source { get; private set; }

    public void LoadCache()
    {
        if (!File.Exists(cachePath))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(cachePath));
            var root = document.RootElement;
            if (root.TryGetProperty("models", out var models))
            {
                entries = Parse(models);
            }

            if (root.TryGetProperty("syncedAt", out var syncedAt)
                && syncedAt.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(syncedAt.GetString(), out var parsed))
            {
                SyncedAt = parsed;
            }

            if (root.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String)
            {
                Source = source.GetString();
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            PrototypeLog.Write($"Reading the cached model catalog failed: {exception.Message}");
            entries = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task<int> SyncAsync(CancellationToken cancellationToken, Action<string>? progress = null)
    {
        Exception? lastError = null;
        // Created per sync so a proxy started after launch is picked up immediately.
        using var httpClient = ProxyHttp.Create(TimeSpan.FromSeconds(45));
        foreach (var source in Sources)
        {
            try
            {
                progress?.Invoke($"正在从 {new Uri(source).Host} 下载模型元数据…");
                using var response = await httpClient.GetAsync(source, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = new HttpRequestException($"{source} 返回 {(int)response.StatusCode}。");
                    continue;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                progress?.Invoke($"已下载 {Math.Max(1, json.Length / 1024)} KB，正在解析…");
                using var document = JsonDocument.Parse(json);
                var parsed = Parse(document.RootElement);
                if (parsed.Count == 0)
                {
                    lastError = new InvalidDataException($"{source} 没有返回任何模型条目。");
                    continue;
                }

                entries = parsed;
                SyncedAt = DateTimeOffset.Now;
                Source = source;
                WriteCache(document.RootElement);
                return entries.Count;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or IOException)
            {
                lastError = exception;
            }
        }

        throw new InvalidOperationException(
            lastError is null ? "无法获取模型元数据。" : $"无法获取模型元数据：{lastError.Message}",
            lastError);
    }

    // Local models cost nothing to run, but their context window is still taken from the catalog.
    public int ApplyTo(ChatSettings settings, bool includeLocalModels = false)
    {
        var updated = 0;
        foreach (var connection in settings.Connections)
        {
            if (connection.IsLocal && !includeLocalModels)
            {
                foreach (var model in connection.Models)
                {
                    model.InputPricePerMTok = 0;
                    model.OutputPricePerMTok = 0;
                    model.CacheReadPricePerMTok = 0;
                    model.CacheWritePricePerMTok = 0;
                    model.PriceSource = "local";
                }

                continue;
            }

            foreach (var model in connection.Models)
            {
                if (!TryFind(model.Id, out var entry))
                {
                    continue;
                }

                if (entry.MaxInputTokens > 0)
                {
                    model.MaxInputTokens = entry.MaxInputTokens;
                }

                if (entry.MaxOutputTokens > 0)
                {
                    model.MaxOutputTokens = entry.MaxOutputTokens;
                }

                model.InputPricePerMTok = entry.InputPerMTok;
                model.OutputPricePerMTok = entry.OutputPerMTok;
                model.CacheReadPricePerMTok = entry.CacheReadPerMTok;
                model.CacheWritePricePerMTok = entry.CacheWritePerMTok;
                model.PriceSource = "litellm";
                if (entry.SupportsVision)
                {
                    model.Vision = true;
                }

                if (entry.SupportsToolCalling)
                {
                    model.ToolCalling = true;
                }

                updated++;
            }
        }

        return updated;
    }

    public bool TryFind(string modelId, out CatalogEntry entry)
    {
        entry = null!;
        var id = (modelId ?? string.Empty).Trim();
        if (id.Length == 0 || entries.Count == 0)
        {
            return false;
        }

        if (entries.TryGetValue(id, out var direct))
        {
            entry = direct;
            return true;
        }

        // "vendor/model" keys such as anthropic/claude-3-5-sonnet-20241022.
        var shortId = id;
        var slash = shortId.LastIndexOf('/');
        if (slash >= 0 && slash < shortId.Length - 1)
        {
            shortId = shortId[(slash + 1)..];
        }

        if (entries.TryGetValue(shortId, out var shortMatch))
        {
            entry = shortMatch;
            return true;
        }

        // Ollama tags: deepseek-r1:8b -> deepseek-r1.
        var withoutTag = shortId.Split(':')[0];
        if (withoutTag.Length > 0 && entries.TryGetValue(withoutTag, out var tagMatch))
        {
            entry = tagMatch;
            return true;
        }

        foreach (var candidate in entries)
        {
            var keyTail = candidate.Key.Split('/').Last();
            if (string.Equals(keyTail, withoutTag, StringComparison.OrdinalIgnoreCase))
            {
                entry = candidate.Value;
                return true;
            }
        }

        // Last resort: a single unambiguous key that starts with the requested id.
        CatalogEntry? partial = null;
        foreach (var candidate in entries)
        {
            var keyTail = candidate.Key.Split('/').Last();
            if (!keyTail.StartsWith(withoutTag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (partial is not null)
            {
                return false;
            }

            partial = candidate.Value;
        }

        if (partial is null)
        {
            return false;
        }

        entry = partial;
        return true;
    }

    private void WriteCache(JsonElement modelTable)
    {
        var payload = new
        {
            syncedAt = SyncedAt?.ToString("O"),
            source = Source,
            models = modelTable
        };
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var temporaryPath = cachePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(payload));
        File.Move(temporaryPath, cachePath, overwrite: true);
    }

    private static Dictionary<string, CatalogEntry> Parse(JsonElement root)
    {
        var result = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (string.Equals(property.Name, "sample_spec", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = property.Value;
            var entry = new CatalogEntry(
                property.Name,
                ReadInt(value, "max_input_tokens"),
                ReadInt(value, "max_tokens"),
                ReadCost(value, "input_cost_per_token"),
                ReadCost(value, "output_cost_per_token"),
                ReadCost(value, "cache_read_input_token_cost"),
                ReadCost(value, "cache_creation_input_token_cost"),
                ReadString(value, "litellm_provider"),
                ReadBool(value, "supports_vision"),
                ReadBool(value, "supports_function_calling"));
            result[property.Name] = entry;
        }

        return result;
    }

    private static int ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return value.TryGetInt32(out var number) ? number : 0;
    }

    private static double ReadCost(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (!value.TryGetDouble(out var perToken))
        {
            return 0;
        }

        return Math.Round(perToken * 1_000_000d, 6);
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool ReadBool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
            _ => false
        };
    }

    public static string FormatPrice(double perMTok) =>
        perMTok <= 0 ? "—" : perMTok.ToString("0.###", CultureInfo.InvariantCulture);
}
