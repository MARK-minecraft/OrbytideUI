namespace NativeAssistantPrototype;

/// <summary>
/// Where things live and what the app can currently do: the knowledge folder and its one-time
/// migration, the engine's install path, the writable-directory probes, and the two small
/// answers the page asks for (context window, crash-report context).
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// Knowledge base data lives next to the chat sessions so one folder holds everything
    /// worth migrating. The pre-2026-11 layout kept it in <c>anythingllm/</c>; move it once.
    /// </summary>
    private static string KnowledgeRoot(string dataRoot)
    {
        var knowledge = Path.Combine(dataRoot, "knowledge");
        var legacy = Path.Combine(dataRoot, "anythingllm");
        try
        {
            if (Directory.Exists(legacy) && !Directory.Exists(knowledge))
            {
                Directory.CreateDirectory(knowledge);
                foreach (var file in Directory.EnumerateFiles(legacy))
                {
                    var target = Path.Combine(knowledge, Path.GetFileName(file));
                    if (!File.Exists(target)) File.Copy(file, target, overwrite: false);
                }
                PrototypeLog.Write("Moved AnythingLLM data into knowledge/");
            }
            Directory.CreateDirectory(knowledge);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Preparing the knowledge folder failed: {exception.Message}");
        }
        return knowledge;
    }

    /// <summary>
    /// Locates the knowledge engine. The repository carries it at services/anythingllm and a
    /// published build puts the same folder beside the exe. The old anything-llm-master
    /// checkout is only a development fallback, never a requirement.
    /// </summary>
    private static string FindAnythingServiceRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        var bundled = Path.Combine(baseDir, "services", "anythingllm");
        if (File.Exists(Path.Combine(bundled, "server", "package.json"))) return bundled;

        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "services", "anythingllm");
            if (File.Exists(Path.Combine(candidate, "server", "package.json"))) return candidate;
        }
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var reference = Path.Combine(dir.FullName, "anything-llm-master");
            if (File.Exists(Path.Combine(reference, "server", "package.json"))) return reference;
        }
        return bundled;
    }

    private IReadOnlyList<ProbeResult> RefreshProbes()
    {
        probes = Diagnostics.Run(dataRoot, workspace.Root);
        return probes;
    }

    /// <summary>Context window for the selected model, plus whether it is only a guess.</summary>
    private object ContextPayload()
    {
        var model = settings.GetSelectedModel();
        var max = TokenBudget.ContextFor(model?.MaxInputTokens ?? 0, out var estimated);
        return new { maxInputTokens = max, budgetEstimated = estimated };
    }

    /// <summary>Extra lines for a crash report: what the app was doing when it died.</summary>
    private string DescribeRuntimeState()
    {
        var active = conversations.FirstOrDefault(item => item.Id == activeConversationId);
        return string.Join(Environment.NewLine,
            $"session      : {activeConversationId ?? "(none)"}",
            $"title        : {activeConversationTitle}",
            $"mode         : {activeMode}",
            $"turns        : {turns.Count}",
            $"workspace    : {workspace.Root}",
            $"ide running  : {ide.IsRunning}",
            $"knowledge up : {anything.IsRunning}",
            $"providers    : {settings.Connections.Count}",
            $"model        : {settings.SelectedModelId}",
            $"budget est.  : {budgetEstimated}",
            $"probes       : {string.Join(", ", probes.Select(item => $"{item.Label}={(item.Writable ? "ok" : "fail")}"))}");
    }
}
