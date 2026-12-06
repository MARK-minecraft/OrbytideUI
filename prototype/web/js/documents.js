'use strict';
/* ---------- 文档库与采集任务中心（Order 06） ---------- */

// 全局文档库与导入任务的状态。文档库与空间成员是两个视图，不混为一个列表。
state.kbDocs = [];        // 全局文档库条目 { name, location, title, url, size, type, published, embeddedIn }
state.kbFolders = [];     // 文件夹名
state.kbDocFolder = null; // 当前选中的文件夹，null 表示全部
state.kbDocSelected = []; // 勾选的文档 location
state.kbJobs = [];        // 导入任务
state.kbDocExtensions = []; // 引擎当前支持的扩展名（由引擎返回，不写死）
state.kbDocTab = 'spaces'; // spaces | documents
state.kbPickedFiles = []; // 用户通过系统对话框选择的文件
state.kbImportMode = 'file'; // file | link | text
state.kbDeleteTargets = null; // 等待二段确认删除的文档 location

// 双视图：library = 全局文档库，members = 当前知识空间的成员。
state.kbDocView = 'library';
state.kbDocSearch = '';
state.kbDocSort = 'name';
state.kbDocOffset = 0;
state.kbDocLimit = 50;
state.kbDocTotal = 0;
state.kbDocHasMore = false;
state.kbMembers = [];
state.kbMemberSlug = null;

// 重复检测：待用户处理的重复文件与逐个文件的处理方式。
state.kbDuplicates = null;
state.kbDuplicateChoices = {};

// 预览：宿主读出的文档正文与元数据。
state.kbPreview = null;

// 任务中心筛选：all | active | done | failed
state.kbJobFilter = 'all';

function kbDocRequestId() {
  return `kb-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
}

/* ---------- 渲染 ---------- */
function renderDocumentsTab() {
  const host = $('#kbDocPane');
  if (!host) return;
  const a = state.anything;
  const membersView = state.kbDocView === 'members';

  // 引擎没起来时，导入表单是死的：文档类型读不到、按钮全灰、
  // "支持的文档类型由本地引擎决定：正在读取…"永远转下去。按 ADR-0008，知识相关界面
  // 必须说清"未就绪 + 原因 + 重试"，不许留一个看起来能用、其实什么都不做的表单。
  if (!a.ready) {
    host.innerHTML = `
      <div class="kb-split">
        <section>
          ${kbEngineEmptyHtml()}
          <p class="kb-importnote">引擎未就绪时不能导入、也不能检索；已排队和被中断的任务仍会列在右侧。</p>
        </section>
        <aside>
          <div class="sect-title" style="margin-top:0"><b>任务中心</b></div>
          <div class="kb-jobs" id="kbJobList"></div>
        </aside>
      </div>`;
    host.querySelector('[data-kb-start]')?.addEventListener('click', () => post('anything.start'));
    host.querySelector('[data-kb-logs]')?.addEventListener('click', () => post('app.openLogs'));
    renderJobList();
    return;
  }

  host.innerHTML = `
    <div class="kb-split">
      <section>
        <div class="seg kb-viewseg">
          <button class="${membersView ? '' : 'on'}" data-kbview="library">文档库</button>
          <button class="${membersView ? 'on' : ''}" data-kbview="members">当前空间成员</button>
        </div>
        <div class="kb-embed" id="kbEmbed"><span class="hintline">正在读取向量模型…</span></div>
        <div class="kb-docbar">
          <input class="input" id="kbDocSearch" placeholder="搜索标题、作者、来源…" aria-label="搜索文档" value="${esc(state.kbDocSearch)}">
          <select class="input" id="kbDocSort" aria-label="排序方式">
            <option value="name"${state.kbDocSort === 'name' ? ' selected' : ''}>按标题</option>
            <option value="updated"${state.kbDocSort === 'updated' ? ' selected' : ''}>按时间</option>
            <option value="size"${state.kbDocSort === 'size' ? ' selected' : ''}>按大小</option>
            <option value="words"${state.kbDocSort === 'words' ? ' selected' : ''}>按字数</option>
          </select>
          <select class="input" id="kbDocFolder" aria-label="文件夹">
            <option value="">全部文件夹</option>
            ${(state.kbFolders || []).map(f => `<option value="${esc(f.name || '')}"${state.kbDocFolder === f.name ? ' selected' : ''}>${esc(f.name || '')}</option>`).join('')}
          </select>
        </div>
        <div class="kb-actions">
          <button class="btn tiny solid" id="kbPickFiles" ${a.ready ? '' : 'disabled'}>选择文件…</button>
          <button class="btn tiny" id="kbNewFolder" ${a.ready ? '' : 'disabled'}>新建文件夹</button>
          <button class="btn tiny" id="kbRefreshDocs" ${a.ready ? '' : 'disabled'}>刷新</button>
          <button class="btn tiny danger" id="kbDeleteDocs" ${a.ready ? '' : 'disabled'}>删除所选</button>
          <button class="btn tiny" id="kbRebuildIndex" ${a.ready ? '' : 'disabled'}>重建索引…</button>
        </div>
        <div class="kb-folders" id="kbFolders"></div>
        <div class="kb-rebuild" id="kbRebuildState" hidden></div>
        <div class="kb-selectall">
          <input type="checkbox" id="kbSelectAll" aria-label="全选文档">
          <span>全选</span>
          <span class="hintline" id="kbDocCount"></span>
          <span class="kb-pager">
            <button class="btn tiny" id="kbPrevPage" ${state.kbDocOffset > 0 ? '' : 'disabled'}>上一页</button>
            <button class="btn tiny" id="kbNextPage" ${state.kbDocHasMore ? '' : 'disabled'}>下一页</button>
          </span>
        </div>
        <div class="kb-doclist" id="kbDocList"></div>
      </section>
      <aside>
        <div class="sect-title" style="margin-top:0"><b>导入</b></div>
        <div class="seg" style="margin-bottom:9px">
          <button class="on" data-kbimp="file">文件</button>
          <button data-kbimp="link">链接</button>
          <button data-kbimp="text">文本</button>
        </div>
        <div class="kb-imp" id="kbImportBody"></div>
        <div class="sect-title" style="margin-top:16px"><b>任务中心</b></div>
        <div class="seg kb-jobfilter" style="margin-bottom:7px">
          <button class="${state.kbJobFilter === 'all' ? 'on' : ''}" data-kbjob="all">全部</button>
          <button class="${state.kbJobFilter === 'active' ? 'on' : ''}" data-kbjob="active">进行中</button>
          <button class="${state.kbJobFilter === 'done' ? 'on' : ''}" data-kbjob="done">已完成</button>
          <button class="${state.kbJobFilter === 'failed' ? 'on' : ''}" data-kbjob="failed">失败</button>
        </div>
        <div class="kb-actions" style="margin-bottom:6px">
          <button class="btn tiny" id="kbJobsClear">清理已完成</button>
        </div>
        <div class="kb-jobs" id="kbJobList"></div>
      </aside>
    </div>`;

  $('#kbPickFiles').addEventListener('click', () => post('anything.documents.pick', { requestId: kbDocRequestId() }));
  $('#kbRefreshDocs').addEventListener('click', kbRefreshDocuments);
  $('#kbNewFolder').addEventListener('click', kbNewFolder);
  $('#kbDeleteDocs').addEventListener('click', kbRequestDelete);
  $('#kbRebuildIndex').addEventListener('click', kbRebuildPlan);
  renderRebuildState();
  $('#kbSelectAll').addEventListener('change', e => {
    const locations = kbVisibleDocuments().map(doc => doc.location);
    state.kbDocSelected = e.target.checked
      ? Array.from(new Set([...state.kbDocSelected, ...locations]))
      : state.kbDocSelected.filter(item => !locations.includes(item));
    renderDocList();
  });
  $('#kbJobsClear').addEventListener('click', () => post('anything.jobs.clear', { requestId: kbDocRequestId() }));
  $('#kbPrevPage').addEventListener('click', () => {
    state.kbDocOffset = Math.max(0, state.kbDocOffset - state.kbDocLimit);
    kbRefreshDocuments();
  });
  $('#kbNextPage').addEventListener('click', () => {
    state.kbDocOffset = state.kbDocOffset + state.kbDocLimit;
    kbRefreshDocuments();
  });

  const search = $('#kbDocSearch');
  let searchTimer = null;
  search.addEventListener('input', () => {
    state.kbDocSearch = search.value || '';
    if (searchTimer) clearTimeout(searchTimer);
    // 搜索请求走宿主：每敲一个字都问一次上游会把本地引擎拖垮。
    searchTimer = setTimeout(() => {
      state.kbDocOffset = 0;
      kbRefreshDocuments();
    }, 220);
  });
  $('#kbDocSort').addEventListener('change', e => {
    state.kbDocSort = e.target.value || 'name';
    state.kbDocOffset = 0;
    kbRefreshDocuments();
  });
  $('#kbDocFolder').addEventListener('change', e => {
    state.kbDocFolder = e.target.value || null;
    state.kbDocOffset = 0;
    kbRefreshDocuments();
  });
  // 文件夹做成卡片：新建之后立刻能在列表里看见，点一下就进入，不用去下拉框里找。
  $('#kbFolders').addEventListener('click', event => {
    if (event.target.closest('[data-newfolder]')) { kbNewFolder(); return; }
    const card = event.target.closest('[data-folder]');
    if (!card) return;
    state.kbDocFolder = card.dataset.folder || null;
    state.kbDocOffset = 0;
    renderKbFolders();
    kbRefreshDocuments();
  });

  host.querySelectorAll('[data-kbview]').forEach(button => {
    button.addEventListener('click', () => {
      state.kbDocView = button.dataset.kbview;
      state.kbDocOffset = 0;
      state.kbDocSelected = [];
      if (state.kbDocView === 'members') kbRefreshMembers();
      else kbRefreshDocuments();
      renderDocumentsTab();
    });
  });
  host.querySelectorAll('[data-kbimp]').forEach(button => {
    button.addEventListener('click', () => {
      state.kbImportMode = button.dataset.kbimp;
      host.querySelectorAll('[data-kbimp]').forEach(b => b.classList.toggle('on', b === button));
      renderImportBody();
    });
  });
  host.querySelectorAll('[data-kbjob]').forEach(button => {
    button.addEventListener('click', () => {
      state.kbJobFilter = button.dataset.kbjob;
      host.querySelectorAll('[data-kbjob]').forEach(b => b.classList.toggle('on', b === button));
      renderJobList();
    });
  });

  renderDocList();
  renderKbFolders();
  renderKbEmbed();
  renderImportBody();
  renderJobList();
  if (state.kbDuplicates) renderDuplicateDialog();
  if (state.kbPreview) renderPreview();
}

/** 重新拉取当前视图的数据。 */
function kbRefreshDocuments() {
  post('anything.documents.list', {
    folder: state.kbDocFolder || '',
    search: state.kbDocSearch || '',
    sort: state.kbDocSort || 'name',
    offset: state.kbDocOffset || 0,
    limit: state.kbDocLimit || 50,
    requestId: kbDocRequestId()
  });
}

/** 拉取当前知识空间的成员文档。 */
function kbRefreshMembers() {
  if (!state.kbSelected) {
    state.kbMembers = [];
    renderDocList();
    showToast('请先在「知识空间」里选择一个空间');
    return;
  }
  state.kbMemberSlug = state.kbSelected;
  post('anything.documents.members', { slug: state.kbSelected, requestId: kbDocRequestId() });
}

/** 当前视图下可见的文档行。 */
function kbVisibleDocuments() {
  return state.kbDocView === 'members' ? (state.kbMembers || []) : (state.kbDocs || []);
}

function renderDocList() {
  const list = $('#kbDocList');
  if (!list) return;
  list.replaceChildren();

  const rows = kbVisibleDocuments();
  const count = $('#kbDocCount');
  if (count) {
    const total = state.kbDocView === 'members' ? rows.length : (state.kbDocTotal || rows.length);
    const from = rows.length ? (state.kbDocOffset || 0) + 1 : 0;
    const to = (state.kbDocOffset || 0) + rows.length;
    count.textContent = state.kbDocView === 'members'
      ? `${total} 个成员文档`
      : `共 ${total} 个文档${total ? `（显示 ${from}–${to}）` : ''}`;
  }

  // 翻页按钮的可用态跟着真实计数走，不能停在初始状态。
  const prev = $('#kbPrevPage');
  const next = $('#kbNextPage');
  if (prev) prev.disabled = (state.kbDocOffset || 0) <= 0;
  if (next) next.disabled = !state.kbDocHasMore;

  if (!state.anything.ready) {
    list.innerHTML = `<div class="kb-empty">${esc(kbStateLabel(state.anything))}</div>`;
    return;
  }
  if (!rows.length) {
    if (state.kbDocView === 'members') {
      list.innerHTML = '<div class="kb-empty"><b>这个空间还没有文档</b><span>先在这里勾选文档，再在「知识空间」里把它们加入这个空间。</span></div>';
      return;
    }
    if (state.kbDocSearch) {
      list.innerHTML = `<div class="kb-empty"><b>没有匹配「${esc(state.kbDocSearch)}」的文档</b><span>换个关键词，或清空搜索框。</span></div>`;
      return;
    }
    if (state.kbDocFolder) {
      list.innerHTML = `<div class="kb-empty"><b>「${esc(state.kbDocFolder)}」里还没有文档</b><span>选中左边的文档后可以移动到该文件夹；也可以直接往这个文件夹里导入。</span></div>`;
      return;
    }
    list.innerHTML = `<div class="kb-empty">
      <b>知识库还是空的</b>
      <span>知识库是你自己的资料：导入的文档会按段落切分、变成“向量”，回答时先在里面找依据，再把用到的段落标成 [1][2]。<br>
      导入是本地完成的，不会把文件上传到别处。</span>
      <button class="btn tiny solid" id="kbEmptyPick">选择文件…</button>
    </div>`;
    $('#kbEmptyPick')?.addEventListener('click', () => post('anything.documents.pick', { requestId: kbDocRequestId() }));
    return;
  }

  for (const doc of rows) {
    list.append(kbDocRow(doc));
  }
}

/**
 * 文件夹卡片。空文件夹也显示——刚建完的文件夹里什么都没有，以前它在文档树里根本不出现，
 * 用户看到的就是"点了新建，什么也没有发生"。
 */
function renderKbFolders() {
  const box = $('#kbFolders');
  if (!box) return;
  if (state.kbDocView === 'members') {
    box.hidden = true;
    box.replaceChildren();
    return;
  }
  box.hidden = false;
  const folders = state.kbFolders || [];
  const total = state.kbDocTotal || (state.kbDocs || []).length;
  const all = `<button type="button" class="kbf${state.kbDocFolder ? '' : ' on'}" data-folder=""><b>全部文档</b><span>${total} 篇</span></button>`;
  const cards = folders.map(folder => {
    const count = Number(folder.count) || 0;
    return `<button type="button" class="kbf${state.kbDocFolder === folder.name ? ' on' : ''}" data-folder="${esc(folder.name || '')}"><b>${esc(folder.name || '')}</b><span>${count ? `${count} 篇` : '空文件夹'}</span></button>`;
  }).join('');
  const add = '<button type="button" class="kbf new" data-newfolder><b>＋ 新建文件夹</b><span>把文档分组</span></button>';
  mount(box, all + cards + add);
}

/**
 * 「这个向量模型是哪来的」——知识库页最常被问到、也最容易答错的一行。
 * 数据来自宿主：provider / model / 本机权重路径 / 权重是否已下载，全是事实，不是推断。
 */
function renderKbEmbed() {
  const box = $('#kbEmbed');
  if (!box) return;
  const info = state.embedding;
  if (!info) {
    if (!box.dataset.asked) {
      box.dataset.asked = '1';
      post('settings.embedding');
    }
    return;
  }
  const providerName = { native: '内置向量模型', openai: 'OpenAI 官方', ollama: '本机 Ollama' }[info.provider] || info.provider;
  const ready = info.provider === 'native' ? !!info.modelPresent : true;
  const origin = info.provider === 'native'
    ? (info.modelPresent ? '随程序附带，权重已在本机' : '随程序附带，权重尚未下载')
    : info.provider === 'ollama'
      ? `由 ${info.baseUrl || '本机 Ollama'} 提供`
      : `由 ${info.baseUrl || 'OpenAI'} 提供`;
  box.innerHTML = `
    <i class="kb-embed-dot ${ready ? 'ok' : 'bad'}"></i>
    <b>${esc(providerName)} · ${esc(info.model || '')}</b>
    <span class="kb-embed-origin">${esc(origin)}</span>
    ${info.modelPath ? `<code class="kb-embed-path" title="${esc(info.modelPath)}">${esc(info.modelPath)}</code>` : ''}
    <button class="linkbtn" id="kbEmbedChange" title="在设置里更换向量模型">更换</button>`;
  $('#kbEmbedChange')?.addEventListener('click', () => openSettings('general'));
}

/** 一个文档行：勾选框 + 元数据 + 行内操作。 */
function kbDocRow(doc) {
  const row = document.createElement('div');
  row.className = 'kb-doc' + (state.kbDocSelected.includes(doc.location) ? ' sel' : '');

  const location = doc.location || '';
  const title = doc.title || doc.name || location;
  const size = doc.size ? ` · ${formatBytes(doc.size)}` : '';
  const words = doc.wordCount ? ` · ${doc.wordCount} 词` : '';
  const when = doc.published ? ` · ${esc(doc.published)}` : '';
  const embedded = (doc.embeddedIn || []).length
    ? ` · 已嵌入 ${doc.embeddedIn.length} 个空间`
    : '';
  const badges = [];
  if (doc.pinned) badges.push('已固定');
  if (doc.watched) badges.push('已监视');
  if (doc.cached) badges.push('已缓存');
  const badgeText = badges.length ? ` [${badges.join(' ')}]` : '';

  row.innerHTML = `<input type="checkbox" aria-label="选择文档" ${state.kbDocSelected.includes(location) ? 'checked' : ''}>
    <span class="nm" title="${esc(title)}">${esc(title)}</span>
    <span class="meta">${esc(location)}${esc(size)}${esc(words)}${esc(embedded)}${when}${esc(badgeText)}</span>`;

  const box = row.querySelector('input');
  box.addEventListener('change', () => {
    if (box.checked) {
      if (!state.kbDocSelected.includes(location)) state.kbDocSelected.push(location);
    } else {
      state.kbDocSelected = state.kbDocSelected.filter(item => item !== location);
    }
    row.classList.toggle('sel', box.checked);
  });

  const actions = document.createElement('span');
  actions.className = 'kb-docacts';
  const preview = document.createElement('button');
  preview.className = 'btn tiny';
  preview.textContent = '预览';
  preview.addEventListener('click', () => post('anything.documents.preview', { location, requestId: kbDocRequestId() }));
  actions.append(preview);

  if (state.kbDocView === 'members' && state.kbSelected) {
    const remove = document.createElement('button');
    remove.className = 'btn tiny';
    remove.textContent = '移出空间';
    remove.addEventListener('click', () => post('anything.documents.embed', {
      slug: state.kbSelected,
      adds: [],
      deletes: [location],
      requestId: kbDocRequestId()
    }));
    actions.append(remove);
  }
  row.append(actions);
  return row;
}

function formatBytes(bytes) {
  const value = Number(bytes) || 0;
  if (value < 1024) return `${value} B`;
  if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} KB`;
  return `${(value / 1024 / 1024).toFixed(1)} MB`;
}

/* ---------- 导入面板 ---------- */
function renderImportBody() {
  const body = $('#kbImportBody');
  if (!body) return;
  const mode = state.kbImportMode;
  const target = state.kbSelected ? state.kbSelected : '';

  if (mode === 'file') {
    body.innerHTML = `
      <div class="kb-importnote">支持的文件类型由本地引擎决定：${state.kbDocExtensions.length ? esc(state.kbDocExtensions.join(' ')) : '正在读取…'}</div>
      <div class="kb-importnote">${state.kbPickedFiles.length ? esc(state.kbPickedFiles.join('\n')) : '尚未选择文件。'}</div>
      <button class="btn tiny solid" id="kbDoImportFiles" ${state.kbPickedFiles.length && state.anything.ready ? '' : 'disabled'}>导入到文档库${target ? ' 并嵌入当前空间' : ''}</button>`;
    const button = $('#kbDoImportFiles');
    if (button) button.addEventListener('click', kbDoImportFiles);
    return;
  }

  if (mode === 'link') {
    body.innerHTML = `
      <input class="input" id="kbLinkUrl" placeholder="https://example.com/page" aria-label="链接地址">
      <div class="kb-importnote">只支持 http 与 https；默认不采集本机与内网地址。</div>
      <button class="btn tiny solid" id="kbDoImportLink" ${state.anything.ready ? '' : 'disabled'}>采集链接</button>`;
    const button = $('#kbDoImportLink');
    if (button) button.addEventListener('click', kbDoImportLink);
    return;
  }

  body.innerHTML = `
    <input class="input" id="kbTextTitle" placeholder="标题（必填）" aria-label="文本标题" maxlength="200">
    <textarea class="input" id="kbTextBody" rows="6" placeholder="粘贴文本内容" aria-label="文本内容"></textarea>
    <button class="btn tiny solid" id="kbDoImportText" ${state.anything.ready ? '' : 'disabled'}>写入文档库</button>`;
  const button = $('#kbDoImportText');
  if (button) button.addEventListener('click', kbDoImportText);
}

function kbDoImportFiles() {
  if (!state.kbPickedFiles.length) { showToast('请先选择文件'); return; }
  const files = state.kbPickedFiles.slice();
  // 先问宿主有没有重复：上游完全没有重复检测，重复导入会产生两份文档和两份向量。
  post('anything.documents.duplicates', { files, requestId: kbDocRequestId() });
}

function kbDoImportLink() {
  const link = ($('#kbLinkUrl')?.value || '').trim();
  if (!link) { showToast('请输入链接'); return; }
  post('anything.documents.importLink', {
    link,
    workspaces: state.kbSelected ? [state.kbSelected] : [],
    metadata: {},
    requestId: kbDocRequestId()
  });
}

function kbDoImportText() {
  const title = ($('#kbTextTitle')?.value || '').trim();
  const text = $('#kbTextBody')?.value || '';
  if (!title) { showToast('请输入标题'); return; }
  if (!text.trim()) { showToast('请输入文本内容'); return; }
  post('anything.documents.importText', {
    title,
    text,
    workspaces: state.kbSelected ? [state.kbSelected] : [],
    metadata: {},
    requestId: kbDocRequestId()
  });
}

/* ---------- 重复文件处理 ---------- */

/**
 * 展示重复文件对话框。宿主已经算好了内容哈希，这里只负责让用户决定：
 * 跳过、保留副本，还是把已有文档重新嵌入目标空间。
 */
function renderDuplicateDialog() {
  const host = $('#kbDocPane');
  if (!host) return;

  // 先清掉旧的对话框：没有待处理的重复时，它必须消失。
  const stale = host.querySelector('#kbDuplicateDialog');
  if (stale) stale.remove();
  if (!state.kbDuplicates) return;

  const duplicates = (state.kbDuplicates || []).filter(item => item.isDuplicate);
  const box = document.createElement('div');
  box.className = 'kb-modal';
  box.id = 'kbDuplicateDialog';
  box.innerHTML = `
    <div class="kb-modal-card">
      <div class="kb-modal-title">发现重复文档</div>
      <div class="kb-modal-body">
        <div class="kb-importnote">下列文件与文档库中已有内容重复。逐个选择处理方式后继续导入。</div>
        <div class="kb-dup-list">
          ${duplicates.map(item => `
            <div class="kb-dup" data-path="${esc(item.path || '')}">
              <div class="kb-dup-name">${esc(item.name || item.path || '')}</div>
              <div class="kb-dup-reason">${esc(item.reason || '内容重复')}${item.existingTitle ? ` · 已有：${esc(item.existingTitle)}` : ''}</div>
              <select class="input kb-dup-choice" aria-label="重复文件处理方式">
                <option value="skip"${(state.kbDuplicateChoices[item.path] || 'skip') === 'skip' ? ' selected' : ''}>跳过</option>
                <option value="keep"${state.kbDuplicateChoices[item.path] === 'keep' ? ' selected' : ''}>保留副本</option>
                <option value="reembed"${state.kbDuplicateChoices[item.path] === 'reembed' ? ' selected' : ''}>重新嵌入</option>
              </select>
            </div>`).join('')}
        </div>
      </div>
      <div class="kb-modal-foot">
        <button class="btn tiny solid" id="kbDupConfirm">按所选方式导入</button>
        <button class="btn tiny" id="kbDupCancel">取消导入</button>
      </div>
    </div>`;

  host.append(box);
  box.querySelectorAll('.kb-dup-choice').forEach(select => {
    select.addEventListener('change', () => {
      const path = select.closest('.kb-dup')?.dataset.path;
      if (path) state.kbDuplicateChoices[path] = select.value;
    });
  });
  box.querySelector('#kbDupConfirm').addEventListener('click', kbConfirmDuplicates);
  box.querySelector('#kbDupCancel').addEventListener('click', () => {
    state.kbDuplicates = null;
    state.kbDuplicateChoices = {};
    state.kbPickedFiles = [];
    renderDuplicateDialog();
    renderImportBody();
  });
}

/**
 * 按用户的逐个选择发起导入。重复文件与非重复文件分开发送，因为宿主对
 * “跳过 / 保留副本 / 重新嵌入”三种处理方式有不同的执行路径。
 */
function kbConfirmDuplicates() {
  const candidates = (state.kbDuplicates || []).filter(item => item.isDuplicate);
  const fresh = (state.kbDuplicates || []).filter(item => !item.isDuplicate);
  const workspaces = state.kbSelected ? [state.kbSelected] : [];
  const folder = state.kbDocFolder || '';

  const groups = { skip: [], keep: [], reembed: [] };
  for (const item of candidates) {
    const choice = state.kbDuplicateChoices[item.path] || 'skip';
    groups[choice].push(item.path);
  }
  // 非重复文件与「保留副本」的文件走同一条路径：照常上传。
  groups.keep.push(...fresh.map(item => item.path));

  let sent = 0;
  for (const [policy, files] of Object.entries(groups)) {
    if (!files.length) continue;
    sent++;
    post('anything.documents.import', {
      files,
      workspaces,
      folder,
      metadata: {},
      duplicatePolicy: policy,
      requestId: kbDocRequestId()
    });
  }

  state.kbDuplicates = null;
  state.kbDuplicateChoices = {};
  state.kbPickedFiles = [];
  renderDuplicateDialog();
  renderImportBody();
  if (!sent) showToast('没有可导入的文件。');
}

/* ---------- 文档预览 ---------- */

/**
 * 显示宿主读出的预览。宿主只给正文与元数据，绝不给页面可自行打开的路径；
 * 「在系统默认应用中打开原文件」必须由用户点，宿主收到命令后才启动进程。
 */
function renderPreview() {
  const host = $('#kbDocPane');
  if (!host || !state.kbPreview) return;

  const existing = host.querySelector('#kbPreviewDialog');
  if (existing) existing.remove();

  const preview = state.kbPreview;
  const meta = [];
  if (preview.docAuthor) meta.push(`作者：${preview.docAuthor}`);
  if (preview.description) meta.push(`描述：${preview.description}`);
  if (preview.docSource) meta.push(`来源：${preview.docSource}`);
  if (preview.published) meta.push(`时间：${preview.published}`);
  if (preview.wordCount) meta.push(`${preview.wordCount} 词`);
  if (preview.tokenCountEstimate) meta.push(`约 ${preview.tokenCountEstimate} token`);
  if (preview.url) meta.push(`原始地址：${preview.url}`);

  const box = document.createElement('div');
  box.className = 'kb-modal';
  box.id = 'kbPreviewDialog';
  box.innerHTML = `
    <div class="kb-modal-card">
      <div class="kb-modal-title">${esc(preview.title || preview.location || '文档预览')}</div>
      <div class="kb-modal-body">
        ${meta.length ? `<div class="kb-preview-meta">${meta.map(line => `<div>${esc(line)}</div>`).join('')}</div>` : ''}
        ${preview.truncated ? '<div class="kb-importnote">正文过长，仅显示前一部分。</div>' : ''}
        <pre class="kb-preview-text">${esc(preview.text || '（该文档没有可显示的正文）')}</pre>
      </div>
      <div class="kb-modal-foot">
        ${preview.canOpenOriginal ? '<button class="btn tiny" id="kbOpenOriginal">在系统默认应用中打开原文件</button>' : ''}
        <button class="btn tiny solid" id="kbPreviewClose">关闭</button>
      </div>
    </div>`;

  host.append(box);
  const close = box.querySelector('#kbPreviewClose');
  if (close) close.addEventListener('click', () => { state.kbPreview = null; renderPreview(); });
  const open = box.querySelector('#kbOpenOriginal');
  if (open) open.addEventListener('click', () => post('anything.documents.open', { location: preview.location, requestId: kbDocRequestId() }));
}

/* ---------- 删除（两段确认） ---------- */
function kbRequestDelete() {
  if (!state.kbDocSelected.length) { showToast('请先选择要删除的文档'); return; }
  state.kbDeleteTargets = state.kbDocSelected.slice();
  renderDocList();
  showKbDeleteConfirm();
}

function showKbDeleteConfirm() {
  const list = $('#kbDocList');
  if (!list) return;
  const targets = state.kbDeleteTargets || [];
  if (!targets.length) return;

  const banner = document.createElement('div');
  banner.className = 'kb-warn';
  banner.innerHTML = `将永久删除 <b>${targets.length}</b> 个文档及其向量索引（此操作不可恢复，聊天记录不受影响）。
    <div style="display:flex;gap:6px;margin-top:9px">
      <button class="btn tiny danger" id="kbConfirmDeleteDocs">确认删除</button>
      <button class="btn tiny" id="kbCancelDeleteDocs">取消</button>
    </div>`;
  list.prepend(banner);
  banner.querySelector('#kbConfirmDeleteDocs').addEventListener('click', kbConfirmDeleteDocs);
  banner.querySelector('#kbCancelDeleteDocs').addEventListener('click', () => {
    state.kbDeleteTargets = null;
    renderDocList();
  });
}

function kbConfirmDeleteDocs() {
  const targets = state.kbDeleteTargets || [];
  if (!targets.length) return;
  post('anything.documents.delete', { locations: targets, requestId: kbDocRequestId() });
  state.kbDeleteTargets = null;
  state.kbDocSelected = [];
  renderDocList();
}

/* ---------- 文件夹 ---------- */
function kbNewFolder() {
  // 不使用浏览器 prompt（WebView2 可能静默处理），改用页面内输入框。
  const existing = $('#kbFolderInput');
  if (existing) { existing.focus(); return; }
  const host = $('#kbDocPane');
  if (!host) return;
  const box = document.createElement('input');
  box.className = 'input';
  box.id = 'kbFolderInput';
  box.placeholder = '新文件夹名称';
  box.setAttribute('aria-label', '新文件夹名称');
  box.maxLength = 80;
  const row = document.createElement('div');
  row.className = 'row';
  row.style.marginTop = '9px';
  const create = document.createElement('button');
  create.className = 'btn tiny solid';
  create.textContent = '创建';
  const cancel = document.createElement('button');
  cancel.className = 'btn tiny';
  cancel.textContent = '取消';
  row.append(box, create, cancel);
  host.querySelector('.kb-split > section').prepend(row);
  box.focus();

  const submit = () => {
    const value = box.value.trim();
    row.remove();
    if (!value) return;
    post('anything.documents.createFolder', { name: value, requestId: kbDocRequestId() });
  };
  create.addEventListener('click', submit);
  cancel.addEventListener('click', () => row.remove());
  box.addEventListener('keydown', e => { if (e.key === 'Enter') submit(); if (e.key === 'Escape') row.remove(); });
}

/* ---------- 任务中心 ---------- */
function kbFilteredJobs() {
  const jobs = state.kbJobs || [];
  switch (state.kbJobFilter) {
    case 'active': return jobs.filter(job => job.isActive);
    case 'done': return jobs.filter(job => job.state === 'Completed');
    case 'failed': return jobs.filter(job => ['Failed', 'PartiallyFailed', 'Cancelled', 'Interrupted'].includes(job.state));
    default: return jobs;
  }
}

function renderJobList() {
  const list = $('#kbJobList');
  if (!list) return;
  list.replaceChildren();

  const jobs = kbFilteredJobs();
  if (!jobs.length) {
    const all = (state.kbJobs || []).length;
    list.innerHTML = `<div class="kb-empty">${all ? '这个筛选下没有任务。' : '还没有导入任务。'}</div>`;
    return;
  }

  for (const job of jobs) {
    const card = document.createElement('div');
    card.className = 'kb-job';
    const stateClass = job.state === 'Completed' ? 'ok'
      : (job.state === 'Failed' || job.state === 'PartiallyFailed' || job.state === 'Interrupted') ? 'bad'
        : (job.isActive ? 'busy' : '');
    const label = kbJobLabel(job);
    const source = job.kind === 'file' ? (job.source || '').split(/[\\/]/).pop() : (job.source || '');
    const attempt = job.attempts ? ` · 第 ${job.attempts + 1} 次` : '';
    card.innerHTML = `<div class="jh"><b>${esc(source || job.jobId)}</b><span class="st ${stateClass}">${esc(label)}</span></div>
      <div class="msg">${esc(job.message || '')}${esc(attempt)}</div>`;

    if (job.error) {
      const err = document.createElement('details');
      err.className = 'kb-joberr';
      const summary = document.createElement('summary');
      summary.textContent = '查看错误详情';
      const body = document.createElement('div');
      body.className = 'err';
      body.textContent = job.error;
      err.append(summary, body);
      card.append(err);
    }

    const actions = document.createElement('div');
    actions.className = 'ja';
    if (job.canRetry) {
      const retry = document.createElement('button');
      retry.className = 'btn tiny';
      retry.textContent = '重试';
      retry.addEventListener('click', () => post('anything.jobs.retry', { jobId: job.jobId, requestId: kbDocRequestId() }));
      actions.append(retry);
    }
    if (job.isActive) {
      const cancel = document.createElement('button');
      cancel.className = 'btn tiny';
      cancel.textContent = '取消';
      cancel.addEventListener('click', () => post('anything.jobs.cancel', { jobId: job.jobId, requestId: kbDocRequestId() }));
      actions.append(cancel);
    }
    if (actions.childNodes.length) card.append(actions);
    list.append(card);
  }
}

function kbJobLabel(job) {
  switch (job.state) {
    case 'Queued': return '排队';
    case 'Uploading': return '上传中';
    case 'Parsing': return '解析中';
    case 'Embedding': return '嵌入中';
    case 'Completed': return '已完成';
    case 'PartiallyFailed': return '部分失败';
    case 'Failed': return '失败';
    case 'Cancelling': return '取消中';
    case 'Cancelled': return '已取消';
    case 'Interrupted': return '已中断';
    default: return job.state || '';
  }
}

/* ---- 重建索引（07）：先给计划，用户点头才动向量 ----

   为什么不是一个"重建"按钮直接干活：换模型/换分块之后的全量重建会先清掉旧向量，
   中途失败的空间会短暂处于"有文档、没向量"的状态。用户有权先看见"为什么重建、
   要动几篇、大概是几批"，再决定。 */
function kbRebuildPlan() {
  const slug = state.kbSelected;
  if (!slug) { showToast('请先选择一个知识空间。'); return; }
  state.kbRebuild = { state: 'planning', slug };
  renderRebuildState();
  post('anything.embedding.plan', { slug, requestId: kbDocRequestId() });
}

function kbRebuildRun(force) {
  const slug = state.kbSelected;
  if (!slug) return;
  state.kbRebuild = { state: 'running', slug, progress: '准备中…' };
  renderRebuildState();
  post('anything.embedding.rebuild', { slug, force: !!force, requestId: kbDocRequestId() });
}

/** 宿主回答了计划或结果。迟到的响应（用户已经切了空间）直接丢掉。 */
function kbOnRebuild(payload) {
  if (payload.slug && state.kbSelected && payload.slug !== state.kbSelected) return;
  state.kbRebuild = payload;
  renderRebuildState();
}

/** 上游是一次同步调用，给不出逐篇进度；这三句已经是全部能诚实说的话。 */
function kbOnRebuildProgress(payload) {
  if (payload.slug && state.kbSelected && payload.slug !== state.kbSelected) return;
  if (!state.kbRebuild) state.kbRebuild = { slug: payload.slug };
  state.kbRebuild.state = 'running';
  state.kbRebuild.progress = payload.message || '';
  renderRebuildState();
}

function renderRebuildState() {
  const box = $('#kbRebuildState');
  if (!box) return;
  const info = state.kbRebuild;
  if (!info) { box.hidden = true; box.innerHTML = ''; return; }
  box.hidden = false;

  const labels = { None: '无需重建', Full: '整库重建', Incremental: '增量补嵌' };
  let body = '';

  if (info.state === 'planning') {
    body = '<div class="hintline">正在比较当前嵌入配置与上次记录…</div>';
  } else if (info.state === 'running') {
    body = `<div class="hintline">${esc(info.progress || '正在重建…')}　重建期间请不要关闭知识引擎。</div>`;
  } else if (info.state === 'error') {
    body = `<div class="hintline kb-warn">${esc(info.error || '重建没能完成')}</div>
      <div class="kb-rebuild-actions"><button class="btn tiny" data-kbrebuild="plan">重新检查</button></div>`;
  } else if (info.state === 'done') {
    const delta = (info.after ?? 0) - (info.before ?? 0);
    body = `<div class="hintline" style="line-height:1.7">${esc(info.message || info.explanation || '重建完成')}</div>
      <div class="hintline" style="margin-top:6px">向量 ${info.before ?? 0} → ${info.after ?? 0}${delta > 0 ? `（+${delta}）` : ''}</div>
      <div class="kb-rebuild-actions"><button class="btn tiny" data-kbrebuild="plan">重新检查</button></div>`;
  } else {
    const none = (info.mode || 'None') === 'None';
    body = `<div class="hintline" style="line-height:1.7">${esc(info.explanation || '')}</div>
      <div class="hintline" style="margin-top:6px">${esc(info.provider || '')} · ${esc(info.model || '')} · 当前 ${info.vectorCount ?? 0} 个向量${info.recorded ? ` · 上次记录 ${info.recorded.vectorCount} 个` : ' · 还没有基线记录'}</div>
      <div class="kb-rebuild-actions">
        ${none
          ? '<button class="btn tiny" data-kbrebuild="force">仍然整库重建</button>'
          : `<button class="btn tiny solid" data-kbrebuild="run">开始重建（共 ${info.documents ?? 0} 篇）</button>`}
        <button class="btn tiny" data-kbrebuild="cancel">取消</button>
      </div>`;
  }

  box.innerHTML = `<div class="kb-rebuild-card">
      <div class="kb-rebuild-head">${esc(labels[info.mode || 'None'] || '重建索引')}</div>
      ${body}
    </div>`;

  box.querySelectorAll('[data-kbrebuild]').forEach(button => button.addEventListener('click', () => {
    const what = button.getAttribute('data-kbrebuild');
    if (what === 'cancel') { state.kbRebuild = null; renderRebuildState(); return; }
    if (what === 'plan') { kbRebuildPlan(); return; }
    kbRebuildRun(what === 'force');
  }));
}
