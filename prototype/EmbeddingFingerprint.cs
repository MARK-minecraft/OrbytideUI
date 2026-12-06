using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>为什么要重建向量库。区分得越细，给用户的动作就越小。</summary>
public enum RebuildReason
{
    /// <summary>模型/provider 换了，旧向量与新模型不在同一空间。</summary>
    ModelChanged,

    /// <summary>分块参数换了，同一段文本的切分边界不再一致。</summary>
    ChunkingChanged,

    /// <summary>配置没变，但库里的向量数量与上次记录对不上。</summary>
    VectorCountMismatch,

    /// <summary>指纹不同却解释不了原因（改了地址、换了维度，或是旧版本写的记录）。</summary>
    Unknown,
}

/// <summary>指纹记录的一条：一个工作空间一行。</summary>
public sealed record EmbeddingFingerprintEntry
{
    public string Slug { get; init; } = string.Empty;

    public string Fingerprint { get; init; } = string.Empty;

    public string Provider { get; init; } = string.Empty;

    public string Model { get; init; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>写记录时的分块参数，用来把 ModelChanged 与 ChunkingChanged 分开。</summary>
    public int ChunkSize { get; init; }

    public int ChunkOverlap { get; init; }

    public int VectorCount { get; init; }
}

/// <summary>
/// 嵌入指纹的纯函数部分：同样的配置必须得到同样的字符串，换模型或换分块必须不同。
///
/// 参与哈希的字段与顺序是契约（README 里也抄了一份）：
///   schema, provider, model, baseUrl, dimensions, chunkSize, chunkOverlap
/// 不包含 API Key 和 BatchSize：换密钥不改变向量内容，批量大小只影响吞吐。
/// </summary>
public static class EmbeddingFingerprint
{
    public const string SchemaVersion = "v1";

    /// <summary>
    /// chunkSize 的哨兵值：上游没有 <c>TEXT_SPLIT_*</c> 这类环境变量，分块大小存在数据库的
    /// SystemSettings 表里（<c>text_splitter_chunk_size</c>），只有管理员会话能读写。宿主既读
    /// 不到也改不了，所以它只能记录"按上游默认"——而上游的默认值是所选嵌入模型自己的
    /// 长度上限（<c>determineMaxChunkSize(null, embedder.embeddingMaxChunkLength)</c>），
    /// 这个值随 provider/model 变化，已经被指纹覆盖。因此记 "auto" 是准确的，
    /// 编一个 1000 反而是假的。
    /// </summary>
    public const int UpstreamDefaultChunkSize = 0;

    public static string Compute(EmbeddingProfile profile, int chunkSize, int chunkOverlap)
    {
        ArgumentNullException.ThrowIfNull(profile);
        // 非法分块参数会让不同输入的哈希意外相同；先钳到有意义的范围再算。
        var size = chunkSize <= UpstreamDefaultChunkSize ? UpstreamDefaultChunkSize : Math.Max(1, chunkSize);
        var overlap = size == UpstreamDefaultChunkSize
            ? Math.Max(0, chunkOverlap)
            : Math.Clamp(chunkOverlap, 0, size - 1);

        var canonical = new StringBuilder();
        Append(canonical, "schema", SchemaVersion);
        Append(canonical, "provider", EmbeddingProviders.Normalize(profile.Provider));
        Append(canonical, "model", profile.Model?.Trim() ?? string.Empty);
        Append(canonical, "baseUrl", (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/'));
        Append(canonical, "dimensions", profile.Dimensions?.ToString() ?? "-");
        Append(canonical, "chunkSize", size == UpstreamDefaultChunkSize ? "auto" : size.ToString());
        Append(canonical, "chunkOverlap", overlap.ToString());

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void Append(StringBuilder builder, string name, string value)
    {
        builder.Append(name).Append('=').Append(value).Append('\n');
    }
}

/// <summary>
/// 指纹的落盘与判断。
///
/// 文件放在 &lt;dataRoot&gt;/knowledge/embedding/fingerprints.json，按 slug 建索引；
/// 写入采用 .tmp + Move 覆盖，且全程持锁：嵌入可能由多个入口触发，半截文件
/// 会让下一次启动误判成“配置全变”而做一次无谓的全量重建。
/// </summary>
public sealed class EmbeddingFingerprintStore
{
    /// <summary>默认容差。少几个向量通常只是最后一次写入没跑完，不值得惊动用户。</summary>
    public const int DefaultVectorTolerance = 3;

    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string dataRoot;
    private readonly int vectorTolerance;

    public EmbeddingFingerprintStore(string dataRoot, int vectorTolerance = DefaultVectorTolerance)
    {
        this.dataRoot = Path.GetFullPath(dataRoot);
        this.vectorTolerance = Math.Max(0, vectorTolerance);
    }

    public static string FilePath(string dataRoot) => Path.Combine(dataRoot, "knowledge", "embedding", "fingerprints.json");

    public EmbeddingFingerprintEntry? Find(string slug)
    {
        var key = NormalizeSlug(slug);
        if (key.Length == 0) return null;
        lock (Gate)
        {
            return LoadAll().TryGetValue(key, out var entry) ? entry : null;
        }
    }

    /// <summary>写入/覆盖一个工作空间的指纹。vectorCount 是这次成功嵌入后库里的实际总数。</summary>
    public void Record(
        string slug,
        string fingerprint,
        EmbeddingProfile profile,
        int chunkSize,
        int chunkOverlap,
        int vectorCount)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var key = NormalizeSlug(slug);
        if (key.Length == 0) throw new ArgumentException("工作空间 slug 为空，无法记录嵌入指纹。", nameof(slug));
        if (string.IsNullOrWhiteSpace(fingerprint)) throw new ArgumentException("指纹为空，无法记录。", nameof(fingerprint));

        lock (Gate)
        {
            var all = LoadAll();
            all[key] = new EmbeddingFingerprintEntry
            {
                Slug = key,
                Fingerprint = fingerprint.Trim(),
                Provider = EmbeddingProviders.Normalize(profile.Provider),
                Model = profile.Model?.Trim() ?? string.Empty,
                UpdatedAt = DateTimeOffset.UtcNow,
                ChunkSize = chunkSize <= EmbeddingFingerprint.UpstreamDefaultChunkSize
                    ? EmbeddingFingerprint.UpstreamDefaultChunkSize
                    : Math.Max(1, chunkSize),
                ChunkOverlap = Math.Max(0, chunkOverlap),
                VectorCount = Math.Max(0, vectorCount),
            };

            try
            {
                EmbeddingRegistry.WriteAtomic(
                    FilePath(dataRoot), JsonSerializer.SerializeToUtf8Bytes(all, JsonOptions));
            }
            catch (Exception exception)
            {
                PrototypeLog.Write($"嵌入指纹写入失败（{exception.GetType().Name}）。");
                throw new InvalidOperationException(
                    "无法保存嵌入指纹。请确认数据目录可写后重试，或稍后重新打开工作空间。", exception);
            }
        }
    }

    /// <summary>
    /// 是否需要重建。返回 null 表示“与记录一致，不需要动”。
    ///
    /// currentProfile 与分块参数是可选的：只给指纹也能判断“不一致”，但无法区分是模型
    /// 变了还是分块变了，此时返回 Unknown。调用方最好把完整参数传进来。
    /// </summary>
    public RebuildReason? NeedsRebuild(
        string slug,
        string currentFingerprint,
        int actualVectorCount,
        EmbeddingProfile? currentProfile = null,
        int? chunkSize = null,
        int? chunkOverlap = null)
    {
        var entry = Find(slug);
        // 没有记录不代表错了：这是新工作空间或旧版本留下的空档，交给首次索引自然处理。
        if (entry is null) return null;

        var sameFingerprint = string.Equals(
            entry.Fingerprint, currentFingerprint?.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!sameFingerprint)
        {
            if (currentProfile is not null
                && (EmbeddingProviders.Normalize(entry.Provider) != EmbeddingProviders.Normalize(currentProfile.Provider)
                    || !string.Equals(entry.Model, currentProfile.Model?.Trim(), StringComparison.Ordinal)))
            {
                return RebuildReason.ModelChanged;
            }

            if (chunkSize is not null
                && (entry.ChunkSize != NormalizeChunkSize(chunkSize.Value)
                    || entry.ChunkOverlap != Math.Max(0, chunkOverlap ?? entry.ChunkOverlap)))
            {
                return RebuildReason.ChunkingChanged;
            }

            return RebuildReason.Unknown;
        }

        // 容差是给"最后一次写入没跑完"的，不是给"一篇都不剩"的：库被清成 0 时，
        // 少几个向量的宽容会让整库消失也落进容忍范围，于是"没有向量"被报告成"一切正常"。
        var tolerance = actualVectorCount == 0 ? 0 : vectorTolerance;
        if (Math.Abs(entry.VectorCount - actualVectorCount) > tolerance)
        {
            return RebuildReason.VectorCountMismatch;
        }

        return null;
    }

    /// <summary>读全部记录。文件损坏按“空”处理并记日志，不能让设置页因此打不开。</summary>
    public IReadOnlyDictionary<string, EmbeddingFingerprintEntry> Snapshot()
    {
        lock (Gate)
        {
            return LoadAll();
        }
    }

    private Dictionary<string, EmbeddingFingerprintEntry> LoadAll()
    {
        var path = FilePath(dataRoot);
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, EmbeddingFingerprintEntry>(StringComparer.Ordinal);
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, EmbeddingFingerprintEntry>(StringComparer.Ordinal);

            var parsed = JsonSerializer.Deserialize<Dictionary<string, EmbeddingFingerprintEntry>>(text, JsonOptions);
            return parsed is null
                ? new Dictionary<string, EmbeddingFingerprintEntry>(StringComparer.Ordinal)
                : new Dictionary<string, EmbeddingFingerprintEntry>(parsed, StringComparer.Ordinal);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write(
                $"嵌入指纹文件损坏，已按空记录处理（{exception.GetType().Name}）：{path}；" +
                "下次写入会覆盖它，如需保留请先备份。");
            return new Dictionary<string, EmbeddingFingerprintEntry>(StringComparer.Ordinal);
        }
    }

    private static string NormalizeSlug(string? slug) => slug?.Trim() ?? string.Empty;

    /// <summary>0 表示“上游默认”，必须原样比较；把它当成 1 会让每个新记录都报一次分块变化。</summary>
    private static int NormalizeChunkSize(int chunkSize)
        => chunkSize <= EmbeddingFingerprint.UpstreamDefaultChunkSize
            ? EmbeddingFingerprint.UpstreamDefaultChunkSize
            : Math.Max(1, chunkSize);
}
