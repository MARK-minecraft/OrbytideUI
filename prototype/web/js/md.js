'use strict';
/* ---------- Markdown 渲染（离线自实现，所有输出均转义） ---------- */
const MD_LANGS = {
  clike: {
    line: ['//'], block: ['/*', '*/'], strings: ['"', "'", '`'],
    keywords: ('abstract as async await base break case catch class const continue default delegate do else enum event explicit extern false finally fixed for foreach get goto if implicit in interface internal is lock namespace new null operator out override params private protected public readonly record ref return sealed set sizeof stackalloc static struct switch this throw true try typeof unchecked unsafe ushort using var virtual void volatile when where while yield let function import export from of instanceof extends implements constructor super').split(' ')
  },
  python: {
    line: ['#'], block: null, strings: ['"""', '\x27\x27\x27', '"', "'"],
    keywords: ('and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal not or pass raise return True try while with yield self print').split(' ')
  },
  json: { line: [], block: null, strings: ['"'], keywords: ['true', 'false', 'null'] },
  sql: {
    line: ['--'], block: ['/*', '*/'], strings: ["'", '"'],
    keywords: ('select from where insert into values update set delete create table alter drop index join left right inner outer on group by order having limit offset distinct as and or not null is like count sum avg min max union all case when then else end').split(' ')
  },
  shell: { line: ['#'], block: null, strings: ['"', "'"], keywords: ('if then else fi for do done while case esac function return export local echo cd ls cat grep sed awk sudo npm dotnet git').split(' ') },
  markup: { line: [], block: ['<!--', '-->'], strings: ['"', "'"], keywords: [] },
  css: { line: [], block: ['/*', '*/'], strings: ['"', "'"], keywords: [] },
  plain: { line: [], block: null, strings: [], keywords: [] }
};
for (const spec of Object.values(MD_LANGS)) spec.kw = new Set(spec.keywords);

function langSpec(lang) {
  const l = String(lang || '').toLowerCase();
  if (!l) return MD_LANGS.clike;
  if (/^(cs|csharp|c#|dotnet|java|js|javascript|jsx|ts|typescript|tsx|go|golang|rust|rs|c|cpp|c\+\+|h|hpp|kt|kotlin|swift|php|scala|dart)$/.test(l)) return MD_LANGS.clike;
  if (/^(py|python|python3)$/.test(l)) return MD_LANGS.python;
  if (l === 'json' || l === 'jsonc') return MD_LANGS.json;
  if (/^(sql|mysql|postgres|postgresql|sqlite|plsql)$/.test(l)) return MD_LANGS.sql;
  if (/^(sh|bash|shell|zsh|console|ps1|bat|cmd)$/.test(l)) return MD_LANGS.shell;
  if (/^(html|xml|xhtml|vue|svelte|svg)$/.test(l)) return MD_LANGS.markup;
  if (/^(css|scss|sass|less)$/.test(l)) return MD_LANGS.css;
  return MD_LANGS.clike;
}
function highlightCode(code, lang) {
  const spec = langSpec(lang);
  const text = String(code ?? '');
  const out = [];
  const push = (cls, chunk) => out.push(cls ? `<span class="t-${cls}">${esc(chunk)}</span>` : esc(chunk));
  let i = 0;
  while (i < text.length) {
    const rest = text.slice(i);
    const lineToken = spec.line.find(token => token && rest.startsWith(token));
    if (lineToken) {
      const nl = text.indexOf('\n', i);
      const end = nl === -1 ? text.length : nl;
      push('com', text.slice(i, end));
      i = end;
      continue;
    }
    if (spec.block && rest.startsWith(spec.block[0])) {
      const end = text.indexOf(spec.block[1], i + spec.block[0].length);
      const stop = end === -1 ? text.length : end + spec.block[1].length;
      push('com', text.slice(i, stop));
      i = stop;
      continue;
    }
    const quote = spec.strings.find(token => rest.startsWith(token));
    if (quote) {
      let j = i + quote.length;
      while (j < text.length) {
        if (text[j] === '\\') { j += 2; continue; }
        if (text.startsWith(quote, j)) { j += quote.length; break; }
        if (quote.length === 1 && text[j] === '\n') break;
        j++;
      }
      push('str', text.slice(i, j));
      i = j;
      continue;
    }
    const prev = i > 0 ? text[i - 1] : '';
    const num = /^\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?/.exec(rest);
    if (num && /[^\w$]/.test(prev || ' ')) {
      push('num', num[0]);
      i += num[0].length;
      continue;
    }
    const ident = /^[A-Za-z_$][\w$]*/.exec(rest);
    if (ident) {
      const word = ident[0];
      i += word.length;
      if (spec.kw.has(word)) push(spec === MD_LANGS.json ? 'lit' : 'kw', word);
      else if (/^\s*\(/.test(text.slice(i))) push('fn', word);
      else if (/^[A-Z]/.test(word) && word.length > 1) push('type', word);
      else push(null, word);
      continue;
    }
    push(null, text[i]);
    i++;
  }
  return out.join('');
}
function codeBlockHtml(code, lang) {
  const label = (lang || 'text').toLowerCase();
  return `<div class="codeblk"><div class="codebar"><span>${esc(label)}</span><button class="codecopy" type="button" data-copy>复制</button></div><pre><code>${highlightCode(code, lang)}</code></pre></div>`;
}
function safeUrl(raw) {
  const url = String(raw || '').trim();
  return /^(https?:\/\/|mailto:|#)/i.test(url) ? url : '';
}
function inlineMd(text) {
  const codes = [];
  let out = esc(text).replace(/`([^`\n]+)`/g, (_, code) => {
    codes.push(code);
    return `\u0000${codes.length - 1}\u0000`;
  });
  out = out.replace(/!\[([^\]\n]*)\]\(([^)\s]+)\)/g, (match, alt, url) => {
    const target = safeUrl(url);
    return target ? `<img src="${target}" alt="${alt}" loading="lazy">` : alt;
  });
  out = out.replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, (match, label, url) => {
    const target = safeUrl(url);
    return target ? `<a href="${target}" target="_blank" rel="noreferrer">${label}</a>` : label;
  });
  // A small safe subset of inline HTML survives escaping, so <u>, <br>, <sub> etc. render.
  out = out.replace(/&lt;(\/?)(u|b|i|s|em|strong|br|sub|sup|kbd|mark|small)&gt;/gi,
    (match, slash, tag) => `<${slash}${tag.toLowerCase()}>`);
  out = out.replace(/\*\*\*([^*\n]+)\*\*\*/g, '<strong><em>$1</em></strong>');
  out = out.replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>');
  out = out.replace(/(^|[^\w])__([^_\n]+)__/g, '$1<strong>$2</strong>');
  out = out.replace(/(^|[^*\w])\*([^*\n]+)\*/g, '$1<em>$2</em>');
  out = out.replace(/(^|[^_\w])_([^_\n]+)_/g, '$1<em>$2</em>');
  out = out.replace(/~~([^~\n]+)~~/g, '<del>$1</del>');
  return out.replace(/\u0000(\d+)\u0000/g, (_, index) => `<code>${codes[Number(index)]}</code>`);
}
function isTableSeparator(line) {
  return /^\s{0,3}\|?[\s:|-]*-[\s:|-]*\|?\s*$/.test(line || '') && (line || '').includes('|');
}
function isFence(line) { return /^\s{0,3}(`{3,}|~{3,})/.test(line || ''); }
function isBlockStart(line) {
  return !line || !line.trim()
    || isFence(line)
    || /^\s{0,3}#{1,6}\s/.test(line)
    || /^\s{0,3}>/.test(line)
    || /^\s{0,3}([-*+]|\d+[.)])\s+/.test(line)
    || /^\s{0,3}([-*_])(\s*\1){2,}\s*$/.test(line)
    || /^\s{0,3}\|/.test(line);
}
function splitTableRow(line) {
  return line.replace(/^\s*\|/, '').replace(/\|\s*$/, '').split('|').map(cell => cell.trim());
}
function renderMarkdown(source) {
  const text = String(source ?? '').replace(/\r\n?/g, '\n');
  const html = renderBlocks(text.split('\n')).join('');
  // Escaped model text cannot produce a disallowed tag, so the parse is skipped unless the
  // source carries one of the classic payload shapes. This runs on every streaming frame.
  return RISKY_MARKUP.test(text) ? sanitizeHtml(html) : html;
}
function renderBlocks(lines) {
  const out = [];
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    if (!line.trim()) { i++; continue; }

    const fence = /^\s{0,3}(`{3,}|~{3,})\s*([^\s`]*)\s*$/.exec(line);
    if (fence) {
      const mark = fence[1][0] === '`' ? '`' : '~';
      const size = fence[1].length;
      const close = new RegExp('^\\s{0,3}' + mark + '{' + size + ',}\\s*$');
      const body = [];
      i++;
      while (i < lines.length && !close.test(lines[i])) { body.push(lines[i]); i++; }
      i++;
      out.push(codeBlockHtml(body.join('\n'), fence[2]));
      continue;
    }
    if (/^\s{0,3}([-*_])(\s*\1){2,}\s*$/.test(line)) { out.push('<hr>'); i++; continue; }

    const heading = /^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$/.exec(line);
    if (heading) {
      const level = Math.min(heading[1].length, 5);
      out.push(`<h${level}>${inlineMd(heading[2])}</h${level}>`);
      i++;
      continue;
    }

    if (/^\s{0,3}\|/.test(line) && i + 1 < lines.length && isTableSeparator(lines[i + 1])) {
      const head = splitTableRow(line);
      const align = splitTableRow(lines[i + 1]).map(cell => /^:-+:$/.test(cell) ? 'center' : /^-+:$/.test(cell) ? 'right' : 'left');
      i += 2;
      const rows = [];
      while (i < lines.length && /^\s{0,3}\|/.test(lines[i])) { rows.push(splitTableRow(lines[i])); i++; }
      const th = head.map((cell, index) => `<th style="text-align:${align[index] || 'left'}">${inlineMd(cell)}</th>`).join('');
      const tb = rows.map(row => `<tr>${head.map((_, index) => `<td style="text-align:${align[index] || 'left'}">${inlineMd(row[index] || '')}</td>`).join('')}</tr>`).join('');
      out.push(`<table><thead><tr>${th}</tr></thead><tbody>${tb}</tbody></table>`);
      continue;
    }

    if (/^\s{0,3}>/.test(line)) {
      const body = [];
      while (i < lines.length && /^\s{0,3}>/.test(lines[i])) { body.push(lines[i].replace(/^\s{0,3}>\s?/, '')); i++; }
      out.push(`<blockquote>${renderBlocks(body).join('')}</blockquote>`);
      continue;
    }

    const bullet = /^(\s{0,12})([-*+]|\d+[.)])\s+(.*)$/.exec(line);
    if (bullet) {
      const ordered = /\d/.test(bullet[2]);
      const indent = bullet[1].length;
      const items = [];
      while (i < lines.length) {
        const item = /^(\s{0,12})([-*+]|\d+[.)])\s+(.*)$/.exec(lines[i]);
        if (!item) {
          if (lines[i].trim() && /^\s{2,}/.test(lines[i]) && items.length) {
            items[items.length - 1].extra.push(lines[i].trim());
            i++;
            continue;
          }
          break;
        }
        if (item[1].length > indent) {
          if (!items.length) break;
          items[items.length - 1].nested.push(lines[i].replace(/^\s{1,4}/, ''));
          i++;
          continue;
        }
        if (item[1].length < indent) break;
        items.push({ text: item[3], extra: [], nested: [] });
        i++;
      }
      const lis = items.map(item => {
        let html = inlineMd([item.text, ...item.extra].join(' '));
        if (item.nested.length) html += renderBlocks(item.nested).join('');
        return `<li>${html}</li>`;
      }).join('');
      out.push(ordered ? `<ol>${lis}</ol>` : `<ul>${lis}</ul>`);
      continue;
    }

    const para = [];
    while (i < lines.length && !isBlockStart(lines[i])) { para.push(lines[i].trim()); i++; }
    if (!para.length) { para.push(line.trim()); i++; }
    out.push(`<p>${inlineMd(para.join('\n')).replace(/\n/g, '<br>')}</p>`);
  }
  return out;
}

document.addEventListener('click', event => {
  const button = event.target.closest('[data-copy]');
  if (!button) return;
  const code = button.closest('.codeblk')?.querySelector('code');
  if (!code) return;
  const text = code.textContent || '';
  const mark = () => { button.textContent = '已复制'; window.setTimeout(() => { button.textContent = '复制'; }, 1400); };
  if (navigator.clipboard?.writeText) navigator.clipboard.writeText(text).then(mark).catch(() => showToast('复制失败'));
  else showToast('当前环境不支持剪贴板');
});
