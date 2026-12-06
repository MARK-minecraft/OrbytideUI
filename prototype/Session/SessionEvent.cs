using System.Text.Json;
using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>
/// 白盒复用自 DeepSeek Harness（MIT，见 <c>licenses/deepseek-harness-LICENSE.txt</c>）：
/// <c>packages/core/session/src/types.ts</c>（事件信封与 surface 意图）、
/// <c>packages/core/session/src/known-event-types.ts</c>（事件词汇表）。
///
/// 三条规则被原样保留，它们是这套日志能当证据的前提：
/// 1. <c>seq</c> 连号，且等于日志长度（唯一的连号契约）；
/// 2. <c>time</c> 是 Unix epoch 毫秒；
/// 3. 只有"产生模型消息"的事件才带 surface 元数据，边界事件带不了——附加规则由类型系统在
///    上游强制，这里在 <see cref="SessionLog.Append"/> 里用运行时校验强制。
/// </summary>
internal sealed class SessionEvent
{
    public string Type { get; init; } = string.Empty;
    public long Seq { get; init; }
    public long Time { get; init; }
    public JsonObject Data { get; init; } = new();

    /// <summary>
    /// 读侧可以不认识这类事件而安全跳过。缺席 = 必填：不认识就整份拒绝。
    /// 默认"必填"意味着忘记标记只会过度拒绝（不方便），而不是静默恢复一份被掏空的会话。
    /// </summary>
    public bool Ignorable { get; init; }

    /// <summary>这一事件如何进入 surface；只有产生消息的事件才有。</summary>
    public SessionSurfaceOp? SurfaceOp { get; init; }

    /// <summary>这条消息所依据的更早事件号（压缩替换时必须覆盖所有被遮蔽的节点）。</summary>
    public IReadOnlyList<long>? SourceEventSeqs { get; init; }

    public JsonObject ToJson()
    {
        var node = new JsonObject
        {
            ["type"] = Type,
            ["seq"] = Seq,
            ["time"] = Time,
            ["data"] = Data.DeepClone()
        };
        if (Ignorable) node["ignorable"] = true;
        if (SurfaceOp is { } op)
        {
            node["surfaceOp"] = op.ToJson();
        }
        if (SourceEventSeqs is { Count: > 0 } sources)
        {
            var array = new JsonArray();
            foreach (var seq in sources) array.Add(seq);
            node["sourceEventSeqs"] = array;
        }
        return node;
    }

    public static SessionEvent FromJson(JsonObject node)
    {
        var type = node["type"]?.GetValue<string>()
                   ?? throw new SessionFormatException("事件缺少 type");
        var seq = SessionHeader.ReadLong(node, "seq");
        var time = SessionHeader.ReadLong(node, "time");
        if (seq < 0) throw new SessionFormatException($"事件 {type} 的 seq 不能为负");
        var data = node["data"] as JsonObject
                   ?? throw new SessionFormatException($"事件 {type} 的 data 必须是对象");

        var op = SessionSurfaceOp.FromJson(node["surfaceOp"]);
        var ign = node["ignorable"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;

        List<long>? sources = null;
        if (node["sourceEventSeqs"] is JsonArray array)
        {
            sources = new List<long>(array.Count);
            foreach (var item in array)
            {
                if (item is null) throw new SessionFormatException($"事件 {type} 的 sourceEventSeqs 含空项");
                sources.Add(item.GetValue<long>());
            }
        }

        return new SessionEvent
        {
            Type = type,
            Seq = seq,
            Time = time,
            Data = data,
            Ignorable = ign,
            SurfaceOp = op,
            SourceEventSeqs = sources
        };
    }
}

/// <summary>
/// surface 位置：<c>append</c>（追加到尾部）或 <c>replace</c>（用自己替换某段已有节点）。
/// 上游把 replace 用于压缩：新摘要替换被它吸收的那几条消息，被遮蔽的节点必须全部列进
/// <see cref="SessionEvent.SourceEventSeqs"/>，否则历史会被无声截短。
/// </summary>
internal sealed class SessionSurfaceOp
{
    private SessionSurfaceOp(string kind, long startSeq, long endSeq)
    {
        Kind = kind;
        StartSeq = startSeq;
        EndSeq = endSeq;
    }

    public string Kind { get; }
    public long StartSeq { get; }
    public long EndSeq { get; }

    public static SessionSurfaceOp Append { get; } = new("append", -1, -1);

    public static SessionSurfaceOp Replace(long startSeq, long endSeq)
        => new("replace", startSeq, endSeq);

    public bool IsReplace => Kind == "replace";

    public JsonNode ToJson() => IsReplace
        ? new JsonObject { ["op"] = "replace", ["startSeq"] = StartSeq, ["endSeq"] = EndSeq }
        : JsonValue.Create("append")!;

    public static SessionSurfaceOp? FromJson(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (text == "append") return Append;
            throw new SessionFormatException($"未知的 surfaceOp: {text}");
        }
        if (node is JsonObject obj && obj["op"]?.GetValue<string>() == "replace")
        {
            return Replace(SessionHeader.ReadLong(obj, "startSeq"), SessionHeader.ReadLong(obj, "endSeq"));
        }
        throw new SessionFormatException("surfaceOp 既不是 append 也不是 replace 对象");
    }
}

/// <summary>一次 append 的候选事件：位置与时间由日志分配，调用方只给类型、数据与 surface 意图。</summary>
internal sealed class SessionEventInput
{
    public SessionEventInput(
        string type,
        JsonObject data,
        SessionSurfaceOp? surfaceOp = null,
        IReadOnlyList<long>? sourceEventSeqs = null,
        bool ignorable = false)
    {
        Type = type;
        Data = data;
        SurfaceOp = surfaceOp;
        SourceEventSeqs = sourceEventSeqs;
        Ignorable = ignorable;
    }

    public string Type { get; }
    public JsonObject Data { get; }
    public SessionSurfaceOp? SurfaceOp { get; }
    public IReadOnlyList<long>? SourceEventSeqs { get; }
    public bool Ignorable { get; }
}

/// <summary>
/// 本版本认识的事件词汇表。与上游 <c>KNOWN_SESSION_EVENT_TYPES</c> 同一份清单：
/// 这不是"我们能处理的子集"，而是"写日志时可以出现的全部类型"。
/// 读侧遇到清单外的事件，只有在它带 <c>ignorable</c> 时才允许跳过。
/// </summary>
internal static class SessionEventTypes
{
    public const string TurnStart = "turn/start";
    public const string TurnEnd = "turn/end";
    public const string StepStart = "step/start";
    public const string StepEnd = "step/end";
    public const string UserMessage = "user/message";
    public const string SystemMessage = "system/message";
    public const string DeveloperMessage = "developer/message";
    public const string AssistantMessage = "assistant/message";
    public const string AssistantAttempt = "assistant/attempt";
    public const string ToolCall = "tool/call";
    public const string ToolResult = "tool/result";
    public const string RequestHeader = "request/header";
    public const string RequestContext = "request/context";
    public const string SessionEndSeed = "session/end-seed";
    public const string SessionTitle = "session/title";
    public const string CompactionStart = "compaction/start";
    public const string CompactionSummary = "compaction/summary";
    public const string CompactionEnd = "compaction/end";

    /// <summary>产生模型可见消息、因而必须带 surface 意图的类型。</summary>
    public static readonly HashSet<string> SurfaceTypes = new(StringComparer.Ordinal)
    {
        SystemMessage, DeveloperMessage, UserMessage, AssistantMessage, ToolResult
    };

    /// <summary>上游 <c>KNOWN_SESSION_EVENT_TYPES</c> 全量清单（逐条照抄，顺序无关）。</summary>
    public static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "action-cards/decision",
        "agent-preset/selected",
        "agent/inbox/spliced",
        "approval/asked",
        "approval/decided",
        "approval/policy",
        "assistant/attempt",
        "assistant/message",
        "command/done",
        "command/run",
        "compaction/end",
        "compaction/prune",
        "compaction/start",
        "compaction/summary",
        "deliverables/presented",
        "developer/message",
        "feedback/message-delete",
        "feedback/message-put",
        "feedback/record",
        "goal/change",
        "hook/invoked",
        "hook/result",
        "image/offload",
        "job/registered",
        "job/settled",
        "llm/retry",
        "llm/retry-started",
        "model/selection",
        "permission/preset",
        "plan/mode",
        "request/context",
        "request/header",
        "sandbox/mode",
        "schedule/change",
        "session-log-deepseek/delivery-accepted",
        "session/end-seed",
        "session/title",
        "session/title-llm-request",
        "step/end",
        "step/start",
        "subagent/catalog",
        "subagent/descriptor",
        "subagent/model-selection-policy",
        "system/message",
        "team/member",
        "team/message/delivered",
        "team/message/queued",
        "team/mode",
        "team/task",
        "todo/write",
        "tool-workflow/agent-end",
        "tool-workflow/agent-start",
        "tool-workflow/run-end",
        "tool-workflow/run-start",
        "tool/call",
        "tool/ptc-dispatch",
        "tool/ptc-dispatch-start",
        "tool/result",
        "turn/end",
        "turn/start",
        "user/message",
        "web/deepseek-search-llm-request",
        "working-directory/change",
        "workspace-root/change",
        "workspace/changes"
    };

    /// <summary>
    /// 插件写的事件类型：<c>plugin:</c> 后接小写字母/数字/点/下划线/连字符，每段以字母或数字开头。
    /// 上游把插件事件排除在必知清单之外，靠 <c>ignorable</c> 决定能否跳过。
    /// </summary>
    public static bool IsPluginType(string type)
    {
        if (!type.StartsWith("plugin:", StringComparison.Ordinal)) return false;
        var segments = type["plugin:".Length..].Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || !char.IsLetterOrDigit(segment[0])) return false;
            foreach (var character in segment)
            {
                if (!char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character)
                    && character != '.' && character != '_' && character != '-')
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// 无损 JSON 校验：含 NaN/Infinity、或序列化不出来，就不能进日志。
    /// 上游在 append 处拒绝（而不是等到落盘时才发现），因为日志是唯一真源。
    /// </summary>
    public static bool IsLosslessJson(JsonNode node)
    {
        try
        {
            var text = node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            return text.Length >= 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
