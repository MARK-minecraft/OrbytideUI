namespace NativeAssistantPrototype;

/// <summary>
/// Injected into every document through WebView2's AddScriptToExecuteOnDocumentCreatedAsync.
/// It only mounts itself on the loopback IDE pages, so the chat UI is untouched. The floating
/// ball replaces the old full-width bar that covered the IDE tab strip.
/// </summary>
internal static class IdeOverlay
{
    public const string Script = """
(function () {
  if (window.top !== window) return;
  if (!/^https?:\/\/(localhost|127\.0\.0\.1):30\d\d/.test(location.href)) return;
  if (!window.chrome || !window.chrome.webview) return;

  function mount() {
    if (document.getElementById('__orbytide_ball')) return;
    var host = document.createElement('div');
    host.id = '__orbytide_ball';
    host.title = 'OrbytideUI · 拖动移动，点击展开菜单';
    host.textContent = '⌂';
    host.style.cssText = 'position:fixed;z-index:2147483647;left:16px;top:16px;width:44px;height:44px;' +
      'border-radius:50%;background:#1f1f1f;color:#fff;box-shadow:0 6px 22px rgba(0,0,0,.38);' +
      'display:flex;align-items:center;justify-content:center;cursor:grab;user-select:none;' +
      'font:20px/1 sans-serif;opacity:.92;touch-action:none;border:1px solid rgba(255,255,255,.18)';

    var menu = document.createElement('div');
    menu.style.cssText = 'position:absolute;left:52px;top:0;display:none;flex-direction:column;' +
      'gap:2px;padding:7px;background:#1f1f1f;border:1px solid #444;border-radius:10px;' +
      'box-shadow:0 10px 28px rgba(0,0,0,.45);white-space:nowrap;color:#fff;cursor:default';

    function addItem(label, message) {
      var button = document.createElement('button');
      button.textContent = label;
      button.style.cssText = 'background:none;border:0;color:#fff;text-align:left;padding:7px 11px;' +
        'cursor:pointer;border-radius:6px;font:12px/1.4 sans-serif';
      button.onmouseenter = function () { button.style.background = '#333'; };
      button.onmouseleave = function () { button.style.background = 'none'; };
      button.onclick = function (event) {
        event.stopPropagation();
        menu.style.display = 'none';
        window.chrome.webview.postMessage({ type: message });
      };
      menu.appendChild(button);
    }
    addItem('← 返回对话', 'ide.back');
    addItem('在浏览器中打开', 'ide.browser');
    addItem('停止 IDE', 'ide.stop');
    host.appendChild(menu);
    document.documentElement.appendChild(host);

    var dragging = false, moved = false, startX = 0, startY = 0, originX = 0, originY = 0;
    host.addEventListener('pointerdown', function (event) {
      if (event.target !== host) return;
      dragging = true; moved = false;
      startX = event.clientX; startY = event.clientY;
      var rect = host.getBoundingClientRect();
      originX = rect.left; originY = rect.top;
      try { host.setPointerCapture(event.pointerId); } catch (error) {}
      host.style.cursor = 'grabbing';
    });
    host.addEventListener('pointermove', function (event) {
      if (!dragging) return;
      var dx = event.clientX - startX, dy = event.clientY - startY;
      if (Math.abs(dx) + Math.abs(dy) > 4) moved = true;
      var x = Math.max(0, Math.min(window.innerWidth - 44, originX + dx));
      var y = Math.max(0, Math.min(window.innerHeight - 44, originY + dy));
      host.style.left = x + 'px';
      host.style.top = y + 'px';
    });
    host.addEventListener('pointerup', function (event) {
      if (!dragging) return;
      dragging = false;
      host.style.cursor = 'grab';
      try { host.releasePointerCapture(event.pointerId); } catch (error) {}
      if (!moved) menu.style.display = menu.style.display === 'none' ? 'flex' : 'none';
    });
    document.addEventListener('pointerdown', function (event) {
      if (!host.contains(event.target)) menu.style.display = 'none';
    }, true);
  }

  if (document.documentElement) mount();
  else document.addEventListener('DOMContentLoaded', mount);
})();
""";
}
