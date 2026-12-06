using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// 工单 09：一轮对话里真正发生过什么。
///
/// 这一层存在的理由很具体：界面上能看到的只有"用户说了什么、助手回了什么"，
/// 而系统提示词、检索进来的片段、每一次工具调用与它的输出，都只存在于这次进程的内存里。
/// 一旦重启，出问题时就没有任何可以对照的东西。所以每一轮结束都把步骤写进会话目录，
/// 轨迹页读的是磁盘上的事实，不是页面内存里的推测。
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
    /// <summary>True for the assistant text that ended the turn.</summary>
    public bool Final { get; set; }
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
    /// 必须有 setter：System.Text.Json 默认不会往只读集合里填元素，读回 trace.json 时
    /// Steps 会静默变成空列表——统计有轮次、正文却"还没有轨迹"，是这条链路上最难查的错。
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

    /// <summary>A derived flag: it belongs in code, not in trace.json.</summary>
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
/// 不是第二份聊天记录；几十万字符的系统提示词与工具输出放进 JSON 只会让页面卡住。
/// </summary>
internal sealed class TrajectoryBuilder
{
    private const int MaxSystemChars = 8_000;
    private const int MaxContextChars = 4_000;
    private const int MaxToolChars = 4_000;
    private const int MaxAssistantChars = 20_000;

    private readonly TrajectoryTurn turn = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();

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

    public void Assistant(string text, int round, bool final)
        => Add(new TrajectoryStep
        {
            Kind = "assistant",
            Label = "助手",
            Text = Truncate(text, MaxAssistantChars),
            Round = round,
            Final = final
        });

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
        turn.Steps.Add(step);
    }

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
/// <c>sessions/&lt;folder&gt;/trace.json</c>：按请求号去重、按时间追加，写不进去只记日志。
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
        if (string.IsNullOrWhiteSpace(conversationId) || turn is null || turn.IsEmpty) return;
        lock (gate)
        {
            try
            {
                var document = Read(conversationId) ?? new TrajectoryDocument { Id = conversationId };
                document.Title = string.IsNullOrWhiteSpace(title) ? document.Title : title.Trim();
                document.Turns.RemoveAll(existing => existing.RequestId == turn.RequestId);
                document.Turns.Add(turn);
                if (document.Turns.Count > MaxTurns)
                {
                    document.Turns.RemoveRange(0, document.Turns.Count - MaxTurns);
                }

                document.UpdatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
                var folder = sessions.Ensure(conversationId, document.Title);
                var path = Path.Combine(folder, "trace.json");
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(document, JsonOptions), new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Writing trace.json failed: {exception.Message}");
            }
        }
    }

    public TrajectoryDocument? Read(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        lock (gate)
        {
            try
            {
                var folder = sessions.Ensure(conversationId, string.Empty);
                var path = Path.Combine(folder, "trace.json");
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<TrajectoryDocument>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Reading trace.json failed: {exception.Message}");
                return null;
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
                var path = Path.Combine(folder, "trace.json");
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"Clearing trace.json failed: {exception.Message}");
            }
        }
    }
}
