'use strict';

const PANEL_EVENTS = new Set([
  'settings.resources',
  'settings.embedding',
  'settings.embedding.diagnostic',
  'settings.state',
  'settings.saved',
  'settings.error',
  'catalog.syncing',
  'catalog.progress',
  'catalog.synced',
  'catalog.error',
  'models.discovering',
  'models.discovered',
  'model.selected',
  'diagnostics.state',
  'app.error',
  'vault.initialized',
  'vault.unlocked',
  'vault.error',
  'vault.required',
  'history.disabled',
  'history.warning',
  'history',
  'history.search',
  'conversation.renamed',
  'conversation.new',
  'conversation.opened',
  'tool.confirm',
  'tool.confirm.closed',
  'conversation.exported',
  'anything.state',
  'anything.notice',
  'anything.workspaces',
  'anything.workspace',
  'anything.workspace.deleted',
  'anything.documents',
  'anything.documents.imported',
  'anything.documents.deleted',
  'anything.documents.picked',
  'anything.documents.types',
  'anything.documents.members',
  'anything.documents.duplicates',
  'anything.documents.preview',
  'anything.jobs',
  'anything.embedding',
  'anything.embedding.progress',
  'anything.search',
  'trajectory.state',
  'chat.transcript',
]);

function isPanelEvent(type) { return PANEL_EVENTS.has(type); }

function handlePanelEvent(type, payload) {
  switch (type) {
    case 'settings.resources':
      state.resources = payload;
      if (!$('#settingsScrim').hidden && !$('#paneGeneral').hidden) renderResources();
      break;
    case 'settings.embedding':
      // 保存失败时宿主只回 ok=false + error，此时保留上一次的可用配置，别把界面清空。
      if (payload.ok) state.embedding = payload;
      else if (payload.error) showToast(payload.error);
      if (payload.needsRestart) state.embeddingNeedsRestart = true;
      else if (payload.ok) state.embeddingNeedsRestart = false;
      if (!$('#settingsScrim').hidden && !$('#paneGeneral').hidden) renderEmbedding();
      renderKbEmbed();
      break;
    case 'settings.embedding.diagnostic':
      state.embeddingTest = payload;
      if (!$('#settingsScrim').hidden && !$('#paneGeneral').hidden) renderEmbedding();
      break;
    case 'settings.state':
      state.providers = payload.providers || [];
      state.selectedConnectionId = payload.selectedConnectionId || '';
      state.selectedModelId = payload.selectedModelId || '';
      state.local = payload.local || {};
      state.catalog = payload.catalog || {};
      if (payload.permissionConfirm !== undefined) state.permissionConfirm = !!payload.permissionConfirm;
      if (payload.developerMode !== undefined) applyDeveloperMode(!!payload.developerMode);
      state.approvedTools = payload.approvedTools || [];
      if (payload.version) state.version = payload.version;
      if (payload.chatEngine) state.chatEngine = payload.chatEngine;
      if (payload.dsh) state.dsh = payload.dsh;
      // A provider can carry hundreds of models. Rebuilding every settings row takes long
      // enough to freeze an answer that is still streaming, so only pay that cost when the
      // settings scrim is actually open; the top bar is cheap and always follows.
      renderTopModel();
      renderContextChip();
      if (!$('#settingsScrim').hidden) renderSettings();
      if (!$('#modelMenu').hidden) renderModelMenu();
      break;
    case 'settings.saved':
      showToast(payload.message || '已保存');
      if (payload.editId) { editingId = payload.editId; draft = null; }
      else if (!payload.editId && editingId) { editingId = null; draft = null; }
      break;
    case 'settings.error': showToast(payload.message || '保存失败'); break;
    case 'catalog.syncing':
      showToast('正在获取 LiteLLM 元数据…');
      if ($('#catalogFoot')) $('#catalogFoot').textContent = '元数据：正在从 LiteLLM 下载…';
      break;
    case 'catalog.progress':
      if (payload.message) {
        if ($('#catalogFoot')) $('#catalogFoot').textContent = `元数据：${payload.message}`;
        showToast(payload.message);
      }
      break;
    case 'catalog.synced':
      showToast(`元数据已更新：${payload.count} 个模型，匹配 ${payload.updated} 个${payload.warning ? '（保存失败）' : ''}`);
      break;
    case 'catalog.error': showToast(payload.message || '同步失败'); break;
    case 'models.discovering':
      $('#connectionStatus').textContent = '正在获取模型列表…';
      break;
    case 'models.discovered': {
      const providers = payload.providers || [];
      const failed = providers.filter(item => item.error);
      const fetched = providers.reduce((sum, item) => sum + (item.error ? 0 : item.count || 0), 0);
      const local = payload.local || {};
      const parts = [];
      parts.push(fetched || local.count
        ? `已获取 ${fetched} 个云端模型${local.count ? ` · 本机 ${local.count} 个` : ''}`
        : '没有获取到新模型');
      if (payload.added) parts.push(`新增 ${payload.added} 个`);
      if (failed.length) parts.push(`${failed.map(item => item.name).join('、')} 失败：${failed[0].error.slice(0, 60)}`);
      showToast(parts.join(' · ').slice(0, 220));
      $('#connectionStatus').textContent = payload.added
        ? `模型列表已更新 · 新增 ${payload.added} 个`
        : `模型列表已更新 · 共 ${providers.reduce((sum, item) => sum + (item.count || 0), 0) + (local.count || 0)} 个`;
      renderModelMenu();
      $('#modelMenu').hidden = false;
      break;
    }
    case 'model.selected': {
      state.selectedConnectionId = payload.connectionId || state.selectedConnectionId;
      state.selectedModelId = payload.model || state.selectedModelId;
      // renderTopModel() reads the window from the provider snapshot; the host may have a
      // better estimate, so apply its value afterwards.
      renderTopModel();
      if (payload.maxInputTokens !== undefined) activeMaxInput = payload.maxInputTokens || 0;
      budgetEstimated = payload.budgetEstimated !== undefined
        ? !!payload.budgetEstimated
        : !(activeMaxInput > 0);
      renderContextChip();
      if (!$('#modelMenu').hidden) renderModelMenu();
      if (!$('#settingsScrim').hidden) renderSettings();
      // Switching mid-answer must not touch the running request; say when it applies.
      if (requestId) {
        showToast(`已切换到 ${payload.modelName || payload.model || '新模型'} · 本轮回答结束后生效`);
      }
      break;
    }
    case 'diagnostics.state':
      diagnostics = payload;
      renderDiagnostics();
      if (payload.items && !payload.ok) renderProbeBanner();
      else dismissProbeBanner();
      showToast(payload.ok ? '诊断：四项均可用' : '诊断：有目录不可写，见设置页');
      break;
    case 'app.error':
      showToast(payload.message || '出现内部错误');
      break;
    case 'vault.initialized':
      $('#vaultForms').classList.add('hidden');
      $('#recoveryPanel').classList.remove('hidden');
      $('#recoveryKey').textContent = payload.recoveryKey || '';
      break;
    case 'vault.unlocked':
      $('#vaultScrim').hidden = true;
      $('#saveStatus').textContent = '加密历史已解锁';
      renderVaultHint('unlocked');
      showToast('加密历史已解锁');
      break;
    case 'vault.error': $('#vaultError').textContent = payload.message || '操作失败'; break;
    case 'vault.required':
      renderVaultHint(payload.vaultState || 'unlock');
      showToast('点左侧“最近对话”旁的按钮处理历史库；不处理也能正常对话');
      break;
    case 'history.disabled':
      renderVaultHint(payload.vaultState);
      if (payload.message) showToast(payload.message);
      break;
    case 'history.warning': if (payload.message) showToast(payload.message); break;
    case 'history': {
      renderHistory(payload.items || [], payload.activeId);
      // A rename/archive lands as a full 'history' push; if a search is open, re-run it so the
      // visible list keeps honouring the query instead of flickering back to everything.
      if (state.sessionQuery) requestSessionSearch();
      break;
    }
    case 'history.search': {
      // A reply for an older query must not overwrite the list for the current one.
      if (payload.requestId && payload.requestId !== `s${searchSeq}`) break;
      if (payload.error) { showToast(payload.error); break; }
      renderHistory(payload.items || [], state.activeId);
      break;
    }
    case 'conversation.renamed':
      if (payload.id === state.activeId) $('#title').textContent = payload.title || '对话';
      break;
    case 'conversation.new':
      state.activeId = null;
      showEmpty();
      if (payload.connectionId) state.selectedConnectionId = payload.connectionId;
      if (payload.model) state.selectedModelId = payload.model;
      if (payload.maxInputTokens !== undefined) {
        activeMaxInput = payload.maxInputTokens;
        budgetEstimated = !!payload.budgetEstimated;
      }
      if (payload.connectionName) $('#subtitle').textContent = payload.connectionName;
      renderTopModel();
      break;
    case 'conversation.opened': {
      trailReset();
      setPage('chat');
      state.activeId = payload.id;
      renderTurns(payload.turns);
      $('#title').textContent = payload.title || '对话';
      $('#subtitle').textContent = payload.connectionName || 'Ollama';
      if (payload.connectionId) state.selectedConnectionId = payload.connectionId;
      if (payload.model) state.selectedModelId = payload.model;
      activeMaxInput = payload.maxInputTokens || 0;
      budgetEstimated = !(activeMaxInput > 0);
      totals = payload.totals || totals;
      updateSummary();
      renderTopModel();
      break;
    }
    case 'tool.confirm': {
      // Inline, not a modal: a modal would hide the answer that is still streaming in.
      const card = document.createElement('article');
      card.className = 'message tool confirm';
      card.dataset.confirmId = payload.id;
      mount(card, `<div class="who"><i></i>需要确认 · ${esc(payload.title || payload.name)}</div>
        <div class="toolcard warn">
          <div class="toolhead"><b>${esc(payload.title || payload.name)}</b><span class="tstat">等待确认</span></div>
          ${payload.detail ? `<div class="targsline">${esc(payload.detail)}</div>` : ''}
          <details class="tbody"><summary>查看完整参数</summary><pre>${esc(payload.args || '')}</pre></details>
          <div class="confirm-actions">
            <button class="btn tiny solid" data-confirm="once" data-id="${esc(payload.id)}">允许一次</button>
            <button class="btn tiny" data-confirm="session" data-id="${esc(payload.id)}">本会话允许</button>
            <button class="btn tiny" data-confirm="always" data-id="${esc(payload.id)}">总是允许</button>
            <button class="btn tiny danger" data-confirm="deny" data-id="${esc(payload.id)}">拒绝</button>
          </div>
        </div>`);
      $('#messages').append(card);
      scrollThread();
      showToast(`等待确认：${payload.title || payload.name}`);
      break;
    }
    case 'tool.confirm.closed': {
      const card = $(`[data-confirm-id="${payload.id}"]`);
      if (!card) break;
      const decision = String(payload.decision || '').toLowerCase();
      card.classList.add('resolved');
      const actions = card.querySelector('.confirm-actions');
      if (actions) {
        const label = { allowonce: '已允许（一次）', allowsession: '本会话已允许', allowalways: '总是允许', deny: '已拒绝' }[decision] || '已处理';
        actions.innerHTML = `<span class="hintline">${esc(label)}</span>`;
      }
      const stat = card.querySelector('.tstat');
      if (stat) stat.textContent = decision === 'deny' ? '已拒绝' : '已允许';
      break;
    }

    case 'conversation.exported':
      showToast(payload.path ? `${payload.message || '已导出'}：${payload.path}` : (payload.message || '对话已导出'));
      break;
    case 'anything.state':
      state.anything = { ...(state.anything || {}), ...payload };
      if (!$('#paneAnything').classList.contains('hidden')) renderAnything();
      break;
    case 'anything.notice': showToast(payload.message || '知识库服务通知'); break;
    case 'anything.workspaces':
      if (payload.ok) {
        state.kbWorkspaces = payload.items || [];
        renderKbList();
        // 输入区的知识库开关依赖这份列表（没有空间时不能假装已开启）。
        renderRagControl();
      } else showToast(payload.error?.message || '读取工作区失败');
      break;
    case 'anything.workspace': {
      if (payload.ok && payload.item) {
        // 创建/更新/详情共用：合并回列表并刷新当前选中项。
        const item = payload.item;
        const index = state.kbWorkspaces.findIndex(w => w.slug === item.slug);
        if (index >= 0) state.kbWorkspaces[index] = item;
        else state.kbWorkspaces.push(item);
        renderRagControl();

        // 迟到响应保护：详情拉取与保存都带 requestId。只有“当前选中工作区的最新
        // 详情”或“最近一次保存”才允许重置草稿；过期响应只合并列表数据、不碰草稿。
        const isSelected = state.kbSelected === item.slug;
        const isLatestOpen = isSelected && (!payload.requestId || !state.kbOpenSeq || payload.requestId === state.kbOpenSeq);
        const isLatestSave = (!payload.requestId || !state.kbSaveSeq || payload.requestId === state.kbSaveSeq);

        if (isSelected && isLatestOpen && (isLatestSave || !state.kbBusy)) {
          state.kbDraft = null;
          state.kbDirty = false;
        }
        if (isLatestSave) state.kbBusy = false;
        state.kbSwitchTarget = null;
        renderKbList();
        renderKbDetail();
      } else {
        state.kbBusy = false;
        showToast(payload.error?.message || '操作失败');
      }
      break;
    }
    case 'anything.workspace.deleted':
      if (payload.ok) {
        state.kbWorkspaces = state.kbWorkspaces.filter(w => w.slug !== payload.slug);
        if (state.kbSelected === payload.slug) {
          state.kbSelected = null;
          // The draft belonged to the workspace that is gone: forgetting it here keeps a
          // stale "unsaved changes" state from blocking the next selection.
          state.kbDraft = null;
          state.kbDirty = false;
          state.kbBusy = false;
        }
        state.kbDeleteTarget = null;
        renderKbList();
        renderKbDetail();
        showToast('工作区已删除');
      } else {
        showToast(payload.error?.message || '删除失败');
      }
      break;
    case 'anything.search':
      // 丢弃迟到的旧检索响应，避免覆盖新工作区/新查询的结果。
      if (payload.requestId && state.kbSearchSeq && payload.requestId !== state.kbSearchSeq) break;
      if (payload.ok) kbOutput(payload.items || []); else showToast(payload.error?.message || '检索失败');
      break;
    case 'anything.embedding':
      // 计划与结果走同一个事件（state 区分）；页面只负责显示，不自己算要不要重建。
      kbOnRebuild(payload);
      if (payload.state === 'done' && payload.message) showToast(payload.message);
      break;
    case 'anything.embedding.progress':
      kbOnRebuildProgress(payload);
      break;
    case 'trajectory.state':
      state.trajectory = {
        conversationId: payload.conversationId || '',
        title: payload.title || '',
        turns: payload.turns || [],
        stats: payload.stats || {}
      };
      // 落盘之后，页面上"本轮进行中"的那些临时记录就该让位给磁盘里的事实。
      if (trail.length) { trail.length = 0; trailSeq = 0; }
      if (state.page === 'trail') renderTrail();
      // 输入框下面的「几轮几步」读的也是这一份统计：不跟着刷新就永远停在上一轮。
      renderRunStats();
      break;
    case 'chat.transcript':
      // 宿主的聊天记录来自会话日志；只有日志里真有内容时才重画，
      // 否则会把用户正在输入/正在流的内容清成空。
      state.transcript = payload.entries || [];
      if (payload.conversationId) state.transcriptConversation = payload.conversationId;
      // 回合结束时（reason=turn）只更新缓存、不重画：那条刚流完的气泡带着引用角标与
      // 操作按钮，重画会把它们丢掉。重画只发生在"打开一份对话/明确请求"的时候。
      if (payload.reason !== 'turn' && state.transcript.length) renderTranscript(state.transcript);
      break;
    case 'anything.documents':
      if (payload.ok) {
        state.kbDocs = payload.items || [];
        state.kbFolders = payload.folders || [];
        state.kbDocTotal = payload.totalCount ?? state.kbDocs.length;
        state.kbDocHasMore = !!payload.hasMore;
        if (typeof payload.offset === 'number') state.kbDocOffset = payload.offset;
        // 列表刷新后，已删除的文档不再存在于选择集合中。
        const alive = new Set(state.kbDocs.map(doc => doc.location));
        state.kbDocSelected = state.kbDocSelected.filter(location => alive.has(location));
        renderDocList();
        renderKbFolders();
      } else showToast(payload.error?.message || '读取文档库失败');
      break;
    case 'anything.documents.members':
      if (payload.ok) {
        state.kbMembers = payload.items || [];
        // 迟到响应保护：只有当前选中空间的成员才算数。
        if (payload.slug && state.kbSelected && payload.slug !== state.kbSelected) break;
        renderDocList();
      } else showToast(payload.error?.message || '读取空间成员失败');
      break;
    case 'anything.documents.duplicates':
      if (payload.ok) {
        state.kbDuplicates = payload.files || [];
        state.kbDuplicateChoices = {};
        const hasDuplicate = state.kbDuplicates.some(item => item.isDuplicate);
        if (hasDuplicate) {
          renderDuplicateDialog();
        } else {
          // 没有重复：直接导入，宿主会再检查一次。
          post('anything.documents.import', {
            files: state.kbDuplicates.map(item => item.path),
            workspaces: state.kbSelected ? [state.kbSelected] : [],
            folder: state.kbDocFolder || '',
            metadata: {},
            duplicatePolicy: 'keep',
            requestId: newRequestId()
          });
          state.kbPickedFiles = [];
          renderImportBody();
        }
      } else showToast(payload.error?.message || '检查重复文件失败');
      break;
    case 'anything.documents.preview':
      if (payload.ok) {
        state.kbPreview = payload;
        renderPreview();
      } else {
        state.kbPreview = null;
        showToast(payload.error?.message || '无法预览该文档');
      }
      break;
    case 'anything.documents.types':
      if (payload.ok) {
        state.kbDocExtensions = payload.extensions || [];
        renderImportBody();
      } else showToast(payload.error?.message || '读取支持的格式失败');
      break;
    case 'anything.documents.picked':
      if (payload.ok) {
        state.kbPickedFiles = payload.files || [];
        renderImportBody();
        if (!state.kbPickedFiles.length) showToast('未选择文件');
      } else showToast(payload.error?.message || '选择文件失败');
      break;
    case 'anything.documents.imported':
      if (payload.ok) {
        const count = Number(payload.importedCount || 0);
        showToast(count > 0
          ? `已加入导入队列（${count} 项），可在任务中心查看进度。`
          : '没有新建导入任务。');
        if (payload.error?.message) showToast(payload.error.message);
        // 导入完成或失败后，文档库可能变了：重新读一次。
        kbRefreshDocuments();
      } else showToast(payload.error?.message || '导入失败');
      break;
    case 'anything.documents.deleted':
      if (payload.ok) {
        showToast(`已删除 ${(payload.locations || []).length} 个文档。`);
      } else showToast(payload.error?.message || '删除失败');
      break;
    case 'anything.jobs': {
      const previous = new Set((state.kbJobs || []).filter(job => job.state === 'Completed').map(job => job.jobId));
      state.kbJobs = payload.items || [];
      renderJobList();
      // 有任务刚完成时文档库已经变了，重新读一次，避免列表停留在旧状态。
      const nowDone = (state.kbJobs || []).filter(job => job.state === 'Completed').map(job => job.jobId);
      if (nowDone.some(id => !previous.has(id))) kbRefreshDocuments();
      break;
    }
    default:
return false;
  }
  return true;
}
