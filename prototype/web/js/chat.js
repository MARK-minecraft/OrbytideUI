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
    // 空对话时 hero（欢迎语 + 输入框）还挂着；切到轨迹页就得让位，
    // 否则一页里两块内容叠着。回来时按 state 恢复：空对话显 hero，有对话显 thread。
    $('#hero').hidden = true;
    renderTrail();
    // 磁盘上的轨迹才是事实：进页面先问宿主要一次。
    post('trajectory.get', { requestId: `tr-${Date.now().toString(36)}` });
  } else {
    $('#hero').hidden = app.dataset.state !== 'empty';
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

/* 时长条把每一步摆在它真实发生的位置上：左偏移来自事件时间戳（atMs），
   宽度来自这一步自己花的毫秒（ms）。三条泳道分开，是因为同一行里混着
   "等模型 8 秒" 和 "读一个文件 40 毫秒"，不分开就谁在花时间都看不出来。 */
const TRAIL_LANES = ['input', 'model', 'tool'];
const TRAIL_LANE_LABELS = { input: '输入', model: '模型', tool: '工具' };
function trailLaneOf(kind) {
  if (kind === 'tool') return 'tool';
  if (kind === 'assistant') return 'model';
  return 'input';
}
const TRAIL_VIEW_DEFAULTS = { trailTime: true, trailRounds: true, trailSteps: true, trailSubs: false };
function trailView(key) {
  const value = state.prefs[key];
  return value === undefined ? TRAIL_VIEW_DEFAULTS[key] : value !== false;
}
function renderTrailSwitches() {
  const box = $('#trailSwitches');
  if (!box) return;
  const subs = Number((state.trajectory?.stats || {}).subCalls) || 0;
  $$('button', box).forEach(button => {
    const key = `trail${button.dataset.tr[0].toUpperCase()}${button.dataset.tr.slice(1)}`;
    button.classList.toggle('on', trailView(key));
    button.setAttribute('aria-pressed', trailView(key) ? 'true' : 'false');
    if (button.dataset.tr === 'subs') {
      button.classList.toggle('empty', subs === 0);
      button.title = subs ? `只看子代理发起的调用（${subs} 次）` : '子调用：本版 Agent 没有子代理，工具都由主进程直接执行';
    }
  });
}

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

/* 工具参数里最值得单独看一眼的是路径：它回答"这条命令动的是哪个文件"。
   参数是 JSON，所以按 JSON 键取，取不到就老实留空，不猜。 */
const TRAIL_PATH_KEYS = /"(?:file_path|filePath|path|target_file|absolute_path|src|dest|cwd)"\s*:\s*"((?:[^"\\]|\\.)*)"/;
function trailPathOf(step) {
  const raw = String(step.args || '');
  const hit = TRAIL_PATH_KEYS.exec(raw) || TRAIL_PATH_KEYS.exec(String(step.text || ''));
  if (!hit) return '';
  try { return JSON.parse(`"${hit[1]}"`); } catch { return hit[1]; }
}

function traceStepHtml(step, extra = {}) {
  const kind = STEP_LABELS[step.kind] ? step.kind : 'context';
  const detail = state.prefs.stepDetail;
  if (kind === 'tool' && detail === 'hidden') return '';
  if (kind === 'assistant' && state.prefs.collapsedReply === 'final' && !step.final) return '';
  // 「步骤」关掉时只留一问一答：系统提示、检索片段、工具调用都是"过程"。
  if (!trailView('trailSteps') && kind !== 'user' && kind !== 'assistant') return '';
  if (trailView('trailSubs') && step.sub !== true) return '';

  const label = kind === 'tool' ? (step.name || 'tool') : STEP_LABELS[kind];
  const ms = Math.max(0, Number(step.ms) || 0);
  // 没有耗时就不写「—」：二十行都挂一个破折号，会把真正有数字的那几行埋掉。
  const time = ms ? `<span class="tsms" title="这一步自己花了多久">${fmtMs(ms)}</span>` : '<span class="tsms"></span>';
  const path = kind === 'tool' ? trailPathOf(step) : '';
  const pathCell = `<span class="tpath" title="${esc(path)}">${path ? `‹path› ${esc(path)}` : ''}</span>`;

  let body = '';
  let meta = '';
  if (kind === 'tool') {
    const args = String(step.args || '').replace(/\s+/g, ' ');
    const preview = args.length > 180 ? `${args.slice(0, 180)}…` : args;
    const head = preview
      ? `<span class="targs" title="${esc(args)}">${esc(preview)}</span>`
      : '';
    const out = detail === 'simple'
      ? traceText(String(step.text || '').split('\n').slice(0, 2).join('\n'))
      : traceText(step.text, 'toolout');
    body = head + out;
  } else {
    // 上下文行要说明"这是哪一段"：检索片段有来源标题，附件有文件名。
    const head = kind === 'context' && step.label && step.label !== STEP_LABELS.context
      ? `<span class="tlabel">${esc(step.label)}</span>`
      : '';
    body = head + traceText(step.text);
    if (kind === 'assistant') {
      // 首字回答"等了多久"，增量回答"是流畅还是卡顿"。两者都来自落盘的计时流。
      const bits = [];
      if (Number.isFinite(Number(step.ttftMs))) {
        bits.push(`<span class="tttft" title="从请求发出到第一个 token 落地">首字 ${fmtMs(step.ttftMs)}</span>`);
      }
      if (Number(step.deltaCount) > 0) {
        bits.push(`<span class="tsms" title="模型真实吐出的增量个数">${Number(step.deltaCount)} 增量</span>`);
      }
      if (bits.length) meta = `<div class="tmeta">${bits.join(' ')}</div>`;
    }
  }
  const bad = kind === 'tool' && step.ok === false;
  return `<div class="tsrow k-${kind}${bad ? ' bad' : ''}"${extra.id ? ` id="${esc(extra.id)}"` : ''}>
    <span class="tk">${esc(label)}</span>
    <div class="tval">${body || '<span class="muted">（空）</span>'}${meta}</div>
    ${pathCell}${time}
  </div>`;
}

function traceTurnHtml(turn, index, live) {
  const steps = (turn.steps || [])
    .map((step, stepIndex) => traceStepHtml(step, { id: `t${index}s${stepIndex}` }))
    .filter(Boolean).join('');
  if (!steps) return '';
  const mode = MODE_LABELS[turn.mode] || turn.mode || '对话';
  const time = turn.at ? `<span class="tmuted">${esc(turn.at)}</span>` : '';
  const dur = turn.durationMs ? `<span class="tmuted">${fmtMs(turn.durationMs)}</span>` : '';
  const tools = turn.toolCalls ? `<span class="tmuted">${turn.toolCalls} 次调用</span>` : '';
  const tok = (turn.inputTokens || 0) + (turn.outputTokens || 0);
  const tokText = tok ? `<span class="tmuted">${fmtTok(tok)} tok</span>` : '';
  const stepCount = (turn.steps || []).length ? `<span class="tmuted">${(turn.steps || []).length} 步</span>` : '';
  const flag = turn.cancelled ? '<span class="tflag warn">已取消</span>'
    : turn.error ? `<span class="tflag bad">失败</span>` : '';
  const liveFlag = live ? '<span class="tflag live">进行中</span>' : '';
  const open = state.prefs.collapseSteps === 'never' || live;
  return `<details class="tturn${live ? ' live' : ''}"${open ? ' open' : ''}>
    <summary class="tturn-head"><b>第 ${index} 轮</b><span class="tmode">${esc(mode)}</span>${liveFlag}${flag}${time}${dur}${stepCount}${tools}${tokText}</summary>
    <div class="tsteps">${steps}</div>
  </details>`;
}

/* 「轮次」关掉之后，步骤连成一条：读的人想看"一共发生了什么"，
   而不是按轮归档。即使不分轮，每一步仍带着自己的标签与耗时。 */
function trailFlatHtml(turns) {
  const rows = turns.map((turn, turnIndex) => (turn.steps || [])
    .map((step, stepIndex) => traceStepHtml(step, { id: `t${turnIndex + 1}s${stepIndex}` }))
    .filter(Boolean).join('')).join('');
  if (!rows) return '';
  return `<div class="tturn flat"><div class="tsteps">${rows}</div></div>`;
}

/* 时长条：一轮一段，段宽按这一轮的总时长分配；段内每一步按 atMs/ms 定位。
   没有 atMs 的旧记录按顺序往后排——宁可粗略，也不编一个假的时间戳。 */
function trailTimeHtml(turns) {
  const bands = turns.map(turn => {
    const lanes = { input: [], model: [], tool: [] };
    let cursor = 0;
    (turn.steps || []).forEach((step, index) => {
      const ms = Math.max(0, Number(step.ms) || 0);
      let at = Number(step.atMs);
      if (!Number.isFinite(at) || at < 0) at = cursor;
      cursor = Math.max(cursor, at + (ms || 80));
      lanes[trailLaneOf(step.kind)].push({ at, ms, index, step });
    });
    // 归一化用"这些步骤实际占掉的毫秒"，不用整轮时长：老记录没有 atMs 时，
    // 按真实时长铺开会把 21 个步骤全挤在最左边，看起来像一条线而不是一张图。
    const total = Math.max(cursor, 1);
    return { total, lanes };
  });

  const lanesHtml = TRAIL_LANES.map(lane => {
    const segments = bands.map((band, bandIndex) => {
      const blocks = band.lanes[lane].map(item => {
        const left = Math.min(98, item.at / band.total * 100);
        const width = Math.max(0.7, (item.ms || 80) / band.total * 100);
        const bad = item.step.ok === false;
        const label = item.step.kind === 'tool' ? (item.step.name || 'tool') : (STEP_LABELS[item.step.kind] || '步骤');
        const tip = [
          `第 ${bandIndex + 1} 轮 · ${label}`,
          item.ms ? fmtMs(item.ms) : '未计时',
          item.step.text ? String(item.step.text).replace(/\s+/g, ' ').slice(0, 60) : ''
        ].filter(Boolean).join(' · ');
        return `<i class="tl-blk it-${lane}${bad ? ' bad' : ''}" style="left:${left.toFixed(2)}%;width:${width.toFixed(2)}%" data-row="t${bandIndex + 1}s${item.index}" title="${esc(tip)}"></i>`;
      }).join('');
      return `<div class="tl-seg" style="flex:${band.total} 1 0">${blocks}</div>`;
    }).join('');
    return `<div class="tl-lane"><span class="tl-tag">${TRAIL_LANE_LABELS[lane]}</span><div class="tl-track">${segments}</div></div>`;
  }).join('');
  return `<div class="tl">${lanesHtml}</div>`;
}

/* 还没落盘的本轮事件：只在这条流还在跑的时候显示，落盘后由 trajectory.state 覆盖。 */
function trailLiveHtml() {
  if (!trail.length) return '';
  const rows = trail.map(entry => {
    if (entry.kind === 'tool') {
      return `<div class="tsrow k-tool${entry.ok === false ? ' bad' : ''}"><span class="tk">${esc(entry.title || 'tool')}</span><div class="tval">${traceText(entry.body, 'toolout')}</div><span class="tpath"></span><span class="tsms">${esc(entry.at || '')}</span></div>`;
    }
    if (entry.kind === 'prompt') {
      return `<div class="tsrow k-system"><span class="tk">系统</span><div class="tval">${traceText(entry.body)}</div><span class="tpath"></span><span class="tsms muted">—</span></div>`;
    }
    return `<div class="tsrow k-context"><span class="tk">步骤</span><div class="tval">${traceText(entry.body)}</div><span class="tpath"></span><span class="tsms muted">—</span></div>`;
  }).join('');
  return `<div class="tturn live"><div class="tturn-head"><b>本次生成</b><span class="tflag live">进行中</span></div><div class="tsteps">${rows}</div></div>`;
}

function trailEmptyHtml(filter, total) {
  const subs = trailView('trailSubs');
  const steps = !trailView('trailSteps') && total > 0;
  const muted = total > 0 && !filter && state.prefs.stepDetail === 'hidden';
  if (filter) {
    return `<b>没有匹配的步骤</b><span>过滤「${esc(filter)}」没有命中任何步骤。清空搜索框可以看全部。</span>`;
  }
  if (subs) {
    return `<b>这一份轨迹没有子调用</b><span>本版 Agent 没有子代理：工具调用都由主进程直接执行，所以「子调用」下面永远是空的。关掉这个开关就能看到全部步骤。</span>`;
  }
  if (muted) {
    return `<b>步骤被当前的展示设置隐藏了</b><span>这一份轨迹有 ${total} 轮，但「通用设置 → 工作步骤展示」现在是「隐藏」，所以一行都没画。把它改成「详细」或「简洁」就能看到系统提示、工具调用与输出。</span>`;
  }
  if (steps) {
    return `<b>只显示一问一答</b><span>「步骤」开关关着，系统提示、检索片段与工具调用都不画。打开它就能看到完整过程。</span>`;
  }
  return `<b>还没有轨迹</b><span>发一条消息之后，这里会按轮次列出：系统提示词、你的问题、检索到的片段、每一次工具调用与它的输出。Agent 与搜索模式的内容更完整；普通对话只有系统提示与一问一答。</span>`;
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

  const steps = Number(stats.steps) || turns.reduce((sum, turn) => sum + ((turn.steps || []).length), 0);
  const box = $('#trailStats');
  if (box) {
    box.innerHTML = total
      ? `<span>${total} 轮</span><span>${steps} 步</span><span>${stats.toolCalls || 0} 次调用</span><span>${fmtTok((stats.inputTokens || 0) + (stats.outputTokens || 0))} tok</span><span>${fmtMs(stats.durationMs || 0)}</span>`
      : '<span class="muted">这一份对话还没有落盘轨迹</span>';
  }
  renderTrailSwitches();

  // 时长条：关掉开关时不画；没有轮次时也不画（空图比没有图更像坏了）。
  const timeBox = $('#trailTime');
  if (timeBox) {
    const on = trailView('trailTime') && total > 0;
    timeBox.hidden = !on;
    timeBox.innerHTML = on ? trailTimeHtml(turns) : '';
  }

  const filter = ($('#trailFilter')?.value || '').trim().toLowerCase();
  const matches = turn => `${(turn.steps || []).map(step => `${step.label || ''} ${step.text || ''} ${step.args || ''} ${step.name || ''}`).join(' ')} ${turn.mode || ''}`.toLowerCase().includes(filter);
  const visible = filter ? turns.filter(matches) : turns;
  const withRounds = trailView('trailRounds');
  const cards = withRounds
    ? visible.map(turn => traceTurnHtml(turn, turns.indexOf(turn) + 1, false)).filter(Boolean)
    : [trailFlatHtml(visible)].filter(Boolean);

  if (!cards.length && !trail.length) {
    list.innerHTML = `<div class="trail-empty">${trailEmptyHtml(filter, total)}</div>`;
    return;
  }

  const pinned = list.scrollHeight - list.scrollTop - list.clientHeight < 90;
  mount(list, `${filter ? `<div class="trail-filternote">过滤「${esc(filter)}」：${visible.length} / ${total} 轮</div>` : ''}${cards.join('')}${trailLiveHtml()}`);
  if (filter) {
    $$('.tturn', list).forEach(node => { node.open = true; });
  }
  // 时长条上的块直接跳到对应的行：图是用来找那一处的，不是用来当装饰的。
  $$('.tl-blk', $('#trailTime') || list).forEach(block => {
    block.addEventListener('click', () => {
      const row = document.getElementById(block.dataset.row);
      if (!row) return;
      row.scrollIntoView({ block: 'center', behavior: 'smooth' });
      row.classList.add('hit');
      window.setTimeout(() => row.classList.remove('hit'), 1200);
    });
  });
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
