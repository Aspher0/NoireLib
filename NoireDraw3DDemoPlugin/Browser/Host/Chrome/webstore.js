// On a Chrome Web Store detail page: a button of NoireBrowser's own that installs the extension through the host.
// The store's own button is left as it is.
(() => {
  if (window.__noireStore) return;
  const match = location.pathname.match(/\/detail\/(?:[^/]+\/)?([a-p]{32})/);
  if (!match) return;
  const id = match[1];
  let button = null;
  const labels = {
    none: 'Add to NoireBrowser',
    downloading: 'Installing…',
    installed: 'Installed in NoireBrowser',
    disabled: 'Installed, turned off',
    failed: 'Install failed: ',
  };

  const show = (state, detail) => {
    if (!button) return;
    button.textContent = labels[state] + (state === 'failed' ? (detail || '') : '');
    button.disabled = state === 'downloading' || state === 'installed';
    button.dataset.state = state;
  };

  window.__noireStore = { show };

  const mount = () => {
    if (button || !document.body) return;
    button = document.createElement('button');
    button.id = 'noire-store-install';
    button.style.cssText = 'position:fixed;right:24px;bottom:24px;z-index:2147483647;padding:12px 22px;border:0;border-radius:24px;'
      + 'background:#8ab4f8;color:#202124;font:600 14px "Segoe UI",system-ui,sans-serif;box-shadow:0 6px 20px rgba(0,0,0,.35);cursor:pointer';
    button.addEventListener('click', () => {
      if (button.disabled) return;
      show('downloading');
      CefSharp.PostMessage({ type: 'noire-extension', action: 'install', id });
    });
    document.body.appendChild(button);
    show('none');
    CefSharp.PostMessage({ type: 'noire-extension', action: 'status', id });
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', mount);
  else mount();
})();
