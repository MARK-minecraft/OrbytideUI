'use strict';

const WORK_EVENTS = new Set([
  'net.stats',
  'net.notice',
  'proxy.state',
  'proxy.state.changed',
  'proxy.saved',
  'proxy.imported',
  'proxy.delays',
  'proxy.log',
  'compact.started',
  'compact.done',
  'compact.error',
  'attachment.added',
  'attachment.removed',
  'attachment.error',
  'attachment.notice',
  'workspace.state',
  'ide.state',
  'ide.opening',
  'ide.installed',
  'agent.prompt',
  'agent.round',
  'agent.tool',
]);

function isWorkEvent(type) { return WORK_EVENTS.has(type); }

function handleWorkEvent(type, payload) {
  switch (type) {
    case 'net.stats': netTick(payload); break;
    case 'net.notice': if (payload.message) showToast(payload.message); break;
    case 'proxy.state':
      state.proxy = { config: payload.config, status: payload.status };
      updateNetState({ ...payload.status, available: payload.available });
      if (state.proxy && !$('#paneProxy').classList.contains('hidden')) renderProxy();
      break;
    case 'proxy.state.changed':
      if (state.proxy) state.proxy.status = payload;
      updateNetState(payload);
      if (!$('#paneProxy').classList.contains('hidden')) paintProxy();
      break;
    case 'proxy.saved': showToast(payload.message || '代理配置已保存'); break;
    case 'proxy.imported': showToast(payload.message || '导入完成'); break;
    case 'proxy.delays': {
      const delayBtn = document.querySelector('[data-p="delay"]');
      if (payload.pending) {
        if (delayBtn) { delayBtn.disabled = true; delayBtn.textContent = '正在测试…'; }
        if (payload.message) showToast(payload.message);
        break;
      }
      if (payload.partial) {
        // 逐个回传：合并进现有结果，界面边测边亮，不弹 40 次 toast。
        Object.assign(state.delays, payload.delays || {});
        if (delayBtn && payload.message) delayBtn.textContent = payload.message.replace('正在测试节点延迟… ', '测试中 ');
      } else {
        state.delays = payload.delays || {};
        if (delayBtn) { delayBtn.disabled = false; delayBtn.textContent = '测所有节点延迟'; }
        if (payload.message) showToast(payload.message);
      }
      paintProxyNodes();
      break;
    }
    case 'proxy.log':
      state.proxyLog = payload.text || '';
      $('#proxyLogCard').hidden = false;
      $('#proxyLog').textContent = state.proxyLog || '（暂无）';
      break;
    case 'compact.started':
      compactRequestId = payload.requestId || compactRequestId;
      startCompactPill();
      $('#dlMeta').textContent = `${payload.messages || 0} 条消息 · 约 ${fmtTok(payload.beforeTokens)} tok`;
      break;
    case 'compact.done': {
      compactRequestId = '';
      if (payload.totals) { totals = payload.totals; updateSummary(); }
      const base = `压缩前约 ${fmtTok(payload.beforeTokens)} tok → 摘要约 ${fmtTok(payload.afterTokens)} tok · 消耗 ${fmtTok(payload.inputTokens)} in / ${fmtTok(payload.outputTokens)} out · ${fmtCost(payload.costUsd, payload.priced !== false, !!payload.local)}`;
      dlFinish('压缩完成', base, 'done');
      $('#messages').replaceChildren();
      appendCompactMessage(payload.summary, base);
      showChat();
      $('#connectionStatus').textContent = '上下文已压缩';
      $('#tokenStatus').textContent = `Token ${fmtTok(totals.inputTokens)} in / ${fmtTok(totals.outputTokens)} out`;
      renderContextChip();
      showToast(`已压缩：移除 ${payload.removed} 条消息，保留摘要`);
      break;
    }
    case 'compact.error':
      compactRequestId = '';
      dlFinish('压缩失败', (payload.message || '压缩失败').slice(0, 42), 'bad');
      showToast(payload.message || '压缩失败');
      break;
    case 'attachment.added': {
      if (pendingAnythingUpload && payload.file?.id === pendingAnythingUpload.id) {
        const target = pendingAnythingUpload;
        pendingAnythingUpload = null;
        post('anything.upload', { path: payload.file.path, workspace: target.workspace, requestId: newRequestId() });
      }
      const file = payload.file || {};
      const index = pendingAttachments.findIndex(item => item.id === file.id);
      if (index >= 0) pendingAttachments[index] = { ...file, status: 'ready' };
      renderAttachments();
      break;
    }
    case 'attachment.removed':
      pendingAttachments = pendingAttachments.filter(item => item.id !== payload.id);
      renderAttachments();
      break;
    case 'attachment.error':
      pendingAttachments = pendingAttachments.filter(item => item.status !== 'busy');
      renderAttachments();
      showToast(payload.message || '附件添加失败');
      break;
    case 'attachment.notice': showToast(payload.message || '大文件已按上下文预算摘录'); break;
    case 'workspace.state':
      state.workspace = { root: payload.root || '', files: payload.files || [] };
      refreshWorkspacePane();
      break;
    case 'ide.state': {
      const previous = state.ide?.message || '';
      state.ide = payload;
      if (payload.installing) $('#connectionStatus').textContent = `正在安装 VS Code Server… ${payload.progress || 0}%`;
      else if (payload.running) $('#connectionStatus').textContent = `代码工作区 · localhost:${payload.port}`;
      if (payload.message && payload.message !== previous && /失败|超时|未找到|取消/.test(payload.message)) showToast(payload.message);
      refreshWorkspacePane();
      break;
    }
    case 'ide.opening': showToast(payload.message || '正在打开代码工作区…'); break;
    case 'ide.installed': showToast(payload.message || 'VS Code Server 安装完成'); break;
    case 'agent.prompt': {
      // 前置词不进正文：默认折叠成一个抽屉，点开才看得到，同时写进轨迹页。
      activeSystemPrompt = String(payload.text || '');
      lastCallMeta.injected = activeSystemPrompt.length;
      lastCallMeta.mode = payload.mode || lastCallMeta.mode;
      const modeLabel = MODE_LABELS[payload.mode] || payload.mode || 'Agent';
      if (activeAssistantRow && !activeAssistantRow.querySelector('.promptdrawer')) {
        const drawer = document.createElement('details');
        drawer.className = 'think promptdrawer';
        drawer.innerHTML = `<summary><span class="caret">›</span><span class="ttl">已注入 ${esc(modeLabel)} 前置词</span><span class="tmeta">${fmtTok(activeSystemPrompt.length)} 字符 · 已隐藏</span></summary><div class="tb"></div>`;
        drawer.querySelector('.tb').textContent = activeSystemPrompt;
        activeAssistantRow.insertBefore(drawer, activeAssistantRow.querySelector('.body'));
      }
      trailPush({
        kind: 'prompt',
        title: `系统前置词 · ${modeLabel}`,
        badge: '默认折叠注入',
        body: activeSystemPrompt
      });
      break;
    }
    case 'agent.round': {
      const round = Number(payload.round) || 0;
      const steps = payload.steps ?? 0;
      const compactions = payload.compactions ?? 0;
      trailPush({
        kind: 'round',
        title: `第 ${round} 轮 · 自我调用`,
        badge: '结果已回灌，继续决策',
        body: [
          payload.status || `工具轮次 ${steps} · 独立上下文约 ${payload.tokens || 0} tokens（预算 ${payload.budget || 0}）· 压缩 ${compactions} 次`,
          '模型带着最新工具结果被再次调用：信息够就收尾，不够就再调一个工具。普通对话没有这一步。'
        ].join('\n')
      });
      break;
    }
    case 'agent.tool': {
      const name = payload.name || 'tool';
      const ok = !!payload.ok;
      const argsRaw = String(payload.args || '');
      const output = String(payload.output || '');
      let argsText = argsRaw;
      try {
        const parsed = JSON.parse(argsRaw || '{}');
        argsText = Object.entries(parsed).map(([key, value]) => `${key} = ${typeof value === 'string' ? value : JSON.stringify(value)}`).join('\n');
      } catch { /* 参数不是合法 JSON 就原样展示 */ }
      const argsInline = argsText.replace(/\s+/g, ' ').slice(0, 96);
      const row = document.createElement('article');
      row.className = 'message tool';
      const longOutput = output.length > 600;
      const parsed = splitToolNotice(output);
      mount(row, `<div class="who"><i></i>AGENT TOOL · ${esc(name)}</div>
        <div class="toolcard ${ok ? 'ok' : 'bad'}">
          <div class="toolhead"><b>${esc(name)}</b><span class="tstat">${ok ? '执行成功' : '执行失败'}</span></div>
          ${argsInline ? `<div class="targsline" title="${esc(argsText)}">${esc(argsInline)}</div>` : ''}
          ${noticeHtml(parsed.notice)}
          ${parsed.notice && longOutput
            ? `<details class="tbody"><summary>展开完整输出 · ${fmtTok(output.length)} 字符</summary><pre>${esc(output.slice(0, 8000))}</pre></details>`
            : !parsed.notice && longOutput
              ? `<details class="tbody"${ok ? '' : ' open'}><summary>${ok ? '展开执行结果' : '查看失败原因'} · ${fmtTok(output.length)} 字符</summary><pre>${esc(output.slice(0, 8000))}</pre></details>`
              : !parsed.notice ? `<pre>${esc(output.slice(0, 8000))}</pre>` : ''}
        </div>`);
      $('#messages').append(row);
      scrollThread();
      trailPush({
        kind: 'tool',
        title: name,
        badge: ok ? '成功' : '失败',
        ok,
        args: argsText,
        body: output
      });
      break;
    }
    default:
return false;
  }
  return true;
}
