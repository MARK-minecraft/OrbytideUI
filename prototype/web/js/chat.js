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
  } else {
    $('#thread').hidden = app.dataset.state !== 'chat';
    updateSummary();
    scrollThread();
  }
  if (announce) showToast(onTrail ? 'Agent 轨迹页' : '回到对话');
}

/* ---------- Agent 轨迹 ---------- */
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
function trailCard(entry) {
  const kind = entry.kind || 'note';
  const cls = kind === 'tool' ? (entry.ok ? 'ok' : 'bad') : kind;
  const badge = entry.badge
    ? `<span class="tbadge ${entry.ok === false ? 'bad' : entry.ok === true ? 'ok' : ''}">${esc(entry.badge)}</span>`
    : '';
  let body = '';
  if (kind === 'prompt') {
    body = `<details class="tbody"><summary>展开完整前置词 · ${fmtTok((entry.body || '').length)} 字符（默认隐藏）</summary><pre>${esc(entry.body || '')}</pre></details>`;
  } else if (kind === 'tool') {
    const parsed = splitToolNotice(entry.body);
    body = (entry.args ? `<pre class="targs">${esc(entry.args)}</pre>` : '')
      + (parsed.notice ? `<div class="tnotice-inline ${parsed.notice.kind}">${esc(entry.body || '')}</div>` : '')
      + `<details class="tbody"${entry.ok === false && !parsed.notice ? ' open' : ''}><summary>${entry.ok === false ? '查看失败原因' : '查看执行结果'} · ${fmtTok((entry.body || '').length)} 字符</summary><pre>${esc(entry.body || '（无输出）')}</pre></details>`;
  } else if (entry.body) {
    body = `<div class="tbody"><pre>${esc(entry.body)}</pre></div>`;
  }
  return `<article class="titem ${cls}"><i></i><div class="tcard">
    <div class="thead"><b>${esc(entry.title || '')}</b>${badge}<span class="ttime">${esc(entry.at || '')}</span></div>
    ${body}</div></article>`;
}
function renderTrail() {
  const list = $('#trailList');
  if (!list) return;
  const badge = $('#trailCount');
  if (badge) { badge.textContent = String(trail.length); badge.hidden = trail.length === 0; }
  const filter = ($('#trailFilter')?.value || '').trim().toLowerCase();
  const items = filter
    ? trail.filter(entry => `${entry.title || ''} ${entry.badge || ''} ${entry.args || ''} ${entry.body || ''}`.toLowerCase().includes(filter))
    : trail;
  const pinned = list.scrollHeight - list.scrollTop - list.clientHeight < 90;
  if (!items.length) {
    list.innerHTML = filter
      ? `<div class="hintline" style="padding:16px 2px">没有匹配「${esc(filter)}」的轨迹。</div>`
      : '<div class="hintline" style="padding:16px 2px">Agent / 搜索模式的工具调用与自我调用轨迹。</div>';
    return;
  }
  mount(list, items.map(trailCard).join(''));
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
  meta.textContent = [row.dataset.mode ? MODE_LABELS[row.dataset.mode] : '',
    lastCallMeta.model,
    lastCallMeta.durationMs ? `${(lastCallMeta.durationMs / 1000).toFixed(1)}s` : '']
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
