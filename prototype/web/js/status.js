'use strict';
/* ---------- 网络状态（侧栏折线图） ---------- */
const netSamples = { down: new Array(48).fill(0), up: new Array(48).fill(0) };
const netTotals = { up: 0, down: 0 };
let netRunning = false;

function fmtBytes(value) {
  const n = Math.max(0, Number(value) || 0);
  if (n < 1024) return `${Math.round(n)} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  if (n < 1024 * 1024 * 1024) return `${(n / 1048576).toFixed(1)} MB`;
  return `${(n / 1073741824).toFixed(2)} GB`;
}
const fmtRate = value => `${fmtBytes(value)}/s`;

function drawSpark() {
  const width = 208, height = 30;
  const peak = Math.max(2048, ...netSamples.down, ...netSamples.up);
  const project = list => list.map((value, index) => {
    const x = (index / (list.length - 1)) * width;
    const y = height - (Math.max(0, value) / peak) * (height - 4) - 1;
    return `${x.toFixed(1)},${y.toFixed(1)}`;
  });
  const down = project(netSamples.down);
  $('#spDown').setAttribute('d', `M0,${height} L${down.join(' L')} L${width},${height} Z`);
  $('#spUp').setAttribute('d', `M${project(netSamples.up).join(' L')}`);
}

// W3-4: a core build has no sing-box binary. Hide every entry point and say so plainly,
// rather than leaving a control that can never start anything.
function setProxyAvailable(available) {
  const ok = available !== false;
  state.proxyAvailable = ok;
  const panel = $('#netPanel');
  if (panel) panel.hidden = !ok;
  document.querySelectorAll('[data-nav="proxy"]').forEach(item => { item.hidden = !ok; });
}

function updateNetState(status) {
  if (!status) return;
  if (status.available === false) {
    setProxyAvailable(false);
    const dot = $('#netDot');
    if (dot) dot.className = 'dot warn';
    const label = $('#netState');
    if (label) label.textContent = '未安装代理组件';
    return;
  }
  setProxyAvailable(true);
  const wasRunning = netRunning;
  netRunning = !!status.running;
  const panel = $('#netPanel');
  if (panel) panel.classList.toggle('on', netRunning);
  const dot = $('#netDot');
  if (dot) dot.className = 'dot ' + (netRunning ? 'ok' : (status.installed ? (status.lastError ? 'bad' : 'offline') : 'warn'));
  const label = $('#netState');
  if (label) label.textContent = netRunning ? `运行中 · ${status.mixedPort}` : (status.installed ? '未启动' : '缺少内核');
  if (panel) {
    panel.title = netRunning
      ? `代理运行中：127.0.0.1:${status.mixedPort}（点击配置）`
      : '代理网络状态（点击配置）';
  }
  if (wasRunning && !netRunning) {
    // 代理停止后把曲线清零，避免旧速度一直挂着。
    netSamples.down.fill(0);
    netSamples.up.fill(0);
    drawSpark();
    $('#netDown').textContent = '↓ 0 B/s';
    $('#netUp').textContent = '↑ 0 B/s';
  }
}

function netTick(payload) {
  netSamples.down.push(Math.max(0, Number(payload.down) || 0));
  netSamples.down.shift();
  netSamples.up.push(Math.max(0, Number(payload.up) || 0));
  netSamples.up.shift();
  drawSpark();
  $('#netDown').textContent = `↓ ${fmtRate(payload.down)}`;
  $('#netUp').textContent = `↑ ${fmtRate(payload.up)}`;
  netTotals.up = payload.upTotal || 0;
  netTotals.down = payload.downTotal || 0;
  const traffic = $('#proxyTraffic');
  if (traffic) traffic.textContent = `累计 ↓ ${fmtBytes(netTotals.down)} · ↑ ${fmtBytes(netTotals.up)} · ${payload.connections || 0} 个连接`;
}
$('#netPanel').addEventListener('click', () => openSettings('proxy'));
$('#netPanel').addEventListener('keydown', event => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); openSettings('proxy'); } });
