'use strict';
/* ---------- 设置面板 ---------- */
let settingsPage = 'models';   // 当前打开的设置分页：状态回来时要按页重建，而不是只重建模型页
function openSettings(page = 'models') {
  if (page === 'proxy' && state.proxyAvailable === false) {
    showToast('本构建未附带代理组件');
    return;
  }
  $('#settingsScrim').hidden = false;
  switchPage(page);
  post('settings.open');
  // The resource folder is shown on the general page; ask once when the dialog opens.
  post('settings.resources');
  post('settings.embedding');
}
function closeSettings() { $('#settingsScrim').hidden = true; editingId = null; draft = null; }
function switchPage(page) {
  settingsPage = page;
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
  // 上下文与价格只有同步过元数据才存在。同步前显示这两列，只会得到两个「—」，
  // 看起来像功能坏了；先藏起来，同步后再出现。
  const hasMeta = !!(state.catalog && state.catalog.count);
  document.querySelectorAll('#allModels thead th').forEach((th, index) => {
    if (index === 1 || index === 3) th.hidden = !hasMeta;
  });
  const columns = hasMeta ? 4 : 2;
  const isMeta = hasMeta;
  const query = ($('#modelSearch').value || '').trim().toLowerCase();
  let count = 0;
  for (const p of state.providers) {
    if (!filterMatches(p, query)) continue;
    const group = document.createElement('tr');
    group.className = 'grp';
    group.innerHTML = `<td colspan="${columns}">${esc(p.name)} <span class="tag" style="margin-left:6px">${p.isLocal ? '本地' : esc(p.vendor)}</span></td>`;
    body.append(group);
    for (const m of p.models) {
      if (query && !(m.id + ' ' + (m.name || '') + ' ' + p.name).toLowerCase().includes(query)) continue;
      count++;
      const tr = document.createElement('tr');
      const features = [m.toolCalling ? '工具' : '', m.vision ? '视觉' : ''].filter(Boolean)
        .map(f => `<span class="tag">${f}</span>`).join(' ');
      const cost = p.isLocal ? '<span style="color:var(--fg3)">本机</span>' : `${fmtPrice(m.inputPricePerMTok)} / ${fmtPrice(m.outputPricePerMTok)}`;
      tr.innerHTML = isMeta
        ? `<td>${esc(m.name || m.id)}</td><td class="num">${fmtCtx(m.maxInputTokens)}</td><td><div class="ft">${features}</div></td><td class="num">${cost}</td>`
        : `<td>${esc(m.name || m.id)}</td><td><div class="ft">${features}</div></td>`;
      body.append(tr);
    }
  }
  $('#allModelsCount').textContent = count ? `${count} 个模型` : '';
  if (!count) body.innerHTML = `<tr><td colspan="${columns}" class="empty-history">没有可显示的模型。</td></tr>`;
}
function renderCatalogFoot() {
  const c = state.catalog || {};
  $('#catalogFoot').textContent = c.count ? `元数据：${c.count} 个模型 · ${c.syncedAt || ''}` : '元数据：未同步';
}
function prefSeg(pref, options) {
  const current = state.prefs[pref];
  return `<div class="prefseg">${options.map(([value, label]) =>
    `<button type="button" class="btn${current === value ? ' on' : ''}" data-action="pref" data-pref="${pref}" data-value="${value}">${esc(label)}</button>`).join('')}</div>`;
}
function prefRow(pref, title, hint, options) {
  return `<div class="field prefrow"><label>${esc(title)}</label>${prefSeg(pref, options)}<div class="hintline">${esc(hint)}</div></div>`;
}
/* 任务引擎：普通对话永远走原生流式，只有 Agent 与搜索可以选择 dsh。
   这一行必须说清楚两件事——它只影响哪两种模式，以及为什么有时候切不过去。 */
function engineRow() {
  const dsh = state.dsh || { available: false, reason: '' };
  const current = state.chatEngine === 'dsh' ? 'dsh' : 'native';
  const detail = '逐字输出、随时可见速率与首字延迟，Agent 的工具调用走本进程。';
  // 运行时在哪、用哪个 Node 是"这个选项是什么"的一部分，和此刻选没选它无关。
  const where = dsh.available
    ? `<div class="hintline">运行时：${esc(dsh.root)}${dsh.node ? `　·　Node ${esc(dsh.node)}` : ''}${dsh.patch ? `<br>模型路由：${esc(dsh.patch)}` : ''}</div>`
    : '';
  // 不可用时的原因**跟当前选择无关**：选着原生的人同样有权知道另一个为什么点不了。
  const missing = dsh.available ? '' : `<div class="hintline">DeepSeek Harness 现在用不了：${esc(dsh.reason || '未知原因')}<br>
    把 node.exe 与 node_modules/@deepseek-ai/dsh 放到 <code>${esc(dsh.root || '%LocalAppData%\\OrbytideUI\\dsh')}</code>，
    或设置环境变量 <code>ORBYTIDE_DSH_RUNTIME</code> 指向它；模型路由写在同目录的 <code>routes.patch.yml</code>。</div>`;
  return `<div class="field prefrow"><label>Agent 与搜索模式</label>
    <div class="prefseg">
      <button type="button" class="btn${current === 'native' ? ' on' : ''}" data-action="chatEngine" data-engine="native">原生流式</button>
      <button type="button" class="btn${current === 'dsh' ? ' on' : ''}" data-action="chatEngine" data-engine="dsh"${dsh.available ? '' : ' disabled title="先安装 dsh 运行时"'}>DeepSeek Harness</button>
    </div>
    <div class="hintline">${current === 'dsh' ? 'Agent 与搜索交给 DeepSeek Harness；普通对话仍然流式。' : detail}</div>
    ${where}
    <div class="hintline">DeepSeek Harness 的回答是<b>按步提交</b>的：思考完、写完一步才成块出现，不会逐字跳动；它换来的是上游那套工具、沙箱与技能生态。普通对话不受这里影响，始终流式。</div>
    ${missing}
  </div>`;
}

function renderGeneral() {
  const pane = $('#paneGeneral');
  const p = state.prefs;
  pane.innerHTML = `
    <div class="sect-title" style="margin-top:0"><b>外观</b></div>
    ${prefRow('theme', '主题', '跟随系统会随 Windows 的浅色/深色切换；应用内始终以这里的设置为准。',
      [['light', '浅色'], ['dark', '深色'], ['auto', '跟随系统']])}
    <div class="field prefrow"><label>字号</label>
      <div class="prefseg prefrange">
        <input type="range" id="prefFontSize" min="12" max="18" step="1" value="${Number(p.fontSize) || 14}" aria-label="会话正文字号">
        <span class="prefvalue" id="prefFontSizeValue">${Number(p.fontSize) || 14} px</span>
      </div>
      <div class="hintline">仅影响会话内容的字号；侧栏与设置不会跟着变。</div>
    </div>
    <div class="sect-title"><b>工作步骤</b></div>
    ${prefRow('stepDetail', '工作步骤展示', '详细会展开工具参数与输出；简洁只留工具名与头两行；隐藏则只看系统/用户/助手。',
      [['detailed', '详细'], ['simple', '简洁'], ['hidden', '隐藏']])}
    ${prefRow('collapseSteps', '工作步骤收起时机', '「回答结束后」把每一轮的步骤折起来，需要时再点开；「不收起」始终展开。',
      [['answer', '回答结束后'], ['never', '不收起']])}
    ${prefRow('collapsedReply', '收起后显示的回复', '一轮里模型可能先说计划再给结论；选择只留最终结论，或全部保留。',
      [['all', '全部回复'], ['final', '仅最终回复']])}
    <div class="sect-title"><b>输入与显示</b></div>
    ${prefRow('busySend', '繁忙时的发送行为', '上一轮还在生成时按 Enter：排队等它说完，或打断它立刻说。两种都不会丢掉你输入的内容。',
      [['queue', '排队发送'], ['interrupt', '打断并发送']])}
    ${state.developerMode ? prefRow('perfDetail', '性能与用量', '状态栏显示多少数字：详细含速率与 token，简洁只留状态，隐藏则全部收起。关闭开发者模式时一律不显示。',
      [['detailed', '详细'], ['simple', '简洁'], ['hide', '隐藏']]) : ''}
    <div class="sect-title"><b>任务引擎</b></div>
    ${engineRow()}
    <div class="sect-title"><b>版本</b></div>
    <div class="field">
      <div class="hintline" style="line-height:1.75">当前版本：${esc(state.version || '本地构建')}<br>
      这个构建没有自动更新通道：升级需要替换安装目录，数据目录（会话、知识库、设置）不会被覆盖。</div>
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
    <div class="sect-title"><b>嵌入模型</b></div>
    <div class="field" id="embedBox"><div class="hintline">正在读取…</div></div>
    <div class="sect-title"><b>资源目录</b></div>
    <div class="field" id="resourceBox"><div class="hintline">正在读取…</div></div>
    <div class="sect-title"><b>开发者模式</b></div>
    <div class="field">
      <div class="hintline" style="line-height:1.75">显示速率、token 计数、模型地址、检索相关度与前置词正文。默认关闭——这些是验收证据，不是界面。开启后，代理设置、数据位置与运行诊断才会出现在下面。</div>
      <div style="margin-top:10px;display:flex;gap:8px;align-items:center">
        <button class="btn" data-action="developer" data-enabled="${state.developerMode ? '0' : '1'}">${state.developerMode ? '关闭开发者模式' : '开启开发者模式'}</button>
        <span class="hintline">当前：${state.developerMode ? '开启' : '关闭'}</span>
      </div>
    </div>
    ${state.developerMode ? `<div class="sect-title"><b>高级 / 实验性</b></div>
    <div class="field">
      <div class="hintline" style="line-height:1.75">代理内核（sing-box）属于实验性功能：它接管系统网络，涉及第三方内核与地区网络环境，出问题时本程序无法修复。日常请直接用系统代理或 <code>HTTP_PROXY</code>，本程序会自动跟随。<br>代理页只在开发者模式下出现在设置导航里。</div>
      <div style="margin-top:10px"><button class="btn" data-action="openProxy">打开实验性代理设置</button></div>
    </div>
    <div class="sect-title"><b>数据位置</b></div>
    <div class="field"><div class="hintline">根目录：${esc(state.dataRoot || '%LocalAppData%\\OrbytideUI')}<br>会话目录：sessions\\<时间>\\ —— 内含 chat.json（对话记录）、trace.json（轨迹）与 workspace\\（该对话的 Agent 工作区）<br>知识库：knowledge<br>加密历史库：history（SQLite + AES-GCM）<br>设置与密钥：chat-settings.json（AES-GCM + DPAPI）<br>崩溃日志：crash<br>迁移时整个根目录拷走即可</div></div>` : `<div class="sect-title"><b>高级 / 实验性</b></div>
    <div class="field"><div class="hintline">代理内核、数据目录与运行诊断属于验收证据，只在开发者模式下显示。开启上面的开发者模式即可看到。</div></div>`}
    <div class="sect-title"><b>开源许可</b></div>
    <div class="field"><div class="hintline" style="line-height:1.8">
      本程序以 <b>AGPL-3.0</b> 发布。随包运行的外部组件各自保留原有许可：.NET 运行时与 WPF（MIT）、WebView2 SDK（Microsoft）、Node.js 22（MIT）、sing-box（GPL-3.0）、AnythingLLM（MIT）、SQLite 与 PdfPig（Apache-2.0 / 公有领域）。<br>
      界面参考了 <b>DeepSeek Harness</b>（MIT，Copyright (c) 2026 DeepSeek）的设置分组与轨迹页结构；其源码未被复制，许可全文在 <code>licenses\deepseek-harness-LICENSE.txt</code>。<br>
      全部文本在安装目录的 <code>licenses\\</code> 下，逐条版本对应见 <code>licenses\\README.md</code>。
    </div><div style="margin-top:10px"><button class="btn" data-action="licenses">打开许可目录</button></div></div>
    ${state.developerMode ? `<div class="sect-title"><b>运行诊断</b></div>
    <div class="field" id="diagBox"></div>` : ''}`;
  renderDiagnostics();
  renderResources();
  renderEmbedding();
}

function fmtSize(bytes) {
  const value = Number(bytes) || 0;
  if (value < 1024) return value + ' B';
  if (value < 1048576) return (value / 1024).toFixed(0) + ' KB';
  if (value < 1073741824) return (value / 1048576).toFixed(1) + ' MB';
  return (value / 1073741824).toFixed(2) + ' GB';
}

/* 嵌入模型：检索的"语言"由它决定。
   换提供方/换模型/换分块都会让历史向量失效，所以要明确告诉用户"保存不等于生效"：
   引擎在启动时读环境变量，进程不重启，配置就还是旧的。 */
function renderEmbedding() {
  const box = $('#embedBox');
  if (!box) return;
  const info = state.embedding;
  if (!info) { box.innerHTML = '<div class="hintline">正在读取…</div>'; return; }

  const provider = info.provider || 'native';
  const providers = Array.isArray(info.providers) && info.providers.length ? info.providers : ['native', 'openai', 'ollama'];
  const labels = { native: '本机（内置模型）', openai: 'OpenAI 兼容', ollama: 'Ollama' };
  const test = state.embeddingTest;
  const testLine = !test ? ''
    : test.ok === false || test.error
      ? `<div class="hintline" style="margin-top:8px;color:#f5a524;line-height:1.7">${esc(test.error || '检测未通过')}</div>`
      : `<div class="hintline" style="margin-top:8px;line-height:1.7">
           可达 ${test.reachable ? '是' : '否'} · 延迟 ${test.latencyMs} ms · 模型${test.modelPresent ? '已就绪' : '缺失'} · 密钥${test.keyPresent ? '已保存' : '未保存'}
           ${test.cacheBytes ? ` · 占用 ${fmtSize(test.cacheBytes)}` : ''}
         </div>`;

  box.innerHTML = `
    <div class="hintline" style="line-height:1.75">
      决定文档被切成什么样、变成哪一组向量。${provider === 'native' ? '内置模型在本机运行，不需要密钥。' : '云端/局域网模型需要地址与密钥。'}
      <br>换模型或换分块后，已有向量不再可比，需要重建索引（下一步才做）。
    </div>
    <div style="display:grid;grid-template-columns:132px minmax(0,1fr);gap:8px;margin-top:10px;align-items:center">
      <label class="hintline" for="embedProvider">提供方</label>
      <select class="input" id="embedProvider" aria-label="嵌入提供方">
        ${providers.map(name => `<option value="${esc(name)}"${name === provider ? ' selected' : ''}>${esc(labels[name] || name)}</option>`).join('')}
      </select>
      <label class="hintline" for="embedModel">模型</label>
      <input class="input" id="embedModel" value="${esc(info.model || '')}" spellcheck="false" aria-label="嵌入模型">
      <label class="hintline" for="embedBaseUrl">地址</label>
      <input class="input" id="embedBaseUrl" value="${esc(info.baseUrl || '')}" spellcheck="false" placeholder="本机模型留空；Ollama 填 http://127.0.0.1:11434" aria-label="嵌入地址">
      <label class="hintline" for="embedKey">密钥</label>
      <input class="input" id="embedKey" type="password" spellcheck="false" placeholder="${info.keyPresent ? '已保存（留空则不修改）' : '未保存'}" aria-label="嵌入密钥">
      <label class="hintline" for="embedBatch">批量</label>
      <input class="input" id="embedBatch" type="number" min="1" max="512" value="${Number(info.batchSize) || 32}" aria-label="批量大小">
    </div>
    <div style="display:flex;gap:8px;margin-top:10px;flex-wrap:wrap">
      <button class="btn tiny solid" data-action="embeddingSave">保存</button>
      <button class="btn tiny" data-action="embeddingTest">检测</button>
      ${info.keyPresent ? '<button class="btn tiny danger" data-action="embeddingClearKey">清除密钥</button>' : ''}
      <span class="hintline">配置文件：${esc(info.configPath || '')}</span>
    </div>
    ${state.embeddingNeedsRestart
      ? `<div style="margin-top:10px;padding:8px 10px;border:1px solid var(--line);border-radius:8px">
           <div class="hintline" style="color:#f5a524">新配置要重启知识引擎才生效（引擎在启动时读取它）。</div>
           <div style="margin-top:7px"><button class="btn tiny" data-action="embeddingRestart">重启知识引擎</button></div>
         </div>`
      : ''}
    ${testLine}`;
}

/* 一个地方放两样大文件：IDE 包与嵌入模型。做一个测试环境时，
   把这里指到已经准备好的目录，就不用每次重新下载。 */
function renderResources() {
  const box = $('#resourceBox');
  if (!box) return;
  const info = state.resources;
  if (!info) { box.innerHTML = '<div class="hintline">正在读取…</div>'; return; }
  box.innerHTML = `
    <div class="hintline" style="line-height:1.8">
      当前目录（${esc(info.origin || '默认')}）：<code>${esc(info.root || '')}</code><br>
      IDE 包 ${fmtSize(info.ideBytes)} · 嵌入模型 ${fmtSize(info.modelBytes)}${info.writable ? '' : ' · <b style="color:#f5a524">不可写</b>'}
    </div>
    <div style="display:flex;gap:8px;margin-top:10px">
      <input class="input" id="resourceInput" style="flex:1" placeholder="留空使用默认目录" value="${esc(info.root || '')}" spellcheck="false">
      <button class="btn" data-action="resourcesSave">保存</button>
    </div>
    <div style="display:flex;gap:8px;margin-top:8px">
      <button class="btn tiny" data-action="resourcesOpen">打开目录</button>
      <button class="btn tiny" data-action="resourcesReset">恢复默认</button>
      <span class="hintline">默认：${esc(info.defaultRoot || '')}</span>
    </div>`;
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
  // 通用设置里也有会变的状态（开发者模式开关、版本、嵌入模型）。以前这里只重建模型页，
  // 于是点了「开启开发者模式」后宿主已经回状态了，按钮还写着「当前：关闭」。
  if (settingsPage === 'general') renderGeneral();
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
      case 'pref':
        savePrefs({ [action.dataset.pref]: action.dataset.value });
        renderGeneral();
        return;
      case 'developer':
        post('settings.developer', { enabled: action.dataset.enabled === '1' });
        return;
      case 'chatEngine':
        post('settings.chatEngine', { engine: action.dataset.engine === 'dsh' ? 'dsh' : 'native' });
        return;
      case 'openProxy': switchPage('proxy'); return;
      case 'embeddingSave': {
        const provider = ($('#embedProvider')?.value || 'native');
        post('settings.embedding', {
          provider,
          model: ($('#embedModel')?.value || '').trim(),
          baseUrl: ($('#embedBaseUrl')?.value || '').trim(),
          key: ($('#embedKey')?.value || '').trim(),
          batchSize: Number($('#embedBatch')?.value || 32),
        });
        return;
      }
      case 'embeddingClearKey':
        post('settings.embedding', { provider: ($('#embedProvider')?.value || 'native'), clearKey: true });
        return;
      case 'embeddingTest':
        state.embeddingTest = null;
        renderEmbedding();
        post('settings.embedding.test', { requestId: `emb-${Date.now().toString(36)}` });
        return;
      case 'embeddingRestart':
        post('anything.restart');
        return;
      case 'resourcesSave': {
        const input = $('#resourceInput');
        post('settings.resources', { root: input ? input.value.trim() : '' });
        return;
      }
      case 'resourcesOpen': post('settings.resources.open'); return;
      case 'resourcesReset': post('settings.resources', { root: '' }); return;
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
  // 只列用户真正会买的通用服务；开发时自用的中转站不进产品界面。
  const presets = ['DeepSeek', '火山', '智谱'];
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

/* ---------- 主题 ----------
   主题、字号这些已经收进 state.prefs（通用设置），这里只保留顶栏那个快捷切换。 */
$('#themeButton').addEventListener('click', () => {
  savePrefs({ theme: effectiveTheme() === 'dark' ? 'light' : 'dark' });
  if (!$('#settingsScrim').hidden && !$('#paneGeneral').hidden) renderGeneral();
});

// 字号滑块：边拖边生效，只更新数字，不重建整个面板（否则一拖动就丢焦点）。
$('#paneGeneral').addEventListener('input', event => {
  if (event.target.id !== 'prefFontSize') return;
  const value = Number(event.target.value) || 14;
  savePrefs({ fontSize: value });
  const label = $('#prefFontSizeValue');
  if (label) label.textContent = `${value} px`;
});
