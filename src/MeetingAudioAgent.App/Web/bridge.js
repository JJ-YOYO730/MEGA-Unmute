// Bridge between the bundled page and the desktop app (WebView2 postMessage).
(() => {
  const host = window.chrome && window.chrome.webview;
  const waiting = new Map();
  const listeners = new Map();
  let next = 1;

  if (host) window.addEventListener('keydown', e => {
    if (e.ctrlKey && !e.altKey && !e.shiftKey && !e.metaKey && e.key.toLowerCase() === 'k') {
      e.preventDefault();
      e.stopPropagation();
      if (!e.repeat) host.postMessage({ method: 'shell-command-palette' });
    }
  }, true);

  if (host) host.addEventListener('message', e => {
    const msg = e.data;
    if (window.bridgeDebug) window.bridgeLog('recv ' + (msg && (msg.event || msg.id)));
    if (msg && msg.id !== undefined && waiting.has(String(msg.id))) {
      const { resolve, reject } = waiting.get(String(msg.id));
      waiting.delete(String(msg.id));
      msg.ok ? resolve(msg.result) : reject(new Error(msg.error || '操作未完成'));
      return;
    }
    if (msg && msg.event) (listeners.get(msg.event) || []).forEach(f => f(msg.data));
  });

  window.bridge = {
    available: !!host,
    call(method, args) {
      if (!host) return Promise.reject(new Error('仅在 Unmute 中可用'));
      const id = String(next++);
      return new Promise((resolve, reject) => {
        waiting.set(id, { resolve, reject });
        host.postMessage({ id, method, args: args ?? null });
      });
    },
    on(name, f) { (listeners.get(name) || listeners.set(name, []).get(name)).push(f); },
    ready() { return this.call('ready'); }
  };

  // Report page errors to the app log.
  const report = text => { try { host && host.postMessage({ method: 'log', args: { text: String(text).slice(0, 2000) } }); } catch { } };
  window.addEventListener('error', e => report(`${e.message} @ ${e.filename}:${e.lineno}`));
  window.addEventListener('unhandledrejection', e => report('unhandled: ' + (e.reason && e.reason.stack || e.reason)));
  window.bridgeLog = report;

  // Small DOM helpers shared by pages.
  window.$ = (s, r = document) => r.querySelector(s);
  window.$$ = (s, r = document) => [...r.querySelectorAll(s)];
  window.esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  window.icon = id => `<svg class="i" aria-hidden="true"><use href="#i-${id}"/></svg>`;
  window.personAvatar = name => {
    const surname = /^(欧阳|司马|上官|诸葛|东方|皇甫|尉迟|公孙|令狐|慕容|司徒|夏侯|长孙|宇文)/u.exec(name)?.[0];
    const face = document.createElement('span');
    face.className = 'person-avatar';
    // Unidentified speakers get a neutral dashed avatar instead of a bare number.
    const unknown = !name || /^(说话人|发言人) ?\d+$/u.test(name);
    if (unknown) face.classList.add('unknown');
    face.textContent = unknown ? '' : surname || [...name][0];
    face.title = name || '负责人待定';
    const hash = [...name].reduce((value, char) => (31 * value + char.codePointAt(0)) >>> 0, 0);
    face.style.setProperty('--hue', `${202 + hash % 55}deg`);
    return face;
  };

  const motion = matchMedia('(prefers-reduced-motion: reduce)'), enteredLists = new WeakSet();
  window.enterList = (list, selector) => {
    if (enteredLists.has(list)) return;
    const rows = $$(selector, list).filter(row => !row.closest('details:not([open])')).slice(0, 8);
    if (!rows.length) return;
    enteredLists.add(list);
    if (!motion.matches) rows.forEach((row, index) => {
      row.style.setProperty('--stagger-index', index);
      row.classList.add('list-enter');
    });
  };
  function enterPage() {
    if (motion.matches) return;
    for (const page of $$('main')) {
      page.classList.remove('page-enter');
      void page.offsetWidth;
      page.classList.add('page-enter');
    }
  }
  bridge.on('page-enter', enterPage);
  window.toast = (text, undo, tone = 'success') => {
    if (!host) return;
    void bridge.call('shell-toast', { text, undo: !!undo, tone }).then(async confirmed => {
      if (!confirmed) return;
      try { await undo(); }
      catch (error) { toast(error.message, null, 'error'); }
    }, error => report(error.message));
  };

  window.loadingList = label => `<div class="skeleton-list" role="status"><span>${esc(label)}</span>${'<div class="skeleton-row" aria-hidden="true"><i></i><i></i></div>'.repeat(3)}</div>`;
  bridge.on('list-error', ({ text }) => {
    $$('.skeleton-list').forEach(node => { node.textContent = '未能读取列表。请重新打开页面后重试。'; });
    toast(text, null, 'error');
  });
  document.addEventListener('DOMContentLoaded', () => {
    $$('[data-skeleton]:empty').forEach(node => { node.innerHTML = loadingList(node.dataset.skeleton); });
    enterPage();
  });
})();
