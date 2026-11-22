using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// The per-conversation workspace folder and the attachment upload path that feeds it.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// Points the file tools, the workspace panel and the IDE at one chat's folder.
    /// Called when a conversation starts or is reopened, so each chat has its own files.
    /// </summary>
    private void SwitchWorkspace(string conversationId, string title)
    {
        try
        {
            var sessionDir = sessions.Ensure(conversationId, title);
            var root = Path.Combine(sessionDir, "workspace");
            workspace.Rebase(sessionDir);
            workspaceFiles.Rebase(root);
            ide.SetWorkspaceRoot(root);
            Post("workspace.state", workspace.Payload());
            PrototypeLog.Write($"Workspace -> {root}");
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Switching the workspace failed: {exception.Message}");
        }
    }

    private static object AttachmentPayload(WorkspaceFileEntry entry) => new
    {
        id = entry.Id,
        name = entry.Name,
        size = entry.Size,
        mime = entry.Mime,
        kind = entry.Kind,
        source = entry.Source,
        previewUrl = entry.PreviewUrl,
        path = entry.FullPath
    };

    private void SendWorkspaceState() => Send("workspace.state", workspace.Payload());

    private void BeginAttachment(JsonElement message)
    {
        try
        {
            workspace.BeginUpload(
                GetString(message, "id"),
                GetString(message, "name"),
                GetString(message, "mime"),
                GetInt64(message, "size"),
                activeConversationId ?? "inbox");
        }
        catch (Exception exception)
        {
            Send("attachment.error", new { message = $"无法接收附件：{exception.Message}" });
        }
    }

    private void AppendAttachmentChunk(JsonElement message)
    {
        try
        {
            workspace.AppendChunk(GetString(message, "id"), GetString(message, "data"));
        }
        catch (Exception exception)
        {
            Send("attachment.error", new { message = $"附件数据损坏：{exception.Message}" });
        }
    }

    private void FinishAttachment(string id)
    {
        var entry = workspace.FinishUpload(id);
        if (entry is null)
        {
            Send("attachment.error", new { message = "附件接收未完成，请重新添加。" });
            return;
        }

        Send("attachment.added", new { file = AttachmentPayload(entry) });
        SendWorkspaceState();
    }

    private void RemoveAttachment(string id)
    {
        workspace.Delete(id);
        Send("attachment.removed", new { id });
        SendWorkspaceState();
    }
}
