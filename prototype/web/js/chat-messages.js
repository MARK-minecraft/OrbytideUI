'use strict';
/* ---------- 会话与消息 ---------- */
function showChat(animate = false) {
  if (app.dataset.state === 'chat') return;
  if (typeof renderStartGuide === 'function') renderStartGuide();
  const hero = $('#hero'), composer = $('#heroComposer');
  if (!animate || matchMedia('(prefers-reduced-motion: reduce)').matches) {
    app.dataset.state = 'chat';
    $('#thread').hidden = state.page === 'trail';
    $('#dock').hidden = false;
    $('#dockSlot').append(composer);
    hero.hidden = true;
    return;
  }
  const from = composer.getBoundingClientRect();
  app.dataset.state = 'chat';
  $('#thread').hidden = state.page === 'trail';
  $('#dock').hidden = false;
  $('#dockSlot').append(composer);
  const to = composer.getBoundingClientRect();
  const scaleX = from.width / Math.max(to.width, 1), scaleY = from.height / Math.max(to.height, 1);
  composer.classList.add('composer-moving');
  composer.style.transformOrigin = 'top left';
  composer.style.transition = 'none';
  composer.style.transform = `translate(${from.left - to.left}px,${from.top - to.top}px) scale(${scaleX},${scaleY})`;
  void composer.offsetWidth;
  hero.classList.add('leaving');
  let finished = false;
  let fallbackTimer;
  const finish = () => {
    if (finished) return;
    finished = true;
    window.clearTimeout(fallbackTimer);
    composer.removeEventListener('transitionend', onTransitionEnd);
    if (app.dataset.state === 'chat') hero.hidden = true;
    hero.classList.remove('leaving');
    composer.classList.remove('composer-moving');
    composer.style.removeProperty('transform');
    composer.style.removeProperty('transform-origin');
    composer.style.removeProperty('transition');
    composerTransitionCleanup = null;
  };
  const onTransitionEnd = event => { if (event.target === composer && event.propertyName === 'transform') finish(); };
  composerTransitionCleanup = finish;
  composer.addEventListener('transitionend', onTransitionEnd);
  requestAnimationFrame(() => {
    composer.style.transition = 'transform 680ms cubic-bezier(.2,.78,.2,1)';
    composer.style.transform = 'none';
  });
  fallbackTimer = window.setTimeout(() => { composer.style.transition = 'none'; composer.style.transform = 'none'; finish(); }, 950);
}
function showEmpty() {
  const hero = $('#hero'), composer = $('#heroComposer');
  composerTransitionCleanup?.();
  composerTransitionCleanup = null;
  app.dataset.state = 'empty';
  hero.hidden = false;
  hero.classList.remove('leaving');
  composer.classList.remove('composer-moving');
  composer.style.removeProperty('transform');
  composer.style.removeProperty('transform-origin');
  composer.style.removeProperty('transition');
  hero.insertBefore(composer, hero.querySelector('.hint'));
  $('#thread').hidden = true;
  $('#dock').hidden = true;
  $('#messages').replaceChildren();
  $('#summary').hidden = true;
  $('#title').textContent = '新对话';
  activeAssistantBody = null;
  activeAssistantRow = null;
  activeThink = null;
  activeSystemPrompt = '';
  pendingRegenerate = false;
  // 新对话不继承上一条的请求号。留着它，下一次「发送」只会被当成一次取消——
  // 那是「按钮彻底没反应」的另一种死法。
  requestId = '';
  clearQueueBar();
  setSendBusy(false);
  setPage('chat');
  trailReset();
  // 新对话没有上一份的轮次：统计行必须跟着归零，而不是把上一个对话的成绩带过来。
  state.trajectory = { conversationId: '', title: '', turns: [], stats: {} };
  if (typeof renderStartGuide === 'function') renderStartGuide();
  totals = { inputTokens: 0, outputTokens: 0, cachedTokens: 0, costUsd: 0, requests: 0 };
  stopStreamClock();
  setSpeedIdle();
  $('#tokenStatus').textContent = '';
  $('#devStatus').textContent = '';
  renderContextChip();
}
/* ---------- 从事件日志重画聊天记录 ---------- */
/* 这一份不是"另一份聊天记录"：它由宿主的 session.v4.jsonl 推导而来（dsh 的 surface），
   和轨迹页读的是同一串事件。生成中不重画——正在流的那条还没提交，重画会把它抹掉。 */
function renderTranscript(entries) {
  const host = $('#messages');
  if (!host) return false;
  if (requestId) return false;            // 正在生成：等这一轮提交后再画
  if (!Array.isArray(entries) || !entries.length) return false;

  host.replaceChildren();
  let tools = [];
  const flushTools = () => {
    if (!tools.length) return;
    const strip = document.createElement('div');
    strip.className = 'toolstrip';
    tools.forEach(entry => {
      const chip = document.createElement('span');
      chip.className = `toolchip${entry.ok === false ? ' bad' : ''}`;
      chip.title = entry.text ? String(entry.text).slice(0, 200) : '';
      chip.textContent = `${entry.ok === false ? '✕' : '✓'} ${entry.toolName || 'tool'}`;
      strip.append(chip);
    });
    host.append(strip);
    tools = [];
  };

  entries.forEach(entry => {
    if (entry.role === 'tool') { tools.push(entry); return; }
    flushTools();
    // 检索片段/附件摘录在轨迹页里看：它们不是用户说的话，画成气泡会改变对话的意思。
    if (entry.role === 'context') return;
    if (!String(entry.text || '').trim()) return;
    const body = appendMessage(entry.role === 'user' ? 'user' : 'assistant', entry.text);
    const row = body.closest('.message');
    const meta = [];
    if (Number.isFinite(Number(entry.ttftMs))) meta.push(`首字 ${fmtMs(entry.ttftMs)}`);
    if (Number(entry.deltaCount) > 0) meta.push(`${Number(entry.deltaCount)} 增量`);
    if (meta.length && row) {
      const line = document.createElement('div');
      line.className = 'msgmeta';
      line.textContent = `${entry.at ? entry.at + ' · ' : ''}${meta.join(' · ')}`;
      row.append(line);
    }
  });
  flushTools();
  showChat();
  return true;
}

function appendMessage(role, text = '', attachments = []) {
  const row = document.createElement('article');
  row.className = `message ${role}`;
  const who = document.createElement('div');
  who.className = 'who';
  const badge = document.createElement('i');
  who.append(badge, document.createTextNode(role === 'user' ? '你' : 'ORBYTIDE'));
  const body = document.createElement('div');
  body.className = role === 'user' ? 'body' : 'body md';
  if (role === 'user') {
    body.textContent = text;
    if (attachments.length) {
      const chips = document.createElement('div');
      chips.className = 'attchips';
      attachments.forEach(file => {
        const chip = document.createElement('span');
        const thumb = file.kind === 'image' && file.previewUrl
          ? `<img src="${esc(file.previewUrl)}" alt="">`
          : `<b style="font:9px var(--mono)">${esc(fileExt(file.name))}</b>`;
        chip.innerHTML = `${thumb}${esc(file.name)} <small style="color:var(--fg3)">${fmtBytes(file.size)}</small>`;
        chips.append(chip);
      });
      body.append(chips);
    }
  }
  else body.innerHTML = renderMarkdown(text);
  row.append(who, body);
  $('#messages').append(row);
  scrollThread();
  return body;
}
function startAssistantMessage() {
  const row = document.createElement('article');
  row.className = 'message assistant';
  row.dataset.mode = currentMode();
  row.innerHTML = `<div class="who"><i></i>ORBYTIDE<span style="margin-left:7px;font:9.5px var(--mono);color:var(--fg3)">${MODE_LABELS[currentMode()]}</span></div>
    <details class="think" hidden><summary><span class="tdot"></span><span class="caret">›</span><span class="ttl">正在思考</span><span class="tmeta"></span></summary><div class="tb"></div></details>
    <div class="body md"></div>`;
  $('#messages').append(row);
  activeAssistantRow = row;
  activeThink = row.querySelector('.think');
  activeThinkText = '';
  scrollThread();
  return row.querySelector('.body');
}
/* 长回答默认可折叠：最后一条展开，历史里的长回答收起，避免整屏被一段输出占满。 */
const FOLD_CHARS = 900;
function foldLongBody(row, collapsed) {
  if (!row) return;
  const body = row.querySelector('.body');
  if (!body || body.closest('.msgfold')) return;
  const text = body.textContent || '';
  if (text.length < FOLD_CHARS) return;
  const details = document.createElement('details');
  details.className = 'msgfold';
  details.open = !collapsed;
  details.innerHTML = `<summary><span class="caret">›</span><span>${collapsed ? '已折叠的长回答' : '长回答'}</span><span class="foldmeta">${fmtTok(text.length)}${collapsed ? ' · 点击展开' : ' · 点击折叠'}</span></summary>`;
  const holder = document.createElement('div');
  holder.className = 'body md';
  holder.innerHTML = body.innerHTML;
  details.append(holder);
  body.replaceWith(details);
}
function appendCompactMessage(summary, meta) {
  const row = document.createElement('article');
  row.className = 'message compact';
  row.innerHTML = `<div class="who"><i></i>上下文摘要</div><div class="body md"></div><div class="compact-meta"></div>`;
  row.querySelector('.body').innerHTML = renderMarkdown(summary || '');
  row.querySelector('.compact-meta').textContent = meta || '';
  $('#messages').append(row);
  scrollThread();
  return row;
}
function renderTurns(turns) {
  $('#messages').replaceChildren();
  for (const turn of turns || []) {
    if (turn.role === 'system') appendCompactMessage(turn.content || '', '此前的对话已压缩成这份摘要，模型后续只看到它');
    else {
      const body = appendMessage(turn.role === 'user' ? 'user' : 'assistant',
        turn.role === 'user' ? (turn.content || '') : sanitizeModelText(turn.content || ''));
      if (turn.role !== 'user') {
        foldLongBody(body.parentElement, true);
        // 重启后仍能看到当时用过哪些资料：来源存在会话里，不依赖知识库现状。
        if (turn.citations && turn.citations.length) renderSources(body.parentElement, turn.citations);
      }
    }
  }
  showChat();
}
function scrollThread() { const thread = $('#thread'); thread.scrollTop = thread.scrollHeight; }
let assistantRenderTimer = null;
/* Tool blocks are host-only protocol data; never show them in the rendered answer. */
function sanitizeModelText(text) {
  let out = String(text || '');
  out = out.replace(/```[ \t]*orbytide-tool[ \t]*\r?\n[\s\S]*?```/gi, '');
  out = out.replace(/<tool_call>[\s\S]*?<\/tool_call>/gi, '');
  out = out.replace(/<function_call>[\s\S]*?<\/function_call>/gi, '');
  out = out.replace(/<think\b[^>]*>[\s\S]*?<\/think\s*>/gi, '');
  out = out.replace(/<\/?(?:think|tool_call|function_call)\b[^>]*>/gi, '');
  // While streaming, cut anything that is still inside an unclosed protocol tag.
  const openTag = out.search(/<tool_call|<think\b|```orbytide-tool/i);
  if (openTag >= 0) out = out.slice(0, openTag);
  return out;
}
function assistantVisibleText() {
  return sanitizeModelText(activeAssistantText).trimStart();
}
function scheduleAssistantRender() {
  if (!activeAssistantBody) return;
  // 短回答逐帧渲染，长回答合并到 120ms 一批，避免长文反复重排
  if (activeAssistantText.length <= 4000) {
    if (assistantRenderTimer) { window.clearTimeout(assistantRenderTimer); assistantRenderTimer = null; }
    activeAssistantBody.innerHTML = renderMarkdown(assistantVisibleText());
    scrollThread();
    return;
  }
  if (assistantRenderTimer) return;
  assistantRenderTimer = window.setTimeout(() => {
    assistantRenderTimer = null;
    if (!activeAssistantBody) return;
    activeAssistantBody.innerHTML = renderMarkdown(assistantVisibleText());
    scrollThread();
  }, 120);
}
function flushAssistantRender() {
  if (assistantRenderTimer) { window.clearTimeout(assistantRenderTimer); assistantRenderTimer = null; }
  if (!activeAssistantBody) return;
  activeAssistantBody.innerHTML = renderMarkdown(assistantVisibleText());
}

/* ---------- 上下文与用量 ---------- */
// Same wide-character weighting as the host (TokenBudget): one Chinese character is close to
// one token, one Latin character to a quarter. A flat /2.4 is off by 3x for Chinese.
const WIDE_RE = /[\u1100-\u115F\u2E80-\u303E\u3041-\u33FF\u3400-\u4DBF\u4E00-\u9FFF\uA000-\uA4CF\uAC00-\uD7A3\uF900-\uFAFF\uFE30-\uFE4F\uFF00-\uFF60\uFFE0-\uFFE6]/;
function estimateTokenCount(text) {
  let wide = 0;
  for (const ch of text) if (WIDE_RE.test(ch)) wide++;
  return Math.ceil(wide + (text.length - wide) / 4) + (text.length ? 1 : 0);
}
function estimateTokens() {
  let tokens = 0;
  $$('#messages .message .body').forEach(node => { tokens += estimateTokenCount(node.textContent); });
  return tokens;
}
function updateSummary() {
  const summary = $('#summary');
  // 这一段是账单与链路证据（token、费用、模型、接口、地址）。开发者模式关掉时就该消失：
  // 否则「开了开发者模式」和「没开」看到的信息一模一样，开关等于没做。
  if (!evidenceOn()) { summary.hidden = true; return; }
  if (app.dataset.state !== 'chat' || (!totals.inputTokens && !totals.outputTokens)) { summary.hidden = true; return; }
  const provider = currentProvider();
  const cachedPct = totals.inputTokens > 0 ? Math.round(totals.cachedTokens / totals.inputTokens * 100) : 0;
  const costText = provider && provider.isLocal
    ? '本机推理 · 无费用'
    : `约 ${fmtCost(totals.costUsd, costPriced)}`;
  const first = `本段对话 · 输入 ${fmtTok(totals.inputTokens)} · 输出 ${fmtTok(totals.outputTokens)}`
    + (cachedPct ? ` · 缓存命中 ${cachedPct}%` : '')
    + ` · ${costText}` + (totals.requests ? ` · ${totals.requests} 轮` : '');
  const meta = [
    lastCallMeta.mode
      ? `模式 ${MODE_LABELS[lastCallMeta.mode] || lastCallMeta.mode}`
        + (state.developerMode && lastCallMeta.injected ? ` · 指令 ${fmtTok(lastCallMeta.injected)} 字符` : '')
      : '',
    lastCallMeta.model ? `模型 ${lastCallMeta.model}` : '',
    lastCallMeta.provider ? `接口 ${lastCallMeta.provider}${lastCallMeta.api ? ` / ${lastCallMeta.api}` : ''}` : '',
    lastCallMeta.host || '',
    lastCallMeta.durationMs ? `耗时 ${(lastCallMeta.durationMs / 1000).toFixed(1)}s` : '',
    lastCallMeta.at || ''
  ].filter(Boolean).join(' · ');
  summary.textContent = first + (meta ? `\n${meta}` : '');
  summary.hidden = false;
}
/* 失败时给一条能立刻执行的出路：能改的都是设置里的东西，就别让用户自己去找。 */
function appendFixAction(row, failure) {
  if (!row) return;
  const bar = row.querySelector('.msg-actions');
  if (!bar || bar.querySelector('.act-fix')) return;
  const fix = document.createElement('button');
  fix.type = 'button';
  fix.className = 'act act-fix';
  fix.textContent = '打开设置';
  fix.addEventListener('click', () => {
    if (typeof openSettings === 'function') openSettings('models');
  });
  bar.append(fix);
  const hint = document.createElement('span');
  hint.className = 'act-meta';
  hint.textContent = /密钥|模型|服务|Ollama|连接/.test(failure) ? '填好之后重新发送即可' : '';
  if (hint.textContent) bar.append(hint);
}
function contextUsage() {
  // 优先用上一次请求真实发出去的输入 token：那才是"模型这一眼看见了多少"。
  // 还没有请求时退回聊天区估算，并且用 ~ 说明它是估的。
  const reported = Number(lastCallMeta.inputTokens) || 0;
  const used = reported > 0 ? reported : estimateTokens();
  const estimated = reported <= 0;
  const max = activeMaxInput || 0;
  return { used, max, estimated, pct: max ? Math.min(100, Math.round(used / max * 100)) : 0 };
}
/* 输入框下面这一行数字全部来自真实事件，不是装饰：
   轮/步来自落盘的会话日志（trajectory.stats），tok/s 与缓存命中来自 chat.usage，
   上下文占用按宿主同一套宽字符权重估。没有数据时整行不显示——空着比填 0 诚实。 */
function renderRunStats() {
  const box = $('#runStats');
  if (!box) return;
  const stats = state.trajectory?.stats || {};
  const rounds = Number(stats.rounds) || 0;
  const steps = Number(stats.steps) || 0;
  const tok = (totals.inputTokens || 0) + (totals.outputTokens || 0);
  const cached = totals.inputTokens > 0 ? Math.round((totals.cachedTokens || 0) / totals.inputTokens * 100) : 0;
  const rate = Number(lastCallMeta.tokensPerSecond) || 0;
  const show = app.dataset.state === 'chat' && (rounds > 0 || tok > 0 || activeMaxInput > 0);
  box.hidden = !show;
  if (!show) return;
  const roundsEl = $('#rsRounds');
  if (roundsEl) {
    roundsEl.innerHTML = rounds
      ? `⟳ <b>${rounds} 轮 ${steps} 步</b>${rate ? ` · ${rate.toFixed(0)} tok/s` : ''}`
      : '';
    roundsEl.hidden = !rounds;
  }
  const tokensEl = $('#rsTokens');
  if (tokensEl) {
    tokensEl.innerHTML = tok
      ? `▦ <b>${fmtTok(tok)} tok</b>${cached ? ` · 缓存命中 ${cached}%` : ''}`
      : '';
    tokensEl.hidden = !tok;
  }
}
function renderContextChip() {
  const chip = $('#contextChip');
  if (!chip) return;
  const { used, max, pct, estimated } = contextUsage();
  // 空对话、又没有模型元数据时，它只是一个没有数字的空标签——看起来像坏掉的控件。
  const show = app.dataset.state === 'chat' && !!(used || max);
  chip.hidden = !show;
  if (!show) { renderRunStats(); return; }
  // Without real metadata the window is a documented fallback, not a measurement.
  const rough = budgetEstimated || estimated;
  chip.textContent = max
    ? `◔ ${rough ? `~${pct}%（估算）` : `${pct}%`}`
    : `◔ ~${fmtTok(used)}`;
  chip.title = max
    ? `上下文已用 ${budgetEstimated ? '约 ' : ''}${pct}%：${fmtTok(used)} / ${fmtTok(max)}（点击看明细）`
    : '上下文占用（点击看明细）';
  renderRunStats();
}
function showUsagePopover() {
  const pop = $('#usagePop');
  const used = estimateTokens();
  const max = activeMaxInput || 0;
  const model = currentModel();
  const reserved = model && model.maxOutputTokens ? model.maxOutputTokens : 0;
  const pct = max ? Math.min(100, Math.round(used / max * 100)) : 0;
  pop.innerHTML = `<h4>上下文已用 ${max ? pct + '%' : '未知'}</h4>
    <div class="bar"><i style="width:${pct}%"></i></div>
    <div class="line"><span class="sw" style="background:var(--g1)"></span>对话消息<span class="v">${fmtTok(used)}</span></div>
    <div class="line"><span class="sw" style="background:var(--g3)"></span>模型输出预留<span class="v">${reserved ? '~' + fmtTok(reserved) : '—'}</span></div>
    <div class="line" style="margin-top:10px;border-top:1px solid var(--line);padding-top:8px">上限<span class="v">${max ? fmtTok(max) : '未知'}${budgetEstimated && max ? '（估算）' : ''}</span></div>
    <div class="line" style="color:var(--fg3);font-size:10.5px">${budgetEstimated
      ? '该模型没有元数据，按 32K 估算；同步 LiteLLM 后可得到真实值。'
      : 'token 数为按字符估算，仅供参考。'}</div>`;
  const rect = $('#contextChip').getBoundingClientRect();
  pop.hidden = false;
  const top = Math.max(12, rect.top - pop.offsetHeight - 8);
  pop.style.top = top + 'px';
  pop.style.left = Math.min(window.innerWidth - 312, Math.max(12, rect.left)) + 'px';
}
$('#contextChip').addEventListener('click', event => { event.stopPropagation(); const pop = $('#usagePop'); if (pop.hidden) showUsagePopover(); else pop.hidden = true; });
document.addEventListener('click', event => { if (!event.target.closest('#usagePop') && !event.target.closest('#contextChip')) $('#usagePop').hidden = true; });

/* ---------- 流式速率与接收状态 ---------- */
/* 这些数字是验收证据，不是界面：只在开发者模式下出现。
   首字未出时给一个确定的等待时长；出字之后才换成速率；静止时留空——
   常驻的 0.0 tok/s 只会被读成「坏了」。 */
let idleStatusTimer = null;
function evidenceOn() { return state.developerMode === true; }
function setSpeedIdle() {
  const el = $('#speedStatus');
  if (!el) return;
  el.classList.remove('live');
  el.textContent = '';
}
function startStreamClock() {
  stream = { startedAt: performance.now(), chars: 0, lastChars: 0, lastAt: performance.now(), rate: 0, timer: null, firstCharAt: 0 };
  stopStreamClock();
  clearTimeout(idleStatusTimer);
  const el = $('#speedStatus');
  if (!el) return;
  if (!evidenceOn()) { el.textContent = ''; return; }   // 开发者模式关：状态栏只留一句人话
  el.classList.add('live');
  el.textContent = '思考中…';
  stream.timer = setInterval(() => {
    const now = performance.now();
    const elapsed = (now - stream.startedAt) / 1000;
    if (!stream.chars) {
      // 首字延迟（TTFT）：8 秒不出字时，用户要知道它在等模型，而不是在发呆。
      el.textContent = `思考中… ${elapsed.toFixed(1)}s`;
      return;
    }
    if (!stream.firstCharAt) stream.firstCharAt = now;
    const window = Math.max(0.001, (now - stream.lastAt) / 1000);
    const instant = (stream.chars - stream.lastChars) / 2.4 / window;
    stream.rate = stream.rate ? stream.rate * 0.55 + instant * 0.45 : instant;
    stream.lastChars = stream.chars;
    stream.lastAt = now;
    if (now - stream.firstCharAt < 600) return;
    el.textContent = `${stream.rate.toFixed(1)} tok/s`;
  }, 300);
}
function stopStreamClock() {
  if (stream.timer) clearInterval(stream.timer);
  stream.timer = null;
  const el = $('#speedStatus');
  if (el) el.classList.remove('live');
  // 结束 3 秒后淡出，不把最后一个数字钉在那里。
  clearTimeout(idleStatusTimer);
  idleStatusTimer = window.setTimeout(setSpeedIdle, 3000);
}

/* ---------- 生成中：发送键变成停止键 ---------- */
/* 以前「停止」藏在右下角的接收浮动卡里，卡没了就得让它落在一个人会去找的地方：
   输入框右侧那颗按钮。生成中它不再是发送，而是停止。 */
const SEND_ICON = '<svg viewBox="0 0 16 16"><path d="M8 12.5v-9M4.2 7.3 8 3.5l3.8 3.8"/></svg>';
const STOP_ICON = '<svg viewBox="0 0 16 16"><rect x="5" y="5" width="6" height="6" rx="1.2" fill="currentColor" stroke="none"/></svg>';
function setSendBusy(busy) {
  const button = $('#heroComposer')?.querySelector('.send');
  if (!button) return;
  button.classList.toggle('stop', !!busy);
  button.innerHTML = busy ? STOP_ICON : SEND_ICON;
  button.setAttribute('aria-label', busy ? '停止生成' : '发送');
  button.title = busy ? '停止生成（Esc）' : '发送';
}

/* ---------- 排队发送 ---------- */
/* 生成中又按了一次发送：这条不吞、也不打断，放在输入框上方一行里等。
   用户要能看见它、改它、立刻发它、或者撤掉它——看不见的队列等于丢消息。 */
let queuedSendAt = 0;
function renderQueueBar() {
  const bar = $('#queueBar');
  if (!bar) return;
  const text = (queuedSendText || '').trim();
  bar.hidden = !text;
  if (!text) { queuedSendAt = 0; return; }
  if (!queuedSendAt) queuedSendAt = Date.now();
  const label = $('#queueText');
  if (label) {
    label.textContent = text.length > 120 ? `${text.slice(0, 120)}…` : text;
    label.dataset.full = text;
    label.title = text;
  }
}
function clearQueueBar() {
  queuedSendText = '';
  queuedSendAt = 0;
  renderQueueBar();
}
function setCompactProgress(title, meta) {
  // 压缩上下文这类后台任务没有气泡可挂：只借状态栏说一句，不弹卡。
  $('#connectionStatus').textContent = meta ? `${title} · ${meta}` : title;
  if (evidenceOn()) {
    const el = $('#speedStatus');
    if (el) el.classList.add('live');
  }
}
$('#queueNow')?.addEventListener('click', () => {
  if (!queuedSendText) return;
  if (requestId) {
    // 先停旧的，等 chat.cancelled 回来再自动补发（flushQueuedSend 已经接好）。
    post('chat.cancel', { requestId });
    showToast('正在停止当前回答，随后立即发送这一条');
  }
});
$('#queueEdit')?.addEventListener('click', () => {
  const text = queuedSendText;
  clearQueueBar();
  const input = $('#heroInput');
  if (!input || !text) return;
  input.value = text;
  input.focus();
  input.setSelectionRange(text.length, text.length);
});
$('#queueDrop')?.addEventListener('click', () => {
  if (!queuedSendText) return;
  clearQueueBar();
  showToast('已取消排队，这条不会再发出');
});
