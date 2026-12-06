using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// 聊天区的内容来自会话日志，而不是另一份手写的轮次表。
///
/// 这样"你看到的那条回答"和"轨迹里那条回答"是同一份事件：重启之后重新读日志，
/// 气泡会按原顺序回来，工具调用也在里面——不需要再维护两套彼此校验的聊天记录。
/// </summary>
public sealed partial class MainWindow
{
    private void SendChatTranscript(string? requestId = null, string? conversationId = null, string reason = "request")
    {
        var id = conversationId ?? activeConversationId ?? string.Empty;
        var entries = TraceStore.Transcript(id);
        Send("chat.transcript", new
        {
            requestId,
            conversationId = id,
            entries,
            reason,
            // 空日志与"日志里确实没有消息"是两件事：界面靠这个字段决定是显示空态还是保留当前气泡。
            source = entries.Count > 0 ? "log" : "empty"
        });
    }

    private void GetChatTranscript(JsonElement message)
        => SendChatTranscript(GetString(message, "requestId"), GetString(message, "conversationId"));
}
