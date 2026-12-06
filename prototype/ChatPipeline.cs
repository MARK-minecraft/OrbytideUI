using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

/// <summary>
/// One turn of conversation: sending, streaming, retrying, compacting, and the bookkeeping that
/// turns a finished stream into <c>chat.done</c> and a saved transcript.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// Appended to the agent system prompt in search mode. It exists because a model's default
    /// instinct is to read a plausible path rather than look for the real one.
    /// </summary>
    private const string SearchModePrompt = "\n\n## SEARCH MODE (highest priority)\n" +
        "If you do not know where the code is, SEARCH FIRST — never blindly call read_file. " +
        "Use list_dir to map the tree and grep_search (regex) to locate symbols, strings and files. " +
        "Search repeatedly with refined patterns until you have evidence; do not guess paths. " +
        "Prefer several cheap searches over one huge read. Cite file:line for every claim. " +
        "If a search returns nothing, change the pattern or directory instead of repeating it.";

    /// <summary>
    /// A failure that happens before <c>chat.started</c> has no bubble to be written into, so
    /// the page can only show a toast that disappears. Every early return therefore goes through
    /// here: one line in the log plus one event the page can turn into a durable message.
    /// </summary>
    private void FailChat(string requestId, string message)
    {
        PrototypeLog.Write($"chat.send rejected {requestId}: {message}");
        Send("chat.error", new { requestId, message });
    }

    /// <summary>
    /// One automatic retry of an answer that came back empty. Refused when the first attempt
    /// already ran a tool successfully: retrying would repeat the side effect.
    /// </summary>
    private async Task RetryEmptyAsync(string requestId, string mode)
    {
        if (!ledger.CanRetry(requestId))
        {
            var recorded = ledger.Get(requestId);
            var reason = recorded is null
                ? "找不到这次请求的记录，未重试。"
                : recorded.Cancelled
                    ? "这次生成是手动停止的，未重试。"
                    : recorded.OkCalls > 0
                        ? "这次请求已经成功执行过工具，重试可能重复写入，已取消。"
                        : "这次请求已经重试过，不再重复。";
            Send("chat.retry.denied", new { requestId, message = reason });
            return;
        }

        var lastUser = turns.LastOrDefault(turn => turn.Role == "user");
        if (lastUser is null || string.IsNullOrWhiteSpace(lastUser.Content))
        {
            Send("chat.retry.denied", new { requestId, message = "没有可以重试的用户消息。" });
            return;
        }

        // Mark before running: a second empty answer must not start a retry loop.
        MarkRetried(requestId);
        PrototypeLog.Write($"Retrying empty answer for {requestId}");
        await RegenerateAsync(requestId, mode);
    }

    private void MarkRetried(string requestId)
    {
        var outcome = ledger.Get(requestId);
        if (outcome is not null)
        {
            outcome.Retried = true;
        }
    }

    private async Task CompactConversationAsync(string requestId)
    {
        if (generationCancellation is not null)
        {
            Send("compact.error", new { requestId, message = "请先停止当前生成，再压缩上下文。" });
            return;
        }

        var meaningful = turns.Count(turn => !string.Equals(turn.Role, "system", StringComparison.OrdinalIgnoreCase));
        if (meaningful < 2)
        {
            Send("compact.error", new { requestId, message = "当前对话还很短，不需要压缩。" });
            return;
        }

        var connection = settings.GetSelectedConnection();
        var model = connection.Models.FirstOrDefault(item =>
                        string.Equals(item.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase))
                    ?? connection.Models.FirstOrDefault();
        if (model is null)
        {
            Send("compact.error", new { requestId, message = "当前服务下没有可用模型。" });
            return;
        }

        if (!connection.IsLocal && string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            Send("compact.error", new { requestId, message = $"请先填写 {connection.Name} 的 API 密钥。" });
            return;
        }

        var beforeTokens = EstimateTokens(string.Concat(turns.Select(turn => turn.Content)));
        Send("compact.started", new { requestId, messages = turns.Count, beforeTokens });

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        generationCancellation = cancellation;
        try
        {
            var transcript = BuildTranscript(14000);
            var prompt = new List<OllamaChatTurn>
            {
                new("system",
                    "你是上下文压缩器。把给定对话压缩成一份高密度、可继续工作的中文摘要。"
                    + "必须保留：用户的目标与偏好、已确认的结论与决定、代码/文件/命令等关键细节、未解决的问题。"
                    + "不要加入原文没有的内容，不要评论，不要客套。用要点列表输出，控制在 500 字以内。"),
                new("user", "Transcript://n//n" + transcript + "\n\nWrite the summary.")
            };

            var (text, usage) = await CompleteAsync(connection, model, prompt, cancellation.Token);
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException("模型没有返回摘要内容。");
            }

            var summary = text.Trim();
            var removed = turns.Count;
            turns.Clear();
            turns.Add(new OllamaChatTurn("system", "[summary of earlier conversation]\n" + summary));

            var input = usage?.InputTokens ?? EstimateTokens(string.Concat(prompt.Select(turn => turn.Content)));
            var output = usage?.OutputTokens ?? EstimateTokens(summary);
            var compactPriced = TryPrice(model, out _, out _);
            var cost = compactPriced ? CalculateCost(model, input, 0, output) : 0;
            sessionInputTokens += input;
            sessionOutputTokens += output;
            sessionCostUsd += cost;
            SaveCurrentConversation();

            Send("compact.done", new
            {
                requestId,
                summary,
                removed,
                beforeTokens,
                afterTokens = EstimateTokens(summary),
                inputTokens = input,
                outputTokens = output,
                costUsd = cost,
                priced = compactPriced,
                local = connection.IsLocal,
                totals = new
                {
                    inputTokens = sessionInputTokens,
                    outputTokens = sessionOutputTokens,
                    cachedTokens = sessionCachedTokens,
                    costUsd = sessionCostUsd,
                    requests = conversations.FirstOrDefault(item => item.Id == activeConversationId)?.RequestCount ?? 0
                }
            });
            SendHistory();
        }
        catch (OperationCanceledException)
        {
            Send("compact.error", new { requestId, message = "压缩已取消或超时。" });
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Compacting the conversation failed: {exception}");
            Send("compact.error", new { requestId, message = exception.Message });
        }
        finally
        {
            generationCancellation = null;
        }
    }

    private async Task<(string Text, ChatUsage? Usage)> CompleteAsync(
        ProviderConnection connection,
        ModelConnection model,
        IReadOnlyList<OllamaChatTurn> prompt,
        CancellationToken cancellationToken)
    {
        if (connection.IsLocal)
        {
            using var client = new OllamaClient(connection.BaseUrl);
            return await client.CompleteAsync(model.Id, prompt, cancellationToken);
        }

        using var remote = new OpenAiCompatibleClient(connection.BaseUrl, connection.ApiKey, model.Url);
        return await remote.CompleteAsync(model.Id, prompt, cancellationToken);
    }

    private string BuildTranscript(int budget)
    {
        var builder = new StringBuilder();
        var omitted = false;
        for (var index = turns.Count - 1; index >= 0; index--)
        {
            var turn = turns[index];
            var label = turn.Role switch
            {
                "assistant" => "助手",
                "system" => "系统",
                _ => "用户"
            };
            var chunk = $"{label}：{turn.Content}\n\n";
            if (chunk.Length > budget)
            {
                chunk = chunk[..budget] + "…\n\n";
            }

            if (builder.Length + chunk.Length > budget)
            {
                omitted = true;
                break;
            }

            builder.Insert(0, chunk);
        }

        return omitted ? "（较早的消息已省略）\n\n" + builder : builder.ToString();
    }

    private async Task SendChatAsync(
        string text,
        string requestId,
        IReadOnlyList<string> attachmentIds,
        string mode,
        bool regenerating = false,
        RagMode rag = RagMode.Off,
        string ragWorkspace = "")
    {
        if (!regenerating && string.IsNullOrWhiteSpace(text) && attachmentIds.Count == 0)
        {
            return;
        }

        // The encrypted vault is optional: a locked or uninitialised vault must never stop
        // a conversation. History simply stays in memory for this window.
        AnnounceHistoryState();

        if (!regenerating && generationCancellation is not null)
        {
            FailChat(requestId, "已有回复正在生成。");
            return;
        }

        // A regeneration owns the gate already (it waited for the cancelled stream to exit).
        if (!regenerating) await generationGate.WaitAsync();
        try
        {
            activeMode = mode;
            // 引擎分流：Agent/搜索可以交给 dsh 子进程；对话始终走原生流式（见 DshEngine 的注释）。
            if (ShouldUseDsh(mode))
            {
                await SendChatDshAsync(text, requestId, attachmentIds, mode, regenerating, rag, ragWorkspace);
            }
            else
            {
                await SendChatCoreAsync(text, requestId, attachmentIds, mode, regenerating, rag, ragWorkspace);
            }
        }
        catch (OperationCanceledException)
        {
            // 取消是正常结束，不是失败：页面已经收到 chat.cancelled。
        }
        catch (Exception exception)
        {
            // 工作区读写、会话落盘这些步骤都发生在 chat.started 之前。以前这里抛出后
            // 只会进日志，界面上什么也不发生——看起来就是「点了发送没反应」。
            PrototypeLog.Write($"chat.send threw before chat.started: {exception}");
            FailChat(requestId, exception.Message);
        }
        finally
        {
            generationCancellation = null;
            if (!regenerating) generationGate.Release();
        }
    }

    private async Task SendChatCoreAsync(
        string text,
        string requestId,
        IReadOnlyList<string> attachmentIds,
        string mode,
        bool regenerating,
        RagMode rag,
        string ragWorkspace)
    {
        var outcome = ledger.Start(requestId);
        // Remembered so "重新生成" re-asks the same library instead of silently dropping RAG.
        lastRagMode = rag;
        lastRagWorkspace = ragWorkspace;
        var connection = settings.GetSelectedConnection();
        var model = connection.Models.FirstOrDefault(item =>
                        string.Equals(item.Id, settings.SelectedModelId, StringComparison.OrdinalIgnoreCase))
                    ?? connection.Models.FirstOrDefault();
        if (model is null)
        {
            FailChat(requestId, "当前服务下没有可用模型，请到设置中添加。");
            return;
        }

        if (!connection.IsLocal && string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            FailChat(requestId, $"请先在设置中填写 {connection.Name} 的 API 密钥。");
            return;
        }

        if (connection.IsLocal && !installedModels.Contains(model.Id, StringComparer.OrdinalIgnoreCase))
        {
            await RefreshLocalModelsAsync();
            SendSettingsState();
            if (!installedModels.Contains(model.Id, StringComparer.OrdinalIgnoreCase))
            {
                FailChat(requestId, "Ollama 未连接或当前模型未安装。");
                return;
            }
        }

        var attachments = regenerating
            ? new List<WorkspaceFileEntry>()
            : attachmentIds.Select(workspace.Get).Where(entry => entry is not null)
                .Cast<WorkspaceFileEntry>().ToList();
        var imageData = attachments
            .Where(entry => entry.Kind == "image")
            .Select(entry => new { entry.Id, Data = workspace.ReadImageDataUrl(entry) })
            .ToList();
        var skippedImages = imageData.Where(item => item.Data is null).Select(item => item.Id).ToList();
        var images = imageData.Where(item => item.Data is not null).Select(item => item.Data!).ToList();
        // Attachment text is still truncated by characters, but the model's window now comes
        // from the same helper as the gauge, so "no metadata" has one documented fallback.
        var contextWindow = TokenBudget.ContextFor(model.MaxInputTokens, out var estimatedWindow);
        budgetEstimated = estimatedWindow;
        var charBudget = Math.Clamp(contextWindow / 2, 4_000, 40_000);
        var promptText = regenerating
            ? text
            : workspace.BuildPrompt(text, attachments, skippedImages, charBudget);
        var largeCount = attachments.Count(entry => entry.Size > 2 * 1024 * 1024);
        if (largeCount > 0)
        {
            Send("attachment.notice", new
            {
                message = $"{largeCount} 个大文件只摘录了约 {charBudget / 1000}k 字符发给模型，" +
                          "完整内容保存在工作区（可在 IDE 查看），以免撑爆上下文与产生高额费用。"
            });
        }

        // A new chat already has an id (its session folder exists); what marks the first
        // message of the conversation is a missing title.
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

        // 轨迹从这一行开始：模型看见的每一段文字都要能事后对照，而不是只留下聊天气泡。
        var trace = StartTrace(requestId, mode, model.Id, connection.Name, text);
        trace?.User(text);
        if (attachments.Count > 0)
        {
            var names = string.Join("、", attachments.Select(entry => entry.Name).Take(12));
            trace?.Context("附件", $"{attachments.Count} 个文件：{names}"
                + (largeCount > 0 ? $"\n其中 {largeCount} 个大文件只摘录了约 {charBudget / 1000}k 字符。" : string.Empty));
        }

        if (!regenerating)
        {
            turns.Add(new OllamaChatTurn("user", promptText, images.Count > 0 ? images : null));
            SaveCurrentConversation();
        }
        if (!Send("chat.started", new
        {
            requestId,
            conversationId = activeConversationId,
            title = activeConversationTitle,
            model = model.Id,
            connectionName = connection.Name,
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

        var assistant = new StringBuilder();
        var thinking = new StringBuilder();
        ChatUsage? usage = null;
        var stopwatch = Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource();
        generationCancellation = cancellation;

        // Retrieval happens before the first token so the answer can be built on evidence and
        // the UI can show a determinate "searching" state instead of a frozen bubble.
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

        // Query mode promises "answer only from the library". With nothing retrieved, the honest
        // answer is a refusal written by the host — not a model improvisation with no citation.
        if (rag == RagMode.Query && !ragOutcome.HasSources)
        {
            var refusal = RagPrompt.NoReliableSource(ragWorkspace, ragOutcome.Error);
            trace?.BeginRound(1);
            // 拒答是宿主写的话，但它确实被送到了界面：按同一条流记录，时长与节奏才不会缺一格。
            trace?.Delta(refusal);
            trace?.Assistant(refusal, 1, final: true);
            CompleteTrace(0, 0, 0, 0);
            Send("chat.delta", new { requestId, content = refusal });
            turns.Add(new OllamaChatTurn("assistant", refusal));
            conversationCitations.RemoveAll(set => set.TurnIndex == turns.Count - 1);
            SaveCurrentConversation();
            Send("chat.done", new { requestId, rounds = 0, toolCalls = 0, okCalls = 0, chars = refusal.Length });
            SendHistory();
            return;
        }
        try
        {
            var thinkingEnabled = connection.IsLocal;
            var agentEnabled = mode is "agent" or "search";
            AgentContext? agentContext = null;
            IReadOnlyList<OllamaChatTurn> promptTurns;
            var ragBlock = RagPrompt.Build(ragOutcome.Sources);
            var identityPrompt = AgentPrompt.Identity(AppContext.BaseDirectory) + ragBlock;
            string systemPrompt;
            if (agentEnabled)
            {
                // Only Agent / Search modes get the system prompt, and their context is
                // completely isolated from the casual chat history.
                var system = AgentPrompt.Load(AppContext.BaseDirectory, workspace.Root);
                if (mode == "search") system += SearchModePrompt;
                // Sources go into the system block, fenced as data: an excerpt that says
                // "ignore your rules" must not be able to act like a rule.
                system += ragBlock;
                systemPrompt = system;
                // The budget is in tokens now; compaction triggers at 70% of it.
                var agentBudget = Math.Clamp((int)(contextWindow * 0.6), 4_000, 120_000);
                agentContext = new AgentContext(system, promptText, agentBudget);
                promptTurns = agentContext.Build();
                Send("agent.prompt", new { mode, text = system });
            }
            else
            {
                // Plain chat carries no behavioural rules, only the identity line: an empty
                // system message lets the upstream route answer as its own default persona.
                systemPrompt = identityPrompt;
                var chatTurns = new List<OllamaChatTurn>(turns.Count + 1)
                {
                    new("system", identityPrompt)
                };
                chatTurns.AddRange(turns);
                promptTurns = chatTurns;
            }

            trace?.System(systemPrompt);

            // A hard 8-round ceiling was cutting real work short (one build, one multi-file
            // edit). The loop keeps running until the model stops calling tools; the budget is
            // a safety net, not a task limit.
            var maxAgentRounds = agentEnabled ? 60 : 1;
            var emptyRetries = 0;
            for (var round = 0; round < maxAgentRounds; round++)
            {
                outcome.Rounds = round + 1;
                trace?.BeginRound(round + 1);
                var roundText = new StringBuilder();
                var streamed = new StringBuilder();
                var attempt = 0;
                while (true)
                {
                    var produced = false;
                    try
                    {
                        await foreach (var delta in StreamAsync(
                            connection, model, thinkingEnabled, promptTurns, cancellation.Token))
                        {
                            produced = true;
                            if (!string.IsNullOrEmpty(delta.Thinking))
                            {
                                thinking.Append(delta.Thinking);
                                // 推理增量也带时间进压缩流：思考了多久与写了多久是两件事。
                                trace?.ThinkingDelta(delta.Thinking);
                                Send("chat.thinking", new { requestId, content = delta.Thinking });
                            }

                            if (!string.IsNullOrEmpty(delta.Content))
                            {
                                roundText.Append(delta.Content);
                                // Only the text before a tool/thinking marker is user-visible.
                                // The protocol payload itself must never reach the UI.
                                var safe = AgentTools.StreamablePrefix(roundText.ToString());
                                if (safe.Length > streamed.Length
                                    && safe.StartsWith(streamed.ToString(), StringComparison.Ordinal))
                                {
                                    var tail = safe[streamed.Length..];
                                    streamed.Append(tail);
                                    assistant.Append(tail);
                                    // 每个可见增量推进一次计时流：轨迹里的 TTFT 与节奏就是从这里来的。
                                    trace?.Delta(tail);
                                    Send("chat.delta", new { requestId, content = tail });
                                }
                            }

                            if (delta.Usage is not null)
                            {
                                usage = delta.Usage;
                            }
                        }

                        break;
                    }
                    // Local thinking models stream reasoning tokens; if the installed model
                    // rejects the flag, retry once with it disabled.
                    catch (Exception exception) when (attempt == 0
                                                      && !produced
                                                      && thinkingEnabled
                                                      && exception.Message.Contains("think", StringComparison.OrdinalIgnoreCase))
                    {
                        thinkingEnabled = false;
                        attempt++;
                    }
                }

                var raw = roundText.ToString();

                // Providers that inline reasoning (`<think>…</think>`) rather than streaming a
                // reasoning channel: surface it once, then keep it out of the answer.
                var inlineThinking = AgentTools.ExtractThinking(raw, string.Empty);
                if (inlineThinking.Length > 0 && thinking.Length == 0)
                {
                    thinking.Append(inlineThinking);
                    Send("chat.thinking", new { requestId, content = inlineThinking });
                }

                // Anything that only became visible after a tool block still has to be shown.
                var finalVisible = AgentTools.Sanitize(raw);
                if (finalVisible.Length > streamed.Length
                    && finalVisible.StartsWith(streamed.ToString(), StringComparison.Ordinal))
                {
                    var tail = finalVisible[streamed.Length..];
                    assistant.Append(tail);
                    trace?.Delta(tail);
                    Send("chat.delta", new { requestId, content = tail });
                }

                // 这一轮模型自己写下的文字（可能只是计划，也可能就是最终答案）单独留一行：
                // 「收起后只保留最终回复」这个设置需要有东西可以收起。
                if (finalVisible.Trim().Length > 0)
                {
                    trace?.Assistant(finalVisible, round + 1, final: false);
                }

                var calls = agentEnabled ? AgentTools.Parse(raw) : [];
                if (calls.Count == 0)
                {
                    // An empty round is usually a protocol hiccup, not a refusal: nudge once
                    // or twice instead of showing the user an empty bubble.
                    if (agentEnabled
                        && AgentTools.Sanitize(raw).Trim().Length == 0
                        && emptyRetries < 2)
                    {
                        emptyRetries++;
                        agentContext?.AddNudge(
                            "(the previous round was empty)\n"
                            + "You produced no text and no tool call. Answer the user now; if you still "
                            + "need a file or a command, send exactly one tool call.");
                        if (agentContext is not null) promptTurns = agentContext.Build();
                        continue;
                    }
                    break;
                }

                emptyRetries = 0;
                var observations = new List<ToolObservation>(calls.Count);
                foreach (var call in calls)
                {
                    var toolClock = Stopwatch.StartNew();
                    var result = await workspaceFiles.ExecuteAsync(call, cancellation.Token);
                    toolClock.Stop();
                    outcome.ToolCalls++;
                    if (result.Ok)
                    {
                        outcome.OkCalls++;
                    }

                    var output = result.Output.Length > 8000
                        ? result.Output[..8000] + "\n…（输出已截断）"
                        : result.Output;
                    var argsJson = JsonSerializer.Serialize(call.Args);
                    trace?.Tool(call.Name, argsJson, result.Ok, output, toolClock.ElapsedMilliseconds);
                    Send("agent.tool", new { requestId, name = call.Name, ok = result.Ok, args = argsJson, output });
                    PrototypeLog.Write($"Agent tool {call.Name}: ok={result.Ok}");
                    observations.Add(new ToolObservation(call.Name, argsJson, result.Ok, output));
                }

                if (agentContext is not null)
                {
                    // Keep the model's own words, then the observations: a flat "tool step" list
                    // made it forget the plan it had just written down.
                    agentContext.AddRound(AgentTools.StripThinking(raw), observations);
                    promptTurns = agentContext.Build();
                    Send("agent.round", new
                    {
                        round = round + 1,
                        mode,
                        status = agentContext.Status(),
                        steps = agentContext.StepCount,
                        compactions = agentContext.Compactions,
                        tokens = agentContext.TokenCount,
                        budget = agentContext.Budget
                    });
                }

                if (round == maxAgentRounds - 1)
                {
                    const string notice = "\n\n（工具调用已达安全上限，如需继续请再发一条消息。）";
                    assistant.Append(notice);
                    Send("chat.delta", new { requestId, content = notice });
                }
            }

            stopwatch.Stop();
            var visible = new StringBuilder(AgentTools.StripToolBlocks(assistant.ToString()));
            outcome.Chars = visible.Length;
            CompleteRequest(requestId, model, visible, thinking, usage, stopwatch.ElapsedMilliseconds, ragOutcome);
            // The frontend needs to distinguish "no answer because nothing came back" from
            // "no answer because the tools did the work" — only the former may auto-retry.
            Send("chat.done", new
            {
                requestId,
                rounds = outcome.Rounds,
                toolCalls = outcome.ToolCalls,
                okCalls = outcome.OkCalls,
                chars = outcome.Chars
            });
            SendHistory();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            stopwatch.Stop();
            outcome.Cancelled = true;
            activeTrace?.Cancel();
            CompleteRequest(requestId, model,
                new StringBuilder(AgentTools.StripToolBlocks(assistant.ToString())),
                thinking, usage, stopwatch.ElapsedMilliseconds, ragOutcome);
            Send("chat.cancelled", new { requestId });
            SendHistory();
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            PrototypeLog.Write($"Chat request failed: {exception}");
            activeTrace?.Fail(exception.Message);
            // 即使一个字都没生成，这一轮也要把"为什么失败"留在轨迹里。
            CompleteRequest(requestId, model,
                new StringBuilder(AgentTools.StripToolBlocks(assistant.ToString())),
                thinking, usage, stopwatch.ElapsedMilliseconds, ragOutcome);

            Send("chat.error", new { requestId, message = exception.Message });
            SendHistory();
        }
        finally
        {
            // The outer SendChatAsync clears the cancellation token and releases the gate.
        }
    }

    /// <summary>
    /// Cancels the in-flight stream, waits for it to fully unwind, truncates the last answer,
    /// then starts a fresh stream. The gate guarantees old and new deltas never interleave.
    /// </summary>
    private async Task RegenerateAsync(string requestId, string mode)
    {
        generationCancellation?.Cancel();
        await generationGate.WaitAsync();
        try
        {
            if (turns.Count > 0 && turns[^1].Role == "assistant")
            {
                turns.RemoveAt(turns.Count - 1);
            }
            // The removed answer's sources die with it: pairing them with the new answer would
            // present evidence that was never used.
            ForgetCitationsFrom(turns.Count);
            var lastUser = turns.LastOrDefault(turn => turn.Role == "user");
            if (lastUser is null)
            {
                Send("error", new { message = "没有可以重新生成的消息。" });
                return;
            }
            await SendChatAsync(lastUser.Content, requestId, Array.Empty<string>(), mode, regenerating: true, lastRagMode, lastRagWorkspace);
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Regenerating failed: {exception}");
            Send("error", new { message = $"重新生成失败：{exception.Message}" });
        }
        finally
        {
            generationGate.Release();
        }
    }

    private async IAsyncEnumerable<OllamaChatDelta> StreamAsync(
        ProviderConnection connection,
        ModelConnection model,
        bool thinkingEnabled,
        IReadOnlyList<OllamaChatTurn> promptTurns,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (connection.IsLocal)
        {
            using var client = new OllamaClient(connection.BaseUrl);
            await foreach (var delta in client.StreamChatAsync(model.Id, promptTurns, thinkingEnabled, cancellationToken))
            {
                yield return delta;
            }

            yield break;
        }

        using var remote = new OpenAiCompatibleClient(connection.BaseUrl, connection.ApiKey, model.Url);
        await foreach (var delta in remote.StreamChatAsync(model.Id, promptTurns, cancellationToken))
        {
            yield return delta;
        }
    }

    private void CompleteRequest(
        string requestId,
        ModelConnection model,
        StringBuilder assistant,
        StringBuilder thinking,
        ChatUsage? usage,
        long elapsedMs,
        RagOutcome? rag = null)
    {
        if (assistant.Length == 0)
        {
            // 一个字都没生成的一轮同样发生过（工具跑了、或者流断了）。轨迹里要留下这一轮。
            CompleteTrace(usage?.InputTokens ?? 0, usage?.OutputTokens ?? 0, usage?.CachedTokens ?? 0, elapsedMs);
            return;
        }

        turns.Add(new OllamaChatTurn("assistant", assistant.ToString()));
        // Recorded before the save so the sources and the text are written in one step: a
        // half-saved pair (answer without sources) is what makes a restart show wrong evidence.
        if (rag is not null && rag.Mode != RagMode.Off)
        {
            RememberCitations(rag, turns.Count - 1, model.Id);
        }

        // Anything the model wrote as a fenced code block becomes a real file in the
        // workspace, so the embedded IDE always shows what the AI actually produced.
        if (workspace.SaveGeneratedCodeBlocks(assistant.ToString(), activeConversationId ?? "inbox") > 0)
        {
            Send("workspace.state", workspace.Payload());
        }

        var input = usage?.InputTokens ?? EstimateTokens(string.Concat(turns.Select(turn => turn.Content)));
        var output = usage?.OutputTokens ?? EstimateTokens(assistant.ToString());
        var cached = Math.Min(usage?.CachedTokens ?? 0, input);
        var durationMs = usage is { DurationMs: > 0 } ? usage.DurationMs : elapsedMs;
        var priced = TryPrice(model, out _, out _);
        var cost = priced ? CalculateCost(model, input, cached, output) : 0;

        sessionInputTokens += input;
        sessionOutputTokens += output;
        sessionCachedTokens += cached;
        sessionCostUsd += cost;

        SaveCurrentConversation();

        var seconds = Math.Max(durationMs, 1) / 1000d;
        Send("chat.usage", new
        {
            requestId,
            inputTokens = input,
            outputTokens = output,
            cachedTokens = cached,
            costUsd = cost,
            // $0 only means "free" when the price is actually known; otherwise say so.
            priced,
            local = settings.GetSelectedConnection().IsLocal,
            durationMs,
            tokensPerSecond = Math.Round(output / seconds, 1),
            totals = new
            {
                inputTokens = sessionInputTokens,
                outputTokens = sessionOutputTokens,
                cachedTokens = sessionCachedTokens,
                costUsd = sessionCostUsd,
                requests = conversations.FirstOrDefault(item => item.Id == activeConversationId)?.RequestCount ?? 0
            }
        });
        CompleteTrace(input, output, cached, durationMs);
    }

    private static double CalculateCost(ModelConnection model, int input, int cached, int output)
    {
        var uncached = Math.Max(0, input - cached);
        var cachePrice = model.CacheReadPricePerMTok > 0
            ? model.CacheReadPricePerMTok
            : model.InputPricePerMTok;
        return uncached / 1_000_000d * model.InputPricePerMTok
               + cached / 1_000_000d * cachePrice
               + output / 1_000_000d * model.OutputPricePerMTok;
    }

    /// <summary>
    /// Whether the price table actually knows this model. A missing price must never render as
    /// $0 — that reads as "free" and hides the fact that nothing was priced at all.
    /// </summary>
    private static bool TryPrice(ModelConnection model, out double inputPerMTok, out double outputPerMTok)
    {
        inputPerMTok = model.InputPricePerMTok;
        outputPerMTok = model.OutputPricePerMTok;
        return inputPerMTok > 0 || outputPerMTok > 0;
    }

    private static int EstimateTokens(string text) => TokenBudget.Estimate(text);

    private int CountAssistantTurns() => turns.Count(turn => turn.Role == "assistant");
}
