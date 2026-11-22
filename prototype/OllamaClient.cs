using System.Runtime.CompilerServices;
using System.Text.Json;

namespace NativeAssistantPrototype;

internal sealed record OllamaChatTurn(
    string Role,
    string Content,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<string>? Images = null);

/// <summary>
/// Builds message payloads for both Ollama (images[]) and OpenAI-compatible
/// (content: [{type:"image_url"}]) vision formats.
/// </summary>
internal static class ChatContent
{
    public static object[] BuildMessages(IReadOnlyList<OllamaChatTurn> turns, bool openAiStyle)
    {
        var messages = new object[turns.Count];
        for (var index = 0; index < turns.Count; index++)
        {
            var turn = turns[index];
            var images = turn.Images?.Where(image => !string.IsNullOrWhiteSpace(image)).ToArray()
                         ?? Array.Empty<string>();
            var message = new Dictionary<string, object> { ["role"] = turn.Role };
            if (images.Length == 0)
            {
                message["content"] = turn.Content;
            }
            else if (!openAiStyle)
            {
                message["content"] = turn.Content;
                message["images"] = images.Select(StripDataUrl).ToArray();
            }
            else
            {
                var parts = new List<object> { new { type = "text", text = turn.Content } };
                foreach (var image in images)
                {
                    parts.Add(new { type = "image_url", image_url = new { url = image } });
                }
                message["content"] = parts;
            }
            messages[index] = message;
        }
        return messages;
    }

    private static string StripDataUrl(string value)
    {
        var comma = value.IndexOf(',');
        return value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0
            ? value[(comma + 1)..]
            : value;
    }
}

internal sealed record ChatUsage(int InputTokens, int OutputTokens, int CachedTokens, long DurationMs);

internal sealed record OllamaChatDelta(string Content, string Thinking, bool IsDone, ChatUsage? Usage = null);

internal sealed class OllamaClient : IDisposable
{
    private readonly HttpClient httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Uri endpoint;

    public OllamaClient(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var parsedEndpoint)
            || parsedEndpoint.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(parsedEndpoint.UserInfo)
            || !string.IsNullOrEmpty(parsedEndpoint.Query)
            || !string.IsNullOrEmpty(parsedEndpoint.Fragment))
        {
            throw new ArgumentException("The Ollama endpoint must be an absolute HTTP or HTTPS URL.", nameof(endpoint));
        }

        this.endpoint = new Uri(parsedEndpoint.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
    }

    public async Task<IReadOnlyList<string>> GetModelNamesAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(new Uri(endpoint, "api/tags"), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"Ollama returned {(int)response.StatusCode} ({response.ReasonPhrase}): {body}",
                null,
                response.StatusCode
            );
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("models", out var models)
            || models.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Ollama returned a model list in an unexpected format.");
        }

        return models
            .EnumerateArray()
            .Select(model => model.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();
    }

    public async IAsyncEnumerable<OllamaChatDelta> StreamChatAsync(
        string model,
        IReadOnlyList<OllamaChatTurn> turns,
        bool thinkingEnabled,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var body = thinkingEnabled
            ? JsonSerializer.Serialize(new
            {
                model,
                stream = true,
                think = true,
                messages = ChatContent.BuildMessages(turns, openAiStyle: false)
            })
            : JsonSerializer.Serialize(new
            {
                model,
                stream = true,
                messages = ChatContent.BuildMessages(turns, openAiStyle: false)
            });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "api/chat"))
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"Ollama returned {(int)response.StatusCode} ({response.ReasonPhrase}): {errorBody}",
                null,
                response.StatusCode
            );
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var receivedDone = false;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                throw new InvalidOperationException($"Ollama could not complete the request: {error.GetString()}");
            }

            var message = root.TryGetProperty("message", out var responseMessage)
                ? responseMessage
                : default;
            var content = GetString(message, "content");
            var thinking = GetString(message, "thinking");
            var isDone = root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True;
            ChatUsage? usage = null;
            if (isDone)
            {
                // Ollama reports timings in nanoseconds.
                var durationNs = GetInt64(root, "eval_duration");
                usage = new ChatUsage(
                    GetInt32(root, "prompt_eval_count"),
                    GetInt32(root, "eval_count"),
                    0,
                    durationNs / 1_000_000);
            }

            receivedDone |= isDone;

            yield return new OllamaChatDelta(content, thinking, isDone, usage);
        }

        if (!receivedDone)
        {
            throw new IOException("The Ollama response ended before the model finished generating.");
        }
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
            messages = ChatContent.BuildMessages(turns, openAiStyle: false)
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "api/chat"))
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"Ollama returned {(int)response.StatusCode} ({response.ReasonPhrase}): {errorBody}",
                null,
                response.StatusCode
            );
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException($"Ollama could not complete the request: {error.GetString()}");
        }

        var message = root.TryGetProperty("message", out var responseMessage) ? responseMessage : default;
        var text = GetString(message, "content");
        ChatUsage? usage = null;
        var promptTokens = GetInt32(root, "prompt_eval_count");
        var evalTokens = GetInt32(root, "eval_count");
        if (promptTokens > 0 || evalTokens > 0)
        {
            var durationNs = GetInt64(root, "eval_duration");
            usage = new ChatUsage(promptTokens, evalTokens, 0, durationNs / 1_000_000);
        }

        return (text, usage);
    }

    public void Dispose() => httpClient.Dispose();

    private static string GetString(JsonElement element, string propertyName) =>        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt32(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var value)
            ? value
            : 0;

    private static long GetInt64(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt64(out var value)
            ? value
            : 0;
}
