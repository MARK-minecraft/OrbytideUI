using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

/// <summary>
/// 工单 07：嵌入提供方的名字与默认值集中在这里，避免调用方各自写字符串字面量。
///
/// 上游只认 <c>EMBEDDING_ENGINE</c> 的字符串值（见 utils/helpers/index.js 的
/// getEmbeddingEngineSelection），拼错会静默回落到 native，所以入口处必须先归一化。
/// </summary>
public static class EmbeddingProviders
{
    public const string Native = "native";
    public const string OpenAi = "openai";
    public const string Ollama = "ollama";

    /// <summary>与 native/index.js 的 NativeEmbedder.defaultModel 保持一致。</summary>
    public const string DefaultNativeModel = "Xenova/all-MiniLM-L6-v2";

    /// <summary>与 openAi/index.js 构造函数里的兜底值保持一致。</summary>
    public const string DefaultOpenAiModel = "text-embedding-ada-002";

    /// <summary>ollama 上游没有兜底模型，这里给一个常见值，仅用于空配置时避免启动失败。</summary>
    public const string DefaultOllamaModel = "nomic-embed-text";

    public static IReadOnlyList<string> All { get; } = new[] { Native, OpenAi, Ollama };

    public static bool IsSupported(string? provider)
        => All.Contains(NormalizeOrEmpty(provider), StringComparer.Ordinal);

    /// <summary>
    /// 不能把未知值原样传给上游：上游 default 分支会退回 native，而用户以为在用云端模型，
    /// 索引就会悄悄建在错误的向量空间里。这里统一改判 native 并留下可读的日志。
    /// </summary>
    public static string Normalize(string? provider)
    {
        var text = NormalizeOrEmpty(provider);
        if (All.Contains(text, StringComparer.Ordinal)) return text;
        if (text.Length > 0)
        {
            PrototypeLog.Write($"未知的嵌入提供方 {text}，已按 {Native} 处理；请检查 embedding.json。");
        }
        return Native;
    }

    public static string DefaultModelFor(string provider) => Normalize(provider) switch
    {
        OpenAi => DefaultOpenAiModel,
        Ollama => DefaultOllamaModel,
        _ => DefaultNativeModel,
    };

    private static string NormalizeOrEmpty(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;
}

/// <summary>
/// 一个嵌入配置的“快照”，后续指纹、诊断、环境变量都只依赖它，不直接读磁盘。
/// <c>KeyRef</c> 只是密钥的引用名（等于 provider），绝不是密钥本身；即便被日志打印出去也无害。
/// </summary>
public sealed record EmbeddingProfile(
    string Provider,
    string Model,
    string? BaseUrl,
    string KeyRef,
    int? Dimensions,
    int BatchSize)
{
    public bool IsNative => string.Equals(Provider, EmbeddingProviders.Native, StringComparison.Ordinal);

    /// <summary>
    /// record 自带的 ToString 会把所有字段拼出来；虽然 KeyRef 不是密钥，这里仍固定成
    /// 一个不会随字段膨胀的短文本，省得将来有人往里塞敏感字段。
    /// </summary>
    public override string ToString()
        => $"{Provider}/{Model} (batch {BatchSize.ToString(CultureInfo.InvariantCulture)})";
}

/// <summary>
/// 落盘的配置形状：对应 &lt;dataRoot&gt;/knowledge/embedding/embedding.json。
/// topN 与 similarityThreshold 是给工作空间设置用的默认值，不进入引擎环境变量。
/// </summary>
public sealed record EmbeddingSettings
{
    public string Provider { get; init; } = EmbeddingProviders.Native;

    public string Model { get; init; } = EmbeddingProviders.DefaultNativeModel;

    public string? BaseUrl { get; init; }

    public int BatchSize { get; init; } = 32;

    public int TopN { get; init; } = 4;

    public double SimilarityThreshold { get; init; } = 0.25;

    public int? Dimensions { get; init; }

    public EmbeddingProfile ToProfile() => new(
        EmbeddingProviders.Normalize(Provider),
        string.IsNullOrWhiteSpace(Model) ? EmbeddingProviders.DefaultModelFor(Provider) : Model.Trim(),
        string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl.Trim(),
        EmbeddingProviders.Normalize(Provider),
        Dimensions,
        BatchSize);

    public static EmbeddingSettings Default => new();
}

/// <summary>
/// 嵌入配置与密钥的唯一入口。
///
/// 密钥从不以明文落盘：文件里只有 DPAPI（当前 Windows 用户）加密后的字节，
/// 且对外的 API 不提供“读密钥”的方法。错误信息里只出现 provider 名和异常类型，
/// 因为异常文本可能带路径，但不该带密钥。
/// </summary>
public sealed class EmbeddingRegistry
{
    /// <summary>进程内所有写操作共用一把锁：配置、密钥、指纹都写同一个知识目录，串行最省心。</summary>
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

    public EmbeddingRegistry(string dataRoot)
    {
        this.dataRoot = Path.GetFullPath(dataRoot);
    }

    public static string EmbeddingDirectory(string dataRoot) => Path.Combine(dataRoot, "knowledge", "embedding");

    public static string ConfigPath(string dataRoot) => Path.Combine(EmbeddingDirectory(dataRoot), "embedding.json");

    public static string KeysDirectory(string dataRoot) => Path.Combine(EmbeddingDirectory(dataRoot), "keys");

    public static string KeyPath(string dataRoot, string provider)
        => Path.Combine(KeysDirectory(dataRoot), EmbeddingProviders.Normalize(provider) + ".bin");

    /// <summary>
    /// 读配置。任何读取/解析失败都回退默认值并记日志：设置页不能因为一个坏文件而打不开，
    /// 用户需要的是“还能改回去”，不是异常对话框。
    /// </summary>
    public EmbeddingSettings Load()
    {
        var path = ConfigPath(dataRoot);
        try
        {
            if (!File.Exists(path)) return EmbeddingSettings.Default;
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return EmbeddingSettings.Default;

            var parsed = JsonSerializer.Deserialize<EmbeddingSettings>(text, JsonOptions);
            return Normalize(parsed);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write(
                $"嵌入配置读取失败，已回退默认值（{exception.GetType().Name}）：{path}；" +
                "可删除该文件后重新在设置页保存。");
            return EmbeddingSettings.Default;
        }
    }

    /// <summary>读当前配置对应的 profile，供指纹与诊断使用。</summary>
    public EmbeddingProfile CurrentProfile() => Load().ToProfile();

    public void Save(EmbeddingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = Normalize(settings);
        var path = ConfigPath(dataRoot);
        try
        {
            lock (Gate)
            {
                WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions));
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"嵌入配置保存失败（{exception.GetType().Name}）：{path}");
            throw new InvalidOperationException(
                "无法保存嵌入配置。请确认数据目录可写（设置页的“数据位置”），然后重试。", exception);
        }
    }

    /// <summary>密钥是否可用（能解密）。损坏或属于别的 Windows 用户的文件按“没有”处理。</summary>
    public bool HasKey(string provider)
    {
        var normalized = EmbeddingProviders.Normalize(provider);
        var path = KeyPath(dataRoot, normalized);
        byte[] blob;
        try
        {
            if (!File.Exists(path)) return false;
            blob = File.ReadAllBytes(path);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"嵌入密钥读取失败（{normalized}，{exception.GetType().Name}）。");
            return false;
        }

        if (blob.Length == 0) return false;
        if (TryUnprotect(blob, out _)) return true;

        PrototypeLog.Write(
            $"嵌入密钥无法解密（{normalized}）：可能由其他 Windows 用户或另一台机器保存，请重新填写。");
        return false;
    }

    /// <summary>
    /// 保存密钥。先加密再原子替换，避免写到一半留下半个 DPAPI 块。
    /// 空字符串直接拒绝：把空密钥当成“清除”更容易让用户误判。
    /// </summary>
    public void SaveKey(string provider, string key)
    {
        var normalized = EmbeddingProviders.Normalize(provider);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("密钥为空：请先填写内容再保存。", nameof(key));
        }

        try
        {
            lock (Gate)
            {
                var blob = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser);
                WriteAtomic(KeyPath(dataRoot, normalized), blob);
            }
            PrototypeLog.Write($"嵌入密钥已保存（{normalized}，DPAPI 当前用户）。");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"嵌入密钥保存失败（{normalized}，{exception.GetType().Name}）。");
            throw new InvalidOperationException(
                $"无法保存 {normalized} 的嵌入密钥。请确认数据目录可写后重试。", exception);
        }
    }

    public void ClearKey(string provider)
    {
        var normalized = EmbeddingProviders.Normalize(provider);
        var path = KeyPath(dataRoot, normalized);
        try
        {
            lock (Gate)
            {
                if (File.Exists(path)) File.Delete(path);
            }
            PrototypeLog.Write($"嵌入密钥已清除（{normalized}）。");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"嵌入密钥清除失败（{normalized}，{exception.GetType().Name}）。");
            throw new InvalidOperationException(
                $"无法删除 {normalized} 的嵌入密钥，请关闭占用该文件的程序后重试。", exception);
        }
    }

    /// <summary>
    /// 把配置翻译成引擎认的环境变量。只写上游确实读取的键：
    /// EMBEDDING_ENGINE / EMBEDDING_MODEL_PREF / EMBEDDING_BASE_PATH / OPEN_AI_KEY /
    /// GENERIC_OPEN_AI_EMBEDDING_API_KEY / OLLAMA_EMBEDDING_BATCH_SIZE / OLLAMA_AUTH_TOKEN。
    ///
    /// 空值一律不写（空串会被 node 当作“已设置”并让上游抛错），不属于嵌入的键一概不碰：
    /// 聊天模型也读 OPEN_AI_KEY，草率清理会把聊天密钥一起抹掉。
    /// </summary>
    public void ApplyToEnvironment(IDictionary<string, string?> environment)
        => ApplyToEnvironment(environment, Load());

    public void ApplyToEnvironment(IDictionary<string, string?> environment, EmbeddingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var normalized = Normalize(settings);
        var key = TryReadKey(normalized.Provider, out var plaintext) ? plaintext : null;

        SetIfPresent(environment, "EMBEDDING_MODEL_PREF", normalized.Model);

        switch (normalized.Provider)
        {
            case EmbeddingProviders.OpenAi when string.IsNullOrWhiteSpace(normalized.BaseUrl):
                SetIfPresent(environment, "EMBEDDING_ENGINE", EmbeddingProviders.OpenAi);
                // 上游 OpenAiEmbedder 只认 OPEN_AI_KEY，没有独立的嵌入密钥槽位。
                SetIfPresent(environment, "OPEN_AI_KEY", key);
                break;

            case EmbeddingProviders.OpenAi:
                // 带自定义地址时走 generic-openai：它读 EMBEDDING_BASE_PATH，密钥用自己的一格，
                // 不会覆盖聊天用的 OPEN_AI_KEY（genericOpenAi/index.js 第 9-22 行）。
                SetIfPresent(environment, "EMBEDDING_ENGINE", "generic-openai");
                SetIfPresent(environment, "EMBEDDING_BASE_PATH", normalized.BaseUrl);
                SetIfPresent(environment, "GENERIC_OPEN_AI_EMBEDDING_API_KEY", key);
                break;

            case EmbeddingProviders.Ollama:
                SetIfPresent(environment, "EMBEDDING_ENGINE", EmbeddingProviders.Ollama);
                // 上游对这两项都是硬性要求，缺失时构造器直接抛错；这里不写空值，
                // 让诊断页先提示用户填地址，而不是让引擎在后台莫名失败。
                SetIfPresent(environment, "EMBEDDING_BASE_PATH", normalized.BaseUrl);
                SetIfPresent(
                    environment,
                    "OLLAMA_EMBEDDING_BATCH_SIZE",
                    normalized.BatchSize.ToString(CultureInfo.InvariantCulture));
                SetIfPresent(environment, "OLLAMA_AUTH_TOKEN", key);
                break;

            default:
                SetIfPresent(environment, "EMBEDDING_ENGINE", EmbeddingProviders.Native);
                // native 的向量维度与权重由本地模型决定，Dimensions 在这里没有对应变量。
                break;
        }
    }

    /// <summary>内部使用的密钥读取：外部拿不到明文，只有翻译环境变量时可以短暂使用。</summary>
    private bool TryReadKey(string provider, out string plaintext)
    {
        plaintext = string.Empty;
        var normalized = EmbeddingProviders.Normalize(provider);
        var path = KeyPath(dataRoot, normalized);
        try
        {
            if (!File.Exists(path)) return false;
            var blob = File.ReadAllBytes(path);
            if (blob.Length == 0) return false;
            return TryUnprotect(blob, out plaintext);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"嵌入密钥读取失败（{normalized}，{exception.GetType().Name}）。");
            return false;
        }
    }

    private static bool TryUnprotect(byte[] blob, out string plaintext)
    {
        plaintext = string.Empty;
        try
        {
            var bytes = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            plaintext = Encoding.UTF8.GetString(bytes);
            // 明文不再需要时立刻从托管内存里抹掉，减少被转储/误打印的机会。
            CryptographicOperations.ZeroMemory(bytes);
            return plaintext.Length > 0;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (Exception exception)
        {
            // 这里刻意不打印 exception.Message：DPAPI 的报文可能带路径，排查价值低、噪音大。
            PrototypeLog.Write($"嵌入密钥解密异常（{exception.GetType().Name}）。");
            return false;
        }
    }

    /// <summary>把用户的输入收拾成一个总能交给上游的值，顺序与指纹计算保持一致。</summary>
    private static EmbeddingSettings Normalize(EmbeddingSettings? raw)
    {
        if (raw is null) return EmbeddingSettings.Default;

        var provider = EmbeddingProviders.Normalize(raw.Provider);
        var model = string.IsNullOrWhiteSpace(raw.Model)
            ? EmbeddingProviders.DefaultModelFor(provider)
            : raw.Model.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(raw.BaseUrl) ? null : raw.BaseUrl.Trim().TrimEnd('/');
        var batch = Math.Clamp(raw.BatchSize, 1, 512);
        var topN = Math.Clamp(raw.TopN, 1, 50);
        var threshold = double.IsNaN(raw.SimilarityThreshold) || double.IsInfinity(raw.SimilarityThreshold)
            ? EmbeddingSettings.Default.SimilarityThreshold
            : Math.Clamp(raw.SimilarityThreshold, 0d, 1d);
        var dimensions = raw.Dimensions is > 0 ? raw.Dimensions : null;

        return raw with
        {
            Provider = provider,
            Model = model,
            BaseUrl = baseUrl,
            BatchSize = batch,
            TopN = topN,
            SimilarityThreshold = threshold,
            Dimensions = dimensions,
        };
    }

    private static void SetIfPresent(IDictionary<string, string?> environment, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        environment[name] = value;
    }

    /// <summary>
    /// 先写 .tmp 再整体替换：断电或崩溃时宁可留下旧文件，也不要留下半截 JSON。
    /// </summary>
    internal static void WriteAtomic(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }
}
