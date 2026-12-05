'use strict';
/* ---------- 代理设置页 ---------- */
let proxyDraft = null;
let pendingNodeId = null;

// 配置可能只有一部分字段（首次启动、旧配置、探针注入的最小载荷）。
// 缺 nodes 时按空列表处理，否则整个代理页会抛 TypeError 白屏。
const proxyConfig = () => {
  const config = state.proxy ? state.proxy.config : null;
  if (!config) return null;
  return { ...config, nodes: Array.isArray(config.nodes) ? config.nodes : [] };
};
const proxyStatus = () => (state.proxy ? state.proxy.status : null);
const proxyRunning = () => !!(proxyStatus() && proxyStatus().running);

function cloneConfig() {
  const config = proxyConfig();
  proxyDraft = config ? JSON.parse(JSON.stringify(config)) : null;
  return proxyDraft;
}

function renderProxy() {
  const pane = $('#paneProxy');
  if (state.proxyAvailable === false) {
    pane.innerHTML = '<div class="empty-history">本构建未附带代理组件。安装 sing-box 扩展后重启即可启用。</div>';
    pane.dataset.built = '';
    return;
  }
  if (!state.proxy) {
    pane.innerHTML = '<div class="empty-history">正在读取代理配置…</div>';
    pane.dataset.built = '';
    return;
  }
  if (pane.dataset.built === '1') { paintProxy(); return; }
  cloneConfig();
  pane.dataset.built = '1';
  pane.innerHTML = `
    <div class="pcard">
      <h4>内核状态<span class="tag" id="proxyVer">—</span></h4>
      <div class="statgrid">
        <div class="stat"><b id="pgState">—</b><span>状态</span></div>
        <div class="stat"><b id="pgPid">—</b><span>进程 PID</span></div>
        <div class="stat"><b id="pgPort">—</b><span>混合端口</span></div>
        <div class="stat"><b id="pgRestart">0</b><span>自动重启次数</span></div>
      </div>
      <div class="hintline" id="proxyTraffic" style="margin-top:9px">累计 ↓ 0 B · ↑ 0 B · 0 个连接</div>
      <div class="pline" style="margin-top:10px">
        <button class="btn tiny solid" data-p="start" id="proxyStart">启动</button>
        <button class="btn tiny" data-p="stop" id="proxyStop">停止</button>
        <button class="btn tiny" data-p="restart">重启</button>
        <button class="btn tiny" data-p="delay">测所有节点延迟</button>
        <button class="btn tiny" data-p="log">查看内核日志</button>
      </div>
      <div class="hintline" id="proxyErr" style="margin-top:8px;color:#f28b82"></div>
    </div>

    <div class="pcard">
      <h4>运行设置</h4>
      <div class="pline"><span class="plabel">启用代理</span><button class="swt" data-toggle="enabled"></button><span class="hintline">关闭会立即停止内核</span></div>
      <div class="pline"><span class="plabel">随应用启停</span><button class="swt" data-toggle="autoStart"></button><span class="hintline">与主程序同时启动，退出时结束整个进程树</span></div>
      <div class="pline"><span class="plabel">混合端口</span><input class="input" id="proxyPort" type="number" min="1" max="65535" style="width:112px"><span class="hintline">HTTP 与 SOCKS5 共用</span></div>
      <div class="pline"><span class="plabel">代理模式</span><div class="seg" id="proxyMode"><button data-mode="rule">规则</button><button data-mode="global">全局</button></div><span class="hintline">规则模式：内网直连，其余走所选节点</span></div>
      <div class="pline"><span class="plabel">允许局域网</span><button class="swt" data-toggle="allowLan"></button><span class="hintline">监听 0.0.0.0，同网段设备可用</span></div>
      <div class="pline"><span class="plabel">设为系统代理</span><button class="swt" data-toggle="useSystemProxy"></button><span class="hintline" id="sysProxyHint">启用时把 Windows 系统代理指向混合端口，停止或退出后自动还原原设置</span></div>
      <div class="pline"><span class="plabel">TUN 模式</span><button class="swt" data-toggle="tunEnabled"></button><span class="hintline" id="tunHint">接管全部流量，需要管理员身份</span></div>
      <div class="hintline" style="margin-top:10px;line-height:1.6">未开启 TUN 时，内核只代理指向本机端口（如 <span id="proxyHintAddr" style="font-family:var(--mono)">127.0.0.1:7890</span>）的流量 —— 应用自身的模型请求与模型目录同步已自动走该端口，浏览器等其它程序需要把系统代理指向它；面板里的速率只统计这类真实流量，内核的节点测速心跳不计入。</div>
      <div style="display:flex;justify-content:flex-end;margin-top:12px"><button class="btn tiny solid" data-p="save">保存并应用</button></div>
    </div>

    <div class="pcard">
      <h4>节点<span class="tag" id="nodeCount">0</span></h4>
      <div class="nlist" id="nodeList"></div>
      <div id="nodeEditorBox"></div>
      <div style="display:flex;justify-content:flex-end;margin-top:10px"><button class="btn tiny" data-p="addNode">＋ 手动添加节点</button></div>
      <div class="formrow" style="margin-top:14px">
        <div class="field"><label>粘贴分享链接 / 订阅内容</label><textarea class="input" id="proxyLinks" rows="3" placeholder="ss:// vmess:// trojan:// vless:// anytls:// hysteria2:// tuic://&#10;可一次粘贴多条，也支持 base64 订阅内容、Clash 配置与 sing-box JSON"></textarea></div>
        <div class="field"><label>订阅地址</label><input class="input" id="proxySubUrl" placeholder="https://example.com/api/v1/client/subscribe?token=…"><div class="hintline">拉取后自动解析（分享链接 / base64 / Clash / sing-box JSON）、去重并补全节点</div></div>
      </div>
      <div style="display:flex;gap:8px;justify-content:flex-end;margin-top:8px">
        <button class="btn tiny" data-p="importText">解析粘贴内容</button>
        <button class="btn tiny solid" data-p="importUrl">拉取订阅</button>
      </div>
    </div>

    <div class="pcard" id="proxyLogCard" hidden><h4>内核日志<span class="tag">最近 80 行</span></h4><pre class="logbox" id="proxyLog">（暂无）</pre></div>`;

  pane.addEventListener('click', onProxyClick);
  pane.addEventListener('input', onProxyInput);
  paintProxy();
}

function onProxyInput(event) {
  if (event.target.id === 'proxyPort' && proxyDraft) {
    proxyDraft.mixedPort = Number(event.target.value) || proxyDraft.mixedPort;
  }
}

function onProxyClick(event) {
  const action = event.target.closest('[data-p]');
  if (action) { runProxyAction(action.dataset.p); return; }
  const toggle = event.target.closest('[data-toggle]');
  if (toggle) {
    const key = toggle.dataset.toggle;
    proxyDraft[key] = !proxyDraft[key];
    toggle.classList.toggle('on', proxyDraft[key]);
    return;
  }
  const mode = event.target.closest('[data-mode]');
  if (mode) {
    proxyDraft.mode = mode.dataset.mode;
    $$('#proxyMode [data-mode]').forEach(button => button.classList.toggle('on', button.dataset.mode === proxyDraft.mode));
    return;
  }
  const nft = event.target.closest('[data-nftoggle]');
  if (nft) { nft.classList.toggle('on'); return; }
  const del = event.target.closest('[data-del]');
  if (del) { deleteProxyNode(del.dataset.del); return; }
  const edit = event.target.closest('[data-edit]');
  if (edit) { openNodeEditor(edit.dataset.edit); return; }
  const node = event.target.closest('[data-node]');
  if (node) { selectProxyNode(node.dataset.node); return; }
}

function runProxyAction(action) {
  if (!proxyDraft && action !== 'log') return;
  if (action === 'save') {
    proxyDraft.mixedPort = Number($('#proxyPort').value) || proxyDraft.mixedPort;
    proxyDraft.subscriptionUrl = ($('#proxySubUrl').value || '').trim();
    post('proxy.save', { config: proxyDraft });
    showToast('正在保存代理配置…');
    return;
  }
  if (action === 'start') { post('proxy.toggle', { enabled: true }); return; }
  if (action === 'stop') { post('proxy.toggle', { enabled: false }); return; }
  if (action === 'restart') { showToast('正在重启内核…'); post('proxy.restart'); return; }
  if (action === 'delay') { showToast('正在测试延迟…'); post('proxy.delay'); return; }
  if (action === 'log') { post('proxy.log'); $('#proxyLogCard').hidden = false; return; }
  if (action === 'importText') {
    const text = ($('#proxyLinks').value || '').trim();
    if (!text) { showToast('先粘贴分享链接或订阅内容'); return; }
    post('proxy.import', { text });
    return;
  }
  if (action === 'importUrl') {
    const url = ($('#proxySubUrl').value || '').trim();
    if (!url) { showToast('先填写订阅地址'); return; }
    proxyDraft.subscriptionUrl = url;
    showToast('正在拉取订阅…');
    post('proxy.import', { url });
    return;
  }
  if (action === 'addNode') { openNodeEditor(''); return; }
  if (action === 'saveNode') { saveNodeFromEditor(); return; }
  if (action === 'cancelNode') { $('#nodeEditorBox').replaceChildren(); pendingNodeId = null; return; }
}

function paintProxy() {
  const pane = $('#paneProxy');
  if (pane.dataset.built !== '1') return;
  const config = proxyConfig(), status = proxyStatus();
  if (!config || !status) return;
  $('#pgState').textContent = status.running ? '运行中' : (status.installed ? '已停止' : '缺少内核');
  $('#pgState').style.color = status.running ? '#81c995' : (status.lastError ? '#f28b82' : '');
  $('#pgPid').textContent = status.running ? status.pid : '—';
  $('#pgPort').textContent = status.running ? status.mixedPort : config.mixedPort;
  $('#pgRestart').textContent = status.restarts || 0;
  $('#proxyVer').textContent = status.version ? `sing-box ${status.version}` : (status.installed ? 'sing-box' : '未安装');
  $('#proxyErr').textContent = status.lastError || '';
  $('#proxyTraffic').textContent = `累计 ↓ ${fmtBytes(netTotals.down)} · ↑ ${fmtBytes(netTotals.up)}`;
  $('#proxyStart').disabled = status.running;
  $('#proxyStop').disabled = !status.running;
  $('#proxyPort').value = config.mixedPort;
  const hintAddr = $('#proxyHintAddr');
  if (hintAddr) hintAddr.textContent = `127.0.0.1:${config.mixedPort}`;
  $('#proxySubUrl').value = config.subscriptionUrl || '';
  setSwitch('enabled', config.enabled);
  setSwitch('autoStart', config.autoStart);
  setSwitch('allowLan', config.allowLan);
  setSwitch('tunEnabled', config.tunEnabled);
  setSwitch('useSystemProxy', config.useSystemProxy);
  const sysHint = $('#sysProxyHint');
  if (sysHint) {
    sysHint.textContent = !config.useSystemProxy
      ? '未接管系统代理：只有主动指向本机端口的程序才会走内核'
      : (status.running ? `系统代理已指向 127.0.0.1:${config.mixedPort}` : '启用后把 Windows 系统代理指向混合端口，停止或退出时还原');
  }
  $$('#proxyMode [data-mode]').forEach(button => button.classList.toggle('on', button.dataset.mode === config.mode));
  $('#tunHint').textContent = status.elevated ? '接管全部流量（当前已具备管理员权限）' : '接管全部流量，需要以管理员身份运行';
  paintProxyNodes();
  const log = $('#proxyLog');
  if (log && state.proxyLog) log.textContent = state.proxyLog;
  updateNetState(status);
}

function setSwitch(key, value) {
  const button = $(`#paneProxy [data-toggle="${key}"]`);
  if (button) button.classList.toggle('on', !!value);
}

function paintProxyNodes() {
  const list = $('#nodeList');
  const config = proxyConfig();
  if (!list || !config) return;
  $('#nodeCount').textContent = `${config.nodes.length} 个`;
  if (!config.nodes.length) {
    list.innerHTML = '<div class="empty-history">还没有节点。粘贴分享链接或填写订阅地址即可批量导入。</div>';
    return;
  }
  list.innerHTML = config.nodes.map(node => {
    const active = node.id === config.selectedNodeId;
    const delay = state.delays[node.id];
    const cls = delay === undefined ? '' : delay < 0 ? 'bad' : delay < 200 ? 'good' : delay < 600 ? 'mid' : 'bad';
    const text = delay === undefined ? '—' : delay < 0 ? '超时' : `${delay} ms`;
    const source = node.source ? ` · ${esc(node.source)}` : '';
    return `<div class="node${active ? ' on' : ''}" data-node="${esc(node.id)}" role="button" tabindex="0">
      <i class="radio"></i>
      <div><div class="nm">${esc(node.displayName)}</div><div class="meta">${esc(node.typeLabel)} · ${esc(node.server)}:${node.port}${source}</div></div>
      <span class="delay ${cls}">${text}</span>
      <div class="acts"><button class="btn tiny" data-edit="${esc(node.id)}">编辑</button><button class="btn tiny danger" data-del="${esc(node.id)}">删除</button></div>
    </div>`;
  }).join('');
}

function nodeEditorHtml(node) {
  const n = node || { type: 'shadowsocks', network: 'tcp', cipher: 'aes-128-gcm', security: 'auto' };
  const text = (key, label, value, placeholder = '') =>
    `<div class="field"><label>${label}</label><input class="input" data-nf="${key}" value="${esc(value || '')}" placeholder="${placeholder}"></div>`;
  const num = (key, label, value) =>
    `<div class="field"><label>${label}</label><input class="input" data-nf="${key}" type="number" value="${Number(value) || 0}"></div>`;
  const typeOption = (value, label) => `<option value="${value}"${n.type === value ? ' selected' : ''}>${label}</option>`;
  const netOption = (value, label) => `<option value="${value}"${(n.network || 'tcp') === value ? ' selected' : ''}>${label}</option>`;
  return `<div class="pcard" style="margin-top:12px;border-color:color-mix(in srgb,var(--accent) 45%,var(--line))">
    <h4>${node ? '编辑节点' : '新建节点'}<span class="tag">${node ? esc(node.typeLabel) : 'new'}</span></h4>
    <div class="formrow3">
      ${text('name', '名称', n.name)}
      <div class="field"><label>类型</label><select class="input" data-nf="type">
        ${typeOption('shadowsocks', 'Shadowsocks')}${typeOption('vmess', 'VMess')}${typeOption('vless', 'VLESS')}
        ${typeOption('trojan', 'Trojan')}${typeOption('anytls', 'AnyTLS')}${typeOption('hysteria2', 'Hysteria2')}${typeOption('tuic', 'TUIC')}
        ${typeOption('socks', 'SOCKS5')}${typeOption('http', 'HTTP')}
      </select></div>
      ${num('port', '端口', n.port)}
    </div>
    <div class="formrow" style="margin-top:10px">
      ${text('server', '服务器地址', n.server, 'example.com 或 1.2.3.4')}
      ${text('password', '密码', '', n.hasPassword ? '已保存，留空则不修改' : '登录密码')}
    </div>
    <div class="formrow3" style="margin-top:10px">
      ${text('uuid', 'UUID / 用户名', '', n.hasUuid ? '已保存，留空则不修改' : 'vmess/vless/tuic 的 UUID')}
      ${text('cipher', 'SS 加密方式', n.cipher, 'aes-128-gcm')}
      ${text('security', 'VMess 加密', n.security, 'auto')}
    </div>
    <div class="formrow3" style="margin-top:10px">
      <div class="field"><label>传输方式</label><select class="input" data-nf="network">
        ${netOption('tcp', 'TCP')}${netOption('ws', 'WebSocket')}${netOption('grpc', 'gRPC')}${netOption('http', 'HTTP/2')}
      </select></div>
      ${text('path', '路径 / Path', n.path, '/ray')}
      ${text('host', 'Host 头', n.host)}
    </div>
    <div class="formrow3" style="margin-top:10px">
      ${text('serviceName', 'gRPC 服务名', n.serviceName)}
      ${text('sni', 'SNI', n.sni)}
      ${text('alpn', 'ALPN', n.alpn, 'h2,http/1.1')}
    </div>
    <div class="pline" style="margin-top:12px">
      <span class="plabel">TLS</span><button class="swt${n.tls ? ' on' : ''}" data-nftoggle="tls"></button>
      <span class="plabel" style="width:auto">跳过证书校验</span><button class="swt${n.insecure ? ' on' : ''}" data-nftoggle="insecure"></button>
      <span class="hintline">Trojan / AnyTLS / Hysteria2 / TUIC 强制启用 TLS</span>
    </div>
    <div class="formrow3" style="margin-top:10px">
      ${text('fingerprint', 'uTLS 指纹', n.fingerprint, 'chrome')}
      ${text('publicKey', 'Reality 公钥', n.publicKey)}
      ${text('shortId', 'Reality ShortId', n.shortId)}
    </div>
    <div class="formrow3" style="margin-top:10px">
      ${text('flow', '流控 Flow', n.flow, 'xtls-rprx-vision')}
      ${num('upMbps', '上行 Mbps', n.upMbps)}
      ${num('downMbps', '下行 Mbps', n.downMbps)}
    </div>
    <div class="formrow3" style="margin-top:10px">
      ${text('obfs', 'Hysteria2 混淆', n.obfs, 'salamander')}
      ${text('obfsPassword', '混淆密码', '', n.obfsPassword ? '已保存，留空则不修改' : '')}
      <div></div>
    </div>
    <div class="field" style="margin-top:10px"><label>自定义 outbound JSON（可选，填写后忽略以上字段）</label><textarea class="input" data-nf="rawJson" rows="3" placeholder='{"type":"wireguard", ...}'>${esc(n.rawJson || '')}</textarea></div>
    <div style="display:flex;gap:8px;justify-content:flex-end;margin-top:10px">
      <button class="btn tiny" data-p="cancelNode">取消</button>
      <button class="btn tiny solid" data-p="saveNode">保存节点</button>
    </div>
  </div>`;
}

function openNodeEditor(nodeId) {
  const config = proxyConfig();
  if (!config) return;
  const node = config.nodes.find(item => item.id === nodeId) || null;
  pendingNodeId = nodeId || '';
  $('#nodeEditorBox').innerHTML = nodeEditorHtml(node);
  const box = $('#nodeEditorBox');
  if (typeof box.scrollIntoView === 'function') box.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
}

function saveNodeFromEditor() {
  const box = $('#nodeEditorBox');
  const config = proxyConfig();
  if (!box || !config) return;
  const value = key => (box.querySelector(`[data-nf="${key}"]`)?.value || '').trim();
  const digit = key => Number(box.querySelector(`[data-nf="${key}"]`)?.value || 0) || 0;
  const flag = key => !!box.querySelector(`[data-nftoggle="${key}"]`)?.classList.contains('on');

  const target = { id: pendingNodeId || `n-${Date.now().toString(36)}` };
  const existing = config.nodes.find(item => item.id === target.id);
  const node = existing ? { ...existing } : { id: target.id };
  node.name = value('name');
  node.type = value('type') || 'shadowsocks';
  node.server = value('server');
  node.port = digit('port');
  const password = value('password');
  if (password) node.password = password;
  const uuid = value('uuid');
  if (uuid) node.uuid = uuid;
  node.cipher = value('cipher') || 'aes-128-gcm';
  node.security = value('security') || 'auto';
  node.network = value('network') || 'tcp';
  node.path = value('path');
  node.host = value('host');
  node.serviceName = value('serviceName');
  node.sni = value('sni');
  node.alpn = value('alpn');
  node.fingerprint = value('fingerprint');
  node.publicKey = value('publicKey');
  node.shortId = value('shortId');
  node.flow = value('flow');
  node.upMbps = digit('upMbps');
  node.downMbps = digit('downMbps');
  node.obfs = value('obfs');
  const obfsPassword = value('obfsPassword');
  if (obfsPassword) node.obfsPassword = obfsPassword;
  node.tls = flag('tls');
  node.insecure = flag('insecure');
  node.rawJson = value('rawJson');

  if (!node.server && !node.rawJson) { showToast('请填写服务器地址'); return; }
  if (!node.port && !node.rawJson) { showToast('请填写端口'); return; }

  const nodes = existing
    ? config.nodes.map(item => (item.id === node.id ? node : item))
    : [...config.nodes, node];
  const base = proxyDraft ? JSON.parse(JSON.stringify(proxyDraft)) : cloneConfig();
  const next = { ...base, nodes };
  if (!next.selectedNodeId && nodes.length) next.selectedNodeId = nodes[0].id;
  proxyDraft = next;
  post('proxy.save', { config: next });
  $('#nodeEditorBox').replaceChildren();
  pendingNodeId = null;
}

function deleteProxyNode(nodeId) {
  const config = proxyConfig();
  if (!config) return;
  const base = proxyDraft ? JSON.parse(JSON.stringify(proxyDraft)) : cloneConfig();
  const next = { ...base, nodes: config.nodes.filter(item => item.id !== nodeId) };
  if (next.selectedNodeId === nodeId) next.selectedNodeId = next.nodes[0]?.id || '';
  proxyDraft = next;
  post('proxy.save', { config: next });
}

function selectProxyNode(nodeId) {
  const config = proxyDraft || cloneConfig();
  if (!config) return;
  config.selectedNodeId = nodeId;
  proxyDraft = config;
  $$('#nodeList .node').forEach(element => element.classList.toggle('on', element.dataset.node === nodeId));
  post('proxy.select', { nodeId });
}
