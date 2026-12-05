using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NativeAssistantPrototype;

internal sealed record AgentToolCall(string Name, Dictionary<string, string> Args);

internal sealed record AgentToolResult(bool Ok, string Output);

/// <summary>
/// Parses the tool protocol. The prompt asks for a single fenced <c>orbytide-tool</c> block,
/// but real models rarely obey a bespoke protocol verbatim: GLM/Qwen emit
/// <c>&lt;tool_call&gt;{...}&lt;/tool_call&gt;</c>, DeepSeek wraps reasoning in
/// <c>&lt;think&gt;</c>, others answer with a bare JSON object or a ```json fence. All of those
/// shapes are accepted here, tool names and argument names are aliased to one canonical set,
/// and every protocol artefact is stripped before text reaches the UI or the saved history.
/// </summary>
internal static class AgentTools
{
    /// <summary>Soft ceiling for parallel calls inside one round (mirrors the tool schema).</summary>
    public const int MaxCallsPerRound = 4;

    private static readonly Regex OrbytideBlock = new(
        @"```[ \t]*orbytide-tool[ \t]*\r?\n([\s\S]*?)```",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AnyFence = new(
        @"```[ \t]*(?:json|javascript|js|tool|tool_call)?[ \t]*\r?\n([\s\S]*?)```",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ToolCallTag = new(
        @"<tool_call>\s*([\s\S]*?)\s*</tool_call>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FunctionTag = new(
        @"<function_call>\s*([\s\S]*?)\s*</function_call>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ArgKeyValue = new(
        @"<arg_key>\s*(?<k>[^<]+?)\s*</arg_key>\s*<arg_value>\s*(?<v>[\s\S]*?)\s*</arg_value>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ThinkBlock = new(
        @"<think\b[^>]*>[\s\S]*?</think\s*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LooseProtocolTag = new(
        @"</?(?:think|tool_call|function_call|tool_response|result)\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Tool name aliases: what models call things versus what the host implements.</summary>
    private static readonly Dictionary<string, string> NameAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["read"] = "read_file",
        ["readfile"] = "read_file",
        ["read_file"] = "read_file",
        ["view"] = "read_file",
        ["view_file"] = "read_file",
        ["cat"] = "read_file",
        ["open_file"] = "read_file",
        ["get_file"] = "read_file",

        ["edit"] = "write_file",
        ["edit_file"] = "write_file",
        ["write"] = "write_file",
        ["write_file"] = "write_file",
        ["replace_in_file"] = "write_file",
        ["str_replace"] = "write_file",
        ["str_replace_editor"] = "write_file",
        ["apply_patch"] = "write_file",
        ["update_file"] = "write_file",

        ["create"] = "create_file",
        ["create_file"] = "create_file",
        ["new_file"] = "create_file",
        ["touch"] = "create_file",

        ["ls"] = "list_dir",
        ["dir"] = "list_dir",
        ["list"] = "list_dir",
        ["list_dir"] = "list_dir",
        ["list_files"] = "list_dir",
        ["list_directory"] = "list_dir",
        ["listdir"] = "list_dir",

        ["grep"] = "grep_search",
        ["search"] = "grep_search",
        ["find"] = "grep_search",
        ["rg"] = "grep_search",
        ["grep_search"] = "grep_search",
        ["search_files"] = "grep_search",
        ["codebase_search"] = "grep_search",
        ["glob"] = "grep_search",

        ["bash"] = "run_terminal_command",
        ["sh"] = "run_terminal_command",
        ["shell"] = "run_terminal_command",
        ["cmd"] = "run_terminal_command",
        ["terminal"] = "run_terminal_command",
        ["run_command"] = "run_terminal_command",
        ["execute_command"] = "run_terminal_command",
        ["execute_bash"] = "run_terminal_command",
        ["run_terminal_command"] = "run_terminal_command",
        ["run_terminal_cmd"] = "run_terminal_command"
    };

    /// <summary>Argument aliases per canonical tool, so foreign schemas still land correctly.</summary>
    private static readonly Dictionary<string, string[]> ArgAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["path"] = ["path", "file", "file_path", "filepath", "filename", "target", "uri", "directory", "dir"],
        ["placeholder"] = ["placeholder", "old", "old_string", "old_text", "search", "find", "target_text", "original"],
        ["content"] = ["content", "new", "new_string", "new_text", "text", "replacement", "body", "code"],
        ["pattern"] = ["pattern", "query", "regex", "search", "keyword", "q"],
        ["command"] = ["command", "cmd", "script", "shell", "line"],
        ["path_scope"] = ["path", "dir", "directory", "scope", "cwd"],
        ["maxResults"] = ["maxResults", "limit", "max_results", "top_k", "count"],
        ["timeout"] = ["timeout", "timeout_seconds", "seconds", "max_seconds"]
    };

    public static string CanonicalName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return trimmed;
        if (NameAliases.TryGetValue(trimmed, out var canonical)) return canonical;
        // Tool names sometimes arrive namespaced (`tools.read_file`) or camel-cased.
        var tail = trimmed.Split('.', '/', ':').LastOrDefault() ?? trimmed;
        if (NameAliases.TryGetValue(tail, out canonical)) return canonical;
        var snake = Regex.Replace(trimmed, "(?<!^)([A-Z])", "_$1").ToLowerInvariant();
        return NameAliases.TryGetValue(snake, out canonical) ? canonical : trimmed;
    }

    public static List<AgentToolCall> Parse(string text)
    {
        var calls = new List<AgentToolCall>();
        if (string.IsNullOrWhiteSpace(text)) return calls;

        foreach (Match match in OrbytideBlock.Matches(text))
        {
            Collect(calls, match.Groups[1].Value);
            if (calls.Count >= MaxCallsPerRound) return calls;
        }

        foreach (Match match in ToolCallTag.Matches(text))
        {
            Collect(calls, match.Groups[1].Value);
            if (calls.Count >= MaxCallsPerRound) return calls;
        }

        foreach (Match match in FunctionTag.Matches(text))
        {
            Collect(calls, match.Groups[1].Value);
            if (calls.Count >= MaxCallsPerRound) return calls;
        }

        if (calls.Count > 0) return calls;

        // No tag at all: accept a JSON fence or a bare JSON object/array as a tool request.
        foreach (Match match in AnyFence.Matches(text))
        {
            var body = match.Groups[1].Value.Trim();
            if (!LooksLikeToolJson(body)) continue;
            Collect(calls, body);
            if (calls.Count >= MaxCallsPerRound) return calls;
        }

        if (calls.Count == 0)
        {
            var bare = text.Trim();
            if (bare.StartsWith('{') || bare.StartsWith('['))
            {
                Collect(calls, bare);
            }
            else
            {
                var start = bare.IndexOf('{');
                var end = bare.LastIndexOf('}');
                if (start >= 0 && end > start)
                {
                    var slice = bare[start..(end + 1)];
                    if (LooksLikeToolJson(slice)) Collect(calls, slice);
                }
            }
        }

        return calls;
    }

    private static bool LooksLikeToolJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var probe = body.Length > 400 ? body[..400] : body;
        return probe.Contains("\"tool\"", StringComparison.OrdinalIgnoreCase)
               || probe.Contains("\"name\"", StringComparison.OrdinalIgnoreCase)
               || probe.Contains("\"arguments\"", StringComparison.OrdinalIgnoreCase)
               || probe.Contains("\"args\"", StringComparison.OrdinalIgnoreCase);
    }

    private static void Collect(List<AgentToolCall> calls, string raw)
    {
        var body = raw.Trim();
        if (body.Length == 0) return;

        // `<arg_key>` / `<arg_value>` pair form used by some GLM builds.
        if (ArgKeyValue.IsMatch(body) && !body.TrimStart().StartsWith('{'))
        {
            var nameMatch = Regex.Match(body, @"(?:name\s*[=:]\s*|function\s*[=:]\s*)?[""']?([a-zA-Z_][\w.\-]*)[""']?",
                RegexOptions.IgnoreCase);
            var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match pair in ArgKeyValue.Matches(body))
            {
                pairs[pair.Groups["k"].Value.Trim()] = pair.Groups["v"].Value;
            }
            if (pairs.Count > 0)
            {
                Add(calls, nameMatch.Success ? nameMatch.Groups[1].Value : "read_file", pairs);
            }
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray()) AddElement(calls, item);
            }
            else
            {
                AddElement(calls, root);
            }
        }
        catch (JsonException)
        {
            // Truncated or double-escaped JSON: try to repair the common cases.
            var repaired = body.Replace("\r", " ").Replace("\n", "\\n");
            try
            {
                using var document = JsonDocument.Parse(repaired);
                AddElement(calls, document.RootElement);
            }
            catch (JsonException)
            {
                // Unparseable: leave it out. The model sees no result and can retry.
            }
        }
    }

    private static void AddElement(List<AgentToolCall> calls, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return;

        string? name = null;
        JsonElement arguments = default;
        var hasArguments = false;

        if (element.TryGetProperty("tool", out var tool) && tool.ValueKind == JsonValueKind.String)
        {
            name = tool.GetString();
        }
        else if (element.TryGetProperty("function", out var function))
        {
            // OpenAI tool_calls shape: {"function":{"name":..,"arguments":"{...}"}}
            if (function.ValueKind == JsonValueKind.Object)
            {
                if (function.TryGetProperty("name", out var fnName) && fnName.ValueKind == JsonValueKind.String)
                {
                    name = fnName.GetString();
                }
                if (function.TryGetProperty("arguments", out var fnArgs))
                {
                    if (fnArgs.ValueKind == JsonValueKind.String)
                    {
                        AddByRawJson(calls, name, fnArgs.GetString());
                        return;
                    }
                    arguments = fnArgs;
                    hasArguments = true;
                }
            }
        }
        else if (element.TryGetProperty("name", out var plainName) && plainName.ValueKind == JsonValueKind.String)
        {
            name = plainName.GetString();
        }

        if (string.IsNullOrWhiteSpace(name)) return;

        if (!hasArguments)
        {
            if (element.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
            {
                arguments = args;
                hasArguments = true;
            }
            else if (element.TryGetProperty("arguments", out var argumentsElement))
            {
                if (argumentsElement.ValueKind == JsonValueKind.String)
                {
                    AddByRawJson(calls, name, argumentsElement.GetString());
                    return;
                }
                arguments = argumentsElement;
                hasArguments = true;
            }
            else if (element.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object)
            {
                arguments = parameters;
                hasArguments = true;
            }
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (hasArguments && arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.ToString();
            }
        }

        // Some models put the arguments next to the name instead of nesting them.
        if (map.Count == 0)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("tool") || property.NameEquals("name")
                    || property.NameEquals("function") || property.NameEquals("type"))
                {
                    continue;
                }
                map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.ToString();
            }
        }

        Add(calls, name, map);
    }

    private static void AddByRawJson(List<AgentToolCall> calls, string? name, string? raw)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(raw)) return;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? string.Empty
                        : property.Value.ToString();
                }
            }
        }
        catch (JsonException)
        {
            return;
        }
        Add(calls, name, map);
    }

    private static void Add(List<AgentToolCall> calls, string name, Dictionary<string, string> args)
    {
        var canonical = CanonicalName(name);
        if (canonical.Length == 0 || calls.Count >= MaxCallsPerRound) return;
        calls.Add(new AgentToolCall(canonical, NormalizeArgs(canonical, args)));
    }

    /// <summary>Maps whatever the model called its arguments onto the names the host expects.</summary>
    public static Dictionary<string, string> NormalizeArgs(string tool, Dictionary<string, string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in args)
        {
            var key = ResolveArgName(tool, pair.Key) ?? pair.Key;
            if (!result.ContainsKey(key)) result[key] = pair.Value;
        }
        return result;
    }

    private static string? ResolveArgName(string tool, string name)
    {
        if (tool == "run_terminal_command" && name.Equals("path", StringComparison.OrdinalIgnoreCase))
        {
            // bash-style calls often carry a "path" that is really the working directory.
            return "cwd";
        }
        foreach (var (canonical, aliases) in ArgAliases)
        {
            if (aliases.Contains(name, StringComparer.OrdinalIgnoreCase)) return canonical;
        }
        return null;
    }

    /// <summary>
    /// Everything a model may wrap its tool call in, removed from user-visible text: fenced
    /// tool blocks, XML tool tags, reasoning blocks and stray protocol tags.
    /// </summary>
    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var cleaned = OrbytideBlock.Replace(text, string.Empty);
        cleaned = ToolCallTag.Replace(cleaned, string.Empty);
        cleaned = FunctionTag.Replace(cleaned, string.Empty);
        cleaned = ThinkBlock.Replace(cleaned, string.Empty);
        cleaned = LooseProtocolTag.Replace(cleaned, string.Empty);
        cleaned = Regex.Replace(cleaned, @"\n{3,}", "\n\n");
        return cleaned.Trim();
    }

    /// <summary>Reasoning blocks the model emitted inline, surfaced as the separate "thinking" channel.</summary>
    public static string ExtractThinking(string text, string existing)
    {
        if (string.IsNullOrEmpty(text)) return existing;
        var builder = new StringBuilder(existing ?? string.Empty);
        foreach (Match match in Regex.Matches(text, @"<think\b[^>]*>([\s\S]*?)</think\s*>",
                     RegexOptions.IgnoreCase))
        {
            var body = match.Groups[1].Value.Trim();
            if (body.Length > 0) builder.Append(body);
        }
        return builder.ToString();
    }

    /// <summary>Tools that change the disk or start a process can need the user's approval.</summary>
    public static bool RequiresApproval(string name) =>
        name is "write_file" or "create_file" or "run_terminal_command";

    // Read-only commands a coding session runs constantly. Anything that can be chained with
    // another command is excluded below, so "dir" is safe but "dir && del *" is not.
    private static readonly string[] SafeCommands =
    [
        "dir", "type", "where", "findstr", "cd", "echo", "set", "ver", "whoami", "hostname",
        "git status", "git diff", "git log", "git show", "git branch",
        "node --version", "npm --version", "python --version", "pip --version",
        "dotnet --info", "dotnet --version", "dotnet build", "dotnet test"
    ];

    /// <summary>
    /// True for commands that only read. Pipes, redirection and chaining disqualify a command
    /// outright: the allow-list matches the first word, not the whole line.
    /// </summary>
    public static bool IsSafeCommand(string command)
    {
        var text = (command ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        if (text.IndexOfAny(['&', '|', '>', '<', ';', '`']) >= 0) return false;
        foreach (var prefix in SafeCommands)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (text.Length == prefix.Length) return true;
            if (char.IsWhiteSpace(text[prefix.Length])) return true;
        }
        return false;
    }

    /// <summary>
    /// Reasoning removed, everything else kept — including tool calls. This is what goes back to
    /// the model as its own previous turn: replaying a closed <c>&lt;think&gt;</c> block makes the
    /// next round look unfinished, while dropping the tool call loses what it just did.
    /// </summary>
    public static string StripThinking(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : ThinkBlock.Replace(text, string.Empty).Trim();

    /// <summary>True while a partially streamed reply is inside a tag that must stay hidden.</summary>
    public static bool HasOpenProtocolTag(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var open = text.LastIndexOf("<tool_call", StringComparison.OrdinalIgnoreCase);
        var close = text.LastIndexOf("</tool_call", StringComparison.OrdinalIgnoreCase);
        if (open > close) return true;
        open = text.LastIndexOf("<think", StringComparison.OrdinalIgnoreCase);
        close = text.LastIndexOf("</think", StringComparison.OrdinalIgnoreCase);
        if (open > close) return true;
        open = text.LastIndexOf("```orbytide-tool", StringComparison.OrdinalIgnoreCase);
        if (open >= 0 && text.IndexOf("```", open + 3, StringComparison.Ordinal) < 0) return true;
        return false;
    }

    /// <summary>Kept for callers from the previous API.</summary>
    public static string StripToolBlocks(string text) => Sanitize(text);

    /// <summary>
    /// The part of a partially streamed reply that is safe to show right now: everything
    /// before the first protocol marker, with a small tail held back so a half-written tag
    /// never flashes in the UI.
    /// </summary>
    public static string StreamablePrefix(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var cut = text.Length;
        string[] markers = ["<tool_call", "<function_call", "<think", "```orbytide-tool"];
        foreach (var marker in markers)
        {
            var index = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0 && index < cut) cut = index;
        }
        if (cut == text.Length)
        {
            cut = Math.Max(0, text.Length - 24);
        }
        return cut <= 0 ? string.Empty : text[..cut];
    }
}

/// <summary>
/// The agent's only gateway to the user's files and shell. Everything is rooted at the
/// workspace folder; write_file performs a single, unique placeholder replacement and can
/// never overwrite a whole file, so code-server's own file watcher picks up the change and
/// refreshes the editor without any extra IPC.
/// </summary>
internal sealed class WorkspaceFileService
{
    private const long MaxReadBytes = 256 * 1024;
    private const long MaxWriteBytes = 512 * 1024;
    private const int MaxOutputChars = 12_000;
    // Long builds and installs are legitimate agent work: 30 s was cutting them off mid-way
    // and teaching the model that commands "fail". The model may ask for more via `timeout`.
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan MaxCommandTimeout = TimeSpan.FromSeconds(600);

    private static readonly string[] ForbiddenCommandFragments =
    [
        "format ", "shutdown", "reg delete", "bcdedit", "diskpart",
        "del /f", "rmdir /s /q", "rd /s /q", "taskkill /f", ":>\\", "cipher /w"
    ];

    public string Root { get; private set; }

    /// <summary>
    /// Set by the host to ask the user before a side-effecting call. Returning a non-empty reason
    /// denies the call; the reason is handed to the model as the tool result. Null means allow.
    /// </summary>
    public Func<AgentToolCall, CancellationToken, Task<string?>>? Authorize { get; set; }

    /// <summary>Follows the active chat session's workspace.</summary>
    public void Rebase(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
    }

    public WorkspaceFileService(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
    }

    /// <summary>
    /// True when the path resolves inside the workspace. Used by the approval gate: writing the
    /// workspace is the normal case and must not ask, writing the user's desktop must.
    /// </summary>
    public bool IsInsideRoot(string relative)
    {
        try
        {
            var full = Resolve(relative);
            var root = Root.TrimEnd(Path.DirectorySeparatorChar);
            return full.Equals(root, StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private string Resolve(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
        {
            throw new ArgumentException("路径不能为空。");
        }

        var request = relative.Trim().Trim('"', '\'');
        request = request.Replace('/', Path.DirectorySeparatorChar);

        // Absolute paths are accepted only when they stay inside the user's own profile:
        // "在桌面新建一个文档" is a normal request, while C:\Windows or another drive is not.
        if (Path.IsPathRooted(request) || request.StartsWith("~", StringComparison.Ordinal))
        {
            var expanded = request.StartsWith("~", StringComparison.Ordinal)
                ? Path.Combine(HomeRoot, request.TrimStart('~', '\\', '/'))
                : request;
            var absolute = Path.GetFullPath(expanded);
            var rootTrimmedAbsolute = Root.TrimEnd(Path.DirectorySeparatorChar);
            if (absolute.Equals(rootTrimmedAbsolute, StringComparison.OrdinalIgnoreCase)
                || absolute.StartsWith(rootTrimmedAbsolute + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return absolute;
            }
            if (!IsInsideHome(absolute))
            {
                throw new InvalidOperationException(
                    $"路径超出允许范围：只允许工作区或以 {HomeRoot} 开头的个人目录（桌面、文档、下载等）。");
            }
            return absolute;
        }

        var combined = Path.GetFullPath(Path.Combine(Root, request));
        var rootTrimmed = Root.TrimEnd(Path.DirectorySeparatorChar);
        var normalized = rootTrimmed + Path.DirectorySeparatorChar;
        // "." and "" resolve to the workspace root itself, which has no trailing separator.
        if (!combined.Equals(rootTrimmed, StringComparison.OrdinalIgnoreCase)
            && !combined.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("路径超出工作区范围，操作已拒绝。");
        }

        // "在桌面写一个 readme.md" arrives as "桌面/readme.md", not as an absolute path. Treated
        // as workspace-relative it silently created <workspace>/桌面/readme.md, the user looked
        // at the desktop, saw nothing, and reported "写不进桌面". A shell-folder name is only
        // honoured when the workspace has no real folder of that name, so a project that
        // legitimately contains a 桌面 directory keeps working.
        var shell = ResolveShellAlias(request);
        if (shell is not null && !WorkspaceHasFolder(request))
        {
            return shell;
        }

        return combined;
    }

    /// <summary>
    /// True when the workspace really owns a folder with the alias' first segment. Checked on
    /// the folder, not on the full path: <c>桌面/readme.md</c> never exists as a directory, so
    /// asking about the file would hijack a project that legitimately has a 桌面 folder.
    /// </summary>
    private bool WorkspaceHasFolder(string relative)
    {
        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, '/']);
        var head = separator < 0 ? relative : relative[..separator];
        if (string.IsNullOrWhiteSpace(head)) return false;
        return Directory.Exists(Path.Combine(Root, head.Trim()));
    }

    /// <summary>
    /// Maps the folder names people actually type onto the Windows known folders. Both the
    /// localized names (桌面/文档/下载) and the English ones are accepted because models emit
    /// either depending on the language of the conversation.
    /// </summary>
    private string? ResolveShellAlias(string relative)
    {
        var separator = relative.IndexOfAny([Path.DirectorySeparatorChar, '/']);
        var head = separator < 0 ? relative : relative[..separator];
        var rest = separator < 0 ? string.Empty : relative[(separator + 1)..];
        head = head.Trim().TrimEnd(':').Trim();
        if (head.Length == 0) return null;

        var key = head.ToLowerInvariant();
        string? known = key switch
        {
            "桌面" or "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "文档" or "我的文档" or "documents" or "mydocuments" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "下载" or "下载文件夹" or "downloads" => Path.Combine(HomeRoot, "Downloads"),
            "图片" or "pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "音乐" or "music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "视频" or "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "主目录" or "用户目录" or "home" => HomeRoot,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(known)) return null;
        var target = string.IsNullOrWhiteSpace(rest)
            ? Path.GetFullPath(known)
            : Path.GetFullPath(Path.Combine(known, rest.Replace('/', Path.DirectorySeparatorChar)));
        // Never widen the permission model through an alias: a linked Desktop that points at a
        // denied place still has to pass the same check as an absolute path.
        if (!IsInsideHome(target) && !IsInsideRootPath(target)) return null;
        return target;
    }

    private bool IsInsideRootPath(string absolute)
    {
        var root = Root.TrimEnd(Path.DirectorySeparatorChar);
        return absolute.Equals(root, StringComparison.OrdinalIgnoreCase)
               || absolute.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string HomeRoot { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static bool IsInsideHome(string absolute)
    {
        if (string.IsNullOrEmpty(HomeRoot)) return false;
        var home = Path.GetFullPath(HomeRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (!absolute.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // Credentials, browser profiles and this app's own encrypted stores stay off limits.
        string[] guarded =
        [
            Path.Combine(home, "AppData"),
            Path.Combine(home, ".ssh"),
            Path.Combine(home, ".gnupg"),
            Path.Combine(home, ".aws"),
            Path.Combine(home, ".workbuddy")
        ];
        foreach (var blocked in guarded)
        {
            if (absolute.StartsWith(blocked + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || absolute.Equals(blocked, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static string Arg(AgentToolCall call, params string[] names)
    {
        foreach (var name in names)
        {
            if (call.Args.TryGetValue(name, out var value)) return value;
        }
        return string.Empty;
    }

    public async Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        // Approval sits in front of everything else: a refused call must not touch the disk even
        // to validate its arguments.
        if (Authorize is not null && AgentTools.RequiresApproval(call.Name))
        {
            var denial = await Authorize(call, cancellationToken);
            if (!string.IsNullOrEmpty(denial))
            {
                return new AgentToolResult(false, denial);
            }
        }

        try
        {
            return call.Name switch
            {
                "read_file" => ReadFile(Arg(call, "path", "file")),
                "write_file" => WriteFile(
                    Arg(call, "path", "file"),
                    Arg(call, "placeholder", "search", "old"),
                    Arg(call, "content", "replacement", "new")),
                "create_file" => CreateFile(
                    Arg(call, "path", "file"),
                    Arg(call, "content", "text")),
                "grep_search" => await GrepSearchAsync(
                    Arg(call, "pattern", "query", "regex"),
                    Arg(call, "path", "dir", "directory"),
                    ParseLimit(Arg(call, "maxResults", "limit")),
                    cancellationToken),
                "list_dir" => ListDir(Arg(call, "path", "dir", "directory")),
                "run_terminal_command" => await RunTerminalAsync(
                    Arg(call, "command", "cmd"),
                    ParseTimeout(Arg(call, "timeout")),
                    cancellationToken),
                _ => new AgentToolResult(false,
                    "未知工具。可用：read_file / write_file / create_file / grep_search / list_dir / run_terminal_command。")
            };
        }
        catch (Exception exception)
        {
            // Never hand the model a raw .NET message: it retries the same call against the
            // same target. Every failure gets a category and a next step instead.
            return new AgentToolResult(false, Describe(exception));
        }
    }

    /// <summary>Turns a host exception into the protocol's actionable error shape.</summary>
    private static string Describe(Exception exception) => exception switch
    {
        UnauthorizedAccessException or SecurityException =>
            "【错误：当前进程没有写入该位置的权限。常见原因有两个：该目录受安全软件保护（如受控文件夹访问），"
            + "或程序是从自动化/服务环境启动的，继承了受限令牌。下一步：请用户从资源管理器手动启动程序后重试，"
            + "或先写到工作区再让用户自己移动。不要反复换路径重试。】\n" +
            $"原始信息：{exception.Message}",

        DirectoryNotFoundException =>
            "【错误：目标目录不存在。请先用 list_dir 确认目录结构】",

        FileNotFoundException =>
            "【错误：文件不存在。请使用 list_dir 查看当前目录结构】",

        PathTooLongException =>
            "【错误：路径过长。请缩短文件名或改用更浅的目录】",

        IOException io =>
            "【错误：磁盘操作失败，文件可能被其他程序占用】\n" + $"原始信息：{io.Message}",

        ArgumentException =>
            "【错误：参数不合法（路径为空或含非法字符）。请检查参数后重发】",

        InvalidOperationException invalid =>
            "【错误：" + invalid.Message + "】",

        _ => "【错误：" + exception.Message + "】"
    };

    public AgentToolResult ReadFile(string relative)
    {
        var full = Resolve(relative);
        if (!File.Exists(full))
        {
            // Explicit protocol: a hallucinated path must trigger a directory listing,
            // never another guessed read_file. Paths are always relative to Root.
            return new AgentToolResult(false,
                "【错误：文件不存在。请使用 list_dir 查看当前目录结构】\n" +
                $"请求路径：{relative}\n工作区根目录：{Root}");
        }
        var length = new FileInfo(full).Length;
        if (length > MaxReadBytes)
        {
            return new AgentToolResult(false,
                $"文件 {length} 字节超过 read_file 上限 {MaxReadBytes} 字节。请先用 run_terminal_command 查看片段。");
        }

        var text = File.ReadAllText(full, Encoding.UTF8);
        return new AgentToolResult(true, $"[文件 {relative}，{text.Length} 字符]\n{text}");
    }

    /// <summary>
    /// Strict placeholder replacement: the old fragment must exist exactly once. A missing or
    /// ambiguous placeholder is rejected instead of guessing, and the rest of the file is
    /// preserved byte-for-byte. This is what prevents the model from wiping user code.
    /// </summary>
    public AgentToolResult WriteFile(string relative, string placeholder, string content)
    {
        var full = Resolve(relative);
        if (string.IsNullOrWhiteSpace(placeholder))
        {
            // Models routinely say write_file when they mean "create this new file".
            // Creating a missing file cannot destroy anything, so allow it; never overwrite.
            if (!File.Exists(full))
            {
                var created = CreateFile(relative, content);
                return created.Ok
                    ? new AgentToolResult(true, created.Output + "（write_file 未给 placeholder，按新建文件处理）")
                    : created;
            }
            return new AgentToolResult(false,
                "write_file 必须提供 placeholder（要被替换的唯一原文片段），禁止全量覆盖已有文件。");
        }
        if (!File.Exists(full))
        {
            return new AgentToolResult(false,
                "【错误：文件不存在。请使用 list_dir 查看当前目录结构，或改用 create_file 新建】\n" +
                $"请求路径：{relative}\n工作区根目录：{Root}");
        }
        if (new FileInfo(full).Length > MaxWriteBytes)
        {
            return new AgentToolResult(false, "目标文件过大，拒绝局部改写。");
        }

        var original = File.ReadAllText(full, Encoding.UTF8);
        var first = original.IndexOf(placeholder, StringComparison.Ordinal);
        if (first < 0)
        {
            return new AgentToolResult(false,
                "占位符未在文件中找到。请先 read_file 确认原文，再提供精确的 placeholder。");
        }
        if (original.IndexOf(placeholder, first + placeholder.Length, StringComparison.Ordinal) >= 0)
        {
            return new AgentToolResult(false,
                "占位符在文件中出现多次，请把 placeholder 扩写成唯一片段后再试。");
        }

        var updated = string.Concat(original.AsSpan(0, first), content, original.AsSpan(first + placeholder.Length));
        // A plain write is enough: code-server watches the workspace and updates the editor UI.
        File.WriteAllText(full, updated, new UTF8Encoding(false));
        return new AgentToolResult(true,
            $"已在 {relative} 中替换 1 处占位符（{placeholder.Length} → {content.Length} 字符），文件其余部分未改动。");
    }

    /// <summary>Creates a brand-new file. Existing files are never overwritten here either.</summary>
    public AgentToolResult CreateFile(string relative, string content)
    {
        var full = Resolve(relative);
        if (File.Exists(full))
        {
            return new AgentToolResult(false,
                $"文件已存在：{relative}。请用 write_file 配合占位符做局部修改。");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content ?? string.Empty, new UTF8Encoding(false));
        // Report the real location when the file did not land in the workspace: "已新建
        // 桌面/x.md" is exactly the ambiguity that made a successful write look like a failure.
        var shown = IsInsideRootPath(full) ? relative : full;
        return new AgentToolResult(true, $"已新建 {shown}（{content?.Length ?? 0} 字符）。");
    }

    private static int ParseLimit(string raw) =>
        int.TryParse(raw, out var value) ? Math.Clamp(value, 1, 200) : 50;

    private static TimeSpan? ParseTimeout(string raw)
    {
        if (!double.TryParse(raw, out var seconds) || seconds <= 0) return null;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 5, MaxCommandTimeout.TotalSeconds));
    }

    /// <summary>
    /// Searches with the native ripgrep binary bundled in code-server (falling back to the
    /// Windows findstr.exe). No managed loop over files: tens of thousands of files stay fast.
    /// </summary>
    public async Task<AgentToolResult> GrepSearchAsync(
        string pattern, string relative, int maxResults, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return new AgentToolResult(false, "grep_search 需要提供 pattern（正则表达式）。");
        }
        var searchRoot = Resolve(string.IsNullOrWhiteSpace(relative) ? "." : relative);
        if (!Directory.Exists(searchRoot))
        {
            return new AgentToolResult(false, $"搜索目录不存在：{relative}");
        }

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Root
        };
        var ripgrep = FindRipgrep();
        if (ripgrep is not null)
        {
            startInfo.FileName = ripgrep;
            foreach (var argument in new[]
                     {
                         "-n", "--no-heading", "--color", "never",
                         "--max-count", maxResults.ToString(),
                         "--max-filesize", "2M", "-e", pattern, searchRoot
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }
        }
        else
        {
            startInfo.FileName = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "findstr.exe");
            startInfo.WorkingDirectory = searchRoot;
            foreach (var argument in new[] { "/n", "/s", "/i", "/r", "/c:" + pattern, "*.*" })
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        try
        {
            var (exitCode, output) = await CaptureAsync(startInfo, cancellationToken, 20);
            var trimmed = output.TrimEnd();
            if (trimmed.Length > MaxOutputChars)
            {
                trimmed = trimmed[..MaxOutputChars] + "\n…（搜索结果已截断）";
            }
            var engine = ripgrep is not null ? "ripgrep" : "findstr";
            return new AgentToolResult(true,
                $"[grep_search · {engine}] 表达式：{pattern} · 目录：{relative} · 退出码 {exitCode}\n" +
                (trimmed.Length == 0 ? "(无匹配)" : trimmed));
        }
        catch (OperationCanceledException)
        {
            return new AgentToolResult(false, "搜索超时（20 秒），已终止。请缩小目录或表达式。");
        }
        catch (Exception exception)
        {
            return new AgentToolResult(false, $"搜索失败：{exception.Message}");
        }
    }

    private static string? FindRipgrep()
    {
        var modules = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrbytideUI", "ide", "code-server", "lib", "vscode", "node_modules");
        if (Directory.Exists(modules))
        {
            foreach (var known in new[]
                     {
                         "@vscode/ripgrep/bin/rg.exe",
                         "@vscode/ripgrep-universal/bin/win32-x64/rg.exe"
                     })
            {
                var candidate = Path.Combine(modules, known.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(candidate)) return candidate;
            }
            try
            {
                var found = Directory.EnumerateFiles(modules, "rg.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null) return found;
            }
            catch { /* unreadable subtree */ }
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "rg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed PATH entry */ }
        }
        return null;
    }

    public AgentToolResult ListDir(string relative)
    {
        var label = string.IsNullOrWhiteSpace(relative) ? "." : relative;
        var full = Resolve(label);
        if (!Directory.Exists(full))
        {
            return new AgentToolResult(false,
                "【错误：目录不存在。请先用 list_dir 查看工作区根目录（path=\".\"）】\n" +
                $"请求路径：{label}\n工作区根目录：{Root}");
        }
        var entries = Directory.EnumerateFileSystemEntries(full).Take(200).ToList();
        var builder = new StringBuilder();
        builder.Append("[list_dir] ").Append(label).Append(" · ").Append(entries.Count).AppendLine(" 项");
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry)) builder.Append("[目录] ").AppendLine(name + "/");
            else builder.Append("[文件] ").Append(name).Append(" (")
                       .Append(new FileInfo(entry).Length).AppendLine(" B)");
        }
        return new AgentToolResult(true, builder.ToString().TrimEnd());
    }

    private static async Task<(int ExitCode, string Output)> CaptureAsync(
        ProcessStartInfo startInfo, CancellationToken cancellationToken, int timeoutSeconds)
    {
        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("无法启动搜索进程。");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            var error = await stderr;
            return (process.ExitCode,
                output + (string.IsNullOrWhiteSpace(error) ? string.Empty : "\n[stderr]\n" + error));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch { /* best effort */ }
            throw;
        }
    }

    public async Task<AgentToolResult> RunTerminalAsync(
        string command,
        TimeSpan? timeoutOverride,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new AgentToolResult(false, "命令不能为空。");
        }
        foreach (var fragment in ForbiddenCommandFragments)
        {
            if (command.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return new AgentToolResult(false, $"命令包含被禁止的操作「{fragment.Trim()}」，已拒绝执行。");
            }
        }

        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            Arguments = "/d /c " + command,
            WorkingDirectory = Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("无法启动终端进程。");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        var timeoutSpan = timeoutOverride ?? DefaultCommandTimeout;
        if (timeoutSpan > MaxCommandTimeout) timeoutSpan = MaxCommandTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutSpan);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var stdout = await output;
            var stderr = await error;
            var combined = (stdout + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : "\n[stderr]\n" + stderr)).TrimEnd();
            if (combined.Length > MaxOutputChars)
            {
                combined = combined[..MaxOutputChars] + $"\n…（输出已截断，共 {combined.Length} 字符）";
            }
            return new AgentToolResult(process.ExitCode == 0,
                $"[命令] {command}\n[退出码] {process.ExitCode}\n{(combined.Length == 0 ? "(无输出)" : combined)}");
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch { /* best effort */ }
            // A user cancel / regeneration must propagate: never turn it into a tool result.
            if (cancellationToken.IsCancellationRequested) throw;

            var partial = string.Empty;
            try
            {
                var chunks = await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(2));
                partial = string.Concat(chunks).TrimEnd();
            }
            catch { /* best effort: the process is already dead */ }
            if (partial.Length > 2_000) partial = partial[..2_000] + "\n…（部分输出已截断）";

            return new AgentToolResult(false,
                $"【系统提示：命令执行超过 {timeoutSpan.TotalSeconds:0} 秒，已被宿主强制终止。" +
                "需要更长时间时，在调用里加 \"timeout\": 秒数（上限 600）。】\n" +
                $"[命令] {command}\n" +
                (string.IsNullOrWhiteSpace(partial) ? "(无已捕获输出)" : $"[已捕获的部分输出]\n{partial}"));
        }
    }
}
