namespace NativeAssistantPrototype;

/// <summary>One tool result as the model should see it.</summary>
internal sealed record ToolObservation(string Name, string Args, bool Ok, string Output);

/// <summary>
/// An isolated context for one Agent task. It deliberately does NOT use the chat history:
/// long casual conversations must not pollute tool-call judgement. Only the system prompt,
/// the current task and the tool loop live here.
/// <para>
/// The loop is stored as a real three-part transcript — assistant text, then a user message
/// carrying <c>&lt;tool_response&gt;</c> blocks — instead of a flat list of "tool step" notes.
/// Flattening it made the model forget what it had just promised to do and repeat the same
/// call; seeing its own words again is what keeps a multi-file task coherent.
/// </para>
/// <para>
/// The budget is measured in <b>tokens</b> (see <see cref="TokenBudget"/>), not characters:
/// the same character count is 3x more expensive in Chinese, which used to let the context
/// grow past the model's window before compaction ever triggered.
/// </para>
/// </summary>
internal sealed class AgentContext
{
    private readonly string system;
    private readonly string task;
    private readonly List<Turn> turns = [];
    private readonly int budget;
    private readonly List<string> changedFiles = [];
    private readonly List<string> failures = [];
    private int toolCount;

    public AgentContext(string system, string task, int budgetTokens)
    {
        this.system = system;
        this.task = task;
        budget = Math.Clamp(budgetTokens, 2_000, 120_000);
    }

    public int Compactions { get; private set; }
    public int StepCount => toolCount;
    public int RoundCount => turns.Count(turn => turn.Role == "assistant");
    public int TokenCount => TokenBudget.Estimate(system) + TokenBudget.Estimate(task)
                             + turns.Sum(turn => TokenBudget.Estimate(turn.Content));
    public int Budget => budget;

    /// <summary>
    /// Records one completed round: what the model said (tool blocks included) followed by the
    /// observations it must reason about next.
    /// </summary>
    public void AddRound(string assistantRaw, IReadOnlyList<ToolObservation> observations)
    {
        var speech = Shorten(assistantRaw.Trim(), 8_000);
        if (speech.Length > 0)
        {
            turns.Add(new Turn("assistant", speech));
        }

        if (observations.Count == 0)
        {
            return;
        }

        toolCount += observations.Count;
        var body = new System.Text.StringBuilder();
        foreach (var observation in observations)
        {
            NoteOutcome(observation);
            body.Append("<tool_response tool=\"").Append(observation.Name)
                .Append("\" ok=\"").Append(observation.Ok ? "true" : "false").Append("\">\n");
            if (!string.IsNullOrWhiteSpace(observation.Args))
            {
                body.Append("args: ").Append(Shorten(observation.Args, 600)).Append('\n');
            }

            body.Append(Shorten(observation.Output, 4_000)).Append("\n</tool_response>\n");
        }

        turns.Add(new Turn("user", body.ToString().TrimEnd()));
        CompactIfNeeded();
    }

    /// <summary>A nudge is a user message without an assistant turn — used when a round came back empty.</summary>
    public void AddNudge(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        // Tagged so that, when it merges into the task message, it still reads as the host
        // talking rather than as part of the user's request.
        turns.Add(new Turn("user", "[host] " + message.Trim()));
    }

    private void CompactIfNeeded()
    {
        // Compact at 70% instead of at the wall: one more tool result can be several thousand
        // tokens, and hitting the ceiling mid-round produces a hard provider error.
        if (TokenCount <= budget * 0.7 || turns.Count <= 8) return;

        // Keep the last three exchanges verbatim (two turns each) and fold the rest into one
        // note. Folding by round keeps assistant/user alternation intact, which some providers
        // enforce even for text-only tool protocols.
        const int keepTurns = 6;
        var older = turns.Take(turns.Count - keepTurns).ToList();
        var lines = new List<string>
        {
            "[compacted] earlier rounds — full output stays in the Agent trail:"
        };
        // The three facts a resumed task cannot afford to lose: what the plan was, what changed,
        // and what is still broken. They are tracked from tool results, not re-derived from prose.
        if (changedFiles.Count > 0)
        {
            lines.Add("files changed: " + string.Join(", ", changedFiles.TakeLast(8)));
        }
        if (failures.Count > 0)
        {
            lines.Add("calls that failed: " + string.Join(" | ", failures.TakeLast(3)));
            lines.Add("blocked by: " + failures[^1]);
        }

        for (var i = 0; i < older.Count; i += 2)
        {
            var said = older[i];
            var saw = i + 1 < older.Count ? older[i + 1] : null;
            if (said.Role == "assistant")
            {
                // The first assistant turn usually holds the plan; keep more of it than the rest.
                lines.Add(i == 0
                    ? "plan: " + Shorten(said.Content.Replace('\n', ' '), 300)
                    : "- said: " + Shorten(said.Content.Replace('\n', ' '), 200));
            }
            else if (said.Content.StartsWith("[compacted]", StringComparison.Ordinal))
            {
                // Never fold a previous summary again: the detail it holds is already gone from
                // the transcript, so shortening it a second time would erase history for good.
                lines.Add(said.Content);
            }
            if (saw is not null)
            {
                lines.Add("  saw:  " + Shorten(saw.Content.Replace('\n', ' '), 260));
            }
        }

        turns.RemoveRange(0, older.Count);
        turns.Insert(0, new Turn("user", string.Join('\n', lines)));
        Compactions++;
    }

    public IReadOnlyList<OllamaChatTurn> Build()
    {
        var transcript = new List<OllamaChatTurn>(turns.Count + 2)
        {
            new("system", system),
            new("user", task)
        };
        foreach (var turn in turns)
        {
            // Providers reject empty content; a round that produced nothing is represented by the
            // nudge or the next tool_response instead.
            if (turn.Content.Length == 0)
            {
                continue;
            }

            // A nudge right after a tool_response, or the compacted note right before a kept
            // tool_response, would otherwise produce two user messages in a row. Some providers
            // reject that outright, so adjacent same-role turns are merged.
            if (transcript.Count > 0 && transcript[^1].Role == turn.Role)
            {
                transcript[^1] = new OllamaChatTurn(
                    turn.Role, transcript[^1].Content + "\n\n" + turn.Content);
                continue;
            }

            transcript.Add(new OllamaChatTurn(turn.Role, turn.Content));
        }
        return transcript;
    }

    public string Status() =>
        $"工具 {toolCount} 次 · 上下文约 {TokenCount} tokens（预算 {budget}）· 压缩 {Compactions} 次";

    private static string Shorten(string value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty
        : value.Length <= max ? value
        : value[..max] + "…";

    private void NoteOutcome(ToolObservation observation)
    {
        if (observation.Ok)
        {
            if (observation.Name is "write_file" or "create_file"
                && TryPath(observation.Args, out var path)
                && !changedFiles.Contains(path))
            {
                changedFiles.Add(path);
                if (changedFiles.Count > 12) changedFiles.RemoveAt(0);
            }
            return;
        }

        failures.Add($"{observation.Name}: {FirstLine(observation.Output, 120)}");
        if (failures.Count > 8) failures.RemoveAt(0);
    }

    private static bool TryPath(string argsJson, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrEmpty(argsJson)) return false;
        var match = System.Text.RegularExpressions.Regex.Match(
            argsJson, "\"path\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        if (!match.Success) return false;
        path = match.Groups[1].Value.Replace("\\\\", "\\");
        return path.Length > 0;
    }

    private static string FirstLine(string text, int max)
    {
        var line = (text ?? string.Empty).Trim();
        var newline = line.IndexOf('\n');
        if (newline > 0) line = line[..newline];
        return Shorten(line, max);
    }

    private sealed record Turn(string Role, string Content);
}
