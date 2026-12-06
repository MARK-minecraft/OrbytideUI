namespace NativeAssistantPrototype;

/// <summary>重建的三种程度。None 也必须显式返回，避免调用方用空列表猜意图。</summary>
public enum RebuildMode
{
    None,
    Incremental,
    Full,
}

/// <summary>
/// 给用户看的一份计划：做什么、动哪些文档、大约几批。本类型不发请求，
/// 真正的执行由主 Agent 接 <c>POST /v1/workspace/:slug/update-embeddings</c>。
/// </summary>
public sealed record RebuildPlan(
    RebuildMode Mode,
    IReadOnlyList<string> ToReembed,
    string Explanation,
    int EstimatedBatches)
{
    public bool IsNoOp => Mode == RebuildMode.None;
}

/// <summary>
/// 把“为什么要重建”翻译成“具体重嵌入哪些文档”。纯逻辑，便于自测与离线预览。
/// </summary>
public static class EmbeddingRebuild
{
    /// <summary>
    /// 生成计划。
    /// expectedVectorCount 是上次记录的数量，只有它能算出“少了多少个向量”；
    /// 上游的 vector-count 只给总数，给不了每篇文档的向量数，所以增量列表只能按入库顺序推断，
    /// 这一点在 Explanation 里如实说明，不让用户以为我们精确知道哪篇文档坏了。
    /// </summary>
    public static RebuildPlan Plan(
        string slug,
        IReadOnlyList<string>? documents,
        int currentVectorCount,
        RebuildReason? reason,
        int batchSize = 32,
        int expectedVectorCount = -1)
    {
        var batch = Math.Max(1, batchSize);
        var docs = (documents ?? Array.Empty<string>())
            .Where(document => !string.IsNullOrWhiteSpace(document))
            .Select(document => document.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 一致：什么都不用做。
        if (reason is null)
        {
            return new RebuildPlan(
                RebuildMode.None,
                Array.Empty<string>(),
                "索引与当前嵌入配置一致，无需重建。",
                0);
        }

        // 模型或分块变了，旧向量不可复用，只能全量。
        if (reason is RebuildReason.ModelChanged or RebuildReason.ChunkingChanged)
        {
            var why = reason is RebuildReason.ModelChanged
                ? "嵌入模型已更换，历史向量与新模型不在同一空间"
                : "分块参数已变化，旧向量的切分边界不再匹配";
            return new RebuildPlan(
                RebuildMode.Full,
                docs,
                docs.Count == 0
                    ? $"{why}，但工作空间还没有文档，无需重嵌入。"
                    : $"{why}，需要重建全部 {docs.Count} 篇文档的向量。",
                Batches(docs.Count, batch));
        }

        // 只是数量对不上：优先做增量，成本最低。
        if (reason is RebuildReason.VectorCountMismatch)
        {
            if (docs.Count == 0)
            {
                return new RebuildPlan(
                    RebuildMode.Incremental,
                    Array.Empty<string>(),
                    "向量数与记录不一致，但工作空间没有文档，无需重嵌入。",
                    0);
            }

            var gap = expectedVectorCount >= 0 ? expectedVectorCount - currentVectorCount : 0;
            // 差额大于 0 时按“尾部 k 篇可能没跑完”推断；差额未知或为负时至少复核最近一篇。
            var suspects = gap > 0 ? Math.Min(docs.Count, gap) : 1;
            var tail = docs.Skip(Math.Max(0, docs.Count - suspects)).ToList();
            var scope = gap > 0
                ? $"记录比实际多 {gap} 个向量，按入库顺序推断最近 {tail.Count} 篇文档可能没跑完"
                : "向量数与记录不一致，但无法定位差额，先复核最近入库的文档";

            return new RebuildPlan(
                RebuildMode.Incremental,
                tail,
                $"{scope}，补嵌入这些文档后再复查总数。",
                Batches(tail.Count, batch));
        }

        // 指纹变了却解释不了：宁可全量，也不要悄悄把不兼容的向量混进同一个库。
        return new RebuildPlan(
            RebuildMode.Full,
            docs,
            docs.Count == 0
                ? "嵌入指纹与记录不同且无法判定原因，但工作空间没有文档，无需重嵌入。"
                : $"嵌入指纹与记录不同且无法判定原因，为避免混入不兼容的向量，按全量重建 {docs.Count} 篇文档处理。",
            Batches(docs.Count, batch));
    }

    private static int Batches(int documentCount, int batchSize)
        => documentCount <= 0 ? 0 : (documentCount + batchSize - 1) / batchSize;
}
