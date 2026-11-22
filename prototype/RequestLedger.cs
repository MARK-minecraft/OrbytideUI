namespace NativeAssistantPrototype;

/// <summary>
/// Remembers what each finished request actually did, so a retry can be refused when the first
/// attempt already touched the disk or ran a command. Retrying is only safe for requests that
/// produced no successful tool call — otherwise a "retry" silently repeats side effects.
/// </summary>
internal sealed class RequestLedger
{
    internal sealed class Outcome
    {
        public int Rounds { get; set; }
        public int ToolCalls { get; set; }
        public int OkCalls { get; set; }
        public int Chars { get; set; }
        public bool Retried { get; set; }
        public bool Cancelled { get; set; }
    }

    private const int Capacity = 32;
    private readonly Dictionary<string, Outcome> entries = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    public Outcome Start(string id)
    {
        var outcome = new Outcome();
        if (string.IsNullOrEmpty(id))
        {
            return outcome;
        }

        // A retry re-enters with the same id. Reuse the record instead of replacing it, or the
        // "already retried" flag would be lost and an empty answer could loop forever.
        if (entries.TryGetValue(id, out var existing))
        {
            existing.Rounds = 0;
            existing.ToolCalls = 0;
            existing.OkCalls = 0;
            existing.Chars = 0;
            existing.Cancelled = false;
            return existing;
        }

        entries[id] = outcome;
        order.Enqueue(id);
        while (order.Count > Capacity)
        {
            entries.Remove(order.Dequeue());
        }

        return outcome;
    }

    public Outcome? Get(string id) =>
        !string.IsNullOrEmpty(id) && entries.TryGetValue(id, out var outcome) ? outcome : null;

    /// <summary>
    /// Only an empty answer with no successful tool call may be retried, and only once.
    /// A cancelled request is never retried automatically: the user stopped it on purpose.
    /// </summary>
    public bool CanRetry(string id)
    {
        var outcome = Get(id);
        return outcome is { Retried: false, Cancelled: false, OkCalls: 0 };
    }
}
