// Bridge between xterm.js and the host app.
// Host -> page: window.sd.write(base64), window.sd.paste(text), window.sd.focus(), window.sd.fit(), window.sd.setFontSize(px)
// Page -> host: invokeCSharpAction(JSON) with {t: 'ready'|'data'|'enter'|'lines'|'resize'|'copy'|'paste'|'shortcut'|'renderer', ...}
//   'enter' replaces a plain Enter: {line} is the input read from the screen; the host sends '\r'
//   once it has checked the line (critical commands on Production). 'lines' is input with line
//   breaks (a paste), held back the same way.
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
  // App shortcuts typed while the terminal has focus go to the host window (it never sees keys
  // the web view handles). On macOS that is ⌘ plus the key; elsewhere Ctrl+Shift plus the key, so
  // Ctrl+W, Ctrl+K, Ctrl+D… stay with the shell.
  const appKeys = new Set(['KeyK', 'KeyN', 'KeyF', 'KeyL', 'KeyT', 'KeyW', 'KeyD', 'BracketLeft', 'BracketRight', 'Comma',
    'Digit1', 'Digit2', 'Digit3', 'Digit4', 'Digit5', 'Digit6', 'Digit7']);
  term.attachCustomKeyEventHandler((e) => {
    if (e.type !== 'keydown') return true;
    const isMac = navigator.platform.startsWith('Mac');
    const mod = isMac ? e.metaKey : (e.ctrlKey && e.shiftKey);
    if (e.ctrlKey && e.key === 'Tab') {
      send({ t: 'shortcut', code: 'Tab', key: 'Tab', shift: e.shiftKey, ctrl: true });
      return false;
    }
    if (!mod) return true;
    if (appKeys.has(e.code) || e.key === '/') {
      send({ t: 'shortcut', code: e.code, key: e.key, shift: isMac && e.shiftKey, ctrl: false });
      return false;
    }
    const key = e.key.toLowerCase();
    if (key === 'c' && term.hasSelection()) { send({ t: 'copy', text: term.getSelection() }); return false; }
    if (key === 'v') { send({ t: 'paste' }); return false; }
    return true;
  });

  // Where the current input began: the cursor position at the first keystroke after a prompt.
  // Reading the line from the screen (not from keystrokes) covers history recall and tab
  // completion, and never sees input that is not echoed, such as passwords.
  let inputStart = null;

  function readInput() {
    const buffer = term.buffer.active;
    let end = buffer.baseY + buffer.cursorY;
    while (buffer.getLine(end + 1) && buffer.getLine(end + 1).isWrapped) end++;
    if (!inputStart || inputStart.y > end) return '';
    let text = '';
    for (let y = inputStart.y; y <= end; y++) {
      const line = buffer.getLine(y);
      if (!line) break;
      if (y > inputStart.y && !line.isWrapped) text += '\n';
      text += line.translateToString(true, y === inputStart.y ? inputStart.x : 0);
    }
    return text;
  }

  term.onData((data) => {
    const normal = term.buffer.active.type === 'normal'; // full-screen programs use the alternate buffer
    if (data === '\r' && normal) {
      const line = readInput();
      inputStart = null;
      send({ t: 'enter', line });
      return;
    }
    if (data.length > 1 && /[\r\n]/.test(data) && normal) {
      inputStart = null;
      send({ t: 'lines', d: data });
      return;
    }
    if (data === '\x03' || data === '\x04' || data === '\x0c' || !normal) {
      inputStart = null; // Ctrl-C, Ctrl-D, Ctrl-L start a fresh prompt
    } else if (inputStart === null) {
      const buffer = term.buffer.active;
      inputStart = { x: buffer.cursorX, y: buffer.baseY + buffer.cursorY };
    }
    send({ t: 'data', d: data });
  });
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
    setFontSize(size) {
      if (term.options.fontSize === size) return;
      term.options.fontSize = size; // the resize observer does not see it: refit, which reports the new size
      fit.fit();
    },
  };

  fit.fit();
  term.focus();
  send({ t: 'ready', cols: term.cols, rows: term.rows, renderer });
})();
