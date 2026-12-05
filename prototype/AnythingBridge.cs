using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The AnythingLLM knowledge base running beside the chat: lifecycle, typed queries and uploads.
/// The host owns the engine and its key; the page only sees typed results and a status snapshot,
/// never a URL to the upstream web UI, a port, or any credential.
/// </summary>
public sealed partial class MainWindow
{
    private void SendAnythingState()
    {
        var status = anything.Status;
        Post("anything.state", new
        {
            state = status.StateName,
            message = status.Message,
            serverPort = status.ServerPort,
            collectorPort = status.CollectorPort,
            serverHealthy = status.ServerHealthy,
            collectorHealthy = status.CollectorHealthy,
            attempts = status.Attempts,
            logDirectory = status.LogDirectory,
            ready = anything.IsReady,
            running = anything.IsRunning,
            hasKey = anything.HasApiKey
        });
    }

    private async Task StartAnythingAsync()
    {
        var result = await anything.StartAsync(CancellationToken.None);
        Post("anything.notice", new { message = result.message, ok = result.ok });
        SendAnythingState();
    }

    private void StopAnythingAsync()
    {
        anything.Stop();
        Post("anything.notice", new { message = "知识引擎已停止", ok = true });
        SendAnythingState();
    }

    private async Task ListAnythingWorkspacesAsync(string requestId)
    {
        try
        {
            var workspaces = await anything.Client.ListWorkspacesAsync(CancellationToken.None);
            Post("anything.workspaces", new
            {
                ok = true,
                requestId,
                items = workspaces.Select(WorkspacePayload).ToList(),
                itemsCount = workspaces.Count,
                error = (string?)null
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.workspaces", new
            {
                ok = false,
                requestId,
                items = new List<object>(),
                itemsCount = 0,
                error = exception.ToError()
            });
        }
        catch (Exception exception)
        {
            Post("anything.workspaces", new
            {
                ok = false,
                requestId,
                items = new List<object>(),
                itemsCount = 0,
                error = new { status = 0, endpoint = "workspaces", message = exception.Message }
            });
        }
    }

    private async Task CreateAnythingWorkspaceAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var name = GetString(message, "name");
        try
        {
            var result = await anything.Client.CreateWorkspaceAsync(name, CancellationToken.None);
            if (result.Workspace is null)
            {
                Post("anything.workspace", new
                {
                    ok = false,
                    requestId,
                    item = (object?)null,
                    error = new { status = 0, endpoint = "workspace/new", message = result.Error ?? "创建失败" }
                });
                return;
            }
            Post("anything.workspace", new
            {
                ok = true,
                requestId,
                item = WorkspacePayload(result.Workspace),
                error = (string?)null
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.workspace", new { ok = false, requestId, item = (object?)null, error = exception.ToError() });
        }
        catch (Exception exception)
        {
            Post("anything.workspace", new { ok = false, requestId, item = (object?)null, error = new { status = 0, endpoint = "workspace/new", message = exception.Message } });
        }
    }

    private async Task OpenAnythingWorkspaceAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");
        try
        {
            var workspace = await anything.Client.GetWorkspaceAsync(slug, CancellationToken.None);
            Post("anything.workspace", new
            {
                ok = workspace is not null,
                requestId,
                item = workspace is null ? null : WorkspacePayload(workspace),
                error = workspace is null
                    ? new { status = 404, endpoint = "workspace", message = "工作区不存在" }
                    : (object?)null
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.workspace", new { ok = false, requestId, item = (object?)null, error = exception.ToError() });
        }
        catch (Exception exception)
        {
            Post("anything.workspace", new { ok = false, requestId, item = (object?)null, error = new { status = 0, endpoint = "workspace", message = exception.Message } });
        }
    }

    private async Task UpdateAnythingWorkspaceAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");
        try
        {
            var settings = ReadWorkspaceSettings(message);
            var workspace = await anything.Client.UpdateWorkspaceAsync(slug, settings, CancellationToken.None);
            Post("anything.workspace", new
            {
                ok = workspace is not null,
                requestId,
                item = workspace is null ? null : WorkspacePayload(workspace),
                error = workspace is null ? new { status = 0, endpoint = "workspace/update", message = "更新失败" } : (object?)null
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.workspace", new { ok = false, requestId, item = (object?)null, error = exception.ToError() });
        }
        catch (Exception exception)
        {
            Post("anything.workspace", new { ok = false, requestId, item = (object?)null, error = new { status = 0, endpoint = "workspace/update", message = exception.Message } });
        }
    }

    private async Task DeleteAnythingWorkspaceAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "slug");
        try
        {
            var deleted = await anything.Client.DeleteWorkspaceAsync(slug, CancellationToken.None);
            Post("anything.workspace.deleted", new
            {
                ok = deleted,
                requestId,
                slug,
                error = deleted
                    ? (object?)null
                    : new { status = 404, endpoint = "workspace/delete", message = "工作区不存在" }
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.workspace.deleted", new { ok = false, requestId, slug, error = exception.ToError() });
        }
        catch (Exception exception)
        {
            Post("anything.workspace.deleted", new { ok = false, requestId, slug, error = new { status = 0, endpoint = "workspace/delete", message = exception.Message } });
        }
    }

    private static AnythingDtos.WorkspaceSettings ReadWorkspaceSettings(JsonElement message)
    {
        var settingsElement = message.TryGetProperty("settings", out var s) ? s : message;
        var settings = new AnythingDtos.WorkspaceSettings();
        if (settingsElement.ValueKind != JsonValueKind.Object) return settings;

        if (settingsElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            settings.Name = name.GetString();
        if (settingsElement.TryGetProperty("openAiTemp", out var temp) && temp.ValueKind == JsonValueKind.Number)
            settings.OpenAiTemp = temp.GetDouble();
        if (settingsElement.TryGetProperty("openAiHistory", out var hist) && hist.ValueKind == JsonValueKind.Number)
            settings.OpenAiHistory = hist.GetInt32();
        if (settingsElement.TryGetProperty("openAiPrompt", out var prompt) && prompt.ValueKind == JsonValueKind.String)
            settings.OpenAiPrompt = prompt.GetString();
        if (settingsElement.TryGetProperty("queryRefusalResponse", out var refusal) && refusal.ValueKind == JsonValueKind.String)
            settings.QueryRefusalResponse = refusal.GetString();
        if (settingsElement.TryGetProperty("chatMode", out var chatMode) && chatMode.ValueKind == JsonValueKind.String)
            settings.ChatMode = chatMode.GetString();
        if (settingsElement.TryGetProperty("topN", out var topN) && topN.ValueKind == JsonValueKind.Number)
            settings.TopN = topN.GetInt32();
        if (settingsElement.TryGetProperty("similarityThreshold", out var threshold) && threshold.ValueKind == JsonValueKind.Number)
            settings.SimilarityThreshold = threshold.GetDouble();
        if (settingsElement.TryGetProperty("vectorSearchMode", out var vsm) && vsm.ValueKind == JsonValueKind.String)
            settings.VectorSearchMode = vsm.GetString();

        return settings;
    }

    private async Task SearchAnythingAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var slug = GetString(message, "workspace");
        var query = GetString(message, "query");
        try
        {
            var result = await anything.Client.VectorSearchAsync(slug, query, topN: 4, CancellationToken.None);
            Post("anything.search", new
            {
                ok = true,
                requestId,
                items = (result.Sources ?? []).Select(SourcePayload).ToList(),
                itemsCount = result.Sources?.Count ?? 0,
                error = (string?)null
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.search", new
            {
                ok = false,
                requestId,
                items = new List<object>(),
                itemsCount = 0,
                error = exception.ToError()
            });
        }
        catch (Exception exception)
        {
            Post("anything.search", new
            {
                ok = false,
                requestId,
                items = new List<object>(),
                itemsCount = 0,
                error = new { status = 0, endpoint = "vector-search", message = exception.Message }
            });
        }
    }

    private async Task AnythingUploadAsync(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var path = GetString(message, "path");
        var workspaceName = GetString(message, "workspace");
        if (!File.Exists(path))
        {
            Post("anything.uploaded", new
            {
                ok = false,
                requestId,
                message = "文件不存在",
                documents = new List<object>(),
                error = "file-not-found"
            });
            return;
        }
        try
        {
            var result = await anything.Client.UploadAsync(path, workspaceName, CancellationToken.None);
            Post("anything.uploaded", new
            {
                ok = result.Success,
                requestId,
                message = result.Success ? (result.Message ?? "已加入知识库") : (result.Message ?? "上传失败"),
                documents = (result.Documents ?? []).Select(DocumentPayload).ToList(),
                error = result.Success ? (string?)null : "upstream-success=false"
            });
        }
        catch (AnythingApiException exception)
        {
            Post("anything.uploaded", new
            {
                ok = false,
                requestId,
                message = exception.Message,
                documents = new List<object>(),
                error = exception.ToError()
            });
        }
        catch (Exception exception)
        {
            Post("anything.uploaded", new
            {
                ok = false,
                requestId,
                message = exception.Message,
                documents = new List<object>(),
                error = new { status = 0, endpoint = "document/upload", message = exception.Message }
            });
        }
    }

    // ---- typed payload projections (no raw JSON, no secrets) ----------------

    private static object WorkspacePayload(AnythingDtos.Workspace w) => new
    {
        id = w.Id,
        name = w.Name,
        slug = w.Slug,
        vectorCount = w.VectorCount,
        createdAt = w.CreatedAt,
        lastUpdatedAt = w.LastUpdatedAt,
        chatProvider = w.ChatProvider,
        chatModel = w.ChatModel,
        openAiTemp = w.OpenAiTemp,
        openAiHistory = w.OpenAiHistory,
        openAiPrompt = w.OpenAiPrompt,
        chatMode = w.ChatMode,
        queryRefusalResponse = w.QueryRefusalResponse,
        vectorSearchMode = w.VectorSearchMode,
        similarityThreshold = w.SimilarityThreshold,
        topN = w.TopN,
        threads = w.Threads?.Count ?? 0
    };

    private static object SourcePayload(AnythingDtos.CitationSource s) => new
    {
        title = s.Title,
        source = s.Source,
        text = s.Text,
        docPath = s.DocPath,
        score = s.Score,
        url = s.Url,
        published = s.Published,
        tokenCountEstimate = s.TokenCountEstimate
    };

    private static object DocumentPayload(AnythingDtos.DocumentItem d) => new
    {
        id = d.Id,
        name = d.Name,
        docPath = d.DocPath,
        folder = d.Folder,
        tokenCountEstimate = d.TokenCountEstimate,
        pinned = d.Pinned,
        uploadedAt = d.UploadedAt
    };
}
