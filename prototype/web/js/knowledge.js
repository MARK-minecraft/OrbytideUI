'use strict';
/* ---------- AnythingLLM 知识库 ---------- */
state.anything = {
  ready: false, running: false, port: 0, url: '', hasKey: false,
  state: 'Unavailable', message: '', serverHealthy: false, collectorHealthy: false
};
function renderAnything() {
  const pane = $('#paneAnything');
  if (!pane) return;
  const a = state.anything;
  const stateName = a.state || (a.running ? 'Running' : 'Unavailable');
  const status = a.message || (a.running ? '运行中' : a.ready ? '依赖就绪，未启动' : '尚未安装');
  const engineNote = a.serverHealthy === false && a.running
    ? '文档处理（collector）不可用，检索仍可用'
    : '由 OrbytideUI 自动拉起并管理密钥，退出时一起关闭';
  pane.innerHTML = `
    <div class="sect-title"><b>AnythingLLM 知识库</b><span>本地文档检索</span></div>
    <div class="ws-hero">
      <div class="ws-status"><b>${esc(status)}</b><span>${esc(stateName)} · ${esc(engineNote)}</span></div>
      <div style="display:flex;gap:6px;flex-wrap:wrap">
        <button class="btn tiny solid" data-kb="start">${a.running ? '刷新状态' : '启动服务'}</button>
        <button class="btn tiny" data-kb="stop" ${a.running ? '' : 'disabled title="未在运行"'}>停止</button>
        <button class="btn tiny" data-kb="workspaces">列出工作区</button>
      </div>
    </div>
    <div class="sect-title" style="margin-top:16px"><b>上传文档到知识库</b><span>支持 PDF / Word / Excel / 文本</span></div>
    <div class="field"><label>目标工作区 slug</label><input class="input" id="kbWorkspace" placeholder="例如：my-workspace"></div>
    <div style="display:flex;gap:6px;margin-top:8px"><input type="file" id="kbFile" style="display:none"><button class="btn tiny" data-kb="pick">选择文件</button><button class="btn tiny solid" data-kb="upload">上传并嵌入</button></div>
    <div class="sect-title" style="margin-top:16px"><b>向量检索测试</b></div>
    <div class="field"><input class="input" id="kbQuery" placeholder="输入检索问题…"></div>
    <div style="margin-top:8px"><button class="btn tiny solid" data-kb="search">检索</button></div>
    <pre class="logbox" id="kbOutput" style="margin-top:10px;display:none"></pre>
  `;
  pane.querySelectorAll('[data-kb]').forEach(button => button.addEventListener('click', () => kbAction(button.dataset.kb)));
}
function kbOutput(text) {
  const box = $('#kbOutput');
  if (!box) return;
  box.style.display = 'block';
  box.textContent = typeof text === 'string' ? text : JSON.stringify(text, null, 2);
}
function newRequestId() {
  return `kb-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
}
function kbAction(action) {
  const val = id => $(id)?.value?.trim() || '';
  switch (action) {
    case 'start': post('anything.start'); break;
    case 'stop': post('anything.stop'); break;
    case 'workspaces': post('anything.workspaces', { requestId: newRequestId() }); break;
    case 'pick': $('#kbFile')?.click(); break;
    case 'upload': {
      const file = $('#kbFile')?.files?.[0];
      if (!file) { showToast('请先选择文件'); return; }
      const workspaceName = val('#kbWorkspace');
      // 先走附件协议把文件读进工作区，finish 后用返回的 path 调知识库上传。
      const id = `kb-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 7)}`;
      const chunk = 256 * 1024;
      (async () => {
        try {
          post('attachment.begin', { id, name: file.name, mime: file.type || 'application/octet-stream', size: file.size });
          for (let offset = 0, index = 0; offset < file.size; offset += chunk, index++) {
            const data = await blobToBase64(file.slice(offset, Math.min(offset + chunk, file.size)));
            post('attachment.chunk', { id, index, data });
          }
          post('attachment.finish', { id });
          // 后端保存完成后由 attachment.added 带回路径，再触发知识库上传。
          pendingAnythingUpload = { id, workspace: workspaceName, name: file.name };
          showToast(`正在上传 ${file.name} 到知识库…`);
        } catch { showToast('读取文件失败'); }
      })();
      break;
    }
    case 'search': {
      const query = val('#kbQuery');
      if (!query) { showToast('请输入检索问题'); return; }
      post('anything.search', { workspace: val('#kbWorkspace'), query, requestId: newRequestId() });
      break;
    }
  }
}
