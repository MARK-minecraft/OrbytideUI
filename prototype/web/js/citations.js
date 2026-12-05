'use strict';
/* ---------- 来源引用（RAG） ----------
   只显示引擎真正返回过的片段。没有任何一条是宿主生成的：
   一个看起来很像真的文件名，比没有引用更糟。 */

function citationLocation(citation) {
  return citation.chunkSource || citation.docPath || citation.url || '';
}

function sourceSnippet(text, max = 220) {
  const clean = String(text || '').replace(/\s+/g, ' ').trim();
  return clean.length > max ? clean.slice(0, max) + '…' : clean;
}

/** 检索状态行：检索中 / 找到 N 段 / 没有资料 / 检索失败，都带一句可执行的下一步。 */
function showRetrieval(payload) {
  if (!activeAssistantRow) return;
  let line = activeAssistantRow.querySelector('.ragstat');
  if (!line) {
    line = document.createElement('div');
    line.className = 'ragstat';
    activeAssistantRow.insertBefore(line, activeAssistantRow.querySelector('.body'));
  }
  const state = payload.state || 'searching';
  line.className = `ragstat ${state}`;
  if (state === 'searching') {
    line.innerHTML = `<span class="tdot"></span>${esc(payload.message || '正在检索知识库…')}`;
    return;
  }
  if (state === 'found') {
    const count = Number(payload.count) || 0;
    line.innerHTML = `<b>已检索</b> ${count} 段相关资料`
      + '<span class="ragstat-more">· 回答中的 [n] 可点击查看原文</span>';
    renderSources(activeAssistantRow, payload.sources || []);
    return;
  }
  if (state === 'empty') {
    line.innerHTML = `<b>没有找到相关资料</b><span class="ragstat-more">· ${esc(payload.message || '换个说法，或确认文档已完成嵌入')}</span>`;
    return;
  }
  line.innerHTML = `<b>检索失败</b><span class="ragstat-more">· ${esc(payload.message || '知识引擎可能未就绪')}</span>`;
}

/**
 * 来源卡：编号与回答里的 [n] 一一对应。
 * 分数只在开发者模式显示——它对判断「这段话该不该信」没有帮助，只会让界面显得像仪表盘。
 */
function renderSources(row, sources) {
  if (!row || !sources || !sources.length) return;
  let list = row.querySelector('.srclist');
  if (!list) {
    list = document.createElement('div');
    list.className = 'srclist';
    row.append(list);
  }
  list.replaceChildren();
  const head = document.createElement('div');
  head.className = 'srclist-head';
  head.textContent = `本轮检索来源（${sources.length}）`;
  list.append(head);

  sources.forEach((citation, index) => {
    const item = document.createElement('button');
    item.type = 'button';
    item.className = 'srcitem';
    const score = state.developerMode && Number(citation.score) > 0
      ? `<span class="srcscore">${(Number(citation.score) * 100).toFixed(0)}%</span>`
      : '';
    item.innerHTML = `<span class="srcnum">${index + 1}</span>
      <span class="srcmain"><b>${esc(citation.title || '(未命名文档)')}</b>
      <small>${esc(sourceSnippet(citation.text))}</small></span>${score}`;
    item.addEventListener('click', () => openCitation(citation, index + 1));
    list.append(item);
  });
}

function openCitation(citation, number) {
  const existing = $('#citeScrim');
  if (existing) existing.remove();
  const scrim = document.createElement('div');
  scrim.className = 'scrim';
  scrim.id = 'citeScrim';
  const meta = [];
  const location = citationLocation(citation);
  if (location) meta.push(location);
  if (citation.published) meta.push(`时间：${citation.published}`);
  if (citation.wordCount) meta.push(`${citation.wordCount} 词`);
  if (state.developerMode && Number(citation.score) > 0) meta.push(`相关度：${(Number(citation.score) * 100).toFixed(1)}%`);
  scrim.innerHTML = `<section class="citecard" role="dialog" aria-modal="true" aria-label="来源原文">
    <header><span class="srcnum">${number}</span><b>${esc(citation.title || '(未命名文档)')}</b>
      <button class="icon" aria-label="关闭">×</button></header>
    ${meta.length ? `<div class="citemeta">${meta.map(line => `<div>${esc(line)}</div>`).join('')}</div>` : ''}
    <pre class="citetext">${esc(citation.text || '（没有正文）')}</pre>
    <footer><span class="hintline">这段原文来自知识库，模型看到的与这里一致。</span>
      <button class="btn tiny solid" data-cite-close>关闭</button></footer>
  </section>`;
  document.body.append(scrim);
  const close = () => scrim.remove();
  scrim.addEventListener('click', event => { if (event.target === scrim) close(); });
  scrim.querySelector('.icon').addEventListener('click', close);
  scrim.querySelector('[data-cite-close]').addEventListener('click', close);
  document.addEventListener('keydown', function onKey(event) {
    if (event.key !== 'Escape') return;
    document.removeEventListener('keydown', onKey);
    close();
  });
}
