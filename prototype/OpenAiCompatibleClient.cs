using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

internal sealed class OpenAiCompatibleClient : IDisposable
{
    private readonly HttpClient httpClient = ProxyHttp.Create();
    private readonly Uri completionEndpoint;
    private readonly string apiKey;

    public OpenAiCompatibleClient(string baseUrl, string apiKey)
        : this(baseUrl, apiKey, modelUrl: null)
    {
    }

    // modelUrl is the per-model completion endpoint from the JSON config. When it is empty the
    // base URL is used and "/chat/completions" is appended once.
    public OpenAiCompatibleClient(string baseUrl, string apiKey, string? modelUrl)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("An API Key is required for this provider.", nameof(apiKey));
        }

        completionEndpoint = string.IsNullOrWhiteSpace(modelUrl)
            ? new Uri(ParseBaseUrl(baseUrl).AbsoluteUri.TrimEnd('/') + "/chat/completions", UriKind.Absolute)
            : ParseCompletionUrl(modelUrl);
        this.apiKey = apiKey;
    }

    public static Uri ParseCompletionUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || (parsed.Scheme != Uri.UriSchemeHttps && !parsed.IsLoopback))
        {
            throw new ArgumentException("Use an absolute HTTPS chat-completions URL (HTTP is allowed only for loopback).", nameof(url));
        }

        return parsed;
    }

    public static void ValidateBaseUrl(string baseUrl)
    {
        _ = ParseBaseUrl(baseUrl);
    }

    public async IAsyncEnumerable<OllamaChatDelta> StreamChatAsync(
        string model,
        IReadOnlyList<OllamaChatTurn> turns,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var response = await SendStreamRequestAsync(model, turns, includeUsage: true, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var receivedDone = false;
        ChatUsage? usage = null;
        // Native tool_calls stream in fragments (name first, arguments piece by piece), so
        // they are collected here and emitted once, as one parseable text block.
        var nativeCalls = new SortedDictionary<int, (string Name, StringBuilder Args)>();

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var payload = line[5..].Trim();
            if (payload.Length == 0)
            {
                continue;
            }

            if (payload == "[DONE]")
            {
                receivedDone = true;
                if (nativeCalls.Count > 0)
                {
                    var block = new StringBuilder("\n");
                    foreach (var call in nativeCalls.Values)
                    {
                        if (call.Name.Length == 0) continue;
                        var args = call.Args.Length == 0 ? "{}" : call.Args.ToString();
                        block.Append("```orbytide-tool\n{\"tool\":\"").Append(call.Name)
                             .Append("\",\"args\":").Append(args).Append("}\n```\n");
                    }
                    yield return new OllamaChatDelta(block.ToString(), string.Empty, false);
                }
                yield return new OllamaChatDelta(string.Empty, string.Empty, true, usage);
                break;
            }

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                throw new InvalidOperationException($"The API could not complete the request: {GetErrorMessage(error)}");
            }

            // Token accounting arrives either on the final chunk or on a chunk with no choices.
            if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
            {
                usage = ReadUsage(usageElement);
            }

            var choice = GetFirstChoice(root);
            if (choice.ValueKind == JsonValueKind.Object
                && choice.TryGetProperty("delta", out var delta))
            {
                var content = GetString(delta, "content");
                var reasoning = GetString(delta, "reasoning_content") + GetString(delta, "thinking");

                // Some gateways answer a "no tools declared" request with native tool_calls
                // anyway. Collect them so the agent loop sees a normal tool block.
                if (delta.TryGetProperty("tool_calls", out var toolCalls)
                    && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        var index = call.TryGetProperty("index", out var indexElement)
                                    && indexElement.TryGetInt32(out var parsedIndex)
                            ? parsedIndex
                            : nativeCalls.Count;
                        if (!call.TryGetProperty("function", out var function)) continue;
                        var name = GetString(function, "name");
                        var arguments = GetString(function, "arguments");
                        if (!nativeCalls.TryGetValue(index, out var entry))
                        {
                            entry = (string.Empty, new StringBuilder());
                        }
                        if (name.Length > 0) entry.Name = name;
                        if (arguments.Length > 0) entry.Args.Append(arguments);
                        nativeCalls[index] = entry;
                    }
                }

                if (content.Length > 0 || reasoning.Length > 0)
                {
                    yield return new OllamaChatDelta(content, reasoning, false);
                }
            }
        }

        if (!receivedDone)
        {
            throw new IOException("The API response ended before the model finished generating.");
        }
    }

    private async Task<HttpResponseMessage> SendStreamRequestAsync(
        string model,
        IReadOnlyList<OllamaChatTurn> turns,
        bool includeUsage,
        CancellationToken cancellationToken)
    {
        var messages = ChatContent.BuildMessages(turns, openAiStyle: true);
        var body = includeUsage
            ? JsonSerializer.Serialize(new { model, stream = true, stream_options = new { include_usage = true }, messages })
            : JsonSerializer.Serialize(new { model, stream = true, messages });

        using var request = CreateRequest(body);
        var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var error = await CreateResponseExceptionAsync(response, cancellationToken);
        response.Dispose();

        // A few OpenAI-compatible gateways reject stream_options; retry once without it.
        if (includeUsage && error.Message.Contains("stream_options", StringComparison.OrdinalIgnoreCase))
        {
            return await SendStreamRequestAsync(model, turns, includeUsage: false, cancellationToken);
        }

        throw error;
    }

    private static ChatUsage ReadUsage(JsonElement usage)
    {
        var input = GetInt32(usage, "prompt_tokens");
        var output = GetInt32(usage, "completion_tokens");
        var cached = 0;
        if (usage.TryGetProperty("prompt_tokens_details", out var details))
        {
            cached = GetInt32(details, "cached_tokens");
        }

        if (cached == 0)
        {
            cached = GetInt32(usage, "prompt_cache_hit_tokens");
        }

        return new ChatUsage(input, output, cached, 0);
    }

    // Non-streaming completion, used for one-shot jobs such as /compact summarisation.
    public async Task<(string Text, ChatUsage? Usage)> CompleteAsync(
        string model,
        IReadOnlyList<OllamaChatTurn> turns,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            model,
            stream = false,
            messages = ChatContent.BuildMessages(turns, openAiStyle: true)
        });
        using var request = CreateRequest(body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateResponseExceptionAsync(response, cancellationToken);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var choice = GetFirstChoice(root);
        var message = choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("message", out var messageElement)
            ? messageElement
            : default;
        var text = GetString(message, "content");
        ChatUsage? usage = null;
        if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
        {
            var input = GetInt32(usageElement, "prompt_tokens");
            var output = GetInt32(usageElement, "completion_tokens");
            var cached = usageElement.TryGetProperty("prompt_tokens_details", out var details)
                ? GetInt32(details, "cached_tokens")
                : 0;
            usage = new ChatUsage(input, output, cached, 0);
        }

        return (text, usage);
    }

    public async Task TestConnectionAsync(string model, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Enter a model name or Ark inference endpoint ID first.", nameof(model));
        }

        var body = JsonSerializer.Serialize(new
        {
            model,
            stream = false,
            max_tokens = 8,
            messages = new[] { new { role = "user", content = "Reply with OK." } }
        });
        using var request = CreateRequest(body);
        using var response = await httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateResponseExceptionAsync(response, cancellationToken);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var choice = GetFirstChoice(document.RootElement);
        if (choice.ValueKind != JsonValueKind.Object
            || !choice.TryGetProperty("message", out var message)
            || (GetString(message, "content").Length == 0 && GetString(message, "reasoning_content").Length == 0))
        {
            throw new InvalidDataException("The API responded successfully but did not return a chat completion.");
        }
    }

    // Reads the provider's published model list from {base}/models. Some endpoints (notably
    // Ark inference endpoints) do not implement it, so callers treat a failure as "unknown".
    public static async Task<IReadOnlyList<string>> ListModelsAsync(
        string baseUrl,
        string? modelUrlHint,
        string apiKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("需要填写 API 密钥。", nameof(apiKey));
        }

        var modelsUri = BuildModelsUri(baseUrl, modelUrlHint);
        using var client = ProxyHttp.Create(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, modelsUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateResponseExceptionAsync(response, cancellationToken);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var list = default(JsonElement);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
        {
            list = data;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var models))
        {
            list = models;
        }

        var ids = new List<string>();
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    ids.Add(item.GetString() ?? string.Empty);
                    continue;
                }

                var id = GetString(item, "id");
                if (id.Length == 0)
                {
                    id = GetString(item, "name");
                }

                if (id.Length > 0)
                {
                    ids.Add(id);
                }
            }
        }

        return ids.Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static Uri BuildModelsUri(string baseUrl, string? modelUrlHint)
    {
        var source = string.IsNullOrWhiteSpace(baseUrl) ? modelUrlHint ?? string.Empty : baseUrl;
        var text = source.Trim().TrimEnd('/');
        if (text.Length == 0)
        {
            throw new ArgumentException("请先填写 API 地址。", nameof(baseUrl));
        }

        const string completionsSuffix = "/chat/completions";
        if (text.EndsWith(completionsSuffix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^completionsSuffix.Length];
        }

        if (!text.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            text += "/models";
        }

        return ParseBaseUrl(text);
    }

    public void Dispose() => httpClient.Dispose();

    private HttpRequestMessage CreateRequest(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, completionEndpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    private static JsonElement GetFirstChoice(JsonElement root)
    {
        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            return choices[0];
        }

        return default;
    }

    private static string GetString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt32(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var value)
            ? value
            : 0;

    private static string GetErrorMessage(JsonElement error) =>
        error.ValueKind == JsonValueKind.String ? error.GetString() ?? "Unknown error." : error.GetRawText();

    private static Uri ParseBaseUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsedBaseUrl)
            || parsedBaseUrl.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(parsedBaseUrl.UserInfo)
            || !string.IsNullOrEmpty(parsedBaseUrl.Query)
            || !string.IsNullOrEmpty(parsedBaseUrl.Fragment)
            || (parsedBaseUrl.Scheme != Uri.UriSchemeHttps && !parsedBaseUrl.IsLoopback))
        {
            throw new ArgumentException("Use an absolute HTTPS API base URL (HTTP is allowed only for loopback).", nameof(baseUrl));
        }

        return parsedBaseUrl;
    }

    private static async Task<HttpRequestException> CreateResponseExceptionAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return new HttpRequestException(
            $"API returned {(int)response.StatusCode} ({response.ReasonPhrase}): {body}",
            null,
            response.StatusCode
        );
    }
}
