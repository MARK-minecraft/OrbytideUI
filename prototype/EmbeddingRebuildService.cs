namespace NativeAssistantPrototype;

/// <summary>一次重建的结果，包括"为什么会重建"和"到底有没有变多"。</summary>
public sealed record RebuildOutcome(
    bool Ok,
    RebuildMode Mode,
    RebuildReason? Reason,
    string Message,
    int VectorCountBefore,
    int VectorCountAfter,
    int Documents,
    int PurgedCacheFiles,
    string? Error)
{
    public int Delta => VectorCountAfter - VectorCountBefore;
}

/// <summary>
/// 把 07 的判断变成动作：判断要不要重建 → 清掉会骗人的向量缓存 → 删旧向量 → 重新嵌入 →
/// 复查总数 → 回写指纹。
///
/// 为什么不直接调一次 <c>update-embeddings</c>：上游的 <c>addDocuments</c> 只插入、不删除，
/// 同一篇文档再嵌一次会在库里留下两代向量（新旧混在一起，检索时都可能被召回）；而它的
/// 向量缓存只按"文件存在"命中，不看模型也不看分块，换了模型照样复用旧向量。所以顺序必须
/// 是「先清缓存 → 先删向量 → 再嵌」。
///
/// 失败时的工作空间状态会是"文档还在、向量没了"，比混代向量好修（重跑一次即可），
/// 所以宁可这个顺序。
/// </summary>
internal sealed class EmbeddingRebuildService
{
    /// <summary>上游分块重叠的默认值：SystemSettings 没有该行时 <c>getValueOrFallback</c> 用 20。</summary>
    public const int UpstreamDefaultChunkOverlap = 20;

    private readonly string dataRoot;
    private readonly AnythingClient client;

    public EmbeddingRebuildService(string dataRoot, AnythingClient client)
    {
        this.dataRoot = Path.GetFullPath(dataRoot);
        this.client = client;
    }

    public EmbeddingProfile CurrentProfile() => new EmbeddingRegistry(dataRoot).CurrentProfile();

    /// <summary>当前配置对应的指纹。分块大小用"上游默认"哨兵，理由见 EmbeddingFingerprint。</summary>
    public string FingerprintFor(EmbeddingProfile profile)
        => EmbeddingFingerprint.Compute(
            profile, EmbeddingFingerprint.UpstreamDefaultChunkSize, UpstreamDefaultChunkOverlap);

    /// <summary>
    /// 只算不查：给出这一次该重建什么、为什么。页面先展示它，用户确认后才执行。
    /// </summary>
    public RebuildPlan Preview(
        string slug,
        IReadOnlyList<string> documents,
        int currentVectorCount,
        out EmbeddingProfile profile,
        out RebuildReason? reason)
    {
        profile = CurrentProfile();
        var fingerprint = FingerprintFor(profile);
        var store = new EmbeddingFingerprintStore(dataRoot);
        var previous = store.Find(slug);
        reason = store.NeedsRebuild(
            slug,
            fingerprint,
            currentVectorCount,
            profile,
            EmbeddingFingerprint.UpstreamDefaultChunkSize,
            UpstreamDefaultChunkOverlap);

        var batch = new EmbeddingRegistry(dataRoot).Load().BatchSize;
        return EmbeddingRebuild.Plan(
            slug,
            documents,
            currentVectorCount,
            reason,
            batch,
            previous?.VectorCount ?? -1);
    }

    /// <summary>
    /// 真正执行。force 表示"不管判断结果，整库重嵌"——判断说不用重建、但用户就是想重来一次时用。
    /// </summary>
    public async Task<RebuildOutcome> RunAsync(
        string slug,
        IReadOnlyList<string> documents,
        int currentVectorCount,
        bool force,
        Action<string>? report,
        CancellationToken cancellationToken)
    {
        var documentsNow = (documents ?? Array.Empty<string>())
            .Where(document => !string.IsNullOrWhiteSpace(document))
            .Select(document => document.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var plan = Preview(slug, documentsNow, currentVectorCount, out var profile, out var reason);
        var target = plan;

        if (force && plan.Mode == RebuildMode.None)
        {
            target = new RebuildPlan(
                RebuildMode.Full,
                documentsNow,
                documentsNow.Count == 0
                    ? "索引与配置一致，但工作空间没有文档，没有可重建的内容。"
                    : $"按你的要求重嵌全部 {documentsNow.Count} 篇文档，即使指纹显示一致。",
                documentsNow.Count == 0 ? 0 : 1);
        }

        if (target.IsNoOp || target.ToReembed.Count == 0)
        {
            // 没有文档也要留一条记录：否则这个空间永远显示"没有记录"，每次打开都要重新判断。
            TryRecord(slug, profile, reason, currentVectorCount);
            return new RebuildOutcome(
                true, target.Mode, reason, target.Explanation,
                currentVectorCount, currentVectorCount, documentsNow.Count, 0, null);
        }

        try
        {
            report?.Invoke($"清理 {target.ToReembed.Count} 篇文档的向量缓存");
            var purged = EmbeddingVectorCache.Purge(dataRoot, target.ToReembed);
            PrototypeLog.Write(
                $"重建 {slug}：计划 {target.Mode}，{target.ToReembed.Count} 篇，清理缓存 {purged} 个。");

            // 先删。上游 addDocuments 不会覆盖同名文档的旧向量，删必须在嵌之前。
            report?.Invoke($"移除旧向量（{target.ToReembed.Count} 篇）");
            await client.UpdateEmbeddingsAsync(slug, [], target.ToReembed, cancellationToken)
                .ConfigureAwait(false);

            report?.Invoke($"重新嵌入（{target.ToReembed.Count} 篇）");
            await client.UpdateEmbeddingsAsync(slug, target.ToReembed, [], cancellationToken)
                .ConfigureAwait(false);
            // 写接口的回包里没有向量数（P-011 之前整个 API 面都拿不到），所以复查一次。
            // "没返回就是 0"会把一次成功的重建记成失败——这是最容易自欺的地方。
            var workspace = await client.GetWorkspaceAsync(slug, cancellationToken).ConfigureAwait(false);
            var after = (int)Math.Max(0, workspace?.VectorCount ?? 0);

            TryRecord(slug, profile, reason, after);

            var ok = after >= currentVectorCount;
            return new RebuildOutcome(
                ok,
                target.Mode,
                reason,
                ok
                    ? $"重建完成：向量 {currentVectorCount} → {after}。"
                    : $"重建跑完了，但向量数从 {currentVectorCount} 降到 {after}：可能有文档解析失败，" +
                      "打开文档库看失败原因，修好后重建一次即可。",
                currentVectorCount,
                after,
                target.ToReembed.Count,
                purged,
                ok ? null : "向量数没有回到重建前的水平");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"重建 {slug} 失败（{exception.GetType().Name}）：{exception.Message}");
            return new RebuildOutcome(
                false,
                target.Mode,
                reason,
                "重建没有跑完。旧向量可能已经清掉、新向量还没写入——再点一次重建即可补齐。",
                currentVectorCount,
                currentVectorCount,
                target.ToReembed.Count,
                0,
                exception.Message);
        }
    }

    /// <summary>
    /// 回写指纹。写失败不该让一次成功的重建变成失败：下一次打开会再判断一次，代价是多算一遍。
    /// </summary>
    private void TryRecord(string slug, EmbeddingProfile? profile, RebuildReason? reason, int vectorCount)
    {
        if (profile is null) return;
        try
        {
            new EmbeddingFingerprintStore(dataRoot).Record(
                slug,
                FingerprintFor(profile),
                profile,
                EmbeddingFingerprint.UpstreamDefaultChunkSize,
                UpstreamDefaultChunkOverlap,
                vectorCount);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"重建后写指纹失败（{exception.GetType().Name}）：{reason}。");
        }
    }
}
