using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// 一轮对话里真正发生过什么。
///
/// 这一层存在的理由很具体：界面上能看到的只有"用户说了什么、助手回了什么"，
/// 而系统提示词、检索进来的片段、每一次工具调用与它的输出，都只存在于这次进程的内存里。
/// 一旦重启，出问题时就没有任何可以对照的东西。
///
/// 从 25 阶段起，落盘的底层换成了 <c>session.v4.jsonl</c>——语义逐条移植自 DeepSeek Harness
/// 的会话日志（见 <c>Session/</c> 与 <c>SessionLog</c>）。<see cref="TrajectoryTurn"/> 与
/// <see cref="TrajectoryStep"/> 不再是被持久化的形状，而是**从事件日志推导出来的视图**：
/// 页面读到的仍然是同一份结构，磁盘上留下的却是可重放的事件序列。
/// </summary>
internal sealed class TrajectoryStep
{
    /// <summary>system | user | context | assistant | tool</summary>
    public string Kind { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Args { get; set; }
    public bool Ok { get; set; } = true;
    public int? Tokens { get; set; }
    public long Ms { get; set; }
    /// <summary>1-based model round this step belongs to; 0 for input that preceded any round.</summary>
    public int Round { get; set; }
    /// <summary>
    /// 这一步相对**本轮开始**的毫秒偏移。时间轴靠它把步骤摆在真实位置上：
    /// 没有偏移，几个 0 ms 的步骤只会挤在最左边，看起来像"什么都没花时间"。
    /// 它来自事件时间戳，不是按步数平均出来的。
    /// </summary>
    public long AtMs { get; set; }
    /// <summary>True for the assistant text that ended the turn.</summary>
    public bool Final { get; set; }

    /// <summary>
    /// 首字延迟（毫秒）：从这一轮请求发出到第一个 token 落地。
    /// 来自 <c>assistant/message.stream</c> 里第一条 token 的时间，不是估算。
    /// </summary>
    public long? TtftMs { get; set; }

    /// <summary>模型真实吐出的增量个数——它回答"这一轮是流畅还是卡顿"。</summary>
    public int DeltaCount { get; set; }

    /// <summary>
    /// 压缩后的计时流（不落进轨迹视图；它进的是 <c>assistant/message.stream</c>）。
    /// </summary>
    [JsonIgnore]
    public List<StreamRecord>? Stream { get; set; }
}

internal sealed class TrajectoryTurn
{
    public string RequestId { get; set; } = string.Empty;
    public string At { get; set; } = string.Empty;
    public string Mode { get; set; } = "chat";
    public string Model { get; set; } = string.Empty;
    public string Connection { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;
    /// <summary>
    /// 必须有 setter：只读集合不符合"视图可重建"的前提——任何反序列化或投影路径
    /// 漏填时，统计有轮次、正文却是空的，是这条链路上最难查的错。
    /// </summary>
    public List<TrajectoryStep> Steps { get; set; } = new();
    public long DurationMs { get; set; }
    public int Rounds { get; set; }
    public int ToolCalls { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int CachedTokens { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }

    [JsonIgnore]
    public DateTime StartedAt { get; set; } = DateTime.Now;

    /// <summary>A derived flag: it belongs in code, not in the log.</summary>
    [JsonIgnore]
    public bool IsEmpty => Steps.Count == 0;
}

internal sealed class TrajectoryDocument
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public List<TrajectoryTurn> Turns { get; set; } = new();
}

/// <summary>
/// 把一轮的步骤攒起来，并给每一步一个可读的标签。正文全部截断：轨迹是用来对照的，
/// 不是第二份聊天记录；几十万字符的系统提示词与工具输出放进日志只会让页面卡住。
///
/// 同时它也是**攒流器**：聊天每吐一个增量就推一次（带真实时间戳），一轮结束时把压缩流
/// 挂到最后那条助手步骤上。这样"轨迹"与"聊天"共用同一份时间事实，而不是两套各自估算。
/// </summary>
internal sealed class TrajectoryBuilder
{
    private const int MaxSystemChars = 8_000;
    private const int MaxContextChars = 4_000;
    private const int MaxToolChars = 4_000;
    private const int MaxAssistantChars = 20_000;

    private readonly TrajectoryTurn turn = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly long startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly Dictionary<int, AssistantStreamAccumulator> streams = new();
    private readonly HashSet<int> consumed = new();

    public static TrajectoryBuilder Begin(string requestId, string mode, string model, string connection, string user)
    {
        var builder = new TrajectoryBuilder();
        builder.turn.RequestId = requestId;
        builder.turn.Mode = string.IsNullOrWhiteSpace(mode) ? "chat" : mode;
        builder.turn.Model = model;
        builder.turn.Connection = connection;
        builder.turn.User = Truncate(user, MaxContextChars);
        builder.turn.At = DateTime.Now.ToString("HH:mm:ss");
        builder.turn.StartedAt = DateTime.Now;
        return builder;
    }

    public string Mode => turn.Mode;

    public long StartedAtMs => startedAtMs;

    public void System(string text)
        => Add(new TrajectoryStep
        {
            Kind = "system",
            Label = "系统提示词",
            Text = Truncate(text, MaxSystemChars)
        });

    public void User(string text)
        => Add(new TrajectoryStep
        {
            Kind = "user",
            Label = "用户",
            Text = Truncate(text, MaxContextChars)
        });

    public void Context(string label, string text)
        => Add(new TrajectoryStep
        {
            Kind = "context",
            Label = label,
            Text = Truncate(text, MaxContextChars)
        });

    /// <summary>模型吐出的正文增量：带上此刻的时间推进压缩流。</summary>
    public void Delta(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Stream(turn.Rounds).Push(Now(), new JsonObject
        {
            ["type"] = "text-delta",
            ["index"] = 0,
            ["text"] = text
        });
    }

    /// <summary>推理增量。它与正文分开记录，因为"模型想了多久"和"写了多久"是两件事。</summary>
    public void ThinkingDelta(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Stream(turn.Rounds).Push(Now(), new JsonObject
        {
            ["type"] = "reasoning-delta",
            ["index"] = 0,
            ["text"] = text
        });
    }

    public void Assistant(string text, int round, bool final)
    {
        var step = new TrajectoryStep
        {
            Kind = "assistant",
            Label = "助手",
            Text = Truncate(text, MaxAssistantChars),
            Round = round,
            Final = final
        };

        if (streams.TryGetValue(round, out var accumulator) && consumed.Add(round))
        {
            var records = accumulator.Snapshot();
            if (records.Count > 0)
            {
                step.Stream = records;
                step.DeltaCount = CountVisibleDeltas(records);
                if (AssistantStream.FirstTokenTime(records) is { } first)
                {
                    step.TtftMs = Math.Max(0, first - startedAtMs);
                    step.AtMs = step.TtftMs.Value;
                }
                // 生成跨度：首 token 到末 token 的真实间隔。时间轴用它画"模型"那一段。
                step.Ms = AssistantStream.SpanMs(records);
            }
        }

        Add(step);
    }

    public void Tool(string name, string args, bool ok, string output, long ms)
    {
        turn.ToolCalls++;
        Add(new TrajectoryStep
        {
            Kind = "tool",
            Label = name,
            Name = name,
            Args = Truncate(args, MaxContextChars),
            Ok = ok,
            Text = Truncate(output, MaxToolChars),
            Ms = ms,
            Round = Math.Max(turn.Rounds, 1)
        });
    }

    public void BeginRound(int round)
    {
        if (round > turn.Rounds) turn.Rounds = round;
    }

    /// <summary>Marks the last assistant step of the turn as the one the user actually reads.</summary>
    public void MarkFinal()
    {
        for (var index = turn.Steps.Count - 1; index >= 0; index--)
        {
            if (turn.Steps[index].Kind != "assistant") continue;
            turn.Steps[index].Final = true;
            return;
        }
    }

    public void Finish(int inputTokens, int outputTokens, int cachedTokens, long durationMs)
    {
        turn.InputTokens = inputTokens;
        turn.OutputTokens = outputTokens;
        turn.CachedTokens = cachedTokens;
        turn.DurationMs = durationMs > 0 ? durationMs : clock.ElapsedMilliseconds;
    }

    /// <summary>A cancelled turn is still a turn: say so instead of writing a normal ending.</summary>
    public void Cancel() => turn.Cancelled = true;

    public void Fail(string message) => turn.Error = Truncate(message, 400);

    /// <summary>
    /// Only records a step when there is something to read. An empty context row tells the
    /// reader nothing and looks like a defect.
    /// </summary>
    private void Add(TrajectoryStep step)
    {
        var empty = string.IsNullOrWhiteSpace(step.Text) && string.IsNullOrWhiteSpace(step.Args);
        if (empty) return;
        // 每一步落在这一轮的第几毫秒：系统提示、检索、工具输出各有自己的时刻。
        if (step.AtMs == 0) step.AtMs = Math.Max(0, Now() - startedAtMs);
        turn.Steps.Add(step);
    }

    private AssistantStreamAccumulator Stream(int round)
    {
        if (!streams.TryGetValue(round, out var accumulator))
        {
            accumulator = new AssistantStreamAccumulator();
            streams[round] = accumulator;
        }
        return accumulator;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static int CountVisibleDeltas(IReadOnlyList<StreamRecord> records)
        => AssistantStream.Expand(records).Count(item =>
            item.Chunk["type"]?.GetValue<string>() is "text-delta" or "reasoning-delta");

    public TrajectoryTurn Build()
    {
        if (turn.DurationMs == 0) turn.DurationMs = clock.ElapsedMilliseconds;
        return turn;
    }

    internal static string Truncate(string? text, int limit)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (text.Length <= limit) return text;
        var cut = limit > 80 ? limit - 40 : limit;
        return text[..cut] + $"\n…（已截断，原 {text.Length} 字符）";
    }
}

/// <summary>
/// <c>sessions/&lt;folder&gt;/session.v4.jsonl</c>：一轮追加一批事件，读的时候再推导成
/// <see cref="TrajectoryDocument"/>。
///
/// 与上一版的区别不是"换了文件名"，而是**没有读-改-写**：追加是唯一写操作，
/// 所以不存在"第二轮落盘把第一轮步骤写成空数组"那种丢了还看不出来的错。
/// 幂等靠读侧去重（同一 requestId 保留最后一次），上限与隔离也在读侧生效。
/// 轨迹是证据，不是正文——它坏掉不能让对话失败。
/// </summary>
internal sealed class TrajectoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private const int MaxTurns = 60;
    private readonly SessionStore sessions;
    private readonly object gate = new();

    public TrajectoryStore(SessionStore sessions) => this.sessions = sessions;

    public void Record(string conversationId, string title, TrajectoryTurn turn)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || turn is null || turn.IsEmpty)
        {
            PrototypeLog.Write($"Trajectory record skipped: conv={conversationId} empty={turn?.IsEmpty} req={turn?.RequestId}");
            return;
        }
        PrototypeLog.Write($"Trajectory record: req={turn.RequestId} rounds={turn.Rounds} "
            + $"steps=[{string.Join(",", turn.Steps.Select(step => step.Kind + '@' + step.Round))}]");
        lock (gate)
        {
            try
            {
                var folder = sessions.Ensure(conversationId, title);
                var path = LogPath(folder);
                var log = File.Exists(path)
                    ? SessionLog.Open(path)
                    : SessionLog.Create(folder, new SessionHeader
                    {
                        Id = conversationId,
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Cwd = folder
                    });

                var inputs = Project(log, title, turn);
                if (inputs.Count > 0) log.Append(inputs.ToArray());
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Writing the session log failed: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// 读回一份可渲染的轨迹。日志不存在但还留着旧的 <c>trace.json</c> 时，直接读旧格式：
    /// 升级不该让用户已经留下的证据消失。
    /// </summary>
    public TrajectoryDocument? Read(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        lock (gate)
        {
            try
            {
                var folder = sessions.Ensure(conversationId, string.Empty);
                var path = LogPath(folder);
                if (!File.Exists(path))
                {
                    return ReadLegacy(folder);
                }

                var log = SessionLog.Open(path);
                if (log.TruncatedBytes > 0)
                {
                    PrototypeLog.Write(
                        $"Session log {path} had a truncated tail: dropped {log.TruncatedBytes} bytes, {log.RepairedLines} line(s)");
                }
                return ProjectBack(conversationId, log);
            }
            catch (SessionLogRefusedException refusal)
            {
                PrototypeLog.Write($"Session log refused: {refusal.Message}");
                return null;
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Reading the session log failed: {exception.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// 聊天区要画的那串记录：从日志推导，不从 <c>chat.json</c> 抄。日志不存在时退回旧格式，
    /// 让升级前的对话也能正常显示。
    /// </summary>
    public List<ChatEntry> Transcript(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return new List<ChatEntry>();
        lock (gate)
        {
            try
            {
                var folder = sessions.Ensure(conversationId, string.Empty);
                var path = LogPath(folder);
                if (File.Exists(path)) return SessionChat.Transcript(SessionLog.Open(path));
                var legacy = ReadLegacy(folder);
                return legacy is null ? new List<ChatEntry>() : FromLegacy(legacy);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Reading the chat transcript failed: {exception.Message}");
                return new List<ChatEntry>();
            }
        }
    }

    public void Clear(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        lock (gate)
        {
            try
            {
                var folder = sessions.Ensure(conversationId, string.Empty);
                foreach (var name in new[] { SessionFormat.LogFilename(SessionFormat.CurrentVersion), "trace.json" })
                {
                    var path = Path.Combine(folder, name);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Clearing the trajectory failed: {exception.Message}");
            }
        }
    }

    /// <summary>旧 <c>trace.json</c> 的轮次表 → 同样的聊天条目（顺序与角色保持一致）。</summary>
    private static List<ChatEntry> FromLegacy(TrajectoryDocument document)
    {
        var entries = new List<ChatEntry>();
        var seq = 1L;
        foreach (var turn in document.Turns)
        {
            foreach (var step in turn.Steps)
            {
                if (step.Kind is not ("user" or "assistant" or "tool" or "context")) continue;
                entries.Add(new ChatEntry
                {
                    Seq = seq++,
                    Role = step.Kind,
                    Text = step.Text,
                    At = turn.At,
                    ToolName = step.Name,
                    Ok = step.Ok
                });
            }
        }
        return entries;
    }

    private static string LogPath(string folder)
        => Path.Combine(folder, SessionFormat.LogFilename(SessionFormat.CurrentVersion));

    /* ---------- 写入：一轮 → 一批事件 ---------- */

    private static List<SessionEventInput> Project(SessionLog log, string title, TrajectoryTurn turn)
    {
        var inputs = new List<SessionEventInput>();
        var turnNumber = log.Events.Count(item => item.Type == SessionEventTypes.TurnStart) + 1;
        var turnStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (!string.IsNullOrWhiteSpace(title))
        {
            inputs.Add(new SessionEventInput(SessionEventTypes.SessionTitle, new JsonObject
            {
                ["title"] = title.Trim()
            }));
        }

        inputs.Add(new SessionEventInput(SessionEventTypes.TurnStart, new JsonObject
        {
            ["turn"] = turnNumber,
            // 应用自有字段：上游的 turn/start 只有 {turn}，它靠轮次号关联；我们需要 requestId
            // 做幂等去重（同一请求被重复记录时读侧保留最后一次）。读侧忽略未知字段。
            ["requestId"] = turn.RequestId
        }));

        inputs.Add(new SessionEventInput(SessionEventTypes.RequestHeader, new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["config"] = new JsonObject
                {
                    ["provider"] = turn.Connection,
                    ["model"] = turn.Model
                }
            },
            ["reason"] = "initial"
        }));

        inputs.Add(new SessionEventInput(SessionEventTypes.RequestContext, new JsonObject
        {
            ["provider"] = turn.Connection,
            ["model"] = turn.Model
        }));

        var leading = turn.Steps.Where(step => step.Round <= 0).ToList();
        foreach (var step in leading) AppendStep(inputs, turnNumber, 0, step);

        for (var round = 1; round <= Math.Max(turn.Rounds, 1); round++)
        {
            var steps = turn.Steps.Where(step => step.Round == round).ToList();
            if (steps.Count == 0) continue;
            inputs.Add(new SessionEventInput(SessionEventTypes.StepStart, new JsonObject
            {
                ["turn"] = turnNumber,
                ["step"] = round
            }));
            foreach (var step in steps) AppendStep(inputs, turnNumber, round, step);
            inputs.Add(new SessionEventInput(SessionEventTypes.StepEnd, new JsonObject
            {
                ["turn"] = turnNumber,
                ["step"] = round
            }));
        }

        inputs.Add(new SessionEventInput(SessionEventTypes.TurnEnd, new JsonObject
        {
            ["turn"] = turnNumber,
            ["reason"] = EndReason(turn)
        }));

        // 上游把 usage 挂在产生输出的那条 assistant/message 上（输出与它的计量一起走，
        // 没有单独的 usage 记录）。我们的 token 是整轮合计，所以只能挂在最后一条助手消息上：
        // 这是"整轮"与"每步"之间的真实差异，写清楚比伪造每步分摊更诚实。
        AttachUsage(inputs, turn);
        return inputs;
    }

    private static void AttachUsage(List<SessionEventInput> inputs, TrajectoryTurn turn)
    {
        if (turn.InputTokens == 0 && turn.OutputTokens == 0 && turn.CachedTokens == 0) return;
        for (var index = inputs.Count - 1; index >= 0; index--)
        {
            if (inputs[index].Type != SessionEventTypes.AssistantMessage) continue;
            var usage = new JsonObject
            {
                ["inputTokens"] = turn.InputTokens,
                ["outputTokens"] = turn.OutputTokens
            };
            if (turn.CachedTokens > 0) usage["cacheReadTokens"] = turn.CachedTokens;
            inputs[index].Data["usage"] = usage;
            return;
        }
    }

    private static void AppendStep(List<SessionEventInput> inputs, int turnNumber, int round, TrajectoryStep step)
    {
        switch (step.Kind)
        {
            case "system":
                inputs.Add(Surface(SessionEventTypes.SystemMessage, new JsonObject
                {
                    ["turn"] = turnNumber,
                    ["step"] = round,
                    ["message"] = Message("system", step.Text, new JsonObject { ["kind"] = "system-prompt" })
                }));
                break;

            case "user":
                inputs.Add(Surface(SessionEventTypes.UserMessage,
                    new JsonObject
                    {
                        ["turn"] = turnNumber,
                        ["step"] = round,
                        ["message"] = Message("user", step.Text, new JsonObject { ["kind"] = "human" })
                    }));
                break;

            case "context":
                // 检索片段 / 附件摘录：模型看得见，但不是用户说的话。上游用 user/message 的
                // source 区分这两种来源，这里同样带 form:"notice"，并附上人类可读的标签。
                inputs.Add(Surface(SessionEventTypes.UserMessage, new JsonObject
                {
                    ["turn"] = turnNumber,
                    ["step"] = round,
                    ["label"] = step.Label,
                    ["message"] = Message("user", step.Text, new JsonObject
                    {
                        ["kind"] = "context",
                        ["form"] = "notice",
                        ["label"] = step.Label
                    })
                }));
                break;

            case "assistant":
            {
                var data = new JsonObject
                {
                    ["turn"] = turnNumber,
                    ["step"] = round,
                    ["message"] = Message("assistant", step.Text, new JsonObject { ["kind"] = "model" })
                };
                var stream = step.Stream;
                data["stream"] = stream is { Count: > 0 }
                    ? StreamRecord.ListToJson(stream)
                    : new JsonArray();
                inputs.Add(Surface(SessionEventTypes.AssistantMessage, data));
                break;
            }

            case "tool":
            {
                // 轨迹视图里工具步只有名字与结果，配对靠 callId：这里按位置生成一个稳定的 id。
                var callId = $"call-{turnNumber}-{inputs.Count}";
                inputs.Add(new SessionEventInput(SessionEventTypes.ToolCall, new JsonObject
                {
                    ["turn"] = turnNumber,
                    ["step"] = round,
                    ["callId"] = callId,
                    ["name"] = step.Name ?? step.Label,
                    ["arguments"] = step.Args ?? "{}"
                }));
                var message = Message("tool", step.Text, new JsonObject
                {
                    ["kind"] = "tool",
                    ["callId"] = callId
                });
                message["toolCallId"] = callId;
                if (!step.Ok) message["isError"] = true;
                var data = new JsonObject
                {
                    ["turn"] = turnNumber,
                    ["step"] = round,
                    ["message"] = message
                };
                if (!step.Ok)
                {
                    data["error"] = new JsonObject
                    {
                        ["name"] = "ToolError",
                        ["code"] = "TOOL_FAILED"
                    };
                }
                inputs.Add(Surface(SessionEventTypes.ToolResult, data));
                break;
            }
        }
    }

    private static JsonObject EndReason(TrajectoryTurn turn)
    {
        if (turn.Cancelled)
        {
            return new JsonObject { ["kind"] = "aborted", ["reason"] = new JsonObject { ["kind"] = "user" } };
        }
        if (!string.IsNullOrEmpty(turn.Error))
        {
            return new JsonObject
            {
                ["kind"] = "error",
                ["error"] = new JsonObject { ["message"] = turn.Error, ["code"] = "UNKNOWN" }
            };
        }
        return new JsonObject { ["kind"] = "completed" };
    }

    private static SessionEventInput Surface(string type, JsonObject data, IReadOnlyList<long>? sources = null)
        => new(type, data, SessionSurfaceOp.Append, sources);

    private static JsonObject Message(string role, string text, JsonObject source)
    {
        var content = new JsonArray();
        if (!string.IsNullOrEmpty(text))
        {
            content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }
        return new JsonObject
        {
            ["id"] = "msg-" + Guid.NewGuid().ToString("N")[..12],
            ["role"] = role,
            ["content"] = content,
            ["source"] = source
        };
    }

    /* ---------- 读回：事件 → 一轮一轮的视图 ---------- */

    private static TrajectoryDocument ProjectBack(string conversationId, SessionLog log)
    {
        var document = new TrajectoryDocument { Id = conversationId };
        var turns = new List<TrajectoryTurn>();
        TrajectoryTurn? current = null;
        long turnStartTime = 0;
        var toolCalls = new Dictionary<string, (string Name, string Args, long Time, int Round)>();

        foreach (var item in log.Events)
        {
            switch (item.Type)
            {
                case SessionEventTypes.SessionTitle:
                    document.Title = item.Data["title"]?.GetValue<string>() ?? document.Title;
                    break;

                case SessionEventTypes.TurnStart:
                    current = new TrajectoryTurn
                    {
                        RequestId = item.Data["requestId"]?.GetValue<string>() ?? string.Empty,
                        At = DateTimeOffset.FromUnixTimeMilliseconds(item.Time).ToLocalTime().ToString("HH:mm:ss"),
                        StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(item.Time).ToLocalTime().DateTime
                    };
                    turnStartTime = item.Time;
                    toolCalls.Clear();
                    break;

                case SessionEventTypes.RequestHeader:
                {
                    if (current is null) break;
                    if (item.Data["header"]?["config"] is JsonObject config)
                    {
                        current.Model = config["model"]?.GetValue<string>() ?? current.Model;
                        current.Connection = config["provider"]?.GetValue<string>() ?? current.Connection;
                    }
                    break;
                }

                case SessionEventTypes.SystemMessage:
                case SessionEventTypes.UserMessage:
                case SessionEventTypes.AssistantMessage:
                case SessionEventTypes.DeveloperMessage:
                {
                    if (current is null) break;
                    var message = item.Data["message"] as JsonObject;
                    var text = TextOf(message);
                    var role = message?["role"]?.GetValue<string>() ?? "user";
                    var source = message?["source"] as JsonObject;
                    var kind = source?["kind"]?.GetValue<string>() ?? string.Empty;
                    var round = item.Data["step"] is { } stepNode ? stepNode.GetValue<int>() : 0;

                    if (item.Type == SessionEventTypes.AssistantMessage)
                    {
                        var step = new TrajectoryStep
                        {
                            Kind = "assistant",
                            Label = "助手",
                            Text = text,
                            Round = round,
                            AtMs = Math.Max(0, item.Time - turnStartTime)
                        };
                        if (item.Data["stream"] is JsonArray streamArray)
                        {
                            var records = StreamRecord.ListFromJson(streamArray);
                            if (records.Count > 0)
                            {
                                step.Stream = records;
                                step.DeltaCount = AssistantStream.Expand(records).Count(chunk =>
                                    chunk.Chunk["type"]?.GetValue<string>() is "text-delta" or "reasoning-delta");
                                if (AssistantStream.FirstTokenTime(records) is { } first)
                                {
                                    step.TtftMs = Math.Max(0, first - turnStartTime);
                                    // 模型段从第一个 token 起算：等模型的那 8 秒属于"模型"，不属于装配。
                                    step.AtMs = step.TtftMs.Value;
                                }
                                step.Ms = AssistantStream.SpanMs(records);
                            }
                        }
                        current.Steps.Add(step);
                        if (item.Data["usage"] is JsonObject usage)
                        {
                            current.InputTokens += usage["inputTokens"]?.GetValue<int>() ?? 0;
                            current.OutputTokens += usage["outputTokens"]?.GetValue<int>() ?? 0;
                            current.CachedTokens += usage["cacheReadTokens"]?.GetValue<int>() ?? 0;
                        }
                    }
                    else if (item.Type == SessionEventTypes.SystemMessage)
                    {
                        current.Steps.Add(new TrajectoryStep
                        {
                            Kind = "system",
                            Label = "系统提示词",
                            Text = text,
                            Round = round,
                            AtMs = Math.Max(0, item.Time - turnStartTime)
                        });
                    }
                    else if (kind == "context")
                    {
                        current.Steps.Add(new TrajectoryStep
                        {
                            Kind = "context",
                            Label = item.Data["label"]?.GetValue<string>() ?? "上下文",
                            Text = text,
                            Round = round,
                            AtMs = Math.Max(0, item.Time - turnStartTime)
                        });
                    }
                    else
                    {
                        current.Steps.Add(new TrajectoryStep
                        {
                            Kind = "user",
                            Label = "用户",
                            Text = text,
                            Round = round,
                            AtMs = Math.Max(0, item.Time - turnStartTime)
                        });
                        if (current.User.Length == 0) current.User = text;
                    }
                    break;
                }

                case SessionEventTypes.ToolCall:
                {
                    if (current is null) break;
                    var callId = item.Data["callId"]?.GetValue<string>() ?? string.Empty;
                    toolCalls[callId] = (
                        item.Data["name"]?.GetValue<string>() ?? "tool",
                        item.Data["arguments"]?.GetValue<string>() ?? "{}",
                        item.Time,
                        item.Data["step"] is { } step ? step.GetValue<int>() : 0);
                    break;
                }

                case SessionEventTypes.ToolResult:
                {
                    if (current is null) break;
                    var message = item.Data["message"] as JsonObject;
                    var callId = message?["toolCallId"]?.GetValue<string>() ?? string.Empty;
                    toolCalls.TryGetValue(callId, out var call);
                    current.ToolCalls++;
                    current.Steps.Add(new TrajectoryStep
                    {
                        Kind = "tool",
                        Label = call.Name ?? "tool",
                        Name = call.Name ?? "tool",
                        Args = call.Args,
                        Ok = message?["isError"] is not JsonValue flag || !flag.TryGetValue<bool>(out var bad) || !bad,
                        Text = TextOf(message),
                        Ms = call.Time > 0 ? Math.Max(0, item.Time - call.Time) : 0,
                        // 工具有两个时刻：发起与返回。时间轴上它占的是"发起那一刻"起的一段。
                        AtMs = call.Time > turnStartTime
                            ? Math.Max(0, call.Time - turnStartTime)
                            : Math.Max(0, item.Time - turnStartTime),
                        Round = call.Round
                    });
                    break;
                }

                case SessionEventTypes.StepStart:
                {
                    if (current is null) break;
                    var step = item.Data["step"] is { } node ? node.GetValue<int>() : 0;
                    if (step > current.Rounds) current.Rounds = step;
                    break;
                }

                case SessionEventTypes.TurnEnd:
                {
                    if (current is null) break;
                    var reason = item.Data["reason"] as JsonObject;
                    var kind = reason?["kind"]?.GetValue<string>() ?? "completed";
                    current.Cancelled = kind == "aborted";
                    if (kind == "error")
                    {
                        current.Error = reason?["error"]?["message"]?.GetValue<string>() ?? "请求失败";
                    }
                    current.DurationMs = Math.Max(0, item.Time - turnStartTime);
                    MarkFinal(current);
                    turns.Add(current);
                    current = null;
                    break;
                }
            }
        }

        // 一个已经打开、还没写 turn/end 的轮次（进程被杀）也要能读：它是崩溃证据本身。
        if (current is not null && current.Steps.Count > 0)
        {
            current.Error ??= "这一轮没有写完（进程中断）";
            MarkFinal(current);
            turns.Add(current);
        }

        // 幂等：同一 requestId 只保留最后一次（重复记录不会让页面出现两轮同样的对话）。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var deduped = new List<TrajectoryTurn>(turns.Count);
        for (var index = turns.Count - 1; index >= 0; index--)
        {
            var key = turns[index].RequestId;
            if (!string.IsNullOrEmpty(key) && !seen.Add(key)) continue;
            deduped.Add(turns[index]);
        }
        deduped.Reverse();
        if (deduped.Count > MaxTurns) deduped.RemoveRange(0, deduped.Count - MaxTurns);

        document.Turns = deduped;
        document.UpdatedAt = log.Events.Count > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(log.Events[^1].Time).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : string.Empty;
        return document;
    }

    private static void MarkFinal(TrajectoryTurn turn)
    {
        for (var index = turn.Steps.Count - 1; index >= 0; index--)
        {
            if (turn.Steps[index].Kind != "assistant") continue;
            turn.Steps[index].Final = true;
            return;
        }
    }

    private static string TextOf(JsonObject? message)
    {
        if (message?["content"] is not JsonArray content) return string.Empty;
        var text = new StringBuilder();
        foreach (var block in content)
        {
            if (block is not JsonObject obj) continue;
            if (obj["type"]?.GetValue<string>() != "text") continue;
            var value = obj["text"]?.GetValue<string>();
            if (string.IsNullOrEmpty(value)) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(value);
        }
        return text.ToString();
    }

    /* ---------- 旧格式 ---------- */

    /// <summary>升级前留下的 <c>trace.json</c>：照原样读，不迁移、不删除（迁移写在新日志里，用户看不出差别）。</summary>
    private static TrajectoryDocument? ReadLegacy(string folder)
    {
        var path = Path.Combine(folder, "trace.json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<TrajectoryDocument>(File.ReadAllText(path), JsonOptions);
    }
}
