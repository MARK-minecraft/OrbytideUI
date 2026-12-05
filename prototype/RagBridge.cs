namespace NativeAssistantPrototype;

/// <summary>
/// Retrieval for a single turn: ask the workspace, keep only what the model was actually given,
/// and remember it next to the assistant message so opening the conversation later still shows
/// what the answer was based on — even if the document was deleted afterwards.
/// </summary>
public sealed partial class MainWindow
{
    private const int RagTopN = 6;
    private const double RagMinScore = 0.25;

    /// <summary>Citation sets of the open conversation, keyed by the assistant turn they belong to.</summary>
    private readonly List<StoredCitationSet> conversationCitations = [];

    /// <summary>Last retrieval choice, so a regenerate or an automatic retry behaves the same.</summary>
    private RagMode lastRagMode = RagMode.Off;
    private string lastRagWorkspace = string.Empty;

    private async Task<RagOutcome> RetrieveAsync(
        string query,
        string workspaceSlug,
        RagMode mode,
        string requestId,
        CancellationToken cancellationToken)
    {
        var outcome = new RagOutcome { Mode = mode, Workspace = workspaceSlug, Query = query };
        if (mode == RagMode.Off) return outcome;

        if (string.IsNullOrWhiteSpace(workspaceSlug))
        {
            outcome.Error = "尚未选择知识空间";
            return outcome;
        }

        if (!anything.IsReady)
        {
            outcome.Error = "知识引擎未就绪，请先在知识库面板启动";
            return outcome;
        }

        Send("chat.retrieval", new
        {
            requestId,
            state = "searching",
            workspace = workspaceSlug,
            query,
            count = 0,
            message = "正在检索知识库…"
        });

        try
        {
            var result = await anything.Client.VectorSearchAsync(
                workspaceSlug, query, RagTopN, RagMinScore, cancellationToken);

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                outcome.Error = result.Error;
                return outcome;
            }

            outcome.Searched = true;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in result.Sources ?? [])
            {
                var text = (source.Text ?? string.Empty).Trim();
                if (text.Length == 0) continue;

                var location = string.IsNullOrWhiteSpace(source.ChunkSource)
                    ? source.DocPath
                    : source.ChunkSource;
                // The same document can be hit through several chunks that start identically;
                // showing three copies of one paragraph is noise, not evidence.
                var key = location + "|" + text[..Math.Min(96, text.Length)];
                if (!seen.Add(key)) continue;

                outcome.Sources.Add(new Citation
                {
                    CitationId = $"c{outcome.Sources.Count + 1}",
                    Title = string.IsNullOrWhiteSpace(source.Title) ? "(未命名文档)" : source.Title,
                    DocPath = source.DocPath ?? string.Empty,
                    ChunkSource = source.ChunkSource ?? string.Empty,
                    Url = source.Url ?? string.Empty,
                    Text = text,
                    Score = source.Score ?? 0,
                    Published = source.Published,
                    WordCount = source.WordCount,
                    TokenCountEstimate = source.TokenCountEstimate
                });
            }

            return outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Retrieval failing must not lose the user's question: it becomes a visible,
            // recoverable state and the turn continues (chat mode) or refuses (query mode).
            PrototypeLog.Write($"Retrieval failed: {exception.Message}");
            outcome.Error = exception.Message;
            return outcome;
        }
    }

    private void RememberCitations(RagOutcome outcome, int turnIndex, string model)
    {
        conversationCitations.RemoveAll(set => set.TurnIndex == turnIndex);
        if (!outcome.Searched) return;
        conversationCitations.Add(new StoredCitationSet
        {
            TurnIndex = turnIndex,
            Query = outcome.Query,
            Mode = outcome.Mode.ToString().ToLowerInvariant(),
            Workspace = outcome.Workspace,
            Model = model,
            Sources = [.. outcome.Sources]
        });
    }

    /// <summary>
    /// Drops the citations of a turn that is being regenerated. Keeping them would pair the new
    /// answer with the old sources — the exact "looks true, is not" failure the order forbids.
    /// </summary>
    private void ForgetCitationsFrom(int turnIndex) =>
        conversationCitations.RemoveAll(set => set.TurnIndex >= turnIndex);

    private object[] CitationsFor(int turnIndex) => conversationCitations
        .Where(set => set.TurnIndex == turnIndex)
        .SelectMany(set => set.Sources)
        .Select(source => source.Payload())
        .ToArray();
}

/// <summary>One retrieval episode, stored beside the conversation instead of inside the text.</summary>
internal sealed class StoredCitationSet
{
    public int TurnIndex { get; set; }
    public string Query { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string Workspace { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public List<Citation> Sources { get; set; } = [];
}
