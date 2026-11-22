using System.Diagnostics;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The AnythingLLM knowledge base running beside the chat: lifecycle, proxying and uploads.
/// </summary>
public sealed partial class MainWindow
{
    private void SendAnythingState() => Post("anything.state", new
    {
        ready = anything.IsReady,
        running = anything.IsRunning,
        port = anything.Port,
        url = anything.IsRunning ? anything.BaseUrl : string.Empty,
        uiUrl = anything.IsRunning ? $"http://127.0.0.1:{anything.Port}/" : string.Empty,
        hasKey = anything.HasApiKey
    });

    /// <summary>
    /// AnythingLLM ships its own web UI. Rather than re-implementing workspace and document
    /// management, the panel hands off to it in the default browser.
    /// </summary>
    private void OpenAnythingUi(string requestedUrl)
    {
        if (!anything.IsRunning)
        {
            Post("anything.notice", new { message = "知识库服务还没启动，先点“启动服务”。", ok = false });
            return;
        }
        var url = $"http://127.0.0.1:{anything.Port}/";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Post("anything.notice", new { message = $"已在浏览器打开 {url}", ok = true });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Opening AnythingLLM failed: {exception.Message}");
            Post("anything.notice", new { message = $"打开失败：{exception.Message}", ok = false });
        }
    }

    private async Task StartAnythingAsync()
    {
        var result = await anything.StartAsync(CancellationToken.None);
        Post("anything.notice", new { message = result.message, ok = result.ok });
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
