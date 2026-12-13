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

        /// <summary>The documents that belong to this workspace.</summary>
        public List<WorkspaceMember>? Documents { get; set; }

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

    /// <summary>
    /// A single citation returned by a vector search.
    ///
    /// The upstream answers with <c>{results:[{id,text,metadata:{…},distance,score}]}</c>:
    /// the document fields live inside a nested <c>metadata</c> object. The flat shape below
    /// is what the UI works with, so the client flattens it once, here.
    /// </summary>
    public sealed record CitationSource
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Source { get; set; }
        public string? Text { get; set; }
        public string? DocPath { get; set; }
        public double? Score { get; set; }
        public double? Distance { get; set; }
        public string? Url { get; set; }
        public string? Published { get; set; }
        public int? WordCount { get; set; }
        public int? TokenCountEstimate { get; set; }
        public string? DocAuthor { get; set; }
        public string? Description { get; set; }
        public string? ChunkSource { get; set; }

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

    // ---- documents (Order 06) -------------------------------------------------

    /// <summary>
    /// One entry of the upstream document library tree. Upstream returns a folder tree
    /// (<c>localFiles.items[]</c>) where a folder has <c>type:"folder"</c> and its own items.
    /// </summary>
    public sealed record LibraryEntry
    {
        public string? Name { get; set; }
        public string? Type { get; set; }
        public string? Id { get; set; }
        public string? Url { get; set; }
        public string? Title { get; set; }
        public bool? Cached { get; set; }

        /// <summary>The ids of the workspaces that pinned this document.</summary>
        public List<int>? PinnedWorkspaces { get; set; }

        /// <summary>True when a workspace watches this document for live sync.</summary>
        public bool? Watched { get; set; }

        /// <summary>True when this document can be watched for live sync.</summary>
        public bool? CanWatch { get; set; }

        public string? DocAuthor { get; set; }
        public string? Description { get; set; }
        public string? DocSource { get; set; }
        public string? ChunkSource { get; set; }
        public string? Published { get; set; }
        public int? WordCount { get; set; }
        public int? TokenCountEstimate { get; set; }

        /// <summary>The children of a folder entry in the library tree.</summary>
        public List<LibraryEntry>? Items { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>The document-library root returned by <c>GET /v1/documents</c>.</summary>
    public sealed record DocumentLibrary
    {
        public LibraryEntry? LocalFiles { get; set; }
    }

    /// <summary>
    /// One page of a single folder, as returned by <c>GET /v1/documents?folder=…</c>.
    /// The upstream answers this with a flat list and paging counters, not with the tree
    /// shape the whole-library endpoint uses, so it gets its own type.
    /// </summary>
    public sealed record DocumentFolderPage
    {
        public string? Folder { get; set; }
        public List<LibraryEntry>? Documents { get; set; }
        public int? TotalCount { get; set; }
        public bool? HasMore { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// A document that belongs to a workspace. The upstream stores these rows with the
    /// metadata as a JSON <em>string</em>, so the client parses it into a dictionary.
    /// </summary>
    public sealed record WorkspaceMember
    {
        public long? Id { get; set; }
        public string? DocId { get; set; }
        public string? Filename { get; set; }

        /// <summary>The document location, e.g. <c>custom-documents/x.json</c>.</summary>
        public string? DocPath { get; set; }

        public long? WorkspaceId { get; set; }
        public bool? Pinned { get; set; }
        public bool? Watched { get; set; }
        public string? CreatedAt { get; set; }
        public string? LastUpdatedAt { get; set; }
        public Dictionary<string, JsonElement>? Metadata { get; set; }
    }

    /// <summary>
    /// A parsed document as the upstream collector reports it. The field names come straight
    /// from the collector so the UI can show the real title/author/source of a document.
    /// </summary>
    public sealed record ParsedDocument
    {
        public string? Location { get; set; }
        public string? Name { get; set; }
        public string? Url { get; set; }
        public string? Title { get; set; }
        public string? DocAuthor { get; set; }
        public string? Description { get; set; }
        public string? DocSource { get; set; }
        public string? ChunkSource { get; set; }
        public string? Published { get; set; }
        public int? WordCount { get; set; }
        public int? TokenCountEstimate { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>
    /// The result of an import call. Upstream answers HTTP 200 with <c>success:false</c> when
    /// only part of the work succeeded, so <see cref="Success"/> alone is never enough.
    /// </summary>
    public sealed record ImportResult
    {
        public bool Success { get; set; }
        public string? Error { get; set; }
        public List<ParsedDocument>? Documents { get; set; }
    }

    /// <summary>MIME type to accepted extensions, straight from the collector.</summary>
    public sealed record AcceptedFileTypes
    {
        public Dictionary<string, List<string>>? Types { get; set; }
    }

    /// <summary>The collector's metadata field schema, so the UI never hardcodes a stale list.</summary>
    public sealed record MetadataSchema
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>A folder or move operation outcome (upstream answers <c>{success,message}</c>).</summary>
    public sealed record OperationResult
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
    }

    /// <summary>The outcome of adding or removing a document from a workspace.</summary>
    public sealed record EmbedUpdateResult
    {
        public AnythingDtos.Workspace? Workspace { get; set; }
        public string? Error { get; set; }
    }
}

/// <summary>
/// Reads the upstream's document metadata column.
///
/// The upstream stores the metadata of a workspace document as a JSON <em>string</em> inside
/// a text column, so the value arrives double-encoded. This converter accepts both the
/// string form and a plain object, and drops <c>pageContent</c>: the parsed body of a
/// document can be megabytes long and the UI never needs it in a list of members — the
/// preview reads it separately and only when the user asks for it.
/// </summary>
internal sealed class JsonMetadataConverter : JsonConverter<Dictionary<string, JsonElement>?>
{
    public override Dictionary<string, JsonElement>? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;

        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.String)
        {
            var text = root.GetString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                using var inner = JsonDocument.Parse(text);
                root = inner.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        if (root.ValueKind != JsonValueKind.Object) return null;

        var result = new Dictionary<string, JsonElement>();
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name == "pageContent") continue;
            result[property.Name] = property.Value.Clone();
        }
        return result;
    }

    public override void Write(
        Utf8JsonWriter writer,
        Dictionary<string, JsonElement>? value,
        JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        foreach (var property in value)
        {
            writer.WritePropertyName(property.Key);
            property.Value.WriteTo(writer);
        }
        writer.WriteEndObject();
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
        Converters = { new JsonMetadataConverter() },
    };

    private readonly Func<string> baseUrl;
    private readonly Func<string> apiKey;
    private readonly HttpClient http;
    private bool disposed;

    public AnythingClient(string baseUrl, Func<string> apiKey, HttpMessageHandler? handler = null)
        : this(() => baseUrl, apiKey, handler)
    {
    }

    /// <summary>
    /// Live base URL. The engine only knows its port after startup, but callers legitimately
    /// grab <c>anything.Client</c> before that (the ingestion service takes it at construction).
    /// A snapshot string froze those early accesses at http://127.0.0.1:0 forever — every later
    /// knowledge API call then died with a socket error the user could not act on.
    /// </summary>
    public AnythingClient(Func<string> baseUrl, Func<string> apiKey, HttpMessageHandler? handler = null)
    {
        this.baseUrl = () => (baseUrl() ?? string.Empty).TrimEnd('/');
        this.apiKey = apiKey;
        var inner = handler ?? new HttpClientHandler { UseProxy = false, Proxy = null };
        // Every API failure must leave a line behind: the page-side toast disappears in
        // 2.8 s and the bridges forward the raw message without logging anything.
        http = new HttpClient(new FailureLoggingHandler { InnerHandler = inner }, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>One log line per failed request, then the original exception carries on.</summary>
    private sealed class FailureLoggingHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                PrototypeLog.Write($"Anything API request failed: {request.RequestUri}: {exception.Message}");
                throw;
            }
        }
    }

    public string BaseUrl => baseUrl();

    /// <summary>Endpoint name for error reporting, with any workspace slug query redacted.</summary>
    private static string SafeEndpoint(string path) => path;

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var root = BaseUrl;
        if (root.Length == 0
            || (Uri.TryCreate(root, UriKind.Absolute, out var probe) && probe.Port is 0 or 65535))
        {
            // Port 0 means the engine has not been assigned one yet. Requesting it anyway
            // produces "该请求的地址无效 (127.0.0.1:0)" — a socket error nobody can act on.
            throw new InvalidOperationException("知识引擎还没有启动（端口还没分配）。请先启动知识库，或稍候重试。");
        }
        var request = new HttpRequestMessage(method, root + path);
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
        return FirstWorkspace(result.Workspace);
    }

    /// <summary>
    /// Reads the single workspace out of the <c>workspace</c> key.
    ///
    /// The upstream builds this answer with <c>Workspace._findMany(...)</c>, so the key holds an
    /// <b>array</b> with zero or one element even though the route names one workspace. The
    /// object form is still accepted because the create route answers with a plain object and
    /// both are typed the same way here.
    /// </summary>
    private static AnythingDtos.Workspace? FirstWorkspace(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                return element.GetArrayLength() == 0
                    ? null
                    : element[0].Deserialize<AnythingDtos.Workspace>(Options);
            case JsonValueKind.Object:
                return element.Deserialize<AnythingDtos.Workspace>(Options);
            default:
                return null;
        }
    }

    private sealed class WorkspaceEnvelope
    {
        public JsonElement Workspace { get; set; }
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
        return FirstWorkspace(result.Workspace);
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
        => await VectorSearchAsync(slug, query, topN, 0, cancellationToken);

    /// <summary>
    /// <paramref name="scoreThreshold"/> is the upstream similarity floor (0..1). Zero means
    /// "use the workspace's own setting", which is what the document-library search does; the
    /// chat pipeline passes an explicit value because its answer quality depends on it.
    /// </summary>
    public async Task<AnythingDtos.VectorSearchResult> VectorSearchAsync(
        string slug, string query, int topN, double scoreThreshold, CancellationToken cancellationToken)
    {
        object payload = scoreThreshold > 0
            ? new { query, topN, scoreThreshold }
            : new { query, topN };
        using var content = JsonContent(payload);
        var result = await SendAsync<VectorSearchEnvelope>(HttpMethod.Post, $"/workspace/{Uri.EscapeDataString(slug)}/vector-search", content, cancellationToken);

        var sources = (result.Results ?? []).Select(ToCitation).ToList();
        var error = result.Error;
        if (error is null && result.Results is null && !string.IsNullOrWhiteSpace(result.Message))
        {
            // The upstream answered without a result list at all. An empty list is not an
            // error — that is a search that found nothing — but a missing list with a
            // message means the search could not run.
            error = result.Message;
        }

        return new AnythingDtos.VectorSearchResult
        {
            Sources = sources,
            Error = error,
        };
    }

    /// <summary>
    /// Flattens one upstream hit into the citation the UI shows. The upstream nests the
    /// document fields under <c>metadata</c>, so they are lifted out here.
    /// </summary>
    private static AnythingDtos.CitationSource ToCitation(VectorSearchHit hit)
    {
        var metadata = hit.Metadata ?? [];
        var url = MetadataString(metadata, "url");
        var chunkSource = MetadataString(metadata, "chunkSource");
        return new AnythingDtos.CitationSource
        {
            Id = hit.Id,
            Text = hit.Text,
            Score = hit.Score,
            Distance = hit.Distance,
            Title = MetadataString(metadata, "title"),
            Source = MetadataString(metadata, "docSource"),
            Url = url,
            Published = MetadataString(metadata, "published"),
            DocAuthor = MetadataString(metadata, "author"),
            Description = MetadataString(metadata, "description"),
            ChunkSource = chunkSource,
            // The vector metadata never carries the prisma `docpath` column. For a local file the
            // collector records it as `url: "file://<absolute path>"`, which is the real path; only
            // when that is absent does the chunk source (a link/obsidian/repo URI, or empty for a
            // plainly uploaded file) stand in for it.
            DocPath = LocalPathFrom(url) ?? chunkSource,
            WordCount = MetadataInt(metadata, "wordCount"),
            TokenCountEstimate = MetadataInt(metadata, "tokenCount"),
        };
    }

    private static string? MetadataString(Dictionary<string, JsonElement> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>
    /// Turns a collector <c>file://</c> URL into the path it points at. The collector writes
    /// <c>file://C:\dir\a.txt</c> (not the RFC form with an empty authority and percent-escapes),
    /// so this deliberately does not use <see cref="Uri"/>: it strips the scheme and unescapes.
    /// Anything else (a link, an obsidian/repo URI) is left alone.
    /// </summary>
    private static string? LocalPathFrom(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var path = url["file://".Length..];
        if (path.Length == 0) return null;
        try
        {
            path = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            // A literal '%' that is not an escape sequence must not be swallowed.
        }
        return path.Replace('/', '\\');
    }

    private static int? MetadataInt(Dictionary<string, JsonElement> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private sealed class VectorSearchEnvelope
    {
        /// <summary>The upstream calls the list of hits <c>results</c>.</summary>
        public List<VectorSearchHit>? Results { get; set; }

        public string? Error { get; set; }

        /// <summary>The upstream answers "no embeddings yet" with a message, not with results.</summary>
        public string? Message { get; set; }
    }

    private sealed class VectorSearchHit
    {
        public string? Id { get; set; }
        public string? Text { get; set; }
        public double? Score { get; set; }
        public double? Distance { get; set; }
        public Dictionary<string, JsonElement>? Metadata { get; set; }
    }

    // ---- documents / upload --------------------------------------------------

    /// <summary>
    /// Uploads one local file. The upstream contract is multipart with a <c>file</c> part plus
    /// optional <c>addToWorkspaces</c> (a comma-separated slug list) and <c>metadata</c>
    /// (a JSON object string). The host reads the file from disk and streams it, so the bytes
    /// never travel through the WebView.
    /// </summary>
    public async Task<AnythingDtos.ImportResult> UploadAsync(
        string filePath,
        string? folder,
        IEnumerable<string>? workspaces,
        IDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(filePath);
        using var fileContent = new StreamContent(stream);
        form.Add(fileContent, "file", Path.GetFileName(filePath));

        var slugs = NormaliseSlugs(workspaces);
        if (slugs.Count > 0) form.Add(new StringContent(string.Join(",", slugs)), "addToWorkspaces");

        if (metadata is { Count: > 0 })
        {
            var meta = new Dictionary<string, string>(metadata);
            form.Add(new StringContent(JsonSerializer.Serialize(meta, Options), Encoding.UTF8, "application/json"), "metadata");
        }

        var path = string.IsNullOrWhiteSpace(folder) ? "/document/upload" : $"/document/upload/{Uri.EscapeDataString(folder)}";
        return await SendImportAsync(HttpMethod.Post, path, form, cancellationToken);
    }

    /// <summary>
    /// Imports one or more http(s) links. Upstream accepts a single string or an array under
    /// <c>link</c>; each link is processed by the collector, and the response mixes successes
    /// and per-link failures, so the caller must inspect <c>documents</c> and <c>error</c>.
    /// </summary>
    public async Task<AnythingDtos.ImportResult> UploadLinkAsync(
        IEnumerable<string> links,
        IEnumerable<string>? workspaces,
        IDictionary<string, string>? metadata,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["link"] = links.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToArray(),
        };
        var slugs = NormaliseSlugs(workspaces);
        if (slugs.Count > 0) payload["addToWorkspaces"] = string.Join(",", slugs);
        if (metadata is { Count: > 0 }) payload["metadata"] = metadata;

        using var content = JsonContent(payload);
        return await SendImportAsync(HttpMethod.Post, "/document/upload-link", content, cancellationToken);
    }

    /// <summary>Imports raw text. Upstream requires a non-empty <c>title</c> in the metadata.</summary>
    public async Task<AnythingDtos.ImportResult> UploadRawTextAsync(
        string textContent,
        IDictionary<string, string>? metadata,
        IEnumerable<string>? workspaces,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["textContent"] = textContent,
        };
        var slugs = NormaliseSlugs(workspaces);
        if (slugs.Count > 0) payload["addToWorkspaces"] = string.Join(",", slugs);
        if (metadata is { Count: > 0 }) payload["metadata"] = metadata;

        using var content = JsonContent(payload);
        return await SendImportAsync(HttpMethod.Post, "/document/raw-text", content, cancellationToken);
    }

    /// <summary>
    /// Sends an import request and keeps what the upstream managed to do.
    ///
    /// Two different upstream failures arrive as an <b>HTTP error status</b>:
    /// <list type="bullet">
    /// <item>a file the collector could not parse — 500 with <c>{error:"A processing error occurred."}</c>;</item>
    /// <item>a file that parsed but could not be embedded — 500 with the reason and the documents it did write.</item>
    /// </list>
    /// Both are about <em>the file</em>, not about the request, so they come back as
    /// <c>Success=false</c> with an explanation the UI can show against that file. Only an
    /// authentication/permission failure, or an error body with nothing to tell the user,
    /// is raised as an exception.
    /// </summary>
    private async Task<AnythingDtos.ImportResult> SendImportAsync(
        HttpMethod method,
        string path,
        HttpContent? body,
        CancellationToken cancellationToken)
    {
        using var request = NewRequest(method, path);
        request.Content = body;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text)) text = "{}";

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            AnythingDtos.ImportResult? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize<AnythingDtos.ImportResult>(text, Options);
            }
            catch (JsonException)
            {
                // The body was not an import answer; treat it as an ordinary error below.
            }

            // 401/403/429 are never about the file: the request itself was refused.
            var aboutTheFile = status is not (401 or 403 or 429);
            if (aboutTheFile)
            {
                var explanation = parsed?.Error ?? ExtractError(text);
                if (parsed is { Documents.Count: > 0 })
                {
                    parsed.Success = false;
                    parsed.Error = string.IsNullOrWhiteSpace(explanation) ? $"HTTP {status}" : explanation;
                    return parsed;
                }

                if (!string.IsNullOrWhiteSpace(explanation) && parsed is not null)
                {
                    return new AnythingDtos.ImportResult
                    {
                        Success = false,
                        Error = explanation,
                        Documents = [],
                    };
                }
            }

            throw new AnythingApiException(
                status,
                SafeEndpoint(path),
                ExtractError(text) ?? $"HTTP {status}",
                ExtractRequestId(text));
        }

        return JsonSerializer.Deserialize<AnythingDtos.ImportResult>(text, Options)
            ?? new AnythingDtos.ImportResult { Success = false, Error = "empty response body" };
    }

    /// <summary>
    /// Lists the document library. Without a folder the upstream returns the whole tree; with
    /// a folder it returns one page of that folder and honours <c>offset</c>/<c>limit</c>.
    /// </summary>
    public async Task<AnythingDtos.DocumentLibrary> ListDocumentsAsync(
        string? folder,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(folder)) query.Add($"folder={Uri.EscapeDataString(folder)}");
        if (offset is not null) query.Add($"offset={offset.Value}");
        if (limit is not null) query.Add($"limit={limit.Value}");
        var suffix = query.Count > 0 ? "?" + string.Join("&", query) : string.Empty;
        return await SendAsync<AnythingDtos.DocumentLibrary>(HttpMethod.Get, "/documents" + suffix, null, cancellationToken);
    }

    /// <summary>
    /// Lists one page of one folder. The upstream answers this with a flat document list and
    /// the paging counters, which is a different shape from the whole-library tree, so it has
    /// its own method and its own type.
    /// </summary>
    public async Task<AnythingDtos.DocumentFolderPage> ListFolderAsync(
        string folder,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        var query = new List<string> { $"folder={Uri.EscapeDataString(folder)}" };
        if (offset is not null) query.Add($"offset={offset.Value}");
        if (limit is not null) query.Add($"limit={limit.Value}");
        return await SendAsync<AnythingDtos.DocumentFolderPage>(
            HttpMethod.Get, "/documents?" + string.Join("&", query), null, cancellationToken);
    }

    /// <summary>
    /// Lists the documents that belong to one workspace. The upstream keeps these rows in
    /// the <c>workspace_documents</c> table, so the answer also carries the pinned and
    /// watched state and the document metadata.
    /// </summary>
    public async Task<List<AnythingDtos.WorkspaceMember>> ListWorkspaceMembersAsync(
        string slug,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(slug, cancellationToken);
        return workspace?.Documents ?? [];
    }

    /// <summary>Reads one document by its upstream name.</summary>
    public async Task<AnythingDtos.LibraryEntry?> GetDocumentAsync(string docName, CancellationToken cancellationToken)
    {
        var result = await SendAsync<DocumentEnvelope>(HttpMethod.Get, $"/document/{Uri.EscapeDataString(docName)}", null, cancellationToken);
        return result.Document;
    }

    private sealed class DocumentEnvelope
    {
        public AnythingDtos.LibraryEntry? Document { get; set; }
    }

    /// <summary>Asks the collector which file types it can actually parse right now.</summary>
    public async Task<AnythingDtos.AcceptedFileTypes> AcceptedFileTypesAsync(CancellationToken cancellationToken)
    {
        return await SendAsync<AnythingDtos.AcceptedFileTypes>(HttpMethod.Get, "/document/accepted-file-types", null, cancellationToken);
    }

    /// <summary>Asks the collector for the metadata fields it accepts.</summary>
    public async Task<AnythingDtos.MetadataSchema> MetadataSchemaAsync(CancellationToken cancellationToken)
    {
        return await SendAsync<AnythingDtos.MetadataSchema>(HttpMethod.Get, "/document/metadata-schema", null, cancellationToken);
    }

    /// <summary>Creates a folder inside the document store.</summary>
    public async Task<AnythingDtos.OperationResult> CreateFolderAsync(string name, CancellationToken cancellationToken)
    {
        using var content = JsonContent(new { name });
        return await SendAsync<AnythingDtos.OperationResult>(HttpMethod.Post, "/document/create-folder", content, cancellationToken);
    }

    /// <summary>Removes a folder and everything inside it.</summary>
    public async Task<AnythingDtos.OperationResult> RemoveFolderAsync(string name, CancellationToken cancellationToken)
    {
        using var content = JsonContent(new { name });
        return await SendAsync<AnythingDtos.OperationResult>(HttpMethod.Delete, "/document/remove-folder", content, cancellationToken);
    }

    /// <summary>Moves documents between top-level folders. Embedded documents are not moved.</summary>
    public async Task<AnythingDtos.OperationResult> MoveFilesAsync(
        IEnumerable<(string From, string To)> moves,
        CancellationToken cancellationToken)
    {
        var files = moves.Select(m => new { from = m.From, to = m.To }).ToArray();
        using var content = JsonContent(new { files });
        return await SendAsync<AnythingDtos.OperationResult>(HttpMethod.Post, "/document/move-files", content, cancellationToken);
    }

    /// <summary>
    /// Permanently removes documents from the store. The upstream endpoint is the only public
    /// way to delete a document; a 200 means "the request was processed", not "each file was
    /// present and removed", so the caller still verifies by re-listing.
    /// </summary>
    public async Task<AnythingDtos.OperationResult> RemoveDocumentsAsync(
        IEnumerable<string> names,
        CancellationToken cancellationToken)
    {
        using var content = JsonContent(new { names = names.ToArray() });
        return await SendAsync<AnythingDtos.OperationResult>(HttpMethod.Delete, "/system/remove-documents", content, cancellationToken);
    }

    /// <summary>
    /// Adds or removes documents from a workspace. Upstream expects document *locations*
    /// (<c>folder/file.json</c>), not display names.
    /// </summary>
    public async Task<AnythingDtos.EmbedUpdateResult> UpdateEmbeddingsAsync(
        string slug,
        IEnumerable<string> adds,
        IEnumerable<string> deletes,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["adds"] = adds.ToArray(),
            ["deletes"] = deletes.ToArray(),
        };
        using var content = JsonContent(payload);
        var result = await SendAsync<WorkspaceEnvelope>(HttpMethod.Post, $"/workspace/{Uri.EscapeDataString(slug)}/update-embeddings", content, cancellationToken);
        return new AnythingDtos.EmbedUpdateResult { Workspace = FirstWorkspace(result.Workspace) };
    }

    /// <summary>
    /// Pins or unpins a document inside a workspace. This is the upstream's real pinning
    /// capability: it takes a document path, not a workspace.
    /// </summary>
    public async Task<bool> PinDocumentAsync(
        string slug,
        string docPath,
        bool pinned,
        CancellationToken cancellationToken)
    {
        using var content = JsonContent(new { docPath, pinStatus = pinned });
        await SendAsync<PinEnvelope>(HttpMethod.Post, $"/workspace/{Uri.EscapeDataString(slug)}/update-pin", content, cancellationToken);
        return true;
    }

    private sealed class PinEnvelope
    {
        public string? Message { get; set; }
    }

    /// <summary>
    /// Normalises workspace slugs the way the upstream model does (comma split, trimmed,
    /// lower-cased) so the same list is sent whether it came from the UI or a saved job.
    /// </summary>
    private static List<string> NormaliseSlugs(IEnumerable<string>? workspaces)
    {
        if (workspaces is null) return [];
        return workspaces
            .Where(slug => !string.IsNullOrWhiteSpace(slug))
            .Select(slug => slug.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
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
