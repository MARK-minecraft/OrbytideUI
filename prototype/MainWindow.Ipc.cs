using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// The one channel to the page: how a message leaves the host, and how the loose JSON that
/// arrives from JavaScript is read. Every payload from the page is a <see cref="JsonElement"/>
/// — there is no typed contract on the way in, so these helpers are the only place that
/// decides what a missing or mistyped field means.
/// </summary>
public sealed partial class MainWindow
{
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
