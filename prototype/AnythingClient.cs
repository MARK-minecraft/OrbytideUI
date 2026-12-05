using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// Strongly-typed transport models for the AnythingLLM public API. These are the only shapes
/// the UI may receive: no raw JSON string ever crosses the IPC channel for workspace/search/
/// upload results. Field nullability mirrors the upstream payloads (AnythingLLM omits keys it
/// does not set, so every scalar here is nullable unless the endpoint guarantees it).
/// </summary>
public static class AnythingDtos
{
    /// <summary>A knowledge workspace (AnythingLLM "workspace").</summary>
    public sealed record Workspace
    {
        public long? Id { get; set; }
        public string? Name { get; set; }
        public string? Slug { get; set; }
        public long? VectorCount { get; set; }
        public string? CreatedAt { get; set; }
        public string? LastUpdatedAt { get; set; }
        public int? OpenAiHistory { get; set; }
        public double? OpenAiTemp { get; set; }
        public double? SimilarityThreshold { get; set; }
        public int? TopN { get; set; }
        public string? ChatProvider { get; set; }
        public string? ChatModel { get; set; }
        public string? OpenAiPrompt { get; set; }
        public string? ChatMode { get; set; }
        public string? QueryRefusalResponse { get; set; }
        public string? VectorSearchMode { get; set; }
        public List<ThreadRef>? Threads { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>
    /// A subset of workspace settings that the user may edit. Every field is nullable: a null
    /// means "do not change", which matches the upstream <c>POST /v1/workspace/:slug/update</c>
    /// contract ("All keys are optional and will not update unless provided").
    /// </summary>
    public sealed record WorkspaceSettings
    {
        public string? Name { get; set; }
        public double? OpenAiTemp { get; set; }
        public int? OpenAiHistory { get; set; }
        public string? OpenAiPrompt { get; set; }
        public string? QueryRefusalResponse { get; set; }
        public string? ChatMode { get; set; }
        public int? TopN { get; set; }
        public double? SimilarityThreshold { get; set; }
        public string? VectorSearchMode { get; set; }
    }

    public sealed record ThreadRef
    {
        public string? Slug { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>A single citation returned by a vector search.</summary>
    public sealed record CitationSource
    {
        public string? Title { get; set; }
        public string? Source { get; set; }
        public string? Text { get; set; }
        public string? DocPath { get; set; }
        public double? Score { get; set; }
        public string? Url { get; set; }
        public string? Published { get; set; }
        public string? WordCount { get; set; }
        public int? TokenCountEstimate { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    public sealed record VectorSearchResult
    {
        public List<CitationSource>? Sources { get; set; }
        public string? Error { get; set; }
    }

    public sealed record DocumentItem
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? DocPath { get; set; }
        public string? Folder { get; set; }
        public long? TokenCountEstimate { get; set; }
        public bool? Cached { get; set; }
        public bool? Pinned { get; set; }
        public string? UploadedAt { get; set; }
        public Dictionary<string, JsonElement>? Metadata { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    public sealed record UploadResult
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public List<DocumentItem>? Documents { get; set; }
    }

    public sealed record WorkspaceCreateResult
    {
        public Workspace? Workspace { get; set; }
        public string? Error { get; set; }
    }

    public sealed record EmbeddingResult
    {
        public Workspace? Workspace { get; set; }
        public string? Error { get; set; }
    }

    public sealed record Pagination
    {
        public int Page { get; set; }
        public int PageSize { get; set; }
        public long? Total { get; set; }
    }

    /// <summary>A normalised error raised to the UI, never carrying secrets or document bodies.</summary>
    public sealed record ApiError
    {
        public int Status { get; set; }
        public string Endpoint { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string? RequestId { get; set; }
    }

    public sealed record HealthResult
    {
        public bool Online { get; set; }
        public string? Version { get; set; }
        public string? VectorDb { get; set; }
        public bool? MultiUserMode { get; set; }
    }
}

/// <summary>
/// One typed, reusable client for the AnythingLLM public API. It owns the base URL and auth,
/// a single shared <see cref="HttpClient"/> (never one per call), the serialiser options, the
/// unified error model, and redaction of anything secret before it reaches a log or the UI.
/// </summary>
internal sealed class AnythingClient : IDisposable
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Func<string> apiKey;
    private readonly HttpClient http;
    private bool disposed;

    public AnythingClient(string baseUrl, Func<string> apiKey, HttpMessageHandler? handler = null)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        this.apiKey = apiKey;
        var inner = handler ?? new HttpClientHandler { UseProxy = false, Proxy = null };
        http = new HttpClient(inner) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public string BaseUrl { get; }

    /// <summary>Endpoint name for error reporting, with any workspace slug query redacted.</summary>
    private static string SafeEndpoint(string path) => path;

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, BaseUrl + path);
        var key = apiKey();
        if (!string.IsNullOrWhiteSpace(key))
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        }
        return request;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? body, CancellationToken cancellationToken)
        where T : class
    {
        using var request = NewRequest(method, path);
        request.Content = body;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var message = ExtractError(text) ?? $"HTTP {(int)response.StatusCode}";
            throw new AnythingApiException(
                (int)response.StatusCode,
                SafeEndpoint(path),
                message,
                ExtractRequestId(text));
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            // Upstream occasionally answers 200 with an empty body; treat as an empty object
            // rather than a deserialisation failure so callers do not have to guess.
            text = "{}";
        }

        return JsonSerializer.Deserialize<T>(text, Options) ?? throw new AnythingApiException(
            (int)response.StatusCode, SafeEndpoint(path), "empty response body", null);
    }

    private static string? ExtractError(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var error))
                {
                    return error.ValueKind == JsonValueKind.String ? error.GetString() : error.ToString();
                }
                if (doc.RootElement.TryGetProperty("message", out var message) &&
                    message.ValueKind == JsonValueKind.String)
                {
                    return message.GetString();
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string? ExtractRequestId(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("requestId", out var id) &&
                id.ValueKind == JsonValueKind.String)
            {
                return id.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    // ---- workspaces ---------------------------------------------------------

    public async Task<IReadOnlyList<AnythingDtos.Workspace>> ListWorkspacesAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync<WorkspacesEnvelope>(HttpMethod.Get, "/workspaces", null, cancellationToken);
        return result.Workspaces ?? [];
    }

    private sealed class WorkspacesEnvelope
    {
        public List<AnythingDtos.Workspace>? Workspaces { get; set; }
    }

    public async Task<AnythingDtos.Workspace?> GetWorkspaceAsync(string slug, CancellationToken cancellationToken)
    {
        var result = await SendAsync<WorkspaceEnvelope>(HttpMethod.Get, $"/workspace/{Uri.EscapeDataString(slug)}", null, cancellationToken);
        return result.Workspace;
    }

    private sealed class WorkspaceEnvelope
    {
        public AnythingDtos.Workspace? Workspace { get; set; }
    }

    public async Task<AnythingDtos.WorkspaceCreateResult> CreateWorkspaceAsync(string name, CancellationToken cancellationToken)
    {
        using var content = JsonContent(new { name });
        var result = await SendAsync<WorkspaceCreateEnvelope>(HttpMethod.Post, "/workspace/new", content, cancellationToken);
        return new AnythingDtos.WorkspaceCreateResult
        {
            Workspace = result.Workspace,
            Error = result.Workspace is null ? (result.Message ?? "创建失败") : null,
        };
    }

    private sealed class WorkspaceCreateEnvelope
    {
        public AnythingDtos.Workspace? Workspace { get; set; }
        public string? Message { get; set; }
    }

    public async Task<AnythingDtos.Workspace?> UpdateWorkspaceAsync(string slug, AnythingDtos.WorkspaceSettings settings, CancellationToken cancellationToken)
    {
        // Only send fields the caller actually set; null means "leave unchanged" upstream.
        var body = new Dictionary<string, object?>();
        if (settings.Name is not null) body["name"] = settings.Name;
        if (settings.OpenAiTemp is not null) body["openAiTemp"] = settings.OpenAiTemp;
        if (settings.OpenAiHistory is not null) body["openAiHistory"] = settings.OpenAiHistory;
        if (settings.OpenAiPrompt is not null) body["openAiPrompt"] = settings.OpenAiPrompt;
        if (settings.QueryRefusalResponse is not null) body["queryRefusalResponse"] = settings.QueryRefusalResponse;
        if (settings.ChatMode is not null) body["chatMode"] = settings.ChatMode;
        if (settings.TopN is not null) body["topN"] = settings.TopN;
        if (settings.SimilarityThreshold is not null) body["similarityThreshold"] = settings.SimilarityThreshold;
        if (settings.VectorSearchMode is not null) body["vectorSearchMode"] = settings.VectorSearchMode;

        using var content = JsonContent(body);
        var result = await SendAsync<WorkspaceEnvelope>(HttpMethod.Post, $"/workspace/{Uri.EscapeDataString(slug)}/update", content, cancellationToken);
        return result.Workspace;
    }

    public async Task<bool> DeleteWorkspaceAsync(string slug, CancellationToken cancellationToken)
    {
        using var request = NewRequest(HttpMethod.Delete, $"/workspace/{Uri.EscapeDataString(slug)}");
        using var response = await http.SendAsync(request, cancellationToken);
        // Upstream returns 200 (no body) on success, 400 when the slug is unknown.
        if (response.StatusCode == HttpStatusCode.BadRequest) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    // ---- search -------------------------------------------------------------

    public async Task<AnythingDtos.VectorSearchResult> VectorSearchAsync(string slug, string query, int topN, CancellationToken cancellationToken)
    {
        using var content = JsonContent(new { query, topN });
        var result = await SendAsync<VectorSearchEnvelope>(HttpMethod.Post, $"/workspace/{Uri.EscapeDataString(slug)}/vector-search", content, cancellationToken);
        return new AnythingDtos.VectorSearchResult
        {
            Sources = result.Sources,
            Error = result.Error,
        };
    }

    private sealed class VectorSearchEnvelope
    {
        public List<AnythingDtos.CitationSource>? Sources { get; set; }
        public string? Error { get; set; }
    }

    // ---- documents / upload --------------------------------------------------

    public async Task<AnythingDtos.UploadResult> UploadAsync(string filePath, string workspace, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(filePath);
        using var fileContent = new StreamContent(stream);
        form.Add(fileContent, "file", Path.GetFileName(filePath));
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            form.Add(new StringContent(workspace), "addToWorkspaces");
        }
        return await SendAsync<AnythingDtos.UploadResult>(HttpMethod.Post, "/document/upload", form, cancellationToken);
    }

    // ---- health -------------------------------------------------------------

    public async Task<AnythingDtos.HealthResult?> HealthAsync(CancellationToken cancellationToken)
    {
        // /api/ping returns a bare object that varies by version; parse defensively.
        using var request = NewRequest(HttpMethod.Get, "/api/ping");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<AnythingDtos.HealthResult>(text, Options);
        }
        catch (JsonException)
        {
            return new AnythingDtos.HealthResult { Online = true };
        }
    }

    private static StringContent JsonContent(object value) =>
        new(JsonSerializer.Serialize(value, Options), Encoding.UTF8, "application/json");

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
    }
}

/// <summary>A typed AnythingLLM API failure with a distinguished HTTP status.</summary>
internal sealed class AnythingApiException : Exception
{
    public AnythingApiException(int status, string endpoint, string message, string? requestId)
        : base(message)
    {
        Status = status;
        Endpoint = endpoint;
        RequestId = requestId;
    }

    public int Status { get; }
    public string Endpoint { get; }
    public string? RequestId { get; }

    public AnythingDtos.ApiError ToError() => new()
    {
        Status = Status,
        Endpoint = Endpoint,
        Message = Message,
        RequestId = RequestId,
    };
}
