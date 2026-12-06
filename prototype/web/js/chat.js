'use strict';
/* ---------- 模式（对话 / Agent）与双页面（对话 / 轨迹） ---------- */
const MODE_LABELS = { chat: '对话', agent: 'Agent', search: '搜索' };
const MODE_HINTS = { chat: '', agent: '工具循环' };
const MODE_PLACEHOLDERS = {
  chat: '描述你的想法，或拖入 / 粘贴图片与文件…',
  agent: '让 Agent 动手：读代码、改文件、跑命令…'
};
let searchRequested = false;   // 一次性搜索：与模式无关，任意模式都能点
function currentMode() { return state.mode === 'agent' ? 'agent' : 'chat'; }

/* ---------- 知识库（RAG）开关 ----------
   默认关闭：普通聊天绝不被偷偷发去检索。三种取值：
   off   —— 不检索；
   chat  —— 先检索，把片段作为参考，模型仍可自由回答；
   query —— 只依据检索结果回答，没有可靠来源就明确拒答。 */
const RAG_LABELS = { off: '关', chat: '参考', query: '仅资料' };
const RAG_HINTS = {
  off: '普通对话：不检索知识库',
  chat: '先用知识库补充资料，模型可结合常识回答',
  query: '只依据知识库回答；没有可靠来源时明确拒答'
};
function ragMode() {
  const mode = state.ragMode === 'chat' || state.ragMode === 'query' ? state.ragMode : 'off';
  // 没有可用空间时，「参考/仅资料」没有意义：显式退回关闭，避免发一个必然失败的请求。
  return mode !== 'off' && !(state.kbWorkspaces || []).length ? 'off' : mode;
}
function ragWorkspaceSlug() {
  const saved = state.ragWorkspace || '';
  const list = state.kbWorkspaces || [];
  if (saved && list.some(item => item.slug === saved)) return saved;
  return list[0]?.slug || '';
}
function renderRagControl() {
  const button = $('#ragBtn');
  const select = $('#ragWorkspace');
  if (!button) return;
  const mode = ragMode();
  button.textContent = `知识库：${RAG_LABELS[mode]}`;
  button.classList.toggle('on', mode !== 'off');
  button.title = `${RAG_HINTS[mode]}（点击切换）`;
  if (!select) return;
  const list = state.kbWorkspaces || [];
  select.hidden = mode === 'off' || list.length === 0;
  if (!select.hidden) {
    const current = ragWorkspaceSlug();
    select.replaceChildren(...list.map(item => {
      const option = document.createElement('option');
      option.value = item.slug;
      option.textContent = item.name || item.slug;
      option.selected = item.slug === current;
      return option;
    }));
  }
}
function setRagMode(mode, announce = true) {
  const next = mode === 'chat' || mode === 'query' ? mode : 'off';
  if (next !== 'off' && !(state.kbWorkspaces || []).length) {
    showToast('还没有知识空间：先在知识库面板创建并导入文档');
    return;
  }
  state.ragMode = next;
  try { localStorage.setItem('orbytide.ragMode', next); } catch { /* 隐私模式忽略 */ }
  renderRagControl();
  if (announce) showToast(RAG_HINTS[next]);
}
function cycleRagMode() {
  const order = ['off', 'chat', 'query'];
  const index = order.indexOf(ragMode());
  setRagMode(order[(index + 1) % order.length]);
}
function effectiveMode() { return searchRequested ? 'search' : currentMode(); }
function setSearch(on, announce = true) {
  searchRequested = !!on;
  const btn = $('#searchBtn');
  if (btn) btn.classList.toggle('on', searchRequested);
  if (announce) showToast(searchRequested ? '本次提问先搜索工作区' : '已关闭本次搜索');
}
function setMode(mode, announce = true) {
  const next = mode === 'agent' ? 'agent' : 'chat';
  const changed = next !== state.mode;
  state.mode = next;
  $$('#modeSeg button').forEach(button => button.classList.toggle('on', button.dataset.mode === next));
  const hint = $('#modeHint');
  if (hint) {
    hint.textContent = MODE_HINTS[next];
    hint.classList.toggle('agent', next === 'agent');
  }
  const composer = $('#heroComposer');
  if (composer) composer.dataset.mode = next;
  const input = $('#heroInput');
  if (input) input.placeholder = MODE_PLACEHOLDERS[next];
  try { localStorage.setItem('orbytide.mode', next); } catch { /* 忽略隐私模式写入失败 */ }
  if (announce && changed) showToast(`已切到${MODE_LABELS[next]}模式`);
}
function setPage(page, announce = false) {
  state.page = page === 'trail' ? 'trail' : 'chat';
  $$('#pageTabs button').forEach(button => button.classList.toggle('on', button.dataset.page === state.page));
  const onTrail = state.page === 'trail';
  $('#trailPane').hidden = !onTrail;
  if (onTrail) {
    $('#thread').hidden = true;
    $('#summary').hidden = true;
    renderTrail();
    // 磁盘上的轨迹才是事实：进页面先问宿主要一次。
    post('trajectory.get', { requestId: `tr-${Date.now().toString(36)}` });
  } else {
    $('#thread').hidden = app.dataset.state !== 'chat';
    updateSummary();
    scrollThread();
  }
  if (announce) showToast(onTrail ? 'Agent 轨迹页' : '回到对话');
}

/* ---------- 轨迹（工单 09） ----------
   这一页读的是宿主落盘的 trace.json：系统提示词、用户、检索片段、每轮助手文字、
   每次工具调用与输出。页面自己只保留"本轮还在跑"的实时事件，其余都以磁盘为准，
   所以重启之后轨迹还是同一份。 */
function flushQueuedSend() {
  if (!queuedSendText) return;
  const text = queuedSendText;
  clearQueueBar();
  const input = $('#heroInput');
  if (!input) return;
  input.value = text;
  window.setTimeout(() => submit(input), 60);
}

function nowClock() { return new Date().toLocaleTimeString('zh-CN', { hour12: false }); }
/* 后端工具协议里的结构化提示：超时是宿主限制，不是命令失败；文件不存在要引导 list_dir。 */
function splitToolNotice(output) {
  const text = String(output || '');
  const match = /^【(系统提示|错误)：([^\n】]+)】([\s\S]*)$/.exec(text);
  if (!match) return { notice: null, rest: text.trimEnd() };
  return {
    notice: { kind: match[1] === '系统提示' ? 'warn' : 'err', title: match[2], detail: match[3].trim() },
    rest: match[3].trim()
  };
}
function noticeHtml(notice) {
  if (!notice) return '';
  const icon = notice.kind === 'warn' ? '!' : '×';
  return `<div class="toolnotice ${notice.kind}"><i>${icon}</i><div><b>【${notice.kind === 'warn' ? '系统提示' : '错误'}：${esc(notice.title)}】</b>${notice.detail ? `<span>\n${esc(notice.detail)}</span>` : ''}</div></div>`;
}
function trailReset() {
  trail.length = 0;
  trailSeq = 0;
  renderTrail();
}
function trailPush(entry) {
  trail.push({ id: ++trailSeq, at: nowClock(), ...entry });
  renderTrail();
}

const STEP_LABELS = { system: '系统', user: '用户', context: '上下文', assistant: '助手', tool: '工具' };

function fmtMs(ms) {
  const value = Number(ms) || 0;
  if (value < 1000) return `${value} ms`;
  if (value < 60000) return `${(value / 1000).toFixed(1)} s`;
  const minutes = Math.floor(value / 60000);
  return `${minutes} 分 ${Math.round((value % 60000) / 1000)} 秒`;
}

/* 长文本一律折叠：轨迹是拿来对照的，不是第二份聊天记录。 */
function traceText(text, cls = '') {
  const body = String(text || '');
  if (!body) return '';
  if (body.length <= 320) return `<pre class="tpre ${cls}">${esc(body)}</pre>`;
  return `<details class="tmore"><summary>${esc(body.slice(0, 150).replace(/\s+/g, ' '))}… · ${body.length} 字符</summary><pre class="tpre ${cls}">${esc(body)}</pre></details>`;
}

function traceStepHtml(step) {
  const kind = STEP_LABELS[step.kind] ? step.kind : 'context';
  const detail = state.prefs.stepDetail;
  if (kind === 'tool' && detail === 'hidden') return '';
  if (kind === 'assistant' && state.prefs.collapsedReply === 'final' && !step.final) return '';
  const label = kind === 'tool' ? (step.name || 'tool') : STEP_LABELS[kind];
  const time = step.ms ? `<span class="tsms">${fmtMs(step.ms)}</span>` : '';
  // 首字与增量来自落盘的计时流（assistant/message.stream），不是估算：
  // 首字回答"等了多久"，增量回答"是流畅还是卡顿"。
  const ttft = kind === 'assistant' && Number.isFinite(Number(step.ttftMs))
    ? `<span class="tttft" title="从请求发出到第一个 token 落地">首字 ${fmtMs(step.ttftMs)}</span>`
    : '';
  const deltas = kind === 'assistant' && Number(step.deltaCount) > 0
    ? `<span class="tsms" title="模型真实吐出的增量个数">${Number(step.deltaCount)} 增量</span>`
    : '';
  const bad = kind === 'tool' && step.ok === false;
  let body = '';
  if (kind === 'tool') {
    body = detail === 'simple'
      ? traceText(String(step.text || '').split('\n').slice(0, 2).join('\n'))
      : `${step.args ? `<div class="tsargs">${esc(String(step.args).replace(/\s+/g, ' ').slice(0, 200))}</div>` : ''}${traceText(step.text, 'toolout')}`;
  } else {
    // 上下文行要说明"这是哪一段"：检索片段有来源标题，附件有文件名。
    const head = kind === 'context' && step.label && step.label !== STEP_LABELS.context
      ? `<span class="tlabel">${esc(step.label)}</span>`
      : '';
    body = head + traceText(step.text);
  }
  return `<div class="tsrow k-${kind}${bad ? ' bad' : ''}">
    <span class="tk">${esc(label)}</span>
    <div class="tval">${body || '<span class="muted">（空）</span>'}</div>
    ${ttft}${deltas}${time}
  </div>`;
}

function traceTurnHtml(turn, index, live) {
  const steps = (turn.steps || []).map(traceStepHtml).filter(Boolean).join('');
  if (!steps) return '';
  const mode = MODE_LABELS[turn.mode] || turn.mode || '对话';
  const time = turn.at ? `<span class="tmuted">${esc(turn.at)}</span>` : '';
  const dur = turn.durationMs ? `<span class="tmuted">${fmtMs(turn.durationMs)}</span>` : '';
  const tools = turn.toolCalls ? `<span class="tmuted">${turn.toolCalls} 次调用</span>` : '';
  const tok = (turn.inputTokens || 0) + (turn.outputTokens || 0);
  const tokText = tok ? `<span class="tmuted">${fmtTok(tok)} tok</span>` : '';
  const flag = turn.cancelled ? '<span class="tflag warn">已取消</span>'
    : turn.error ? `<span class="tflag bad">失败</span>` : '';
  const liveFlag = live ? '<span class="tflag live">进行中</span>' : '';
  const open = state.prefs.collapseSteps === 'never' || live;
  return `<details class="tturn${live ? ' live' : ''}"${open ? ' open' : ''}>
    <summary class="tturn-head"><b>第 ${index} 轮</b><span class="tmode">${esc(mode)}</span>${liveFlag}${flag}${time}${dur}${tools}${tokText}</summary>
    <div class="tsteps">${steps}</div>
  </details>`;
}

/* 还没落盘的本轮事件：只在这条流还在跑的时候显示，落盘后由 trajectory.state 覆盖。 */
function trailLiveHtml() {
  if (!trail.length) return '';
  const rows = trail.map(entry => {
    if (entry.kind === 'tool') {
      return `<div class="tsrow k-tool${entry.ok === false ? ' bad' : ''}"><span class="tk">${esc(entry.title || 'tool')}</span><div class="tval">${traceText(entry.body, 'toolout')}</div><span class="tsms">${esc(entry.at || '')}</span></div>`;
    }
    if (entry.kind === 'prompt') {
      return `<div class="tsrow k-system"><span class="tk">系统</span><div class="tval">${traceText(entry.body)}</div></div>`;
    }
    return `<div class="tsrow k-context"><span class="tk">步骤</span><div class="tval">${traceText(entry.body)}</div></div>`;
  }).join('');
  return `<div class="tturn live"><div class="tturn-head"><b>本次生成</b><span class="tflag live">进行中</span></div><div class="tsteps">${rows}</div></div>`;
}

function renderTrail() {
  const list = $('#trailList');
  if (!list) return;
  const doc = state.trajectory || {};
  const turns = doc.turns || [];
  const stats = doc.stats || {};
  const badge = $('#trailCount');
  const total = turns.length;
  if (badge) { badge.textContent = String(total); badge.hidden = total === 0; }

  const box = $('#trailStats');
  if (box) {
    box.innerHTML = total
      ? `<span>${total} 轮</span><span>${stats.toolCalls || 0} 次调用</span><span>${fmtTok((stats.inputTokens || 0) + (stats.outputTokens || 0))} tok</span><span>${fmtMs(stats.durationMs || 0)}</span>`
      : '<span class="muted">这一份对话还没有落盘轨迹</span>';
  }

  const filter = ($('#trailFilter')?.value || '').trim().toLowerCase();
  const matches = turn => `${(turn.steps || []).map(step => `${step.label || ''} ${step.text || ''} ${step.args || ''} ${step.name || ''}`).join(' ')} ${turn.mode || ''}`.toLowerCase().includes(filter);
  const visible = filter ? turns.filter(matches) : turns;
  const cards = visible.map((turn, index) => traceTurnHtml(turn, turns.indexOf(turn) + 1, false)).filter(Boolean);

  if (!cards.length && !trail.length) {
    // 有轮次却一行都没有，只有一种可能：当前的「工作步骤展示」把步骤全过滤掉了。
    // 这时说「还没有轨迹」是在撒谎，用户会以为文件丢了。
    const muted = total > 0 && !filter;
    list.innerHTML = `<div class="trail-empty">
      <b>${filter ? '没有匹配的步骤' : muted ? '步骤被当前的展示设置隐藏了' : '还没有轨迹'}</b>
      <span>${filter
        ? `过滤「${esc(filter)}」没有命中任何步骤。清空搜索框可以看全部。`
        : muted
          ? `这一份轨迹有 ${total} 轮，但「通用设置 → 工作步骤展示」现在是「隐藏」，所以一行都没画。把它改成「详细」或「简洁」就能看到系统提示、工具调用与输出。`
          : '发一条消息之后，这里会按轮次列出：系统提示词、你的问题、检索到的片段、每一次工具调用与它的输出。Agent 与搜索模式的内容更完整；普通对话只有系统提示与一问一答。'}</span>
    </div>`;
    return;
  }

  const pinned = list.scrollHeight - list.scrollTop - list.clientHeight < 90;
  mount(list, `${filter ? `<div class="trail-filternote">过滤「${esc(filter)}」：${visible.length} / ${total} 轮</div>` : ''}${cards.join('')}${trailLiveHtml()}`);
  if (filter) {
    $$('.tturn', list).forEach(node => { node.open = true; });
  }
  if (pinned) list.scrollTop = list.scrollHeight;
}

/* ---------- 消息操作（复制 / 重新生成） ---------- */
function appendMessageActions(row, rawText) {
  if (!row || row.querySelector('.msg-actions')) return;
  const bar = document.createElement('div');
  bar.className = 'msg-actions';
  const copy = document.createElement('button');
  copy.type = 'button';
  copy.className = 'act';
  copy.textContent = '复制';
  copy.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(rawText || '');
      copy.textContent = '已复制';
      copy.classList.add('done');
    } catch {
      showToast('复制失败：当前环境不允许写剪贴板');
    }
    window.setTimeout(() => { copy.textContent = '复制'; copy.classList.remove('done'); }, 1400);
  });
  const again = document.createElement('button');
  again.type = 'button';
  again.className = 'act';
  again.textContent = '重新生成';
  again.addEventListener('click', () => regenerateAnswer(row));
  const meta = document.createElement('span');
  meta.className = 'act-meta';
  // 平时只说「哪个模式、哪个模型、花了多久」；开发者模式下才补上接口、地址与注入量。
  meta.textContent = [row.dataset.mode ? MODE_LABELS[row.dataset.mode] : '',
    lastCallMeta.model,
    state.developerMode ? lastCallMeta.api : '',
    state.developerMode ? lastCallMeta.host : '',
    lastCallMeta.durationMs ? `${(lastCallMeta.durationMs / 1000).toFixed(1)}s` : '',
    state.developerMode && lastCallMeta.injected ? `指令 ${fmtTok(lastCallMeta.injected)} 字符` : '']
    .filter(Boolean).join(' · ');
  bar.append(copy, again, meta);
  row.append(bar);
}
function regenerateAnswer(row) {
  if (requestId) {
    // 先取消旧流；等 chat.cancelled 回来（旧流已完全退出）再自动重新生成。
    queuedRegenerate = row || activeAssistantRow;
    post('chat.cancel', { requestId });
    showToast('正在停止当前生成，结束后自动重新生成…');
    return;
  }
  if (!row || !row.dataset.raw) { showToast('没有可重新生成的内容'); return; }
  // 先让 C# 取消上一段流并等旧请求完全退出，再清掉旧气泡，避免新旧字交织。
  pendingRegenerate = true;
  row.remove();
  activeAssistantText = '';
  activeAssistantBody = null;
  activeAssistantRow = null;
  activeThink = null;
  activeThinkText = '';
  activeSystemPrompt = '';
  requestId = `req-${Date.now()}-${Math.random().toString(16).slice(2)}`;
  const regenMode = row.dataset.mode || currentMode();
  $('#connectionStatus').textContent = `正在重新生成 · ${MODE_LABELS[regenMode] || regenMode}`;
  post('chat.regenerate', { requestId, mode: regenMode });
}
