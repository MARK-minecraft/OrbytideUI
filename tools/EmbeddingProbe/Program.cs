using System.Text;
using NativeAssistantPrototype;

/// <summary>
/// 工单 07 的自测。为“无 UI、无网络”设计：所有文件写在系统临时目录下的
/// order-07-selftest，跑完删除；唯一会碰网络的一项是故意连本机 1 端口，
/// 用它验证“连不上”也会被翻译成中文 Error 而不是抛异常。
/// </summary>
internal static class Program
{
    private const string Secret = "sk-order07-selftest-9f2c";

    private static int passed;
    private static readonly List<string> failures = [];

    private static async Task<int> Main()
    {
        // 刻意不改 Console.OutputEncoding：run-tests.ps1 用管道捕获输出并按系统代码页解码，
        // 子进程单方面改成 UTF-8 会让所有中文变成乱码（其它探针都不改，这里保持一致）。

        // 默认落在系统临时目录的 order-07-selftest；CI 或受限沙箱可以用环境变量换位置，
        // 但无论换到哪里都必须是临时目录，绝不写真实 dataRoot。
        var parent = Environment.GetEnvironmentVariable("ORDER07_PROBE_ROOT");
        if (string.IsNullOrWhiteSpace(parent)) parent = Path.Combine(Path.GetTempPath(), "order-07-selftest");
        // 每次运行一个独立叶子目录：上一次运行的残留（或沙箱里删不掉的目录）会让
        // "文件已存在 -> 不抛异常 -> 不记日志" 这类断言悄悄变红或变绿，结论就不能信了。
        var root = Path.Combine(parent, "run-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Reset(root);
            RunFingerprintTests(Path.Combine(root, "fingerprint"), Path.Combine(root, "config"));
            RunRebuildTests(Path.Combine(root, "rebuild"));
            RunVectorCacheTests(Path.Combine(root, "cache"));
            RunKeyTests(Path.Combine(root, "keys"));
            RunEnvironmentTests(Path.Combine(root, "env"));
            await RunDiagnosticsTests(Path.Combine(root, "diag"));
        }
        catch (Exception exception)
        {
            // 不把异常抛到顶层：未处理异常会挂住进程并锁住 exe，导致下一次构建失败。
            Console.WriteLine($"SETUP FAILED: {exception.GetType().Name}: {exception.Message}");
            Console.WriteLine(
                $"无法在临时目录 {root} 写文件。请在本机普通终端运行，或设置 " +
                "ORDER07_PROBE_ROOT 指向一个可写的临时目录后重试。");
            return 2;
        }
        finally
        {
            Cleanup(root);
        }

        Console.WriteLine();
        if (failures.Count == 0)
        {
            Console.WriteLine($"ALL PASS ({passed})");
            return 0;
        }

        // 失败项上面已经逐条打印；这里不再重复，免得 run-tests 的 FAIL 计数翻倍。
        Console.WriteLine($"FAILED ({failures.Count}/{passed + failures.Count})");
        return 1;
    }

    // ---- 3.2 指纹 -----------------------------------------------------------

    private static void RunFingerprintTests(string baseRoot, string configRoot)
    {
        var profile = new EmbeddingProfile(
            EmbeddingProviders.Native,
            EmbeddingProviders.DefaultNativeModel,
            null,
            EmbeddingProviders.Native,
            null,
            32);

        var baseline = EmbeddingFingerprint.Compute(profile, 1000, 200);
        Check("fingerprint: same input, same hash", baseline == EmbeddingFingerprint.Compute(profile, 1000, 200));
        Check("fingerprint: a different model changes the hash",
            baseline != EmbeddingFingerprint.Compute(profile with { Model = "Xenova/nomic-embed-text-v1" }, 1000, 200));
        Check("fingerprint: a different chunk size changes the hash", baseline != EmbeddingFingerprint.Compute(profile, 1200, 200));
        Check("fingerprint: a different overlap changes the hash", baseline != EmbeddingFingerprint.Compute(profile, 1000, 150));
        Check("fingerprint: 64 lowercase hex characters",
            baseline.Length == 64 && baseline.All(c => "0123456789abcdef".Contains(c)));

        var storeRoot = Path.Combine(baseRoot, "store");
        var store = new EmbeddingFingerprintStore(storeRoot);
        store.Record("demo", baseline, profile, 1000, 200, 100);

        var reopened = new EmbeddingFingerprintStore(storeRoot).Find("demo");
        Check("fingerprint: survives a round trip to disk",
            reopened is not null
            && reopened.Fingerprint == baseline
            && reopened.Provider == EmbeddingProviders.Native
            && reopened.Model == profile.Model
            && reopened.ChunkSize == 1000
            && reopened.ChunkOverlap == 200
            && reopened.VectorCount == 100);

        var corruptRoot = Path.Combine(baseRoot, "corrupt");
        var corruptPath = EmbeddingFingerprintStore.FilePath(corruptRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllText(corruptPath, "{ 这不是 JSON", new UTF8Encoding(false));

        PrototypeLog.Messages.Clear();
        var broken = new EmbeddingFingerprintStore(corruptRoot);
        Check("fingerprint: corrupt JSON degrades to empty without throwing", broken.Find("demo") is null);
        Check("fingerprint: corrupt JSON is reported in the log",
            PrototypeLog.Messages.Any(message => message.Contains("指纹") && message.Contains("损坏")));

        // 配置文件损坏同样只能降级，不能让设置页抛异常。
        var registry = new EmbeddingRegistry(configRoot);
        registry.Save(new EmbeddingSettings
        {
            Provider = EmbeddingProviders.Ollama,
            Model = "nomic-embed-text",
            BaseUrl = "http://127.0.0.1:11434",
        });
        File.WriteAllText(EmbeddingRegistry.ConfigPath(configRoot), "{ broken", new UTF8Encoding(false));

        PrototypeLog.Messages.Clear();
        var fallback = new EmbeddingRegistry(configRoot).Load();
        Check("config: corrupt JSON falls back to defaults",
            fallback.Provider == EmbeddingProviders.Native
            && fallback.Model == EmbeddingProviders.DefaultNativeModel);
        Check("config: the fallback is reported in the log",
            PrototypeLog.Messages.Any(message => message.Contains("嵌入配置") && message.Contains("回退")));
    }

    // ---- 3.2 NeedsRebuild + 3.3 计划 ----------------------------------------

    private static void RunRebuildTests(string root)
    {
        var profile = new EmbeddingProfile(
            EmbeddingProviders.Native,
            EmbeddingProviders.DefaultNativeModel,
            null,
            EmbeddingProviders.Native,
            null,
            32);
        var fingerprint = EmbeddingFingerprint.Compute(profile, 1000, 200);

        var store = new EmbeddingFingerprintStore(root);
        store.Record("ws", fingerprint, profile, 1000, 200, 100);

        Check("rebuild: matching state needs nothing",
            store.NeedsRebuild("ws", fingerprint, 101, profile, 1000, 200) is null);

        var modelProfile = profile with { Model = "Xenova/nomic-embed-text-v1" };
        var modelFingerprint = EmbeddingFingerprint.Compute(modelProfile, 1000, 200);
        Check("rebuild: a new model reports ModelChanged",
            store.NeedsRebuild("ws", modelFingerprint, 100, modelProfile, 1000, 200) == RebuildReason.ModelChanged);

        var chunkFingerprint = EmbeddingFingerprint.Compute(profile, 1200, 200);
        Check("rebuild: a new chunk size reports ChunkingChanged",
            store.NeedsRebuild("ws", chunkFingerprint, 100, profile, 1200, 200) == RebuildReason.ChunkingChanged);

        Check("rebuild: a vector-count gap reports VectorCountMismatch",
            store.NeedsRebuild("ws", fingerprint, 80, profile, 1000, 200) == RebuildReason.VectorCountMismatch);

        var urlProfile = profile with { BaseUrl = "http://127.0.0.1:9999" };
        var urlFingerprint = EmbeddingFingerprint.Compute(urlProfile, 1000, 200);
        Check("rebuild: a base-url change alone is Unknown",
            store.NeedsRebuild("ws", urlFingerprint, 100, urlProfile, 1000, 200) == RebuildReason.Unknown);

        Check("rebuild: no record yet means no rebuild",
            store.NeedsRebuild("absent", fingerprint, 0, profile, 1000, 200) is null);

        var documents = new[] { "custom-documents/a.json-aa.json", "custom-documents/b.json-bb.json", "custom-documents/c.json-cc.json" };

        var none = EmbeddingRebuild.Plan("ws", documents, 100, null);
        Check("plan: nothing to do is None",
            none.Mode == RebuildMode.None && none.ToReembed.Count == 0 && none.EstimatedBatches == 0);

        var full = EmbeddingRebuild.Plan("ws", documents, 100, RebuildReason.ModelChanged, batchSize: 2);
        Check("plan: a new model means a full rebuild",
            full.Mode == RebuildMode.Full
            && full.ToReembed.Count == 3
            && full.EstimatedBatches == 2
            && full.Explanation.Contains("模型"));

        var incremental = EmbeddingRebuild.Plan(
            "ws", documents, currentVectorCount: 4, reason: RebuildReason.VectorCountMismatch,
            batchSize: 2, expectedVectorCount: 6);
        Check("plan: a vector gap means the tail two documents",
            incremental.Mode == RebuildMode.Incremental
            && incremental.ToReembed.Count == 2
            && incremental.ToReembed[0].Contains("/b.json")
            && incremental.ToReembed[1].Contains("/c.json")
            && incremental.EstimatedBatches == 1);

        var unknown = EmbeddingRebuild.Plan("ws", documents, 100, RebuildReason.Unknown, batchSize: 4);
        Check("plan: an unknown cause rebuilds everything",
            unknown.Mode == RebuildMode.Full && unknown.ToReembed.Count == 3 && unknown.EstimatedBatches == 1);
    }

    // ---- 3.1 密钥 -----------------------------------------------------------

    /// <summary>
    /// 重建能不能真的"重来一遍"，取决于两件容易被忽略的事：
    ///  1) 向量缓存的文件名必须与上游逐字一致——算错了，清理会静默无效，重建复用旧模型的
    ///     向量却报告成功（参考值是用上游同一个 uuid 库算出来的）；
    ///  2) 容差不能把"整库被清空"当成正常误差。
    /// </summary>
    private static void RunVectorCacheTests(string root)
    {
        // 参考值来自上游：node -e "const {v5}=require('uuid'); v5('custom-documents/x.json', v5.URL)"
        Check("cache: the file name matches upstream for an ascii location",
            EmbeddingVectorCache.FileNameFor("custom-documents/x.json") == "f871c51d-5a12-53ff-94f5-acb445a25831.json");
        Check("cache: the file name matches upstream for a chinese location",
            EmbeddingVectorCache.FileNameFor("custom-documents/中文 文件.pdf-hash.json") == "fe27009f-2e79-58db-b13e-b8a894f4ddf9.json");
        Check("cache: two different documents never share a file",
            EmbeddingVectorCache.FileNameFor("custom-documents/a.json") != EmbeddingVectorCache.FileNameFor("custom-documents/b.json"));

        var directory = EmbeddingVectorCache.Directory(root);
        Directory.CreateDirectory(directory);
        var victim = Path.Combine(directory, EmbeddingVectorCache.FileNameFor("custom-documents/a.json"));
        var bystander = Path.Combine(directory, EmbeddingVectorCache.FileNameFor("custom-documents/b.json"));
        File.WriteAllText(victim, "{}");
        File.WriteAllText(bystander, "{}");

        Check("cache: purging reports what it removed",
            EmbeddingVectorCache.Purge(root, ["custom-documents/a.json"]) == 1);
        Check("cache: the named document's cache is gone", !File.Exists(victim));
        Check("cache: another workspace's cache is left alone", File.Exists(bystander));
        Check("cache: a location with no cache is not an error",
            EmbeddingVectorCache.Purge(root, ["custom-documents/never-seen.json"]) == 0);
        Check("cache: counting sees what is still there", EmbeddingVectorCache.Count(root) == 1);
        Check("cache: purging a root that has no cache folder is harmless",
            EmbeddingVectorCache.Purge(Path.Combine(root, "no-such-root"), ["custom-documents/a.json"]) == 0);

        // 容差：只有"少几个"才是正常误差，0 个向量必须报出来。
        var profile = new EmbeddingProfile(
            EmbeddingProviders.Native,
            EmbeddingProviders.DefaultNativeModel,
            null,
            EmbeddingProviders.Native,
            null,
            32);
        var fingerprint = EmbeddingFingerprint.Compute(profile, 1000, 200);
        var store = new EmbeddingFingerprintStore(Path.Combine(root, "tolerance"));
        store.Record("ws", fingerprint, profile, 1000, 200, 2);
        Check("tolerance: an emptied index is not a rounding error",
            store.NeedsRebuild("ws", fingerprint, 0, profile, 1000, 200) == RebuildReason.VectorCountMismatch);

        store.Record("big", fingerprint, profile, 1000, 200, 100);
        Check("tolerance: a couple of missing vectors stays quiet",
            store.NeedsRebuild("big", fingerprint, 98, profile, 1000, 200) is null);

        // 分块=上游默认（0）：不能编一个数字，否则每次记录都与真实配置无关。
        var auto = EmbeddingFingerprint.Compute(profile, EmbeddingFingerprint.UpstreamDefaultChunkSize, 20);
        Check("chunking: auto is stable",
            auto == EmbeddingFingerprint.Compute(profile, EmbeddingFingerprint.UpstreamDefaultChunkSize, 20));
        Check("chunking: auto is not a hard-coded number",
            auto != EmbeddingFingerprint.Compute(profile, 1000, 20));
        Check("chunking: overlap still matters when the size is auto",
            auto != EmbeddingFingerprint.Compute(profile, EmbeddingFingerprint.UpstreamDefaultChunkSize, 30));

        store.Record("auto", auto, profile, EmbeddingFingerprint.UpstreamDefaultChunkSize, 20, 10);
        Check("chunking: auto survives a round trip without becoming 1",
            store.Find("auto")?.ChunkSize == EmbeddingFingerprint.UpstreamDefaultChunkSize);
        Check("chunking: a recorded auto does not look like a chunk change",
            store.NeedsRebuild("auto", auto, 10, profile, EmbeddingFingerprint.UpstreamDefaultChunkSize, 20) is null);
        Check("chunking: a real chunk size after auto is a change",
            store.NeedsRebuild("auto", EmbeddingFingerprint.Compute(profile, 1000, 20), 10, profile, 1000, 20)
                == RebuildReason.ChunkingChanged);
    }

    private static void RunKeyTests(string root)
    {
        var registry = new EmbeddingRegistry(root);
        PrototypeLog.Messages.Clear();
        registry.SaveKey("openai", Secret);

        var path = EmbeddingRegistry.KeyPath(root, "openai");
        Check("key: the file exists after saving", File.Exists(path));

        var bytes = File.ReadAllBytes(path);
        Check("key: the file does not hold the plaintext",
            !ContainsSequence(bytes, Encoding.UTF8.GetBytes(Secret))
            && !ContainsSequence(bytes, Encoding.Unicode.GetBytes(Secret)));
        Check("key: the file name carries the provider only", Path.GetFileName(path) == "openai.bin");
        Check("key: HasKey answers true", registry.HasKey("openai"));

        registry.ClearKey("openai");
        Check("key: clearing removes the file and HasKey turns false",
            !File.Exists(path) && !registry.HasKey("openai"));
        Check("key: no log line ever contains the plaintext",
            PrototypeLog.Messages.All(message => !message.Contains(Secret, StringComparison.Ordinal)));
    }

    // ---- 3.1 环境变量 -------------------------------------------------------

    private static void RunEnvironmentTests(string root)
    {
        var registry = new EmbeddingRegistry(root);
        registry.SaveKey("openai", Secret);

        registry.Save(new EmbeddingSettings
        {
            Provider = EmbeddingProviders.Native,
            Model = EmbeddingProviders.DefaultNativeModel,
            BatchSize = 64,
        });

        // 既有一个未知键，也有一个我们管的旧值：前者必须留下，后者必须更新。
        var nativeEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["UNRELATED"] = "keep",
            ["EMBEDDING_MODEL_PREF"] = "stale-model",
        };
        registry.ApplyToEnvironment(nativeEnvironment);

        Check("env: native selects the native engine", nativeEnvironment["EMBEDDING_ENGINE"] == EmbeddingProviders.Native);
        Check("env: the model overrides a stale value", nativeEnvironment["EMBEDDING_MODEL_PREF"] == EmbeddingProviders.DefaultNativeModel);
        Check("env: unrelated variables are left alone",
            nativeEnvironment.TryGetValue("UNRELATED", out var unrelated) && unrelated == "keep");
        Check("env: empty values are never written",
            nativeEnvironment.Values.All(value => !string.IsNullOrWhiteSpace(value)));

        registry.Save(new EmbeddingSettings
        {
            Provider = EmbeddingProviders.Ollama,
            Model = "nomic-embed-text",
            BaseUrl = null,
            BatchSize = 8,
        });
        var ollamaEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["UNRELATED"] = "keep",
        };
        registry.ApplyToEnvironment(ollamaEnvironment);
        Check("env: ollama without a base path writes no empty value",
            !ollamaEnvironment.ContainsKey("EMBEDDING_BASE_PATH"));
        Check("env: ollama writes its batch size",
            ollamaEnvironment["OLLAMA_EMBEDDING_BATCH_SIZE"] == "8");
        Check("env: ollama sets every variable it needs",
            ollamaEnvironment.Values.All(value => !string.IsNullOrWhiteSpace(value)));

        registry.Save(new EmbeddingSettings
        {
            Provider = EmbeddingProviders.OpenAi,
            Model = "text-embedding-3-small",
            BaseUrl = null,
        });
        var openAiEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        registry.ApplyToEnvironment(openAiEnvironment);
        Check("env: openai without a base url uses the openai engine",
            openAiEnvironment["EMBEDDING_ENGINE"] == EmbeddingProviders.OpenAi);
        Check("env: the openai key travels as OPEN_AI_KEY",
            openAiEnvironment.TryGetValue("OPEN_AI_KEY", out var openAiKey) && openAiKey == Secret);

        registry.Save(new EmbeddingSettings
        {
            Provider = EmbeddingProviders.OpenAi,
            Model = "text-embedding-3-small",
            BaseUrl = "https://compat.example.invalid/v1/",
        });
        var genericEnvironment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OPEN_AI_KEY"] = "chat-key-must-survive",
        };
        registry.ApplyToEnvironment(genericEnvironment);
        Check("env: a custom base url switches to generic-openai",
            genericEnvironment["EMBEDDING_ENGINE"] == "generic-openai"
            && genericEnvironment["EMBEDDING_BASE_PATH"] == "https://compat.example.invalid/v1");
        Check("env: generic uses its own key slot, leaving the chat key alone",
            genericEnvironment["GENERIC_OPEN_AI_EMBEDDING_API_KEY"] == Secret
            && genericEnvironment["OPEN_AI_KEY"] == "chat-key-must-survive");
        Check("env: generic sets every variable it needs",
            genericEnvironment.Values.All(value => !string.IsNullOrWhiteSpace(value)));
    }

    // ---- 3.4 诊断 -----------------------------------------------------------

    private static async Task RunDiagnosticsTests(string root)
    {
        var missingProfile = new EmbeddingProfile(
            EmbeddingProviders.Native,
            "Xenova/order-07-missing-model",
            null,
            EmbeddingProviders.Native,
            null,
            32);
        var missing = await new EmbeddingDiagnostics(Path.Combine(root, "missing"))
            .RunAsync(missingProfile, CancellationToken.None);
        Check("diagnostics: a missing model reports ModelPresent=false", !missing.ModelPresent);
        Check("diagnostics: a missing model gives an actionable error",
            missing.Error is not null && missing.Error.Contains("模型"));
        Check("diagnostics: native is always reachable", missing.Reachable);

        var presentRoot = Path.Combine(root, "present");
        var resources = Path.Combine(presentRoot, "resources");
        var modelDirectory = Path.Combine(resources, "models", "Xenova", "all-MiniLM-L6-v2", "onnx");
        Directory.CreateDirectory(modelDirectory);
        File.WriteAllBytes(Path.Combine(modelDirectory, "model_quantized.onnx"), new byte[] { 1, 2, 3, 4, 5 });

        var previous = Environment.GetEnvironmentVariable("ORBYTIDE_RESOURCE_ROOT");
        Environment.SetEnvironmentVariable("ORBYTIDE_RESOURCE_ROOT", resources);
        try
        {
            var healthyProfile = new EmbeddingProfile(
                EmbeddingProviders.Native,
                EmbeddingProviders.DefaultNativeModel,
                null,
                EmbeddingProviders.Native,
                null,
                32);
            var healthy = await new EmbeddingDiagnostics(presentRoot)
                .RunAsync(healthyProfile, CancellationToken.None);
            Check("diagnostics: a local model reports ModelPresent=true", healthy.ModelPresent);
            Check("diagnostics: a local model is reachable with no error",
                healthy.Reachable && healthy.Error is null);
            Check("diagnostics: the cache size is reported", healthy.CacheBytes > 0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORBYTIDE_RESOURCE_ROOT", previous);
        }

        // 本机 1 端口必然拒绝：用它验证“连不上”被翻译成 Error，而不是异常或密钥泄露。
        var downRoot = Path.Combine(root, "down");
        new EmbeddingRegistry(downRoot).SaveKey(EmbeddingProviders.Ollama, Secret);
        var downProfile = new EmbeddingProfile(
            EmbeddingProviders.Ollama,
            "nomic-embed-text",
            "http://127.0.0.1:1",
            EmbeddingProviders.Ollama,
            null,
            32);
        var down = await new EmbeddingDiagnostics(downRoot).RunAsync(downProfile, CancellationToken.None);
        Check("diagnostics: an unreachable host returns an error instead of throwing",
            !down.Reachable && down.Error is not null);
        Check("diagnostics: the error never contains the key",
            down.Error is not null && !down.Error.Contains(Secret, StringComparison.Ordinal));
        Check("diagnostics: a saved key is still reported when the host is down", down.KeyPresent);
    }

    // ---- 基础设施 -----------------------------------------------------------

    private static void Check(string name, bool condition)
    {
        if (condition)
        {
            passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        else
        {
            failures.Add(name);
            Console.WriteLine($"  FAIL  {name}");
        }
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return false;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    private static void Reset(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);
    }

    private static void Cleanup(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch
        {
            // 清理失败不影响结论；残留文件都在系统临时目录内，下次运行会先 Reset。
        }
    }
}

/// <summary>
/// 仓库里的 PrototypeLog 会把消息写进应用日志目录，探针没有那一层；
/// 这里只保留消息，便于断言“日志里没有明文密钥”。
/// </summary>
internal static class PrototypeLog
{
    public static List<string> Messages { get; } = [];

    public static void Write(string message) => Messages.Add(message);
}
