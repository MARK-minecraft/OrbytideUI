'use strict';
/* ---------- 历史 ---------- */
// W2-4: the sidebar is driven by the session index. Search is answered by the shell
// ('history.search'); every request carries a token so a slow reply for "你" can never
// overwrite the list for "你好".
let showArchived = false;
let searchSeq = 0;
let searchTimer = null;
let openSessionMenu = null;
let lastHistory = { items: [], activeId: null };

function closeSessionMenu() {
  if (openSessionMenu) { openSessionMenu.remove(); openSessionMenu = null; }
  document.querySelectorAll('.session.menu-open').forEach(row => row.classList.remove('menu-open'));
}

function sessionPost(type, payload) { closeSessionMenu(); post(type, payload); }

function buildSessionRow(item, activeId) {
  const row = document.createElement('div');
  row.className = `session${item.id === activeId ? ' active' : ''}${item.archived ? ' archived' : ''}`;
  row.setAttribute('role', 'button');
  row.tabIndex = 0;
  row.dataset.sessionId = item.id;
  row.title = item.title || '新对话';
  const title = document.createElement('span');
  title.className = 'stitle';
  title.textContent = item.title || '新对话';
  const more = document.createElement('button');
  more.type = 'button';
  more.className = 'more';
  more.textContent = '⋯';
  more.title = '重命名 / 归档 / 删除';
  more.dataset.sessionMenu = item.id;
  more.addEventListener('click', event => {
    event.stopPropagation();
    toggleSessionMenu(row, item);
  });
  row.append(title, more);
  row.addEventListener('click', () => post('conversation.open', { id: item.id }));
  row.addEventListener('keydown', event => {
    // Keys typed into the inline rename box bubble up here; only the row itself opens.
    if (event.target !== row) return;
    if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); post('conversation.open', { id: item.id }); }
  });
  return row;
}

function startSessionRename(row, item) {
  const input = document.createElement('input');
  input.className = 'session-rename';
  input.type = 'text';
  input.maxLength = 80;
  input.value = item.title || '';
  input.setAttribute('aria-label', '对话名称');
  row.replaceChildren(input);
  input.focus();
  input.select();
  let finished = false;
  const commit = keep => {
    if (finished) return;
    finished = true;
    const value = input.value.trim();
    if (keep && value && value !== item.title) post('conversation.rename', { id: item.id, title: value });
    else {
      if (keep && !value) showToast('对话名称不能为空');
      renderHistory(lastHistory.items, lastHistory.activeId);
    }
  };
  input.addEventListener('click', event => event.stopPropagation());
  input.addEventListener('keydown', event => {
    if (event.key === 'Enter') { event.preventDefault(); commit(true); }
    else if (event.key === 'Escape') { event.preventDefault(); commit(false); }
  });
  input.addEventListener('blur', () => commit(true));
}

function toggleSessionMenu(row, item) {
  if (openSessionMenu && openSessionMenu.dataset.for === item.id) { closeSessionMenu(); return; }
  closeSessionMenu();
  const menu = document.createElement('div');
  menu.className = 'session-menu';
  menu.dataset.for = item.id;
  menu.setAttribute('role', 'menu');

  const rename = document.createElement('button');
  rename.type = 'button';
  rename.dataset.sessionAction = 'rename';
  rename.textContent = '重命名';
  rename.addEventListener('click', event => {
    event.stopPropagation();
    closeSessionMenu();
    startSessionRename(row, item);
  });

  const archive = document.createElement('button');
  archive.type = 'button';
  archive.dataset.sessionAction = 'archive';
  archive.textContent = item.archived ? '取消归档' : '归档';
  archive.addEventListener('click', event => {
    event.stopPropagation();
    sessionPost('conversation.archive', { id: item.id, archived: !item.archived });
  });

  const remove = document.createElement('button');
  remove.type = 'button';
  remove.className = 'danger';
  remove.dataset.sessionAction = 'delete';
  remove.textContent = '删除';
  // Two clicks, in place: no browser confirm(), which WebView2 can suppress silently.
  remove.addEventListener('click', event => {
    event.stopPropagation();
    menu.replaceChildren();
    const warning = document.createElement('div');
    warning.className = 'hintline';
    warning.style.padding = '4px 8px';
    warning.textContent = '删除后可在回收站保留 7 天';
    const confirmDelete = document.createElement('button');
    confirmDelete.type = 'button';
    confirmDelete.className = 'danger';
    confirmDelete.dataset.sessionAction = 'delete-confirm';
    confirmDelete.textContent = '确认删除';
    confirmDelete.addEventListener('click', clickEvent => {
      clickEvent.stopPropagation();
      sessionPost('conversation.delete', { id: item.id });
    });
    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.textContent = '取消';
    cancel.addEventListener('click', clickEvent => { clickEvent.stopPropagation(); closeSessionMenu(); });
    menu.append(warning, confirmDelete, cancel);
  });

  menu.append(rename, archive, remove);
  // The row itself opens the conversation; nothing inside the menu may fall through to it.
  menu.addEventListener('click', clickEvent => clickEvent.stopPropagation());
  row.classList.add('menu-open');
  row.append(menu);
  openSessionMenu = menu;
}

function renderHistory(items, activeId) {
  const list = $('#sessionList');
  lastHistory = { items: items || [], activeId: activeId ?? null };
  state.activeId = activeId ?? null;
  closeSessionMenu();
  list.replaceChildren();
  if (!items || !items.length) {
    list.innerHTML = `<div class="empty-history">${state.sessionQuery ? '没有匹配的对话' : '还没有保存的对话'}</div>`;
    return;
  }
  let shown = 0;
  for (const item of items) {
    if (item.archived && !showArchived) continue;
    list.append(buildSessionRow(item, activeId));
    shown++;
  }
  if (!shown) {
    list.innerHTML = `<div class="empty-history">${items.length ? '已归档的对话在这里隐藏，点上方“归档”查看' : '没有匹配的对话'}</div>`;
  }
}

function requestSessionSearch() {
  const query = $('#sessionSearch').value.trim();
  state.sessionQuery = query;
  const requestId = `s${++searchSeq}`;
  post('conversation.search', { requestId, query, includeArchived: showArchived });
}

document.addEventListener('click', event => {
  if (openSessionMenu && !openSessionMenu.contains(event.target)) closeSessionMenu();
});
