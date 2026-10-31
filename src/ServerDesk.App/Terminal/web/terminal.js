// Bridge between xterm.js and the host app.
// Host -> page: window.sd.write(base64), window.sd.paste(text), window.sd.focus(), window.sd.fit()
// Page -> host: invokeCSharpAction(JSON) with {t: 'ready'|'data'|'resize'|'copy'|'paste'|'renderer', ...}
(function () {
  'use strict';

  function send(message) {
    if (typeof invokeCSharpAction === 'function') {
      invokeCSharpAction(JSON.stringify(message));
    }
  }

  const term = new Terminal({
    allowProposedApi: true, // required by the unicode11 addon
    cursorBlink: true,
    // Design: 'SF Mono','JetBrains Mono',Menlo,monospace at 12.5px on #1b1c1f.
    fontFamily: '"SF Mono", Menlo, "Cascadia Mono", Consolas, monospace',
    fontSize: 12.5,
    lineHeight: 1.2,
    scrollback: 10000,
    theme: {
      background: '#1b1c1f',
      foreground: '#e6e6e6',
      cursor: '#6cb6ff',
      selectionBackground: '#3a5a8c',
      green: '#5fd38d',
      brightGreen: '#5fd38d',
      red: '#ff6b6b',
      yellow: '#ffb547',
      blue: '#6cb6ff',
    },
  });

  const fit = new FitAddon.FitAddon();
  term.loadAddon(fit);
  term.loadAddon(new Unicode11Addon.Unicode11Addon());
  term.unicode.activeVersion = '11';

  term.open(document.getElementById('terminal'));

  let renderer = 'dom';
  try {
    const webgl = new WebglAddon.WebglAddon();
    webgl.onContextLoss(() => { webgl.dispose(); send({ t: 'renderer', name: 'dom (webgl context lost)' }); });
    term.loadAddon(webgl);
    renderer = 'webgl';
  } catch (e) {
    renderer = 'dom (webgl failed: ' + e + ')';
  }

  // Clipboard goes through the host: embedded webviews do not reliably expose the system clipboard.
  term.attachCustomKeyEventHandler((e) => {
    if (e.type !== 'keydown') return true;
    const mod = navigator.platform.startsWith('Mac') ? e.metaKey : (e.ctrlKey && e.shiftKey);
    if (!mod) return true;
    const key = e.key.toLowerCase();
    if (key === 'c' && term.hasSelection()) { send({ t: 'copy', text: term.getSelection() }); return false; }
    if (key === 'v') { send({ t: 'paste' }); return false; }
    return true;
  });

  term.onData((data) => send({ t: 'data', d: data }));
  term.onBinary((data) => send({ t: 'data', d: data }));
  term.onResize(({ cols, rows }) => send({ t: 'resize', cols, rows }));

  let pending = 0;
  new ResizeObserver(() => {
    cancelAnimationFrame(pending);
    pending = requestAnimationFrame(() => fit.fit());
  }).observe(document.getElementById('terminal'));

  window.sd = {
    write(base64) {
      const bin = atob(base64);
      const bytes = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
      term.write(bytes); // xterm decodes UTF-8 across chunk boundaries
    },
    paste(text) { term.paste(text); },
    focus() { term.focus(); },
    fit() { fit.fit(); },
  };

  fit.fit();
  term.focus();
  send({ t: 'ready', cols: term.cols, rows: term.rows, renderer });
})();
