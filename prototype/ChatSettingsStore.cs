using System.ComponentModel;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NativeAssistantPrototype;

internal sealed record ServicePreset(
    string Name,
    string Vendor,
    string ApiType,
    string BaseUrl,
    IReadOnlyList<ModelConnection> Models);

internal static class ServicePresets
{
    private static ModelConnection Model(
        string id,
        string name,
        string url,
        bool toolCalling,
        bool vision,
        int maxInput,
        int maxOutput) => new()
    {
        Id = id,
        Name = name,
        Url = url,
        ToolCalling = toolCalling,
        Vision = vision,
        MaxInputTokens = maxInput,
        MaxOutputTokens = maxOutput
    };

    public static IReadOnlyList<ServicePreset> All { get; } =
    [
        new ServicePreset(
            "DeepSeek",
            "deepseek",
            "chat-completions",
            "https://api.deepseek.com/v1",
            [
                Model("deepseek-chat", "DeepSeek Chat", "https://api.deepseek.com/v1/chat/completions", true, false, 128000, 8192),
                Model("deepseek-reasoner", "DeepSeek Reasoner", "https://api.deepseek.com/v1/chat/completions", true, false, 128000, 8192)
            ]),
        new ServicePreset(
            "极客智坊",
            "customendpoint",
            "chat-completions",
            "https://geekai.co/api/v1",
            [
                Model("gpt-6-luna", "GPT-6 Luna", "https://geekai.co/api/v1/chat/completions", true, true, 2000000, 128000),
                Model("claude-3-5-sonnet-20241022", "Claude 3.5 Sonnet", "https://geekai.co/api/v1/chat/completions", true, true, 200000, 8192),
                Model("gpt-4o", "GPT-4o", "https://geekai.co/api/v1/chat/completions", true, true, 128000, 4096),
                Model("claude-3-7-sonnet-latest", "Claude 3.7 Sonnet", "https://geekai.co/api/v1/chat/completions", true, true, 200000, 8192),
                Model("claude-3-5-haiku-latest", "Claude 3.5 Haiku", "https://geekai.co/api/v1/chat/completions", true, true, 200000, 8192),
                Model("gpt-4o-mini", "GPT-4o Mini", "https://geekai.co/api/v1/chat/completions", true, true, 128000, 16384),
                Model("deepseek-chat", "DeepSeek V3", "https://geekai.co/api/v1/chat/completions", true, false, 128000, 8192),
                Model("deepseek-reasoner", "DeepSeek R1", "https://geekai.co/api/v1/chat/completions", true, false, 128000, 8192),
                Model("gemini-2.5-pro", "Gemini 2.5 Pro", "https://geekai.co/api/v1/chat/completions", true, true, 2000000, 65536),
                Model("glm-5", "GLM-5", "https://geekai.co/api/v1/chat/completions", true, false, 200000, 128000),
                Model("glm-4-flash", "GLM-4 Flash (免费)", "https://geekai.co/api/v1/chat/completions", true, false, 128000, 4096),
                Model("qwen3-max", "通义千问 3 Max", "https://geekai.co/api/v1/chat/completions", true, false, 256000, 8192),
                Model("kimi-k2", "Kimi K2", "https://geekai.co/api/v1/chat/completions", true, false, 256000, 16384),
                Model("minimax-m2", "MiniMax M2", "https://geekai.co/api/v1/chat/completions", true, false, 204800, 131072)
            ]),
        new ServicePreset(
            "火山",
            "customendpoint",
            "chat-completions",
            "https://ark.cn-beijing.volces.com/api/v3",
            [
                Model("deepseek-v4.1-flash", "DeepSeek V4.1 Flash", "https://ark.cn-beijing.volces.com/api/v3/chat/completions", true, true, 1048576, 393216),
                Model("deepseek-v4.1-flash-economy", "DeepSeek V4.1 Flash (经济版)", "https://ark.cn-beijing.volces.com/api/v3/chat/completions", true, true, 1048576, 393216),
                Model("deepseek-v4-pro", "DeepSeek V4 Pro", "https://ark.cn-beijing.volces.com/api/v3/chat/completions", true, false, 1048576, 393216),
                Model("deepseek-v4-flash", "DeepSeek V4 Flash", "https://ark.cn-beijing.volces.com/api/v3/chat/completions", true, false, 1048576, 393216),
                Model("deepseek-v3.2", "DeepSeek V3.2", "https://ark.cn-beijing.volces.com/api/v3/chat/completions", true, false, 131072, 65536),
                Model("deepseek-r1-250528", "DeepSeek R1", "https://ark.cn-beijing.volces.com/api/v3/chat/completions", true, false, 131072, 32768)
            ]),
        new ServicePreset(
            "智谱",
            "customendpoint",
            "chat-completions",
            "https://open.bigmodel.cn/api/paas/v4",
            [
                Model("glm-4-flash", "GLM-4-Flash (免费)", "https://open.bigmodel.cn/api/paas/v4/chat/completions", true, false, 131072, 4096),
                Model("glm-4-plus", "GLM-4-Plus (旗舰)", "https://open.bigmodel.cn/api/paas/v4/chat/completions", true, false, 131072, 4096),
                Model("glm-4-long", "GLM-4-Long (1M超长上下文)", "https://open.bigmodel.cn/api/paas/v4/chat/completions", true, false, 1048576, 4096),
                Model("glm-4v-plus", "GLM-4V-Plus (视觉旗舰)", "https://open.bigmodel.cn/api/paas/v4/chat/completions", true, true, 8192, 4096),
                Model("glm-z1-flash", "GLM-Z1-Flash (免费推理模型)", "https://open.bigmodel.cn/api/paas/v4/chat/completions", true, false, 32768, 30720)
            ])
    ];

    public static ServicePreset? Find(string name) =>
        All.FirstOrDefault(preset => string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase));

    public static ServicePreset CreateCustom(string name) =>
        new(name, "customendpoint", "chat-completions", string.Empty, []);

    public static ProviderConnection ToConnection(ServicePreset preset, string apiKey = "") => new()
    {
        Id = CreateConnectionId(preset.Name, preset.Vendor),
        Name = preset.Name,
        Vendor = preset.Vendor,
        ApiType = preset.ApiType,
        BaseUrl = preset.BaseUrl,
        ApiKey = apiKey,
        Models = preset.Models.Select(Clone).ToList()
    };

    public static ModelConnection Clone(ModelConnection model) => new()
    {
        Id = model.Id,
        Name = model.Name,
        Url = model.Url,
        ToolCalling = model.ToolCalling,
        Vision = model.Vision,
        MaxInputTokens = model.MaxInputTokens,
        MaxOutputTokens = model.MaxOutputTokens,
        InputPricePerMTok = model.InputPricePerMTok,
        OutputPricePerMTok = model.OutputPricePerMTok,
        CacheReadPricePerMTok = model.CacheReadPricePerMTok,
        CacheWritePricePerMTok = model.CacheWritePricePerMTok,
        PriceSource = model.PriceSource
    };

    private static string CreateConnectionId(string name, string vendor)
    {
        var builder = new StringBuilder();
        foreach (var character in $"{vendor}-{name}".ToLowerInvariant())
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : '-');
        }

        var id = builder.ToString().Trim('-');
        while (id.Contains("--", StringComparison.Ordinal))
        {
            id = id.Replace("--", "-", StringComparison.Ordinal);
        }

        return id.Length == 0 ? "connection-" + Guid.NewGuid().ToString("N")[..8] : id;
    }
}

// Parses both the full service-group array and a single service-group object, in the same
// shape VS Code uses for language-model providers.
internal static class ChatSettingsJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    internal sealed class ImportedModel
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Url { get; set; }
        public bool ToolCalling { get; set; }
        public bool Vision { get; set; }
        public int MaxInputTokens { get; set; }
        public int MaxOutputTokens { get; set; }
        public double InputPricePerMTok { get; set; }
        public double OutputPricePerMTok { get; set; }
        public double CacheReadPricePerMTok { get; set; }
        public double CacheWritePricePerMTok { get; set; }
    }

    internal sealed class ImportedConnection
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Vendor { get; set; }
        public string? ApiType { get; set; }
        public string? BaseUrl { get; set; }
        public string? Url { get; set; }
        public string? ApiKey { get; set; }
        public string? Model { get; set; }
        public List<ImportedModel>? Models { get; set; }
    }

    public static bool LooksLikeSecretPlaceholder(string? apiKey) =>
        !string.IsNullOrWhiteSpace(apiKey)
        && apiKey.Contains("${", StringComparison.Ordinal);

    public static List<ProviderConnection> Parse(string json, ChatSettings current)
    {
        var elements = SplitTopLevel(json);
        if (elements.Count == 0)
        {
            throw new InvalidDataException("JSON 中没有任何服务配置。");
        }

        var result = new List<ProviderConnection>();
        var connectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in elements)
        {
            var imported = JsonSerializer.Deserialize<ImportedConnection>(element, Options)
                ?? throw new InvalidDataException("JSON 服务配置为空。");
            var connection = ToConnection(imported, current);
            if (!connectionIds.Add(connection.Id))
            {
                throw new InvalidDataException($"服务组 ID 重复：{connection.Id}。");
            }

            if (!connectionNames.Add(connection.Name))
            {
                throw new InvalidDataException($"服务组名称重复：{connection.Name}。");
            }

            ValidateConnection(connection);
            result.Add(connection);
        }

        if (result.Count == 0)
        {
            throw new InvalidDataException("JSON 中没有可用的服务配置。");
        }

        return result;
    }

    private static List<string> SplitTopLevel(string json)
    {
        var trimmed = json.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        using var document = JsonDocument.Parse(trimmed, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.EnumerateArray().Select(element => element.GetRawText()).ToList();
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("JSON 顶层必须是服务组对象、数组或版本化配置对象。");
        }

        JsonElement? connectionsElement = null;
        JsonElement? schemaVersionElement = null;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "connections", StringComparison.OrdinalIgnoreCase))
            {
                connectionsElement = property.Value;
            }
            else if (string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
            {
                schemaVersionElement = property.Value;
            }
        }

        if (connectionsElement is { } connections)
        {
            if (schemaVersionElement is not { ValueKind: JsonValueKind.Number } version
                || !version.TryGetInt32(out var schemaVersion)
                || schemaVersion != 1)
            {
                throw new InvalidDataException("版本化服务配置必须指定受支持的 schemaVersion 1。");
            }

            if (connections.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("connections 必须是数组。");
            }

            return connections.EnumerateArray().Select(element => element.GetRawText()).ToList();
        }

        if (schemaVersionElement is not null)
        {
            throw new InvalidDataException("版本化服务配置缺少 connections 数组。");
        }

        return [root.GetRawText()];
    }

    private static void ValidateConnection(ProviderConnection connection)
    {
        if (!string.Equals(connection.ApiType, "chat-completions", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(connection.ApiType, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"服务组“{connection.Name}”的 apiType 不受支持。");
        }

        ValidateEndpoint(connection.BaseUrl, $"服务组“{connection.Name}”的 baseUrl");
        var modelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in connection.Models)
        {
            if (string.IsNullOrWhiteSpace(model.Id) || !modelIds.Add(model.Id))
            {
                throw new InvalidDataException($"服务组“{connection.Name}”包含空或重复的模型 ID。");
            }

            if (model.MaxInputTokens < 0 || model.MaxOutputTokens < 0)
            {
                throw new InvalidDataException($"模型“{model.Id}”的 token 上限不能为负数。");
            }

            ValidateEndpoint(model.Url, $"模型“{model.Id}”的 url");
        }
    }

    private static void ValidateEndpoint(string endpoint, string fieldName)
    {
        if (endpoint.Length == 0)
        {
            return;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidDataException($"{fieldName} 必须是有效的 HTTP 或 HTTPS 地址。");
        }
    }

    private static ProviderConnection ToConnection(ImportedConnection imported, ChatSettings current)
    {
        var name = imported.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new InvalidDataException("每个服务组都必须有 name。");
        }

        var existing = current.Connections.FirstOrDefault(connection =>
            string.Equals(connection.Name, name, StringComparison.OrdinalIgnoreCase));

        var apiKey = imported.ApiKey?.Trim() ?? string.Empty;
        if (LooksLikeSecretPlaceholder(apiKey))
        {
            apiKey = string.Empty;
        }

        if (apiKey.Length == 0 && existing is not null)
        {
            apiKey = existing.ApiKey;
        }

        var models = new List<ModelConnection>();
        if (imported.Models is { Count: > 0 })
        {
            foreach (var model in imported.Models)
            {
                var id = model.Id?.Trim() ?? string.Empty;
                if (id.Length == 0)
                {
                    throw new InvalidDataException("每个模型都必须有 id。");
                }

                models.Add(new ModelConnection
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(model.Name) ? id : model.Name.Trim(),
                    Url = model.Url?.Trim() ?? string.Empty,
                    ToolCalling = model.ToolCalling,
                    Vision = model.Vision,
                    MaxInputTokens = model.MaxInputTokens,
                    MaxOutputTokens = model.MaxOutputTokens,
                    InputPricePerMTok = model.InputPricePerMTok,
                    OutputPricePerMTok = model.OutputPricePerMTok,
                    CacheReadPricePerMTok = model.CacheReadPricePerMTok,
                    CacheWritePricePerMTok = model.CacheWritePricePerMTok
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(imported.Model))
        {
            models.Add(new ModelConnection { Id = imported.Model.Trim(), Name = imported.Model.Trim() });
        }

        var baseUrl = (imported.BaseUrl ?? imported.Url ?? string.Empty).Trim();
        if (baseUrl.Length == 0)
        {
            baseUrl = existing?.BaseUrl ?? string.Empty;
        }

        var idValue = imported.Id?.Trim();
        if (string.IsNullOrEmpty(idValue))
        {
            idValue = existing?.Id;
        }

        return new ProviderConnection
        {
            Id = string.IsNullOrEmpty(idValue) ? Guid.NewGuid().ToString("N") : idValue,
            Name = name,
            Vendor = string.IsNullOrWhiteSpace(imported.Vendor) ? "customendpoint" : imported.Vendor.Trim(),
            ApiType = string.IsNullOrWhiteSpace(imported.ApiType) ? "chat-completions" : imported.ApiType.Trim(),
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Models = models
        };
    }

    public static string Export(ChatSettings settings)
    {
        var payload = new
        {
            schemaVersion = 1,
            connections = settings.Connections
            .Where(connection => !connection.IsLocal)
            .Select(connection => new
            {
                id = connection.Id,
                name = connection.Name,
                vendor = connection.Vendor,
                apiKey = string.Empty,
                apiType = connection.ApiType,
                baseUrl = connection.BaseUrl,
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
                    cacheWritePricePerMTok = model.CacheWritePricePerMTok
                })
            })
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }
}

internal sealed class ChatSettingsStore
{
    private const int SettingsSchemaVersion = 1;
    private const int DataKeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private bool preserveUnreadableSettings;
    private readonly string settingsPath;
    private readonly byte[]? profileKey;

    public ChatSettingsStore(string? dataRoot = null, byte[]? profileKey = null)
    {
        dataRoot ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrbytideUI");
        settingsPath = Path.Combine(dataRoot, "chat-settings.json");
        this.profileKey = profileKey;
    }

    public ChatSettings Load()
    {
        var fresh = CreateDefaultSettings();
        if (!File.Exists(settingsPath))
        {
            return fresh;
        }

        try
        {
            var serialized = JsonSerializer.Deserialize<PersistedChatSettings>(File.ReadAllText(settingsPath))
                ?? throw new InvalidDataException("The saved chat settings file is empty.");

            if (serialized.SchemaVersion is > SettingsSchemaVersion)
            {
                throw new InvalidDataException($"The saved chat settings use unsupported schema version {serialized.SchemaVersion}.");
            }

            if (serialized.Connections is { Count: > 0 })
            {
                return LoadCurrentFormat(serialized);
            }

            return MigrateLegacySettings(serialized);
        }
        catch (JsonException exception)
        {
            preserveUnreadableSettings = true;
            throw new InvalidDataException("The saved chat settings file is not valid JSON.", exception);
        }
        catch
        {
            preserveUnreadableSettings = true;
            throw;
        }
    }

    private ChatSettings LoadCurrentFormat(PersistedChatSettings serialized)
    {
        var settings = new ChatSettings
        {
            Features = serialized.Features ?? new FeatureFlags(),
            SelectedConnectionId = string.IsNullOrWhiteSpace(serialized.SelectedConnectionId)
                ? "ollama"
                : serialized.SelectedConnectionId,
            SelectedModelId = serialized.SelectedModelId ?? string.Empty
        };

        byte[]? dataKey = null;
        if (!string.IsNullOrWhiteSpace(serialized.ProtectedDataKey))
        {
            dataKey = UnprotectSettingsDataKey(serialized.ProtectedDataKey);
        }

        try
        {
            foreach (var connection in serialized.Connections!)
            {
                settings.Connections.Add(new ProviderConnection
                {
                    Id = string.IsNullOrWhiteSpace(connection.Id) ? Guid.NewGuid().ToString("N") : connection.Id,
                    Name = string.IsNullOrWhiteSpace(connection.Name) ? "自定义服务" : connection.Name,
                    Vendor = string.IsNullOrWhiteSpace(connection.Vendor) ? "customendpoint" : connection.Vendor,
                    ApiType = string.IsNullOrWhiteSpace(connection.ApiType) ? "chat-completions" : connection.ApiType,
                    BaseUrl = connection.BaseUrl ?? string.Empty,
                    ApiKey = dataKey is null
                        ? string.Empty
                        : DecryptApiKey(
                            dataKey,
                            connection.ApiKeyNonce,
                            connection.ApiKeyCiphertext,
                            connection.ApiKeyTag,
                            $"OrbytideUI/api-key/connection/{connection.Id}/v1"),
                    Models = (connection.Models ?? [])
                        .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                        .Select(model => model)
                        .ToList()
                });
            }
        }
        finally
        {
            if (dataKey is not null)
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }

        EnsureLocalConnection(settings);
        return settings;
    }

    private static ChatSettings MigrateLegacySettings(PersistedChatSettings serialized)
    {
        var settings = CreateDefaultSettings();
        var arkKey = ReadLegacyKey(
            serialized.ProtectedDataKey,
            serialized.VolcengineApiKeyNonce,
            serialized.VolcengineApiKeyCiphertext,
            serialized.VolcengineApiKeyTag,
            serialized.ProtectedVolcengineApiKey,
            "OrbytideUI/api-key/volcengine/v1");
        var deepSeekKey = ReadLegacyKey(
            serialized.ProtectedDataKey,
            serialized.DeepSeekApiKeyNonce,
            serialized.DeepSeekApiKeyCiphertext,
            serialized.DeepSeekApiKeyTag,
            serialized.ProtectedDeepSeekApiKey,
            "OrbytideUI/api-key/deepseek/v1");

        var ark = ServicePresets.Find("火山")!;
        settings.Connections.Add(new ProviderConnection
        {
            Id = "volcengine-ark",
            Name = ark.Name,
            Vendor = ark.Vendor,
            ApiType = ark.ApiType,
            BaseUrl = string.IsNullOrWhiteSpace(serialized.VolcengineBaseUrl) ? ark.BaseUrl : serialized.VolcengineBaseUrl!,
            ApiKey = arkKey,
            Models = [.. ark.Models.Select(ServicePresets.Clone)]
        });
        if (!string.IsNullOrWhiteSpace(serialized.VolcengineModel))
        {
            var arkModels = settings.Connections[1].Models;
            if (arkModels.All(model => !string.Equals(model.Id, serialized.VolcengineModel, StringComparison.OrdinalIgnoreCase)))
            {
                arkModels.Insert(0, new ModelConnection
                {
                    Id = serialized.VolcengineModel!,
                    Name = serialized.VolcengineModel!,
                    Url = settings.Connections[1].BaseUrl.TrimEnd('/') + "/chat/completions"
                });
            }
        }

        var deepSeek = ServicePresets.Find("DeepSeek")!;
        settings.Connections.Add(new ProviderConnection
        {
            Id = "deepseek",
            Name = deepSeek.Name,
            Vendor = deepSeek.Vendor,
            ApiType = deepSeek.ApiType,
            BaseUrl = string.IsNullOrWhiteSpace(serialized.DeepSeekBaseUrl) ? deepSeek.BaseUrl : serialized.DeepSeekBaseUrl!,
            ApiKey = deepSeekKey,
            Models = [.. deepSeek.Models.Select(ServicePresets.Clone)]
        });
        if (!string.IsNullOrWhiteSpace(serialized.DeepSeekModel))
        {
            var deepSeekModels = settings.Connections[2].Models;
            if (deepSeekModels.All(model => !string.Equals(model.Id, serialized.DeepSeekModel, StringComparison.OrdinalIgnoreCase)))
            {
                deepSeekModels.Insert(0, new ModelConnection
                {
                    Id = serialized.DeepSeekModel!,
                    Name = serialized.DeepSeekModel!,
                    Url = settings.Connections[2].BaseUrl.TrimEnd('/') + "/chat/completions"
                });
            }
        }

        settings.SelectedConnectionId = serialized.SelectedProvider switch
        {
            AiProvider.DeepSeek => "deepseek",
            AiProvider.VolcengineArk => "volcengine-ark",
            _ => "ollama"
        };
        settings.SelectedModelId = serialized.SelectedProvider switch
        {
            AiProvider.DeepSeek => string.IsNullOrWhiteSpace(serialized.DeepSeekModel) ? "deepseek-chat" : serialized.DeepSeekModel!,
            AiProvider.VolcengineArk => serialized.VolcengineModel ?? string.Empty,
            _ => settings.SelectedModelId
        };
        EnsureLocalConnection(settings);
        return settings;
    }

    private static string ReadLegacyKey(
        string? protectedDataKey,
        string? nonce,
        string? ciphertext,
        string? tag,
        string? protectedKey,
        string associatedData)
    {
        if (!string.IsNullOrWhiteSpace(protectedDataKey))
        {
            var dataKey = UnprotectBytes(protectedDataKey);
            try
            {
                return DecryptApiKey(dataKey, nonce, ciphertext, tag, associatedData);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }

        if (!string.IsNullOrEmpty(ciphertext))
        {
            throw new InvalidDataException("The saved API key encryption key is missing.");
        }

        return Unprotect(protectedKey ?? string.Empty);
    }

    public static ChatSettings CreateDefaultSettings()
    {
        var settings = new ChatSettings();
        EnsureLocalConnection(settings);
        return settings;
    }

    public void Save(ChatSettings settings)
    {
        if (preserveUnreadableSettings)
        {
            throw new InvalidOperationException("Saved chat settings are read-only because their format could not be safely loaded.");
        }

        EnsureLocalConnection(settings);
        var directory = Path.GetDirectoryName(settingsPath)
            ?? throw new InvalidOperationException("The chat settings directory could not be determined.");
        Directory.CreateDirectory(directory);

        var serialized = new PersistedChatSettings
        {
            SchemaVersion = SettingsSchemaVersion,
            // Without this the 'features' node was dropped on every save, so a flag could be
            // turned off, survive until the next provider edit, and silently come back on.
            Features = settings.Features,
            SelectedConnectionId = settings.SelectedConnectionId,
            SelectedModelId = settings.SelectedModelId,
            Connections = settings.Connections.Select(connection => new PersistedConnection
            {
                Id = connection.Id,
                Name = connection.Name,
                Vendor = connection.Vendor,
                ApiType = connection.ApiType,
                BaseUrl = connection.BaseUrl,
                Models = connection.Models.Select(model => new ModelConnection
                {
                    Id = model.Id,
                    Name = model.Name,
                    Url = model.Url,
                    ToolCalling = model.ToolCalling,
                    Vision = model.Vision,
                    MaxInputTokens = model.MaxInputTokens,
                    MaxOutputTokens = model.MaxOutputTokens,
                    InputPricePerMTok = model.InputPricePerMTok,
                    OutputPricePerMTok = model.OutputPricePerMTok,
                    CacheReadPricePerMTok = model.CacheReadPricePerMTok,
                    CacheWritePricePerMTok = model.CacheWritePricePerMTok,
                    PriceSource = model.PriceSource
                }).ToList()
            }).ToList()
        };

        if (settings.Connections.Any(connection => !string.IsNullOrEmpty(connection.ApiKey)))
        {
            var dataKey = RandomNumberGenerator.GetBytes(DataKeySize);
            try
            {
                serialized.ProtectedDataKey = ProtectSettingsDataKey(dataKey);
                foreach (var connection in settings.Connections)
                {
                    EncryptConnectionKey(serialized, dataKey, connection);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }

        var temporaryPath = settingsPath + ".tmp";
        File.WriteAllText(
            temporaryPath,
            JsonSerializer.Serialize(serialized, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }));
        var backupPath = settingsPath + ".bak";
        if (File.Exists(settingsPath) && !File.Exists(backupPath))
        {
            File.Copy(settingsPath, backupPath);
        }

        File.Move(temporaryPath, settingsPath, overwrite: true);
    }

    public string? TrySave(ChatSettings settings)
    {
        try
        {
            Save(settings);
            return null;
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Saving chat settings failed: {exception}");
            return exception.Message;
        }
    }

    private static void EnsureLocalConnection(ChatSettings settings)
    {
        var existing = settings.Connections.FirstOrDefault(connection => connection.IsLocal);
        if (existing is null)
        {
            settings.Connections.Insert(0, new ProviderConnection
            {
                Id = "ollama",
                Name = "Ollama",
                Vendor = "ollama",
                ApiType = "chat-completions",
                BaseUrl = "http://127.0.0.1:11434",
                Models = [new ModelConnection { Id = "deepseek-r1:8b", Name = "deepseek-r1:8b" }]
            });
        }
        else
        {
            existing.Id = "ollama";
            existing.Vendor = "ollama";
            if (string.IsNullOrWhiteSpace(existing.Name))
            {
                existing.Name = "Ollama";
            }

            if (string.IsNullOrWhiteSpace(existing.BaseUrl))
            {
                existing.BaseUrl = "http://127.0.0.1:11434";
            }

            if (existing.Models.Count == 0)
            {
                existing.Models.Add(new ModelConnection { Id = "deepseek-r1:8b", Name = "deepseek-r1:8b" });
            }
        }

        var selectedConnection = settings.FindConnection(settings.SelectedConnectionId) ?? settings.Connections[0];
        settings.SelectedConnectionId = selectedConnection.Id;
        var selectedModel = selectedConnection.Models.FirstOrDefault(model =>
                                string.Equals(model.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase))
                            ?? selectedConnection.Models.FirstOrDefault();
        settings.SelectedModelId = selectedModel?.Id ?? string.Empty;
    }

    private static void EncryptConnectionKey(PersistedChatSettings settings, byte[] dataKey, ProviderConnection connection)
    {
        var persisted = settings.Connections!.FirstOrDefault(item => item.Id == connection.Id);
        if (persisted is null || string.IsNullOrEmpty(connection.ApiKey))
        {
            return;
        }

        var plaintext = Encoding.UTF8.GetBytes(connection.ApiKey);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(dataKey, TagSize);
            aes.Encrypt(
                nonce,
                plaintext,
                ciphertext,
                tag,
                Encoding.UTF8.GetBytes($"OrbytideUI/api-key/connection/{connection.Id}/v1"));
            persisted.ApiKeyNonce = Convert.ToBase64String(nonce);
            persisted.ApiKeyCiphertext = Convert.ToBase64String(ciphertext);
            persisted.ApiKeyTag = Convert.ToBase64String(tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    private static string DecryptApiKey(
        byte[] dataKey,
        string? encodedNonce,
        string? encodedCiphertext,
        string? encodedTag,
        string associatedData)
    {
        if (string.IsNullOrEmpty(encodedCiphertext)
            && string.IsNullOrEmpty(encodedNonce)
            && string.IsNullOrEmpty(encodedTag))
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(encodedCiphertext)
            || string.IsNullOrEmpty(encodedNonce)
            || string.IsNullOrEmpty(encodedTag))
        {
            throw new InvalidDataException("A saved API key is missing required encryption data.");
        }

        byte[] nonce;
        byte[] ciphertext;
        byte[] tag;
        try
        {
            nonce = Convert.FromBase64String(encodedNonce);
            ciphertext = Convert.FromBase64String(encodedCiphertext);
            tag = Convert.FromBase64String(encodedTag);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("A saved API key could not be decoded.", exception);
        }

        var plaintext = new byte[ciphertext.Length];
        try
        {
            if (nonce.Length != NonceSize || tag.Length != TagSize)
            {
                throw new InvalidDataException("A saved API key has invalid encryption parameters.");
            }

            using var aes = new AesGcm(dataKey, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(associatedData));
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string ProtectBytes(byte[] value)
    {
        var protectedBytes = Transform(value, protect: true);
        try
        {
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private string ProtectSettingsDataKey(byte[] value) => profileKey is null
        ? ProtectBytes(value)
        : ProtectWithProfileKey(profileKey, value);

    private byte[] UnprotectSettingsDataKey(string value) => profileKey is null
        ? UnprotectBytes(value)
        : UnprotectWithProfileKey(profileKey, value);

    private static string ProtectWithProfileKey(byte[] key, byte[] value)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[value.Length];
        var tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, value, ciphertext, tag, Encoding.UTF8.GetBytes("OrbytideUI/profile-settings/data-key/v1"));
            return Convert.ToBase64String([.. nonce, .. tag, .. ciphertext]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    private static byte[] UnprotectWithProfileKey(byte[] key, string value)
    {
        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(value);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The profile settings key could not be decoded.", exception);
        }

        if (protectedBytes.Length != NonceSize + TagSize + DataKeySize)
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
            throw new InvalidDataException("The profile settings key has invalid encryption parameters.");
        }

        var plaintext = new byte[DataKeySize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                protectedBytes.AsSpan(0, NonceSize),
                protectedBytes.AsSpan(NonceSize + TagSize, DataKeySize),
                protectedBytes.AsSpan(NonceSize, TagSize),
                plaintext,
                Encoding.UTF8.GetBytes("OrbytideUI/profile-settings/data-key/v1"));
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private static byte[] UnprotectBytes(string value)
    {
        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(value);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The saved API encryption key could not be decoded.", exception);
        }

        try
        {
            return Transform(protectedBytes, protect: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private static string Unprotect(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var plaintext = UnprotectBytes(value);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        Marshal.Copy(input, 0, inputPointer, input.Length);
        var inputBlob = new DataBlob { Size = input.Length, Data = inputPointer };
        DataBlob outputBlob = default;

        try
        {
            var succeeded = protect
                ? CryptProtectData(ref inputBlob, "OrbytideUI API key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob);
            if (!succeeded)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not protect or unlock the saved API key.");
            }

            var output = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, output, 0, output.Length);
            return output;
        }
        finally
        {
            for (var index = 0; index < input.Length; index++)
            {
                Marshal.WriteByte(inputPointer, index, 0);
            }

            Marshal.FreeHGlobal(inputPointer);
            if (outputBlob.Data != IntPtr.Zero)
            {
                for (var index = 0; index < outputBlob.Size; index++)
                {
                    Marshal.WriteByte(outputBlob.Data, index, 0);
                }

                LocalFree(outputBlob.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input,
        string description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output
    );

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output
    );

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private sealed class PersistedChatSettings
    {
        public int? SchemaVersion { get; set; }
        public FeatureFlags? Features { get; set; }
        public string? SelectedConnectionId { get; set; }
        public string? SelectedModelId { get; set; }
        public string? ProtectedDataKey { get; set; }
        public List<PersistedConnection>? Connections { get; set; }

        // Legacy fields, read-only compatibility surface (never written back).
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public AiProvider SelectedProvider { get; set; }
        public string? VolcengineBaseUrl { get; set; }
        public string? VolcengineModel { get; set; }
        public string? ProtectedVolcengineApiKey { get; set; }
        public string? DeepSeekBaseUrl { get; set; }
        public string? DeepSeekModel { get; set; }
        public string? ProtectedDeepSeekApiKey { get; set; }
        public string? VolcengineApiKeyNonce { get; set; }
        public string? VolcengineApiKeyCiphertext { get; set; }
        public string? VolcengineApiKeyTag { get; set; }
        public string? DeepSeekApiKeyNonce { get; set; }
        public string? DeepSeekApiKeyCiphertext { get; set; }
        public string? DeepSeekApiKeyTag { get; set; }
    }

    private sealed class PersistedConnection
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Vendor { get; set; } = string.Empty;
        public string ApiType { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public List<ModelConnection> Models { get; set; } = [];
        public string? ApiKeyNonce { get; set; }
        public string? ApiKeyCiphertext { get; set; }
        public string? ApiKeyTag { get; set; }
    }
}
