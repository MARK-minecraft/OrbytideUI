// 把真实的界面渲染成一张可以看的图。
//
// 为什么不用抓屏：WebView2 走 GPU 合成，在后台或远程会话里抓到的是黑块，
// 而预览接口在窗口被遮挡时直接抛 0x8007139F。构建一个"页面已经渲染完"的静态快照
// （CSS 内联、脚本移除）再交给 Edge 无头模式截图，拿到的是同一份 HTML/CSS/JS 的输出。
//
// 数据来自用户自己的会话文件（trace.json / chat.json），不是编的：
//   node shot.mjs <session-folder> <out-dir>
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { JSDOM } from 'jsdom';

const here = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(here, '../../prototype/web');
const target = path.join(webRoot, 'index.html');
const sessionDir = process.argv[2];
const outDir = process.argv[3] || path.resolve(here, 'shots');

if (!sessionDir) {
  console.error('usage: node shot.mjs <session-folder> <out-dir>');
  process.exit(2);
}

const external = [];
let html = fs.readFileSync(target, 'utf8');
html = html.replace(/<script src="([^"]+)"><\/script>/g, (_tag, src) => {
  external.push(src);
  return `<script>\n${fs.readFileSync(path.join(webRoot, src), 'utf8')}\n</script>`;
});
// 外链样式改内联：快照会被搬到另一个目录打开，相对路径必须消失。
html = html.replace(/<link rel="stylesheet" href="([^"]+)">/g, (_tag, href) =>
  `<style>\n${fs.readFileSync(path.join(webRoot, href), 'utf8')}\n</style>`);

const dom = new JSDOM(html, {
  runScripts: 'dangerously',
  pretendToBeVisual: true,
  url: 'https://orbytide.local/index.html',
  beforeParse(window) {
    window.chrome = { webview: { postMessage() {}, addEventListener() {} } };
    window.requestAnimationFrame = cb => window.setTimeout(() => cb(Date.now()), 0);
    window.matchMedia = () => ({ matches: false, addEventListener() {}, removeEventListener() {}, addListener() {}, removeListener() {} });
  }
});

const { window } = dom;
const document = window.document;
const wait = ms => new Promise(resolve => window.setTimeout(resolve, ms));
await new Promise(resolve => { window.addEventListener('load', resolve); window.setTimeout(resolve, 800); });
await wait(120);

// 磁盘上的会话文件是 PascalCase（C# 记录），页面读的推送是 camelCase。
const camel = value => Array.isArray(value)
  ? value.map(camel)
  : value && typeof value === 'object'
    ? Object.fromEntries(Object.entries(value).map(([key, item]) => [key[0].toLowerCase() + key.slice(1), camel(item)]))
    : value;
const trace = camel(JSON.parse(fs.readFileSync(path.join(sessionDir, 'trace.json'), 'utf8')));
const chat = camel(JSON.parse(fs.readFileSync(path.join(sessionDir, 'chat.json'), 'utf8')));
const turns = trace.turns || [];
const stats = {
  rounds: turns.length,
  steps: turns.reduce((sum, turn) => sum + (turn.steps || []).length, 0),
  toolCalls: turns.reduce((sum, turn) => sum + (Number(turn.toolCalls) || 0), 0),
  inputTokens: turns.reduce((sum, turn) => sum + (Number(turn.inputTokens) || 0), 0),
  outputTokens: turns.reduce((sum, turn) => sum + (Number(turn.outputTokens) || 0), 0),
  durationMs: turns.reduce((sum, turn) => sum + (Number(turn.durationMs) || 0), 0)
};

const out = [];
function save(name) {
  const clone = document.documentElement.cloneNode(true);
  clone.querySelectorAll('script').forEach(node => node.remove());
  const file = path.join(outDir, name);
  fs.mkdirSync(outDir, { recursive: true });
  fs.writeFileSync(file, `<!DOCTYPE html>\n${clone.outerHTML}`, 'utf8');
  out.push(file);
  console.log(`wrote ${file}`);
}

/* ---------- 第一张：对话页 ---------- */
window.eval("showEmpty()");
const entries = (chat.turns || []).map((turn, index) => ({
  seq: index + 1, role: turn.role, text: turn.text || turn.content || ''
}));
window.handleMessage({ data: { type: 'chat.transcript', payload: {
  conversationId: chat.id, source: 'log', reason: 'open', entries
} } });
await wait(60);
window.eval(`$('#title').textContent = ${JSON.stringify(chat.title)};
$('#subtitle').textContent = ${JSON.stringify(chat.model || '')};`);
window.handleMessage({ data: { type: 'chat.usage', payload: {
  requestId: '', inputTokens: stats.inputTokens, outputTokens: stats.outputTokens, cachedTokens: 0,
  tokensPerSecond: stats.durationMs ? Math.round(stats.outputTokens / (stats.durationMs / 1000) * 10) / 10 : 0,
  durationMs: stats.durationMs,
  totals: { inputTokens: stats.inputTokens, outputTokens: stats.outputTokens, cachedTokens: 0, costUsd: 0, requests: turns.length }
} } });
window.handleMessage({ data: { type: 'trajectory.state', payload: {
  conversationId: chat.id, title: chat.title, updatedAt: chat.updatedAt, turns, stats
} } });
await wait(120);
window.eval("setPage('chat'); $('#thread').scrollTop = 0");
await wait(80);
save('01-chat.html');

/* ---------- 第二张：轨迹页（时长条 + 轮次 + 步骤） ---------- */
window.eval("setPage('trail'); $('#trailList').scrollTop = 0");
await wait(150);
save('02-trail.html');

console.log(JSON.stringify({ turns: turns.length, steps: stats.steps, toolCalls: stats.toolCalls }));
dom.window.close();
