using System.Diagnostics;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// Providers, models and the settings payload the UI renders.
/// </summary>
public sealed partial class MainWindow
{
    private async Task RefreshLocalModelsAsync()
    {
        var connection = settings.Connections.FirstOrDefault(item => item.IsLocal);
        if (connection is null)
        {
            return;
        }

        try
        {
            using var client = new OllamaClient(connection.BaseUrl);
            var names = await client.GetModelNamesAsync(CancellationToken.None);
            installedModels = names;
            var existing = connection.Models.ToDictionary(model => model.Id, StringComparer.OrdinalIgnoreCase);
            var merged = new List<ModelConnection>(names.Count);
            foreach (var name in names)
            {
                if (existing.TryGetValue(name, out var saved))
                {
                    merged.Add(saved);
                    continue;
                }

                var created = new ModelConnection { Id = name, Name = name, PriceSource = "local" };
                if (catalog.TryFind(name, out var entry) && entry.MaxInputTokens > 0)
                {
                    created.MaxInputTokens = entry.MaxInputTokens;
                    created.MaxOutputTokens = entry.MaxOutputTokens;
                }

                merged.Add(created);
            }

            // Keep saved entries that the server no longer reports so a stopped model is not lost.
            foreach (var model in connection.Models.Where(model => names.All(name =>
                         !string.Equals(name, model.Id, StringComparison.OrdinalIgnoreCase))))
            {
                merged.Add(model);
            }

            connection.Models = merged;
            localConnected = true;
            localError = null;
        }
        catch (Exception exception)
        {
            localConnected = false;
            localError = exception.Message;
            PrototypeLog.Write($"Refreshing local Ollama models failed: {exception.Message}");
        }

        EnsureSelection();
    }

    private async Task DiscoverModelsAsync()
    {
        Send("models.discovering", new { });

        // Local Ollama first: /model should always pick up freshly pulled models.
        await RefreshLocalModelsAsync();

        var remote = settings.Connections
            .Where(connection => !connection.IsLocal
                && (!string.IsNullOrWhiteSpace(connection.BaseUrl)
                    || connection.Models.Any(model => !string.IsNullOrWhiteSpace(model.Url))))
            .ToArray();
        var discovered = await Task.WhenAll(remote.Select(DiscoverProviderAsync));

        var added = 0;
        var providers = new List<object>(discovered.Length);
        foreach (var result in discovered)
        {
            var count = result.Ids.Count;
            if (result.Error is null)
            {
                var known = result.Provider.Models
                    .Select(model => model.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var id in result.Ids)
                {
                    if (!known.Add(id))
                    {
                        continue;
                    }

                    result.Provider.Models.Add(CreateDiscoveredModel(id));
                    added++;
                }
            }

            providers.Add(new
            {
                id = result.Provider.Id,
                name = result.Provider.Name,
                count,
                error = result.Error
            });
        }

        EnsureSelection();
        var saveError = settingsStore.TrySave(settings);
        Send("models.discovered", new
        {
            added,
            providers,
            warning = saveError,
            local = new { connected = localConnected, error = localError, count = installedModels.Count }
        });
        SendSettingsState();
    }

    private async Task<(ProviderConnection Provider, IReadOnlyList<string> Ids, string? Error)> DiscoverProviderAsync(
        ProviderConnection connection)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var ids = await OpenAiCompatibleClient.ListModelsAsync(
                connection.BaseUrl,
                connection.Models.FirstOrDefault()?.Url,
                connection.ApiKey,
                cancellation.Token);
            return (connection, ids, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            PrototypeLog.Write($"Listing models for {connection.Name} failed: {exception.Message}");
            return (connection, [], exception.Message);
        }
        catch (OperationCanceledException)
        {
            return (connection, [], "获取超时（20 秒）");
        }
    }

    private ModelConnection CreateDiscoveredModel(string id)
    {
        var model = new ModelConnection { Id = id, Name = id };
        if (!catalog.TryFind(id, out var entry))
        {
            return model;
        }

        model.MaxInputTokens = entry.MaxInputTokens;
        model.MaxOutputTokens = entry.MaxOutputTokens;
        model.InputPricePerMTok = entry.InputPerMTok;
        model.OutputPricePerMTok = entry.OutputPerMTok;
        model.CacheReadPricePerMTok = entry.CacheReadPerMTok;
        model.CacheWritePricePerMTok = entry.CacheWritePerMTok;
        model.ToolCalling = entry.SupportsToolCalling;
        model.Vision = entry.SupportsVision;
        model.PriceSource = "litellm";
        return model;
    }

    private void SelectModel(string connectionId, string modelId)
    {
        var connection = settings.FindConnection(connectionId) ?? settings.GetSelectedConnection();
        var model = connection.Models.FirstOrDefault(item =>
                        string.Equals(item.Id, modelId, StringComparison.OrdinalIgnoreCase))
                    ?? connection.Models.FirstOrDefault();
        if (model is null)
        {
            Send("error", new { message = "该模型未安装或服务尚未连接。" });
            return;
        }

        settings.SelectedConnectionId = connection.Id;
        settings.SelectedModelId = model.Id;
        var saveError = settingsStore.TrySave(settings);
        if (saveError is not null)
        {
            PrototypeLog.Write($"Saving the selected model failed: {saveError}");
        }

        // Deliberately no SendSettingsState() here. A provider can hold hundreds of models
        // (the current profile has 600), so the full snapshot is hundreds of kilobytes; the
        // web view then rebuilds every settings row on its UI thread while a streamed answer
        // is still arriving, which stalls the stream. The switch only needs the new ids.
        Send("model.selected", new
        {
            connectionId = connection.Id,
            connectionName = connection.Name,
            model = model.Id,
            modelName = model.DisplayName,
            maxInputTokens = TokenBudget.ContextFor(model.MaxInputTokens, out var estimated),
            budgetEstimated = estimated,
            maxOutputTokens = model.MaxOutputTokens,
            generating = generationCancellation is not null
        });
    }

    private void SaveProvider(JsonElement message)
    {
        if (!message.TryGetProperty("provider", out var providerElement)
            || providerElement.ValueKind != JsonValueKind.Object)
        {
            Send("settings.error", new { message = "服务商数据格式不正确。" });
            return;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<ProviderPayload>(providerElement.GetRawText(), PayloadOptions)
                          ?? throw new InvalidDataException("服务商数据为空。");
            var name = payload.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new InvalidDataException("请填写显示名称。");
            }

            var existing = string.IsNullOrWhiteSpace(payload.Id)
                ? null
                : settings.Connections.FirstOrDefault(item =>
                    string.Equals(item.Id, payload.Id, StringComparison.OrdinalIgnoreCase));
            var isLocal = existing?.IsLocal
                          ?? string.Equals(payload.Vendor, "ollama", StringComparison.OrdinalIgnoreCase);

            var baseUrl = payload.BaseUrl?.Trim() ?? string.Empty;
            if (baseUrl.Length == 0 && !isLocal && existing is not null)
            {
                throw new InvalidDataException("请填写 API 地址。");
            }

            if (baseUrl.Length > 0)
            {
                OpenAiCompatibleClient.ValidateBaseUrl(baseUrl);
            }

            var models = new List<ModelConnection>();
            foreach (var model in payload.Models ?? [])
            {
                var id = model.Id?.Trim() ?? string.Empty;
                if (id.Length == 0)
                {
                    continue;
                }

                var existingModel = existing?.Models.FirstOrDefault(item =>
                    string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                var url = model.Url?.Trim() ?? string.Empty;
                if (url.Length > 0)
                {
                    OpenAiCompatibleClient.ParseCompletionUrl(url);
                }

                models.Add(new ModelConnection
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(model.Name) ? id : model.Name.Trim(),
                    Url = url,
                    ToolCalling = model.ToolCalling,
                    Vision = model.Vision,
                    MaxInputTokens = model.MaxInputTokens > 0 ? model.MaxInputTokens : existingModel?.MaxInputTokens ?? 0,
                    MaxOutputTokens = model.MaxOutputTokens > 0 ? model.MaxOutputTokens : existingModel?.MaxOutputTokens ?? 0,
                    InputPricePerMTok = model.InputPricePerMTok > 0 ? model.InputPricePerMTok : existingModel?.InputPricePerMTok ?? 0,
                    OutputPricePerMTok = model.OutputPricePerMTok > 0 ? model.OutputPricePerMTok : existingModel?.OutputPricePerMTok ?? 0,
                    CacheReadPricePerMTok = model.CacheReadPricePerMTok > 0 ? model.CacheReadPricePerMTok : existingModel?.CacheReadPricePerMTok ?? 0,
                    CacheWritePricePerMTok = model.CacheWritePricePerMTok > 0 ? model.CacheWritePricePerMTok : existingModel?.CacheWritePricePerMTok ?? 0,
                    PriceSource = existingModel?.PriceSource ?? string.Empty
                });
            }

            if (models.Count == 0 && isLocal)
            {
                models = existing?.Models ?? [];
            }

            // An empty API key input keeps the saved key, matching the settings sheet hint.
            var apiKey = payload.ApiKey?.Trim() ?? string.Empty;
            if (apiKey.Length == 0)
            {
                apiKey = existing?.ApiKey ?? string.Empty;
            }

            var createdId = (string?)null;
            if (existing is null)
            {
                var created = new ProviderConnection
                {
                    Id = string.IsNullOrWhiteSpace(payload.Id) ? Guid.NewGuid().ToString("N") : payload.Id!,
                    Name = name,
                    Vendor = string.IsNullOrWhiteSpace(payload.Vendor) ? "customendpoint" : payload.Vendor!.Trim(),
                    ApiType = string.IsNullOrWhiteSpace(payload.ApiType) ? "chat-completions" : payload.ApiType!.Trim(),
                    BaseUrl = baseUrl,
                    ApiKey = apiKey,
                    Models = models
                };
                settings.Connections.Add(created);
                createdId = created.Id;
                if (string.IsNullOrEmpty(settings.SelectedModelId))
                {
                    settings.SelectedConnectionId = created.Id;
                    settings.SelectedModelId = created.Models.FirstOrDefault()?.Id ?? string.Empty;
                }
            }
            else
            {
                existing.Name = name;
                existing.Vendor = isLocal ? "ollama" : string.IsNullOrWhiteSpace(payload.Vendor) ? existing.Vendor : payload.Vendor!.Trim();
                existing.ApiType = string.IsNullOrWhiteSpace(payload.ApiType) ? existing.ApiType : payload.ApiType!.Trim();
                existing.BaseUrl = baseUrl;
                existing.ApiKey = apiKey;
                if (models.Count > 0 || !isLocal)
                {
                    existing.Models = models;
                }
            }

            if (!isLocal)
            {
                catalog.ApplyTo(settings);
            }

            EnsureSelection();
            var saveError = settingsStore.TrySave(settings);
            if (saveError is not null)
            {
                throw new InvalidOperationException($"保存设置失败：{saveError}");
            }

            Send("settings.saved", new
            {
                message = createdId is null ? $"已保存 {name}。" : $"已添加 {name}，请继续填写密钥与模型。",
                editId = createdId
            });
            SendSettingsState();
        }
        catch (Exception exception)
        {
            Send("settings.error", new { message = exception.Message });
        }
    }

    private void AddPreset(string name)
    {
        try
        {
            var preset = ServicePresets.Find(name)
                         ?? throw new InvalidDataException("未知的服务预设。");
            if (settings.Connections.Any(connection =>
                    string.Equals(connection.Name, preset.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"{preset.Name} 已经在列表中了。");
            }

            var connection = ServicePresets.ToConnection(preset);
            settings.Connections.Add(connection);
            catalog.ApplyTo(settings);
            var saveError = settingsStore.TrySave(settings);
            if (saveError is not null)
            {
                throw new InvalidOperationException(saveError);
            }

            Send("settings.saved", new
            {
                message = $"已添加 {preset.Name}，请填写 API 密钥。",
                editId = connection.Id
            });
            SendSettingsState();
        }
        catch (Exception exception)
        {
            Send("settings.error", new { message = exception.Message });
        }
    }

    private void DeleteProvider(string id)
    {        var connection = settings.FindConnection(id);
        if (connection is null)
        {
            Send("settings.error", new { message = "该服务商不存在。" });
            return;
        }

        if (connection.IsLocal)
        {
            Send("settings.error", new { message = "本地 Ollama 服务不能删除。" });
            return;
        }

        settings.Connections.Remove(connection);
        EnsureSelection();
        var saveError = settingsStore.TrySave(settings);
        if (saveError is not null)
        {
            Send("settings.error", new { message = saveError });
            return;
        }

        Send("settings.saved", new { message = $"已删除 {connection.Name}。" });
        SendSettingsState();
    }

    private async Task SyncCatalogAsync()
    {
        Send("catalog.syncing", new { });
        try
        {
            var count = await catalog.SyncAsync(
                CancellationToken.None,
                message => Send("catalog.progress", new { message }));
            var updated = catalog.ApplyTo(settings);
            await RefreshLocalModelsAsync();
            var saveError = settingsStore.TrySave(settings);
            Send("catalog.synced", new
            {
                count,
                updated,
                source = catalog.Source,
                syncedAt = catalog.SyncedAt?.ToString("yyyy-MM-dd HH:mm"),
                warning = saveError
            });
            SendSettingsState();
        }
        catch (Exception exception)
        {
            Send("catalog.error", new { message = exception.Message });
        }
    }

    /* ---------- 代理（sing-box 独立进程） ---------- */

    private void SendSettingsState() => Send("settings.state", new
    {
        providers = settings.Connections.Select(ProviderPayloadFor).ToArray(),
        selectedConnectionId = settings.SelectedConnectionId,
        selectedModelId = settings.SelectedModelId,
        local = new { connected = localConnected, error = localError, count = installedModels.Count },
        catalog = CatalogPayload(),
        permissionConfirm = FeatureFlags.Current.PermissionConfirm,
        developerMode = FeatureFlags.Current.DeveloperMode,
        approvedTools = permissions.Permanent.ToArray(),
        // 通用设置里要显示"当前版本"。取程序集版本，取不到就说明这是本地构建。
        version = AppVersion(),
        // 聊天引擎：默认原生流式；dsh 只在 Agent/搜索里可选，且必须真的有运行时。
        // 这三项一起发，是为了让界面能说"为什么不能用"，而不是只放一个点不动的开关。
        chatEngine = FeatureFlags.Current.ChatEngine,
        dsh = DshStatusPayload()
    });

    private object DshStatusPayload()
    {
        var runtime = Dsh.Locate();
        return new
        {
            available = runtime.Available,
            reason = runtime.Reason,
            root = runtime.Root,
            patch = runtime.PatchPath,
            // 读版本要起一个 node 进程（约 40ms），设置页刷新不频繁，代价可以接受；
            // 不可用时留空，界面就不会显示一个假的版本号。
            node = runtime.Available ? Dsh.NodeVersion(runtime) : string.Empty
        };
    }

    private static string AppVersion()
    {
        try
        {
            var assembly = typeof(MainWindow).Assembly;
            var informational = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational)) return informational.Split('+')[0];
            return assembly.GetName().Version?.ToString(3) ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 选择 Agent/搜索用哪个引擎。切换前先看运行时在不在：把用户切到一个永远报错的引擎上，
    /// 比不让切更糟。拒绝时给出缺什么、放哪里，并且状态保持不变。
    /// </summary>
    private void SetChatEngine(string engine)
    {
        var wanted = string.Equals(engine, "dsh", StringComparison.OrdinalIgnoreCase) ? "dsh" : "native";
        if (wanted == "dsh")
        {
            var runtime = Dsh.Locate();
            if (!runtime.Available)
            {
                Send("settings.error", new { message = runtime.Reason });
                SendSettingsState();
                return;
            }
        }

        settings.Features ??= new FeatureFlags();
        settings.Features.ChatEngine = wanted;
        FeatureFlags.Apply(settings.Features);
        var saveError = settingsStore.TrySave(settings);
        if (!string.IsNullOrWhiteSpace(saveError))
        {
            Send("settings.error", new { message = saveError });
            return;
        }

        SendSettingsState();
        Send("settings.saved", new { message = wanted == "dsh" ? "Agent 与搜索改用 DeepSeek Harness" : "已改回原生流式引擎" });
    }

    /// <summary>
    /// Developer mode is a display switch, not a capability: it only reveals numbers the host
    /// already computes (rates, token counts, model host, retrieval scores). It is stored with
    /// the other features so it survives a restart and can be turned off by editing one file.
    /// </summary>
    private void SetDeveloperMode(bool enabled)
    {
        settings.Features ??= new FeatureFlags();
        settings.Features.DeveloperMode = enabled;
        FeatureFlags.Apply(settings.Features);
        var saveError = settingsStore.TrySave(settings);
        if (!string.IsNullOrWhiteSpace(saveError))
        {
            Send("settings.error", new { message = saveError });
            return;
        }
        Send("settings.saved", new { message = enabled ? "已开启开发者模式。" : "已关闭开发者模式。" });
        SendSettingsState();
    }

    /* ---------- 资源目录（IDE 包 + 嵌入模型） ---------- */

    /// <summary>
    /// The one folder that holds the two large downloads. The page needs to show where it is,
    /// how big it has grown and whether it is writable, because "为什么又下载了 23 MB" is not
    /// answerable from a log file the user never opens.
    /// </summary>
    private void SendResourceState()
    {
        var root = ResourceRoot.Resolve(dataRoot);
        Send("settings.resources", new
        {
            ok = true,
            root,
            defaultRoot = Path.Combine(dataRoot, "resources"),
            origin = ResourceRoot.Origin(dataRoot),
            writable = DataRoot.IsWritable(root),
            ideBytes = FolderBytes(ResourceRoot.IdeBundle(dataRoot)),
            modelBytes = FolderBytes(ResourceRoot.Models(dataRoot))
        });
    }

    private void SaveResourceRoot(string? root)
    {
        try
        {
            var applied = ResourceRoot.Save(dataRoot, root);
            if (!DataRoot.IsWritable(applied))
            {
                Send("settings.error", new { message = $"这个目录不可写：{applied}" });
                return;
            }
            PrototypeLog.Write($"Resource root set to {applied}");
            Send("settings.saved", new { message = "资源目录已更新。新下载会放到这里，已经下好的文件需要重启后从新位置读取。" });
            SendResourceState();
        }
        catch (Exception exception)
        {
            Send("settings.error", new { message = "无法保存资源目录：" + exception.Message });
        }
    }

    private void OpenResourceRoot()
    {
        try
        {
            var root = ResourceRoot.Resolve(dataRoot);
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            Send("settings.error", new { message = "无法打开资源目录：" + exception.Message });
        }
    }

    private static long FolderBytes(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            return new DirectoryInfo(dir)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(file => file.Length);
        }
        catch
        {
            return 0;
        }
    }

    private object CatalogPayload() => new
    {
        count = catalog.Count,
        syncedAt = catalog.SyncedAt?.ToString("yyyy-MM-dd HH:mm"),
        source = catalog.Source
    };

    private static object ProviderPayloadFor(ProviderConnection connection) => new
    {
        id = connection.Id,
        name = connection.Name,
        vendor = connection.Vendor,
        apiType = connection.ApiType,
        baseUrl = connection.BaseUrl,
        isLocal = connection.IsLocal,
        hasKey = !string.IsNullOrWhiteSpace(connection.ApiKey),
        keyHint = BuildKeyHint(connection.ApiKey),
        models = connection.Models.Select(model => new
        {
            id = model.Id,
            name = model.DisplayName,
            url = model.Url,
            toolCalling = model.ToolCalling,
            vision = model.Vision,
            maxInputTokens = model.MaxInputTokens,
            maxOutputTokens = model.MaxOutputTokens,
            inputPricePerMTok = model.InputPricePerMTok,
            outputPricePerMTok = model.OutputPricePerMTok,
            cacheReadPricePerMTok = model.CacheReadPricePerMTok,
            cacheWritePricePerMTok = model.CacheWritePricePerMTok,
            priceSource = model.PriceSource
        }).ToArray()
    };

    private static string BuildKeyHint(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return string.Empty;
        }

        if (apiKey.Length <= 12)
        {
            return new string('•', apiKey.Length);
        }

        return apiKey[..5] + new string('•', 8) + apiKey[^4..];
    }

    // ---- 07：嵌入提供方 -------------------------------------------------------
    //
    // 这一块只做三件事：报告当前配置、保存配置（含密钥）、把"检测"变成一次真实探测。
    // 生效点是引擎进程的环境变量（AnythingEngine.ApplyCommonEnvironment），所以改配置
    // 后必须重启引擎；页面因此拿到 needsRestart，而不是让用户以为保存即生效。

    private void SendEmbeddingState(string? requestId = null, bool needsRestart = false)
    {
        var registry = new EmbeddingRegistry(dataRoot);
        var saved = registry.Load();
        var profile = saved.ToProfile();
        // 知识库页面需要回答一个最常被问到的问题：「这个向量模型是哪来的、装在哪」。
        // native 是随程序附带、下载到本机模型目录的权重，路径就在这里给出，不是猜的。
        var modelPath = profile.IsNative ? new EmbeddingDiagnostics(dataRoot).ModelDirectory(profile.Model) : string.Empty;
        Send("settings.embedding", new
        {
            ok = true,
            requestId,
            providers = EmbeddingProviders.All.ToArray(),
            provider = profile.Provider,
            model = profile.Model,
            baseUrl = profile.BaseUrl,
            batchSize = profile.BatchSize,
            topN = saved.TopN,
            similarityThreshold = saved.SimilarityThreshold,
            dimensions = profile.Dimensions,
            keyPresent = registry.HasKey(profile.Provider),
            configPath = EmbeddingRegistry.ConfigPath(dataRoot),
            modelPath,
            modelPresent = modelPath.Length > 0 && Directory.Exists(modelPath),
            needsRestart,
        });
    }

    private void SaveEmbedding(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        try
        {
            var registry = new EmbeddingRegistry(dataRoot);
            var current = registry.Load();
            var provider = GetString(message, "provider");
            var model = GetString(message, "model");
            var baseUrl = GetString(message, "baseUrl");
            var key = GetString(message, "key");

            var next = current with
            {
                Provider = string.IsNullOrWhiteSpace(provider) ? current.Provider : provider,
                Model = string.IsNullOrWhiteSpace(model) ? EmbeddingProviders.DefaultModelFor(provider) : model,
                BaseUrl = baseUrl,
                BatchSize = GetInt(message, "batchSize") ?? current.BatchSize,
                TopN = GetInt(message, "topN") ?? current.TopN,
                SimilarityThreshold = GetDouble(message, "similarityThreshold") ?? current.SimilarityThreshold,
                Dimensions = GetInt(message, "dimensions"),
            };

            // ollama 的构造器对地址与模型都是硬性要求：缺一个引擎会在后台抛错，
            // 那是最难排查的一种失败。这里在保存前就拦下来。
            if (EmbeddingProviders.Normalize(next.Provider) == EmbeddingProviders.Ollama
                && string.IsNullOrWhiteSpace(next.BaseUrl))
            {
                Send("settings.error", new { message = "Ollama 嵌入需要一个地址（通常是 http://127.0.0.1:11434）。" });
                return;
            }

            registry.Save(next);

            if (GetBool(message, "clearKey"))
            {
                registry.ClearKey(next.Provider);
            }
            else if (!string.IsNullOrWhiteSpace(key))
            {
                registry.SaveKey(next.Provider, key);
            }

            var running = anything.IsRunning;
            Send("settings.saved", new
            {
                message = running
                    ? "嵌入配置已保存。知识引擎正在运行，重启后新配置才生效。"
                    : "嵌入配置已保存。下次启动知识引擎时生效。",
            });
            SendEmbeddingState(requestId, needsRestart: running);
        }
        catch (Exception exception)
        {
            Send("settings.embedding", new
            {
                ok = false,
                requestId,
                error = exception.Message,
            });
        }
    }

    private async Task TestEmbeddingAsync(string requestId)
    {
        try
        {
            var profile = new EmbeddingRegistry(dataRoot).CurrentProfile();
            var result = await new EmbeddingDiagnostics(dataRoot).RunAsync(profile, CancellationToken.None);
            Send("settings.embedding.diagnostic", new
            {
                ok = true,
                requestId,
                provider = result.Provider,
                model = result.Model,
                modelPresent = result.ModelPresent,
                cacheBytes = result.CacheBytes,
                keyPresent = result.KeyPresent,
                reachable = result.Reachable,
                latencyMs = result.LatencyMs,
                error = result.Error,
            });
        }
        catch (Exception exception)
        {
            // 诊断本身不该抛：给用户一句能照做的话，比堆栈有用。
            Send("settings.embedding.diagnostic", new
            {
                ok = false,
                requestId,
                error = "检测未能完成：请确认数据目录可写后重试。",
            });
            PrototypeLog.Write($"嵌入检测失败（{exception.GetType().Name}）。");
        }
    }

    /// <summary>
    /// 换了提供方就必须让引擎重新读环境变量；stop + start 是唯一能改写子进程环境的办法，
    /// 原地"热切换"会让一半向量在新空间、一半在旧空间。
    /// </summary>
    private async Task RestartAnythingAsync()
    {
        try
        {
            anything.Stop();
            // 端口与子进程回收需要一点时间；立刻 start 会撞上还没释放的端口。
            await Task.Delay(400);
            var (ok, message) = await anything.StartAsync(CancellationToken.None);
            if (!ok && !string.IsNullOrWhiteSpace(message))
            {
                Send("settings.error", new { message });
            }
        }
        catch (Exception exception)
        {
            Send("settings.error", new { message = "重启知识引擎失败：" + exception.Message });
        }
    }

    /// <summary>Reads an optional double; the similarity threshold is the only such field.</summary>
    private static double? GetDouble(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(propertyName, out var property)) return null;
        if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value)) return value;
        if (property.ValueKind == JsonValueKind.String
            && double.TryParse(property.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }
}
