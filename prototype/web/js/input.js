'use strict';
/* ---------- 输入与快捷键 ---------- */
function submit(textarea) {
  const text = textarea.value.trim();
  if (!text && !pendingAttachments.length) return;
  const command = /^\/([a-z][\w-]*)(?:\s+([\s\S]*))?$/i.exec(text);
  const known = command && slashCommands.find(item => item.name === `/${command[1].toLowerCase()}`);
  if (known) { runSlashCommand(known.id, (command[2] || '').trim()); return; }
  if (requestId) {
    // 生成中再按发送有两种合理的期待：排队等它说完，或者打断它立刻说。
    // 这是「通用设置 · 繁忙时的发送行为」，两种都不会把这条输入吞掉。
    // 排队的这条要看得见（输入框上方一行），能改、能立刻发、能撤。
    queuedSendText = text;
    renderQueueBar();
    if (state.prefs.busySend === 'interrupt') {
      post('chat.cancel', { requestId });
      showToast('正在停止上一条，停止后自动发送');
    }
    return;
  }
  if (pendingAttachments.some(item => item.status === 'busy')) { showToast('附件还在上传，请稍等'); return; }
  requestId = `req-${Date.now()}-${Math.random().toString(16).slice(2)}`;
  const sentMode = effectiveMode();
  const rag = ragMode();
  post('chat.send', {
    text,
    requestId,
    mode: sentMode,
    rag,
    workspace: rag === 'off' ? '' : ragWorkspaceSlug(),
    attachmentIds: pendingAttachments.map(item => item.id)
  });
  if (searchRequested) setSearch(false, false);
}
$('#heroComposer').addEventListener('submit', event => { event.preventDefault(); submit($('#heroInput')); });
// 生成中那颗按钮是「停止」：先把表单提交拦下来，再去取消，否则会被当成又发了一条。
$('#heroComposer').addEventListener('click', event => {
  const button = event.target.closest('.send');
  if (!button || !requestId) return;
  event.preventDefault();
  post('chat.cancel', { requestId });
  showToast('正在停止生成…');
});
$('#heroInput').addEventListener('keydown', event => {
  const menu = $('#slashMenu');
  if (!menu.hidden && slashItems.length) {
    if (event.key === 'ArrowDown') { event.preventDefault(); slashIndex = (slashIndex + 1) % slashItems.length; renderSlash(); return; }
    if (event.key === 'ArrowUp') { event.preventDefault(); slashIndex = (slashIndex - 1 + slashItems.length) % slashItems.length; renderSlash(); return; }
    if (event.key === 'Tab' || (event.key === 'Enter' && !event.shiftKey)) { event.preventDefault(); runSlashCommand(slashItems[slashIndex].id); return; }
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); hideSlash(); return; }
  }
  if (event.key === 'Enter' && !event.shiftKey) { event.preventDefault(); submit($('#heroInput')); }
});
$('#heroInput').addEventListener('input', () => { slashIndex = 0; renderSlash(); });
$('#heroInput').addEventListener('blur', () => window.setTimeout(hideSlash, 120));
$('#newChat').addEventListener('click', () => post('conversation.new'));
// Session search: debounce keystrokes, but let Enter and Esc answer immediately.
$('#sessionSearch').addEventListener('input', () => {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(requestSessionSearch, 180);
});
$('#sessionSearch').addEventListener('keydown', event => {
  if (event.key === 'Enter') { event.preventDefault(); clearTimeout(searchTimer); requestSessionSearch(); }
  else if (event.key === 'Escape') {
    event.preventDefault();
    $('#sessionSearch').value = '';
    clearTimeout(searchTimer);
    requestSessionSearch();
  }
});
$('#archivedToggle').addEventListener('click', () => {
  showArchived = !showArchived;
  $('#archivedToggle').classList.toggle('on', showArchived);
  $('#archivedToggle').title = showArchived ? '隐藏已归档的对话' : '显示已归档的对话（归档不删除）';
  requestSessionSearch();
});
$('#vaultBtn').addEventListener('click', () => setVaultMode(state.vault === 'unlock' ? 'unlock' : 'setup'));
$('#vaultLater').addEventListener('click', () => { $('#vaultScrim').hidden = true; });
$('#vaultScrim').addEventListener('click', event => { if (event.target === $('#vaultScrim')) $('#vaultScrim').hidden = true; });
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && !$('#vaultScrim').hidden) $('#vaultScrim').hidden = true;
}, true);
$$('#modeSeg button').forEach(button => button.addEventListener('click', () => setMode(button.dataset.mode)));
$('#searchBtn').addEventListener('click', () => setSearch(!searchRequested));
$('#ragBtn').addEventListener('click', cycleRagMode);
$('#ragWorkspace').addEventListener('change', event => {
  state.ragWorkspace = event.target.value;
  try { localStorage.setItem('orbytide.ragWorkspace', state.ragWorkspace); } catch { /* 忽略 */ }
});
try {
  state.ragMode = localStorage.getItem('orbytide.ragMode') || 'off';
  state.ragWorkspace = localStorage.getItem('orbytide.ragWorkspace') || '';
} catch { /* 隐私模式忽略 */ }
$$('#pageTabs button').forEach(button => button.addEventListener('click', () => setPage(button.dataset.page, true)));
$('#trailFilter').addEventListener('input', renderTrail);
// 四个视图开关改变的是"怎么读这份证据"，不是数据本身：只存偏好，不重发请求。
$$('#trailSwitches button').forEach(button => button.addEventListener('click', () => {
  const key = `trail${button.dataset.tr[0].toUpperCase()}${button.dataset.tr.slice(1)}`;
  savePrefs({ [key]: !trailView(key) });
  if (button.dataset.tr === 'subs' && trailView('trailSubs')) {
    showToast('本版 Agent 没有子代理：工具都由主进程直接执行，这里只会剩下空列表');
  }
}));
$('#trailClear').addEventListener('click', () => {
  if (!confirm('清空这一份对话的轨迹文件？对话本身不会被删除。')) return;
  post('trajectory.clear', { requestId: `tr-${Date.now().toString(36)}` });
});
$('#exportChat').addEventListener('click', () => {
  if (app.dataset.state !== 'chat') { showToast('当前没有可导出的对话'); return; }
  showToast('请在弹出的另存为窗口中选择保存位置…');
  post('conversation.export');
});
$('#refreshModels').addEventListener('click', () => post('models.refresh'));
$('#openWorkspace').addEventListener('click', () => { showToast('正在打开代码工作区…'); post('ide.open'); });

/* 附件：按钮选择、粘贴、拖放、移除 */
$('#attachBtn').addEventListener('click', () => $('#attachFile').click());
$('#attachFile').addEventListener('change', event => {
  [...event.target.files].forEach(uploadFile);
  event.target.value = '';
});
$('#attachStrip').addEventListener('click', event => {
  const button = event.target.closest('[data-att-del]');
  if (!button) return;
  const id = button.dataset.attDel;
  pendingAttachments = pendingAttachments.filter(item => item.id !== id);
  renderAttachments();
  post('attachment.remove', { id });
});
$('#heroInput').addEventListener('paste', event => {
  const files = [...(event.clipboardData?.items || [])]
    .filter(item => item.kind === 'file')
    .map(item => item.getAsFile())
    .filter(Boolean);
  if (!files.length) return; // plain text paste keeps the default behaviour
  event.preventDefault();
  files.forEach(file => file.name
    ? uploadFile(file)
    : uploadFile(new File([file], `paste-${Date.now()}.png`, { type: file.type || 'image/png' })));
});
let dragDepth = 0;
const hasDroppedFiles = event => [...(event.dataTransfer?.types || [])].includes('Files');
window.addEventListener('dragenter', event => { if (!hasDroppedFiles(event)) return; event.preventDefault(); dragDepth++; $('#dropOverlay').hidden = false; });
window.addEventListener('dragover', event => { if (!hasDroppedFiles(event)) return; event.preventDefault(); event.dataTransfer.dropEffect = 'copy'; });
window.addEventListener('dragleave', event => { if (!hasDroppedFiles(event)) return; dragDepth = Math.max(0, dragDepth - 1); if (!dragDepth) $('#dropOverlay').hidden = true; });
window.addEventListener('drop', event => {
  if (!hasDroppedFiles(event)) return;
  event.preventDefault();
  dragDepth = 0;
  $('#dropOverlay').hidden = true;
  [...event.dataTransfer.files].forEach(uploadFile);
});
$('#paneWorkspace').addEventListener('click', event => {
  const button = event.target.closest('[data-ws]');
  if (!button) return;
  switch (button.dataset.ws) {
    case 'open': post('ide.open'); break;
    case 'install': showToast('开始安装 VS Code Server…'); post('ide.install'); break;
    case 'pause': post('ide.pause'); break;
    case 'resume': post('ide.resume'); break;
    case 'cancel': post('ide.cancel'); break;
    case 'stop': post('ide.stop'); break;
    case 'autostart': post('ide.autostart', { enabled: state.ide?.autoStart === false }); break;
    case 'folder': post('workspace.open'); break;
    case 'refresh': post('workspace.state'); post('ide.state'); break;
    case 'reset': post('ide.import.reset'); break;
    case 'import': {
      const value = ($('#ideRootInput')?.value || '').trim();
      if (!value) { showToast('先填写已解压的 IDE 目录'); return; }
      post('ide.import', { path: value });
      break;
    }
    case 'del': post('workspace.delete', { id: button.dataset.id }); break;
  }
});
$('#railToggle').addEventListener('click', () => $('#rail').classList.toggle('mini'));
$('#modelButton').addEventListener('click', () => { const menu = $('#modelMenu'); if (menu.hidden) renderModelMenu(); menu.hidden = !menu.hidden; });
document.addEventListener('click', event => { if (!event.target.closest('.model-wrap')) $('#modelMenu').hidden = true; });
document.addEventListener('click', event => {
  const button = event.target.closest('[data-confirm]');
  if (!button) return;
  event.preventDefault();
  // Disable the whole row: a double click must not send both "allow" and "deny".
  button.closest('.confirm-actions')?.querySelectorAll('button').forEach(item => { item.disabled = true; });
  post('tool.decision', { id: button.dataset.id, decision: button.dataset.confirm });
});

$('#setupForm').addEventListener('submit', event => {
  event.preventDefault();
  if ($('#setupPassword').value !== $('#setupConfirm').value) { $('#vaultError').textContent = '两次输入的密码不一致。'; return; }
  post('vault.initialize', { password: $('#setupPassword').value });
  $('#setupPassword').value = ''; $('#setupConfirm').value = '';
});
$('#unlockForm').addEventListener('submit', event => { event.preventDefault(); post('vault.unlock', { password: $('#unlockPassword').value }); $('#unlockPassword').value = ''; });
$('#recoverForm').addEventListener('submit', event => {
  event.preventDefault();
  post('vault.recover', { recoveryKey: $('#recoveryInput').value, password: $('#recoverPassword').value });
  $('#recoveryInput').value = ''; $('#recoverPassword').value = '';
});
$('#copyRecovery').addEventListener('click', async () => {
  try { await navigator.clipboard.writeText($('#recoveryKey').textContent); showToast('恢复密钥已复制'); }
  catch { showToast('复制失败，请手动选择密钥'); }
});
$('#finishRecovery').addEventListener('click', () => { $('#vaultScrim').hidden = true; $('#saveStatus').textContent = '加密历史已解锁'; renderVaultHint('unlocked'); });
document.addEventListener('keydown', event => {
  if (event.ctrlKey && event.key.toLowerCase() === 'b') { event.preventDefault(); $('#rail').classList.toggle('mini'); }
  if (event.ctrlKey && event.key.toLowerCase() === 'n') { event.preventDefault(); post('conversation.new'); }
  if (event.key === 'Escape') {
    $('#modelMenu').hidden = true;
    $('#usagePop').hidden = true;
    hideSlash();
    if (!$('#settingsScrim').hidden) { closeSettings(); return; }
    // 生成中按 Esc 就是停止：停止键藏在弹层后面会让人以为程序卡住了。
    if (requestId) { post('chat.cancel', { requestId }); showToast('正在停止生成…'); }
  }
});
/* 恢复上次使用的模式；默认普通对话，绝不默认注入前置词。 */
try {
  const savedMode = localStorage.getItem('orbytide.mode');
  setMode(savedMode || 'chat', false);
} catch {
  setMode('chat', false);
}
setPage('chat');
window.addEventListener('load', () => post('ready'));
