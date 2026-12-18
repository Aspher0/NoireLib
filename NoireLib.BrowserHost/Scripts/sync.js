// Runs in every page. Reports what the viewer does (scroll, click, typing, media) to the host as sync events, and
// applies the same events when they come from another viewer. Events are plain JSON so a plugin can carry them over
// any transport. Applied events are marked so they are not reported back.
(() => {
  if (window.__noireSync) return;
  const post = e => { try { CefSharp.PostMessage({ type: 'noire-sync', json: JSON.stringify(e) }); } catch (_) {} };
  let applying = 0;
  const throttle = (fn, ms) => { let t = 0, pending = null; return (...a) => { const now = Date.now(); if (now - t >= ms) { t = now; fn(...a); } else { clearTimeout(pending); pending = setTimeout(() => { t = Date.now(); fn(...a); }, ms - (now - t)); } }; };

  // A selector that finds the element again on the other side: id, then a path of tags and sibling indexes.
  function pathOf(el) {
    if (!el || el.nodeType !== 1) return '';
    if (el.id && document.querySelectorAll('#' + CSS.escape(el.id)).length === 1) return '#' + CSS.escape(el.id);
    const parts = [];
    while (el && el.nodeType === 1 && el !== document.documentElement) {
      let part = el.localName;
      if (el.id && document.querySelectorAll('#' + CSS.escape(el.id)).length === 1) { parts.unshift('#' + CSS.escape(el.id)); return parts.join('>'); }
      const parent = el.parentElement;
      if (parent) {
        const same = Array.from(parent.children).filter(c => c.localName === el.localName);
        if (same.length > 1) part += ':nth-of-type(' + (same.indexOf(el) + 1) + ')';
      }
      parts.unshift(part);
      el = parent;
    }
    return parts.join('>');
  }
  const find = sel => { try { return sel ? document.querySelector(sel) : null; } catch (_) { return null; } };

  // ---- report
  window.addEventListener('scroll', throttle(() => { if (applying) return; post({ kind: 'scroll', x: window.scrollX, y: window.scrollY, h: document.documentElement.scrollHeight, t: Date.now() }); }, 120), { passive: true, capture: true });
  document.addEventListener('click', e => {
    if (applying || !e.isTrusted) return;
    const r = e.target.getBoundingClientRect();
    post({ kind: 'click', sel: pathOf(e.target), x: Math.round(e.clientX - r.left), y: Math.round(e.clientY - r.top), button: e.button, t: Date.now() });
  }, true);
  const inputReport = throttle(el => { if (applying) return; post({ kind: 'input', sel: pathOf(el), value: el.isContentEditable ? el.innerText : el.value, t: Date.now() }); }, 150);
  document.addEventListener('input', e => { const el = e.target; if (el && (el.value !== undefined || el.isContentEditable)) inputReport(el); }, true);
  document.addEventListener('keydown', e => { if (applying || !e.isTrusted) return; if (e.key === 'Enter' || e.key === 'Escape') post({ kind: 'key', sel: pathOf(e.target), key: e.key, ctrl: e.ctrlKey, shift: e.shiftKey, t: Date.now() }); }, true);
  const mediaEvent = e => {
    if (applying) return;
    const m = e.target;
    if (!(m instanceof HTMLMediaElement)) return;
    post({ kind: 'media', sel: pathOf(m), action: e.type, time: m.currentTime, rate: m.playbackRate, volume: m.volume, muted: m.muted, paused: m.paused, src: (m.currentSrc || '').slice(0, 200), t: Date.now() });
  };
  for (const type of ['play', 'pause', 'seeked', 'ratechange', 'volumechange']) document.addEventListener(type, mediaEvent, true);
  const timeReport = throttle(e => { if (applying) return; const m = e.target; if (m instanceof HTMLMediaElement && !m.paused) post({ kind: 'time', sel: pathOf(m), time: m.currentTime, t: Date.now() }); }, 5000);
  document.addEventListener('timeupdate', timeReport, true);
  window.addEventListener('hashchange', () => { if (!applying) post({ kind: 'hash', hash: location.hash, t: Date.now() }); });

  // ---- apply
  window.__noireSync = {
    apply(json) {
      let e; try { e = typeof json === 'string' ? JSON.parse(json) : json; } catch (_) { return; }
      applying++;
      try {
        switch (e.kind) {
          case 'scroll': window.scrollTo(e.x, e.y); break;
          case 'hash': if (location.hash !== e.hash) location.hash = e.hash; break;
          case 'click': { const el = find(e.sel); if (el) { const r = el.getBoundingClientRect(); const init = { bubbles: true, cancelable: true, clientX: r.left + (e.x || 0), clientY: r.top + (e.y || 0), button: e.button || 0 }; el.dispatchEvent(new MouseEvent('mousedown', init)); el.dispatchEvent(new MouseEvent('mouseup', init)); el.dispatchEvent(new MouseEvent('click', init)); if (el.focus) el.focus(); } break; }
          case 'input': { const el = find(e.sel); if (el) { if (el.isContentEditable) el.innerText = e.value; else { const proto = Object.getPrototypeOf(el); const d = Object.getOwnPropertyDescriptor(proto, 'value'); if (d && d.set) d.set.call(el, e.value); else el.value = e.value; } el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); } break; }
          case 'key': { const el = find(e.sel) || document.activeElement; if (el) { const init = { bubbles: true, cancelable: true, key: e.key, code: e.key === 'Enter' ? 'Enter' : 'Escape', ctrlKey: !!e.ctrl, shiftKey: !!e.shift }; el.dispatchEvent(new KeyboardEvent('keydown', init)); el.dispatchEvent(new KeyboardEvent('keyup', init)); if (e.key === 'Enter' && el.form && el.form.requestSubmit) el.form.requestSubmit(); } break; }
          case 'media': case 'time': {
            let m = find(e.sel);
            if (!m && e.src) m = Array.from(document.querySelectorAll('video,audio')).find(x => (x.currentSrc || '').slice(0, 200) === e.src);
            if (!m) m = document.querySelector('video,audio');
            if (!(m instanceof HTMLMediaElement)) break;
            if (typeof e.time === 'number' && Math.abs(m.currentTime - e.time) > (e.kind === 'time' ? 1.5 : 0.5)) m.currentTime = e.time;
            if (e.kind === 'media') {
              if (typeof e.rate === 'number' && m.playbackRate !== e.rate) m.playbackRate = e.rate;
              if (typeof e.volume === 'number' && m.volume !== e.volume) m.volume = e.volume;
              if (typeof e.muted === 'boolean' && m.muted !== e.muted) m.muted = e.muted;
              if (e.action === 'play' || (e.paused === false && m.paused)) m.play().catch(() => {});
              else if (e.action === 'pause' || (e.paused === true && !m.paused)) m.pause();
            }
            break;
          }
        }
      } finally { setTimeout(() => { applying--; }, 60); }
    }
  };
})();
