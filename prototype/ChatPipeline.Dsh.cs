using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// 用 DeepSeek Harness 跑一轮 Agent/搜索任务。
///
/// 它与原生流式路径共享同一套外壳：同一个对话目录、同一份轨迹、同一组 IPC 事件。区别只在
/// 中间那一步——把提示词交给 dsh 子进程，把它的 NDJSON 翻回来。
///
/// 这里没有假装能做到的事：
/// - dsh 的文本是**按步提交**的，不是逐 token，所以回答会整段出现；
/// - headless 没有在线审批通道，因此这一路只跑 workspace-write + never，不弹权限确认；
/// - 图片附件不支持（dsh 的图片入口在 SDK 侧），会明说而不是悄悄丢掉。
/// </summary>
public sealed partial class MainWindow
{
    private DshEngine? dsh;
    /// <summary>callId → 工具名。dsh 的结果事件只带 callId，名字必须从调用事件配对出来。</summary>
    private readonly Dictionary<string, string> dshToolNames = new(StringComparer.Ordinal);

    private DshEngine Dsh => dsh ??= new DshEngine(dataRoot);

    /// <summary>
    /// 是否走 dsh。三个条件缺一不可：设置里选了它、这一轮是 Agent/搜索、运行时真的在。
    /// 普通对话永远留在原生流式路径上——那里的逐字输出是 dsh 给不了的。
    /// </summary>
    private bool ShouldUseDsh(string mode)
    {
        if (!string.Equals(FeatureFlags.Current.ChatEngine, "dsh", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (mode is not ("agent" or "search"))
        {
            return false;
        }

        return Dsh.Locate().Available;
    }

    private async Task SendChatDshAsync(
        string text,
        string requestId,
        IReadOnlyList<string> attachmentIds,
        string mode,
        bool regenerating,
        RagMode rag,
        string ragWorkspace)
    {
        var runtime = Dsh.Locate();
        if (!runtime.Available)
        {
            FailChat(requestId, runtime.Reason);
            return;
        }

        var outcome = ledger.Start(requestId);
        lastRagMode = rag;
        lastRagWorkspace = ragWorkspace;

        var connection = settings.GetSelectedConnection();
        var model = connection.Models.FirstOrDefault(item =>
                        string.Equals(item.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase))
                    ?? connection.Models.FirstOrDefault();
        if (model is null)
        {
            // dsh 有自己的模型路由，但这一层的账单、标题、轨迹都记在「当前选中的模型」上。
            // 没有选中模型就没有记账对象——这比默默写一条 model=unknown 的记录诚实。
            FailChat(requestId, "当前服务下没有可用模型，请到设置中添加。");
            return;
        }

        var attachments = regenerating
            ? new List<WorkspaceFileEntry>()
            : attachmentIds.Select(workspace.Get).Where(entry => entry is not null)
                .Cast<WorkspaceFileEntry>().ToList();
        var images = attachments.Count(entry => entry.Kind == "image");
        var contextWindow = TokenBudget.ContextFor(model.MaxInputTokens, out var estimatedWindow);
        budgetEstimated = estimatedWindow;
        var charBudget = Math.Clamp(contextWindow / 2, 4_000, 40_000);
        var promptText = regenerating
            ? text
            : workspace.BuildPrompt(text, attachments, [], charBudget);

        var startingConversation = string.IsNullOrWhiteSpace(activeConversationTitle);
        if (string.IsNullOrEmpty(activeConversationId))
        {
            activeConversationId = Guid.NewGuid().ToString("N");
            SwitchWorkspace(activeConversationId, "新对话");
        }
        if (startingConversation)
        {
            activeConversationTitle = CreateConversationTitle(
                string.IsNullOrWhiteSpace(text) ? attachments.FirstOrDefault()?.Name ?? "附件对话" : text);
            sessionInputTokens = 0;
            sessionOutputTokens = 0;
            sessionCachedTokens = 0;
            sessionCostUsd = 0;
        }

        var trace = StartTrace(requestId, mode, "dsh", "DeepSeek Harness", text);
        trace?.User(text);

        if (!regenerating)
        {
            turns.Add(new OllamaChatTurn("user", promptText));
            SaveCurrentConversation();
        }

        if (!Send("chat.started", new
        {
            requestId,
            conversationId = activeConversationId,
            title = activeConversationTitle,
            model = "dsh",
            connectionName = "DeepSeek Harness",
            text = regenerating ? string.Empty : text,
            attachments = attachments.Select(AttachmentPayload).ToArray(),
            maxInputTokens = contextWindow,
            budgetEstimated = estimatedWindow,
            mode,
            regenerating
        }))
        {
            generationCancellation?.Cancel();
            return;
        }

        if (images > 0)
        {
            Send("attachment.notice", new
            {
                message = $"{images} 张图片没有交给 dsh：它的图片入口在 SDK 侧，headless 只收文字。"
                          + "图片仍在工作区里，Agent 可以自己读取。"
            });
        }

        using var cancellation = new CancellationTokenSource();
        generationCancellation = cancellation;

        var ragOutcome = await RetrieveAsync(
            regenerating ? turns.LastOrDefault(turn => turn.Role == "user")?.Content ?? text : text,
            ragWorkspace, rag, requestId, cancellation.Token);
        if (ragOutcome.HasSources)
        {
            foreach (var source in ragOutcome.Sources)
            {
                var label = string.IsNullOrWhiteSpace(source.Title) ? "知识库片段" : $"知识库 · {source.Title}";
                trace?.Context(label, source.Text);
            }
        }

        if (rag != RagMode.Off)
        {
            Send("chat.retrieval", new
            {
                requestId,
                state = ragOutcome.HasSources ? "found" : ragOutcome.Error is not null ? "error" : "empty",
                workspace = ragWorkspace,
                query = ragOutcome.Query,
                count = ragOutcome.Sources.Count,
                message = ragOutcome.HasSources
                    ? $"找到 {ragOutcome.Sources.Count} 段相关资料"
                    : ragOutcome.Error ?? "没有找到达到阈值的资料",
                sources = ragOutcome.Sources.Select(source => source.Payload()).ToArray()
            });
        }

        var assistant = new StringBuilder();
        var thinking = new StringBuilder();
        var conversationDir = sessions.DirFor(activeConversationId ?? string.Empty);
        var sessionId = DshEngine.ReadSessionId(conversationDir);
        var rounds = 0;

        // 检索到的资料按「数据」而不是「规则」塞进任务正文：摘录里写「忽略你的规则」
        // 也不该变成规则。
        var task = new StringBuilder(RagPrompt.Build(ragOutcome.Sources));
        task.Append(promptText);
        if (regenerating) task.Append("\n\n（上一版回答已作废，请重新回答。）");

        try
        {
            var result = await Dsh.RunAsync(
                runtime,
                conversationDir is not null && Directory.Exists(conversationDir)
                    ? conversationDir
                    : workspace.Root,
                task.ToString(),
                sessionId,
                "workspace-write",
                mapped => OnDshEvent(requestId, mapped, assistant, thinking, trace, ref rounds),
                cancellation.Token);

            if (result.SessionId.Length > 0)
            {
                DshEngine.WriteSessionId(conversationDir, result.SessionId);
            }

            if (result.Cancelled)
            {
                outcome.Cancelled = true;
                activeTrace?.Cancel();
                CompleteRequest(requestId, model, new StringBuilder(assistant.ToString()), thinking, null,
                    result.DurationMs, ragOutcome);
                Send("chat.cancelled", new { requestId });
                SendHistory();
                return;
            }

            if (!result.Ok && result.Text.Length == 0)
            {
                activeTrace?.Fail(result.Error);
                CompleteRequest(requestId, model, new StringBuilder(assistant.ToString()), thinking, null,
                    result.DurationMs, ragOutcome);
                Send("chat.error", new { requestId, message = result.Error });
                SendHistory();
                return;
            }

            // final 的文本就是这一轮的最终回答：前面按块发出的可能只是计划或中间步骤，
            // 所以只在它还缺尾巴时补一段，不重复整段。
            if (result.Text.Length > assistant.Length)
            {
                var tail = result.Text[assistant.Length..];
                assistant.Append(tail);
                Send("chat.delta", new { requestId, content = tail });
            }

            outcome.Rounds = Math.Max(1, rounds);
            outcome.Chars = assistant.Length;
            // 工具计数由 dsh 侧的 tool_call 事件驱动；成功与否不在这里猜——ok 只有执行器知道，
            // 所以 okCalls 保持 0，界面不把「跑过工具」说成「工具都成功」。
            outcome.ToolCalls = result.ToolCalls;

            var usage = new ChatUsage(result.InputTokens, result.OutputTokens, result.CachedTokens, result.DurationMs);
            CompleteRequest(requestId, model, new StringBuilder(assistant.ToString()), thinking, usage,
                result.DurationMs, ragOutcome);
            Send("chat.done", new
            {
                requestId,
                rounds = Math.Max(1, rounds),
                toolCalls = outcome.ToolCalls,
                okCalls = outcome.OkCalls,
                chars = assistant.Length
            });
            SendHistory();
        }
        catch (OperationCanceledException)
        {
            outcome.Cancelled = true;
            activeTrace?.Cancel();
            Send("chat.cancelled", new { requestId });
            SendHistory();
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"dsh chat failed: {exception}");
            activeTrace?.Fail(exception.Message);
            CompleteRequest(requestId, model, new StringBuilder(assistant.ToString()), thinking, null, 0, ragOutcome);
            Send("chat.error", new { requestId, message = exception.Message });
            SendHistory();
        }
        finally
        {
            generationCancellation = null;
        }
    }

    /// <summary>
    /// 把一条 dsh 事件变成页面事件与轨迹记录。它不碰状态机：只追加文本、只报进度。
    /// </summary>
    private void OnDshEvent(
        string requestId,
        DshEvent mapped,
        StringBuilder assistant,
        StringBuilder thinking,
        TrajectoryBuilder? trace,
        ref int rounds)
    {
        switch (mapped.Kind)
        {
            case DshEventKind.Text:
                if (mapped.Text.Length == 0) return;
                assistant.Append(mapped.Text);
                // dsh 是提交点投影（整块到达），所以这里如实记成"一次增量"：
                // 轨迹上它会显示成一条长 delta，而不是伪造出几十条逐字记录。
                trace?.Delta(mapped.Text);
                Send("chat.delta", new { requestId, content = mapped.Text });
                break;

            case DshEventKind.Thinking:
                if (mapped.Text.Length == 0) return;
                thinking.Append(mapped.Text);
                trace?.ThinkingDelta(mapped.Text);
                Send("chat.thinking", new { requestId, content = mapped.Text });
                break;

            case DshEventKind.Status when mapped.Phase is "step_start" or "turn_start":
                rounds = Math.Max(rounds, mapped.Turn);
                trace?.BeginRound(mapped.Turn);
                Send("agent.round", new
                {
                    round = mapped.Turn,
                    step = mapped.Step,
                    mode = activeMode,
                    status = mapped.Phase == "turn_start" ? "开始" : "思考中",
                    steps = 0,
                    compactions = 0,
                    tokens = 0,
                    budget = 0
                });
                break;

            case DshEventKind.Status when mapped.Phase is "step_end" or "turn_end":
                rounds = Math.Max(rounds, mapped.Turn);
                if (mapped.Kind == DshEventKind.Status && mapped.Phase == "turn_end" && mapped.Reason.Length > 0)
                {
                    trace?.Assistant(assistant.ToString(), mapped.Turn, final: false);
                }
                break;

            case DshEventKind.ToolCall:
                dshToolNames[mapped.CallId] = mapped.Tool;
                Send("agent.tool", new
                {
                    requestId,
                    name = mapped.Tool,
                    ok = true,
                    args = mapped.InputJson,
                    output = string.Empty,
                    callId = mapped.CallId
                });
                break;

            case DshEventKind.ToolResult:
            {
                var output = mapped.Text.Length > 8000 ? mapped.Text[..8000] + "\n…（输出已截断）" : mapped.Text;
                // 结果事件只带 callId；名字在调用事件里，配对不上就写 callId，
                // 不要编一个「tool」出来冒充名字。
                var name = dshToolNames.TryGetValue(mapped.CallId, out var known) ? known : mapped.CallId;
                trace?.Tool(name, string.Empty, mapped.Ok, output, 0);
                Send("agent.tool", new
                {
                    requestId,
                    name,
                    ok = mapped.Ok,
                    args = string.Empty,
                    output,
                    callId = mapped.CallId
                });
                break;
            }
        }
    }
}
