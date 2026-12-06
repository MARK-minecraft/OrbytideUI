using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>
/// 白盒复用自 DeepSeek Harness（MIT，见 <c>licenses/deepseek-harness-LICENSE.txt</c>）：
/// <c>packages/llm/llm/src/assistant-stream.ts</c> 整份，包括压缩规则与全部读取器。
///
/// 这是"聊天底层"里最值钱的一块：上游把**每一次增量连同它的时间戳**压成
/// <c>text-chunks{ time0, index, dt[], texts[] }</c> 再落进 <c>assistant/message</c>。
/// <c>dt</c> 是相邻两次增量的间隔（毫秒），所以展开后能还原出逐字的原始节奏——
/// 首字延迟、卡顿、突发，全都在里面。整段回答只是一次投影，真正的事实是这串时间。
///
/// 它也是"轨迹"与"聊天"共用的一层：聊天时用它攒流，轨迹读它算 TTFT。
/// </summary>
internal sealed class TimedStreamChunk
{
    public TimedStreamChunk(long time, JsonObject chunk)
    {
        Time = time;
        Chunk = chunk;
    }

    public long Time { get; }

    /// <summary>原始 chunk 的 JSON 视图（不发明平行的类型系统，保持无损）。</summary>
    public JsonObject Chunk { get; }
}

/// <summary>
/// 一条压缩后的流记录。四种形态里前三种是"打包的增量串"，第四种是原样 chunk
/// （<c>block-start/block-end/usage/finish</c> 以及任何本版本不认识的 chunk）。
/// </summary>
internal sealed class StreamRecord
{
    public string Type { get; set; } = "chunk";

    /// <summary>第一条成员的时间（epoch ms）。</summary>
    public long Time0 { get; set; }

    public int Index { get; set; }

    /// <summary>第 i 个成员相对前一个的间隔毫秒数；长度 = 成员数 - 1。</summary>
    public List<long> Dt { get; set; } = new();

    public List<string> Texts { get; set; } = new();

    public List<string> Args { get; set; } = new();

    public string? Id { get; set; }

    public string? Name { get; set; }

    public bool HasName { get; set; }

    /// <summary>raw chunk 的时间。</summary>
    public long Time { get; set; }

    public JsonObject? Chunk { get; set; }

    /// <summary>仅内存使用：最后一条成员的时间。与上游一样不落盘。</summary>
    internal long LastTime { get; set; }

    public bool IsRun => Type != "chunk";

    public JsonObject ToJson()
    {
        if (Type == "chunk")
        {
            return new JsonObject
            {
                ["type"] = "chunk",
                ["time"] = Time,
                ["chunk"] = Chunk?.DeepClone() ?? new JsonObject()
            };
        }

        var node = new JsonObject
        {
            ["type"] = Type,
            ["time0"] = Time0,
            ["index"] = Index
        };
        var dt = new JsonArray();
        foreach (var gap in Dt) dt.Add(gap);
        node["dt"] = dt;

        if (Type == "tool-call-chunks")
        {
            node["id"] = Id ?? string.Empty;
            if (HasName) node["name"] = Name ?? string.Empty;
            var args = new JsonArray();
            foreach (var item in Args) args.Add(item);
            node["args"] = args;
        }
        else
        {
            var texts = new JsonArray();
            foreach (var item in Texts) texts.Add(item);
            node["texts"] = texts;
        }
        return node;
    }

    public static StreamRecord FromJson(JsonObject node)
    {
        var type = node["type"]?.GetValue<string>()
                   ?? throw new SessionFormatException("流记录缺少 type");
        if (type == "chunk")
        {
            return new StreamRecord
            {
                Type = type,
                Time = SessionHeader.ReadLong(node, "time"),
                Chunk = node["chunk"] as JsonObject ?? new JsonObject(),
                LastTime = SessionHeader.ReadLong(node, "time")
            };
        }

        if (type != "text-chunks" && type != "reasoning-chunks" && type != "tool-call-chunks")
        {
            throw new SessionFormatException($"未知的流记录类型 {type}");
        }

        var record = new StreamRecord
        {
            Type = type,
            Time0 = SessionHeader.ReadLong(node, "time0"),
            Index = SessionHeader.ReadInt(node, "index"),
            LastTime = SessionHeader.ReadLong(node, "time0")
        };

        if (node["dt"] is not JsonArray dt)
        {
            throw new SessionFormatException($"{type} 缺少 dt 数组");
        }
        foreach (var item in dt)
        {
            if (item is null) throw new SessionFormatException($"{type} 的 dt 含空项");
            record.Dt.Add(item.GetValue<long>());
        }

        if (type == "tool-call-chunks")
        {
            record.Id = node["id"]?.GetValue<string>() ?? string.Empty;
            record.HasName = node.ContainsKey("name");
            record.Name = node["name"]?.GetValue<string>();
            if (node["args"] is not JsonArray args)
            {
                throw new SessionFormatException("tool-call-chunks 缺少 args 数组");
            }
            foreach (var item in args)
            {
                record.Args.Add(item?.GetValue<string>() ?? string.Empty);
            }
        }
        else
        {
            if (node["texts"] is not JsonArray texts)
            {
                throw new SessionFormatException($"{type} 缺少 texts 数组");
            }
            foreach (var item in texts)
            {
                record.Texts.Add(item?.GetValue<string>() ?? string.Empty);
            }
        }

        return record;
    }

    public static List<StreamRecord> ListFromJson(JsonArray array)
    {
        var list = new List<StreamRecord>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject obj) throw new SessionFormatException("流记录必须是对象");
            list.Add(FromJson(obj));
        }
        return list;
    }

    public static JsonArray ListToJson(IEnumerable<StreamRecord> records)
    {
        var array = new JsonArray();
        foreach (var record in records) array.Add(record.ToJson());
        return array;
    }
}

/// <summary>
/// 攒流器：每来一个 delta 就压一次，规则与上游逐条对齐——
/// 只有"同类型、同 index（工具调用还要同 id、同 name 有无与取值）、且时间间隔可安全表示"
/// 的连续增量才并进上一条 run；否则开新 run。<c>dt</c> 只记间隔，绝不把边界粘平。
/// </summary>
internal sealed class AssistantStreamAccumulator
{
    private const long MaxSafeInteger = 9_007_199_254_740_991;

    private readonly List<StreamRecord> records = new();

    public int Count => records.Count;

    public TimedStreamChunk Push(long time, JsonObject chunk)
    {
        var snapshot = (JsonObject)chunk.DeepClone();
        var type = snapshot["type"]?.GetValue<string>() ?? string.Empty;
        var previous = records.Count > 0 ? records[^1] : null;

        switch (type)
        {
            case "text-delta":
            case "reasoning-delta":
            {
                var index = ReadIndex(snapshot, type);
                var text = snapshot["text"]?.GetValue<string>()
                           ?? throw new SessionFormatException($"{type} 的 text 必须是字符串");
                var runType = type == "text-delta" ? "text-chunks" : "reasoning-chunks";
                var gap = previous is { Type: var ptype } && ptype == runType
                    ? SafeGap(previous.LastTime, time)
                    : null;
                if (previous is not null && previous.Type == runType && previous.Index == index && gap is { } delta)
                {
                    previous.Dt.Add(delta);
                    previous.Texts.Add(text);
                    previous.LastTime = time;
                }
                else
                {
                    records.Add(new StreamRecord
                    {
                        Type = runType,
                        Time0 = time,
                        Index = index,
                        Texts = { text },
                        LastTime = time
                    });
                }
                break;
            }

            case "tool-call-delta":
            {
                var index = ReadIndex(snapshot, type);
                var id = snapshot["id"]?.GetValue<string>()
                         ?? throw new SessionFormatException("tool-call-delta 的 id 必须是字符串");
                var hasName = snapshot.ContainsKey("name");
                var name = snapshot["name"]?.GetValue<string>();
                var argumentsDelta = snapshot["argumentsDelta"]?.GetValue<string>()
                                     ?? throw new SessionFormatException("tool-call-delta 的 argumentsDelta 必须是字符串");
                // 上游：空 id 或空 name 的调用增量不打包，原样记录。
                if (id.Length == 0 || name == string.Empty)
                {
                    records.Add(new StreamRecord { Type = "chunk", Time = time, Chunk = snapshot, LastTime = time });
                    break;
                }
                var gap = previous?.Type == "tool-call-chunks" ? SafeGap(previous.LastTime, time) : null;
                var sameName = previous?.Type == "tool-call-chunks"
                               && previous.HasName == hasName
                               && previous.Name == name;
                if (previous?.Type == "tool-call-chunks"
                    && previous.Index == index
                    && previous.Id == id
                    && sameName
                    && gap is { } delta)
                {
                    previous.Dt.Add(delta);
                    previous.Args.Add(argumentsDelta);
                    previous.LastTime = time;
                }
                else
                {
                    records.Add(new StreamRecord
                    {
                        Type = "tool-call-chunks",
                        Time0 = time,
                        Index = index,
                        Id = id,
                        Name = name,
                        HasName = hasName,
                        Args = { argumentsDelta },
                        LastTime = time
                    });
                }
                break;
            }

            case "block-start":
            case "block-end":
            case "usage":
            case "finish":
                records.Add(new StreamRecord { Type = "chunk", Time = time, Chunk = snapshot, LastTime = time });
                break;

            default:
                // 上游的 chunk 联合是封闭的，遇到未知会 assertNever；这里选择原样记录：
                // 新 provider 多吐一个 chunk 时，宁可多一条原始记录，也不丢事实、不中断对话。
                records.Add(new StreamRecord { Type = "chunk", Time = time, Chunk = snapshot, LastTime = time });
                break;
        }

        return new TimedStreamChunk(time, snapshot);
    }

    /// <summary>
    /// 当前快照。返回副本，且不带 <c>lastTime</c>——落盘的是可重放的记录，不是攒流器的状态。
    /// </summary>
    public List<StreamRecord> Snapshot()
    {
        var copy = new List<StreamRecord>(records.Count);
        foreach (var record in records)
        {
            copy.Add(new StreamRecord
            {
                Type = record.Type,
                Time0 = record.Time0,
                Index = record.Index,
                Dt = new List<long>(record.Dt),
                Texts = new List<string>(record.Texts),
                Args = new List<string>(record.Args),
                Id = record.Id,
                Name = record.Name,
                HasName = record.HasName,
                Time = record.Time,
                Chunk = record.Chunk is null ? null : (JsonObject)record.Chunk.DeepClone(),
                LastTime = record.LastTime
            });
        }
        return copy;
    }

    private static int ReadIndex(JsonObject chunk, string label)
    {
        var value = chunk["index"] ?? throw new SessionFormatException($"{label} 缺少 index");
        var index = value.GetValue<int>();
        if (index < 0) throw new SessionFormatException($"{label} 的 index 不能为负");
        return index;
    }

    /// <summary>
    /// 间隔必须能被安全表示且"加回去等于原值"。不能表示时宁可开新 run：
    /// 把一次真实的停顿糊掉，轨迹就不再是证据。
    /// </summary>
    private static long? SafeGap(long previous, long next)
    {
        var gap = next - previous;
        if (Math.Abs(gap) > MaxSafeInteger) return null;
        return previous + gap == next ? gap : null;
    }
}

/// <summary>压缩流上的只读问题：展开、首字时间、是否有可见内容、是否非空白文本。</summary>
internal static class AssistantStream
{
    /// <summary>把压缩记录展开成逐条带时间的 chunk——每个原始边界都在。</summary>
    public static List<TimedStreamChunk> Expand(IReadOnlyList<StreamRecord> stream)
    {
        var chunks = new List<TimedStreamChunk>();
        foreach (var record in stream)
        {
            if (record.Type == "chunk")
            {
                chunks.Add(new TimedStreamChunk(record.Time, record.Chunk ?? new JsonObject()));
                continue;
            }

            var members = record.Type == "tool-call-chunks" ? record.Args : record.Texts;
            if (members.Count > 0 && record.Dt.Count != members.Count - 1)
            {
                throw new SessionFormatException(
                    $"{record.Type} 的 dt 有 {record.Dt.Count} 个，成员有 {members.Count} 个——间隔必须恰好少一个");
            }

            var time = record.Time0;
            for (var index = 0; index < members.Count; index++)
            {
                if (index > 0) time += record.Dt[index - 1];
                JsonObject chunk;
                if (record.Type == "text-chunks")
                {
                    chunk = new JsonObject
                    {
                        ["type"] = "text-delta",
                        ["index"] = record.Index,
                        ["text"] = members[index]
                    };
                }
                else if (record.Type == "reasoning-chunks")
                {
                    chunk = new JsonObject
                    {
                        ["type"] = "reasoning-delta",
                        ["index"] = record.Index,
                        ["text"] = members[index]
                    };
                }
                else
                {
                    chunk = new JsonObject
                    {
                        ["type"] = "tool-call-delta",
                        ["index"] = record.Index,
                        ["id"] = record.Id ?? string.Empty,
                        ["argumentsDelta"] = members[index]
                    };
                    if (record.HasName) chunk["name"] = record.Name ?? string.Empty;
                }
                chunks.Add(new TimedStreamChunk(time, chunk));
            }
        }
        return chunks;
    }

    /// <summary>这一条 chunk 是不是模型吐出的第一个 token——TTFT 就靠它。</summary>
    public static bool IsTokenDelta(JsonObject chunk)
    {
        var type = chunk["type"]?.GetValue<string>() ?? string.Empty;
        switch (type)
        {
            case "text-delta":
            case "reasoning-delta":
                return (chunk["text"]?.GetValue<string>() ?? string.Empty).Length > 0;
            case "tool-call-delta":
                return (chunk["argumentsDelta"]?.GetValue<string>() ?? string.Empty).Length > 0
                       || chunk.ContainsKey("name");
            default:
                return false;
        }
    }

    /// <summary>读这段流的人会不会看见东西：非空白文本/推理，或非文本块。</summary>
    public static bool IsVisibleChunk(JsonObject chunk)
    {
        var type = chunk["type"]?.GetValue<string>() ?? string.Empty;
        switch (type)
        {
            case "text-delta":
            case "reasoning-delta":
                return HasNonWhitespace(chunk["text"]?.GetValue<string>());
            case "block-start":
            {
                var blockType = chunk["blockType"]?.GetValue<string>() ?? string.Empty;
                return blockType is not ("text" or "reasoning" or "tool-call");
            }
            case "block-end":
                return BlockIsVisible(chunk["block"] as JsonObject);
            default:
                return false;
        }
    }

    /// <summary>这条 chunk 是否贡献了非空白**正文**（推理、工具调用不算）。</summary>
    public static bool ChunkHasVisibleText(JsonObject chunk)
    {
        var type = chunk["type"]?.GetValue<string>() ?? string.Empty;
        if (type == "text-delta") return HasNonWhitespace(chunk["text"]?.GetValue<string>());
        if (type == "block-end"
            && (chunk["block"] as JsonObject)?["type"]?.GetValue<string>() == "text")
        {
            return HasNonWhitespace((chunk["block"] as JsonObject)?["text"]?.GetValue<string>());
        }
        return false;
    }

    /// <summary>首字时间（epoch ms）；没有 token 就是 null，而不是 0。</summary>
    public static long? FirstTokenTime(IReadOnlyList<StreamRecord> stream)
    {
        foreach (var record in stream)
        {
            if (record.Type == "chunk")
            {
                if (IsTokenDelta(record.Chunk ?? new JsonObject())) return record.Time;
                continue;
            }

            var time = RunFirstTokenTime(record);
            if (time is not null) return time;
        }
        return null;
    }

    public static bool HasVisibleContent(IReadOnlyList<StreamRecord> stream)
    {
        foreach (var record in stream)
        {
            if (record.Type == "chunk")
            {
                if (IsVisibleChunk(record.Chunk ?? new JsonObject())) return true;
                continue;
            }
            if (RunFirstVisibleTime(record) is not null) return true;
        }
        return false;
    }

    public static bool HasVisibleText(IReadOnlyList<StreamRecord> stream)
        => Expand(stream).Any(item => ChunkHasVisibleText(item.Chunk));

    /// <summary>一条打包 run 里第一个 token 的时间。带 name 的工具调用从第一个成员开始算。</summary>
    public static long? RunFirstTokenTime(StreamRecord run)
    {
        if (run.Type == "tool-call-chunks" && run.HasName) return run.Time0;
        return FirstMemberTime(run, fragment => fragment.Length > 0);
    }

    /// <summary>一条打包 run 里第一个可见片段的时间；工具调用 run 没有可见片段。</summary>
    public static long? RunFirstVisibleTime(StreamRecord run)
        => run.Type == "tool-call-chunks" ? null : FirstMemberTime(run, HasNonWhitespace);

    /// <summary>
    /// 这段流从第一个 token 到最后一个 token 的跨度（毫秒）。
    /// 时间轴上的"模型"段就是它：不是猜的平均速率，是两个真实时间戳之差。
    /// </summary>
    public static long SpanMs(IReadOnlyList<StreamRecord> stream)
    {
        long? first = null;
        var last = 0L;
        foreach (var record in stream)
        {
            if (record.Type == "chunk")
            {
                if (IsTokenDelta(record.Chunk ?? new JsonObject()))
                {
                    first ??= record.Time;
                    last = record.Time;
                }
                continue;
            }

            if (record.Type == "tool-call-chunks" && record.HasName)
            {
                first ??= record.Time0;
                last = LastMemberTime(record);
                continue;
            }

            // 空成员是边界，不是 token：跳过它才和 FirstTokenTime 说的是同一件事。
            var members = record.Type == "tool-call-chunks" ? record.Args : record.Texts;
            var time = record.Time0;
            for (var index = 0; index < members.Count; index++)
            {
                if (index > 0) time += record.Dt[index - 1];
                if (members[index].Length == 0) continue;
                first ??= time;
                last = time;
            }
        }
        return first is null ? 0 : Math.Max(0, last - first.Value);
    }

    private static long LastMemberTime(StreamRecord run)
    {
        var time = run.Time0;
        foreach (var gap in run.Dt) time += gap;
        return time;
    }

    /// <summary>整段流的字符数（正文 + 推理 + 工具参数），用于统计条。</summary>
    public static int CharCount(IReadOnlyList<StreamRecord> stream)
    {
        var total = 0;
        foreach (var record in stream)
        {
            if (record.Type == "chunk") continue;
            var members = record.Type == "tool-call-chunks" ? record.Args : record.Texts;
            foreach (var item in members) total += item.Length;
        }
        return total;
    }

    private static long? FirstMemberTime(StreamRecord run, Func<string, bool> predicate)
    {
        var members = run.Type == "tool-call-chunks" ? run.Args : run.Texts;
        var time = run.Time0;
        for (var index = 0; index < members.Count; index++)
        {
            if (index > 0) time += run.Dt[index - 1];
            if (predicate(members[index])) return time;
        }
        return null;
    }

    private static bool BlockIsVisible(JsonObject? block)
    {
        if (block is null) return false;
        var type = block["type"]?.GetValue<string>() ?? string.Empty;
        if (type == "tool-call") return false;
        if (type is "text" or "reasoning") return HasNonWhitespace(block["text"]?.GetValue<string>());
        return true;
    }

    private static bool HasNonWhitespace(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character)) return true;
        }
        return false;
    }
}
