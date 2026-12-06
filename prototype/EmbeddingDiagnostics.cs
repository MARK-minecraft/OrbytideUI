using System.Diagnostics;
using System.Globalization;

namespace NativeAssistantPrototype;

/// <summary>
/// 诊断结果。Error 为空表示没发现问题；有值时它已经是“用户能照做的事”，
/// 不是 .NET 原始异常文本，也绝不会包含 API Key。
/// </summary>
public sealed record EmbeddingDiagnosticsResult(
    string Provider,
    string Model,
    bool ModelPresent,
    long CacheBytes,
    bool KeyPresent,
    bool Reachable,
    long LatencyMs,
    string? Error);

/// <summary>
/// 设置页“检测嵌入”按钮背后的逻辑：模型在不在、密钥有没有、服务通不通、占了多少磁盘。
/// 每一项都单独兜底，任何一步失败都只降级成 Error 文案，不影响其余字段可用。
/// </summary>
public sealed class EmbeddingDiagnostics
{
    /// <summary>探测等待上限。设置页不能因为一个黑洞地址卡住整个界面。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    // 共享一个 HttpClient：诊断可能被连续点击，反复 new 会耗尽端口。
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly string dataRoot;
    private readonly HttpClient client;

    public EmbeddingDiagnostics(string dataRoot, HttpClient? httpClient = null)
    {
        this.dataRoot = Path.GetFullPath(dataRoot);
        client = httpClient ?? SharedClient;
    }

    public async Task<EmbeddingDiagnosticsResult> RunAsync(EmbeddingProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var provider = EmbeddingProviders.Normalize(profile.Provider);
        var model = string.IsNullOrWhiteSpace(profile.Model)
            ? EmbeddingProviders.DefaultModelFor(provider)
            : profile.Model.Trim();

        var modelPresent = false;
        long cacheBytes = 0;
        var keyPresent = false;
        var reachable = false;
        long latency = 0;
        string? error = null;

        try
        {
            var registry = new EmbeddingRegistry(dataRoot);
            if (provider == EmbeddingProviders.Native)
            {
                // native 不需要网络，也不需要密钥；能不能用只取决于本地权重。
                keyPresent = true;
                var modelDirectory = ModelDirectory(model);
                modelPresent = ContainsOnnx(modelDirectory);
                cacheBytes = DirectoryBytes(modelDirectory);
                reachable = true;

                if (!modelPresent)
                {
                    error = $"未找到本地模型权重 {model}。请检查 {ResourceRoot.Models(dataRoot)} 下是否有该模型目录，" +
                            "或在设置页重新选择模型后让它重新下载。";
                }
            }
            else
            {
                keyPresent = registry.HasKey(provider);
                var baseUrl = ResolveBaseUrl(provider, profile.BaseUrl);
                var probe = await ProbeAsync(baseUrl, cancellationToken);
                reachable = probe.Reachable;
                latency = probe.ElapsedMs;

                // 云端/局域网模型没有本地权重文件；这里用“服务可达且模型名非空”代表就绪。
                modelPresent = reachable && model.Length > 0;

                if (!reachable)
                {
                    error = provider == EmbeddingProviders.Ollama
                        ? $"无法连接 {baseUrl}。请确认 Ollama 已启动并监听该地址，或在设置页修改嵌入地址。"
                        : $"无法连接 {baseUrl}。请检查网络、代理与该 OpenAI 兼容服务的地址后重试。";
                }
                else if (!keyPresent && provider == EmbeddingProviders.OpenAi)
                {
                    error = "尚未保存 OpenAI 嵌入密钥。请先在设置页填写密钥再检测。";
                }
            }
        }
        catch (OperationCanceledException)
        {
            error = "检测已取消，可稍后重试。";
        }
        catch (Exception exception)
        {
            // 只写类型不写 Message：异常文本可能夹带 URL 或本地路径，对用户没有帮助。
            PrototypeLog.Write($"嵌入诊断失败（{provider}，{exception.GetType().Name}）。");
            error = "检测未能完成。请确认数据目录可写、网络可用后重试；如需上报，请附上最近的日志。";
        }

        return new EmbeddingDiagnosticsResult(
            provider, model, modelPresent, cacheBytes, keyPresent, reachable, latency, error);
    }

    /// <summary>模型按“/”分段落在缓存目录下（上游 native/index.js 的 modelPath 也是这么拼的）。</summary>
    public string ModelDirectory(string model)
    {
        var segments = model
            .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != "." && segment != "..")
            .ToArray();
        return Path.Combine(ResourceRoot.Models(dataRoot), Path.Combine(segments));
    }

    private static bool ContainsOnnx(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return false;
            return Directory.EnumerateFiles(directory, "*.onnx", SearchOption.AllDirectories).Any();
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"检查模型权重失败（{exception.GetType().Name}）。");
            return false;
        }
    }

    private static long DirectoryBytes(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return 0;
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                total += new FileInfo(file).Length;
            }
            return total;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"统计模型缓存大小失败（{exception.GetType().Name}）。");
            return 0;
        }
    }

    private static string ResolveBaseUrl(string provider, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim().TrimEnd('/');
        return provider == EmbeddingProviders.Ollama
            ? "http://127.0.0.1:11434"
            : "https://api.openai.com/v1";
    }

    /// <summary>
    /// 轻量探测：只发一个不鉴权的 GET。401/404 也算“在线”，因为我们要确认的是
    /// “地址后面有服务”，而不是“密钥对”。刻意不带 Authorization：诊断不该把密钥
    /// 发往用户随手填的地址。
    /// </summary>
    private async Task<(bool Reachable, long ElapsedMs)> ProbeAsync(string baseUrl, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl);
            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return (true, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 仅探测超时：当作不可达，但不把取消当成用户取消。
            return (false, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"嵌入地址探测失败（{exception.GetType().Name}）。");
            return (false, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            stopwatch.Stop();
        }
    }

    /// <summary>给设置页显示用的人类可读大小，避免界面自己再写一次换算。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        double value = bytes;
        string[] units = { "KB", "MB", "GB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString("0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
