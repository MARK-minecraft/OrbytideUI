'use strict';
/* ---------- 附件与代码工作区 ---------- */
const ATTACH_CHUNK = 256 * 1024;
function fileExt(name) { const match = /\.([\w+#]{1,8})$/.exec(String(name || '')); return match ? match[1].toUpperCase() : 'FILE'; }
function guessMime(name) {
  const ext = fileExt(name).toLowerCase();
  return ({ png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', gif: 'image/gif', webp: 'image/webp', bmp: 'image/bmp', svg: 'image/svg+xml', txt: 'text/plain', md: 'text/markdown', json: 'application/json', pdf: 'application/pdf' })[ext] || 'application/octet-stream';
}
function blobToBase64(blob) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',')[1] || '');
    reader.onerror = () => reject(reader.error || new Error('读取失败'));
    reader.readAsDataURL(blob);
  });
}
async function uploadFile(file) {
  if (!file) return;
  if (pendingAttachments.length >= 8) { showToast('一次最多添加 8 个附件'); return; }
  if (file.size > 8 * 1024 * 1024) showToast(`大文件 ${fmtBytes(file.size)}：只会摘录少量内容发给模型，完整文件保存在工作区（IDE 可查看）`);
  else if (file.size > 2 * 1024 * 1024) showToast(`文件 ${fmtBytes(file.size)} 较大，仅摘录前部分内容发给模型`);
  const id = `att-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
  const name = file.name || `paste-${Date.now()}.png`;
  const mime = file.type || guessMime(name);
  const item = { id, name, size: file.size, mime, kind: mime.startsWith('image/') ? 'image' : 'binary', previewUrl: '', status: 'busy' };
  pendingAttachments.push(item);
  renderAttachments();
  try {
    post('attachment.begin', { id, name, mime, size: file.size });
    for (let offset = 0, index = 0; offset < file.size; offset += ATTACH_CHUNK, index++) {
      const data = await blobToBase64(file.slice(offset, Math.min(offset + ATTACH_CHUNK, file.size)));
      post('attachment.chunk', { id, index, data });
    }
    post('attachment.finish', { id });
  } catch (error) {
    pendingAttachments = pendingAttachments.filter(entry => entry.id !== id);
    renderAttachments();
    post('attachment.cancel', { id });
    showToast('读取文件失败');
  }
}
function renderAttachments() {
  const strip = $('#attachStrip');
  if (!strip) return;
  strip.hidden = pendingAttachments.length === 0;
  mount(strip, pendingAttachments.map(item => {
    const thumb = item.kind === 'image' && item.previewUrl
      ? `<img src="${esc(item.previewUrl)}" alt="">`
      : `<span class="fico">${esc(fileExt(item.name))}</span>`;
    return `<div class="att${item.status === 'busy' ? ' busy' : ''}">${thumb}<span class="fmeta"><b>${esc(item.name)}</b><span class="fsz">${fmtBytes(item.size)}${item.size > 2 * 1024 * 1024 ? ' · 仅摘录' : ''}${item.status === 'busy' ? ' · 上传中…' : ''}</span></span><button type="button" class="ax" data-att-del="${esc(item.id)}" title="移除附件">×</button></div>`;
  }).join(''));
}
function refreshWorkspacePane() {
  if ($('#paneWorkspace').classList.contains('hidden')) return;
  const input = $('#ideRootInput');
  const keepValue = document.activeElement === input && input ? input.value : null;
  renderWorkspace();
  if (keepValue !== null && $('#ideRootInput')) { $('#ideRootInput').value = keepValue; $('#ideRootInput').focus(); }
}
function renderWorkspace() {
  const pane = $('#paneWorkspace');
  if (!pane) return;
  const ide = state.ide || {};
  const files = state.workspace.files || [];
  const status = ide.installing ? `正在安装… ${ide.progress || 0}%`
    : ide.running ? `运行中 · ${ide.url || `localhost:${ide.port}`}`
      : ide.installed ? '已安装，未运行' : '尚未安装 IDE 内核';
  const rows = files.length ? files.map(file => {
    const thumb = file.kind === 'image' && file.previewUrl
      ? `<img src="${esc(file.previewUrl)}" alt="">`
      : `<span class="fico">${esc(fileExt(file.name))}</span>`;
    return `<div class="ws-row">${thumb}<div style="min-width:0;flex:1"><b>${esc(file.name)}</b><div class="hintline" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(file.path || '')}</div></div><span class="src">${fmtBytes(file.size)} · ${file.source === 'generated' ? 'AI 生成' : '上传'}</span><button class="btn tiny" data-ws="del" data-id="${esc(file.id)}">删除</button></div>`;
  }).join('') : '<div class="hintline" style="padding:14px;text-align:center">还没有文件。拖入或粘贴图片/文件，或让 AI 写一段代码。</div>';
  pane.innerHTML = `
    <div class="sect-title"><b>内置 IDE</b><span>基于 code-oss · 无商标、无遥测</span></div>
    <div class="ws-hero">
      <div class="ws-status"><b>${esc(status)}</b><span>${esc(ide.message || '')}</span><span>${esc(ide.flavor || '')} ${esc(ide.root || '')}</span></div>
      <div style="display:flex;gap:6px;flex-wrap:wrap">
        <button class="btn tiny solid" data-ws="open">▶ 打开代码工作区</button>
        ${ide.installed ? '' : '<button class="btn tiny" data-ws="install">安装 VS Code Server</button>'}
        ${ide.running ? '<button class="btn tiny" data-ws="stop">停止</button>' : ''}
        <button class="btn tiny" data-ws="autostart">启动预加载：${ide.autoStart === false ? '关' : '开'}</button>
      </div>
    </div>
    ${ide.installing ? `<div class="progress"><i style="width:${Math.max(2, Number(ide.progress) || 0)}%"></i></div>
      <div style="display:flex;gap:6px;margin-top:8px;align-items:center;flex-wrap:wrap">
        <span class="hintline" style="margin:0">${esc(ide.message || '')} · ${fmtBytes(ide.installBytes || 0)}${ide.installTotal ? ' / ' + fmtBytes(ide.installTotal) : ''}</span>
        <button class="btn tiny" data-ws="${ide.paused ? 'resume' : 'pause'}">${ide.paused ? '继续下载' : '暂停'}</button>
        <button class="btn tiny" data-ws="cancel">取消安装</button>
      </div>` : ''}
    <div class="field" style="margin-top:12px"><label>使用已解压的 openvscode-server / code-server 目录（可选）</label>
      <div style="display:flex;gap:6px"><input class="input" id="ideRootInput" placeholder="C:\\path\\to\\openvscode-server-v1.x"><button class="btn tiny" data-ws="import">应用目录</button><button class="btn tiny" data-ws="reset">恢复内置</button></div>
      <div class="hintline">当前目录：${esc(ide.root || '未安装')}。Windows 官方提供 code-server windows-amd64 包；若你已有 openvscode-server 解压目录，填在这里即可直接启动。</div>
    </div>
    <div class="sect-title" style="margin-top:16px"><b>工作区文件</b><span>${files.length} 个 · ${esc(state.workspace.root || '')}</span></div>
    <div style="display:flex;gap:6px;justify-content:flex-end"><button class="btn tiny" data-ws="folder">打开文件夹</button><button class="btn tiny" data-ws="refresh">刷新</button></div>
    <div class="ws-files">${rows}</div>
    <div class="hintline" style="margin-top:9px">拖入/粘贴的文件在 <code>uploads/</code>，回答里的代码块自动落到 <code>projects/generated/</code>；把自己的项目放进 <code>projects/</code> 就能在 IDE 里编辑。PDF、Word、Excel、PPT、网页与纯文本的正文会自动提取，随提问一起发给模型；图片走视觉通道（单张超过 8 MB 时只保存到工作区，不随请求发送）。附件文件大小不再设上限，但为避免撑爆上下文与费用，只有按模型窗口计算的前若干千字符会发给模型，完整文件始终保留在工作区、可用 IDE 打开。</div>`;
}
