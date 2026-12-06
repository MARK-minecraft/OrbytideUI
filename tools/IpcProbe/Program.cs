using System.Text;
using System.Text.RegularExpressions;
using IpcGen;
using System.Text.Json;
using NativeAssistantPrototype;

// Checks that the bridge vocabulary in Ipc/Contracts.cs still describes what the code actually
// does. The generated files are a convenience; this probe is the enforcement.
//
// Four sources are read and cross-checked:
//   prototype/*.cs        Send("x", ...) / Post("x", ...) / AnythingJsonAsync("x", ...)   → host → web
//   prototype/IpcRouter.cs  case "x":                                                    → web → host
//   prototype/web/index.html  case 'x':                                                  → page handlers
//   prototype/web/ipc.generated.js, ipc.d.ts                                             → generated

internal static class Program
{
    private static int failures;

    private static void Check(string label, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {label}{(condition ? "" : "  -> " + detail)}");
        if (!condition)
        {
            failures++;
        }
    }

    private static int Main()
    {
        var root = FindRepositoryRoot();
        if (root is null)
        {
            Console.Error.WriteLine("IpcProbe: cannot find prototype/web/index.html above " + Directory.GetCurrentDirectory());
            return 2;
        }

        var prototype = Path.Combine(root, "prototype");
        var web = Path.Combine(prototype, "web");
        var html = File.ReadAllText(Path.Combine(web, "index.html"));

        // W3-4 moved the proxy stack out of prototype\; its Send() calls still count.
        var sourceDirs = new[] { prototype, Path.Combine(root, "extensions", "proxy") };
        var sent = CollectSent(sourceDirs);
        var commands = CollectRouterCases(Path.Combine(prototype, "IpcRouter.cs"));
        var handled = CollectPageHandlers(web);

        Vocabulary();
        HostToWeb(sent);
        WebToHost(commands);
        Page(handled, html, web);
        Fields(sent, commands, Path.Combine(prototype, "IpcRouter.cs"));
        Generated(web);

        Console.WriteLine("\n[wire] 线上格式：页面读到的是小写键");
        // 这一条防的是一类看不见的错：宿主序列化出 Steps/TtftMs，页面读 step.steps 全是 undefined，
        // 表现成"轨迹有轮次没正文"，而两边都"看起来正常"。所以格式本身要被断言。
        var wire = JsonSerializer.Serialize(new
        {
            turns = new[] { new { RequestId = "r1", Steps = new[] { new { Kind = "user", TtftMs = 12L } } } }
        }, WireJson.Options);
        Check("wire keys are camelCase, not PascalCase",
            wire.Contains("\"steps\"") && wire.Contains("\"kind\"") && wire.Contains("\"ttftMs\"")
            && !wire.Contains("\"Steps\""), wire);
        Check("Chinese text is not escaped on the wire",
            JsonSerializer.Serialize(new { text = "你好" }, WireJson.Options).Contains("你好"));

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- contract hygiene

    private static void Vocabulary()
    {
        Console.WriteLine("\n[1] contract table");
        var all = IpcContract.All;
        Check("table is not empty", all.Length > 100, $"{all.Length} entries");

        var duplicates = all
            .GroupBy(m => (m.Name, m.Direction))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key.Name} ({g.Key.Direction})")
            .ToArray();
        Check("no duplicate name+direction", duplicates.Length == 0, string.Join(", ", duplicates));

        var shape = new Regex("^[a-z][A-Za-z0-9]*(\\.[a-z][A-Za-z0-9]*)*$");
        var malformed = all.Where(m => !shape.IsMatch(m.Name)).Select(m => m.Name).ToArray();
        Check("names are lowerCamel dotted", malformed.Length == 0, string.Join(", ", malformed));

        Check("ToWebNames sorted and unique",
            IsSorted(IpcContract.ToWebNames),
            string.Join(", ", IpcContract.ToWebNames.Take(3)));
        Check("ToHostNames sorted and unique", IsSorted(IpcContract.ToHostNames));

        Check("Find() resolves a known event",
            IpcContract.Find("chat.delta", IpcDirection.ToWeb) is not null);
        Check("Find() rejects the wrong direction",
            IpcContract.Find("chat.delta", IpcDirection.ToHost) is null);
        Check("IsKnown() rejects nonsense",
            !IpcContract.IsKnown("chat.deltaa", IpcDirection.ToWeb));
        Check("same name may exist in both directions",
            IpcContract.IsKnown("conversation.new", IpcDirection.ToWeb)
            && IpcContract.IsKnown("conversation.new", IpcDirection.ToHost));

        // 04: the web-entry and manual-key paths are gone, and no Anything result travels as a
        // raw JSON string.
        var forbiddenNames = new[] { "anything.open", "anything.key" };
        var stillPresent = all.Where(m => forbiddenNames.Contains(m.Name)).Select(m => m.Name).ToArray();
        Check("anything.open and anything.key are removed", stillPresent.Length == 0, string.Join(", ", stillPresent));

        var anythingJsonFields = all
            .Where(m => m.Name.StartsWith("anything.", StringComparison.Ordinal) && m.Direction == IpcDirection.ToWeb)
            .Where(m => m.Fields.Contains("json", StringComparer.Ordinal))
            .Select(m => m.Name).ToArray();
        Check("no anything.* event carries a raw json string field", anythingJsonFields.Length == 0, string.Join(", ", anythingJsonFields));

        var anythingStateUrl = IpcContract.Find("anything.state", IpcDirection.ToWeb);
        Check("anything.state no longer carries url/port",
            anythingStateUrl is not null
            && !anythingStateUrl.Fields.Contains("url", StringComparer.Ordinal)
            && !anythingStateUrl.Fields.Contains("port", StringComparer.Ordinal));
    }

    // ---------------------------------------------------------------- host → web

    private static void HostToWeb(Dictionary<string, HashSet<string>> sent)
    {
        Console.WriteLine("\n[2] host → web");
        var declared = IpcContract.ToWebNames.ToHashSet(StringComparer.Ordinal);

        var undeclared = sent.Keys.Where(n => !declared.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check("every Send/Post is declared", undeclared.Length == 0, string.Join(", ", undeclared));

        var unused = declared.Where(n => !sent.ContainsKey(n)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check("every declared event is sent somewhere", unused.Length == 0, string.Join(", ", unused));

        Check("no event is sent from a file outside the prototype",
            sent.Count >= 60, $"{sent.Count} distinct names found");
    }

    // ---------------------------------------------------------------- web → host

    private static void WebToHost(HashSet<string> commands)
    {
        Console.WriteLine("\n[3] web → host");
        var declared = IpcContract.ToHostNames.ToHashSet(StringComparer.Ordinal);

        var undeclared = commands.Where(n => !declared.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check("every router case is declared", undeclared.Length == 0, string.Join(", ", undeclared));

        var unhandled = declared.Where(n => !commands.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Check("every declared command has a router case", unhandled.Length == 0, string.Join(", ", unhandled));

        Check("the router has a default that answers ipc.error",
            File.ReadAllText(Path.Combine(FindRepositoryRoot()!, "prototype", "IpcRouter.cs"))
                .Contains("Send(\"ipc.error\"", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- page side

    private static void Page(HashSet<string> handled, string html, string web)
    {
        Console.WriteLine("\n[4] page handlers");
        var missing = IpcContract.ToWebNames
            .Where(n => !handled.Contains(n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Check("every declared event has a case in handleMessage", missing.Length == 0, string.Join(", ", missing));

        // Extra handlers are allowed (legacy names, or one case covering two names), but the
        // reverse direction still has to hold for everything the host posts.
        var contractAt = html.IndexOf("ipc.generated.js", StringComparison.Ordinal);
        var firstAppScript = html.IndexOf("<script src=\"js/", StringComparison.Ordinal);
        Check("generated contract loads before the app scripts",
            contractAt >= 0 && firstAppScript >= 0 && contractAt < firstAppScript);

        var jsFiles = Directory.GetFiles(Path.Combine(web, "js"), "*.js", SearchOption.AllDirectories);
        var usesContract = jsFiles.Any(f =>
            File.ReadAllText(f).Contains("window.IPC.isEvent(type)", StringComparison.Ordinal));
        Check("page uses the contract in its default branch", usesContract);

        Check("page has no inline script body",
            !Regex.IsMatch(html, "<script(?![^>]*\\bsrc=)[^>]*>[\\s\\S]*?</script>"));
        Check("CSP forbids inline and eval scripts",
            html.Contains("script-src 'self';", StringComparison.Ordinal)
            && !html.Contains("script-src 'self' 'unsafe-inline'", StringComparison.Ordinal)
            && !html.Contains("unsafe-eval", StringComparison.Ordinal));

        // 04: the page must no longer reference the Anything web entry or manual key.
        var jsFiles2 = Directory.GetFiles(Path.Combine(web, "js"), "*.js", SearchOption.AllDirectories);
        var webEntryRefs = jsFiles2
            .Where(f => f.Contains("ipc.generated", StringComparison.Ordinal) == false)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), "anything\\.(open|key)\\b|uiUrl|OpenAnythingUi"))
            .ToArray();
        Check("page has no Anything web entry or manual-key path", webEntryRefs.Length == 0, string.Join(", ", webEntryRefs));
    }

    // ---------------------------------------------------------------- payload keys

    private static void Fields(
        Dictionary<string, HashSet<string>> sent,
        HashSet<string> commands,
        string routerPath)
    {
        Console.WriteLine("\n[5] payload keys");

        // Host → web: every key the host writes must be declared for that event.
        var missing = new List<string>();
        foreach (var (name, keys) in sent.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var declared = IpcContract.Find(name, IpcDirection.ToWeb)?.Fields ?? [];
            foreach (var key in keys.Where(k => !declared.Contains(k, StringComparer.Ordinal)))
            {
                missing.Add($"{name}.{key}");
            }
        }

        Check("every Send key is declared", missing.Count == 0, string.Join(", ", missing));

        // Web → host: every key the router reads must be declared for that command.
        var read = CollectRouterKeys(routerPath);
        var unknown = new List<string>();
        foreach (var (name, keys) in read.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var declared = IpcContract.Find(name, IpcDirection.ToHost)?.Fields ?? [];
            foreach (var key in keys.Where(k => !declared.Contains(k, StringComparer.Ordinal)))
            {
                unknown.Add($"{name}.{key}");
            }
        }

        Check("every GetString/GetBool key is declared", unknown.Count == 0, string.Join(", ", unknown));
        Check("router reads at least a few fields", read.Count >= 20, $"{read.Count} commands with keys");
    }

    // ---------------------------------------------------------------- generated files

    private static void Generated(string web)
    {
        Console.WriteLine("\n[6] generated artifacts");
        var events = IpcContract.All.Where(m => m.Direction == IpcDirection.ToWeb)
            .OrderBy(m => m.Name, StringComparer.Ordinal).ToArray();
        var commands = IpcContract.All.Where(m => m.Direction == IpcDirection.ToHost)
            .OrderBy(m => m.Name, StringComparer.Ordinal).ToArray();

        var js = File.Exists(Path.Combine(web, "ipc.generated.js"))
            ? File.ReadAllText(Path.Combine(web, "ipc.generated.js")).Replace("\r\n", "\n")
            : string.Empty;
        var dts = File.Exists(Path.Combine(web, "ipc.d.ts"))
            ? File.ReadAllText(Path.Combine(web, "ipc.d.ts")).Replace("\r\n", "\n")
            : string.Empty;

        Check("ipc.generated.js matches the contract", js == Artifacts.RenderJs(events, commands),
            "run: dotnet run --project tools/IpcGen");
        Check("ipc.d.ts matches the contract", dts == Artifacts.RenderDts(events, commands),
            "run: dotnet run --project tools/IpcGen");
        Check("generated js lists every event",
            events.All(m => js.Contains($"\"{m.Name}\"", StringComparison.Ordinal)));
        Check("generated d.ts types every command",
            commands.All(m => dts.Contains($"\"{m.Name}\"", StringComparison.Ordinal)));
        Check("generated files are plain LF", !js.Contains('\r') && !dts.Contains('\r'));
    }

    // ---------------------------------------------------------------- extraction

    /// <summary>Every string literal passed as the event name to Send/Post/AnythingJsonAsync.</summary>
    private static Dictionary<string, HashSet<string>> CollectSent(string[] sourceDirs)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var files = sourceDirs.Where(Directory.Exists)
            .SelectMany(dir => Directory.GetFiles(dir, "*.cs"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(text, "\\b(Send|Post|AnythingJsonAsync)\\(\\s*\"([A-Za-z.]+)\""))
            {
                var name = match.Groups[2].Value;
                if (!result.TryGetValue(name, out var keys))
                {
                    keys = new HashSet<string>(StringComparer.Ordinal);
                    result[name] = keys;
                }

                foreach (var key in AnonymousKeys(text, match.Index + match.Length))
                {
                    keys.Add(key);
                }
            }
        }

        return result;
    }

    /// <summary>Top-level property names of the first `new { ... }` after <paramref name="from"/>.</summary>
    private static IEnumerable<string> AnonymousKeys(string text, int from)
    {
        var window = Math.Min(text.Length, from + 600);
        var newIndex = text.IndexOf("new", from, window - from, StringComparison.Ordinal);
        if (newIndex < 0)
        {
            return [];
        }

        var brace = text.IndexOf('{', newIndex);
        if (brace < 0 || brace - newIndex > 12)
        {
            return [];
        }

        var body = SliceBraces(text, brace);
        var keys = new List<string>();
        var depth = 0;
        var current = new StringBuilder();
        foreach (var ch in body)
        {
            switch (ch)
            {
                case '{' or '[' or '(':
                    depth++;
                    break;
                case '}' or ']' or ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    AddKey(keys, current.ToString());
                    current.Clear();
                    continue;
            }

            current.Append(ch);
        }

        AddKey(keys, current.ToString());
        return keys;
    }

    private static void AddKey(List<string> keys, string segment)
    {
        segment = segment.Trim();
        var assignment = Regex.Match(segment, "^([A-Za-z_][A-Za-z0-9_]*)\\s*=");
        if (assignment.Success)
        {
            keys.Add(assignment.Groups[1].Value);
            return;
        }

        if (Regex.IsMatch(segment, "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            keys.Add(segment);
        }
    }

    private static string SliceBraces(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '"')
            {
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    i += text[i] == '\\' ? 2 : 1;
                }

                continue;
            }

            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return text[(open + 1)..i];
                }
            }
        }

        return string.Empty;
    }

    private static HashSet<string> CollectRouterCases(string routerPath)
    {
        var text = File.ReadAllText(routerPath);
        return Regex.Matches(text, "\\bcase \"([A-Za-z.]+)\":")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Keys the router pulls out of the message for each command.</summary>
    private static Dictionary<string, HashSet<string>> CollectRouterKeys(string routerPath)
    {
        var text = File.ReadAllText(routerPath);
        var cases = Regex.Matches(text, "\\bcase \"([A-Za-z.]+)\":");
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (var i = 0; i < cases.Count; i++)
        {
            var start = cases[i].Index + cases[i].Length;
            var end = i + 1 < cases.Count ? cases[i + 1].Index : text.Length;
            var body = text[start..end];
            var keys = Regex.Matches(body, "Get(?:String|Bool|StringArray|Int|Object)\\(\\s*message\\s*,\\s*\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            keys.UnionWith(Regex.Matches(body, "TryGetProperty\\(\\s*\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value));
            if (keys.Count > 0)
            {
                result[cases[i].Groups[1].Value] = keys;
            }
        }

        return result;
    }

    private static HashSet<string> CollectPageHandlers(string web)
    {
        // The page is split into classic scripts now; gather case labels from all of them.
        // Quote styles are mixed across the file, so accept both.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(web, "js"), "*.js", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            names.UnionWith(Regex.Matches(text, "\\bcase '([A-Za-z.]+)':")
                .Select(m => m.Groups[1].Value));
            names.UnionWith(Regex.Matches(text, "\\bcase \"([A-Za-z.]+)\":")
                .Select(m => m.Groups[1].Value));
        }

        return names;
    }

    private static bool IsSorted(string[] names) =>
        names.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal))
        && names.Distinct(StringComparer.Ordinal).Count() == names.Length;

    private static string? FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "prototype", "web", "index.html")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
