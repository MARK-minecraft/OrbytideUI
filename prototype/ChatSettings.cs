namespace NativeAssistantPrototype;

// Legacy enum: only used to read chat history and settings written by older builds.
internal enum AiProvider
{
    Ollama,
    VolcengineArk,
    DeepSeek
}

internal sealed class ChatSettings
{
    public string SelectedConnectionId { get; set; } = "ollama";
    public string SelectedModelId { get; set; } = "deepseek-r1:8b";
    public List<ProviderConnection> Connections { get; set; } = [];

    /// <summary>
    /// Behaviour switches. Kept on the settings object so a normal Save does not silently drop
    /// the node from chat-settings.json — <see cref="FeatureFlags"/> reads it back at startup.
    /// </summary>
    public FeatureFlags Features { get; set; } = new();

    /// <summary>
    /// Tools the user allowed permanently. One entry per tool name (not per argument): "always
    /// allow the terminal" has to cover the next command too, or the dialog returns immediately.
    /// </summary>
    public List<string> ApprovedTools { get; set; } = [];

    public ProviderConnection? FindConnection(string? connectionId) =>
        connectionId is null
            ? null
            : Connections.FirstOrDefault(connection =>
                string.Equals(connection.Id, connectionId, StringComparison.OrdinalIgnoreCase));

    public ProviderConnection GetSelectedConnection() =>
        FindConnection(SelectedConnectionId)
        ?? Connections.FirstOrDefault()
        ?? new ProviderConnection { Id = "ollama", Name = "Ollama", Vendor = "ollama" };

    public ModelConnection? GetSelectedModel()
    {
        var connection = GetSelectedConnection();
        return connection.Models.FirstOrDefault(model =>
                   string.Equals(model.Id, SelectedModelId, StringComparison.OrdinalIgnoreCase))
               ?? connection.Models.FirstOrDefault();
    }
}

internal sealed class ProviderConnection
{    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "自定义服务";
    public string Vendor { get; set; } = "customendpoint";
    public string ApiType { get; set; } = "chat-completions";
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public List<ModelConnection> Models { get; set; } = [];

    public bool IsLocal => string.Equals(Vendor, "ollama", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Id, "ollama", StringComparison.OrdinalIgnoreCase);

    public string ResolveCompletionUrl(ModelConnection model)
    {
        if (!string.IsNullOrWhiteSpace(model.Url))
        {
            return model.Url.Trim();
        }

        var baseUrl = BaseUrl.Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
        {
            return string.Empty;
        }

        return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/chat/completions";
    }
}

internal sealed class ModelConnection
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public bool ToolCalling { get; set; }
    public bool Vision { get; set; }
    public int MaxInputTokens { get; set; }
    public int MaxOutputTokens { get; set; }

    // Prices are USD per one million tokens, filled from the LiteLLM model table.
    public double InputPricePerMTok { get; set; }
    public double OutputPricePerMTok { get; set; }
    public double CacheReadPricePerMTok { get; set; }
    public double CacheWritePricePerMTok { get; set; }
    public string PriceSource { get; set; } = string.Empty;

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}
