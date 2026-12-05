using NativeAssistantPrototype;

static class PrototypeLog { public static void Write(string message) => Console.WriteLine("[log] " + message); }

internal static class Program
{
    private static int failures;

    private static void Check(string label, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {label}{(condition ? "" : "  -> " + detail)}");
        if (!condition) failures++;
    }

    private static void Main()
    {
        const string fenced = "```orbytide-tool\n{\"tool\":\"read_file\",\"args\":{\"path\":\"a.txt\"}}\n```";
        var calls = AgentTools.Parse(fenced);
        Check("fenced orbytide-tool", calls.Count == 1 && calls[0].Name == "read_file" && calls[0].Args["path"] == "a.txt");

        const string xml = "<tool_call>{\"name\":\"write_file\",\"arguments\":{\"file_path\":\"x.py\",\"old_string\":\"a\",\"new_string\":\"b\"}}</tool_call>";
        calls = AgentTools.Parse(xml);
        Check("native <tool_call> + aliases", calls.Count == 1 && calls[0].Name == "write_file"
              && calls[0].Args["path"] == "x.py" && calls[0].Args["placeholder"] == "a" && calls[0].Args["content"] == "b",
              string.Join(",", calls.Count > 0 ? calls[0].Args.Select(p => p.Key + "=" + p.Value) : []));

        const string openAi = "```json\n{\"function\":{\"name\":\"run_terminal_command\",\"arguments\":\"{\\\"cmd\\\":\\\"dir\\\"}\"}}\n```";
        calls = AgentTools.Parse(openAi);
        Check("openai function shape", calls.Count == 1 && calls[0].Name == "run_terminal_command" && calls[0].Args["command"] == "dir");

        const string alias = "{\"tool\":\"bash\",\"args\":{\"cmd\":\"ls\"}}";
        calls = AgentTools.Parse(alias);
        Check("bare json + bash alias", calls.Count == 1 && calls[0].Name == "run_terminal_command");

        const string array = "```orbytide-tool\n[{\"tool\":\"list_dir\",\"args\":{\"path\":\".\"}},{\"tool\":\"grep\",\"args\":{\"query\":\"TODO\"}}]\n```";
        calls = AgentTools.Parse(array);
        Check("array of calls", calls.Count == 2 && calls[1].Name == "grep_search" && calls[1].Args["pattern"] == "TODO");

        const string glmv = "<tool_call>read_file<arg_key>path</arg_key><arg_value>README.md</arg_value></tool_call>";
        calls = AgentTools.Parse(glmv);
        Check("glm arg_key form", calls.Count == 1 && calls[0].Args["path"] == "README.md", string.Join(",", calls.Select(c => c.Name)));

        var dirty = "好的，我来看看。<tool_call>{\"name\":\"read_file\"}</tool_call>\n</think>\n最终答案：文件存在。";
        var clean = AgentTools.Sanitize(dirty);
        Check("sanitize hides protocol", !clean.Contains("tool_call") && !clean.Contains("</think>") && clean.Contains("最终答案"));

        var think = "思考中…<think>先读文件</think>结论";
        Check("thinking extracted", AgentTools.ExtractThinking(think, "") == "先读文件");
        Check("sanitize drops think", !AgentTools.Sanitize(think).Contains("先读文件"));

        var partial = "答案开头<tool_call>{\"name\":\"read";
        Check("open tag detection", AgentTools.HasOpenProtocolTag(partial));
        Check("stream prefix stops at tag", AgentTools.StreamablePrefix(partial) == "答案开头");

        // --- W1-5 token budget -----------------------------------------------------------------
        Check("cjk counts one token per char", TokenBudget.Estimate("你好世界") == 5,
              TokenBudget.Estimate("你好世界").ToString());
        Check("latin is four chars per token", TokenBudget.Estimate(new string('a', 100)) == 26,
              TokenBudget.Estimate(new string('a', 100)).ToString());
        Check("blank text is zero", TokenBudget.Estimate("") == 0 && TokenBudget.Estimate(null) == 0);

        var fallback = TokenBudget.ContextFor(0, out var estimated);
        Check("missing metadata falls back and says so",
              fallback == TokenBudget.FallbackContextTokens && estimated, $"{fallback}/{estimated}");
        var declared = TokenBudget.ContextFor(128_000, out var declaredEstimated);
        Check("declared metadata is used verbatim", declared == 128_000 && !declaredEstimated);

        // Chinese and English with the same character count must not look equally expensive.
        var sameLength = TokenBudget.Estimate(new string('中', 400)) > TokenBudget.Estimate(new string('a', 400)) * 3;
        Check("chinese is ~4x the tokens of latin at equal length", sameLength);

        // --- W1-4 retry ledger ------------------------------------------------------------------
        var ledger = new RequestLedger();
        var cleanRun = ledger.Start("r1");
        Check("fresh request may retry", ledger.CanRetry("r1"));
        cleanRun.ToolCalls = 1;
        cleanRun.OkCalls = 1;
        Check("side effect blocks retry", !ledger.CanRetry("r1"));
        var cancelled = ledger.Start("r2");
        cancelled.Cancelled = true;
        Check("cancelled blocks retry", !ledger.CanRetry("r2"));
        var once = ledger.Start("r3");
        once.ToolCalls = 1;
        once.OkCalls = 0;
        once.Retried = true;
        Check("retry happens at most once", !ledger.CanRetry("r3"));
        var reused = ledger.Start("r3");
        Check("retrying keeps the once-only flag", !ledger.CanRetry("r3") && reused.Retried);
        Check("unknown request is not retried", !ledger.CanRetry("nope"));

        Check("thinking stripped, tool call kept",
            AgentTools.StripThinking("<think>hmm</think>plan\n```orbytide-tool\n{\"tool\":\"list_dir\",\"args\":{}}\n```")
                .Contains("orbytide-tool")
            && !AgentTools.StripThinking("<think>x</think>done").Contains("think"));

        // --- W2-2 three-part transcript ---------------------------------------------------------
        var ctx = new AgentContext("SYS", "TASK", 20_000);
        ctx.AddRound("I will read a.txt first.\n```orbytide-tool\n{\"tool\":\"read_file\",\"args\":{\"path\":\"a.txt\"}}\n```",
            [new ToolObservation("read_file", "{\"path\":\"a.txt\"}", true, "hello")]);
        var built = ctx.Build();
        Check("system first", built[0].Role == "system" && built[0].Content == "SYS");
        Check("task is the first user turn", built[1].Role == "user" && built[1].Content == "TASK");
        Check("assistant keeps its own words", built[2].Role == "assistant" && built[2].Content.Contains("read a.txt"));
        Check("tool block survives in the assistant turn", built[2].Content.Contains("orbytide-tool"));
        Check("observation arrives as a user turn", built[3].Role == "user" && built[3].Content.Contains("<tool_response tool=\"read_file\" ok=\"true\">"));
        Check("observation carries the output", built[3].Content.Contains("hello"));
        Check("no extra nudge is appended", built.Count == 4, built.Count.ToString());

        ctx.AddRound("Now write the result.", [new ToolObservation("create_file", "{}", false, "【错误：宿主无权写入该位置】")]);
        built = ctx.Build();
        Check("failed call is marked", built[5].Content.Contains("ok=\"false\""));
        Check("turns alternate", built.Skip(1).Select(t => t.Role).SequenceEqual(["user", "assistant", "user", "assistant", "user"]),
            string.Join(",", built.Skip(1).Select(t => t.Role)));
        Check("tool count counts calls, not rounds", ctx.StepCount == 2, ctx.StepCount.ToString());

        var empty = new AgentContext("SYS", "TASK", 20_000);
        empty.AddRound("", []);
        Check("empty round adds nothing", empty.Build().Count == 2);
        empty.AddNudge("please answer");
        var nudged = empty.Build();
        Check("nudge stays on the user side", nudged[^1].Role == "user" && nudged[^1].Content.Contains("please answer"),
            string.Join("|", nudged.Select(t => t.Role)));
        Check("nudge is tagged as host speech", nudged[^1].Content.Contains("[host]"));

        // Two nudges in a row must not become two consecutive user messages.
        var doubled = new AgentContext("SYS", "TASK", 20_000);
        doubled.AddNudge("first");
        doubled.AddNudge("second");
        var doubledTurns = doubled.Build();
        Check("adjacent nudges merge", doubledTurns.Count == 2 && doubledTurns[1].Content.Contains("first") && doubledTurns[1].Content.Contains("second")
              && doubledTurns[1].Content.Contains("[host]"),
            string.Join("|", doubledTurns.Select(t => t.Role)));

        // Compaction must keep the last exchanges verbatim and fold the rest into one note.
        var tight = new AgentContext("SYS", "TASK", 2_000);
        for (var i = 0; i < 6; i++)
        {
            tight.AddRound($"round {i}: " + new string('x', 400),
                [new ToolObservation("read_file", "{}", true, new string('y', 3_000))]);
        }
        var compacted = tight.Build();
        Check("compaction happened", tight.Compactions > 0, tight.Compactions.ToString());
        Check("compacted note opens the transcript", compacted[1].Role == "user" && compacted[1].Content.Contains("[compacted]"));
        Check("recent rounds survive verbatim", compacted.Any(t => t.Content.Contains("round 5")));
        // Round 0 may still appear inside the summary line; what matters is that it is no longer
        // a verbatim assistant turn of its own.
        Check("older rounds are folded", compacted.Count(t => t.Role == "assistant") <= 3 && compacted[1].Content.Contains("said:"),
            compacted.Count(t => t.Role == "assistant").ToString());

        // The compacted note must keep the plan, the files changed and the open blocker.
        var rich = new AgentContext("SYS", "TASK", 2_000);
        rich.AddRound("Plan: edit a.cs then run the build.",
            [new ToolObservation("write_file", "{\"path\":\"src/a.cs\",\"placeholder\":\"x\",\"content\":\"y\"}", true, "written")]);
        for (var i = 0; i < 5; i++)
        {
            rich.AddRound("next " + i,
                [new ToolObservation("run_terminal_command", "{\"command\":\"dotnet build\"}", false,
                    "error CS1002: ; expected\n" + new string('e', 2_500))]);
        }
        var richTurns = rich.Build();
        var note = richTurns[1].Content;
        Check("compaction keeps the plan", note.Contains("plan: Plan: edit a.cs"), note[..Math.Min(160, note.Length)]);
        Check("compaction lists changed files", note.Contains("files changed: src/a.cs"), note);
        Check("compaction lists failures", note.Contains("calls that failed: run_terminal_command"), note);
        Check("compaction names the blocker", note.Contains("blocked by: run_terminal_command: error CS1002"), note);
        var compactRoles = compacted.Select(t => t.Role).ToList();
        Check("no two same-role turns in a row", compactRoles.Zip(compactRoles.Skip(1)).All(pair => pair.First != pair.Second),
            string.Join(",", compactRoles));

        // --- W2-3 tool permissions --------------------------------------------------------------
        var permSettings = new ChatSettings();
        var saves = 0;
        var perm = new ToolPermission(permSettings, () => saves++);
        Check("no grant by default", !perm.HasGrant("write_file") && !perm.HasGrant("run_terminal_command"));
        Check("only side effects are gated", AgentTools.RequiresApproval("write_file")
              && AgentTools.RequiresApproval("create_file") && AgentTools.RequiresApproval("run_terminal_command")
              && !AgentTools.RequiresApproval("read_file") && !AgentTools.RequiresApproval("grep_search"));

        perm.Remember("write_file", ToolDecision.AllowSession);
        Check("session grant is per tool", perm.HasGrant("write_file") && !perm.HasGrant("create_file"));
        Check("session grant is not saved", saves == 0, saves.ToString());

        perm.Remember("run_terminal_command", ToolDecision.AllowAlways);
        Check("always grant applies", perm.HasGrant("run_terminal_command"));
        Check("always grant is saved once", saves == 1 && permSettings.ApprovedTools.Contains("run_terminal_command"), saves.ToString());

        var nextRun = new ToolPermission(permSettings, () => saves++);
        Check("always grant survives a restart", nextRun.HasGrant("run_terminal_command") && !nextRun.HasGrant("write_file"));
        nextRun.Revoke("run_terminal_command");
        Check("revoke removes a permanent grant", !nextRun.HasGrant("run_terminal_command") && saves == 2, saves.ToString());

        // Read-only commands must run without a prompt; anything chainable must not.
        Check("read-only command is silent", AgentTools.IsSafeCommand("dir") && AgentTools.IsSafeCommand("dotnet build -c Release")
              && AgentTools.IsSafeCommand("git status"));
        Check("chained command is not safe", !AgentTools.IsSafeCommand("dir && del x") && !AgentTools.IsSafeCommand("type a.txt | more")
              && !AgentTools.IsSafeCommand("echo hi > out.txt"));
        Check("destructive command is not safe", !AgentTools.IsSafeCommand("del readme.md") && !AgentTools.IsSafeCommand("format c:"));

        // The gate must sit in front of the filesystem, not behind argument validation.
        // %TEMP% is not writable for this process on the dev box; keep the sandbox inside the repo.
        var guardDir = Path.Combine(Directory.GetCurrentDirectory(), "probe-guard-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(guardDir);
        try
        {
            var guarded = new WorkspaceFileService(guardDir);
            Check("workspace path counts as inside", guarded.IsInsideRoot("notes.txt") && guarded.IsInsideRoot("./sub/x.txt"));
            Check("outside path counts as outside", !guarded.IsInsideRoot(Path.Combine(Path.GetPathRoot(guardDir)!, "Windows", "x.txt"))
                  && !guarded.IsInsideRoot(Path.GetFullPath(Path.Combine(guardDir, "..", "outside.txt"))));
            var asked = new List<string>();
            guarded.Authorize = (call, _) => { asked.Add(call.Name); return Task.FromResult<string?>("【系统提示：拒绝】"); };
            guarded.ExecuteAsync(new AgentToolCall("read_file", new() { ["path"] = "missing.txt" }), default).GetAwaiter().GetResult();
            Check("reads bypass the gate", asked.Count == 0, string.Join(",", asked));

            var refused = guarded.ExecuteAsync(new AgentToolCall("create_file", new() { ["path"] = "blocked.txt", ["content"] = "x" }), default).GetAwaiter().GetResult();
            Check("refused call is reported to the model", !refused.Ok && refused.Output.Contains("拒绝"), refused.Output);
            Check("refused call never touched the disk", !File.Exists(Path.Combine(guardDir, "blocked.txt")));

            guarded.Authorize = (_, _) => Task.FromResult<string?>(null);
            var allowedWrite = guarded.ExecuteAsync(new AgentToolCall("create_file", new() { ["path"] = "ok.txt", ["content"] = "hello" }), default).GetAwaiter().GetResult();
            Check("approved call runs", allowedWrite.Ok && File.Exists(Path.Combine(guardDir, "ok.txt")), allowedWrite.Output);
            Check("gate only asks for side effects", asked.SequenceEqual(["create_file"]), string.Join(",", asked));
        }
        finally
        {
            try { Directory.Delete(guardDir, true); } catch { }
        }

        // --- shell folder aliases -------------------------------------------------
        // "在桌面写一个 x.md" arrives as 桌面\x.md. Treated as workspace-relative it used to
        // create <workspace>\桌面\x.md: the write succeeded, the user saw nothing, and the
        // product looked like it could not write to the desktop at all.
        var aliasRoot = Path.Combine(Directory.GetCurrentDirectory(), "probe-alias-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(aliasRoot);
        try
        {
            var files = new WorkspaceFileService(aliasRoot);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var marker = "orbytide-alias-" + Guid.NewGuid().ToString("N")[..8] + ".md";
            // The mapping is asserted through IsInsideRoot: a shell folder is by definition
            // outside the workspace. Asserting the write itself would make this probe depend on
            // the process token, which is exactly the condition it must not depend on.
            Check("桌面 is not treated as a workspace folder", !files.IsInsideRoot(Path.Combine("桌面", marker)));
            var wrote = files.ExecuteAsync(
                new AgentToolCall("create_file", new() { ["path"] = Path.Combine("桌面", marker), ["content"] = "x" }),
                default).GetAwaiter().GetResult();
            var onDesktop = Path.Combine(desktop, marker);
            // Either the file landed on the desktop, or the process is not allowed to write
            // there and the error must name the desktop path — never a silent write elsewhere.
            Check("the write targets the desktop",
                  (wrote.Ok && File.Exists(onDesktop)) || wrote.Output.Contains(onDesktop), wrote.Output);
            Check("nothing was created inside the workspace", !Directory.Exists(Path.Combine(aliasRoot, "桌面")));
            try { File.Delete(onDesktop); } catch { }

            // A project that really has a 桌面 folder keeps working: the real folder wins.
            var localFolder = Path.Combine(aliasRoot, "桌面");
            Directory.CreateDirectory(localFolder);
            Check("a real workspace folder named 桌面 stays inside", files.IsInsideRoot(Path.Combine("桌面", "local.md")));
            var localWrite = files.ExecuteAsync(
                new AgentToolCall("create_file", new() { ["path"] = Path.Combine("桌面", "local.md"), ["content"] = "y" }),
                default).GetAwaiter().GetResult();
            Check("a real workspace folder named 桌面 is not hijacked",
                  localWrite.Ok && File.Exists(Path.Combine(localFolder, "local.md")), localWrite.Output);
        }
        finally
        {
            try { Directory.Delete(aliasRoot, true); } catch { }
        }

        Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
        Environment.Exit(failures == 0 ? 0 : 1);
    }
}
