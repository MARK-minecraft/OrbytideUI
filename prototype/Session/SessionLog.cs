using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>
/// 白盒复用自 DeepSeek Harness（MIT，见 <c>licenses/deepseek-harness-LICENSE.txt</c>）：
/// <c>packages/session/session-persistence-jsonl/src/format.ts</c>（头行与修复偏移）、
/// <c>packages/core/session/src/session.ts</c>（append 契约）、
/// <c>packages/core/session/src/repair.ts</c>（截断尾只丢不补）。
///
/// 一份会话 = 一个 JSONL 文件：第一行是头，之后一行一个事件。追加是**唯一**的写操作，
/// 没有"读出来改一改再整份写回"——那正是上一版把旧轮次步骤写成空数组的原因。
///
/// 读侧只做三件事：丢截断的尾巴、校验 seq 连号、拒绝不认识的必填事件。
/// </summary>
internal sealed class SessionLog
{
    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.General)
    {
        // 中文按原样落盘：这些日志是给人读的证据，不是网络载荷。转成 \u 转义之后，
        // "打开文件看一眼"这件最常用的排查动作就废了。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // JsonNode.ToJsonString(options) 会把 options 标记为只读并要求显式解析器；
        // 不写这一行会在第一次追加时抛 "must specify a TypeInfoResolver"。
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly List<SessionEvent> events = new();

    /// <summary>
    /// 下一个事件的 seq。它不等于 <c>events.Count</c>：被 <c>ignorable</c> 跳过的事件仍然
    /// 占着一个序号（它确实在日志里，只是这个版本读不懂）。把两者混为一谈，跳过一次之后
    /// 整份日志就会被判成"不连号"。
    /// </summary>
    private long nextSeq;

    private SessionLog(string path, SessionHeader header)
    {
        Path = path;
        Header = header;
    }

    public string Path { get; }
    public SessionHeader Header { get; }

    public IReadOnlyList<SessionEvent> Events => events;

    /// <summary>读的时候丢掉了多少字节的截断尾巴（0 = 文件完整）。</summary>
    public int TruncatedBytes { get; private set; }

    /// <summary>读的时候丢掉了多少行无法解析的残行。</summary>
    public int RepairedLines { get; private set; }

    /// <summary>新建一份日志：目录必须已存在，头行立刻落盘。</summary>
    public static SessionLog Create(string folder, SessionHeader header)
    {
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, SessionFormat.LogFilename(SessionFormat.CurrentVersion));
        if (File.Exists(path))
        {
            throw new IOException($"会话日志已存在：{path}");
        }

        var log = new SessionLog(path, header);
        log.Write(new JsonObject[] { header.ToLine() });
        return log;
    }

    /// <summary>
    /// 打开一份已有日志。截断的尾巴（最后一行没写完 / 解析不了）会被丢掉并记下字节数：
    /// 崩溃前的完整前缀仍然可用，这是"事后还能对照"的最低保证。
    /// </summary>
    public static SessionLog Open(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("会话日志不存在", path);
        }

        var bytes = File.ReadAllBytes(path);
        var (lines, truncated, repaired) = SplitLines(bytes);
        if (lines.Count == 0)
        {
            throw new SessionFormatException("会话日志是空的（连头行都没有）");
        }

        var header = SessionHeader.FromLine(ParseObject(lines[0]));
        var log = new SessionLog(path, header)
        {
            TruncatedBytes = truncated,
            RepairedLines = repaired
        };

        for (var index = 1; index < lines.Count; index++)
        {
            var node = ParseObject(lines[index]);
            var item = SessionEvent.FromJson(node);
            if (item.Seq != log.nextSeq)
            {
                throw new SessionFormatException(
                    $"seq 不连号：第 {index + 1} 行是 {item.Seq}，按连号契约应为 {log.nextSeq}");
            }
            log.nextSeq++;

            if (!SessionEventTypes.Known.Contains(item.Type))
            {
                if (!item.Ignorable)
                {
                    // 上游同一条规则：不认识的必填事件可能改变后面日志的解释方式，
                    // 跳过它会重建出一份错的会话，所以整份拒绝。
                    throw new SessionLogRefusedException(
                        item.Type,
                        $"看到本版本不认识的事件 {item.Type}（第 {index + 1} 行），它没有 ignorable 标记；" +
                        "这份日志可能来自更新的版本，拒绝按猜测解读");
                }
                continue;
            }

            log.events.Add(item);
        }

        return log;
    }

    /// <summary>
    /// 追加一批事件。全部校验通过才写；写完 flush 到磁盘，返回带 seq/time 的已提交事件。
    /// 空批次不记录任何东西（上游同样把空 append 当成错误，这里选择静默无操作）。
    /// </summary>
    public IReadOnlyList<SessionEvent> Append(params SessionEventInput[] inputs)
    {
        if (inputs.Length == 0) return Array.Empty<SessionEvent>();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var committed = new List<SessionEvent>(inputs.Length);
        var next = nextSeq;
        foreach (var input in inputs)
        {
            Validate(input);
            committed.Add(new SessionEvent
            {
                Type = input.Type,
                Seq = next,
                // 同一批事件共用一个时间戳：它们是同一刻提交的。上游逐条取当前时间，
                // 但同一批里的差异只反映"循环跑得多快"，不反映模型节奏。
                Time = now,
                Data = (JsonObject)input.Data.DeepClone(),
                Ignorable = input.Ignorable,
                SurfaceOp = input.SurfaceOp,
                SourceEventSeqs = input.SourceEventSeqs
            });
            next++;
        }

        var payload = new StringBuilder();
        foreach (var item in committed)
        {
            payload.Append(item.ToJson().ToJsonString(WriteOptions)).Append('\n');
        }

        using (var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            var bytes = Encoding.UTF8.GetBytes(payload.ToString());
            stream.Write(bytes, 0, bytes.Length);
            // 轨迹是证据：写进去的必须真到磁盘，而不是停在系统缓冲里等下一次崩溃吞掉。
            stream.Flush(true);
        }

        events.AddRange(committed);
        nextSeq = next;
        return committed;
    }

    /// <summary>当前 surface 上的节点号（按模型可见顺序）。</summary>
    public List<long> Nodes() => SessionSurface.FoldNodes(events);

    /// <summary>整份日志推导出的模型可见消息——重放的基础。</summary>
    public List<DerivedMessage> DeriveMessages() => SessionSurface.Derive(events);

    private void Validate(SessionEventInput input)
    {
        if (!SessionEventTypes.Known.Contains(input.Type))
        {
            if (!SessionEventTypes.IsPluginType(input.Type))
            {
                throw new SessionFormatException($"{input.Type} 不在本版本的事件词汇表里");
            }
            if (!input.Ignorable)
            {
                throw new SessionFormatException($"{input.Type} 是插件事件，必须标 ignorable 才能写");
            }
        }

        if (!SessionEventTypes.IsLosslessJson(input.Data))
        {
            // 序列化到底为什么失败必须留痕：NaN、Infinity、还是别的，猜不出来。
            var why = "unknown";
            try { _ = input.Data.ToJsonString(); }
            catch (Exception exception) { why = exception.Message; }
            throw new SessionFormatException($"{input.Type} 的数据不是无损 JSON: {why}");
        }

        SessionSurface.ValidateIntent(input, events);

        if (input.SourceEventSeqs is { } sources)
        {
            foreach (var seq in sources)
            {
                if (seq < 0 || seq >= nextSeq)
                {
                    throw new SessionFormatException(
                        $"{input.Type} 引用了不存在的事件 #{seq}（日志里下一个可用的序号是 {nextSeq}）");
                }
            }
        }
    }

    private void Write(IEnumerable<JsonObject> lines)
    {
        var payload = new StringBuilder();
        foreach (var line in lines) payload.Append(line.ToJsonString(WriteOptions)).Append('\n');
        using var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(payload.ToString());
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(true);
    }

    /// <summary>
    /// 按 <c>\n</c> 切行，容忍 <c>\r\n</c>。不以换行结尾的尾巴算截断：丢掉并计字节。
    /// 最后一行解析不了同样算截断——崩溃可能停在半个字符上。
    /// </summary>
    private static (List<string> Lines, int TruncatedBytes, int RepairedLines) SplitLines(byte[] bytes)
    {
        var lines = new List<string>();
        var repaired = 0;
        var truncated = 0;
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n') continue;
            var end = index;
            if (end > start && bytes[end - 1] == (byte)'\r') end--;
            var line = Encoding.UTF8.GetString(bytes, start, end - start);
            lines.Add(line);
            start = index + 1;
        }

        if (start < bytes.Length)
        {
            // 没有换行收尾：这一行没写完。
            truncated = bytes.Length - start;
            if (start == 0) lines.Add(Encoding.UTF8.GetString(bytes, start, truncated));
        }

        while (lines.Count > 1 && !IsParsable(lines[^1]))
        {
            truncated += Encoding.UTF8.GetByteCount(lines[^1]);
            repaired++;
            lines.RemoveAt(lines.Count - 1);
        }

        return (lines, truncated, repaired);
    }

    private static bool IsParsable(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            return JsonNode.Parse(line) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonObject ParseObject(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject
                   ?? throw new SessionFormatException("JSONL 行不是对象");
        }
        catch (JsonException exception)
        {
            throw new SessionFormatException($"JSONL 行解析失败：{exception.Message}");
        }
    }
}
