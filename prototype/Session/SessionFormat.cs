using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>
/// 白盒复用自 DeepSeek Harness（MIT，见 <c>licenses/deepseek-harness-LICENSE.txt</c>）：
/// <c>packages/core/session/src/types.ts</c> 的 <c>SessionHeader</c> 与
/// <c>packages/session/session-format/src/{filename,json}.ts</c>。
///
/// 保留的是它的**存储契约**，不是把 TypeScript 贴进来（两边类型系统不同，只能逐语义移植）：
/// 头行固定带 <c>type:"session"</c>、版本号是真值、文件名按代际命名（v0 叫 session.jsonl，
/// 之后每个版本带 <c>.vN</c>）；可选字段"不存在"就真的不写 null。
/// </summary>
internal static class SessionFormat
{
    /// <summary>
    /// 上游当前格式版本（types.ts 的 SESSION_FORMAT_VERSION = 4）。
    /// 只读 4：本移植没有带上游那 5 个代际迁移包，读到更老的版本会明确拒绝，
    /// 而不是用"差不多能读"的方式猜出一份错的会话。
    /// </summary>
    public const int CurrentVersion = 4;

    /// <summary>
    /// 一代会话日志的文件名。版本 0 沿用最初的 <c>session.jsonl</c>，之后带小写数字段。
    /// </summary>
    public static string LogFilename(int version)
        => version == 0 ? "session.jsonl" : $"session.v{version}.jsonl";

    /// <summary>从文件名读回代际；不规范的临时名、大写、前导零都不算。</summary>
    public static int? ParseLogFilename(string filename)
    {
        if (filename == "session.jsonl") return 0;
        if (!filename.StartsWith("session.v", StringComparison.Ordinal)
            || !filename.EndsWith(".jsonl", StringComparison.Ordinal))
        {
            return null;
        }

        var digits = filename["session.v".Length..^".jsonl".Length];
        if (digits.Length == 0 || digits[0] == '0') return null;
        foreach (var character in digits)
        {
            if (!char.IsAsciiDigit(character)) return null;
        }
        return int.TryParse(digits, out var version) ? version : null;
    }
}

/// <summary>
/// 会话头的逻辑视图。它**不在事件日志里**：会话元数据是存储关注点，不是可重放的对话状态。
/// 对应上游 <c>SessionHeader</c>。
/// </summary>
internal sealed class SessionHeader
{
    public int Version { get; init; } = SessionFormat.CurrentVersion;
    public string Id { get; init; } = string.Empty;

    /// <summary>Unix epoch milliseconds；上游要求非负安全整数。</summary>
    public long CreatedAt { get; init; }

    /// <summary>会话创建时的规范化绝对工作目录。</summary>
    public string? Cwd { get; init; }

    /// <summary>子代理会话的直接创建者，或旁支对话的来源。</summary>
    public string? ParentSession { get; init; }

    /// <summary>是否含 fork 继承的事件前缀。</summary>
    public bool IsSeeded { get; init; }

    /// <summary><c>subagent</c> | <c>side</c>；普通会话为 null（不是空字符串）。</summary>
    public string? Origin { get; init; }

    public int DelegationDepth { get; init; }

    /// <summary>组成这个会话的 agent 预设 id；恢复时换了预设，模型就接不上历史。</summary>
    public string? AgentPreset { get; init; }

    /// <summary>
    /// 写成 JSONL 的第一行。可选字段省略而不是写 null——读侧把"不存在"与"存在但为空"
    /// 当成同一件事，是格式漂移最常见的起点。
    /// </summary>
    public JsonObject ToLine()
    {
        var line = new JsonObject
        {
            ["type"] = "session",
            ["version"] = Version,
            ["id"] = Id,
            ["createdAt"] = CreatedAt,
            ["isSeeded"] = IsSeeded,
            ["delegationDepth"] = DelegationDepth
        };
        if (!string.IsNullOrEmpty(Cwd)) line["cwd"] = Cwd;
        if (!string.IsNullOrEmpty(ParentSession)) line["parentSession"] = ParentSession;
        if (!string.IsNullOrEmpty(Origin)) line["origin"] = Origin;
        if (!string.IsNullOrEmpty(AgentPreset)) line["agentPreset"] = AgentPreset;
        return line;
    }

    /// <summary>
    /// 读回头行并校验必填键。上游的 <c>HEADER_REQUIRED_KEYS</c> 是
    /// <c>type/version/id/createdAt/isSeeded/delegationDepth</c>；
    /// 键缺一个就让整份日志不可信，而不是给个默认值继续。
    /// </summary>
    public static SessionHeader FromLine(JsonObject line)
    {
        foreach (var key in new[] { "type", "version", "id", "createdAt", "isSeeded", "delegationDepth" })
        {
            if (!line.ContainsKey(key))
            {
                throw new SessionFormatException($"会话头缺少必填键 {key}");
            }
        }

        if (line["type"]?.GetValue<string>() != "session")
        {
            throw new SessionFormatException("会话头第一行的 type 必须是 session");
        }

        var version = ReadInt(line, "version");
        if (version > SessionFormat.CurrentVersion)
        {
            throw new SessionFormatException(
                $"这份会话用了更新的格式 v{version}；本程序只写 v{SessionFormat.CurrentVersion}");
        }
        if (version != SessionFormat.CurrentVersion)
        {
            // 上游会走代际迁移链；本移植没有带迁移包，所以拒绝而不是猜。
            throw new SessionFormatException(
                $"这份会话是 v{version}，本程序只会读 v{SessionFormat.CurrentVersion}（没有带迁移链）");
        }

        var createdAt = ReadLong(line, "createdAt");
        if (createdAt < 0)
        {
            throw new SessionFormatException("会话头的 createdAt 不能为负");
        }

        return new SessionHeader
        {
            Version = version,
            Id = line["id"]!.GetValue<string>(),
            CreatedAt = createdAt,
            Cwd = line["cwd"]?.GetValue<string>(),
            ParentSession = line["parentSession"]?.GetValue<string>(),
            IsSeeded = line["isSeeded"]!.GetValue<bool>(),
            Origin = line["origin"]?.GetValue<string>(),
            DelegationDepth = ReadInt(line, "delegationDepth"),
            AgentPreset = line["agentPreset"]?.GetValue<string>()
        };
    }

    internal static int ReadInt(JsonObject node, string key)
    {
        var value = node[key] ?? throw new SessionFormatException($"缺少整数字段 {key}");
        return value.GetValue<int>();
    }

    internal static long ReadLong(JsonObject node, string key)
    {
        var value = node[key] ?? throw new SessionFormatException($"缺少整数字段 {key}");
        return value.GetValue<long>();
    }
}

/// <summary>格式不成立（不是"数据不完整"，是"这份文件不该被当成会话"）。</summary>
internal sealed class SessionFormatException : Exception
{
    public SessionFormatException(string message) : base(message) { }
}

/// <summary>
/// 读到一个本版本不认识的**必填**事件类型。上游的理由同样适用于这里：静默跳过一条
/// 必填事件，会把后面的日志解释错，所以宁可整份拒绝，也不重建一份错的会话。
/// </summary>
internal sealed class SessionLogRefusedException : Exception
{
    public SessionLogRefusedException(string refusedType, string message) : base(message)
        => RefusedType = refusedType;

    public string RefusedType { get; }
}
