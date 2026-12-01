(() => {
  'use strict';

  const bridge = window.chrome?.webview;
  const frontendRevision = 'ssh-mica-transparent-20261201';
  const send = (message) => bridge?.postMessage(message);
  const utf8 = new TextEncoder();
  let copyOnSelect = false;
  let active = true;
  let fontSize = 14;
  const monospaceFonts = "Consolas, 'Courier New', monospace";
  function visibleHost() {
    const host = document.getElementById('terminal');
    return active && host?.clientWidth > 0 && host.clientHeight > 0 ? host : null;
  }
  function applyVisibleFontSize() {
    // xterm's DOM fallback retains its previous valid character metrics when
    // measured at zero size. Leave its options untouched until the host is visible.
    if (!visibleHost()) return false;
    if (terminal.options.fontSize !== fontSize) {
      terminal.options.fontSize = fontSize;
      return true;
    }
    return false;
  }
  function updateFont() {
    if (applyVisibleFontSize()) scheduleFit();
  }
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
    // Transparent WebView/WinUI composition reveals the window's Mica material.
    background: '#00000000', foreground: '#30363d', cursor: '#08765f',
    cursorAccent: '#f4f5f6', selectionBackground: '#cbd4de',
    selectionInactiveBackground: '#d7dce2',
    black: '#26313b', red: '#b22b42', green: '#267139', yellow: '#82600e',
    blue: '#2167ad', magenta: '#8340a3', cyan: '#087378', white: '#d9dfe5',
    brightBlack: '#58636f', brightRed: '#c5334b', brightGreen: '#35864a',
    brightYellow: '#997219', brightBlue: '#3176b9', brightMagenta: '#9455b2',
    brightCyan: '#148b8f', brightWhite: '#f7f9fa'
  };

  const terminal = new Terminal({
    cursorBlink: !window.matchMedia('(prefers-reduced-motion: reduce)').matches,
    cursorStyle: 'bar', cursorWidth: 2,
    fontFamily: monospaceFonts,
    fontSize: 14, fontWeight: '400', fontWeightBold: '600', lineHeight: 1.14,
    scrollback: 10000, theme: dark, allowProposedApi: false, allowTransparency: true,
    screenReaderMode: true, rightClickSelectsWord: false,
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
    if (event.code !== 'KeyC' && event.code !== 'KeyV' && event.code !== 'Insert') return true;
    if (event.type === 'keyup') {
      const handled = clipboardKeys.get(event.code) === true;
      clipboardKeys.delete(event.code);
      return keyResult(event, handled);
    }
    if (event.type !== 'keydown') return keyResult(event, clipboardKeys.get(event.code) === true);
    if (event.repeat && clipboardKeys.has(event.code))
      return keyResult(event, clipboardKeys.get(event.code));

    const isCtrlCopy = event.code === 'KeyC' && event.ctrlKey && !event.altKey && !event.metaKey &&
      (event.shiftKey || terminal.hasSelection());
    const isCtrlPaste = event.code === 'KeyV' && event.ctrlKey && !event.altKey && !event.metaKey;
    const isCopyInsert = event.code === 'Insert' && event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey;
    const isPasteInsert = event.code === 'Insert' && event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey;
    const handled = isCtrlCopy || isCtrlPaste || isCopyInsert || isPasteInsert;
    clipboardKeys.set(event.code, handled);
    if (!handled) return true;
    if (!event.repeat) {
      if (isCtrlPaste || isPasteInsert) send({ type: 'paste-request' });
      else if (terminal.hasSelection()) send({ type: 'copy', text: terminal.getSelection() });
    }
    return keyResult(event, true);
  });
  window.addEventListener('blur', () => clipboardKeys.clear());

  let frame = 0;
  function fitToHost() {
    const host = visibleHost();
    if (!host) return;
    applyVisibleFontSize();
    fit.fit();
    // Guard against fractional DPI subpixel rounding overflowing the bottom edge.
    const screen = host.querySelector?.('.xterm-screen');
    if (screen && typeof screen.getBoundingClientRect === 'function' && typeof host.getBoundingClientRect === 'function') {
      const overflow = screen.getBoundingClientRect().bottom - host.getBoundingClientRect().bottom;
      if (overflow > 0.5 && terminal.rows > 1) terminal.resize(terminal.cols, terminal.rows - 1);
    }
    terminal.refresh(0, terminal.rows - 1);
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
          const bytes = Uint8Array.from(binary, (character) => character.charCodeAt(0));
          terminal.write(bytes, () => {
            if (Number.isSafeInteger(message.id)) send({ type: 'output-ack', id: message.id });
          });
        } catch {
          // A renderer refusal must be visible to the producer. It must never be
          // treated as successful consumption, otherwise subsequent data is lost.
          if (Number.isSafeInteger(message.id)) send({ type: 'output-error', id: message.id });
        }
        break;
      case 'clear': terminal.clear(); break;
      case 'select-all': terminal.selectAll(); break;
      // A replacement SSH shell must not inherit alternate-screen or input modes
      // left behind by a disconnected full-screen application. Queue CAN + RIS
      // with the output: synchronous reset can run before pending old writes.
      // CAN also terminates an incomplete OSC/CSI/DCS from the previous shell.
      case 'reset': terminal.write('\x18\x1bc', scheduleFit); break;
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
          fontSize = Math.max(10, Math.min(30, Math.round(message.size)));
          updateFont();
        }
        break;
      case 'visibility':
        if (typeof message.active !== 'boolean') break;
        active = message.active;
        if (active) scheduleFit();
        else {
          if (frame) cancelAnimationFrame(frame);
          frame = 0;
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
          // Status lines have no background of their own, even if the remote TUI
          // left a colored background or inverse-video attribute active.
          terminal.write(`\x1b[0m\x1b[49m\r\n\x1b[90m[MicaShell] ${text}\x1b[0m\r\n`);
        }
        break;
    }
  });

  // Clipboard and context-menu actions are mediated by the native WinUI host.
  document.addEventListener('contextmenu', (event) => {
    event.preventDefault();
    const selection = terminal.hasSelection() ? terminal.getSelection() : '';
    send({
      type: 'context-menu',
      x: Number.isFinite(event.clientX) ? event.clientX : 0,
      y: Number.isFinite(event.clientY) ? event.clientY : 0,
      hasSelection: selection.length > 0,
      selection
    });
  });
  send({ type: 'ready', revision: frontendRevision });
  fitToHost();
  send({ type: 'resize', columns: terminal.cols, rows: terminal.rows });
  terminal.focus();
})();
