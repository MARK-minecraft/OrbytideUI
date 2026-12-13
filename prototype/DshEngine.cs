using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// DeepSeek Harness 作为聊天引擎的桥。
///
/// 这一层只做三件事：找到运行时、把一次任务跑成子进程、把 stdout 的 NDJSON 翻译成页面已有的
/// 事件。它刻意不接管会话、工具、轨迹的持久化——那些仍然是宿主的事，否则同一份数据会有两个
/// 写者。
///
/// 为什么要先说清楚代价：dsh 的 <c>--json</c> 是**提交点投影**，不是 token 流。文本与思考都在
/// agent 的一步提交之后才成块出现（见 dsh 的 json-stream.ts 注释），所以接上它之后回答会
/// 「安静很久，然后整段出现」。这正是它只作为 Agent/搜索模式的**可选**引擎、而不是替代原生
/// 流式对话的原因。实测数据见 docs/anythingllm-native/DSH_ENGINE.md。
/// </summary>
internal sealed class DshEngine
{
    /// <summary>一次运行的结果。空文本 + <see cref="Error"/> 就是失败，不靠异常表达。</summary>
    internal sealed class RunResult
    {
        public string Text { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public int CachedTokens { get; set; }
        public int ToolCalls { get; set; }
        public long DurationMs { get; set; }
        public bool Cancelled { get; set; }
        public bool Ok => Error.Length == 0 && !Cancelled;
    }

    private readonly string dataRoot;
    private readonly string? runtimeOverride;
    private readonly object gate = new();
    private Process? process;
    private int running;

    public DshEngine(string dataRoot, string? runtimeOverride = null)
    {
        this.dataRoot = dataRoot;
        this.runtimeOverride = runtimeOverride;
    }

    /// <summary>运行时的位置与可用性。每次都重新探测：用户把它删掉之后界面不该还说是好的。</summary>
    internal sealed class Runtime
    {
        public bool Available { get; init; }
        public string Root { get; init; } = string.Empty;
        public string NodePath { get; init; } = string.Empty;
        public string EntryPath { get; init; } = string.Empty;
        public string HomePath { get; init; } = string.Empty;
        public string PatchPath { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        /// <summary>不可用时一句话说明缺什么、往哪里放。</summary>
        public string Reason { get; init; } = string.Empty;
    }

    public Runtime Locate()
    {
        var root = runtimeOverride;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetEnvironmentVariable("ORBYTIDE_DSH_RUNTIME");
        }
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(dataRoot, "dsh");
        }

        if (!Directory.Exists(root))
        {
            return new Runtime
            {
                Reason = $"没有找到 dsh 运行时：{root}。"
                         + "把 node.exe 与 node_modules/@deepseek-ai/dsh 放到这里（或设置 ORBYTIDE_DSH_RUNTIME）。"
            };
        }

        var node = new[] { Path.Combine(root!, "node.exe"), Path.Combine(root!, "node", "node.exe") }
            .FirstOrDefault(File.Exists);
        if (node is null)
        {
            return new Runtime { Root = root!, Reason = $"运行时目录里没有 node.exe：{root}" };
        }

        var entry = new[]
        {
            Path.Combine(root!, "runtime", "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js"),
            Path.Combine(root!, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js")
        }.FirstOrDefault(File.Exists);
        if (entry is null)
        {
            return new Runtime
            {
                Root = root!,
                NodePath = node,
                Reason = $"运行时目录里没有 @deepseek-ai/dsh/lib/bin.js：{root}"
            };
        }

        var patch = new[] { Path.Combine(root!, "routes.patch.yml"), Path.Combine(root!, "ollama.patch.yml") }
            .FirstOrDefault(File.Exists) ?? string.Empty;

        return new Runtime
        {
            Available = true,
            Root = root!,
            NodePath = node,
            EntryPath = entry,
            HomePath = Path.Combine(root!, "home"),
            PatchPath = patch
        };
    }

    /// <summary>
    /// node 的版本，用来在设置页回答「为什么它不跑」。按 node.exe 的路径与时间戳缓存：
    /// 这个值只在有人替换 node.exe 时才会变，而 settings.state 会被多条路径反复触发，
    /// 每次都起一个进程只为读一行版本号是浪费。
    /// </summary>
    private static readonly Dictionary<string, (DateTime Stamp, string Version)> versionCache = new(StringComparer.OrdinalIgnoreCase);

    public string NodeVersion(Runtime runtime)
    {
        if (!runtime.Available) return string.Empty;
        try
        {
            var stamp = File.GetLastWriteTimeUtc(runtime.NodePath);
            if (versionCache.TryGetValue(runtime.NodePath, out var cached) && cached.Stamp == stamp)
            {
                return cached.Version;
            }

            using var probe = new Process
            {
                StartInfo = new ProcessStartInfo(runtime.NodePath, "-v")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            probe.Start();
            var text = probe.StandardOutput.ReadToEnd().Trim();
            probe.WaitForExit(4000);
            versionCache[runtime.NodePath] = (stamp, text);
            return text;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading the dsh node version failed: {exception.Message}");
            return string.Empty;
        }
    }

    /// <summary>
    /// 每个对话一个 dsh 会话 id：<c>--session-id</c> 是 dsh 继续同一段对话的唯一方式，
    /// 而会话文件是按对话目录隔离的，所以它跟着 chat.json 一起被移动、删除、回收。
    /// </summary>
    public static string ReadSessionId(string? conversationDir)
    {
        if (string.IsNullOrWhiteSpace(conversationDir)) return string.Empty;
        try
        {
            var path = Path.Combine(conversationDir!, "dsh-session.txt");
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Reading the dsh session id failed: {exception.Message}");
            return string.Empty;
        }
    }

    public static void WriteSessionId(string? conversationDir, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(conversationDir) || string.IsNullOrWhiteSpace(sessionId)) return;
        try
        {
            Directory.CreateDirectory(conversationDir!);
            File.WriteAllText(Path.Combine(conversationDir!, "dsh-session.txt"), sessionId.Trim());
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Writing the dsh session id failed: {exception.Message}");
        }
    }

    /// <summary>诊断用：把一次运行的命令行写进日志，出问题时不用猜参数。</summary>
    private static string Describe(Runtime runtime, string[] arguments)
    {
        var builder = new StringBuilder();
        builder.Append(runtime.NodePath);
        foreach (var argument in arguments)
        {
            builder.Append(' ').Append(argument.Contains(' ') ? $"\"{argument}\"" : argument);
        }
        return builder.ToString();
    }

    /// <summary>
    /// 跑一次任务。事件按到达顺序回调；取消时杀整棵进程树，而不是等它自己退出——
    /// dsh 会托管工具子进程，留在后台就是僵尸。
    /// </summary>
    public async Task<RunResult> RunAsync(
        Runtime runtime,
        string workingDirectory,
        string task,
        string sessionId,
        string permissionMode,
        Action<DshEvent> onEvent,
        CancellationToken cancellationToken)
    {
        var result = new RunResult { SessionId = sessionId };
        if (!runtime.Available)
        {
            result.Error = runtime.Reason;
            return result;
        }

        lock (gate)
        {
            if (Interlocked.Exchange(ref running, 1) == 1)
            {
                result.Error = "上一次 dsh 任务还没结束。";
                return result;
            }
        }

        var arguments = new List<string>
        {
            runtime.EntryPath,
            "--profile", "headless"
        };
        // --patch 是**外层** dsh 的选项，必须排在传给 headless 的参数之前。放到 --json 后面
        // 会被当成 headless 自己的选项，换来一句 unknown option '--patch'（实测过）。
        if (!string.IsNullOrWhiteSpace(runtime.PatchPath))
        {
            arguments.Add("--patch");
            arguments.Add(runtime.PatchPath);
        }

        arguments.Add("--json");
        if (!string.IsNullOrWhiteSpace(permissionMode))
        {
            arguments.Add("--permission-mode");
            arguments.Add(permissionMode);
        }
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            arguments.Add("--session-id");
            arguments.Add(sessionId);
        }
        arguments.Add("-");   // 任务走 stdin：命令行长度有上限，长提示词会被截断

        var clock = Stopwatch.StartNew();
        using var job = ChildProcesses.Create();
        try
        {
            Directory.CreateDirectory(runtime.HomePath);
            Directory.CreateDirectory(workingDirectory);

            var startInfo = new ProcessStartInfo(runtime.NodePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
            // DSH_HOME 决定 profile、sessions、patch 落在哪里：放在运行时目录里，
            // 这样卸载就是删一个文件夹。
            startInfo.Environment["DSH_HOME"] = runtime.HomePath;
            // 同 AnythingEngine.ApplyCommonEnvironment：Node 子进程不得继承宿主的代理与
            // NODE_OPTIONS 之类工具链变量——它们会改写子进程的网络行为，出错时的现场
            // 却只留在子进程里，宿主根本不知道。
            foreach (var name in new[] { "NODE_OPTIONS", "NODE_EXTRA_CA_CERTS", "NODE_ENV_EXTRA", "ELECTRON_RUN_AS_NODE", "HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy", "ALL_PROXY", "all_proxy" })
            {
                startInfo.Environment.Remove(name);
            }

            PrototypeLog.Write($"dsh run: {Describe(runtime, arguments.ToArray())}");
            var child = new Process { StartInfo = startInfo };
            var stderr = new StringBuilder();
            child.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is null) return;
                lock (stderr)
                {
                    if (stderr.Length < 16_000) stderr.AppendLine(args.Data);
                }
            };

            if (!child.Start())
            {
                result.Error = "dsh 子进程没有启动。";
                return result;
            }

            process = child;
            job.Assign(child);
            child.BeginErrorReadLine();

            _ = Task.Run(async () =>
            {
                try
                {
                    await child.StandardInput.WriteAsync(task);
                    await child.StandardInput.FlushAsync();
                    child.StandardInput.Close();
                }
                catch (Exception exception)
                {
                    PrototypeLog.Write($"Writing the dsh task failed: {exception.Message}");
                }
            });

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            while (true)
            {
                string? line;
                try
                {
                    line = await child.StandardOutput.ReadLineAsync(linked.Token);
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = cancellationToken.IsCancellationRequested;
                    if (!result.Cancelled) result.Error = "dsh 运行超时（20 分钟）。";
                    break;
                }

                if (line is null) break;
                if (line.Length == 0) continue;

                DshEvent mapped;
                try
                {
                    mapped = DshEventMapper.Parse(line);
                }
                catch (Exception exception)
                {
                    PrototypeLog.Write($"Unparsable dsh event: {exception.Message}: {line[..Math.Min(200, line.Length)]}");
                    continue;
                }

                switch (mapped.Kind)
                {
                    case DshEventKind.Session:
                        result.SessionId = mapped.SessionId;
                        WriteSessionId(workingDirectory, mapped.SessionId);
                        break;
                    case DshEventKind.Status:
                        result.InputTokens += mapped.InputTokens;
                        result.OutputTokens += mapped.OutputTokens;
                        result.CachedTokens += mapped.CachedTokens;
                        break;
                    case DshEventKind.ToolCall:
                        result.ToolCalls++;
                        break;
                    case DshEventKind.Final:
                        if (!string.IsNullOrEmpty(mapped.SessionId)) result.SessionId = mapped.SessionId;
                        if (!string.IsNullOrEmpty(mapped.Text)) result.Text = mapped.Text;
                        result.Reason = mapped.Reason;
                        if (mapped.Error.Length > 0) result.Error = mapped.Error;
                        break;
                    case DshEventKind.Error:
                        result.Error = mapped.Text;
                        break;
                }

                onEvent(mapped);
                if (mapped.Kind == DshEventKind.Final) break;
            }

            if (!child.HasExited)
            {
                // final 之后进程还会退出，但界面不该等它：给 3 秒，然后收掉整棵树。
                if (!child.WaitForExit(3000))
                {
                    job.Dispose();
                }
            }

            try { result.Error = result.Error.Length > 0 ? result.Error : (child.ExitCode == 0 ? string.Empty : $"dsh 退出码 {child.ExitCode}"); }
            catch (InvalidOperationException) { /* 已被 job 收掉，没有退出码可读 */ }

            if (result.Error.Length == 0 && result.Text.Length == 0)
            {
                lock (stderr)
                {
                    var tail = stderr.ToString().Trim();
                    if (tail.Length > 0) result.Error = tail.Length > 600 ? tail[^600..] : tail;
                }
            }

            if (result.Reason.Contains("\"kind\":\"error\"", StringComparison.OrdinalIgnoreCase) && result.Error.Length == 0)
            {
                result.Error = "dsh 报告这一轮失败。";
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"dsh run failed: {exception}");
            result.Error = exception.Message;
        }
        finally
        {
            clock.Stop();
            result.DurationMs = clock.ElapsedMilliseconds;
            process = null;
            Interlocked.Exchange(ref running, 0);
            job.Dispose();
        }

        return result;
    }

    /// <summary>停止当前运行：整个 job 一起收，工具子进程不会留下。</summary>
    public void Cancel()
    {
        Process? child;
        lock (gate)
        {
            child = process;
            process = null;
        }

        try
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                PrototypeLog.Write("dsh run cancelled");
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Cancelling the dsh run failed: {exception.Message}");
        }
    }
}
