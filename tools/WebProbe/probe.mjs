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
mount(trailHost, window.trailCard({ kind: 'tool', title: 'read_file', ok: true, args: 'path = a.md', body: 'ok', at: '12:00' }));
check('trail card keeps <article>', !!trailHost.querySelector('article.titem'), trailHost.innerHTML.slice(0, 120));
check('trail card keeps details', !!trailHost.querySelector('details'));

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
check('core build hides the network panel', document.querySelector('#netPanel').hidden === true);
check('core build hides the proxy nav item', document.querySelector('[data-nav="proxy"]').hidden === true);
check('status label says the component is missing', document.querySelector('#netState').textContent.includes('未安装'));
window.openSettings('proxy');
check('proxy page cannot be opened in a core build', document.querySelector('#settingsScrim').hidden === true);
window.switchPage('proxy');
check('switchPage refuses the proxy pane', document.querySelector('#paneProxy').classList.contains('hidden'));

window.handleMessage({
  data: { type: 'proxy.state', payload: { available: true, config: {}, status: { installed: false, running: false } } }
});
check('full build restores the network panel', document.querySelector('#netPanel').hidden === false);
check('full build restores the proxy nav item', document.querySelector('[data-nav="proxy"]').hidden === false);

console.log(failures === 0 ? '\nALL PASS' : `\n${failures} FAILED`);
dom.window.close();
process.exit(failures === 0 ? 0 : 1);
