using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The AnythingLLM knowledge base running beside the chat: lifecycle, proxying and uploads.
/// The host owns the engine and its key; the page only sees a status snapshot, never a URL to
/// the upstream web UI or any credential.
/// </summary>
public sealed partial class MainWindow
{
    private void SendAnythingState()
    {
        var status = anything.Status;
        Post("anything.state", new
        {
            // New state-machine fields.
            state = status.StateName,
            message = status.Message,
            serverPort = status.ServerPort,
            collectorPort = status.CollectorPort,
            serverHealthy = status.ServerHealthy,
            collectorHealthy = status.CollectorHealthy,
            attempts = status.Attempts,
            logDirectory = status.LogDirectory,
            // Legacy compatibility fields the current panel still reads.
            ready = anything.IsReady,
            running = anything.IsRunning,
            port = anything.Port,
            url = anything.IsRunning ? anything.BaseUrl : string.Empty,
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

    private async Task AnythingJsonAsync(string type, Func<Task<string>> call)
    {
        try
        {
            var json = await call();
            Post(type, new { ok = true, json });
        }
        catch (Exception exception)
        {
            Post(type, new { ok = false, json = string.Empty, message = exception.Message });
        }
    }

    private async Task AnythingUploadAsync(JsonElement message)
    {
        var path = GetString(message, "path");
        var workspaceName = GetString(message, "workspace");
        if (!File.Exists(path))
        {
            Post("anything.uploaded", new { ok = false, message = "文件不存在" });
            return;
        }
        try
        {
            var json = await anything.UploadAsync(path, workspaceName, CancellationToken.None);
            Post("anything.uploaded", new { ok = true, json, message = "已加入知识库" });
        }
        catch (Exception exception)
        {
            Post("anything.uploaded", new { ok = false, message = exception.Message });
        }
    }
}
