using System.Text.Json;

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
            Check("trace.json is written and read back", saved is not null && saved.Turns.Count == 1,
                saved?.Turns.Count.ToString() ?? "null");
            Check("tokens survive the round trip",
                saved!.Turns[0].InputTokens == 1_200 && saved.Turns[0].OutputTokens == 300,
                $"{saved.Turns[0].InputTokens}/{saved.Turns[0].OutputTokens}");
            // 只读集合属性不会被 System.Text.Json 填回来：统计里有轮次、正文却是「还没有轨迹」，
            // 就是这条链路上真实发生过的错误。所以必须断言内容，而不只是轮次数量。
            Check("steps survive the round trip",
                saved.Turns[0].Steps.Count == built.Steps.Count && saved.Turns[0].Steps.Count > 0,
                $"{saved.Turns[0].Steps.Count}/{built.Steps.Count}");
            Check("the round trip keeps step kinds and text",
                saved.Turns[0].Steps.Any(step => step.Kind == "tool" && step.Name == "list_dir") &&
                saved.Turns[0].Steps.Any(step => step.Kind == "assistant" && step.Final),
                string.Join(",", saved.Turns[0].Steps.Select(step => step.Kind)));
            Check("the file sits inside the conversation folder",
                File.Exists(Path.Combine(sessions.Ensure("conv-1", "轨迹测试"), "trace.json")));
            Check("Chinese text is stored as text, not \\u escapes",
                File.ReadAllText(Path.Combine(sessions.Ensure("conv-1", "轨迹测试"), "trace.json")).Contains("这些技能有用吗"));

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
