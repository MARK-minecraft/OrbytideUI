'use strict';
/* ---------- 设置面板 ---------- */
function openSettings(page = 'models') {
  if (page === 'proxy' && state.proxyAvailable === false) {
    showToast('本构建未附带代理组件');
    return;
  }
  $('#settingsScrim').hidden = false;
  switchPage(page);
  post('settings.open');
}
function closeSettings() { $('#settingsScrim').hidden = true; editingId = null; draft = null; }
function switchPage(page) {
  if (page === 'proxy' && state.proxyAvailable === false) {
    showToast('本构建未附带代理组件');
    return;
  }
  $$('[data-nav]').forEach(b => b.classList.toggle('on', b.dataset.nav === page));
  $('#paneModels').classList.toggle('hidden', page !== 'models');
  $('#paneGeneral').classList.toggle('hidden', page !== 'general');
  $('#paneProxy').classList.toggle('hidden', page !== 'proxy');
  $('#paneWorkspace').classList.toggle('hidden', page !== 'workspace');
  $('#paneAnything').classList.toggle('hidden', page !== 'anything');
  $('#paneTitle').textContent = ({ proxy: '代理', general: '通用设置', workspace: '代码工作区', anything: '知识库' })[page] || '模型';
  if (page === 'anything') renderAnything();
  $('#catalogSync').classList.toggle('hidden', page !== 'models');
  if (page === 'general') renderGeneral();
  if (page === 'proxy') { renderProxy(); post('proxy.state'); }
  if (page === 'workspace') { renderWorkspace(); post('workspace.state'); post('ide.state'); }
}
function filterMatches(p, query) {
  if (!query) return true;
  const t = query.toLowerCase();
  if (p.name.toLowerCase().includes(t)) return true;
  return p.models.some(m => (m.id + ' ' + (m.name || '')).toLowerCase().includes(t));
}
function renderProviders() {
  const query = ($('#modelSearch').value || '').trim();
  const list = $('#provList');
  list.replaceChildren();
  const visible = state.providers.filter(p => filterMatches(p, query));
  if (!visible.length) { list.innerHTML = '<div class="empty-history">没有匹配的服务商。</div>'; return; }
  for (const p of visible) list.append(providerCard(p));
}
function providerCard(p) {
  const card = document.createElement('div');
  card.className = 'prov';
  const status = p.isLocal ? (state.local && state.local.connected ? 'ok' : 'bad') : (p.hasKey ? 'ok' : 'warn');
  const vendorTag = p.isLocal ? '本地' : (p.vendor === 'customendpoint' ? '自定义' : p.vendor);
  const pendingTag = (!p.isLocal && !p.models.length) ? '<span class="tag warn">待配置模型</span>' : '';
  card.innerHTML = `<div class="phead"><b>${esc(p.name)}</b><span class="tag">${esc(vendorTag)}</span>${pendingTag}<i class="dot ${status}"></i><div class="spacer"></div>`
    + `<button class="btn tiny" data-action="edit" data-id="${esc(p.id)}">${editingId === p.id ? '收起' : '编辑'}</button>`
    + (p.isLocal ? '' : `<button class="btn tiny danger" data-action="delete" data-id="${esc(p.id)}">删除</button>`)
    + '</div>';
  if (editingId === p.id) card.append(providerEditor(p));
  return card;
}
function providerEditor(p) {
  if (!draft || draft.id !== p.id) draft = { ...p, models: p.models.map(m => ({ ...m })), apiKey: '' };
  const box = document.createElement('div');
  box.className = 'editor';
  box.id = 'provEditor';
  const keyHint = p.hasKey ? `使用已保存的 API key · ${esc(p.keyHint || '')}` : '尚未保存密钥';
  const modelsHtml = p.isLocal
    ? `<div class="hintline">本地模型由 Ollama 自动发现，共 ${p.models.length} 个；上下文取自 LiteLLM 元数据。</div>`
    : modelRowsHtml(draft.models);
  box.innerHTML = `
    ${p.isLocal ? '' : `<div class="field"><label>API 密钥</label><input class="input" data-f="apiKey" type="password" autocomplete="off" placeholder="${p.hasKey ? '留空则继续使用已保存的密钥' : '粘贴 API 密钥'}"><div class="hintline">${keyHint}</div></div>`}
    <div class="row2">
      <div class="field"><label>显示名称</label><input class="input" data-f="name" value="${esc(draft.name)}"></div>
      <div class="field"><label>API 协议</label><select class="input" data-f="apiType">
        <option value="chat-completions"${draft.apiType === 'chat-completions' || !draft.apiType ? ' selected' : ''}>OpenAI Chat Completions</option>
        <option value="ollama"${draft.apiType === 'ollama' ? ' selected' : ''}>Ollama</option>
      </select></div>
    </div>
    <div class="field"><label>API 地址</label><input class="input" data-f="baseUrl" value="${esc(draft.baseUrl)}" placeholder="https://api.example.com/v1"><div class="hintline">填到 /v1 即可；每个模型也可以单独填完整的 /chat/completions 地址。</div></div>
    ${modelsHtml}
    <div style="display:flex;gap:8px;justify-content:flex-end">
      <button class="btn tiny" data-action="cancelEdit" data-id="${esc(p.id)}">取消</button>
      <button class="btn tiny solid" data-action="save" data-id="${esc(p.id)}">保存</button>
    </div>`;
  return box;
}
function modelRowsHtml(models) {
  const rows = models.map((m, index) => `
    <tr data-model-row>
      <td><input type="text" data-m="id" value="${esc(m.id)}" placeholder="模型 ID"></td>
      <td class="num"><input type="number" data-m="ctx" value="${m.maxInputTokens || ''}" placeholder="上下文" min="0" step="1000"></td>
      <td class="num"><input type="number" data-m="pin" value="${m.inputPricePerMTok || ''}" placeholder="0" min="0" step="0.01"></td>
      <td class="num"><input type="number" data-m="pout" value="${m.outputPricePerMTok || ''}" placeholder="0" min="0" step="0.01"></td>
      <td><label class="check"><input type="checkbox" data-m="tool"${m.toolCalling ? ' checked' : ''}>工具</label></td>
      <td><label class="check"><input type="checkbox" data-m="vision"${m.vision ? ' checked' : ''}>视觉</label></td>
      <td><button class="del" data-action="delModel" data-index="${index}" title="移除">×</button></td>
    </tr>`).join('');
  return `<div class="field"><label>模型目录</label>
    <table class="mtable"><thead><tr><th style="width:36%">模型 ID</th><th class="num" style="width:14%">上下文</th><th class="num" style="width:12%">输入 $/M</th><th class="num" style="width:12%">输出 $/M</th><th>功能</th><th style="width:24px"></th></tr></thead>
    <tbody>${rows || '<tr><td colspan="6" class="hintline" style="padding:8px 6px">还没有模型，点下面的“添加模型”或“同步元数据”。</td></tr>'}</tbody></table>
    <div class="mtools"><button class="btn tiny" data-action="addModel" data-id="${esc(draft.id)}">＋ 添加模型</button><span class="hintline">价格单位：美元 / 每 100 万令牌</span></div></div>`;
}
function syncDraft() {
  if (!draft) return;
  const root = $('#provEditor');
  if (!root) return;
  const read = name => { const node = root.querySelector(`[data-f="${name}"]`); return node ? node.value : ''; };
  draft.name = read('name') || draft.name;
  draft.baseUrl = read('baseUrl');
  draft.apiType = read('apiType') || 'chat-completions';
  const key = read('apiKey');
  if (key) draft.apiKey = key;
  $$('[data-model-row]', root).forEach((row, index) => {
    const m = draft.models[index];
    if (!m) return;
    const pick = name => row.querySelector(`[data-m="${name}"]`);
    const previousId = m.id;
    m.id = pick('id').value.trim();
    if (!m.name || m.name === previousId) m.name = m.id;
    m.maxInputTokens = Number(pick('ctx').value) || 0;
    m.inputPricePerMTok = Number(pick('pin').value) || 0;
    m.outputPricePerMTok = Number(pick('pout').value) || 0;
    m.toolCalling = pick('tool').checked;
    m.vision = pick('vision').checked;
  });
}
function renderAllModels() {
  const body = $('#allModels tbody');
  body.replaceChildren();
  const query = ($('#modelSearch').value || '').trim().toLowerCase();
  let count = 0;
  for (const p of state.providers) {
    if (!filterMatches(p, query)) continue;
    const group = document.createElement('tr');
    group.className = 'grp';
    group.innerHTML = `<td colspan="4">${esc(p.name)} <span class="tag" style="margin-left:6px">${p.isLocal ? '本地' : esc(p.vendor)}</span></td>`;
    body.append(group);
    for (const m of p.models) {
      if (query && !(m.id + ' ' + (m.name || '') + ' ' + p.name).toLowerCase().includes(query)) continue;
      count++;
      const tr = document.createElement('tr');
      const features = [m.toolCalling ? '工具' : '', m.vision ? '视觉' : ''].filter(Boolean)
        .map(f => `<span class="tag">${f}</span>`).join(' ');
      const cost = p.isLocal ? '<span style="color:var(--fg3)">本机</span>' : `${fmtPrice(m.inputPricePerMTok)} / ${fmtPrice(m.outputPricePerMTok)}`;
      tr.innerHTML = `<td>${esc(m.name || m.id)}</td><td class="num">${fmtCtx(m.maxInputTokens)}</td><td><div class="ft">${features}</div></td><td class="num">${cost}</td>`;
      body.append(tr);
    }
  }
  $('#allModelsCount').textContent = count ? `${count} 个模型` : '';
  if (!count) body.innerHTML = '<tr><td colspan="4" class="empty-history">没有可显示的模型。</td></tr>';
}
function renderCatalogFoot() {
  const c = state.catalog || {};
  $('#catalogFoot').textContent = c.count ? `元数据：${c.count} 个模型 · ${c.syncedAt || ''}` : '元数据：未同步';
}
function renderGeneral() {
  const pane = $('#paneGeneral');
  pane.innerHTML = `
    <div class="sect-title" style="margin-top:0"><b>外观</b></div>
    <div class="field" style="margin-bottom:14px"><label>主题</label>
      <div style="display:flex;gap:8px">
        <button class="btn" data-action="theme" data-theme="dark">深色</button>
        <button class="btn" data-action="theme" data-theme="light">浅色</button>
      </div>
      <div class="hintline">当前：${document.documentElement.dataset.theme === 'light' ? '浅色' : '深色'}</div>
    </div>
    <div class="sect-title"><b>模型元数据</b></div>
    <div class="field"><div class="hintline" style="line-height:1.8">
      来源：BerriAI/litellm 的 model_prices_and_context_window.json（USD / 每 100 万令牌）。<br>
      已缓存 ${state.catalog && state.catalog.count ? state.catalog.count + ' 个模型，同步于 ' + esc(state.catalog.syncedAt || '') : '0 个模型'}。<br>
      同步会覆盖各模型的上下文长度与价格，不会修改模型 ID 和密钥。
    </div><div style="margin-top:10px"><button class="btn" data-action="catalog">立即同步</button></div></div>
    <div class="sect-title"><b>工具授权</b></div>
    <div class="field">
      <div class="hintline" style="line-height:1.75">读取类工具始终放行；写工作区和只读命令（<code>dir</code> / <code>git status</code> / <code>dotnet build</code> 等）也不打扰。只有<b>写到桌面/文档/下载</b>或<b>执行其它终端命令</b>时才弹确认卡。${state.permissionConfirm ? '' : '<br><b style="color:#f5a524">注意：确认已关闭，Agent 的操作会直接执行。</b>'}</div>
      ${(state.approvedTools || []).length
        ? `<div style="margin-top:8px">${state.approvedTools.map(name => `<div style="display:flex;gap:8px;align-items:center;margin-top:5px"><code style="font:11px var(--mono)">${esc(name)}</code><button class="btn tiny" data-action="revokeTool" data-id="${esc(name)}">撤销</button></div>`).join('')}</div>`
        : '<div class="hintline" style="margin-top:6px">还没有永久授权。确认卡里点「总是允许」的工具会出现在这里。</div>'}
    </div>
    <div class="sect-title"><b>数据位置</b></div>
    <div class="field"><div class="hintline">根目录：${esc(state.dataRoot || '%LocalAppData%\\OrbytideUI')}<br>会话目录：sessions\\<时间>\\ —— 内含 chat.json（对话记录）与 workspace\\（该对话的 Agent 工作区）<br>知识库：knowledge<br>加密历史库：history（SQLite + AES-GCM）<br>设置与密钥：chat-settings.json（AES-GCM + DPAPI）<br>崩溃日志：crash<br>迁移时整个根目录拷走即可</div></div>
    <div class="sect-title"><b>开源许可</b></div>
    <div class="field"><div class="hintline" style="line-height:1.8">
      本程序以 <b>AGPL-3.0</b> 发布。随包运行的外部组件各自保留原有许可：.NET 运行时与 WPF（MIT）、WebView2 SDK（Microsoft）、Node.js 22（MIT）、sing-box（GPL-3.0）、AnythingLLM（MIT）、SQLite 与 PdfPig（Apache-2.0 / 公有领域）。<br>
      全部文本在安装目录的 <code>licenses\\</code> 下，逐条版本对应见 <code>licenses\\README.md</code>。
    </div><div style="margin-top:10px"><button class="btn" data-action="licenses">打开许可目录</button></div></div>
    <div class="sect-title"><b>运行诊断</b></div>
    <div class="field" id="diagBox"></div>`;
  renderDiagnostics();
}

/* ---------- 诊断与崩溃提示 ---------- */
function renderDiagnostics() {
  const box = $('#diagBox');
  if (!box) return;
  const items = (diagnostics && diagnostics.items) || [];
  if (!items.length) {
    box.innerHTML = '<div class="hintline">启动时未运行诊断。</div>';
    return;
  }
  const rows = items.map(item => {
    const mark = item.writable ? '✓' : '✗';
    const tone = item.writable ? 'var(--fg2)' : '#f5a524';
    return `<div style="color:${tone};line-height:1.9">${mark} <b style="color:var(--fg)">${esc(item.label)}</b> · ${esc(item.path)}${item.writable ? '' : ` · ${esc(item.error)}`}</div>`;
  }).join('');
  mount(box, `${rows}<div style="margin-top:10px;display:flex;gap:8px;align-items:center">
    <button class="btn" data-action="diag">重测</button>
    <button class="btn" data-action="logs">打开日志目录</button>
    <span class="hintline">${diagnostics.at ? '上次检测 ' + esc(diagnostics.at) : ''}</span></div>`);
}

function pushNotice(id, title, body, actions = [], warn = false) {
  const stack = $('#noticeStack');
  if (!stack) return;
  let node = document.getElementById(id);
  if (!node) {
    node = document.createElement('div');
    node.id = id;
    stack.append(node);
  }
  node.className = 'notice' + (warn ? ' warn' : '');
  node.replaceChildren();
  const text = document.createElement('div');
  text.className = 'notice-text';
  const head = document.createElement('b');
  head.textContent = title;
  text.append(head);
  if (body) {
    const detail = document.createElement('span');
    detail.textContent = body;
    text.append(detail);
  }
  node.append(text);
  const act = document.createElement('div');
  act.className = 'act';
  for (const item of actions) {
    const button = document.createElement('button');
    button.className = 'btn tiny';
    button.textContent = item.label;
    button.addEventListener('click', item.onClick);
    act.append(button);
  }
  const close = document.createElement('button');
  close.className = 'btn tiny';
  close.textContent = '关闭';
  close.addEventListener('click', () => node.remove());
  act.append(close);
  node.append(act);
}

function dismissNotice(id) {
  const node = document.getElementById(id);
  if (node) node.remove();
}

function showCrashBanner() {
  pushNotice('notice-crash', '上次异常退出',
    '已保存崩溃日志与当时的状态，可以继续使用。若反复出现，把日志目录发给我。',
    [{ label: '打开日志目录', onClick: () => post('app.openLogs') }], true);
}

function renderProbeBanner() {
  const failed = ((diagnostics && diagnostics.items) || []).filter(item => !item.writable);
  if (!failed.length) return;
  const detail = failed.map(item => `${item.label}：${item.error}`).join('；');
  pushNotice('notice-probe', '有目录不可写',
    `${detail}。Agent 写这些位置会失败，其它功能不受影响。`,
    [
      { label: '查看诊断', onClick: () => { openSettings('general'); } },
      { label: '重测', onClick: () => post('diagnostics.run') }
    ], true);
}

function dismissProbeBanner() { dismissNotice('notice-probe'); }
function renderSettings() {
  renderProviders();
  renderAllModels();
  renderCatalogFoot();
  renderTopModel();
  renderModelMenu();
}

/* ---------- 设置面板事件 ---------- */
document.addEventListener('click', event => {
  const action = event.target.closest('[data-action]');
  if (action) {
    const id = action.dataset.id;
    switch (action.dataset.action) {
      case 'edit': editingId = editingId === id ? null : id; draft = null; renderSettings(); return;
      case 'cancelEdit': editingId = null; draft = null; renderSettings(); return;
      case 'save': {
        syncDraft();
        if (!draft) return;
        if (!draft.name || !draft.name.trim()) { showToast('请填写显示名称'); return; }
        const blank = draft.models.findIndex(m => !m.id);
        if (blank >= 0) { showToast(`模型目录第 ${blank + 1} 行还没填模型 ID`); return; }
        const ids = draft.models.map(m => m.id.toLowerCase());
        const dup = ids.find((id, index) => ids.indexOf(id) !== index);
        if (dup) { showToast(`模型 ID「${dup}」重复了`); return; }
        post('settings.save', { provider: { id: draft.id, name: draft.name, vendor: draft.vendor, apiType: draft.apiType, baseUrl: draft.baseUrl, apiKey: draft.apiKey, models: draft.models } });
        return;
      }
      case 'delete': if (confirm(`删除服务商「${(state.providers.find(p => p.id === id) || {}).name || ''}」？其密钥会一并删除。`)) post('settings.delete', { id }); return;
      case 'addModel': syncDraft(); draft.models.push({ id: '', name: '', url: '', toolCalling: false, vision: false, maxInputTokens: 0, maxOutputTokens: 0, inputPricePerMTok: 0, outputPricePerMTok: 0 }); renderSettings(); return;
      case 'delModel': syncDraft(); draft.models.splice(Number(action.dataset.index), 1); renderSettings(); return;
      case 'theme': setTheme(action.dataset.theme); renderGeneral(); return;
      case 'catalog': post('catalog.sync'); return;
      case 'revokeTool': post('tool.revoke', { name: id }); return;
      case 'diag': post('diagnostics.run'); return;
      case 'logs': post('app.openLogs'); return;
      case 'licenses': post('app.openLicenses'); return;
    }
  }
  const nav = event.target.closest('[data-nav]');
  if (nav) { switchPage(nav.dataset.nav); return; }
  if (event.target.closest('#provList') && editingId) {
    if (event.target.matches('#provEditor, #provEditor *')) syncDraft();
  }
});
$('#provList').addEventListener('input', () => { if (editingId) syncDraft(); });
$('#provList').addEventListener('change', () => { if (editingId) syncDraft(); });
$('#modelSearch').addEventListener('input', () => { renderProviders(); renderAllModels(); });

function buildPresetMenu() {
  const presets = ['DeepSeek', '极客智坊', '火山', '智谱'];
  const existing = new Set(state.providers.map(p => p.name.toLowerCase()));
  const options = presets.filter(name => !existing.has(name.toLowerCase()));
  return options;
}
$('#addProvider').addEventListener('click', () => {
  $$('.preset-menu').forEach(node => node.remove());
  const options = buildPresetMenu();
  const menu = document.createElement('div');
  menu.className = 'model-menu preset-menu';
  menu.innerHTML = options.map(name => `<button class="model-option" data-preset="${esc(name)}">${esc(name)}</button>`).join('')
    + `<div class="mm-custom"><input id="customProviderName" placeholder="自定义服务商名称" autocomplete="off"><button class="btn tiny solid" data-preset="__custom">添加</button></div>`;
  const rect = $('#addProvider').getBoundingClientRect();
  Object.assign(menu.style, {
    position: 'fixed',
    width: '268px',
    zIndex: '85',
    top: (rect.bottom + 6) + 'px',
    left: Math.max(12, rect.right - 268) + 'px'
  });
  document.body.append(menu);
  const close = () => {
    menu.remove();
    document.removeEventListener('click', outside, true);
    document.removeEventListener('keydown', onKey, true);
  };
  const outside = event => { if (!menu.contains(event.target)) close(); };
  const onKey = event => { if (event.key === 'Escape') { event.stopPropagation(); close(); } };
  setTimeout(() => {
    document.addEventListener('click', outside, true);
    document.addEventListener('keydown', onKey, true);
  }, 0);
  const submitCustom = () => {
    const custom = ($('#customProviderName')?.value || '').trim();
    if (!custom) { showToast('请填写服务商名称'); $('#customProviderName')?.focus(); return; }
    close();
    post('settings.save', { provider: { name: custom, vendor: 'customendpoint', apiType: 'chat-completions', baseUrl: '', apiKey: '', models: [] } });
  };
  menu.addEventListener('click', event => {
    const button = event.target.closest('[data-preset]');
    if (!button) return;
    const name = button.dataset.preset;
    if (name === '__custom') { submitCustom(); return; }
    close();
    post('settings.preset', { name });
  });
  menu.addEventListener('keydown', event => {
    if (event.key === 'Enter' && event.target.id === 'customProviderName') { event.preventDefault(); submitCustom(); }
  });
  setTimeout(() => $('#customProviderName')?.focus(), 30);
});
$('#catalogSync').addEventListener('click', () => post('catalog.sync'));
$('#closeSettings').addEventListener('click', closeSettings);
$('#openSettings').addEventListener('click', () => openSettings('models'));
$('#settingsScrim').addEventListener('click', event => { if (event.target === $('#settingsScrim')) closeSettings(); });

/* ---------- 主题 ---------- */
function setTheme(theme) {
  document.documentElement.dataset.theme = theme;
  try { localStorage.setItem('orbytide-theme', theme); } catch { }
}
try { const saved = localStorage.getItem('orbytide-theme'); if (saved) document.documentElement.dataset.theme = saved; } catch { }
$('#themeButton').addEventListener('click', () => setTheme(document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark'));
