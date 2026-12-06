'use strict';
/* ---------- 顶部模型选择 ---------- */
function currentProvider() { return state.providers.find(p => p.id === state.selectedConnectionId) || state.providers[0]; }
function currentModel() {
  const p = currentProvider();
  if (!p) return null;
  return p.models.find(m => m.id === state.selectedModelId) || p.models[0] || null;
}
function renderTopModel() {
  const p = currentProvider();
  const m = currentModel();
  $('#modelName').textContent = m ? m.id : (p ? '选择模型' : '未配置模型');
  $('#subtitle').textContent = p ? p.name : 'Ollama';
  const ok = p ? (p.isLocal ? state.local && state.local.connected : p.hasKey) : false;
  $('#modelPulse').classList.toggle('offline', !ok);
  if (p) {
    const label = p.isLocal
      ? (ok ? `Ollama 已连接 · ${p.models.length} 个模型` : `Ollama 不可用${state.local && state.local.error ? ' · ' + state.local.error : ''}`)
      : `${p.name} · ${p.models.length} 个模型`;
    $('#connectionStatus').textContent = label;
  }
  activeMaxInput = m ? m.maxInputTokens : 0;
  budgetEstimated = !(m && m.maxInputTokens > 0);
  renderContextChip();
  renderStartGuide();
}

/**
 * 首次使用没有模型时，空聊天框是最差的引导：
 * 新用户不知道要先点左下角「设置 → 模型」填 Key。这里把三步写出来。
 * 「我自己来」只对本次会话生效，不改配置——用户不想被教程挡住。
 */
let startGuideDismissed = false;
function needsModelSetup() {
  const providers = state.providers || [];
  if (!providers.length) return true;
  return !providers.some(p => p.isLocal ? (state.local && state.local.connected) : p.hasKey);
}
function renderStartGuide() {
  const guide = document.getElementById('startGuide');
  if (!guide) return;
  guide.hidden = !(app.dataset.state === 'empty' && needsModelSetup() && !startGuideDismissed);
}
document.getElementById('startGuideOpen')?.addEventListener('click', () => openSettings('models'));
document.getElementById('startGuideSkip')?.addEventListener('click', () => {
  startGuideDismissed = true;
  renderStartGuide();
});

function fillModelList(container, query) {
  const q = (query || '').trim().toLowerCase();
  container.replaceChildren();
  let shown = 0;
  for (const p of state.providers) {
    const models = p.models.filter(m => !q || `${m.id} ${m.name || ''}`.toLowerCase().includes(q));
    if (!models.length) continue;
    const head = document.createElement('div');
    head.className = 'mm-group';
    head.textContent = p.isLocal ? `${p.name} · 本机 · ${models.length}` : `${p.name} · ${models.length}`;
    container.append(head);
    for (const m of models) {
      const option = document.createElement('button');
      option.className = `model-option${p.id === state.selectedConnectionId && m.id === state.selectedModelId ? ' selected' : ''}`;
      option.textContent = m.name && m.name !== m.id ? `${m.name}  ·  ${m.id}` : m.id;
      option.title = m.id;
      option.addEventListener('click', () => { $('#modelMenu').hidden = true; post('models.select', { connectionId: p.id, modelId: m.id }); });
      container.append(option);
      shown++;
    }
  }
  if (!shown) container.innerHTML = '<div class="model-empty">没有匹配的模型</div>';
}
function renderModelMenu() {
  const menu = $('#modelMenu');
  menu.replaceChildren();
  if (!state.providers.length) { menu.innerHTML = '<div class="model-empty">还没有配置模型，输入 /model 自动获取，或去设置里添加。</div>'; return; }
  const total = state.providers.reduce((sum, p) => sum + p.models.length, 0);
  const list = document.createElement('div');
  if (total > 12) {
    const filter = document.createElement('input');
    filter.className = 'mm-filter';
    filter.placeholder = `筛选 ${total} 个模型…`;
    filter.autocomplete = 'off';
    filter.addEventListener('input', () => fillModelList(list, filter.value));
    filter.addEventListener('keydown', event => { if (event.key === 'Escape') { event.stopPropagation(); menu.hidden = true; } });
    menu.append(filter);
  }
  menu.append(list);
  fillModelList(list, '');
  const active = menu.querySelector('.model-option.selected');
  if (active && typeof active.scrollIntoView === 'function') active.scrollIntoView({ block: 'nearest' });
}

/* ---------- 斜杠命令 ---------- */
const slashCommands = [
  { id: 'model', name: '/model', desc: '获取模型列表并切换', hint: 'auto' },
  { id: 'compact', name: '/compact', desc: '压缩上下文，保留摘要', hint: '省 token' },
  { id: 'settings', name: '/settings', desc: '打开设置面板', hint: 'Ctrl+,' },
  { id: 'new', name: '/new', desc: '新建对话', hint: 'Ctrl+N' }
];
let slashIndex = 0;
let slashItems = [];

function slashQuery() {
  const value = $('#heroInput').value;
  if (!value.startsWith('/') || value.includes('\n')) return null;
  const rest = value.slice(1);
  return /\s/.test(rest) ? null : rest.toLowerCase();
}
function hideSlash() { $('#slashMenu').hidden = true; slashIndex = 0; }
function renderSlash() {
  const menu = $('#slashMenu');
  const query = slashQuery();
  if (query === null) { hideSlash(); return; }
  slashItems = slashCommands.filter(item => item.name.slice(1).startsWith(query));
  if (!slashItems.length) { hideSlash(); return; }
  if (slashIndex >= slashItems.length) slashIndex = 0;
  menu.innerHTML = slashItems.map((item, index) =>
    `<button class="slash-item${index === slashIndex ? ' on' : ''}" data-cmd="${item.id}"><b>${item.name}</b><span>${esc(item.desc)}</span><small>${esc(item.hint)}</small></button>`).join('');
  menu.hidden = false;
  const rect = $('#heroComposer').getBoundingClientRect();
  const width = Math.round(Math.max(300, Math.min(rect.width, 420)));
  menu.style.width = `${width}px`;
  const left = rect.left + (rect.width - width) / 2;
  menu.style.left = `${Math.round(Math.min(window.innerWidth - width - 12, Math.max(12, left)))}px`;
  menu.style.top = `${Math.round(Math.max(12, rect.top - menu.offsetHeight - 8))}px`;
}
function findModel(name) {
  const target = String(name || '').trim().toLowerCase();
  if (!target) return null;
  for (const p of state.providers) {
    for (const m of p.models) {
      if (m.id.toLowerCase() === target || (m.name || '').toLowerCase() === target) return { provider: p, model: m };
    }
  }
  return null;
}
function runSlashCommand(id, argument) {
  hideSlash();
  const input = $('#heroInput');
  if (id === 'model') {
    input.value = '';
    if (argument) {
      const found = findModel(argument);
      if (found) {
        post('models.select', { connectionId: found.provider.id, modelId: found.model.id });
        showToast(`已切换到 ${found.model.name || found.model.id}`);
        renderModelMenu();
        return;
      }
      showToast(`列表里没有「${argument}」，正在向服务商获取…`);
      post('models.discover');
      return;
    }
    showToast('正在获取模型列表…');
    post('models.discover');
    return;
  }
  if (id === 'settings') { input.value = ''; openSettings('models'); return; }
  if (id === 'new') { input.value = ''; post('conversation.new'); return; }
  if (id === 'compact') {
    input.value = '';
    if (requestId) { showToast('请先等当前回答结束，或按 Esc 取消'); return; }
    if (compactRequestId) { showToast('已经在压缩上下文了'); return; }
    compactRequestId = `cmp-${Date.now()}`;
    setCompactProgress('正在压缩上下文', '正在生成摘要…');
    post('chat.compact', { requestId: compactRequestId });
    return;
  }
}
$('#slashMenu').addEventListener('click', event => {
  const button = event.target.closest('[data-cmd]');
  if (button) runSlashCommand(button.dataset.cmd);
});
