'use strict';
const $ = (selector, root = document) => root.querySelector(selector);
const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];
const app = $('#app');
const bridge = window.chrome && window.chrome.webview;

const state = { providers: [], selectedConnectionId: '', selectedModelId: '', local: {}, catalog: {}, proxy: null, delays: {}, proxyLog: '', workspace: { root: '', files: [] }, ide: null, mode: 'chat', page: 'chat', ragMode: 'off', ragWorkspace: '', vault: 'setup', dataRoot: '', permissionConfirm: true, approvedTools: [], proxyAvailable: true };

/* 开发者模式：只显示宿主本来就在算的数字（速率、token、模型地址、相关度、注入内容）。
   默认关闭——用户要的是答案，不是产出答案的仪表盘。 */
// 07：嵌入提供方。null 表示还没读到（设置页会先显示"正在读取…"）。
state.embedding = null;
state.embeddingTest = null;
state.embeddingNeedsRestart = false;
// 任务引擎：native（本进程流式）或 dsh（子进程）。dsh 可用性由宿主探测后随 settings.state 一起下发。
state.chatEngine = 'native';
state.dsh = { available: false, reason: '', root: '' };

function applyDeveloperMode(on) {
  state.developerMode = !!on;
  document.body.dataset.developer = on ? '1' : '0';
  // 状态栏的速率/token 是验收证据：开发者模式关着的时候，性能明细一律不出现。
  applyPrefs();
  // 代理是实验性能力：默认不进导航，只有开发者模式才出现。
  document.querySelectorAll('[data-nav="proxy"]').forEach(item => {
    item.hidden = state.proxyAvailable === false || !on;
  });
  if (!$('#settingsScrim') || !$('#settingsScrim').hidden) {
    if (typeof renderSettings === 'function') renderSettings();
  }
  if (!on) {
    const token = document.getElementById('tokenStatus');
    if (token) token.textContent = '';
    const save = document.getElementById('saveStatus');
    if (save) save.textContent = '';
    const dev = document.getElementById('devStatus');
    if (dev) dev.textContent = '';
    if (typeof setSpeedIdle === 'function') setSpeedIdle();
  }
  // 账单摘要挂在会话下方：开关一变就得跟着出现或消失，不能等下一轮回答。
  if (typeof updateSummary === 'function') updateSummary();
}

let activeMaxInput = 0;
let budgetEstimated = false;
let costPriced = true;
let diagnostics = { at: '', items: [], ok: true };
let crashLog = '';
let retriedRequests = new Set();
let pendingAttachments = [];
let totals = { inputTokens: 0, outputTokens: 0, cachedTokens: 0, costUsd: 0, requests: 0 };
let lastCallMeta = { model: '', provider: '', api: '', host: '', durationMs: 0, at: '', mode: 'chat', injected: 0, tokensPerSecond: 0, inputTokens: 0 };
let requestId = '';
// 用户在上一条还在生成时又按了发送：这条留在这里，等 chat.cancelled 回来再自动发出。
let queuedSendText = '';
let activeAssistantBody = null;
let activeAssistantText = '';
let activeAssistantRow = null;
let activeSystemPrompt = '';
let pendingRegenerate = false;
let queuedRegenerate = null;
const trail = [];
let trailSeq = 0;
let activeThink = null;
let activeThinkText = '';
let toastTimer;
let composerTransitionCleanup = null;
let editingId = null;
let draft = null;
let stream = { startedAt: 0, chars: 0, timer: null };
let compactRequestId = '';

/* ---------- 界面偏好（通用设置） ----------
   这些是"这台机器上的界面"：主题、字号、步骤展示、繁忙时的发送方式。
   它们不写进 chat-settings.json，也不改变模型行为——换了不该影响任何一次回答。 */
const PREF_DEFAULTS = {
  theme: 'auto',            // light | dark | auto
  fontSize: 14,             // 会话正文，12–18px
  stepDetail: 'detailed',   // detailed | simple | hidden
  // 轨迹页打开时步骤默认摊开：这一页就是来看过程的，先折叠等于先藏起来。
  collapseSteps: 'never',   // answer | never
  collapsedReply: 'all',    // all | final
  busySend: 'queue',        // queue | interrupt
  perfDetail: 'detailed'    // detailed | simple | hide
};
function loadPrefs() {
  try {
    return { ...PREF_DEFAULTS, ...JSON.parse(localStorage.getItem('orbytide-ui') || '{}') };
  } catch { return { ...PREF_DEFAULTS }; }
}
state.prefs = loadPrefs();
state.trajectory = { conversationId: '', title: '', turns: [], stats: {} };

function savePrefs(patch) {
  state.prefs = { ...state.prefs, ...patch };
  try { localStorage.setItem('orbytide-ui', JSON.stringify(state.prefs)); } catch { /* 隐私模式写不进去就只在本窗口生效 */ }
  applyPrefs();
  if (state.page === 'trail') renderTrail();
}
function effectiveTheme() {
  if (state.prefs.theme !== 'auto') return state.prefs.theme;
  return window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
}
function applyPrefs() {
  document.documentElement.dataset.theme = effectiveTheme();
  document.documentElement.dataset.themeMode = state.prefs.theme;
  document.documentElement.style.setProperty('--msg-font', `${Number(state.prefs.fontSize) || 14}px`);
  document.body.dataset.steps = state.prefs.stepDetail;
  // 开发者模式是总闸：关着的时候，即使上次选了「详细」也不显示任何数字。
  document.body.dataset.perf = state.developerMode ? state.prefs.perfDetail : 'hide';
}
applyPrefs();
if (window.matchMedia) {
  const scheme = window.matchMedia('(prefers-color-scheme: light)');
  const onChange = () => { if (state.prefs.theme === 'auto') applyPrefs(); };
  if (scheme.addEventListener) scheme.addEventListener('change', onChange);
  else if (scheme.addListener) scheme.addListener(onChange);
}

function post(type, data = {}) { if (!bridge) { showToast('WebView2 消息桥尚未连接'); return; } bridge.postMessage({ type, ...data }); }
window.addEventListener('error', event => post('client.error', { message: `${event.message} @${event.lineno}:${event.colno}` }));
window.addEventListener('unhandledrejection', event => post('client.error', { message: String(event.reason && event.reason.stack || event.reason) }));
function showToast(message) { const toast = $('#toast'); toast.textContent = message; toast.classList.add('show'); clearTimeout(toastTimer); toastTimer = setTimeout(() => toast.classList.remove('show'), 2800); }
function esc(value) { return String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }

/* ---------- 出口白名单 ----------
   Model text is escaped before it ever becomes markup, so the tags below are exactly the ones
   this renderer can legitimately produce. Anything else is either a renderer bug or an injected
   payload, and is downgraded to plain text instead of being trusted: one stray onerror= is
   enough to run script in a shell that also has file access.
   Attributes are listed per tag because a single unknown attribute is already a hole. */
const SAFE_TAGS = new Set(['A','ARTICLE','B','BLOCKQUOTE','BR','BUTTON','CODE','DD','DEL','DETAILS','DIV','DL','DT','EM','H1','H2','H3','H4','H5','H6','HR','I','IMG','KBD','LI','MARK','OL','P','PRE','S','SECTION','SMALL','SPAN','STRONG','SUB','SUP','SUMMARY','TABLE','TBODY','TD','TH','THEAD','TR','U','UL']);
const SAFE_ATTR = {
  A: ['href','target','rel','title'],
  IMG: ['src','alt','loading','title'],
  TD: ['style','colspan','rowspan'],
  TH: ['style','colspan','rowspan'],
  // class 必须放行：思维过程、轨迹轮次都是 <details class="...">，丢掉 class 之后
  // 样式整块失效——页面看起来"没有设计"，而且很难从 DOM 上看出原因。
  DETAILS: ['class','open'],
  SUMMARY: ['class'],
  DIV: ['class','style'],
  SPAN: ['class','style','title'],
  P: ['class'],
  ARTICLE: ['class'],
  SECTION: ['class'],
  PRE: ['class'],
  CODE: ['class'],
  TABLE: ['class'],
  LI: ['class'],
  BUTTON: ['class','type','title','data-copy','data-ws','data-kb','data-action','data-nav','data-page','data-att-del','data-preset','data-id','data-index','data-theme','data-mode','data-tool']
};
// Tags whose content is never worth showing: either code that would run or a form control that
// could siphon input. Removed with their subtree.
const DROP_TAGS = new Set(['SCRIPT','STYLE','IFRAME','OBJECT','EMBED','LINK','META','BASE','FORM','INPUT','TEXTAREA','SELECT','SVG','MATH','TEMPLATE','NOSCRIPT']);
// Classic payload shapes. Used only as a cheap pre-filter on the escaped source.
const RISKY_MARKUP = /<\s*\/?\s*(?:script|iframe|object|embed|svg|math|form|input|link|meta|style|base|textarea)\b|javascript\s*:|vbscript\s*:|on[a-z]{3,}\s*=/i;

function safeStyle(value) {
  const text = String(value || '');
  // Quotes or angle brackets here would break out of the attribute; expression()/url() would
  // pull remote content or run legacy script.
  if (/[<>"'\\]/.test(text)) return false;
  return !/expression|javascript|url\s*\(|@import|behaviou?r/i.test(text);
}
function safeAttr(tag, name, value) {
  const attr = name.toLowerCase();
  if (attr.startsWith('on')) return false;
  // data-* carries no executable behaviour and the panels rely on it for delegation. Values are
  // set through the DOM, so a quote in them cannot break out of an attribute.
  if (attr.startsWith('data-')) return true;
  if (attr === 'style') return safeStyle(value);
  if (attr === 'href' || attr === 'src') return !!safeUrl(value);
  const allowed = SAFE_ATTR[tag];
  return !!allowed && allowed.includes(attr);
}
function scrubNode(root) {
  for (const child of Array.from(root.childNodes)) {
    if (child.nodeType === Node.TEXT_NODE) continue;
    if (child.nodeType !== Node.ELEMENT_NODE) { child.remove(); continue; }
    const tag = child.tagName;
    if (DROP_TAGS.has(tag)) { child.remove(); continue; }
    if (!SAFE_TAGS.has(tag)) {
      // Keep what the user was meant to read, drop the element itself.
      child.replaceWith(document.createTextNode(child.textContent || ''));
      continue;
    }
    for (const attr of Array.from(child.attributes)) {
      if (!safeAttr(tag, attr.name, attr.value)) child.removeAttribute(attr.name);
    }
    scrubNode(child);
  }
}
function sanitizeHtml(html) {
  const source = String(html ?? '');
  if (!source.includes('<')) return source;
  // A template's content is inert: scripts do not run and images are not fetched while it is
  // detached, which is what makes parsing untrusted markup here safe.
  const template = document.createElement('template');
  template.innerHTML = source;
  scrubNode(template.content);
  return template.innerHTML;
}
function mount(element, html) {
  if (!element) return false;
  element.innerHTML = sanitizeHtml(html);
  return true;
}
function fmtTok(n) { n = Number(n) || 0; if (n >= 1e6) return (n / 1e6).toFixed(n % 1e6 >= 1e5 ? 1 : 0).replace(/\.0$/, '') + 'M'; if (n >= 1e4) return Math.round(n / 1e3) + 'K'; if (n >= 1e3) return (n / 1e3).toFixed(1) + 'K'; return String(Math.round(n)); }
function fmtCtx(n) { return n > 0 ? fmtTok(n) : '—'; }
function fmtPrice(v) { v = Number(v) || 0; if (v <= 0) return '—'; return '$' + (v < 1 ? v.toFixed(3).replace(/0$/, '') : v.toFixed(2)); }
function fmtCost(v, priced = true, isLocal = false) {
  if (isLocal) return '本机';
  // An unknown price is not the same as a free one; printing $0 hides the fact that the
  // model was never priced at all.
  if (!priced) return '未定价';
  v = Number(v) || 0;
  if (v <= 0) return '$0';
  if (v < 0.0001) return '< $0.0001';
  return '$' + v.toFixed(4);
}
