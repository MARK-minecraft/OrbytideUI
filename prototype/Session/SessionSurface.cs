using System.Text.Json.Nodes;

namespace NativeAssistantPrototype;

/// <summary>从事件日志推导出来的一条模型可见消息。</summary>
internal sealed class DerivedMessage
{
    public long Seq { get; init; }
    public string Type { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
}

/// <summary>
/// 白盒复用自 DeepSeek Harness（MIT，见 <c>licenses/deepseek-harness-LICENSE.txt</c>）：
/// <c>packages/core/session/src/surface.ts</c> 的 surface 折叠与
/// <c>deriveEventMessage</c>。
///
/// 为什么消息历史要"推导"而不是"存一份"：日志是唯一真源。存两份的话，压缩改了一份、
/// 忘了另一份，模型看到的历史就和证据对不上了。上游用 <c>surfaceOp</c> 标记每条消息怎么
/// 进的位置，压缩用 <c>replace</c> 把被吸收的节点从推导结果里去掉，同时用
/// <c>sourceEventSeqs</c> 声明"我替换了谁"——所以阴影化是可审计的，而不是无声截短。
/// </summary>
internal static class SessionSurface
{
    /// <summary>
    /// 折叠出当前 surface 的节点序列（按模型可见顺序）。
    /// 校验：replace 的两个端点必须都是当前节点、start ≤ end、且被遮蔽的节点全部被声明。
    /// </summary>
    public static List<long> FoldNodes(IReadOnlyList<SessionEvent> events)
    {
        var nodes = new List<long>();
        foreach (var item in events)
        {
            if (!SessionEventTypes.SurfaceTypes.Contains(item.Type)) continue;
            if (item.SurfaceOp is null)
            {
                throw new SessionFormatException($"事件 {item.Type}#{item.Seq} 是消息事件却没有 surfaceOp");
            }

            if (!item.SurfaceOp.IsReplace)
            {
                nodes.Add(item.Seq);
                continue;
            }

            var start = item.SurfaceOp.StartSeq;
            var end = item.SurfaceOp.EndSeq;
            if (start > end)
            {
                throw new SessionFormatException($"事件 {item.Type}#{item.Seq} 的 replace 范围倒置：{start}..{end}");
            }

            var from = nodes.IndexOf(start);
            var to = nodes.IndexOf(end);
            if (from < 0 || to < 0)
            {
                throw new SessionFormatException(
                    $"事件 {item.Type}#{item.Seq} 想替换 {start}..{end}，但这段区间里有节点不在当前 surface 上");
            }

            var shadowed = nodes.GetRange(from, to - from + 1);
            var declared = item.SourceEventSeqs ?? Array.Empty<long>();
            foreach (var seq in shadowed)
            {
                if (!declared.Contains(seq))
                {
                    throw new SessionFormatException(
                        $"事件 {item.Type}#{item.Seq} 遮蔽了 {seq}，却没有在 sourceEventSeqs 里声明——这会让历史被无声截短");
                }
            }

            nodes.RemoveRange(from, to - from + 1);
            nodes.Insert(from, item.Seq);
        }
        return nodes;
    }

    /// <summary>按 surface 顺序推导出模型可见消息。</summary>
    public static List<DerivedMessage> Derive(IReadOnlyList<SessionEvent> events)
    {
        var bySeq = new Dictionary<long, SessionEvent>();
        foreach (var item in events) bySeq[item.Seq] = item;

        var derived = new List<DerivedMessage>();
        foreach (var seq in FoldNodes(events))
        {
            if (DeriveMessage(bySeq[seq]) is { } message) derived.Add(message);
        }
        return derived;
    }

    /// <summary>
    /// 一条事件推导出的消息；只有能产生模型消息的事件才有结果。
    /// 文本来自 <c>content[]</c> 里 <c>type:"text"</c> 的块，工具调用块不进正文。
    /// </summary>
    public static DerivedMessage? DeriveMessage(SessionEvent item)
    {
        if (item.Data["message"] is not JsonObject message) return null;
        var role = message["role"]?.GetValue<string>() ?? string.Empty;
        var text = new System.Text.StringBuilder();
        if (message["content"] is JsonArray content)
        {
            foreach (var block in content)
            {
                if (block is not JsonObject obj) continue;
                if (obj["type"]?.GetValue<string>() != "text") continue;
                var value = obj["text"]?.GetValue<string>();
                if (string.IsNullOrEmpty(value)) continue;
                if (text.Length > 0) text.Append('\n');
                text.Append(value);
            }
        }

        return new DerivedMessage
        {
            Seq = item.Seq,
            Type = item.Type,
            Role = role,
            Text = text.ToString()
        };
    }

    /// <summary>
    /// 追加前的校验：消息事件必须带 surfaceOp；边界事件必须不带。
    /// 上游靠类型系统在编译期拒绝，C# 这层只能运行时拒绝——但拒绝的位置同样是 append 处，
    /// 因为日志是唯一真源，坏事件必须死在它进来的地方。
    /// </summary>
    public static void ValidateIntent(SessionEventInput input, IReadOnlyList<SessionEvent> existing)
    {
        var surface = SessionEventTypes.SurfaceTypes.Contains(input.Type);
        if (surface && input.SurfaceOp is null)
        {
            throw new SessionFormatException($"事件 {input.Type} 会产生模型消息，必须声明 surfaceOp");
        }
        if (!surface && input.SurfaceOp is not null)
        {
            throw new SessionFormatException($"事件 {input.Type} 是边界/日志事件，不能带 surfaceOp");
        }
        if (input.SurfaceOp is { IsReplace: true } op)
        {
            // 端点存在只是第一步：被遮蔽的节点必须被 sourceEventSeqs 全部声明。
            // 所以这里不单独判端点，而是把这条件事件放进一条临时日志里真折一遍——
            // 折叠会用与读侧完全相同的规则拒绝，不给"写侧宽松、读侧严格"留缝。
            var probe = new List<SessionEvent>(existing)
            {
                new()
                {
                    Type = input.Type,
                    Seq = existing.Count,
                    Time = 0,
                    Data = new JsonObject(),
                    SurfaceOp = op,
                    SourceEventSeqs = input.SourceEventSeqs
                }
            };
            FoldNodes(probe);
        }
    }
}
