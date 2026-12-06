using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// DeepSeek Harness 桥的契约测试。
///
/// 这里跑的是**真的子进程**：一个假的 dsh（node + 几十行的 stub）按 dsh 的 NDJSON 行为吐事件。
/// 用它而不是直接调真 dsh，是因为探针要能在没有模型、没有网络、没有 1.4GB 依赖的机器上
/// 回答三件事：解析对不对、进程管得住吗、失败和取消会不会静默。
///
/// 真实运行抓下来的行（deepseek-r1:8b + Ollama）作为<see cref="RealRunLines"/>逐字喂给解析器，
/// 保证 stub 不是我自己想象出来的格式。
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

    /// <summary>2026-12-06 在本机用 <c>dsh --profile headless --json</c> + Ollama 跑出的原始行。</summary>
    private static readonly string[] RealRunLines =
    [
        """{"type":"session","sessionId":"session-fd16d879-2daa-4183-9686-ac8d2229edfc","cwd":"C:\\work"}""",
        """{"type":"status","phase":"turn_start","turn":1}""",
        """{"type":"status","phase":"step_start","turn":1,"step":1}""",
        """{"type":"thinking","text":"用户要两个字。"}""",
        """{"type":"text","text":"\nReceived"}""",
        """{"type":"status","phase":"step_end","turn":1,"step":1,"usage":{"inputTokens":981,"outputTokens":454,"totalTokens":1436,"cacheReadTokens":1}}""",
        """{"type":"status","phase":"turn_end","turn":1,"reason":{"kind":"completed"}}""",
        """{"type":"final","sessionId":"session-fd16d879-2daa-4183-9686-ac8d2229edfc","reason":{"kind":"completed"},"text":"\nReceived"}"""
    ];

    private static string? nodePath;

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        root = Path.Combine(Environment.CurrentDirectory, "probe-root-dsh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        nodePath = FindNode();

        try
        {
            Console.WriteLine("[1] 运行时探测：缺什么就说什么");
            var missing = new DshEngine(Path.Combine(root, "data-none")).Locate();
            Check("a missing runtime is not available", !missing.Available);
            Check("the reason names the directory it looked in",
                missing.Reason.Contains(Path.Combine(root, "data-none", "dsh"), StringComparison.Ordinal), missing.Reason);

            var noNode = MakeRuntime("no-node", withNode: false, withEntry: true);
            var noNodeRuntime = new DshEngine(Path.Combine(root, "data-a"), noNode).Locate();
            Check("a runtime without node.exe is not available", !noNodeRuntime.Available);
            Check("the reason says node.exe is missing", noNodeRuntime.Reason.Contains("node.exe"), noNodeRuntime.Reason);

            var noEntry = MakeRuntime("no-entry", withNode: true, withEntry: false);
            var noEntryRuntime = new DshEngine(Path.Combine(root, "data-b"), noEntry).Locate();
            Check("a runtime without the dsh entry is not available", !noEntryRuntime.Available);
            Check("the reason names bin.js", noEntryRuntime.Reason.Contains("bin.js"), noEntryRuntime.Reason);

            if (nodePath is null)
            {
                Console.WriteLine("  SKIP  node.exe 不在 PATH 上，进程相关的用例跳过");
            }
            else
            {
                RunProcessTests();
            }

            Console.WriteLine("\n[2] 解析：真实运行抓下来的行");
            var session = DshEventMapper.Parse(RealRunLines[0]);
            Check("the session event carries the id", session.Kind == DshEventKind.Session
                && session.SessionId == "session-fd16d879-2daa-4183-9686-ac8d2229edfc", session.SessionId);
            var thinkingEvent = DshEventMapper.Parse(RealRunLines[3]);
            Check("thinking arrives as its own kind", thinkingEvent.Kind == DshEventKind.Thinking && thinkingEvent.Text == "用户要两个字。");
            var textEvent = DshEventMapper.Parse(RealRunLines[4]);
            Check("text is kept verbatim, leading newline included",
                textEvent.Kind == DshEventKind.Text && textEvent.Text == "\nReceived", textEvent.Text);
            var usageEvent = DshEventMapper.Parse(RealRunLines[5]);
            Check("usage is read off step_end",
                usageEvent.Kind == DshEventKind.Status && usageEvent.InputTokens == 981
                && usageEvent.OutputTokens == 454 && usageEvent.CachedTokens == 1,
                $"{usageEvent.InputTokens}/{usageEvent.OutputTokens}/{usageEvent.CachedTokens}");
            var finalEvent = DshEventMapper.Parse(RealRunLines[7]);
            Check("final carries the answer and the reason",
                finalEvent.Kind == DshEventKind.Final && finalEvent.Text == "\nReceived"
                && finalEvent.Reason == "completed" && finalEvent.Error.Length == 0, finalEvent.Reason);

            Console.WriteLine("\n[3] 解析：失败与未知");
            var failure = DshEventMapper.Parse(
                """{"type":"final","sessionId":"s1","reason":{"kind":"error","error":{"message":"no API key","code":"MISSING_CREDENTIAL"}},"text":""}""");
            Check("a failed turn keeps its message", failure.Kind == DshEventKind.Final
                && failure.Error == "no API key" && failure.Text.Length == 0, failure.Error);
            var runnerError = DshEventMapper.Parse("""{"type":"error","message":"--session-id is unknown"}""");
            Check("a runner error is its own kind", runnerError.Kind == DshEventKind.Error && runnerError.Text == "--session-id is unknown");
            var unknown = DshEventMapper.Parse("""{"type":"future_thing","x":1}""");
            Check("an unknown event type is ignored, not fatal", unknown.Kind == DshEventKind.Ignored);
            var toolCall = DshEventMapper.Parse("""{"type":"tool_call","callId":"c1","tool":"read","input":{"path":"a.txt"}}""");
            Check("tool calls keep their arguments as JSON",
                toolCall.Kind == DshEventKind.ToolCall && toolCall.Tool == "read" && toolCall.InputJson.Contains("a.txt"),
                toolCall.InputJson);
            var toolResult = DshEventMapper.Parse("""{"type":"tool_result","callId":"c1","status":"error","result":"boom"}""");
            Check("a failed tool result is marked not ok", toolResult.Kind == DshEventKind.ToolResult && !toolResult.Ok);

            Console.WriteLine("\n[4b] 真 dsh（可选）：ORBYTIDE_DSH_REAL 指向真实运行时");
            var realRoot = Environment.GetEnvironmentVariable("ORBYTIDE_DSH_REAL");
            if (string.IsNullOrWhiteSpace(realRoot))
            {
                Console.WriteLine("  SKIP  没有设置 ORBYTIDE_DSH_REAL");
            }
            else
            {
                RealRun(realRoot!);
            }

            Console.WriteLine("\n[4] 会话号的位置");
            var convDir = Path.Combine(root, "sessions", "conv-1");
            Check("an unknown conversation has no session id", DshEngine.ReadSessionId(convDir).Length == 0);
            DshEngine.WriteSessionId(convDir, "session-x1");
            Check("the session id round-trips", DshEngine.ReadSessionId(convDir) == "session-x1");
            DshEngine.WriteSessionId(null, "session-x2");
            DshEngine.WriteSessionId(convDir, "   ");
            Check("a blank write is a no-op rather than a broken file", DshEngine.ReadSessionId(convDir) == "session-x1");
        }
        catch (Exception exception)
        {
            Console.WriteLine($"  FAIL  the probe threw: {exception}");
            failures++;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 收尾失败不该影响结论 */ }
        }

        Console.WriteLine(failures == 0 ? "\nALL PASS" : $"\n{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static void RunProcessTests()
    {
        Console.WriteLine("\n[5] 真子进程：一次成功的运行");
        var runtimeDir = MakeRuntime("ok", withNode: true, withEntry: true);
        File.Copy(nodePath!, Path.Combine(runtimeDir, "node.exe"), overwrite: true);
        var work = Path.Combine(root, "work-ok");
        Directory.CreateDirectory(work);
        var engine = new DshEngine(Path.Combine(root, "data-ok"), runtimeDir);
        var runtime = engine.Locate();
        Check("a complete runtime is available", runtime.Available, runtime.Reason);
        Check("its node version is readable", engine.NodeVersion(runtime).StartsWith("v", StringComparison.Ordinal),
            engine.NodeVersion(runtime));

        var seen = new List<DshEvent>();
        Environment.SetEnvironmentVariable("DSH_STUB_MODE", "ok");
        var result = engine.RunAsync(runtime, work, "回答两个字", string.Empty, "workspace-write",
            mapped => seen.Add(mapped), CancellationToken.None).GetAwaiter().GetResult();

        Check("the run succeeds", result.Ok, result.Error);
        Check("the answer is the final text", result.Text.Contains("收到", StringComparison.Ordinal), result.Text);
        Check("the session id is captured", result.SessionId.StartsWith("session-stub", StringComparison.Ordinal), result.SessionId);
        Check("the session id is written next to the conversation",
            File.Exists(Path.Combine(work, "dsh-session.txt"))
            && File.ReadAllText(Path.Combine(work, "dsh-session.txt")) == result.SessionId);
        Check("usage is summed from step_end", result.InputTokens == 120 && result.OutputTokens == 40,
            $"{result.InputTokens}/{result.OutputTokens}");
        Check("tool calls are counted", result.ToolCalls == 1, result.ToolCalls.ToString());
        Check("thinking reaches the caller", seen.Any(item => item.Kind == DshEventKind.Thinking),
            string.Join(",", seen.Select(item => item.Kind).Distinct()));
        Check("text reaches the caller before final", seen.FindIndex(item => item.Kind == DshEventKind.Text)
            < seen.FindIndex(item => item.Kind == DshEventKind.Final));

        Console.WriteLine("\n[6] 真子进程：续同一段对话");
        var second = engine.RunAsync(runtime, work, "继续", result.SessionId, "workspace-write",
            _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check("the session id is passed back to dsh",
            File.Exists(Path.Combine(work, "args.txt"))
            && File.ReadAllText(Path.Combine(work, "args.txt")).Contains(result.SessionId, StringComparison.Ordinal),
            File.Exists(Path.Combine(work, "args.txt")) ? File.ReadAllText(Path.Combine(work, "args.txt")) : "no args file");
        Check("the second run still answers", second.Ok && second.Text.Contains("收到", StringComparison.Ordinal), second.Error);

        Console.WriteLine("\n[7] 真子进程：失败不静默");
        Environment.SetEnvironmentVariable("DSH_STUB_MODE", "error");
        var failed = engine.RunAsync(runtime, work, "失败一次", string.Empty, "workspace-write",
            _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check("a failed run reports its message", !failed.Ok && failed.Error.Contains("no API key", StringComparison.Ordinal), failed.Error);
        Check("a failed run invents no answer", failed.Text.Length == 0, failed.Text);

        Console.WriteLine("\n[8] 真子进程：取消");
        Environment.SetEnvironmentVariable("DSH_STUB_MODE", "sleep");
        using var cancellation = new CancellationTokenSource();
        var task = engine.RunAsync(runtime, work, "跑很久", string.Empty, "workspace-write",
            _ => { }, cancellation.Token);
        // 等到 stub 真的开始跑（它会先写一行 session），再取消——取消一个还没启动的进程
        // 测的是别的东西。
        var started = DateTime.UtcNow;
        while (!File.Exists(Path.Combine(work, "started.txt")) && (DateTime.UtcNow - started).TotalSeconds < 10)
        {
            Thread.Sleep(50);
        }

        cancellation.Cancel();
        var cancelled = task.GetAwaiter().GetResult();
        Check("cancelling marks the run cancelled", cancelled.Cancelled, cancelled.Error);
        Check("a cancelled run returns instead of hanging", (DateTime.UtcNow - started).TotalSeconds < 20,
            (DateTime.UtcNow - started).TotalSeconds.ToString("0.0"));

        Console.WriteLine("\n[9] 真子进程：坏行不断流");
        Environment.SetEnvironmentVariable("DSH_STUB_MODE", "malformed");
        var tolerant = engine.RunAsync(runtime, work, "坏一行", string.Empty, "workspace-write",
            _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check("a malformed line does not lose the answer",
            tolerant.Ok && tolerant.Text.Contains("收到", StringComparison.Ordinal), tolerant.Error);

        Console.WriteLine("\n[10] 真子进程：并发只有一个");
        Environment.SetEnvironmentVariable("DSH_STUB_MODE", "sleep");
        var first = engine.RunAsync(runtime, work, "第一条", string.Empty, "workspace-write", _ => { }, CancellationToken.None);
        Thread.Sleep(400);
        var concurrent = engine.RunAsync(runtime, work, "第二条", string.Empty, "workspace-write",
            _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check("a second concurrent run is refused, not queued silently",
            !concurrent.Ok && concurrent.Error.Contains("还没结束", StringComparison.Ordinal), concurrent.Error);
        engine.Cancel();
        first.GetAwaiter().GetResult();
        Environment.SetEnvironmentVariable("DSH_STUB_MODE", null);
    }


    /// <summary>
    /// 对着真的 dsh 跑一轮。探针默认不跑它（依赖 1.4GB 运行时、一个模型和一个 Key），
    /// 但只要有人指着真运行时跑过一次，stub 的格式就不再是猜的。
    /// </summary>
    private static void RealRun(string realRoot)
    {
        var engine = new DshEngine(Path.Combine(root, "data-real"), realRoot);
        var runtime = engine.Locate();
        Check("the real runtime is available", runtime.Available, runtime.Reason);
        if (!runtime.Available) return;

        var work = Path.Combine(root, "work-real");
        Directory.CreateDirectory(work);
        var seen = new List<DshEvent>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = engine.RunAsync(runtime, work, "回答两个字：收到", string.Empty, "workspace-write",
            mapped => seen.Add(mapped), CancellationToken.None).GetAwaiter().GetResult();
        clock.Stop();

        Check("the real dsh answers", result.Ok && result.Text.Trim().Length > 0, result.Error);
        Check("the real run reports a session id", result.SessionId.StartsWith("session-", StringComparison.Ordinal), result.SessionId);
        Check("the real run reports usage", result.InputTokens > 0 && result.OutputTokens > 0,
            $"{result.InputTokens}/{result.OutputTokens}");
        Check("the real run's events are the documented ones",
            seen.Any(item => item.Kind == DshEventKind.Session) && seen.Any(item => item.Kind == DshEventKind.Final),
            string.Join(",", seen.Select(item => item.Kind).Distinct()));
        Console.WriteLine($"       · 真实一轮：{clock.Elapsed.TotalSeconds:0.0}s，{result.Text.Trim().Length} 字");
    }

    /// <summary>造一个假的 dsh 运行时目录；stub 的行为由 DSH_STUB_MODE 决定。</summary>
    private static string MakeRuntime(string name, bool withNode, bool withEntry)
    {
        var dir = Path.Combine(root, "rt-" + name);
        Directory.CreateDirectory(dir);
        if (withNode)
        {
            // 只要路径存在就够 Locate 判定；真要用它跑，调用方会把真的 node.exe 拷过来。
            File.WriteAllText(Path.Combine(dir, "node.exe"), string.Empty);
        }

        if (withEntry)
        {
            var entryDir = Path.Combine(dir, "node_modules", "@deepseek-ai", "dsh", "lib");
            Directory.CreateDirectory(entryDir);
            File.WriteAllText(Path.Combine(entryDir, "bin.js"), Stub);
        }

        return dir;
    }

    private static string? FindNode()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var part in path.Split(Path.PathSeparator))
        {
            if (part.Length == 0) continue;
            var candidate = Path.Combine(part, "node.exe");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>
    /// 假 dsh：读 stdin、按 dsh 的线上格式吐事件。它只模仿探针要断言的那部分行为——
    /// 事件顺序、usage 位置、会话号参数、失败与永不结束。
    /// </summary>
    private const string Stub = """
const fs = require('node:fs');
const path = require('node:path');
const args = process.argv.slice(2);
const mode = process.env.DSH_STUB_MODE || 'ok';
const sessionArgIndex = args.indexOf('--session-id');
const sessionId = sessionArgIndex >= 0 ? args[sessionArgIndex + 1] : 'session-stub-' + process.pid;
const write = (value) => process.stdout.write(JSON.stringify(value) + '\n');
const cwd = process.cwd();

fs.writeFileSync(path.join(cwd, 'args.txt'), args.join('\n'));
let task = '';
try { task = fs.readFileSync(0, 'utf8'); } catch {}

const waitStdin = () => new Promise(resolve => setTimeout(resolve, 30));
const main = async () => {
  await waitStdin();
  if (mode === 'sleep') {
    write({ type: 'session', sessionId, cwd });
    fs.writeFileSync(path.join(cwd, 'started.txt'), '1');
    await new Promise(resolve => setTimeout(resolve, 60000));
    return;
  }
  if (mode === 'malformed') {
    process.stdout.write('this line is not json\n');
  }
  if (mode === 'error') {
    write({ type: 'session', sessionId, cwd });
    write({ type: 'status', phase: 'turn_start', turn: 1 });
    write({ type: 'status', phase: 'turn_end', turn: 1, reason: { kind: 'error', error: { message: 'no API key', code: 'MISSING_CREDENTIAL' } } });
    write({ type: 'final', sessionId, reason: { kind: 'error', error: { message: 'no API key' } }, text: '' });
    process.exitCode = 1;
    return;
  }
  write({ type: 'session', sessionId, cwd });
  write({ type: 'status', phase: 'turn_start', turn: 1 });
  write({ type: 'status', phase: 'step_start', turn: 1, step: 1 });
  write({ type: 'thinking', text: '想一想。' });
  write({ type: 'tool_call', callId: 'c1', tool: 'read', input: { path: 'a.txt' } });
  write({ type: 'tool_result', callId: 'c1', status: 'completed', result: 'ok' });
  write({ type: 'text', text: '收到' });
  write({ type: 'status', phase: 'step_end', turn: 1, step: 1, usage: { inputTokens: 120, outputTokens: 40 } });
  write({ type: 'status', phase: 'turn_end', turn: 1, reason: { kind: 'completed' } });
  write({ type: 'final', sessionId, reason: { kind: 'completed' }, text: '收到' });
};
main();
""";
}
