using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// A single SSE event as parsed by <see cref="SseDecoder"/>. <paramref name="Event"/> is the
/// <c>event:</c> line (may be null), <paramref name="Data"/> is the joined <c>data:</c> payload
/// (may be null for a keep-alive comment-only block), and <paramref name="Id"/> carries the
/// optional <c>id:</c> field.
/// </summary>
public readonly record struct SseEvent(string? Event, string? Data, string? Id)
{
    /// <summary>True when the stream signalled the end (AnythingLLM sends <c>data: [DONE]</c>).</summary>
    public bool IsDone => Data is not null && Data.Trim() == "[DONE]";
}

/// <summary>
/// Incremental Server-Sent Events decoder. It consumes arbitrary byte chunks (down to one byte
/// at a time) and yields complete events as they are delimited by a blank line, so a response is
/// never buffered whole and re-parsed. It handles CRLF/LF/CR line endings, multi-line
/// <c>data:</c>, <c>event:</c>/<c>id:</c>/<c>retry:</c> fields, and <c>:</c> comment/keep-alive
/// lines. AnythingLLM's <c>[DONE]</c> close marker is surfaced via <see cref="SseEvent.IsDone"/>.
/// </summary>
public sealed class SseDecoder
{
    private readonly StringBuilder buffer = new();
    private readonly StringBuilder data = new();
    private string? eventName;
    private string? eventId;

    /// <summary>
    /// Feeds a chunk (possibly partial) and returns every event that became complete.
    /// Returns an empty list when no full event is ready yet.
    /// </summary>
    public List<SseEvent> Feed(string chunk)
    {
        var events = new List<SseEvent>();
        foreach (var c in chunk)
        {
            buffer.Append(c);
            if (c != '\n') continue;

            var line = buffer.ToString();
            buffer.Clear();
            ProcessLine(line, events);
        }
        return events;
    }

    /// <summary>
    /// Flushes a trailing event that was not terminated by a blank line (stream closed mid-event).
    /// Call this after the final <see cref="Feed"/> when the source has ended.
    /// </summary>
    public SseEvent? Flush()
    {
        // Any bytes not yet newline-terminated still form a final line.
        if (buffer.Length > 0)
        {
            ProcessLine(buffer.ToString(), null);
            buffer.Clear();
        }
        return TakeEvent();
    }

    private void ProcessLine(string rawLine, List<SseEvent>? events)
    {
        var line = rawLine;
        if (line.EndsWith('\n')) line = line[..^1];
        if (line.EndsWith('\r')) line = line[..^1];

        // Blank line: the current event is complete.
        if (line.Length == 0)
        {
            var completed = TakeEvent();
            if (completed is not null && events is not null) events.Add(completed.Value);
            return;
        }

        // Comment / keep-alive: ignore.
        if (line[0] == ':') return;

        var colon = line.IndexOf(':');
        string field;
        string value;
        if (colon < 0)
        {
            field = line;
            value = string.Empty;
        }
        else
        {
            field = line[..colon];
            value = line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
        }

        switch (field)
        {
            case "data":
                if (data.Length > 0) data.Append('\n');
                data.Append(value);
                break;
            case "event":
                eventName = value;
                break;
            case "id":
                eventId = value;
                break;
            case "retry":
                // Not needed by the chat client; parsed and ignored for spec completeness.
                break;
        }
    }

    private SseEvent? TakeEvent()
    {
        // A comment-only block (keep-alive) yields no data, event or id.
        if (data.Length == 0 && eventName is null && eventId is null) return null;

        var result = new SseEvent(eventName, data.Length == 0 ? null : data.ToString(), eventId);
        data.Clear();
        eventName = null;
        eventId = null;
        return result;
    }

    /// <summary>Convenience: parse a JSON <c>data:</c> payload into <typeparamref name="T"/>.</summary>
    public static T? ParseData<T>(SseEvent e, JsonSerializerOptions? options = null)
    {
        if (e.Data is null) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(e.Data, options);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
