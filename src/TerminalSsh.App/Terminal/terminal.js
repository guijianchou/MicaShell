(() => {
  'use strict';

  const bridge = window.chrome?.webview;
  const send = (message) => bridge?.postMessage(message);
  const utf8 = new TextEncoder();
  let copyOnSelect = false;
  const dark = {
    background: '#11161d', foreground: '#dde5eb', cursor: '#79dbc5',
    cursorAccent: '#11161d', selectionBackground: '#2c534c',
    selectionInactiveBackground: '#24353a',
    black: '#1f252d', red: '#ed8594', green: '#8ad3a0', yellow: '#e5c58c',
    blue: '#80b8ef', magenta: '#c5a0e8', cyan: '#79d2d1', white: '#d5dce4',
    brightBlack: '#7e8994', brightRed: '#ffa7b0', brightGreen: '#b5e6bf',
    brightYellow: '#f7dfa6', brightBlue: '#a6d0fa', brightMagenta: '#dbbaf5',
    brightCyan: '#a0ece7', brightWhite: '#f4f8fb'
  };
  const light = {
    background: '#fafbfd', foreground: '#24313b', cursor: '#0b856e',
    cursorAccent: '#fafbfd', selectionBackground: '#c7e3dc',
    selectionInactiveBackground: '#dce6e9',
    black: '#26313b', red: '#b22b42', green: '#29783d', yellow: '#8b650e',
    blue: '#2167ad', magenta: '#8340a3', cyan: '#087d80', white: '#d9dfe5',
    brightBlack: '#657582', brightRed: '#c5334b', brightGreen: '#35864a',
    brightYellow: '#997219', brightBlue: '#3176b9', brightMagenta: '#9455b2',
    brightCyan: '#148b8f', brightWhite: '#f7f9fa'
  };

  const terminal = new Terminal({
    cursorBlink: !window.matchMedia('(prefers-reduced-motion: reduce)').matches,
    cursorStyle: 'bar', cursorWidth: 2,
    fontFamily: "Consolas, 'Courier New', monospace",
    fontSize: 14, fontWeight: '400', fontWeightBold: '600', lineHeight: 1.14,
    scrollback: 10000, theme: dark, allowProposedApi: false,
    screenReaderMode: true, rightClickSelectsWord: true,
    convertEol: false, drawBoldTextInBrightColors: false
  });
  const fit = new FitAddon.FitAddon();
  terminal.loadAddon(fit);
  terminal.open(document.getElementById('terminal'));
  terminal.textarea?.setAttribute('aria-label', 'SSH terminal input.');

  function encode(bytes) {
    let binary = '';
    for (let offset = 0; offset < bytes.length; offset += 8192) {
      binary += String.fromCharCode(...bytes.subarray(offset, offset + 8192));
    }
    return btoa(binary);
  }

  terminal.onData((data) => send({ type: 'input', data: encode(utf8.encode(data)) }));
  // Mouse reports may contain arbitrary 8-bit data, so do not UTF-8 encode onBinary.
  terminal.onBinary((data) => send({
    type: 'input', data: encode(Uint8Array.from(data, (character) => character.charCodeAt(0) & 255))
  }));
  terminal.onResize(({ cols, rows }) => send({ type: 'resize', columns: cols, rows }));
  terminal.onSelectionChange(() => {
    if (!copyOnSelect || !terminal.hasSelection()) return;
    const text = terminal.getSelection();
    if (text.length > 0) send({ type: 'copy', text });
  });

  // Remember the keydown decision until keyup. Selection or modifier changes
  // during a copy gesture must not leak a later repeat as a shell interrupt.
  const clipboardKeys = new Map();
  const keyResult = (event, handled) => {
    if (handled) event.preventDefault();
    return !handled;
  };
  terminal.attachCustomKeyEventHandler((event) => {
    if (event.code !== 'KeyC' && event.code !== 'KeyV') return true;
    if (event.type === 'keyup') {
      const handled = clipboardKeys.get(event.code) === true;
      clipboardKeys.delete(event.code);
      return keyResult(event, handled);
    }
    if (event.type !== 'keydown') return keyResult(event, clipboardKeys.get(event.code) === true);
    if (event.repeat && clipboardKeys.has(event.code))
      return keyResult(event, clipboardKeys.get(event.code));

    const handled = event.ctrlKey && !event.altKey && !event.metaKey &&
      (event.code === 'KeyV' || event.shiftKey || terminal.hasSelection());
    clipboardKeys.set(event.code, handled);
    if (!handled) return true;
    if (!event.repeat) {
      if (event.code === 'KeyV') send({ type: 'paste-request' });
      else if (terminal.hasSelection()) send({ type: 'copy', text: terminal.getSelection() });
    }
    return keyResult(event, true);
  });
  window.addEventListener('blur', () => clipboardKeys.clear());

  let frame = 0;
  function fitToHost() {
    const host = document.getElementById('terminal');
    if (!host || host.clientWidth <= 0 || host.clientHeight <= 0) return;
    fit.fit();
    // Guard against fractional DPI subpixel rounding overflowing the bottom edge.
    const screen = host.querySelector?.('.xterm-screen');
    if (screen && typeof screen.getBoundingClientRect === 'function' && typeof host.getBoundingClientRect === 'function') {
      const overflow = screen.getBoundingClientRect().bottom - host.getBoundingClientRect().bottom;
      if (overflow > 0.5 && terminal.rows > 1) terminal.resize(terminal.cols, terminal.rows - 1);
    }
  }
  function scheduleFit() {
    if (frame) cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => {
      frame = 0;
      fitToHost();
    });
  }
  new ResizeObserver(scheduleFit).observe(document.getElementById('terminal'));
  window.addEventListener('resize', scheduleFit);
  document.fonts?.ready.then(scheduleFit);

  bridge?.addEventListener('message', ({ data: message }) => {
    if (!message || typeof message !== 'object') return;
    switch (message.type) {
      case 'output':
        if (typeof message.data !== 'string') return;
        try {
          const binary = atob(message.data);
          terminal.write(Uint8Array.from(binary, (character) => character.charCodeAt(0)));
        } catch { /* Invalid host messages never become terminal input. */ }
        break;
      case 'clear': terminal.clear(); break;
      case 'copy-selection':
        if (terminal.hasSelection()) send({ type: 'copy', text: terminal.getSelection() });
        break;
      // A replacement SSH shell must not inherit alternate-screen or input modes
      // left behind by a disconnected full-screen application.
      case 'reset': terminal.reset(); scheduleFit(); break;
      case 'focus':
        window.focus();
        terminal.focus();
        terminal.textarea?.focus();
        scheduleFit();
        break;
      case 'paste':
        if (typeof message.text === 'string') terminal.paste(message.text);
        break;
      case 'font':
        if (Number.isFinite(message.size)) {
          terminal.options.fontSize = Math.max(10, Math.min(30, Math.round(message.size)));
          scheduleFit();
        }
        break;
      case 'preferences':
        if (Number.isFinite(message.scrollback))
          terminal.options.scrollback = Math.max(1000, Math.min(100000, Math.round(message.scrollback)));
        if (typeof message.cursorBlink === 'boolean')
          terminal.options.cursorBlink = message.cursorBlink && !window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        if (typeof message.copyOnSelect === 'boolean') copyOnSelect = message.copyOnSelect;
        break;
      case 'theme': {
        const isLight = message.theme === 'light';
        terminal.options.theme = isLight ? light : dark;
        document.documentElement.style.setProperty('--terminal-background', isLight ? light.background : dark.background);
        document.documentElement.style.setProperty('--scrollbar-thumb', isLight ? 'rgba(60, 78, 96, 0.25)' : 'rgba(160, 178, 198, 0.28)');
        document.documentElement.style.setProperty('--scrollbar-thumb-hover', isLight ? 'rgba(60, 78, 96, 0.45)' : 'rgba(160, 178, 198, 0.48)');
        document.documentElement.style.colorScheme = isLight ? 'light' : 'dark';
        break;
      }
      case 'language': {
        const isChinese = message.language === 'zh-CN';
        document.documentElement.lang = isChinese ? 'zh-CN' : 'en-US';
        document.title = isChinese ? 'SSH 终端' : 'SSH terminal';
        document.getElementById('terminal').setAttribute('aria-label', isChinese ? '交互式 SSH 终端' : 'Interactive SSH terminal');
        terminal.textarea?.setAttribute('aria-label', isChinese
          ? 'SSH 终端输入'
          : 'SSH terminal input.');
        break;
      }
      case 'message':
        if (typeof message.text === 'string') {
          const text = message.text.replace(/[\x00-\x1f\x7f-\x9f]/g, ' ');
          terminal.write(`\r\n\x1b[38;2;126;164;171m[Terminal SSH] ${text}\x1b[0m\r\n`);
        }
        break;
    }
  });

  // Clipboard data is mediated by the native host, keeping browser permissions unnecessary.
  document.addEventListener('contextmenu', (event) => event.preventDefault());
  send({ type: 'ready' });
  fitToHost();
  send({ type: 'resize', columns: terminal.cols, rows: terminal.rows });
  terminal.focus();
})();
