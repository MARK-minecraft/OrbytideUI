'use strict';
/* ---------- 桥消息 ---------- */
function setVaultMode(mode) {
  $('#vaultScrim').hidden = false;
  $('#vaultForms').classList.remove('hidden');
  $('#recoveryPanel').classList.add('hidden');
  $('#setupForm').classList.toggle('hidden', mode !== 'setup');
  $('#unlockForm').classList.toggle('hidden', mode !== 'unlock');
  $('#vaultTitle').textContent = mode === 'setup' ? '创建加密历史库' : '解锁聊天历史';
  $('#vaultDescription').textContent = mode === 'setup' ? '为本机聊天记录设置密码。密码不会发送给模型。' : '输入密码以解锁本机加密聊天历史。';
  $('#vaultError').textContent = '';
}
function renderVaultHint(mode) {
  if (mode) state.vault = mode;
  const button = $('#vaultBtn');
  if (!button) return;
  const outstanding = state.vault === 'setup' || state.vault === 'unlock';
  button.hidden = !outstanding;
  if (!outstanding) return;
  button.textContent = state.vault === 'setup' ? '加密' : '解锁';
  button.title = state.vault === 'setup'
    ? '为聊天历史开启本机加密；不开启也能正常对话，只是记录不会保存'
    : '输入密码解锁本机加密历史；不解锁也能正常对话';
}
function handleMessage(event) {
  const { type, payload = {} } = event.data || {};
  if (isPanelEvent(type)) return handlePanelEvent(type, payload);
  if (isWorkEvent(type)) return handleWorkEvent(type, payload);
  switch (type) {
    case 'bootstrap':
      state.catalog = payload.catalog || {};
      if (payload.context) {
        activeMaxInput = payload.context.maxInputTokens || 0;
        budgetEstimated = !!payload.context.budgetEstimated;
      }
      diagnostics = payload.diagnostics || diagnostics;
      crashLog = payload.crashLog || '';
      state.dataRoot = payload.dataRoot || state.dataRoot;
      if (payload.developerMode !== undefined) applyDeveloperMode(!!payload.developerMode);
      if (crashLog) showCrashBanner();
      if (diagnostics && diagnostics.items && !diagnostics.ok) renderProbeBanner();
      renderContextChip();
      renderVaultHint(payload.vaultState || 'setup');
      break;

    case 'chat.started': {
      requestId = payload.requestId;
      {
        const provider = currentProvider();
        let host = '';
        try { host = provider?.baseUrl ? new URL(provider.baseUrl).host : ''; } catch { host = ''; }
        lastCallMeta = {
          model: payload.model || state.selectedModelId || '',
          provider: payload.connectionName || provider?.name || '',
          api: provider?.apiType || 'chat-completions',
          host,
          durationMs: 0,
          at: new Date().toLocaleTimeString('zh-CN', { hour12: false }),
          mode: payload.mode || currentMode(),
          injected: 0
        };
      }
      showChat(app.dataset.state === 'empty');
      setPage('chat');
      if (!pendingRegenerate) {
        trailReset();
        if (currentMode() !== 'chat') {
          trailPush({
            kind: 'round',
            title: '任务开始',
            badge: MODE_LABELS[currentMode()],
            body: String(payload.text || '').slice(0, 400) + (payload.text && payload.text.length > 400 ? '…' : '')
          });
        }
      }
      $('#title').textContent = payload.title || '对话';
      $('#subtitle').textContent = payload.connectionName || '';
      if (payload.maxInputTokens !== undefined) {
        activeMaxInput = payload.maxInputTokens;
        budgetEstimated = !!payload.budgetEstimated;
      }
      // 重新生成时 C# 会重放同一条用户消息，前端不要重复插入气泡。
      const regenerated = pendingRegenerate || !!payload.regenerating;
      pendingRegenerate = false;
      if (!regenerated) appendMessage('user', payload.text || '', payload.attachments || []);
      pendingAttachments = [];
      renderAttachments();
      activeAssistantText = '';
      activeSystemPrompt = '';
      activeAssistantBody = startAssistantMessage();
      $('#heroInput').value = '';
      hideSlash();
      $('#connectionStatus').textContent = `${regenerated ? '正在重新生成' : '正在生成'} · ${payload.model}`;
      $('#saveStatus').textContent = '已保存';
      startStreamClock();
      setSendBusy(true);
      renderContextChip();
      break;
    }
    case 'chat.thinking':
      if (payload.requestId !== requestId || !activeThink) break;
      activeThinkText += payload.content || '';
      stream.chars += (payload.content || '').length;
      activeThink.hidden = false;
      activeThink.open = true;
      activeThink.querySelector('.tb').textContent = activeThinkText;
      activeThink.querySelector('.tmeta').textContent = `~${fmtTok(activeThinkText.length / 2.4)}`;
      scrollThread();
      break;
    case 'chat.retrieval':
      // 迟到的检索结果不能画到新一轮的气泡上。
      if (payload.requestId && requestId && payload.requestId !== requestId) break;
      showRetrieval(payload);
      break;
    case 'chat.delta':
      if (payload.requestId !== requestId || !activeAssistantBody) break;
      activeAssistantText += payload.content || '';
      stream.chars += (payload.content || '').length;
      scheduleAssistantRender();
      break;
    case 'chat.usage': {
      // A late tail from a finished request must not be charged to the one now running.
      if (payload.requestId && requestId && payload.requestId !== requestId) break;
      if (payload.totals) totals = payload.totals;
      else {
        totals.inputTokens += payload.inputTokens || 0;
        totals.outputTokens += payload.outputTokens || 0;
        totals.cachedTokens += payload.cachedTokens || 0;
        totals.costUsd += payload.costUsd || 0;
      }
      costPriced = payload.priced !== false;
      stopStreamClock();
      lastCallMeta.durationMs = payload.durationMs || 0;
      const reported = Number(payload.tokensPerSecond);
      const measured = stream.startedAt && stream.chars
        ? stream.chars / 2.4 / Math.max(0.1, (performance.now() - stream.startedAt) / 1000)
        : 0;
      const finalRate = Number.isFinite(reported) && reported > 0 ? reported : measured;
      // 输入框下面那行要用同一个速率：状态栏是"这一刻"，统计行是"这一次"。
      lastCallMeta.tokensPerSecond = finalRate;
      // 上下文占用取这一次真实发出去的输入量，而不是重画后的字符估算。
      lastCallMeta.inputTokens = Number(payload.inputTokens) || lastCallMeta.inputTokens;
      $('#connectionStatus').textContent = finalRate > 0 && state.developerMode
        ? `已完成 · ${state.selectedModelId} · ${finalRate.toFixed(1)} tok/s`
        : `已完成 · ${state.selectedModelId}`;
      // 账单口径只对需要它的人有意义：默认不显示。
      $('#tokenStatus').textContent = state.developerMode
        ? `Token ${fmtTok(payload.inputTokens)} in / ${fmtTok(payload.outputTokens)} out`
        : '';
      $('#devStatus').textContent = state.developerMode
        ? [lastCallMeta.model, lastCallMeta.api, lastCallMeta.host].filter(Boolean).join(' · ')
        : '';
      updateSummary();
      renderContextChip();
      break;
    }
    case 'chat.done': {
      // Never let a stale completion tear down the bubble of a newer request.
      if (payload.requestId && requestId && payload.requestId !== requestId) break;
      const finishedId = payload.requestId || requestId;
      const toolCalls = Number(payload.toolCalls || 0);
      const reportedChars = Number(payload.chars || 0);
      const empty = reportedChars === 0 && (activeAssistantText || '').trim().length === 0;
      requestId = '';
      stopStreamClock();
      setSendBusy(false);

      // 空气泡：一个字符都没有、也没跑过工具，说明是协议抖动而不是拒绝回答。
      // 删掉气泡让后端重试一次；后端会再次校验「没有成功的工具调用」才动手。
      if (empty && toolCalls === 0 && finishedId && !retriedRequests.has(finishedId)) {
        retriedRequests.add(finishedId);
        flushAssistantRender();
        if (activeAssistantRow) activeAssistantRow.remove();
        activeAssistantRow = null;
        activeAssistantBody = null;
        activeThink = null;
        activeAssistantText = '';
        $('#speedStatus').textContent = '0.0 tok/s';
        $('#connectionStatus').textContent = '没有收到内容，正在重试…';
        post('chat.retry', { requestId: finishedId, mode: currentMode() });
        showToast('模型没有返回内容，已自动重试一次');
        break;
      }

      $('#connectionStatus').textContent = `已完成 · ${state.selectedModelId}`;
      $('#saveStatus').textContent = state.vault === 'unlocked' ? '已加密保存' : (state.developerMode ? '仅当前窗口' : '');
      const elapsed = stream.startedAt ? Math.max(0.1, (performance.now() - stream.startedAt) / 1000) : 0;
      const chars = activeAssistantText.length;
      // 生成结束后蓝字归零，避免看起来还在接收；最终耗时只在开发者模式下补进状态句。
      setSpeedIdle();
      if (state.developerMode && elapsed) {
        $('#connectionStatus').textContent += ` · ${elapsed.toFixed(1)}s · ${fmtTok(chars)} 字符`;
      }
      flushAssistantRender();

      // 工具真的跑过：气泡留着，说明为什么没有文字；第二次仍然空：说明原因而不是留灰框。
      if (empty) {
        const note = toolCalls > 0
          ? '工具已执行完成，但模型没有生成说明。展开右侧轨迹可以看到每一步的结果；需要继续就再发一条消息。'
          : '模型这次没有返回任何内容（已自动重试一次）。可以稍后再发，或换一个模型试试。';
        if (activeAssistantBody) activeAssistantBody.innerHTML = `<p class="muted">${esc(note)}</p>`;
        if (activeAssistantRow) {
          activeAssistantRow.dataset.raw = note;
          appendMessageActions(activeAssistantRow, note);
        }
        if (activeThink) activeThink.hidden = true;
        activeAssistantBody = null;
        activeThink = null;
        activeAssistantRow = null;
        renderContextChip();
        break;
      }

      if (activeThink && !activeThink.hidden) {
        activeThink.open = false;
        activeThink.querySelector('.tdot').style.display = 'none';
        activeThink.querySelector('.ttl').textContent = '思考过程';
        activeThink.querySelector('.tmeta').textContent = `~${fmtTok(estimateTokenCount(activeThinkText))}`;
      }
      if (activeAssistantRow) {
        const clean = assistantVisibleText();
        activeAssistantRow.dataset.raw = clean;
        appendMessageActions(activeAssistantRow, clean);
        foldLongBody(activeAssistantRow, false);
      }
      if (trail.length) {
        trailPush({
          kind: 'round',
          title: '收尾 · 输出最终回答',
          badge: `${fmtTok(activeAssistantText.length)} 字符`,
          body: '本轮不再调用工具，Agent 直接给出结论。'
        });
      }
      activeAssistantBody = null;
      activeThink = null;
      activeAssistantRow = null;
      renderContextChip();
      // 「排队发送」：这一轮是自然结束的，用户在那期间敲的那条现在补发，不打断也不丢。
      flushQueuedSend();
      break;
    }
    case 'chat.cancelled':
      if (payload.requestId && requestId && payload.requestId !== requestId) break;
      requestId = '';
      stopStreamClock();
      setSendBusy(false);
      $('#connectionStatus').textContent = '已停止生成';
      flushAssistantRender();
      if (activeAssistantRow) {
        const clean = assistantVisibleText();
        activeAssistantRow.dataset.raw = clean;
        appendMessageActions(activeAssistantRow, clean);
      }
      activeAssistantBody = null;
      activeThink = null;
      activeAssistantRow = null;
      if (queuedRegenerate) {
        const target = queuedRegenerate;
        queuedRegenerate = null;
        window.setTimeout(() => regenerateAnswer(target), 80);
      }
      // 用户在生成中按了发送：旧流已经确认停下，这一条现在自动发出。
      flushQueuedSend();
      break;
    case 'chat.error':
      if (payload.requestId && requestId && payload.requestId !== requestId) break;
      requestId = '';
      stopStreamClock();
      setSendBusy(false);
      setSpeedIdle();
      if (activeAssistantBody) {
        const failure = payload.message || '请求失败';
        activeAssistantBody.innerHTML = renderMarkdown(activeAssistantText ? `${activeAssistantText}\n\n**请求失败**：${failure}` : `**请求失败**：${failure}`);
        if (activeAssistantRow) {
          activeAssistantRow.dataset.raw = assistantVisibleText();
          appendMessageActions(activeAssistantRow, assistantVisibleText());
        }
        activeAssistantBody = null;
        activeAssistantRow = null;
      } else {
        // 失败发生在 chat.started 之前（没填密钥、模型不可用、工作区写不进去……）：
        // 这时页面连一个气泡都没有。以前只留一个几秒就消失的 toast，用户看到的就是
        // 「点了发送没反应」。失败必须像回答一样留在对话里，并且能直接去修。
        showChat(false);
        const text = `**这条没有发出去**：${payload.message || '请求失败'}`;
        const row = appendMessage('assistant', text).parentElement;
        if (row) {
          row.dataset.raw = text;
          appendMessageActions(row, text);
          appendFixAction(row, payload.message || '');
        }
      }
      $('#connectionStatus').textContent = '请求失败';
      showToast(payload.message || '请求失败');
      break;
    case 'chat.retry.denied':
      $('#connectionStatus').textContent = '没有生成内容';
      showToast(payload.message || '未重试');
      break;

    case 'ipc.error':
      // The host did not recognise a command the page sent. Loud in the console, quiet in the UI:
      // the user cannot act on it, but a developer needs to see the exact command name.
      console.warn(`[ipc] 命令未被宿主识别: ${payload.type || '?'} — ${payload.message || ''}`);
      break;
    case 'error': showToast(payload.message || '操作失败'); break;
    default:
      // A typo in an event name used to vanish without a trace. Silent in production, precise
      // when the page is opened with ?debug=1: the generated contract tells the two failures
      // apart — the host sent something undeclared, or the page forgot to handle what is declared.
      if (document.documentElement.dataset.debug === '1') {
        const declared = window.IPC && window.IPC.isEvent(type);
        console.warn(declared
          ? `[ipc] ${type} 已在契约中声明，但页面没有对应的处理分支`
          : `[ipc] ${type} 未在 Ipc/Contracts.cs 中声明`);
      }
      break;
  }
}
if (bridge) bridge.addEventListener('message', handleMessage); else $('#connectionStatus').textContent = '请从 OrbytideUI 桌面应用启动';

