// Headless probe for the OrbytideUI web layer.
//
// Loads web/index.html in jsdom (scripts run for real), then asserts two things that are easy to
// break and dangerous when broken: injected markup never survives rendering, and the renderer's
// own output is not mangled by the sanitiser.
//
// Usage: node probe.mjs [path-to-index.html]

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { JSDOM } from 'jsdom';

const here = path.dirname(fileURLToPath(import.meta.url));
const target = path.resolve(here, process.argv[2] || '../../prototype/web/index.html');

// jsdom does not fetch external resources. Inline every <script src> in document order so the
// probe runs the same code, in the same order, as WebView2 does — including the split JS files
// and the generated IPC contract.
const webDir = path.dirname(target);
const externalScripts = [];
const rawHtml = fs.readFileSync(target, 'utf8');
let html = rawHtml;
html = html.replace(/<script src="([^"]+)"><\/script>/g, (tag, src) => {
  const full = path.join(webDir, src);
  externalScripts.push(src);
  if (!fs.existsSync(full)) {
    throw new Error(`missing script: ${src}`);
  }

  return `<script>\n${fs.readFileSync(full, 'utf8')}\n</script>`;
});

let failures = 0;
const check = (name, condition, detail = '') => {
  if (condition) {
    console.log(`  PASS  ${name}`);
  } else {
    failures++;
    console.log(`  FAIL  ${name}${detail ? ` — ${detail}` : ''}`);
  }
};

const dom = new JSDOM(html, {
  runScripts: 'dangerously',
  pretendToBeVisual: true,
  url: 'https://orbytide.local/index.html',
  beforeParse(window) {
    // The shell normally injects this; the page posts 'ready' on load.
    window.chrome = { webview: { postMessage() {}, addEventListener() {} } };
    window.requestAnimationFrame = cb => window.setTimeout(() => cb(Date.now()), 0);
    // WebView2 always has matchMedia; jsdom does not. The page uses it only to skip the
    // composer fly-in animation, so a constant "no preference" is enough.
    window.matchMedia = () => ({ matches: false, addEventListener() {}, removeEventListener() {}, addListener() {}, removeListener() {} });
  }
});

const { window } = dom;
const wait = ms => new Promise(resolve => window.setTimeout(resolve, ms));
await new Promise(resolve => {
  window.addEventListener('load', resolve);
  window.setTimeout(resolve, 800);
});
await wait(120);

console.log(`probe: ${target}`);
console.log('\n[0] split layout and CSP');
check('all external scripts loaded', externalScripts.length >= 14, externalScripts.join(', '));
check('ipc contract loads first', externalScripts[0] === 'ipc.generated.js', externalScripts[0]);
check('no inline script body remains', !/<script(?![^>]*\bsrc=)[^>]*>[\s\S]*?<\/script>/.test(rawHtml));
const csp = (html.match(/http-equiv="Content-Security-Policy" content="([^"]+)"/) || [])[1] || '';
check('CSP present', !!csp);
check('script-src has no unsafe-inline', /script-src\s+'self'/.test(csp) && !/script-src[^;]*unsafe-inline/.test(csp), csp);
check('script-src has no unsafe-eval', !/unsafe-eval/.test(csp), csp);
check('object and frame plugins denied', /object-src\s+'none'/.test(csp) && /frame-src\s+'none'/.test(csp));

console.log('\n[1] exports');
check('sanitizeHtml exists', typeof window.sanitizeHtml === 'function');
check('mount exists', typeof window.mount === 'function');
check('renderMarkdown exists', typeof window.renderMarkdown === 'function');

const { sanitizeHtml, mount, renderMarkdown, document } = window;

console.log('\n[2] injected markup is neutralised');
const handler = sanitizeHtml('<img src="x" onerror="alert(1)">');
check('onerror removed', !/onerror/i.test(handler), handler);
check('img kept without handler', /<img/i.test(handler), handler);

const script = sanitizeHtml('<p>before</p><script>alert(1)</script><p>after</p>');
check('script dropped', !/script/i.test(script), script);
check('surrounding text kept', script.includes('before') && script.includes('after'), script);

const jsHref = sanitizeHtml('<a href="javascript:alert(1)">open</a>');
check('javascript: href dropped', !/javascript:/i.test(jsHref), jsHref);
check('link text kept', jsHref.includes('open'), jsHref);

const styled = sanitizeHtml('<div style="background:url(https://evil.test/x)">x</div>');
check('remote url() style dropped', !/url\s*\(/i.test(styled), styled);

const iframe = sanitizeHtml('<iframe src="https://evil.test"></iframe><p>ok</p>');
check('iframe dropped', !/iframe/i.test(iframe), iframe);

const unknown = sanitizeHtml('<custom-elem>plain</custom-elem>');
check('unknown tag becomes text', !/custom-elem/i.test(unknown) && unknown.includes('plain'), unknown);

const form = sanitizeHtml('<form action="/x"><input name="a"></form><span>keep</span>');
check('form and input dropped', !/<form|<input/i.test(form) && form.includes('keep'), form);

const own = document.createElement('div');
mount(own, '<a href="#" onclick="steal()">click</a>');
const anchor = own.querySelector('a');
check('mount strips onclick', anchor && !anchor.hasAttribute('onclick'), own.innerHTML);

console.log('\n[3] own rendering survives sanitising');
const markdown = renderMarkdown([
  '# 标题一',
  '',
  '普通 **粗体** 与 `行内代码`，还有 [链接](https://example.com)。',
  '',
  '| 列 A | 列 B |',
  '| --- | ---: |',
  '| 1 | 2 |',
  '',
  '```js',
  'const answer = 42;',
  '```',
  '',
  '- 第一项',
  '- 第二项',
  '',
  '> 引用'
].join('\n'));
check('heading kept', /<h1>标题一<\/h1>/.test(markdown), markdown.slice(0, 120));
check('bold kept', /<strong>粗体<\/strong>/.test(markdown));
check('inline code kept', /<code>行内代码<\/code>/.test(markdown));
check('link kept', /<a href="https:\/\/example\.com"/.test(markdown));
check('table kept', /<table>/.test(markdown) && /<th style="text-align:left">/.test(markdown));
check('code block kept', /<div class="codeblk">/.test(markdown));
check('copy button kept', /<button class="codecopy" type="button" data-copy>/.test(markdown));
check('list kept', /<ul>/.test(markdown) && /<li>第一项<\/li>/.test(markdown));
check('quote kept', /<blockquote>/.test(markdown));

console.log('\n[4] model text cannot become markup');
const escaped = renderMarkdown('普通文本 <b>不是标签</b> 与 <img src=x onerror=alert(1)>');
// <b>/<u>/<br> and friends are a documented inline subset; anything else must stay text.
check('inline subset allowed', escaped.includes('<b>不是标签</b>'), escaped);
check('img tag stays text', escaped.includes('&lt;img') && !/<img/i.test(escaped), escaped);
check('no live handler built', !/<[^>]+\son[a-z]+=/i.test(escaped), escaped);

const payload = renderMarkdown('<script>alert(1)</script>\n\n<img src=x onerror=alert(1)>');
check('script payload stays text', !/<script/i.test(payload), payload);
check('img payload stays text', !/<img/i.test(payload), payload);
check('payload reached viewer inert', !/<[^>]+\son[a-z]+=/i.test(payload), payload);

console.log('\n[5] real viewer path');
const body = document.createElement('div');
body.className = 'body md';
mount(body, renderMarkdown('**hi** <img src=x onerror=alert(1)>'));
const imgs = [...body.querySelectorAll('img')];
check('rendered img has no handler', imgs.every(img => !img.hasAttribute('onerror')), body.innerHTML);
check('rendered strong survives', !!body.querySelector('strong'));

console.log('\n[6] panel templates keep their structure');
const trailHost = document.createElement('div');
mount(trailHost, window.traceTurnHtml({
  at: '12:00', mode: 'agent', durationMs: 1200, toolCalls: 1, inputTokens: 10, outputTokens: 20,
  steps: [
    { kind: 'system', label: '系统提示词', text: '你是助手。' },
    { kind: 'user', label: '用户', text: '你好' },
    { kind: 'tool', name: 'read_file', label: 'read_file', args: '{"path":"a.md"}', ok: true, text: 'ok' }
  ]
}, 1, false));
check('trajectory turn is a <details>', !!trailHost.querySelector('details.tturn'), trailHost.innerHTML.slice(0, 120));
check('trajectory renders the user step', /你好/.test(trailHost.textContent));
check('trajectory renders the tool step', !!trailHost.querySelector('.tsrow.k-tool'));

const toolHost = document.createElement('div');
mount(toolHost, '<div class="who"><i></i>AGENT TOOL · read_file</div><div class="toolcard ok"><div class="toolhead"><b>read_file</b><span class="tstat">执行成功</span></div><pre>safe</pre></div>');
check('tool card survives', !!toolHost.querySelector('.toolcard.ok') && !!toolHost.querySelector('pre'));

const buttonHost = document.createElement('div');
mount(buttonHost, '<button type="button" class="ax" data-att-del="x" title="移除">x</button>');
check('panel button keeps data attribute', buttonHost.querySelector('button')?.getAttribute('data-att-del') === 'x');

console.log('\n[7] permission panel');
window.renderGeneral();
const general = document.querySelector('#paneGeneral');
check('permission section rendered', !!general && general.textContent.includes('工具授权'));
check('empty grant list explained', !!general && general.textContent.includes('还没有永久授权'));

const confirmHost = document.createElement('div');
mount(confirmHost, `<article class="message tool confirm" data-confirm-id="ab12"><div class="toolcard warn"><div class="toolhead"><b>修改文件</b><span class="tstat">等待确认</span></div><div class="confirm-actions"><button class="btn tiny solid" data-confirm="once" data-id="ab12">允许一次</button><button class="btn tiny" data-confirm="deny" data-id="ab12">拒绝</button></div></div></article>`);
check('confirm card keeps its buttons', confirmHost.querySelectorAll('[data-confirm]').length === 2, confirmHost.innerHTML.slice(0, 120));
check('confirm card keeps the request id', confirmHost.querySelector('.confirm')?.dataset.confirmId === 'ab12');

console.log('\n[7b] licence panel');
check('licence section rendered', general.textContent.includes('开源许可'), general.textContent.slice(0, 60));
check('licence section names AGPL', general.textContent.includes('AGPL-3.0'));
const licenceButton = general.querySelector('[data-action="licenses"]');
check('licence button present', !!licenceButton);
const licenceSent = [];
window.chrome.webview.postMessage = message => licenceSent.push(message);
licenceButton?.dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(10);
check('licence button asks the host to open the folder',
      licenceSent.some(message => message && message.type === 'app.openLicenses'),
      JSON.stringify(licenceSent));

console.log('\n[7c] IPC contract violations');
check('generated contract is loaded', !!window.IPC && Array.isArray(window.IPC.toWeb));
check('contract knows host events', window.IPC.isEvent('chat.delta') && window.IPC.toWeb.length > 50,
      String(window.IPC.toWeb.length));
check('contract knows page commands', window.IPC.isCommand('chat.send') && window.IPC.isCommand('ready'));
check('contract knows payload keys', window.IPC.fieldsOf('chat.delta').includes('content'),
      JSON.stringify(window.IPC.fieldsOf('chat.delta')));
const ipcWarns = [];
const originalWarn = console.warn;
console.warn = (...args) => ipcWarns.push(args.join(' '));
window.handleMessage({ data: { type: 'ipc.error', payload: { type: 'chat.nope', message: '未知的前端命令。' } } });
check('ipc.error names the offending command',
      ipcWarns.some(line => line.includes('chat.nope')), JSON.stringify(ipcWarns));

document.documentElement.dataset.debug = '1';
window.handleMessage({ data: { type: 'ghost.event', payload: {} } });
check('unknown event warns in debug mode', ipcWarns.some(line => line.includes('ghost.event')), JSON.stringify(ipcWarns));
check('undeclared event says so explicitly',
      ipcWarns.some(line => line.includes('未在 Ipc/Contracts.cs 中声明')), JSON.stringify(ipcWarns));

const beforeDeclared = ipcWarns.length;
window.handleMessage({ data: { type: 'chat.delta', payload: { content: 'hi' } } });
check('a handled event does not warn', ipcWarns.length === beforeDeclared, JSON.stringify(ipcWarns.slice(beforeDeclared)));

document.documentElement.dataset.debug = '0';
ipcWarns.length = 0;
window.handleMessage({ data: { type: 'ghost.event', payload: {} } });
check('unknown event stays silent in production', ipcWarns.length === 0, JSON.stringify(ipcWarns));
console.warn = originalWarn;

console.log('\n[8] session list (W2-4)');
const sent = [];
window.chrome.webview.postMessage = message => sent.push(message);

check('search box present', !!document.querySelector('#sessionSearch'));
check('archive toggle present', !!document.querySelector('#archivedToggle'));

const items = [
  { id: 'a', title: '部署脚本排障', turns: 4, archived: false, updatedAt: '2026-11-22T10:00:00+08:00' },
  { id: 'b', title: '已归档的会话', turns: 2, archived: true, updatedAt: '2026-11-21T10:00:00+08:00' }
];
const pushHistory = () => {
  window.handleMessage({ data: { type: 'history', payload: { activeId: 'a', items } } });
  return wait(20);
};
await pushHistory();
const rows = [...document.querySelectorAll('#sessionList .session')];
check('archived rows hidden by default', rows.length === 1, String(rows.length));
check('active row marked', !!rows[0] && rows[0].classList.contains('active'));
check('row carries its id', rows[0]?.dataset.sessionId === 'a', rows[0]?.dataset.sessionId);
check('row has a menu trigger', !!rows[0]?.querySelector('[data-session-menu="a"]'));

const openMenu = row => {
  row.querySelector('[data-session-menu]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
  return wait(20);
};
await openMenu(rows[0]);
check('menu offers three actions',
      document.querySelectorAll('.session-menu [data-session-action]').length === 3,
      String(document.querySelectorAll('.session-menu [data-session-action]').length));

// --- rename, inline ---------------------------------------------------------
document.querySelector('[data-session-action="rename"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const renameInput = document.querySelector('.session-rename');
check('inline rename input appears', !!renameInput && renameInput.value === '部署脚本排障', renameInput?.value);
renameInput.value = '发布流程重写';
renameInput.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
await wait(20);
const renamed = sent.filter(item => item.type === 'conversation.rename').pop();
check('rename posted with the new title',
      !!renamed && renamed.id === 'a' && renamed.title === '发布流程重写',
      JSON.stringify(renamed));

await pushHistory();
const beforeBlank = sent.length;
await openMenu(document.querySelector('#sessionList .session'));
check('menu click posts nothing', sent.length === beforeBlank, JSON.stringify(sent.slice(beforeBlank)));
document.querySelector('[data-session-action="rename"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('rename click posts nothing', sent.length === beforeBlank, JSON.stringify(sent.slice(beforeBlank)));
const blankInput = document.querySelector('.session-rename');
blankInput.value = '   ';
blankInput.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
await wait(20);
check('blank rename is not posted', sent.length === beforeBlank, JSON.stringify(sent.slice(beforeBlank)));

// --- archive toggle ---------------------------------------------------------
document.querySelector('#archivedToggle').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const toggleRequest = sent.filter(item => item.type === 'conversation.search').pop();
check('archive toggle asks for archived rows',
      !!toggleRequest && toggleRequest.includeArchived === true,
      JSON.stringify(toggleRequest));
window.handleMessage({
  data: { type: 'history.search', payload: { requestId: toggleRequest?.requestId, items } }
});
await wait(20);
const allRows = [...document.querySelectorAll('#sessionList .session')];
check('archived row visible after toggle', allRows.length === 2, String(allRows.length));
check('archived row dimmed', !!allRows[1] && allRows[1].classList.contains('archived'));

// --- stale replies ----------------------------------------------------------
window.handleMessage({
  data: { type: 'history.search', payload: { requestId: 's999', items: [{ id: 'z', title: '过期结果' }] } }
});
await wait(20);
check('stale search reply ignored', !document.querySelector('#sessionList').textContent.includes('过期结果'));

// --- typing posts a search --------------------------------------------------
const searchBox = document.querySelector('#sessionSearch');
searchBox.value = '部署';
searchBox.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(260);
const typed = sent.filter(item => item.type === 'conversation.search').pop();
check('typing posts the current query', !!typed && typed.query === '部署', JSON.stringify(typed));
check('search carries the archive flag', !!typed && typed.includeArchived === true);
check('search carries a request id', !!typed && /^s\d+$/.test(String(typed.requestId)), typed?.requestId);

searchBox.value = '';
searchBox.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(260);

// --- delete needs a second click -------------------------------------------
await pushHistory();
const deleteRow = [...document.querySelectorAll('#sessionList .session')].find(row => row.dataset.sessionId === 'a');
await openMenu(deleteRow);
const beforeDelete = sent.filter(item => item.type === 'conversation.delete').length;
document.querySelector('[data-session-action="delete"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('first delete click only asks',
      sent.filter(item => item.type === 'conversation.delete').length === beforeDelete);
check('confirmation is inline', !!document.querySelector('[data-session-action="delete-confirm"]'));
document.querySelector('[data-session-action="delete-confirm"]')
  .dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const deleted = sent.filter(item => item.type === 'conversation.delete').pop();
check('confirmed delete posted', !!deleted && deleted.id === 'a', JSON.stringify(deleted));

console.log('\n[9] optional proxy extension (W3-4)');
window.handleMessage({
  data: { type: 'proxy.state', payload: { available: false, config: {}, status: { installed: false, running: false } } }
});
// 主界面不再有恒为 0 的网络仪表：代理降级到「高级 → 实验性」，
// 流量只在代理页内部显示，导航项默认不出现。
check('the sidebar has no network meter', document.querySelector('#netPanel') === null);
check('core build hides the proxy nav item', document.querySelector('[data-nav="proxy"]').hidden === true);
window.openSettings('proxy');
check('proxy page cannot be opened in a core build', document.querySelector('#settingsScrim').hidden === true);
window.switchPage('proxy');
check('switchPage refuses the proxy pane', document.querySelector('#paneProxy').classList.contains('hidden'));

window.handleMessage({
  data: { type: 'proxy.state', payload: { available: true, config: {}, status: { installed: false, running: false } } }
});
check('an available proxy stays out of the nav by default', document.querySelector('[data-nav="proxy"]').hidden === true);
window.applyDeveloperMode(true);
check('developer mode reveals the proxy nav', document.querySelector('[data-nav="proxy"]').hidden === false);
window.openSettings('proxy');
check('the proxy pane still owns its traffic line', !!document.querySelector('#proxyTraffic'));
window.applyDeveloperMode(false);

console.log('\n[10] knowledge workspace manager (Order 05)');
// Drive the AnythingLLM knowledge pane through the real bridge dispatch, the way WebView2 does.
const kbSent = [];
window.chrome.webview.postMessage = message => kbSent.push(message);

// --- service not ready: empty state, no fake controls ----------------------
window.handleMessage({
  data: { type: 'anything.state', payload: { ready: false, running: false, state: 'Unavailable', message: '' } }
});
window.switchPage('anything');
check('knowledge pane is visible', !document.querySelector('#paneAnything').classList.contains('hidden'));
// 空状态必须回答三个问题：这是什么、要等多久、失败了怎么办。
const kbEmptyText = document.querySelector('#kbList').textContent;
check('not-ready state explains what the engine does', kbEmptyText.includes('引擎') && kbEmptyText.includes('文档'));
check('not-ready state says how long the first start takes', kbEmptyText.includes('秒'));
check('not-ready state offers a retry and the logs', !!document.querySelector('[data-kb-start]') && !!document.querySelector('[data-kb-logs]'));

// --- service ready with an empty list --------------------------------------
window.handleMessage({
  data: { type: 'anything.state', payload: { ready: true, running: false, state: 'Ready', message: '' } }
});
await wait(20);
window.handleMessage({ data: { type: 'anything.workspaces', payload: { ok: true, requestId: 'r1', items: [], itemsCount: 0 } } });
await wait(20);
check('empty list explains itself', document.querySelector('#kbList').textContent.includes('还没有工作区'));
check('create box present', !!document.querySelector('#kbNewName'));

// --- create posts a name and carries a request id --------------------------
const nameBox = document.querySelector('#kbNewName');
nameBox.value = '中文知识空间';
document.querySelector('#kbCreate').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const created = kbSent.filter(m => m.type === 'anything.workspace.create').pop();
check('create posted', !!created && created.name === '中文知识空间', JSON.stringify(created));
check('create carries a request id', !!created && !!created.requestId);

// --- blank name is refused without posting ---------------------------------
const kbBeforeBlank = kbSent.filter(m => m.type === 'anything.workspace.create').length;
nameBox.value = '   ';
document.querySelector('#kbCreate').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('blank name is not posted', kbSent.filter(m => m.type === 'anything.workspace.create').length === kbBeforeBlank);

// --- list render + XSS: a hostile name must not become markup --------------
const hostile = '<img src=x onerror="alert(1)">坏名';
window.handleMessage({
  data: { type: 'anything.workspaces', payload: { ok: true, requestId: 'r2', items: [
    { slug: 'ws-a', name: '正常空间', vectorCount: 12, threads: 3 },
    { slug: 'ws-x', name: hostile, vectorCount: 0, threads: 0 }
  ], itemsCount: 2 } }
});
await wait(20);
const kbRows = [...document.querySelectorAll('#kbList .kb-item')];
check('two workspace rows rendered', kbRows.length === 2, String(kbRows.length));
check('hostile name is escaped, no img element', !document.querySelector('#kbList .kb-item img'));
check('hostile name text still shown as text', document.querySelector('#kbList').textContent.includes('坏名'));
check('row carries its slug', kbRows.some(r => r.dataset.slug === 'ws-a'));

// --- selecting a workspace requests its details ----------------------------
const wsARow = kbRows.find(r => r.dataset.slug === 'ws-a');
wsARow.dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const opened = kbSent.filter(m => m.type === 'anything.workspace.open').pop();
check('select posts workspace.open with the slug', !!opened && opened.slug === 'ws-a', JSON.stringify(opened));

// --- detail render shows settings, not raw JSON ----------------------------
window.handleMessage({
  data: { type: 'anything.workspace', payload: { ok: true, requestId: opened?.requestId, item: {
    id: 1, slug: 'ws-a', name: '正常空间', vectorCount: 12, threads: 3,
    openAiTemp: 0.7, openAiHistory: 20, openAiPrompt: '你好', chatMode: 'chat',
    topN: 4, similarityThreshold: 0.25, vectorSearchMode: 'default', queryRefusalResponse: ''
  } } }
});
await wait(20);
check('detail shows the name, not slug or JSON', document.querySelector('#kbDetail').textContent.includes('正常空间'));
check('settings form renders fields', !!document.querySelector('#kbDetail [data-kbf="name"]'));
check('temperature field present', !!document.querySelector('#kbDetail [data-kbf="openAiTemp"]'));
check('no raw JSON blob dumped to the pane', !/[\"\\{]{2}/.test(document.querySelector('#kbDetail').textContent));

// --- editing marks dirty and enables save/reset ----------------------------
const saveBtn = document.querySelector('#kbDetail [data-kbact="save"]');
check('save disabled before edits', saveBtn.disabled === true);
const nameField = document.querySelector('#kbDetail [data-kbf="name"]');
nameField.value = '改名后的空间';
nameField.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(20);
check('editing enables save', document.querySelector('#kbDetail [data-kbact="save"]').disabled === false);
check('editing enables reset', document.querySelector('#kbDetail [data-kbact="reset"]').disabled === false);

// --- reset discards the draft ----------------------------------------------
document.querySelector('#kbDetail [data-kbact="reset"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('reset clears the draft', document.querySelector('#kbDetail [data-kbf="name"]').value === '正常空间');
check('reset disables save again', document.querySelector('#kbDetail [data-kbact="save"]').disabled === true);

// --- save posts settings with a request id and marks busy ------------------
// Re-query after reset: the detail DOM was rebuilt, so the old node is detached.
const nameField2 = document.querySelector('#kbDetail [data-kbf="name"]');
nameField2.value = '改名后的空间';
nameField2.dispatchEvent(new window.Event('input', { bubbles: true }));
document.querySelector('#kbDetail [data-kbact="save"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const saved = kbSent.filter(m => m.type === 'anything.workspace.update').pop();
check('save posted', !!saved && saved.slug === 'ws-a', JSON.stringify(saved));
check('save carries settings', !!saved && saved.settings && saved.settings.name === '改名后的空间');
check('save carries a request id', !!saved && !!saved.requestId);

// --- late/stale detail response must not clobber a newer selection ---------
window.handleMessage({
  data: { type: 'anything.workspace', payload: { ok: true, requestId: 'stale-open', item: {
    slug: 'ws-a', name: '过期详情', openAiPrompt: '不应覆盖'
  } } }
});
await wait(20);
// ws-a is still the selection but the stale requestId (not kbOpenSeq) must not reset the draft
// that the user is mid-edit on. We assert the draft/name is not forcibly overwritten to 过期详情.
check('stale open response does not reset the working draft',
      document.querySelector('#kbDetail [data-kbf="name"]')?.value !== '过期详情');

// --- delete needs a second, explicit confirm -------------------------------
const beforeDel = kbSent.filter(m => m.type === 'anything.workspace.delete').length;
document.querySelector('#kbDetail [data-kbact="delete"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('first delete click only asks', kbSent.filter(m => m.type === 'anything.workspace.delete').length === beforeDel);
check('delete confirmation is inline (no window.confirm)', !!document.querySelector('#kbDeleteConfirm'));
document.querySelector('#kbDeleteConfirm').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const kbDeleted = kbSent.filter(m => m.type === 'anything.workspace.delete').pop();
check('confirmed delete posted with the slug', !!kbDeleted && kbDeleted.slug === 'ws-a', JSON.stringify(kbDeleted));

// --- delete completion removes the row -------------------------------------
window.handleMessage({
  data: { type: 'anything.workspace.deleted', payload: { ok: true, slug: 'ws-a', requestId: kbDeleted?.requestId } }
});
await wait(20);
check('deleted workspace leaves the list', ![...document.querySelectorAll('#kbList .kb-item')].some(r => r.dataset.slug === 'ws-a'));

// --- large list stays responsive (event delegation, no full innerHTML churn) -
const many = Array.from({ length: 200 }, (_, i) => ({ slug: `ws-${i}`, name: `空间 ${i}`, vectorCount: 0, threads: 0 }));
window.handleMessage({ data: { type: 'anything.workspaces', payload: { ok: true, requestId: 'r3', items: many, itemsCount: 200 } } });
await wait(20);
check('large list renders 200 rows', document.querySelectorAll('#kbList .kb-item').length === 200);

console.log('\n[11] document library and job centre (Order 06)');
const docSent = [];
window.chrome.webview.postMessage = message => docSent.push(message);

// --- switch to the documents tab ---------------------------------------------
window.handleMessage({
  data: { type: 'anything.state', payload: { ready: true, running: true, state: 'Ready', message: '' } }
});
await wait(20);
window.switchPage('anything');
await wait(20);
check('the knowledge pane opened on the spaces tab',
      !document.querySelector('#kbSpacesPane').classList.contains('hidden'));
document.querySelector('[data-kbtab="documents"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the documents tab is shown', !document.querySelector('#kbDocPane').classList.contains('hidden'));
check('the spaces pane is hidden', document.querySelector('#kbSpacesPane').classList.contains('hidden'));
check('the library list exists', !!document.querySelector('#kbDocList'));
check('the job centre exists', !!document.querySelector('#kbJobList'));
check('the file picker is offered', !!document.querySelector('#kbPickFiles'));
check('picking a file asks the host', (() => {
  document.querySelector('#kbPickFiles').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
  return true;
})());
await wait(20);
const pick = docSent.filter(m => m.type === 'anything.documents.pick').pop();
check('the pick command was posted', !!pick, JSON.stringify(docSent.slice(-3)));
check('the pick carries a request id', !!pick && !!pick.requestId);

// --- empty library -----------------------------------------------------------
check('an empty library explains itself', document.querySelector('#kbDocList').textContent.includes('知识库还是空的'),
      document.querySelector('#kbDocList').textContent.slice(0, 80));
check('the empty library offers the one action that starts it', !!document.querySelector('#kbEmptyPick'));
check('the empty library says what a knowledge base is for',
      document.querySelector('#kbDocList').textContent.includes('向量'));

// --- accepted file types come from the engine --------------------------------
window.handleMessage({
  data: { type: 'anything.documents.types', payload: { ok: true, requestId: 't1', extensions: ['.txt', '.md', '.pdf'] } }
});
await wait(20);
check('the accepted types are shown', document.querySelector('#kbImportBody').textContent.includes('.pdf'),
      document.querySelector('#kbImportBody').textContent.slice(0, 80));

// --- the library list renders and escapes -------------------------------------
window.handleMessage({
  data: { type: 'anything.documents', payload: { ok: true, requestId: 'd1', folders: [{ name: 'custom-documents' }], items: [
    { name: 'a.txt-1.json', location: 'custom-documents/a.txt-1.json', title: 'a.txt', size: 2048, type: 'file' },
    { name: '<img src=x onerror=alert(1)>.json', location: 'custom-documents/<img src=x onerror=alert(1)>.json', title: '<img src=x onerror=alert(1)>' }
  ], itemsCount: 2 } }
});
await wait(20);
const docRows = document.querySelectorAll('#kbDocList .kb-doc');
check('two documents listed', docRows.length === 2, String(docRows.length));
check('a hostile title is escaped', !document.querySelector('#kbDocList img'));
check('the hostile title is still readable as text', document.querySelector('#kbDocList').textContent.includes('onerror'));
check('the size is formatted', document.querySelector('#kbDocList').textContent.includes('2.0 KB'),
      document.querySelector('#kbDocList').textContent.slice(0, 120));
check('the document count is shown', document.querySelector('#kbDocCount').textContent.includes('2 个文档'));

// --- selecting a document then deleting it needs a second confirm -------------
const firstBox = document.querySelectorAll('#kbDocList .kb-doc input')[0];
firstBox.checked = true;
firstBox.dispatchEvent(new window.Event('change', { bubbles: true }));
await wait(20);
check('a selection is remembered', document.querySelectorAll('#kbDocList .kb-doc.sel').length === 1);

const beforeDocDelete = docSent.filter(m => m.type === 'anything.documents.delete').length;
document.querySelector('#kbDeleteDocs').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the first delete click only asks', docSent.filter(m => m.type === 'anything.documents.delete').length === beforeDocDelete);
check('the confirmation is inline, not window.confirm', !!document.querySelector('#kbConfirmDeleteDocs'));
document.querySelector('#kbConfirmDeleteDocs').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const docDelete = docSent.filter(m => m.type === 'anything.documents.delete').pop();
check('the confirmed delete posts the locations', !!docDelete && docDelete.locations?.length === 1,
      JSON.stringify(docDelete));
check('the delete carries a request id', !!docDelete && !!docDelete.requestId);

// --- importing a file goes through the duplicate check first --------------------
window.handleMessage({
  data: { type: 'anything.documents.picked', payload: { ok: true, requestId: 'p1', files: ['C:\\docs\\a.txt'] } }
});
await wait(20);
check('the picked file is listed', document.querySelector('#kbImportBody').textContent.includes('a.txt'));
check('the import button is enabled', document.querySelector('#kbDoImportFiles').disabled === false);
document.querySelector('#kbDoImportFiles').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const dupCheck = docSent.filter(m => m.type === 'anything.documents.duplicates').pop();
check('the import asks the host about duplicates first', !!dupCheck && dupCheck.files?.length === 1, JSON.stringify(dupCheck));
check('nothing is uploaded before the duplicate answer', !docSent.some(m => m.type === 'anything.documents.import'));

// --- a duplicate is reported and the user chooses what happens ---------------
window.handleMessage({
  data: { type: 'anything.documents.duplicates', payload: { ok: true, requestId: 'p1', files: [
    { path: 'C:\\docs\\a.txt', name: 'a.txt', size: 12, sha256: 'abc', isDuplicate: true, match: 'hash',
      existingLocation: 'custom-documents/a.txt-1.json', existingTitle: 'a.txt', reason: '内容与已有文档完全相同。' }
  ] } }
});
await wait(20);
check('the duplicate dialog is shown', !!document.querySelector('#kbDuplicateDialog'));
check('the duplicate reason is shown', document.querySelector('#kbDuplicateDialog').textContent.includes('内容与已有文档完全相同'));
check('the three choices are offered',
  [...document.querySelectorAll('#kbDuplicateDialog .kb-dup-choice option')].map(o => o.value).join(',') === 'skip,keep,reembed',
  [...document.querySelectorAll('#kbDuplicateDialog .kb-dup-choice option')].map(o => o.value).join(','));

// --- choosing "keep a copy" imports the file as a second copy -----------------
const dupSelect = document.querySelector('#kbDuplicateDialog .kb-dup-choice');
dupSelect.value = 'keep';
dupSelect.dispatchEvent(new window.Event('change', { bubbles: true }));
await wait(20);
document.querySelector('#kbDupConfirm').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const fileImport = docSent.filter(m => m.type === 'anything.documents.import').pop();
check('the file import posts the paths', !!fileImport && fileImport.files?.length === 1, JSON.stringify(fileImport));
check('the file import names the workspaces', !!fileImport && Array.isArray(fileImport.workspaces));
check('the chosen duplicate policy is posted', !!fileImport && fileImport.duplicatePolicy === 'keep', JSON.stringify(fileImport));
check('the duplicate dialog is closed', !document.querySelector('#kbDuplicateDialog'));

// --- link import -------------------------------------------------------------
window.document.querySelector('[data-kbimp="link"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the link mode shows a url field', !!document.querySelector('#kbLinkUrl'));
document.querySelector('#kbLinkUrl').value = 'https://example.com/page';
document.querySelector('#kbDoImportLink').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const linkImport = docSent.filter(m => m.type === 'anything.documents.importLink').pop();
check('the link import posts the url', !!linkImport && linkImport.link === 'https://example.com/page', JSON.stringify(linkImport));

// --- raw text import ---------------------------------------------------------
window.document.querySelector('[data-kbimp="text"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the text mode shows a title field', !!document.querySelector('#kbTextTitle'));
document.querySelector('#kbTextTitle').value = '我的笔记';
document.querySelector('#kbTextBody').value = '一些内容';
document.querySelector('#kbDoImportText').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const textImport = docSent.filter(m => m.type === 'anything.documents.importText').pop();
check('the text import posts the title', !!textImport && textImport.title === '我的笔记', JSON.stringify(textImport));
check('the text import posts the body', !!textImport && textImport.text === '一些内容');

// --- the job centre shows the real stage -------------------------------------
window.handleMessage({
  data: { type: 'anything.jobs', payload: { ok: true, requestId: null, items: [
    { jobId: 'j1', kind: 'file', source: 'C:\\docs\\a.txt', state: 'Embedding', message: '正在生成向量并写入知识空间。', isActive: true, canRetry: false },
    { jobId: 'j2', kind: 'link', source: 'https://example.com', state: 'Failed', message: '链接采集失败。', error: 'HTTP 500', isActive: false, canRetry: true }
  ], itemsCount: 2 } }
});
await wait(20);
const jobCards = document.querySelectorAll('#kbJobList .kb-job');
check('both jobs are listed', jobCards.length === 2, String(jobCards.length));
check('the running job shows its stage', jobCards[0].textContent.includes('嵌入中'), jobCards[0].textContent);
check('the failed job shows its stage', jobCards[1].textContent.includes('失败'));
check('the upstream error is shown', jobCards[1].textContent.includes('HTTP 500'));
check('the failed job offers a retry', !!jobCards[1].querySelector('.ja button'));
check('the running job offers a cancel', !!jobCards[0].querySelector('.ja button'));
jobCards[1].querySelector('.ja button').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the retry posts the job id', docSent.some(m => m.type === 'anything.jobs.retry' && m.jobId === 'j2'));

// --- clearing finished jobs --------------------------------------------------
document.querySelector('#kbJobsClear').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('clearing posts the command', docSent.some(m => m.type === 'anything.jobs.clear'));

// --- folders -----------------------------------------------------------------
document.querySelector('#kbNewFolder').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the folder input is inline, not window.prompt', !!document.querySelector('#kbFolderInput'));
document.querySelector('#kbFolderInput').value = 'reports';
document.querySelector('#kbFolderInput').dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
await wait(20);
const folder = docSent.filter(m => m.type === 'anything.documents.createFolder').pop();
check('the folder name is posted', !!folder && folder.name === 'reports', JSON.stringify(folder));

console.log('\n[12] document library dual view, preview and job filters (Order 06)');

// --- pick a workspace again so the members view has a target ---------------
const wsRow = [...document.querySelectorAll('#kbList .kb-item')].find(r => r.dataset.slug === 'ws-0');
wsRow.dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
// The workspace may still hold an unsaved draft from the earlier test, in which case the
// first click only asks. Confirm the switch, then the selection really moves.
if (document.querySelector('#kbSwitchConfirm')) {
  document.querySelector('#kbSwitchConfirm').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
  await wait(20);
}
check('a workspace is selected again', document.querySelector('#kbDetail').textContent.includes('空间 0'),
  document.querySelector('#kbDetail').textContent.slice(0, 80));

// --- the members view asks the host for the members of the selected space ---
document.querySelector('[data-kbview="members"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const membersAsk = docSent.filter(m => m.type === 'anything.documents.members').pop();
check('the members view asks for the workspace members', !!membersAsk, JSON.stringify(docSent.slice(-3)));
check('the members view names the workspace', !!membersAsk && membersAsk.slug === 'ws-0', JSON.stringify(membersAsk));

window.handleMessage({
  data: { type: 'anything.documents.members', payload: { ok: true, requestId: membersAsk?.requestId, slug: 'ws-0', items: [
    { docId: 'd1', filename: 'a.txt', location: 'custom-documents/a.txt-1.json', pinned: true, watched: false, title: 'a.txt', wordCount: 120 }
  ], itemsCount: 1 } }
});
await wait(20);
check('the member document is listed', document.querySelectorAll('#kbDocList .kb-doc').length === 1,
  String(document.querySelectorAll('#kbDocList .kb-doc').length));
check('the pinned state is shown', document.querySelector('#kbDocList').textContent.includes('已固定'));
check('the member view offers to remove it from the space',
  !!document.querySelector('#kbDocList .kb-docacts button'));

// --- back to the library ----------------------------------------------------
document.querySelector('[data-kbview="library"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);

// --- search and sort go to the host ----------------------------------------
const docSearchBox = document.querySelector('#kbDocSearch');
docSearchBox.value = '报告';
docSearchBox.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(340);
const searched = docSent.filter(m => m.type === 'anything.documents.list').pop();
check('the search term is posted', !!searched && searched.search === '报告', JSON.stringify(searched));

const sortSelect = document.querySelector('#kbDocSort');
sortSelect.value = 'size';
sortSelect.dispatchEvent(new window.Event('change', { bubbles: true }));
await wait(20);
const sorted = docSent.filter(m => m.type === 'anything.documents.list').pop();
check('the sort order is posted', !!sorted && sorted.sort === 'size', JSON.stringify(sorted));

// --- paging ------------------------------------------------------------------
window.handleMessage({
  data: { type: 'anything.documents', payload: { ok: true, requestId: 'd2', view: 'library', folder: '',
    folders: [{ name: 'custom-documents' }],
    items: [{ name: 'b.txt-2.json', location: 'custom-documents/b.txt-2.json', title: 'b.txt', size: 4096 }],
    itemsCount: 1, totalCount: 120, hasMore: true, offset: 50, limit: 50 } }
});
await wait(20);
check('the total is shown, not just the page', document.querySelector('#kbDocCount').textContent.includes('120'),
  document.querySelector('#kbDocCount').textContent);
check('the next page is offered', document.querySelector('#kbNextPage').disabled === false);
document.querySelector('#kbNextPage').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const paged = docSent.filter(m => m.type === 'anything.documents.list').pop();
check('the next page asks for the next offset', !!paged && paged.offset === 100, JSON.stringify(paged));

// --- the preview is a controlled view, not the Anything page -----------------
document.querySelector('#kbDocList .kb-docacts button').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const previewAsk = docSent.filter(m => m.type === 'anything.documents.preview').pop();
check('the preview asks the host for the location', !!previewAsk && !!previewAsk.location, JSON.stringify(previewAsk));

window.handleMessage({
  data: { type: 'anything.documents.preview', payload: { ok: true, requestId: previewAsk?.requestId,
    location: 'custom-documents/b.txt-2.json', title: 'b.txt', text: '正文内容', truncated: false,
    wordCount: 42, canOpenOriginal: true, originalPath: 'C:\\docs\\b.txt' } }
});
await wait(20);
check('the preview is shown', !!document.querySelector('#kbPreviewDialog'));
check('the preview shows the text', document.querySelector('#kbPreviewDialog').textContent.includes('正文内容'));
check('the preview never renders markup from the document', !document.querySelector('#kbPreviewDialog img'));
check('opening the original is a button, not automatic', !!document.querySelector('#kbOpenOriginal'));
document.querySelector('#kbOpenOriginal').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const openAsk = docSent.filter(m => m.type === 'anything.documents.open').pop();
check('the original is opened only after the user clicks', !!openAsk && !!openAsk.location, JSON.stringify(openAsk));

// --- the task centre filters -------------------------------------------------
document.querySelector('[data-kbjob="failed"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the failed filter shows only failed jobs', document.querySelectorAll('#kbJobList .kb-job').length === 1,
  String(document.querySelectorAll('#kbJobList .kb-job').length));
document.querySelector('[data-kbjob="active"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the active filter shows only running jobs', document.querySelectorAll('#kbJobList .kb-job').length === 1);
document.querySelector('[data-kbjob="all"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the all filter shows every job', document.querySelectorAll('#kbJobList .kb-job').length === 2,
  String(document.querySelectorAll('#kbJobList .kb-job').length));

console.log('\n[13] knowledge-grounded answers (Order 08)');
const ragSent = [];
window.chrome.webview.postMessage = message => ragSent.push(message);
window.applyDeveloperMode(false);
window.showEmpty();
await wait(20);

check('the knowledge switch defaults to off', document.querySelector('#ragBtn').textContent.includes('关'));
check('the workspace picker is hidden while off', document.querySelector('#ragWorkspace').hidden === true);

window.handleMessage({
  data: { type: 'anything.workspaces', payload: { ok: true, items: [{ name: '手册', slug: 'manual', vectorCount: 12 }] } }
});
await wait(20);
window.setRagMode('chat', false);
check('turning it on paints the mode', document.querySelector('#ragBtn').textContent.includes('参考'));
check('turning it on reveals the workspace picker', document.querySelector('#ragWorkspace').hidden === false);

// 前面的用例可能留下一个"进行中"的请求；先收尾，否则 submit 会去取消旧流而不是发送。
window.handleMessage({ data: { type: 'chat.done', payload: { chars: 1 } } });
await wait(20);
document.querySelector('#heroInput').value = '部署端口是多少？';
window.submit(document.querySelector('#heroInput'));
await wait(20);
const ragSend = ragSent.filter(item => item.type === 'chat.send').pop();
check('the send carries the retrieval mode', ragSend?.rag === 'chat', JSON.stringify(ragSend));
check('the send names the workspace', ragSend?.workspace === 'manual', JSON.stringify(ragSend));

const ragRequest = ragSend ? ragSend.requestId : 'r1';
window.handleMessage({
  data: { type: 'chat.started', payload: { requestId: ragRequest, title: '部署', model: 'm', connectionName: 'c', text: '部署端口是多少？', mode: 'chat' } }
});
window.handleMessage({
  data: { type: 'chat.retrieval', payload: { requestId: ragRequest, state: 'found', count: 2, query: '部署端口', workspace: 'manual',
    sources: [
      { citationId: 'c1', title: '部署手册', chunkSource: 'custom-documents/a.json', score: 0.81,
        text: '默认端口是 3000。<img src=x onerror=alert(1)>' },
      { citationId: 'c2', title: '运行说明', chunkSource: 'custom-documents/b.json', score: 0.64, text: '改端口用 PORT 环境变量。' }
    ] } }
});
await wait(30);
check('the retrieval state is shown before the answer', document.querySelector('.ragstat')?.textContent.includes('2 段'));
check('two sources are listed', document.querySelectorAll('.srclist .srcitem').length === 2,
  String(document.querySelectorAll('.srclist .srcitem').length));
check('sources are numbered like the answer', document.querySelector('.srclist .srcitem .srcnum')?.textContent === '1');
check('scores are hidden outside developer mode', document.querySelector('.srclist .srcscore') === null);
check('excerpt markup is escaped', !document.querySelector('.srclist').innerHTML.includes('<img'),
  document.querySelector('.srclist').innerHTML);

document.querySelector('.srclist .srcitem').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('clicking a source opens its original text', !!document.querySelector('#citeScrim'));
check('the modal names the document', document.querySelector('#citeScrim')?.textContent.includes('部署手册'));
check('the modal never renders document markup', !document.querySelector('#citeScrim').innerHTML.includes('<img'));
document.querySelector('#citeScrim [data-cite-close]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('the source modal closes', document.querySelector('#citeScrim') === null);

window.applyDeveloperMode(true);
window.handleMessage({
  data: { type: 'chat.started', payload: { requestId: 'r2', title: '部署', model: 'm', connectionName: 'c', text: '部署端口是多少？', mode: 'chat' } }
});
window.handleMessage({
  data: { type: 'chat.retrieval', payload: { requestId: 'r2', state: 'found', count: 1, query: '部署端口', workspace: 'manual',
    sources: [{ citationId: 'c1', title: '部署手册', chunkSource: 'custom-documents/a.json', score: 0.81, text: '默认端口是 3000。' }] } }
});
await wait(30);
check('developer mode shows the relevance score', !!document.querySelector('.srclist .srcscore'));
window.applyDeveloperMode(false);

// 查询模式且没有来源：由宿主写拒答，模型不参与；界面必须说明原因与下一步。
window.handleMessage({
  data: { type: 'chat.started', payload: { requestId: 'r3', title: '部署', model: 'm', connectionName: 'c', text: '部署端口是多少？', mode: 'chat' } }
});
window.handleMessage({
  data: { type: 'chat.retrieval', payload: { requestId: 'r3', state: 'empty', count: 0, query: '部署端口', workspace: 'manual', sources: [], message: '没有找到达到相关度阈值的资料' } }
});
await wait(30);
// 前面几轮的气泡还留在 DOM 里：只看最新的一条，否则会读到上一轮的来源。
const lastRow = [...document.querySelectorAll('.message.assistant')].pop();
check('an empty retrieval says so plainly', [...document.querySelectorAll('.ragstat')].pop()?.textContent.includes('没有找到'));
check('an empty retrieval leaves no source cards', !lastRow?.querySelector('.srclist .srcitem'));


console.log('\n[14] documents tab: who owns the layout, and the engine-down state');

// 文档库页借用了 .kb-body 的 flex:1 / min-height:0，却也把它的 236px 双栏栅格一起继承了。
// 整个 tab 只有一个 .kb-split 子元素，落进第一列后左栏被 236-268 挤成 0 宽：任何窗口宽度下
// 文字都竖排、面板互相重叠（不是"窄屏才坏"）。jsdom 不做布局计算，所以这里守两条可判定的规则：
// 样式表必须把 #kbDocPane 的栅格改掉；引擎没起来时不许留下一个看起来能用的导入表单。
const css = fs.readFileSync(path.join(webDir, 'styles/panels.css'), 'utf8');
check('the documents pane stops inheriting the two-column grid',
  /#kbDocPane\{[^}]*display:flex/.test(css) && !/#kbDocPane\{[^}]*grid-template-columns:236px/.test(css));
check('split children may shrink (no zero-width column)',
  /\.kb-split>section,\s*\.kb-split>aside\{min-width:0\}/.test(css));
check('a narrow window stacks the split instead of squeezing it',
  /@media \(max-width: 1180px\)[\s\S]{0,400}?\.kb-split \{ grid-template-columns: minmax\(0, 1fr\); \}/.test(css));
check('a very narrow window stacks the search bar too',
  /@media \(max-width: 940px\)[\s\S]{0,400}?\.kb-docbar \{ grid-template-columns: minmax\(0, 1fr\); \}/.test(css));

window.handleMessage({
  data: { type: 'anything.state', payload: { ready: false, running: false, state: 'Unavailable',
    message: '找不到 Node.js。把 node.exe 放到 C://app//node.exe（或安装 Node.js LTS）后重试。' } }
});
document.querySelector('[data-kbtab="documents"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(30);
const docPane = () => document.querySelector('#kbDocPane');
check('engine down: the documents tab says why it is empty', /引擎/.test(docPane().textContent));
check('engine down: the real reason is shown, not a spinner', docPane().textContent.includes('node.exe'));
check('engine down: no dead import form', !docPane().querySelector('#kbPickFiles') && !docPane().querySelector('#kbDocSearch'));
check('engine down: retry and logs are still offered',
  !!docPane().querySelector('[data-kb-start]') && !!docPane().querySelector('[data-kb-logs]'));
check('engine down: queued jobs stay visible', !!docPane().querySelector('#kbJobList'));

window.handleMessage({ data: { type: 'anything.state', payload: { ready: true, running: false, state: 'Ready', message: '' } } });
await wait(20);
// 状态事件会整页重绘；点回文档库一次，无论它是否已经是当前页都无副作用。
document.querySelector('[data-kbtab="documents"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(30);
const split = docPane().querySelector('.kb-split');
check('engine ready: the tab is one split with a library and a side panel',
  split?.children.length === 2 && split.children[0].tagName === 'SECTION' && split.children[1].tagName === 'ASIDE');
check('engine ready: the import form is back', !!docPane().querySelector('#kbPickFiles'));
check('engine ready: the file picker is usable again', docPane().querySelector('#kbPickFiles').disabled === false);
check('engine ready: search, sort and folder filters are present',
  !!docPane().querySelector('#kbDocSearch') && !!docPane().querySelector('#kbDocSort') && !!docPane().querySelector('#kbDocFolder'));
check('engine ready: the pager is present', !!docPane().querySelector('#kbPrevPage') && !!docPane().querySelector('#kbNextPage'));


console.log('\n[15] the embedding block (Order 07)');

const embSent = [];
window.chrome.webview.postMessage = message => embSent.push(message);
window.renderGeneral();
check('the embedding section is rendered', general.textContent.includes('嵌入模型'));
check('an unknown state says it is reading, not a blank form',
  document.querySelector('#embedBox').textContent.includes('正在读取'));

window.handlePanelEvent('settings.embedding', {
  ok: true, providers: ['native', 'openai', 'ollama'], provider: 'ollama', model: 'nomic-embed-text',
  baseUrl: 'http://127.0.0.1:11434', batchSize: 16, topN: 4, similarityThreshold: 0.25,
  keyPresent: true, configPath: 'C:/data/knowledge/embedding/embedding.json', needsRestart: true
});
window.renderGeneral();
const field = sel => document.querySelector(sel)?.value;
// 读完状态才有表单：null 时是"正在读取"，此时断言字段存在只会得到一个假的否定。
check('provider, model, address, key and batch fields exist',
  ['#embedProvider', '#embedModel', '#embedBaseUrl', '#embedKey', '#embedBatch'].every(sel => !!document.querySelector(sel)));

check('the saved provider is selected', field('#embedProvider') === 'ollama');
check('the saved model is shown', field('#embedModel') === 'nomic-embed-text');
check('the saved address is shown', field('#embedBaseUrl') === 'http://127.0.0.1:11434');
check('the key is never pre-filled', field('#embedKey') === '');
check('a saved key is announced in the placeholder', document.querySelector('#embedKey').placeholder.includes('已保存'));
check('a saved key can be cleared', !!document.querySelector('[data-action="embeddingClearKey"]'));
check('a change that needs a restart says so', document.querySelector('#embedBox').textContent.includes('重启知识引擎'));

document.querySelector('[data-action="embeddingSave"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
const savedEnvelope = embSent.filter(m => m.type === 'settings.embedding').pop();
// post() 把 payload 平铺在消息上（不是 payload 字段），与 [13] 的 send 一致。
check('saving posts the provider', savedEnvelope?.provider === 'ollama', JSON.stringify(savedEnvelope));
check('saving posts the address', savedEnvelope?.baseUrl === 'http://127.0.0.1:11434');
check('saving never posts the pre-filled key', savedEnvelope?.key === '');
check('saving posts the batch size as a number', savedEnvelope?.batchSize === 16);

document.querySelector('[data-action="embeddingTest"]')?.dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
check('testing asks the host to probe', !!embSent.filter(m => m.type === 'settings.embedding.test').pop());

window.handlePanelEvent('settings.embedding.diagnostic', {
  ok: true, provider: 'ollama', model: 'nomic-embed-text', modelPresent: true,
  cacheBytes: 0, keyPresent: false, reachable: true, latencyMs: 12, error: null
});
window.renderGeneral();
check('the result names reachability and latency', /可达 是/.test(document.querySelector('#embedBox').textContent)
  && document.querySelector('#embedBox').textContent.includes('12 ms'));
check('a missing key is stated plainly', document.querySelector('#embedBox').textContent.includes('密钥未保存'));

document.querySelector('[data-action="embeddingRestart"]')?.dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
check('restarting the engine is a host command, not a page reload',
  !!embSent.filter(m => m.type === 'anything.restart').pop());


console.log('\n[16] rebuild index: the plan comes before the vectors move');

// 重建会先删旧向量再嵌：中途失败的工作空间会短暂"有文档、没向量"。所以页面必须
// 先给计划（为什么建、动几篇）、用户点过才发请求，且计划里"无需重建"也要能强制重来。
window.eval("state.kbSelected = 'demo-ws'");
window.handleMessage({ data: { type: 'anything.state', payload: { ready: true, running: false, state: 'Ready', message: '' } } });
if (window.eval('state.kbDocTab') !== 'documents') {
  document.querySelector('[data-kbtab="documents"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
  await wait(30);
}
const rebuilt = [];
window.chrome.webview.postMessage = message => rebuilt.push(message);

const rebuildBtn = () => document.querySelector('#kbRebuildIndex');
check('the documents toolbar offers a rebuild entry', !!rebuildBtn() && rebuildBtn().disabled === false);
check('nothing is shown before the user asks', document.querySelector('#kbRebuildState').hidden === true);

rebuildBtn().dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const planAsk = rebuilt.filter(m => m.type === 'anything.embedding.plan').pop();
check('asking for a plan posts the workspace slug', planAsk?.slug === 'demo-ws', JSON.stringify(planAsk));
check('the card says it is still computing', /正在比较/.test(document.querySelector('#kbRebuildState').textContent));
check('no vectors are touched before the plan arrives',
  !rebuilt.some(m => m.type === 'anything.embedding.rebuild'));

window.handlePanelEvent('anything.embedding', {
  ok: true, slug: 'demo-ws', state: 'plan', vectorCount: 120, documents: 12,
  provider: 'native', model: 'Xenova/all-MiniLM-L6-v2', reason: 'ModelChanged',
  mode: 'Full', explanation: '嵌入模型已更换，历史向量与新模型不在同一空间，需要重建全部 12 篇文档的向量。',
  estimatedBatches: 1, recorded: { provider: 'native', model: 'old-model', vectorCount: 118, updatedAt: '2026-12-01 10:00:00' }
});
await wait(20);
const card = () => document.querySelector('#kbRebuildState').textContent;
check('the card names the mode', card().includes('整库重建'));
check('the card explains why in words the user can act on', card().includes('不在同一空间'));
check('a full rebuild says how many documents it will touch', card().includes('12 篇'));
check('the previous baseline is visible, so "why rebuild" is checkable', card().includes('118'));

document.querySelector('[data-kbrebuild="run"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
const runAsk = rebuilt.filter(m => m.type === 'anything.embedding.rebuild').pop();
check('running posts the rebuild for the selected workspace', runAsk?.slug === 'demo-ws');
check('running does not silently force a rebuild', runAsk?.force === false);
check('during the rebuild the card says not to stop the engine', /不要关闭/.test(card()));

window.handlePanelEvent('anything.embedding.progress', { slug: 'demo-ws', message: '重新嵌入（12 篇）' });
await wait(20);
check('progress replaces the previous step instead of stacking up', /重新嵌入/.test(card()) && !/清理 .* 缓存/.test(card()));

window.handlePanelEvent('anything.embedding', {
  ok: true, slug: 'demo-ws', state: 'done', before: 120, after: 137, documents: 12,
  mode: 'Full', reason: 'ModelChanged', message: '重建完成：向量 120 → 137。'
});
await wait(20);
check('the result reports both numbers', /120 → 137/.test(card()));
check('a gain is spelled out instead of left as arithmetic', /\+17/.test(card()));
check('the result offers a re-check, not another blind rebuild',
  !!document.querySelector('[data-kbrebuild="plan"]') && !document.querySelector('[data-kbrebuild="run"]'));

window.handlePanelEvent('anything.embedding', {
  ok: true, slug: 'demo-ws', state: 'plan', vectorCount: 137, documents: 12,
  provider: 'native', model: 'Xenova/all-MiniLM-L6-v2', reason: '',
  mode: 'None', explanation: '索引与当前嵌入配置一致，无需重建。', estimatedBatches: 0, recorded: null
});
await wait(20);
check('a consistent index says so plainly', card().includes('无需重建') && card().includes('一致'));
check('"no rebuild needed" still offers a deliberate full rebuild', !!document.querySelector('[data-kbrebuild="force"]'));
document.querySelector('[data-kbrebuild="force"]').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('forcing posts force=true', rebuilt.filter(m => m.type === 'anything.embedding.rebuild').pop()?.force === true);

window.handlePanelEvent('anything.embedding', {
  ok: false, slug: 'demo-ws', state: 'error', error: '无法读取索引状态：连接被拒绝'
});
await wait(20);
check('a failed plan shows the reason and a retry', /连接被拒绝/.test(card()) && !!document.querySelector('[data-kbrebuild="plan"]'));

window.eval("state.kbSelected = ''");

console.log('\n[17] 发送失败必须留下痕迹，取消必须有回音');
// 一次真实事故：选中的云端模型没有可用密钥，宿主在 chat.started 之前就失败。
// 页面当时只弹了一个 2 秒就消失的 toast，用户看到的是「点了发送，什么都没发生」。
const chatOutbox = [];
window.chrome.webview.postMessage = message => chatOutbox.push(message);
window.eval("showEmpty(); requestId = ''; queuedSendText = '';");
const composerInput = () => document.querySelector('#heroInput');
const submitText = async (text) => {
  composerInput().value = text;
  composerInput().dispatchEvent(new window.Event('input', { bubbles: true }));
  document.querySelector('#heroComposer').requestSubmit();
  await wait(30);
  return chatOutbox.filter(m => m.type === 'chat.send').pop();
};

const firstSend = await submitText('这条会失败');
check('sending posts chat.send', !!firstSend && firstSend.text === '这条会失败', JSON.stringify(firstSend || {}));

window.handleMessage({ data: { type: 'chat.error', payload: { requestId: firstSend.requestId, message: '请先在设置中填写 极客智坊 的 API 密钥。' } } });
await wait(30);
const failureRows = document.querySelectorAll('#messages .message');
check('a failure before chat.started still leaves a message', failureRows.length === 1, String(failureRows.length));
const failureText = failureRows[0] ? failureRows[0].textContent : '';
check('the bubble names the reason, not just "请求失败"', /没有发出去/.test(failureText) && /API 密钥/.test(failureText), failureText.slice(0, 120));
check('the failure is actionable: a settings entry exists', !!document.querySelector('#messages .act-fix'));
check('the composer moves out of the hero so the conversation is visible',
  window.eval('app.dataset.state') === 'chat' && !!document.querySelector('#dockSlot #heroComposer'));
document.querySelector('#messages .act-fix').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(30);
check('the fix action really opens settings', !document.querySelector('#settingsScrim').hidden);
document.querySelector('#closeSettings').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(10);

// 繁忙时的发送行为：先测「打断并发送」——取消必须带请求号，并且在确认后补发。
window.eval("savePrefs({ busySend: 'interrupt' })");
// 取消没有回音时，页面那个 requestId 清不掉，之后每次「发送」都只是再取消一次。
window.eval("showEmpty(); requestId = 'req-stuck'; queuedSendText = '';");
chatOutbox.length = 0;
composerInput().value = '排队的第二条';
composerInput().dispatchEvent(new window.Event('input', { bubbles: true }));
document.querySelector('#heroComposer').requestSubmit();
await wait(30);
const cancelPost = chatOutbox.filter(m => m.type === 'chat.cancel').pop();
check('sending while busy asks the host to cancel', !!cancelPost, JSON.stringify(chatOutbox.map(m => m.type)));
check('the cancel carries the request id it is cancelling', cancelPost?.requestId === 'req-stuck', JSON.stringify(cancelPost || {}));
check('nothing is posted as a normal send while the old stream may still be live',
  !chatOutbox.some(m => m.type === 'chat.send'));

window.handleMessage({ data: { type: 'chat.cancelled', payload: { requestId: 'req-stuck' } } });
await wait(120);
const replayed = chatOutbox.filter(m => m.type === 'chat.send').pop();
check('the queued message is sent once the cancel is confirmed', !!replayed && replayed.text === '排队的第二条', JSON.stringify(chatOutbox.map(m => m.type)));
window.eval("requestId = ''; queuedSendText = '';");

// 默认的「排队发送」：不打断，等这一轮自然结束再发，输入不会丢。
window.eval("savePrefs({ busySend: 'queue' }); requestId = 'req-running'; queuedSendText = '';");
chatOutbox.length = 0;
composerInput().value = '排队的那条';
composerInput().dispatchEvent(new window.Event('input', { bubbles: true }));
document.querySelector('#heroComposer').requestSubmit();
await wait(30);
check('queue mode does not cancel the running answer',
  !chatOutbox.some(m => m.type === 'chat.cancel'), JSON.stringify(chatOutbox.map(m => m.type)));
check('queue mode keeps the text until the turn ends', window.eval('queuedSendText') === '排队的那条');
// 队列不能只在内存里：用户得看见「哪一条在等」，否则它和丢掉没有区别。
check('the queued message is visible above the composer',
  document.querySelector('#queueBar').hidden === false &&
  /排队的那条/.test(document.querySelector('#queueText').textContent),
  document.querySelector('#queueText').textContent);
window.handleMessage({ data: { type: 'chat.done', payload: { requestId: 'req-running', rounds: 1, toolCalls: 0, okCalls: 0, chars: 3 } } });
await wait(140);
check('queue mode sends the held message when the turn ends',
  chatOutbox.filter(m => m.type === 'chat.send').some(m => m.text === '排队的那条'),
  JSON.stringify(chatOutbox.map(m => m.type + ':' + (m.text || ''))));
window.eval("requestId = ''; queuedSendText = ''; savePrefs({ busySend: 'interrupt' });");

// 排队那一行上的三个动作必须真的作用在那条消息上，而不只是三颗装饰按钮。
window.eval("requestId = 'req-q1'; queuedSendText = '编辑我'; renderQueueBar();");
await wait(10);
document.querySelector('#queueEdit').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(10);
check('editing a queued message puts it back in the input',
  window.eval('queuedSendText') === '' && composerInput().value === '编辑我',
  `text=${window.eval('queuedSendText')} input=${composerInput().value}`);
check('the queue row disappears once it is taken back', document.querySelector('#queueBar').hidden === true);

window.eval("requestId = 'req-q2'; queuedSendText = '撤掉我'; renderQueueBar();");
await wait(10);
document.querySelector('#queueDrop').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(10);
check('dropping a queued message really cancels it',
  window.eval('queuedSendText') === '' && document.querySelector('#queueBar').hidden === true);

window.eval("requestId = 'req-q3'; queuedSendText = '立刻发'; renderQueueBar();");
chatOutbox.length = 0;
document.querySelector('#queueNow').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('「立即发送」stops the running answer first',
  chatOutbox.some(m => m.type === 'chat.cancel' && m.requestId === 'req-q3') &&
  !chatOutbox.some(m => m.type === 'chat.send'),
  JSON.stringify(chatOutbox.map(m => m.type)));
window.eval("requestId = ''; queuedSendText = ''; renderQueueBar();");

// 停止键从浮动卡搬到了输入框右下角：卡没了，停止不能跟着没。
window.eval("setSendBusy(true)");
await wait(10);
check('the send button becomes a stop while generating',
  document.querySelector('#heroComposer .send').classList.contains('stop') &&
  document.querySelector('#heroComposer .send').getAttribute('aria-label') === '停止生成');
window.eval("requestId = 'req-stop'; setSendBusy(true)");
chatOutbox.length = 0;
document.querySelector('#heroComposer .send').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('clicking the stop button cancels instead of sending',
  chatOutbox.some(m => m.type === 'chat.cancel' && m.requestId === 'req-stop') &&
  !chatOutbox.some(m => m.type === 'chat.send'),
  JSON.stringify(chatOutbox.map(m => m.type)));
window.eval("requestId = ''; setSendBusy(false)");
check('the button goes back to sending when the turn ends',
  !document.querySelector('#heroComposer .send').classList.contains('stop') &&
  document.querySelector('#heroComposer .send').getAttribute('aria-label') === '发送');

// 代码工作区的安装进度曾经借走整条状态栏，卡在 0% 时聊天状态永远看不见。
document.querySelector('#connectionStatus').textContent = '空闲';
window.handleWorkEvent('ide.state', { installing: true, progress: 0 });
await wait(20);
check('the IDE install no longer hijacks the chat status line',
  document.querySelector('#connectionStatus').textContent === '空闲',
  document.querySelector('#connectionStatus').textContent);
check('the install progress has its own slot', /0%/.test(document.querySelector('#ideStatus').textContent),
  document.querySelector('#ideStatus').textContent);
window.handleWorkEvent('ide.state', { installing: false, running: false });
await wait(20);
check('when the IDE is idle its slot is empty again', document.querySelector('#ideStatus').hidden === true);

// 新建对话不能继承上一条的请求号：继承下来，下一次「发送」只会被当成一次取消。
window.eval("requestId = 'req-old'; showEmpty();");
chatOutbox.length = 0;
composerInput().value = '新对话第一条';
composerInput().dispatchEvent(new window.Event('input', { bubbles: true }));
document.querySelector('#heroComposer').requestSubmit();
await wait(30);
check('a new conversation sends instead of silently cancelling itself',
  chatOutbox.filter(m => m.type === 'chat.send').length === 1 && !chatOutbox.some(m => m.type === 'chat.cancel'),
  JSON.stringify(chatOutbox.map(m => m.type)));
window.eval("requestId = ''; queuedSendText = '';");

// 空对话里「上下文」只是一个没有数字的空标签，读起来像坏掉的控件。
window.eval('showEmpty()');
await wait(10);
check('an empty conversation does not show a blank context chip', document.querySelector('#contextChip').hidden === true);


console.log('\n[18] 通用设置真的改变界面，轨迹页读的是宿主落盘的记录');
// 设置页那些开关必须连着行为：只画一个下拉框、不改变任何东西，是最难被发现的假实现。
// 开发者模式是总闸：关着的时候，代理、数据位置、诊断与所有数字都不该出现在页面上。
window.eval("showEmpty(); setPage('chat'); applyDeveloperMode(false); openSettings('general')");
await wait(30);
const generalOff = document.querySelector('#paneGeneral').textContent;
check('developer mode off hides the performance switch', !generalOff.includes('性能与用量'), generalOff.slice(0, 120));
check('developer mode off hides the experimental proxy block', !generalOff.includes('打开实验性代理设置'));
check('developer mode off hides the data paths', !generalOff.includes('根目录'));
check('developer mode off hides the diagnostics panel', !document.querySelector('#diagBox'));
check('developer mode off forces the status bar to its quiet form', window.eval("document.body.dataset.perf") === 'hide');
check('the summary line under the conversation is hidden without developer mode',
  document.querySelector('#summary').hidden === true);

window.eval("applyDeveloperMode(true)");
await wait(30);
const generalNow = document.querySelector('#paneGeneral');
const generalText = generalNow.textContent;
for (const label of ['主题', '字号', '工作步骤展示', '工作步骤收起时机', '收起后显示的回复', '繁忙时的发送行为', '性能与用量']) {
  check(`general settings offers ${label}`, generalText.includes(label), generalText.slice(0, 120));
}
check('the version row says which build this is', /当前版本/.test(generalText));
check('developer mode on really re-renders the switch it just flipped', /当前：开启/.test(generalText));
check('developer mode on reveals the experimental proxy block', generalText.includes('打开实验性代理设置'));
check('developer mode on reveals the data paths', generalText.includes('根目录'));
check('developer mode on reveals the diagnostics panel', !!document.querySelector('#diagBox'));
check('developer mode on lets the status bar show numbers again', window.eval("document.body.dataset.perf") !== 'hide');

// 字号：滑块必须真的改变会话正文，而不只是写一个数字。
window.eval("savePrefs({ fontSize: 17 })");
await wait(10);
const bodyFont = window.getComputedStyle(document.querySelector('#messages')).fontSize;
check('font size preference reaches the stylesheet',
  window.eval("document.documentElement.style.getPropertyValue('--msg-font')") === '17px', bodyFont);

// 主题：跟随系统时由 matchMedia 决定；显式选择必须盖过系统。
window.eval("savePrefs({ theme: 'light' })");
await wait(10);
check('light theme is applied to the document', document.documentElement.dataset.theme === 'light');
window.eval("savePrefs({ theme: 'dark' })");
await wait(10);
check('dark theme is applied to the document', document.documentElement.dataset.theme === 'dark');
window.eval("savePrefs({ theme: 'auto' })");
await wait(10);
check('follow-system resolves to a concrete theme',
  ['light', 'dark'].includes(document.documentElement.dataset.theme) &&
  document.documentElement.dataset.themeMode === 'auto');

// 工具步骤的详细程度是轨迹页的真开关。
window.eval("savePrefs({ stepDetail: 'hidden', theme: 'dark' }); closeSettings(); setPage('trail')");
await wait(30);
const trailSent = [];
window.chrome.webview.postMessage = message => trailSent.push(message);
window.handleMessage({ data: { type: 'trajectory.state', payload: {
  conversationId: 'c1', title: '轨迹测试', updatedAt: '2026-12-06 17:30:00',
  turns: [
    { requestId: 'r1', at: '17:30:01', mode: 'agent', durationMs: 2400, rounds: 2, toolCalls: 1,
      inputTokens: 1200, outputTokens: 300,
      steps: [
        { kind: 'system', label: '系统提示词', text: '你是助手，先搜索再回答。' },
        { kind: 'user', label: '用户', text: '这些技能有用吗' },
        { kind: 'context', label: '知识库 · 手册', text: '片段正文' },
        { kind: 'assistant', label: '助手', text: '先说计划：我会列目录', final: false, ttftMs: 1200, deltaCount: 12 },
        { kind: 'tool', name: 'list_dir', label: 'list_dir', args: '{"path":"."}', ok: true, text: 'a.md\nb.md', ms: 40 },
        { kind: 'assistant', label: '助手', text: '结论：这些技能有用。', final: true, ttftMs: 820, deltaCount: 37 }
      ] }
  ],
  stats: { rounds: 1, toolCalls: 1, inputTokens: 1200, outputTokens: 300, durationMs: 2400 }
} } });
await wait(30);
const trailList = document.querySelector('#trailList');
check('the trajectory page renders the stored turn', /第 1 轮/.test(trailList.textContent), trailList.textContent.slice(0, 80));
check('the trajectory page shows the user step', /这些技能有用吗/.test(trailList.textContent));
check('the trajectory page shows the context step', /知识库 · 手册/.test(trailList.textContent));
check('hidden step detail removes tool rows', !document.querySelector('#trailList .tsrow.k-tool'));
check('the stats strip counts turns and calls',
  /1 轮/.test(document.querySelector('#trailStats').textContent) &&
  /1 次调用/.test(document.querySelector('#trailStats').textContent),
  document.querySelector('#trailStats').textContent);

window.eval("savePrefs({ stepDetail: 'detailed', collapsedReply: 'final' })");
await wait(10);
check('detailed step detail brings tool rows back', !!document.querySelector('#trailList .tsrow.k-tool'));
// 首字与增量来自宿主落盘的计时流；页面不显示它们，等于移植过来的那层没有出口。
const trailNow = document.querySelector('#trailList');
check('the trajectory page shows the first-token delay',
  /首字 820 ms/.test(trailNow.textContent), trailNow.innerHTML.slice(0, 200));
check('the trajectory page shows how many deltas arrived',
  /37 增量/.test(trailNow.textContent), trailNow.innerHTML.slice(0, 240));
check('collapsed reply keeps only the final assistant text',
  /结论：这些技能有用/.test(trailList.textContent) && !/先说计划/.test(trailList.textContent),
  trailList.textContent.slice(0, 120));

window.eval("savePrefs({ collapsedReply: 'all', collapseSteps: 'answer' })");
await wait(10);
check('collapsed steps close the finished turn', document.querySelector('#trailList details.tturn')?.open === false);

// 搜索会过滤到命中的轮次，并说明过滤了多少。
const filterInput = document.querySelector('#trailFilter');
filterInput.value = 'list_dir';
filterInput.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(20);
check('the trajectory search keeps matching turns', /list_dir/.test(trailList.textContent));
filterInput.value = '完全不存在的词';
filterInput.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(20);
check('a search with no hit says so', /没有匹配的步骤/.test(trailList.textContent), trailList.textContent.slice(0, 80));
filterInput.value = '';
filterInput.dispatchEvent(new window.Event('input', { bubbles: true }));
await wait(20);

// 清空不是"清掉页面"，而是删掉宿主那一份。
window.eval("window.confirm = () => true");
document.querySelector('#trailClear').dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('clearing the trajectory asks the host to delete it',
  trailSent.some(message => message && message.type === 'trajectory.clear'),
  JSON.stringify(trailSent.map(m => m.type)));

// 进入轨迹页要先向宿主要一次，否则换一份对话就还在看上一份。
trailSent.length = 0;
window.eval("setPage('chat'); setPage('trail')");
await wait(20);
check('opening the trajectory page asks the host for the saved trace',
  trailSent.some(message => message && message.type === 'trajectory.get'),
  JSON.stringify(trailSent.map(m => m.type)));

// 四个开关改变的是视图，不是数据：它们必须真的改变页面，而不是画在那里好看。
const trSwitches = [...document.querySelectorAll('#trailSwitches button')];
check('the trajectory offers four view switches', trSwitches.length === 4,
  trSwitches.map(b => b.textContent).join('/'));
check('time, rounds and steps start on',
  trSwitches.slice(0, 3).every(b => b.classList.contains('on')),
  trSwitches.map(b => b.className).join('|'));
check('the timeline draws one lane per kind of time',
  document.querySelectorAll('#trailTime .tl-lane').length === 3);
check('the timeline puts every step on a lane',
  document.querySelectorAll('#trailTime .tl-blk').length === 6,
  String(document.querySelectorAll('#trailTime .tl-blk').length));

trSwitches[2].click();
await wait(20);
check('turning steps off leaves only the conversation',
  !document.querySelector('#trailList .tsrow.k-tool') && !!document.querySelector('#trailList .tsrow.k-user'));
trSwitches[2].click();
await wait(20);
trSwitches[1].click();
await wait(20);
check('turning rounds off flattens the turns',
  !/第 1 轮/.test(document.querySelector('#trailList').textContent));
trSwitches[1].click();
await wait(20);
trSwitches[0].click();
await wait(20);
check('turning time off hides the timeline', document.querySelector('#trailTime').hidden === true);
trSwitches[0].click();
await wait(20);
check('turning time back on redraws every block',
  document.querySelector('#trailTime').hidden === false
  && document.querySelectorAll('#trailTime .tl-blk').length === 6);

window.eval("setPage('chat'); savePrefs({ stepDetail: 'detailed', collapsedReply: 'all', collapseSteps: 'answer', busySend: 'queue', fontSize: 14, theme: 'auto' })");

console.log('\n[19] 任务引擎：能选，且说清楚为什么有时候选不了');
// 一个假开关比没有开关更糟：这一行必须说明它只影响 Agent/搜索、dsh 不可用时按钮是禁用的、
// 以及禁用时把缺什么写在旁边。
sent.length = 0;
window.chrome.webview.postMessage = message => sent.push(message);
window.eval("state.dsh = { available: false, reason: '没有找到 dsh 运行时：C:/x/data/dsh', root: 'C:/x/data/dsh' }; state.chatEngine = 'native'; openSettings('general')");
await wait(30);
const generalPane = document.querySelector('#paneGeneral');
const engineText = generalPane.textContent;
check('general settings offers the engine section', engineText.includes('任务引擎'), engineText.slice(0, 80));
check('both engines are named', engineText.includes('原生流式') && engineText.includes('DeepSeek Harness'));
const dshButton = [...generalPane.querySelectorAll('[data-action="chatEngine"]')].find(b => b.dataset.engine === 'dsh');
check('choosing deepseek harness is disabled while it is missing', dshButton?.disabled === true);
check('a missing runtime states the path it looked in',
  /没有找到 dsh 运行时/.test(engineText) && engineText.includes('C:/x/data/dsh'), engineText.slice(0, 200));
check('the section says plain chat is unaffected', /普通对话不受这里影响/.test(engineText), engineText.slice(0, 200));

window.eval("state.dsh = { available: true, reason: '', root: 'C:/x/data/dsh', node: 'v24.23.0', patch: 'C:/x/data/dsh/routes.patch.yml' }; renderGeneral()");
await wait(20);
const readyPane = document.querySelector('#paneGeneral');
const readyButton = [...readyPane.querySelectorAll('[data-action="chatEngine"]')].find(b => b.dataset.engine === 'dsh');
check('an installed runtime can be chosen', readyButton?.disabled === false);
check('the installed runtime shows where it lives and which node it uses',
  /v24\.23\.0/.test(readyPane.textContent) && /routes\.patch\.yml/.test(readyPane.textContent),
  readyPane.textContent.slice(0, 200));

sent.length = 0;
readyButton.dispatchEvent(new window.MouseEvent('click', { bubbles: true }));
await wait(20);
check('choosing it asks the host to switch engines',
  sent.some(message => message?.type === 'settings.chatEngine' && message.engine === 'dsh'),
  JSON.stringify(sent.map(m => m?.type)));

// 宿主改回原生之后，按钮的选中态要跟着回来，而不是停在用户点过的那个位置。
window.handleMessage({ data: { type: 'settings.state', payload: { chatEngine: 'native', dsh: { available: true, reason: '', root: 'C:/x/data/dsh' }, providers: [], catalog: {}, approvedTools: [] } } });
await wait(30);
const afterSwitch = [...document.querySelectorAll('#paneGeneral [data-action="chatEngine"]')].find(b => b.dataset.engine === 'native');
check('the selected engine follows the host, not the click', afterSwitch?.classList.contains('on') === true);

console.log('\n[20] 聊天记录来自事件日志，而不是第二份手写轮次表');
// 这一节断言的是"换掉聊天底层"之后用户能看见的结果：气泡、工具调用、首字延迟都从
// chat.transcript（宿主由 session.v4.jsonl 推导）来，和轨迹页读同一串事件。
window.eval("showEmpty(); setPage('chat'); requestId = '';");
await wait(20);
window.handleMessage({ data: { type: 'chat.transcript', payload: {
  conversationId: 'c1', source: 'log', reason: 'open',
  entries: [
    { seq: 1, role: 'user', text: '这些技能有用吗', at: '17:30:01' },
    { seq: 2, role: 'assistant', text: '先说计划：我会列目录', at: '17:30:03', ttftMs: 900, deltaCount: 5 },
    { seq: 3, role: 'tool', toolName: 'list_dir', ok: true, text: 'a.md' },
    { seq: 4, role: 'assistant', text: '结论：这些技能有用。', at: '17:30:05', ttftMs: 700, deltaCount: 21 }
  ] } } });
await wait(40);
const thread = document.querySelector('#messages');
check('the chat thread is rebuilt from the log',
  thread.querySelectorAll('.message.user').length === 1
  && thread.querySelectorAll('.message.assistant').length === 2,
  `${thread.querySelectorAll('.message.user').length}/${thread.querySelectorAll('.message.assistant').length}`);
check('the user question survives the rebuild', /这些技能有用吗/.test(thread.textContent));
check('the final answer is the logged answer', /结论：这些技能有用/.test(thread.textContent));
check('tool calls are visible in the chat, not only in the trajectory',
  !!thread.querySelector('.toolchip') && /list_dir/.test(thread.textContent));
check('first-token delay is shown on the answer bubble',
  /首字 700 ms/.test(thread.textContent), thread.textContent.slice(-120));

// 生成中收到记录不能重画：那条正在流的气泡还没提交，抹掉就是"打字打到一半消失"。
const beforeBusy = thread.innerHTML;
window.eval("requestId = 'busy-1'");
window.handleMessage({ data: { type: 'chat.transcript', payload: {
  conversationId: 'c1', source: 'log',
  entries: [{ seq: 9, role: 'user', text: '这一条不该覆盖正在生成的气泡' }] } } });
await wait(20);
check('a transcript arriving mid-stream does not wipe the bubble',
  thread.innerHTML === beforeBusy);
window.eval("requestId = ''");
// reason=turn 的推送只更新缓存：那条刚流完的气泡带着引用与操作，重画会丢掉它们。
const beforeTurn = thread.innerHTML;
window.handleMessage({ data: { type: 'chat.transcript', payload: {
  conversationId: 'c1', source: 'log', reason: 'turn',
  entries: [{ seq: 11, role: 'user', text: '回合结束不该重画' }] } } });
await wait(20);
check('a turn-end transcript updates the cache without repainting',
  thread.innerHTML === beforeTurn && window.eval("state.transcript.length") === 1);
window.eval("showEmpty();");

console.log('\n[21] 输入框下面那行数字来自真实事件');
// 轮/步来自落盘的会话日志，速率与缓存命中来自 chat.usage，上下文是同一套估算。
// 这一行常驻，不是开发者模式的仪表盘：它回答的是"这次对话花了多少"。
window.eval("showEmpty(); setPage('chat'); requestId = '';");
await wait(20);
window.handleMessage({ data: { type: 'chat.transcript', payload: {
  conversationId: 'c1', source: 'log', reason: 'open',
  entries: [
    { seq: 1, role: 'user', text: '走一趟' },
    { seq: 2, role: 'assistant', text: '好', ttftMs: 600, deltaCount: 3 }
  ] } } });
await wait(30);
window.handleMessage({ data: { type: 'trajectory.state', payload: {
  conversationId: 'c1', title: 'x',
  turns: [{ requestId: 'r1', durationMs: 2000,
    steps: [{ kind: 'user', text: '走一趟' }, { kind: 'assistant', text: '好' }] }],
  stats: { rounds: 1, steps: 2, toolCalls: 0, inputTokens: 1200, outputTokens: 300, durationMs: 2000 }
} } });
await wait(20);
window.handleMessage({ data: { type: 'chat.usage', payload: {
  requestId: '', inputTokens: 1200, outputTokens: 300, cachedTokens: 216, tokensPerSecond: 55.4,
  totals: { inputTokens: 1200, outputTokens: 300, cachedTokens: 216, costUsd: 0, requests: 1 }
} } });
await wait(20);
const runStats = document.querySelector('#runStats');
check('the composer shows a run statistics line', runStats.hidden === false);
check('the run statistics count turns and steps', /1 轮 2 步/.test(runStats.textContent), runStats.textContent);
check('the run statistics report the measured rate', /55 tok\/s/.test(runStats.textContent), runStats.textContent);
check('the run statistics report tokens and cache hits', /缓存命中 18%/.test(runStats.textContent), runStats.textContent);
check('the context share sits in the same line', /◔/.test(runStats.textContent), runStats.textContent);
// 空字形也是「有 ◔」，所以这里要求后面跟着一个数字：出过「变量没定义、静默留空」的错。
check('the context share carries a number, not just a glyph',
  /◔\s*~?\d/.test(document.querySelector('#contextChip').textContent),
  document.querySelector('#contextChip').textContent);
window.eval("showEmpty()");
await wait(10);
check('an empty conversation hides the whole line', document.querySelector('#runStats').hidden === true);

console.log(failures === 0 ? '\nALL PASS' : `\n${failures} FAILED`);
dom.window.close();
process.exit(failures === 0 ? 0 : 1);
