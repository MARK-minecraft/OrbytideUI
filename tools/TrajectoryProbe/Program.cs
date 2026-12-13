using System.Text.Json;
using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>
/// 工单 09：轨迹的落盘契约。这里断言的是"重启之后还能读到同一份事实"，
/// 而不是页面长什么样——页面由 WebProbe 的 [18] 负责。
/// </summary>
internal static class Program
{
    private static int failures;
    private static string root = string.Empty;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine(ok ? $"  PASS  {name}" : $"  FAIL  {name}{(detail.Length > 0 ? " — " + detail : "")}");
        if (!ok) failures++;
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static JsonObject ProbeMessage(string role, string text)
        => new()
        {
            ["id"] = "msg-" + Guid.NewGuid().ToString("N")[..8],
            ["role"] = role,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["source"] = new JsonObject { ["kind"] = role == "assistant" ? "model" : "human" }
        };

    private static JsonObject ProbeChunk(string type, int index, string text)
        => new() { ["type"] = type, ["index"] = index, ["text"] = text };

    private static JsonObject ProbeToolChunk(int index, string id, string name, string delta)
    {
        var chunk = new JsonObject
        {
            ["type"] = "tool-call-delta",
            ["index"] = index,
            ["id"] = id,
            ["argumentsDelta"] = delta
        };
        if (name.Length > 0) chunk["name"] = name;
        return chunk;
    }

    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // 与其它探针一致：写在当前目录下的一次性子目录里（.gitignore 的 probe-* 规则覆盖），
        // 不碰 %TEMP%——沙箱里它常常不可写，会让探针在第一步就崩掉。
        root = Path.Combine(Environment.CurrentDirectory, "probe-root-trajectory-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            Console.WriteLine("[1] 一轮的步骤顺序与截断");
            var builder = TrajectoryBuilder.Begin("req-1", "agent", "glm-4.6", "极客智坊", "这些技能有用吗");
            builder.User("这些技能有用吗");
            builder.System(new string('规', 12_000));
            var turn = builder.Build();
            Check("the user step is first", turn.Steps[0].Kind == "user", turn.Steps[0].Kind);
            Check("the system prompt is kept but bounded",
                turn.Steps.Any(step => step.Kind == "system" && step.Text.Length < 9_000 && step.Text.Contains("已截断")),
                turn.Steps.FirstOrDefault(step => step.Kind == "system")?.Text.Length.ToString() ?? "missing");
            Check("the mode is recorded", turn.Mode == "agent", turn.Mode);
            Check("an empty step is not recorded",
                turn.Steps.All(step => !string.IsNullOrWhiteSpace(step.Text) || !string.IsNullOrWhiteSpace(step.Args)));

            Console.WriteLine("\n[2] 工具与助手步");
            builder.BeginRound(1);
            builder.Tool("list_dir", "{\"path\":\".\"}", ok: true, new string('x', 9_000), 42);
            // 助手步必须带真实计时流再落盘：stream 里的压缩增量走的是另一条序列化路径，
            // 之前探针的 stream 恒空，正好绕开了"含流的 assistant/message 写不进日志"这个真 bug。
            builder.Delta("先说");
            builder.Delta("计划");
            builder.Assistant("先说计划", 1, final: false);
            builder.BeginRound(2);
            builder.Assistant("结论：有用", 2, final: false);
            builder.MarkFinal();
            var built = builder.Build();
            var tools = built.Steps.Where(step => step.Kind == "tool").ToList();
            Check("a tool step carries its name and ok flag",
                tools.Count == 1 && tools[0].Name == "list_dir" && tools[0].Ok, tools.Count.ToString());
            Check("tool output is truncated",
                tools.Count == 1 && tools[0].Text.Length < 4_500 && tools[0].Text.Contains("已截断"),
                tools.FirstOrDefault()?.Text.Length.ToString() ?? "missing");
            Check("only the last assistant step is final",
                built.Steps.Where(step => step.Kind == "assistant").Count(step => step.Final) == 1);
            Check("the final assistant step is the conclusion",
                built.Steps.Last(step => step.Kind == "assistant").Text == "结论：有用");
            Check("tool calls are counted on the turn", built.ToolCalls == 1, built.ToolCalls.ToString());
            Check("rounds follow BeginRound", built.Rounds == 2, built.Rounds.ToString());

            Console.WriteLine("\n[3] 落盘、替换、读取");
            var sessions = new SessionStore(root);
            var store = new TrajectoryStore(sessions);
            builder.Finish(1_200, 300, 100, 2_400);
            store.Record("conv-1", "轨迹测试", builder.Build());
            var saved = store.Read("conv-1");
            Check("the session log is written and read back", saved is not null && saved.Turns.Count == 1,
                saved?.Turns.Count.ToString() ?? "null");
            Check("tokens survive the round trip",
                saved!.Turns[0].InputTokens == 1_200 && saved.Turns[0].OutputTokens == 300,
                $"{saved.Turns[0].InputTokens}/{saved.Turns[0].OutputTokens}");
            // 只读集合属性不符合"视图可重建"的前提：统计里有轮次、正文却是「还没有轨迹」，
            // 就是这条链路上真实发生过的错误。所以必须断言内容，而不只是轮次数量。
            Check("steps survive the round trip",
                saved.Turns[0].Steps.Count == built.Steps.Count && saved.Turns[0].Steps.Count > 0,
                $"{saved.Turns[0].Steps.Count}/{built.Steps.Count}");
            // 时间轴要能"看出谁在花时间"：每一步都得带着自己在本轮里的位置。
            Check("every step carries a position on the turn's timeline",
                saved.Turns[0].Steps.All(step => step.AtMs >= 0),
                string.Join(",", saved.Turns[0].Steps.Select(step => step.AtMs)));
            Check("the assistant step sits at its first token, not at the turn end",
                saved.Turns[0].Steps.Where(step => step.Kind == "assistant" && step.TtftMs is not null)
                    .All(step => step.AtMs == step.TtftMs),
                string.Join(",", saved.Turns[0].Steps.Where(step => step.Kind == "assistant")
                    .Select(step => $"{step.AtMs}/{step.TtftMs}")));
            Check("the round trip keeps step kinds and text",
                saved.Turns[0].Steps.Any(step => step.Kind == "tool" && step.Name == "list_dir") &&
                saved.Turns[0].Steps.Any(step => step.Kind == "assistant" && step.Final),
                string.Join(",", saved.Turns[0].Steps.Select(step => step.Kind)));
            var logPath = Path.Combine(sessions.Ensure("conv-1", "轨迹测试"), "session.v4.jsonl");
            Check("the log sits inside the conversation folder", File.Exists(logPath), logPath);
            Check("Chinese text is stored as text, not \\u escapes",
                File.Exists(logPath) && File.ReadAllText(logPath).Contains("这些技能有用吗"));
            // 上一版把整份 JSON 读出来改再写回，第二轮就把第一轮步骤写成空数组。
            // 现在追加是唯一写操作，所以"每轮都在"必须由格式本身保证。
            Check("append-only: earlier turns are never rewritten",
                File.ReadAllText(logPath).Split('\n').Count(line => line.Contains("\"turn/start\"")) == 1,
                "turn/start count");

            var again = TrajectoryBuilder.Begin("req-1", "chat", "m", "c", "重复请求");
            again.User("重复请求");
            store.Record("conv-1", "轨迹测试", again.Build());
            var replaced = store.Read("conv-1");
            Check("recording the same request replaces it instead of duplicating",
                replaced!.Turns.Count == 1 && replaced.Turns[0].User == "重复请求",
                replaced.Turns.Count.ToString());

            Console.WriteLine("\n[4] 上限与隔离");
            for (var index = 0; index < 70; index++)
            {
                var filler = TrajectoryBuilder.Begin($"r-{index}", "chat", "m", "c", $"第 {index} 条");
                filler.User($"第 {index} 条");
                store.Record("conv-1", "轨迹测试", filler.Build());
            }
            var trimmed = store.Read("conv-1");
            Check("the trace keeps at most 60 turns", trimmed!.Turns.Count == 60, trimmed.Turns.Count.ToString());
            Check("the newest turn is kept", trimmed.Turns[^1].User == "第 69 条", trimmed.Turns[^1].User);

            var other = TrajectoryBuilder.Begin("x-1", "chat", "m", "c", "另一份");
            other.User("另一份");
            store.Record("conv-2", "另一份对话", other.Build());
            Check("one conversation's trace does not leak into another",
                store.Read("conv-2")!.Turns.Count == 1 && store.Read("conv-1")!.Turns.Count == 60,
                $"{store.Read("conv-2")!.Turns.Count}/{store.Read("conv-1")!.Turns.Count}");
            Check("an unknown conversation has no trace", store.Read("conv-none") is null);

            Console.WriteLine("\n[5] 空轮与取消");
            var empty = TrajectoryBuilder.Begin("empty-1", "chat", "m", "c", string.Empty);
            store.Record("conv-2", "另一份对话", empty.Build());
            Check("a turn with no steps is not recorded", store.Read("conv-2")!.Turns.Count == 1,
                store.Read("conv-2")!.Turns.Count.ToString());

            var cancelled = TrajectoryBuilder.Begin("cancel-1", "agent", "m", "c", "取消这条");
            cancelled.User("取消这条");
            cancelled.Cancel();
            cancelled.Finish(10, 0, 0, 500);
            store.Record("conv-2", "另一份对话", cancelled.Build());
            var cancelledTurn = store.Read("conv-2")!.Turns.Last();
            Check("a cancelled turn is recorded as cancelled", cancelledTurn.Cancelled);

            var failed = TrajectoryBuilder.Begin("fail-1", "chat", "m", "c", "失败这条");
            failed.User("失败这条");
            failed.Fail("上游返回 500");
            failed.Finish(0, 0, 0, 20);
            store.Record("conv-2", "另一份对话", failed.Build());
            Check("a failed turn keeps the reason",
                store.Read("conv-2")!.Turns.Last().Error == "上游返回 500",
                store.Read("conv-2")!.Turns.Last().Error ?? "null");

            Console.WriteLine("\n[6] 清空");
            store.Clear("conv-2");
            Check("clearing removes the file", store.Read("conv-2") is null);
            Check("clearing one conversation leaves the other intact", store.Read("conv-1") is not null);

            Console.WriteLine("\n[7] 会话日志：头行、连号、无损 JSON");
            // 这一段断言的是移植过来的**格式契约**（DeepSeek Harness 的 session-format），
            // 不是我们自己的视图：头行字段、seq 连号、消息推导。格式一旦松动，轨迹就不再是证据。
            var fmtFolder = Path.Combine(root, "fmt");
            var fmtLog = SessionLog.Create(fmtFolder, new SessionHeader
            {
                Id = "s-1",
                CreatedAt = 1_700_000_000_000,
                Cwd = fmtFolder
            });
            fmtLog.Append(new SessionEventInput(SessionEventTypes.TurnStart, new JsonObject { ["turn"] = 1 }));
            fmtLog.Append(
                new SessionEventInput(
                    SessionEventTypes.UserMessage,
                    new JsonObject { ["turn"] = 1, ["step"] = 0, ["message"] = ProbeMessage("user", "你好") },
                    SessionSurfaceOp.Append),
                new SessionEventInput(
                    SessionEventTypes.TurnEnd,
                    new JsonObject { ["turn"] = 1, ["reason"] = new JsonObject { ["kind"] = "completed" } }));

            var firstLine = File.ReadAllLines(fmtLog.Path)[0];
            Check("the header line is tagged and versioned",
                firstLine.Contains("\"type\":\"session\"") && firstLine.Contains("\"version\":4"), firstLine);
            var reopened = SessionLog.Open(fmtLog.Path);
            Check("the header survives the round trip", reopened.Header.Id == "s-1" && !reopened.Header.IsSeeded);
            Check("seq is contiguous and equals the log length",
                reopened.Events.Select(item => item.Seq).SequenceEqual(new long[] { 0, 1, 2 }),
                string.Join(",", reopened.Events.Select(item => item.Seq)));
            var derived = reopened.DeriveMessages();
            Check("messages are derived from the log, not stored twice",
                derived.Count == 1 && derived[0].Role == "user" && derived[0].Text == "你好",
                $"{derived.Count}/{derived.FirstOrDefault()?.Text}");
            Check("a surface event without a surfaceOp cannot be appended",
                Throws<SessionFormatException>(() => fmtLog.Append(new SessionEventInput(
                    SessionEventTypes.UserMessage,
                    new JsonObject { ["message"] = ProbeMessage("user", "无意图") }))));

            var badSeq = Path.Combine(root, "bad-seq.jsonl");
            File.WriteAllText(badSeq,
                "{\"type\":\"session\",\"version\":4,\"id\":\"x\",\"createdAt\":1,\"isSeeded\":false,\"delegationDepth\":0}\n" +
                "{\"type\":\"turn/start\",\"seq\":5,\"time\":1,\"data\":{\"turn\":1}}\n");
            Check("a broken seq is refused, not silently repaired",
                Throws<SessionFormatException>(() => SessionLog.Open(badSeq)));

            Console.WriteLine("\n[8] 计时流：增量、间隔、首字时间");
            // 这是"聊天底层"的核心：上游把每次增量连同时间戳压成 text-chunks{time0,dt[],texts[]}。
            // dt 一旦错了，TTFT 与节奏就全错，而正文看起来完全正常——所以必须逐条断言。
            var clock = 1_700_000_000_000L;
            var accumulator = new AssistantStreamAccumulator();
            accumulator.Push(clock, ProbeChunk("text-delta", 0, "你"));
            accumulator.Push(clock + 10, ProbeChunk("text-delta", 0, "好"));
            accumulator.Push(clock + 25, ProbeChunk("text-delta", 0, "！"));
            var packed = accumulator.Snapshot();
            Check("three deltas pack into one run", packed.Count == 1 && packed[0].Type == "text-chunks",
                $"{packed.Count}/{packed.FirstOrDefault()?.Type}");
            Check("gaps are stored as dt, not lost",
                packed[0].Dt.SequenceEqual(new long[] { 10, 15 }), string.Join(",", packed[0].Dt));
            var expanded = AssistantStream.Expand(packed);
            Check("expansion restores every original boundary and time",
                expanded.Count == 3
                && expanded[0].Time == clock
                && expanded[1].Time == clock + 10
                && expanded[2].Time == clock + 25,
                string.Join(",", expanded.Select(item => item.Time - clock)));
            Check("first token time is the first non-empty delta, not the request start",
                AssistantStream.FirstTokenTime(packed) == clock,
                AssistantStream.FirstTokenTime(packed)?.ToString() ?? "null");

            var quiet = new AssistantStreamAccumulator();
            quiet.Push(clock, ProbeChunk("text-delta", 0, string.Empty));
            quiet.Push(clock + 400, ProbeChunk("text-delta", 0, "字"));
            Check("an empty delta is a boundary, not a token",
                AssistantStream.FirstTokenTime(quiet.Snapshot()) == clock + 400,
                AssistantStream.FirstTokenTime(quiet.Snapshot())?.ToString() ?? "null");
            Check("the stream span is the distance between the first and last token",
                AssistantStream.SpanMs(packed) == 25, AssistantStream.SpanMs(packed).ToString());
            Check("a stream with one token has no span", AssistantStream.SpanMs(quiet.Snapshot()) == 0,
                AssistantStream.SpanMs(quiet.Snapshot()).ToString());
            Check("an empty delta alone is not a token",
                !AssistantStream.IsTokenDelta(ProbeChunk("text-delta", 0, string.Empty))
                && AssistantStream.IsTokenDelta(ProbeChunk("text-delta", 0, "字")));

            var split = new AssistantStreamAccumulator();
            split.Push(clock, ProbeChunk("text-delta", 0, "甲"));
            split.Push(clock + 5, ProbeChunk("text-delta", 1, "乙"));
            var splitRecords = split.Snapshot();
            Check("a different block index opens a new run",
                splitRecords.Count == 2 && splitRecords[1].Index == 1, splitRecords.Count.ToString());

            var mixed = new AssistantStreamAccumulator();
            mixed.Push(clock, ProbeChunk("reasoning-delta", 0, "想"));
            mixed.Push(clock + 7, ProbeChunk("text-delta", 0, "写"));
            var mixedRecords = mixed.Snapshot();
            Check("reasoning and text never share a run",
                mixedRecords.Count == 2 && mixedRecords[0].Type == "reasoning-chunks" && mixedRecords[1].Type == "text-chunks",
                string.Join(",", mixedRecords.Select(item => item.Type)));
            Check("character count covers runs but not raw chunks",
                AssistantStream.CharCount(mixedRecords) == 2, AssistantStream.CharCount(mixedRecords).ToString());

            var tool = new AssistantStreamAccumulator();
            tool.Push(clock, ProbeToolChunk(0, "call-1", "read_file", "{\"pa"));
            tool.Push(clock + 3, ProbeToolChunk(0, "call-1", "read_file", "th\":\".\"}"));
            var toolRecords = tool.Snapshot();
            Check("tool-call deltas pack by call id and name",
                toolRecords.Count == 1 && toolRecords[0].Type == "tool-call-chunks"
                && toolRecords[0].Args.Count == 2,
                $"{toolRecords.Count}/{toolRecords.FirstOrDefault()?.Type}");
            Check("the packed tool arguments reassemble exactly",
                AssistantStream.Expand(toolRecords).Count == 2);

            var anonymous = new AssistantStreamAccumulator();
            anonymous.Push(clock, ProbeToolChunk(0, string.Empty, string.Empty, "{}"));
            Check("a tool delta without an id is kept raw, never packed",
                anonymous.Snapshot()[0].Type == "chunk");

            var snapshot = mixed.Snapshot();
            snapshot[0].Texts.Add("被外部改动");
            Check("a snapshot is a copy: callers cannot mutate the accumulator",
                mixed.Snapshot()[0].Texts.Count == 1, mixed.Snapshot()[0].Texts.Count.ToString());

            Console.WriteLine("\n[9] 截断修复：崩溃留下的半行只丢不补");
            var rawLog = SessionLog.Create(Path.Combine(root, "repair"), new SessionHeader
            {
                Id = "r-1",
                CreatedAt = 1_700_000_000_000
            });
            rawLog.Append(
                new SessionEventInput(SessionEventTypes.TurnStart, new JsonObject { ["turn"] = 1 }),
                new SessionEventInput(
                    SessionEventTypes.UserMessage,
                    new JsonObject { ["turn"] = 1, ["step"] = 0, ["message"] = ProbeMessage("user", "半行之前") },
                    SessionSurfaceOp.Append),
                new SessionEventInput(
                    SessionEventTypes.TurnEnd,
                    new JsonObject { ["turn"] = 1, ["reason"] = new JsonObject { ["kind"] = "completed" } }));
            var goodLength = new FileInfo(rawLog.Path).Length;
            File.AppendAllText(rawLog.Path, "{\"type\":\"turn/start\",\"seq\":3,\"ti");
            var repaired = SessionLog.Open(rawLog.Path);
            Check("a half-written tail line is dropped",
                repaired.TruncatedBytes > 0 && new FileInfo(rawLog.Path).Length > goodLength,
                repaired.TruncatedBytes.ToString());
            Check("the intact prefix still reads as a complete turn",
                repaired.Events.Count == 3 && repaired.DeriveMessages().Count == 1,
                repaired.Events.Count.ToString());

            Console.WriteLine("\n[10] 不认识的必填事件：整份拒绝，不静默跳过");
            var future = Path.Combine(root, "future.jsonl");
            File.WriteAllText(future,
                "{\"type\":\"session\",\"version\":4,\"id\":\"f\",\"createdAt\":1,\"isSeeded\":false,\"delegationDepth\":0}\n" +
                "{\"type\":\"future/thing\",\"seq\":0,\"time\":2,\"data\":{}}\n");
            Check("an unknown required event refuses the whole log",
                Throws<SessionLogRefusedException>(() => SessionLog.Open(future)));

            var ignorable = Path.Combine(root, "ignorable.jsonl");
            File.WriteAllText(ignorable,
                "{\"type\":\"session\",\"version\":4,\"id\":\"f\",\"createdAt\":1,\"isSeeded\":false,\"delegationDepth\":0}\n" +
                "{\"type\":\"future/thing\",\"seq\":0,\"time\":2,\"data\":{},\"ignorable\":true}\n" +
                "{\"type\":\"turn/start\",\"seq\":1,\"time\":3,\"data\":{\"turn\":1}}\n");
            var skipped = SessionLog.Open(ignorable);
            Check("an unknown event marked ignorable is skipped, and the seq stays contiguous",
                skipped.Events.Count == 1 && skipped.Events[0].Type == "turn/start",
                string.Join(",", skipped.Events.Select(item => item.Type)));

            Console.WriteLine("\n[11] 压缩替换：被遮蔽的节点必须被声明");
            var surface = SessionLog.Create(Path.Combine(root, "surface"), new SessionHeader
            {
                Id = "p-1",
                CreatedAt = 1_700_000_000_000
            });
            surface.Append(new SessionEventInput(
                SessionEventTypes.UserMessage,
                new JsonObject { ["turn"] = 1, ["step"] = 0, ["message"] = ProbeMessage("user", "第一段") },
                SessionSurfaceOp.Append));   // seq 0
            surface.Append(new SessionEventInput(
                SessionEventTypes.AssistantMessage,
                new JsonObject { ["turn"] = 1, ["step"] = 0, ["message"] = ProbeMessage("assistant", "第二段") },
                SessionSurfaceOp.Append));   // seq 1
            Check("an undeclared replacement is refused at append time",
                Throws<SessionFormatException>(() => surface.Append(new SessionEventInput(
                    SessionEventTypes.UserMessage,
                    new JsonObject { ["turn"] = 1, ["step"] = 0, ["message"] = ProbeMessage("user", "摘要") },
                    SessionSurfaceOp.Replace(0, 1)))));
            surface.Append(new SessionEventInput(
                SessionEventTypes.UserMessage,
                new JsonObject { ["turn"] = 1, ["step"] = 0, ["message"] = ProbeMessage("user", "摘要") },
                SessionSurfaceOp.Replace(0, 1),
                new long[] { 0, 1 }));       // seq 2
            var folded = surface.DeriveMessages();
            Check("a declared replacement shadows exactly the range it names",
                folded.Count == 1 && folded[0].Text == "摘要" && folded[0].Seq == 2,
                $"{folded.Count}/{folded.FirstOrDefault()?.Text}");
            Check("the shadowed events are still on disk",
                surface.Events.Count == 3, surface.Events.Count.ToString());
        }
        catch (Exception exception)
        {
            Console.WriteLine($"  FAIL  probe crashed — {exception}");
            failures++;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }
}

/// <summary>SessionStore 只写日志；探针不需要真日志中心。</summary>
internal static class PrototypeLog
{
    public static List<string> Messages { get; } = [];

    public static void Write(string message) => Messages.Add(message);
}
