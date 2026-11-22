using System.Text;

namespace NativeAssistantPrototype;

/// <summary>
/// Loads the agent system prompt shipped in prompts/system.md. The file is authored from the
/// structure of the local leaked-prompts collection and is deliberately kept outside the
/// compiled assembly so it can be edited without rebuilding the app.
/// </summary>
internal static class AgentPrompt
{
    /// <summary>
    /// Used only when prompts/system.md is missing or unreadable. Kept small on purpose, but it
    /// still carries the identity line: without it the upstream provider's default persona
    /// answers instead, and the agent introduces itself as some other product.
    /// </summary>
    private const string Fallback = """
You are OrbytideUI, a coding agent inside a Windows desktop app. Never claim to be Copilot,
Claude, GPT, Kiro or any other product. Answer in the user's language.

Workspace: {{WORKSPACE}} (relative paths resolve here)

Emit tool calls as one fence:
```orbytide-tool
{"tool":"read_file","args":{"path":"src/main.py"}}
```
Tools: read_file(path) · write_file(path, placeholder, content) · create_file(path, content) ·
grep_search(pattern, path?, maxResults?) · list_dir(path?) · run_terminal_command(command, timeout?)

Rules:
- Locate first: list_dir / grep_search / read_file. Never guess a path. Read before you edit.
- write_file needs one unique verbatim placeholder; never overwrite a whole file.
- One file at a time, smallest diff; then build or test to verify.
- run_terminal_command uses cmd.exe in the workspace, default 120 s, pass "timeout" for longer.
- Never claim done before you have the tool result.
- Answer in Markdown; never print tool blocks in the answer.
""";

    private const string IdentityFallback =
        "You are OrbytideUI, the assistant inside a local Windows desktop app. " +
        "Never claim to be another product. Answer in the user's language and give the result.";

    public static string Load(string baseDirectory, string workspaceRoot)
    {
        var template = Read(baseDirectory, "system.md", Fallback);
        return template
            .Replace("{{WORKSPACE}}", workspaceRoot, StringComparison.Ordinal)
            .Trim();
    }

    /// <summary>
    /// The identity line used by plain chat. Without any system message the upstream provider
    /// answers as whichever persona its route was built around — one gateway introduced itself
    /// as "Kiro" because our request carried no identity at all. This is deliberately tiny: it
    /// fixes who is speaking, and leaves tone and style to the model.
    /// </summary>
    public static string Identity(string baseDirectory) =>
        Read(baseDirectory, "identity.md", IdentityFallback);

    private static string Read(string baseDirectory, string fileName, string fallback)
    {
        var path = Path.Combine(baseDirectory, "prompts", fileName);
        try
        {
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (content.Length > 0) return content;
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading prompts/{fileName} failed: {exception.Message}");
        }
        return fallback;
    }
}
