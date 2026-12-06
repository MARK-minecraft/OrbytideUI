using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// 工单 09：轨迹的落盘、读取与推送给页面。
///
/// 页面上的轨迹页不是"渲染聊天记录换个样子"：它读的是 <c>sessions/&lt;folder&gt;/trace.json</c>，
/// 里面有这一轮真正发给模型的系统提示词、检索片段、每一次工具调用和输出。
/// 这条链路存在的意义是：重启之后、换台机器之后，仍然能对照"模型当时看见了什么"。
/// </summary>
public sealed partial class MainWindow
{
    private TrajectoryBuilder? activeTrace;
    private TrajectoryStore? traceStore;

    private TrajectoryStore TraceStore => traceStore ??= new TrajectoryStore(sessions);

    private TrajectoryBuilder? StartTrace(string requestId, string mode, string model, string connection, string user)
    {
        activeTrace = TrajectoryBuilder.Begin(requestId, mode, model, connection, user);
        return activeTrace;
    }

    /// <summary>
    /// Persists whatever has been collected and pushes the whole conversation's trace to the
    /// page. Called after every turn, including failed and cancelled ones: a turn that produced
    /// nothing is exactly the one somebody will want to read.
    /// </summary>
    private void CompleteTrace(int inputTokens, int outputTokens, int cachedTokens, long durationMs)
    {
        var trace = activeTrace;
        activeTrace = null;
        if (trace is null) return;

        try
        {
            trace.MarkFinal();
            trace.Finish(inputTokens, outputTokens, cachedTokens, durationMs);
            TraceStore.Record(activeConversationId ?? string.Empty, activeConversationTitle, trace.Build());
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Recording the trajectory failed: {exception.Message}");
        }

        SendTrajectoryState();
        // 一轮落盘之后，聊天气泡也按日志重推一次：气泡与轨迹读的是同一份事件，
        // 不会出现"轨迹里有、聊天里没有"这种两套记录才对得出来的差异。
        SendChatTranscript(reason: "turn");
    }

    private void SendTrajectoryState(string? requestId = null)
    {
        var document = TraceStore.Read(activeConversationId ?? string.Empty);
        Send("trajectory.state", new
        {
            ok = true,
            requestId,
            conversationId = activeConversationId ?? string.Empty,
            title = document?.Title ?? activeConversationTitle,
            updatedAt = document?.UpdatedAt ?? string.Empty,
            turns = document?.Turns ?? new List<TrajectoryTurn>(),
            stats = new
            {
                rounds = document?.Turns.Count ?? 0,
                steps = document?.Turns.Sum(turn => turn.Steps.Count) ?? 0,
                toolCalls = document?.Turns.Sum(turn => turn.ToolCalls) ?? 0,
                inputTokens = document?.Turns.Sum(turn => turn.InputTokens) ?? 0,
                outputTokens = document?.Turns.Sum(turn => turn.OutputTokens) ?? 0,
                durationMs = document?.Turns.Sum(turn => turn.DurationMs) ?? 0
            }
        });
    }

    private void GetTrajectory(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        var conversationId = GetString(message, "conversationId");
        if (!string.IsNullOrWhiteSpace(conversationId) && conversationId != activeConversationId)
        {
            // The page can ask for another conversation's trace without switching to it.
            var document = TraceStore.Read(conversationId);
            Send("trajectory.state", new
            {
                ok = true,
                requestId,
                conversationId,
                title = document?.Title ?? string.Empty,
                updatedAt = document?.UpdatedAt ?? string.Empty,
                turns = document?.Turns ?? new List<TrajectoryTurn>(),
                stats = new
                {
                    rounds = document?.Turns.Count ?? 0,
                    steps = document?.Turns.Sum(turn => turn.Steps.Count) ?? 0,
                    toolCalls = document?.Turns.Sum(turn => turn.ToolCalls) ?? 0,
                    inputTokens = document?.Turns.Sum(turn => turn.InputTokens) ?? 0,
                    outputTokens = document?.Turns.Sum(turn => turn.OutputTokens) ?? 0,
                    durationMs = document?.Turns.Sum(turn => turn.DurationMs) ?? 0
                }
            });
            return;
        }

        SendTrajectoryState(requestId);
    }

    private void ClearTrajectory(JsonElement message)
    {
        var requestId = GetString(message, "requestId");
        TraceStore.Clear(activeConversationId ?? string.Empty);
        SendTrajectoryState(requestId);
        Send("anything.notice", new { ok = true, message = "本对话的轨迹已清空。" });
    }
}
