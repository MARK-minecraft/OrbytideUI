'use strict';
/* ---------- AnythingLLM 知识库（原生工作区管理） ---------- */
state.anything = {
  ready: false, running: false, hasKey: false,
  state: 'Unavailable', message: '', serverHealthy: false, collectorHealthy: false
};
// 工作区列表与当前选中工作区（slug 为稳定主键，name 可改）。
state.kbWorkspaces = [];
state.kbSelected = null;      // slug
state.kbDraft = null;         // 设置草稿 { name, openAiTemp, openAiHistory, openAiPrompt, chatMode, topN, similarityThreshold, vectorSearchMode, queryRefusalResponse }
state.kbDirty = false;
state.kbBusy = false;
state.kbDeleteTarget = null;  // slug 处于“确认删除”状态
state.kbSwitchTarget = null;  // slug 处于“未保存切换确认”状态
state.kbOpenSeq = null;       // 最近一次 anything.workspace.open 的 requestId（用于丢弃迟到详情）
state.kbSaveSeq = null;       // 最近一次 anything.workspace.update 的 requestId（用于丢弃迟到保存）
state.kbSearchSeq = null;     // 最近一次 anything.search 的 requestId（用于丢弃迟到检索）

function newRequestId() {
  return `kb-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
}

function renderAnything() {
  const pane = $('#paneAnything');
  if (!pane) return;
  const a = state.anything;
  pane.innerHTML = `
    <div class="kb-root">
      <div class="kb-toolbar">
        <div class="kb-title">
          <b>知识库</b>
          <span class="hintline">本地文档检索，由 OrbytideUI 自动管理</span>
        </div>
        <div class="kb-status ${a.ready ? 'ok' : (a.running ? 'busy' : 'off')}">
          <i class="dot ${a.ready ? 'ok' : (a.running ? 'warn' : 'bad')}"></i>
          <span>${esc(kbStateLabel(a))}</span>
        </div>
      </div>
      <div class="kb-tabs">
        <button class="${state.kbDocTab === 'spaces' ? 'on' : ''}" data-kbtab="spaces">知识空间</button>
        <button class="${state.kbDocTab === 'documents' ? 'on' : ''}" data-kbtab="documents">文档库</button>
      </div>
      <div class="kb-body ${state.kbDocTab === 'spaces' ? '' : 'hidden'}" id="kbSpacesPane">
        <aside class="kb-list-pane">
          <div class="kb-search"><input class="input" id="kbSearch" placeholder="搜索工作区…" aria-label="搜索工作区"></div>
          <div class="kb-list" id="kbList" role="listbox" aria-label="工作区列表"></div>
          <div class="kb-new">
            <input class="input" id="kbNewName" placeholder="新工作区名称" aria-label="新工作区名称" maxlength="120">
            <button class="btn tiny solid" id="kbCreate">新建</button>
          </div>
        </aside>
        <section class="kb-detail" id="kbDetail" aria-live="polite"></section>
      </div>
      <div class="kb-body ${state.kbDocTab === 'documents' ? '' : 'hidden'}" id="kbDocPane"></div>
    </div>`;

  pane.querySelectorAll('[data-kbtab]').forEach(button => {
    button.addEventListener('click', () => {
      state.kbDocTab = button.dataset.kbtab;
      renderAnything();
    });
  });
  $('#kbSearch').addEventListener('input', () => renderKbList());
  $('#kbCreate').addEventListener('click', createWorkspace);
  $('#kbNewName').addEventListener('keydown', e => { if (e.key === 'Enter') createWorkspace(); });
  renderKbList();
  renderKbDetail();
  if (state.kbDocTab === 'documents') {
    renderDocumentsTab();
    // 任务中心是宿主侧的账（排队/被中断/失败的原因都记在宿主），引擎挂了也必须能看。
    post('anything.jobs.list', { requestId: newRequestId() });
    if (a.ready) {
      kbRefreshDocuments();
      post('anything.documents.types', { requestId: newRequestId() });
    }
  }
  if (a.ready) post('anything.workspaces', { requestId: newRequestId() });
}

function kbStateLabel(a) {
  if (a.state === 'Ready') return '服务就绪';
  if (a.state === 'Degraded') return '文档处理不可用（检索仍可用）';
  if (a.running) return (a.message || '启动中') + '…';
  if (a.state === 'Failed') return a.message || '启动失败，点击重试';
  return '未启动';
}

/* ---------- 引擎未就绪 ----------
   「启动服务」四个字对用户没有意义：他不知道引擎是什么、要等多久、失败了怎么办。
   这一段把三件事说清楚，并给出重试与日志两个出口。 */
function kbEngineEmptyHtml() {
  const status = state.anything || {};
  const failed = status.state === 'Failed' || status.state === 'Unavailable';
  const starting = status.state === 'Starting' || status.state === 'Initializing';
  const detail = status.message || (starting ? '正在启动，通常需要 10–40 秒。' : '');
  return `<div class="kb-emptystate">
    <b>${failed ? '知识引擎启动失败' : starting ? '知识引擎正在启动' : '知识引擎未启动'}</b>
    <p>它是随程序安装的本地服务，负责把文档切片、向量化并检索——不需要单独下载，也不需要账号。</p>
    <p>${failed ? '可以重试一次；如果仍然失败，日志里会有具体原因。首次启动通常 10–40 秒。' : '首次启动要初始化数据库和模型，通常 10–40 秒；之后是秒级。'}</p>
    ${detail ? `<p class="hintline">${esc(detail)}</p>` : ''}
    <div class="kb-emptyactions">
      <button class="btn tiny solid" data-kb-start>${failed ? '重试启动' : '启动知识引擎'}</button>
      <button class="btn tiny" data-kb-logs>查看日志</button>
    </div>
  </div>`;
}

/* ---------- 列表 ---------- */
function renderKbList() {
  const list = $('#kbList');
  if (!list) return;
  list.replaceChildren();
  const q = ($('#kbSearch')?.value || '').trim().toLowerCase();
  const items = state.kbWorkspaces.filter(w => !q || (w.name || '').toLowerCase().includes(q) || (w.slug || '').toLowerCase().includes(q));

  if (!state.anything.ready) {
    list.innerHTML = kbEngineEmptyHtml();
    list.querySelector('[data-kb-start]')?.addEventListener('click', () => post('anything.start'));
    list.querySelector('[data-kb-logs]')?.addEventListener('click', () => post('app.openLogs'));
    return;
  }
  if (!items.length) {
    list.innerHTML = `<div class="empty-history">${q ? '没有匹配的工作区。' : '还没有工作区，输入名称创建第一个。'}</div>`;
    return;
  }
  for (const w of items) {
    const row = document.createElement('button');
    row.type = 'button';
    row.className = 'kb-item' + (w.slug === state.kbSelected ? ' on' : '') + (w.slug === state.kbSwitchTarget ? ' pending' : '');
    row.dataset.slug = w.slug;
    row.setAttribute('role', 'option');
    row.setAttribute('aria-selected', w.slug === state.kbSelected ? 'true' : 'false');
    row.innerHTML = `<div class="kb-item-name">${esc(w.name || w.slug)}</div>
      <div class="kb-item-meta">${Number(w.vectorCount || 0)} 向量 · ${Number(w.threads || 0)} 会话</div>`;
    row.addEventListener('click', () => selectWorkspace(w.slug));
    list.append(row);
  }
}

function selectWorkspace(slug) {
  // No browser confirm(): WebView2 can suppress it silently. When the current workspace has
  // unsaved edits, first surface an inline confirmation; only a second explicit click switches.
  // Nothing is selected means nothing can be lost, so that case switches right away.
  if (state.kbDirty && state.kbSelected && slug !== state.kbSelected) {
    state.kbSwitchTarget = slug;
    renderKbList();
    renderKbDetail();
    return;
  }
  commitSelectWorkspace(slug);
}

function commitSelectWorkspace(slug) {
  state.kbSelected = slug;
  state.kbDraft = null;
  state.kbDirty = false;
  state.kbDeleteTarget = null;
  state.kbSwitchTarget = null;
  renderKbList();
  renderKbDetail();
  // 拉取详情以刷新设置字段；记录序号以丢弃迟到的旧详情响应。
  state.kbOpenSeq = newRequestId();
  post('anything.workspace.open', { slug, requestId: state.kbOpenSeq });
  // 成员视图跟着空间走：换一个空间，成员列表也要换。
  if (state.kbDocTab === 'documents' && state.kbDocView === 'members') {
    kbRefreshMembers();
  }
}

function createWorkspace() {
  const input = $('#kbNewName');
  const name = (input?.value || '').trim();
  if (!name) { showToast('请输入工作区名称'); input?.focus(); return; }
  input.value = '';
  post('anything.workspace.create', { name, requestId: newRequestId() });
}

/* ---------- 详情 / 设置 ---------- */
function currentWorkspace() {
  return state.kbWorkspaces.find(w => w.slug === state.kbSelected) || null;
}

function renderKbDetail() {
  const detail = $('#kbDetail');
  if (!detail) return;
  const w = currentWorkspace();
  if (!state.anything.ready) {
    detail.innerHTML = '<div class="empty-history">引擎就绪后，这里会显示所选空间的分块、检索与嵌入设置。</div>';
    return;
  }
  if (!w) {
    detail.innerHTML = `<div class="empty-history">从左侧选择一个工作区，或新建一个。</div>`;
    return;
  }
  if (state.kbDeleteTarget === w.slug) {
    renderKbDeleteConfirm(detail, w);
    return;
  }
  if (state.kbSwitchTarget) {
    renderKbSwitchConfirm(detail, w);
    return;
  }
  renderKbSettings(detail, w);
}

function renderKbSwitchConfirm(detail, w) {
  const target = state.kbWorkspaces.find(x => x.slug === state.kbSwitchTarget);
  const currentName = w ? (w.name || w.slug) : '当前未选中的空间';
  detail.innerHTML = `
    <div class="sect-title"><b>未保存的更改</b></div>
    <div class="ws-warn">
      当前工作区「${esc(currentName)}」有未保存的更改，切换到「${esc(target ? (target.name || target.slug) : state.kbSwitchTarget)}」将丢弃这些更改。
    </div>
    <div style="display:flex;gap:8px;margin-top:12px">
      <button class="btn danger" id="kbSwitchConfirm">丢弃并切换</button>
      <button class="btn" id="kbSwitchCancel">留在当前工作区</button>
    </div>`;
  $('#kbSwitchConfirm').addEventListener('click', () => {
    const next = state.kbSwitchTarget;
    state.kbSwitchTarget = null;
    if (next) commitSelectWorkspace(next);
  });
  $('#kbSwitchCancel').addEventListener('click', () => { state.kbSwitchTarget = null; renderKbList(); renderKbDetail(); });
}

function renderKbDeleteConfirm(detail, w) {
  detail.innerHTML = `
    <div class="sect-title"><b>删除工作区</b></div>
    <div class="ws-warn">
      将删除「${esc(w.name)}」及其<b>全部聊天记录与向量索引</b>（不删除全局文档库文件）。此操作不可恢复。
    </div>
    <div style="display:flex;gap:8px;margin-top:12px">
      <button class="btn danger" id="kbDeleteConfirm">确认删除</button>
      <button class="btn" id="kbDeleteCancel">取消</button>
    </div>`;
  $('#kbDeleteConfirm').addEventListener('click', () => {
    post('anything.workspace.delete', { slug: w.slug, requestId: newRequestId() });
    state.kbDeleteTarget = null;
  });
  $('#kbDeleteCancel').addEventListener('click', () => { state.kbDeleteTarget = null; renderKbDetail(); });
}

function renderKbSettings(detail, w) {
  if (!state.kbDraft || state.kbDraft.slug !== w.slug) {
    state.kbDraft = {
      slug: w.slug,
      name: w.name || '',
      openAiTemp: w.openAiTemp,
      openAiHistory: w.openAiHistory,
      openAiPrompt: w.openAiPrompt || '',
      chatMode: w.chatMode || 'chat',
      topN: w.topN ?? 4,
      similarityThreshold: w.similarityThreshold ?? 0.25,
      vectorSearchMode: w.vectorSearchMode || 'default',
      queryRefusalResponse: w.queryRefusalResponse || ''
    };
    state.kbDirty = false;
  }
  const d = state.kbDraft;
  const busy = state.kbBusy;
  detail.innerHTML = `
    <div class="sect-title" style="margin-top:0"><b>${esc(w.name)}</b><span>${esc(w.slug)} · ${Number(w.vectorCount || 0)} 向量</span></div>
    <div class="kb-actions">
      <button class="btn tiny" data-kbact="save" ${busy || !state.kbDirty ? 'disabled' : ''}>${busy ? '保存中…' : '保存'}</button>
      <button class="btn tiny" data-kbact="reset" ${state.kbDirty ? '' : 'disabled'}>重置</button>
      <button class="btn tiny danger" data-kbact="delete">删除</button>
    </div>
    <div class="field"><label>名称</label><input class="input" data-kbf="name" value="${esc(d.name)}" maxlength="120"></div>
    <div class="row2">
      <div class="field"><label>温度 openAiTemp</label><input class="input" data-kbf="openAiTemp" type="number" min="0" max="2" step="0.05" value="${d.openAiTemp ?? ''}"></div>
      <div class="field"><label>历史条数 openAiHistory</label><input class="input" data-kbf="openAiHistory" type="number" min="0" max="100" step="1" value="${d.openAiHistory ?? ''}"></div>
    </div>
    <div class="row2">
      <div class="field"><label>检索条数 topN</label><input class="input" data-kbf="topN" type="number" min="1" max="20" step="1" value="${d.topN}"></div>
      <div class="field"><label>相似度阈值</label><input class="input" data-kbf="similarityThreshold" type="number" min="0" max="1" step="0.01" value="${d.similarityThreshold}"></div>
    </div>
    <div class="field"><label>对话模式 chatMode</label><select class="input" data-kbf="chatMode">
      <option value="chat"${d.chatMode === 'chat' ? ' selected' : ''}>聊天（有历史）</option>
      <option value="query"${d.chatMode === 'query' ? ' selected' : ''}>查询（仅检索，无历史）</option>
    </select></div>
    <div class="field"><label>检索模式 vectorSearchMode</label><select class="input" data-kbf="vectorSearchMode">
      <option value="default"${d.vectorSearchMode === 'default' ? ' selected' : ''}>默认</option>
      <option value="rerank"${d.vectorSearchMode === 'rerank' ? ' selected' : ''}>重排</option>
    </select></div>
    <div class="field"><label>系统提示 openAiPrompt</label><textarea class="input" data-kbf="openAiPrompt" rows="3" placeholder="留空则使用应用默认">${esc(d.openAiPrompt)}</textarea></div>
    <div class="field"><label>拒绝回答 queryRefusalResponse</label><textarea class="input" data-kbf="queryRefusalResponse" rows="2" placeholder="检索无结果时的回复，留空使用默认">${esc(d.queryRefusalResponse)}</textarea></div>
    <div class="sect-title" style="margin-top:16px"><b>检索测试</b></div>
    <div class="field"><input class="input" id="kbQuery" placeholder="输入检索问题…"></div>
    <div style="margin-top:8px"><button class="btn tiny solid" id="kbSearchGo">检索</button></div>
    <pre class="logbox" id="kbOutput" style="margin-top:10px;display:none"></pre>`;

  // 事件委托：输入变化标脏，并实时刷新保存/重置按钮的可用态（避免 dirty 变了按钮还不动）。
  const markDirty = () => {
    if (state.kbDirty) return;
    state.kbDirty = true;
    const save = detail.querySelector('[data-kbact="save"]');
    const reset = detail.querySelector('[data-kbact="reset"]');
    if (save) save.disabled = state.kbBusy;
    if (reset) reset.disabled = false;
  };
  detail.querySelectorAll('[data-kbf]').forEach(node => {
    node.addEventListener('input', markDirty);
    node.addEventListener('change', markDirty);
  });
  detail.querySelectorAll('[data-kbact]').forEach(btn => {
    btn.addEventListener('click', () => kbAction(btn.dataset.kbact));
  });
  $('#kbSearchGo').addEventListener('click', () => kbAction('search'));
  $('#kbQuery').addEventListener('keydown', e => { if (e.key === 'Enter') kbAction('search'); });
}

function readKbDraft() {
  const d = state.kbDraft;
  if (!d) return null;
  const root = $('#kbDetail');
  const read = name => root.querySelector(`[data-kbf="${name}"]`)?.value ?? '';
  return {
    slug: d.slug,
    name: read('name'),
    openAiTemp: read('openAiTemp') === '' ? null : Number(read('openAiTemp')),
    openAiHistory: read('openAiHistory') === '' ? null : Number(read('openAiHistory')),
    openAiPrompt: read('openAiPrompt'),
    chatMode: read('chatMode'),
    topN: Number(read('topN')) || 4,
    similarityThreshold: Number(read('similarityThreshold')) || 0,
    vectorSearchMode: read('vectorSearchMode'),
    queryRefusalResponse: read('queryRefusalResponse')
  };
}

function kbAction(action) {
  const w = currentWorkspace();
  switch (action) {
    case 'save': {
      const settings = readKbDraft();
      if (!settings || !settings.name || !settings.name.trim()) { showToast('名称不能为空'); return; }
      state.kbBusy = true;
      state.kbSaveSeq = newRequestId();
      post('anything.workspace.update', { slug: settings.slug, settings, requestId: state.kbSaveSeq });
      return;
    }
    case 'reset':
      state.kbDraft = null;
      state.kbDirty = false;
      renderKbDetail();
      return;
    case 'delete':
      state.kbDeleteTarget = w ? w.slug : null;
      renderKbDetail();
      return;
    case 'search': {
      const query = $('#kbQuery')?.value?.trim() || '';
      if (!query) { showToast('请输入检索问题'); return; }
      state.kbSearchSeq = newRequestId();
      post('anything.search', { workspace: w ? w.slug : '', query, requestId: state.kbSearchSeq });
      return;
    }
  }
}

function kbOutput(text) {
  const box = $('#kbOutput');
  if (!box) return;
  box.style.display = 'block';
  box.textContent = typeof text === 'string' ? text : JSON.stringify(text, null, 2);
}
