'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const test = require('node:test');
const source = fs.readFileSync(path.join(__dirname, '..', 'terminal.js'), 'utf8');

function boot(Backend, host) {
  const messages = [];
  const handlers = {};
  const frames = new Map();
  let nextFrame = 0;
  let fitCalls = 0;
  let terminal;
  const root = host ?? { clientWidth: 800, clientHeight: 600, setAttribute(name, value) { this[name] = value; } };
  class FakeTerminal {
    constructor(options) { terminal = this; this.options = options; this.cols = 80; this.rows = 24; this.writes = []; }
    loadAddon() {}
    open() {}
    onData(callback) { this.input = callback; }
    onBinary(callback) { this.binary = callback; }
    onResize(callback) { this.resize = callback; }
    onSelectionChange(callback) { this.selectionChanged = callback; }
    attachCustomKeyEventHandler(callback) { this.key = callback; }
    write(data) { this.writes.push(data); }
    focus() {}
    refresh() { this.refreshes = (this.refreshes ?? 0) + 1; }
    clear() { this.cleared = true; }
    selectAll() { this.selectedAll = true; }
    paste(text) { this.pasted = text; }
    hasSelection() { return !!this.selection; }
    getSelection() { return this.selection; }
  }
  const webview = {
    postMessage(message) { messages.push(JSON.parse(JSON.stringify(message))); },
    addEventListener(type, callback) { handlers[type] = callback; }
  };
  const context = vm.createContext({
    window: { chrome: { webview }, matchMedia: () => ({ matches: false }),
      getComputedStyle: (element) => element.computedStyle,
      addEventListener(type, callback) { handlers[`window:${type}`] = callback; } },
    document: {
      getElementById: () => root,
      querySelector: (selector) => root.querySelector?.(selector),
      documentElement: { style: { setProperty() {} } },
      addEventListener(type, callback) { handlers[`document:${type}`] = callback; }
    },
    Terminal: class extends (Backend ?? FakeTerminal) {
      constructor(options) { super(options); terminal = this; }
    },
    FitAddon: { FitAddon: class { fit() { fitCalls++; } } },
    ResizeObserver: class { constructor(callback) { handlers.resizeObserver = callback; } observe() {} },
    requestAnimationFrame: (callback) => { const id = ++nextFrame; frames.set(id, callback); return id; },
    cancelAnimationFrame: (id) => frames.delete(id),
    TextEncoder, Uint8Array, atob, btoa
  });
  vm.runInContext(source, context);
  return {
    terminal, messages, document: context.document, root,
    receive: (data) => handlers.message({ data }),
    blur: () => handlers['window:blur'](),
    contextMenu: (event) => handlers['document:contextmenu'](event),
    resizeHost: () => handlers.resizeObserver(),
    flushAnimationFrames: () => { const callbacks = [...frames.values()]; frames.clear(); callbacks.forEach((callback) => callback()); },
    fitCalls: () => fitCalls
  };
}

test('announces a ready terminal and its initial dimensions', () => {
  const { terminal, messages } = boot();
  assert.equal(messages[0].type, 'ready');
  assert.equal(messages[0].revision, 'ssh-mica-transparent-20261201');
  assert.equal(messages[1].columns, 80);
  assert.equal(messages[1].rows, 24);
  assert.equal(terminal.options.scrollback, 10000);
  assert.equal(terminal.options.screenReaderMode, true);
  assert.equal(terminal.options.fontFamily, "Consolas, 'Courier New', monospace");
  assert.equal(terminal.options.fontSize, 14);
});

test('Unicode keyboard input is UTF-8 while binary mouse reports preserve bytes', () => {
  const { terminal, messages } = boot();
  terminal.input('你好 👋\r');
  assert.equal(Buffer.from(messages.at(-1).data, 'base64').toString('utf8'), '你好 👋\r');
  terminal.binary('\u00ff\u0080\u0000');
  assert.deepEqual([...Buffer.from(messages.at(-1).data, 'base64')], [255, 128, 0]);
});

test('split UTF-8 output reaches xterm as unchanged byte chunks', () => {
  const { terminal, receive } = boot();
  receive({ type: 'output', data: Buffer.from([0xe4, 0xbd]).toString('base64') });
  receive({ type: 'output', data: Buffer.from([0xa0]).toString('base64') });
  assert.deepEqual(Array.from(terminal.writes[0]), [0xe4, 0xbd]);
  assert.deepEqual(Array.from(terminal.writes[1]), [0xa0]);
  receive({ type: 'output', data: '*' });
  assert.equal(terminal.writes.length, 2);
});

test('output acknowledgement follows parser completion and renderer refusal reports failure', () => {
  let complete;
  class DelayedTerminal {
    constructor(options) { this.options = options; this.cols = 80; this.rows = 24; }
    open() {} loadAddon() {} focus() {} refresh() {}
    onData() {} onBinary() {} onResize() {} onSelectionChange() {} attachCustomKeyEventHandler() {}
    write(bytes, callback) { complete = callback; }
  }
  const delayed = boot(DelayedTerminal);
  delayed.receive({ type: 'output', id: 51, data: Buffer.from('中文\x1b[31m').toString('base64') });
  assert.equal(delayed.messages.some(message => message.type === 'output-ack'), false);
  complete();
  assert.deepEqual(delayed.messages.at(-1), { type: 'output-ack', id: 51 });
  class RefusingTerminal extends DelayedTerminal { write() { throw new Error('renderer full'); } }
  const refused = boot(RefusingTerminal);
  refused.receive({ type: 'output', id: 52, data: Buffer.from('must not disappear').toString('base64') });
  assert.deepEqual(refused.messages.at(-1), { type: 'output-error', id: 52 });
  assert.equal(refused.messages.some(message => message.type === 'output-ack'), false);
});

test('more than the previous xterm overflow threshold renders in acknowledged chunks without losing the final marker', async () => {
  const { Terminal: Xterm } = require('../vendor/xterm.js');
  class ParserTerminal extends Xterm { open() {} loadAddon() {} focus() {} }
  const { terminal, receive, messages } = boot(ParserTerminal);
  const data = Buffer.alloc(65536, 13).toString('base64');
  let previousId = 0;
  try {
    for (let id = 1; id <= 780; id++) {
      receive({ type: 'output', id, data });
      await new Promise(resolve => terminal.write('', resolve));
      assert.deepEqual(messages.at(-1), { type: 'output-ack', id });
      assert.equal(terminal._core._writeBuffer._pendingData, 0);
      previousId = id;
    }
    receive({ type: 'output', id: previousId + 1, data: Buffer.from('FINAL-FLOW-MARKER 你好').toString('base64') });
    await new Promise(resolve => terminal.write('', resolve));
    assert.equal(terminal.buffer.active.getLine(0).translateToString(true), 'FINAL-FLOW-MARKER 你好');
    assert.equal(messages.some(message => message.type === 'output-error'), false);
  } finally { terminal.dispose(); }
});

test('terminal control bytes reach the remote shell unchanged', () => {
  const { terminal, messages } = boot();
  terminal.input('\x03\t');
  assert.equal(Buffer.from(messages.at(-1).data, 'base64').toString('utf8'), '\x03\t');
});

function keyEvent(code, overrides = {}) {
  return { code, type: 'keydown', ctrlKey: true, shiftKey: false, altKey: false, metaKey: false, repeat: false,
    prevented: false, preventDefault() { this.prevented = true; }, ...overrides };
}

test('Ctrl+C copies a selection once and consumes release after selection or modifiers change', () => {
  const { terminal, messages } = boot();
  terminal.selection = 'copy me';
  const down = keyEvent('KeyC');
  assert.equal(terminal.key(down), false);
  assert.equal(down.prevented, true);
  assert.equal(messages.at(-1).type, 'copy');
  assert.equal(messages.at(-1).text, 'copy me');
  const count = messages.length;
  terminal.selection = '';
  assert.equal(terminal.key(keyEvent('KeyC', { repeat: true })), false);
  assert.equal(terminal.key(keyEvent('KeyC', { type: 'keypress' })), false);
  assert.equal(terminal.key(keyEvent('KeyC', { type: 'keyup', ctrlKey: false })), false);
  assert.equal(messages.length, count);
  // A subsequent gesture with no selection is the Linux interrupt, not a copy.
  const interrupt = keyEvent('KeyC');
  assert.equal(terminal.key(interrupt), true);
  assert.equal(interrupt.prevented, false);
  terminal.selection = 'selected while holding C';
  assert.equal(terminal.key(keyEvent('KeyC', { repeat: true })), true);
  assert.equal(terminal.key(keyEvent('KeyC', { type: 'keyup' })), true);
  assert.equal(messages.length, count);
});

test('Ctrl+V and Ctrl+Shift+V request one native paste per key gesture', () => {
  const { terminal, messages } = boot();
  for (const shiftKey of [false, true]) {
    const count = messages.length;
    assert.equal(terminal.key(keyEvent('KeyV', { shiftKey })), false);
    assert.equal(messages.at(-1).type, 'paste-request');
    assert.equal(terminal.key(keyEvent('KeyV', { shiftKey, repeat: true })), false);
    assert.equal(terminal.key(keyEvent('KeyV', { shiftKey, type: 'keypress' })), false);
    assert.equal(terminal.key(keyEvent('KeyV', { type: 'keyup', ctrlKey: false })), false);
    assert.equal(messages.length, count + 1);
  }
});

test('Ctrl+Shift+C never emits an interrupt and copies only when a selection exists', () => {
  const { terminal, messages } = boot();
  const count = messages.length;
  assert.equal(terminal.key(keyEvent('KeyC', { shiftKey: true })), false);
  terminal.selection = 'late selection';
  assert.equal(terminal.key(keyEvent('KeyC', { repeat: true, shiftKey: true })), false);
  assert.equal(terminal.key(keyEvent('KeyC', { type: 'keyup', shiftKey: false })), false);
  assert.equal(messages.length, count);
  assert.equal(terminal.key(keyEvent('KeyC', { shiftKey: true })), false);
  assert.equal(messages.at(-1).text, 'late selection');
  terminal.key(keyEvent('KeyC', { type: 'keyup' }));
});

test('Alt/Meta combinations and other terminal keys are not intercepted', () => {
  const { terminal, messages } = boot();
  terminal.selection = 'selection';
  const count = messages.length;
  for (const code of ['KeyC', 'KeyV']) {
    for (const modifiers of [{ altKey: true }, { metaKey: true }, { ctrlKey: false }]) {
      const event = keyEvent(code, modifiers);
      assert.equal(terminal.key(event), true);
      assert.equal(event.prevented, false);
      assert.equal(terminal.key(keyEvent(code, { ...modifiers, type: 'keyup' })), true);
    }
  }
  for (const code of ['Tab', 'Enter', 'ArrowUp', 'KeyD', 'KeyL', 'KeyZ', 'KeyN', 'Comma']) {
    const event = keyEvent(code);
    assert.equal(terminal.key(event), true);
    assert.equal(event.prevented, false);
  }
  assert.equal(messages.length, count);
});

test('focus loss clears a pending clipboard key without replaying its action', () => {
  const { terminal, messages, blur } = boot();
  terminal.selection = 'copy';
  terminal.key(keyEvent('KeyC'));
  const count = messages.length;
  blur();
  terminal.selection = '';
  assert.equal(terminal.key(keyEvent('KeyC')), true);
  assert.equal(terminal.key(keyEvent('KeyC', { type: 'keyup' })), true);
  assert.equal(messages.length, count);
});

test('paste uses xterm bracketed-paste handling and host labels cannot inject terminal escapes', () => {
  const { terminal, receive } = boot();
  receive({ type: 'paste', text: 'printf hello\n' });
  assert.equal(terminal.pasted, 'printf hello\n');
  receive({ type: 'message', text: 'server\u001b[2J\nchanged' });
  assert.equal(terminal.writes.at(-1).includes('server [2J changed'), true);
  receive({ type: 'font', size: 100 });
  assert.equal(terminal.options.fontSize, 30);
  receive({ type: 'font', size: 1 });
  assert.equal(terminal.options.fontSize, 10);
});

test('reset bridge clears real xterm alternate-screen and input modes before a replacement shell', async () => {
  const { Terminal: Xterm } = require('../vendor/xterm.js');
  // Use the bundled parser/buffer; omit only DOM rendering for this Node test.
  class ParserTerminal extends Xterm {
    open() {}
    loadAddon() {}
    focus() {}
  }
  const { terminal, receive } = boot(ParserTerminal);
  const flush = () => new Promise((resolve) => terminal.write('', resolve));
  try {
    receive({ type: 'output', data: Buffer.from('\x1b[?1049h\x1b[?2004h\x1b[?1003h\x1b[31mold TUI').toString('base64') });
    await flush();
    assert.equal(terminal.buffer.active.type, 'alternate');
    assert.equal(terminal.modes.bracketedPasteMode, true);
    assert.equal(terminal.modes.mouseTrackingMode, 'any');
    receive({ type: 'reset' });
    await flush();
    assert.equal(terminal.buffer.active.type, 'normal');
    assert.equal(terminal.modes.bracketedPasteMode, false);
    assert.equal(terminal.modes.mouseTrackingMode, 'none');
    receive({ type: 'output', data: Buffer.from('new shell 你好').toString('base64') });
    await flush();
    assert.equal(terminal.buffer.active.getLine(0).translateToString(true), 'new shell 你好');
  } finally { terminal.dispose(); }
});

test('status messages use neutral default backgrounds after a remote colored or inverse screen', async () => {
  const { Terminal: Xterm } = require('../vendor/xterm.js');
  class ParserTerminal extends Xterm {
    open() {}
    loadAddon() {}
    focus() {}
  }
  const { terminal, receive } = boot(ParserTerminal);
  const flush = () => new Promise((resolve) => terminal.write('', resolve));
  try {
    receive({ type: 'theme', theme: 'light' });
    receive({ type: 'output', data: Buffer.from('\x1b[41;7mremote TUI').toString('base64') });
    receive({ type: 'message', text: 'Disconnected.' });
    await flush();
    const line = terminal.buffer.active.getLine(1);
    assert.equal(line.translateToString(true), '[MicaShell] Disconnected.');
    const firstCell = line.getCell(0);
    assert.equal(firstCell.getBgColorMode(), 0);
    assert.equal(firstCell.isInverse(), 0);
    assert.equal(firstCell.getFgColor(), 8);
    assert.equal(terminal.options.theme.background, '#00000000');
    receive({ type: 'message', text: 'Authentication failed.' });
    await flush();
    assert.equal(terminal.options.theme.background, '#00000000');
  } finally { terminal.dispose(); }
});

test('replacement shell reset follows queued output and cancels incomplete parser sequences', async () => {
  const { Terminal: Xterm } = require('../vendor/xterm.js');
  class ParserTerminal extends Xterm {
    open() {}
    loadAddon() {}
    focus() {}
  }
  const pendingSequences = [
    '', '\x1b]0;unfinished title', '\x1b[?1049', '\x1bPunfinished DCS',
    Buffer.from([0xe4, 0xbd])
  ];
  for (const pending of pendingSequences) {
    const { terminal, receive } = boot(ParserTerminal);
    const flush = () => new Promise((resolve) => terminal.write('', resolve));
    try {
      // Do not drain the old connection: xterm parses writes asynchronously.
      const oldOutput = Buffer.concat([
        Buffer.from('old history\r\n'.repeat(40) + '\x1b[?1049h\x1b[?2004h\x1b[?1003h\x1b[31mold TUI'),
        Buffer.from(pending)
      ]);
      receive({ type: 'output', data: oldOutput.toString('base64') });
      receive({ type: 'reset' });
      receive({ type: 'output', data: Buffer.from('new shell 你好').toString('base64') });
      await flush();
      assert.equal(terminal.buffer.active.type, 'normal');
      assert.equal(terminal.modes.bracketedPasteMode, false);
      assert.equal(terminal.modes.mouseTrackingMode, 'none');
      assert.equal(terminal.buffer.normal.baseY, 0);
      assert.equal(terminal.buffer.normal.length, terminal.rows);
      assert.equal(terminal.buffer.active.getLine(0).translateToString(true), 'new shell 你好');
    } finally { terminal.dispose(); }
  }
});

test('language bridge supports Simplified Chinese and falls back to English for other locales', () => {
  const { document, root, receive } = boot();
  receive({ type: 'language', language: 'zh-CN' });
  assert.equal(document.documentElement.lang, 'zh-CN');
  assert.equal(document.title, 'SSH 终端');
  assert.equal(root['aria-label'], '交互式 SSH 终端');
  receive({ type: 'language', language: 'fr-FR' });
  assert.equal(document.documentElement.lang, 'en-US');
  assert.equal(document.title, 'SSH terminal');
  assert.equal(root['aria-label'], 'Interactive SSH terminal');
});

test('terminal preferences change scrollback and cursor while copy-on-select requires opt-in and nonempty text', () => {
  const { terminal, messages, receive } = boot();
  terminal.selection = 'selected';
  const before = messages.length;
  terminal.selectionChanged();
  assert.equal(messages.length, before);
  receive({ type: 'preferences', scrollback: 24000, cursorBlink: false, copyOnSelect: true });
  assert.equal(terminal.options.scrollback, 24000);
  assert.equal(terminal.options.cursorBlink, false);
  terminal.selectionChanged();
  assert.equal(messages.at(-1).type, 'copy');
  assert.equal(messages.at(-1).text, 'selected');
  terminal.selection = '';
  const copied = messages.length;
  terminal.selectionChanged();
  assert.equal(messages.length, copied);
  receive({ type: 'preferences', scrollback: 999999, cursorBlink: true, copyOnSelect: false });
  assert.equal(terminal.options.scrollback, 100000);
  assert.equal(terminal.options.cursorBlink, true);
  terminal.selection = 'ignored';
  terminal.selectionChanged();
  assert.equal(messages.length, copied);
  receive({ type: 'preferences', scrollback: -1, cursorBlink: 'false', copyOnSelect: 'true' });
  assert.equal(terminal.options.scrollback, 1000);
  assert.equal(terminal.options.cursorBlink, true);
  terminal.selectionChanged();
  assert.equal(messages.length, copied);
});

test('GUI font preferences never replace the SSH monospace family while terminal size remains configurable', () => {
  const { terminal, receive, flushAnimationFrames, fitCalls } = boot();
  const originalSize = terminal.options.fontSize;
  const initialFits = fitCalls();
  for (const language of ['en-US', 'zh-CN']) {
    for (const fontFamily of ['system', 'noto-sans-sc', 'consolas', 'arbitrary CSS']) {
      receive({ type: 'preferences', fontFamily, language, uiFontFamily: fontFamily });
      receive({ type: 'language', language });
      flushAnimationFrames();
      assert.equal(terminal.options.fontFamily, "Consolas, 'Courier New', monospace");
    }
  }
  assert.equal(fitCalls(), initialFits);
  assert.equal(terminal.options.fontSize, originalSize);
  receive({ type: 'font', size: 19 });
  flushAnimationFrames();
  assert.equal(terminal.options.fontSize, 19);
  assert.equal(fitCalls(), initialFits + 1);
});

test('terminal size changes made while hidden are measured on reveal using bundled xterm character metrics', () => {
  const { Terminal: Xterm } = require('../vendor/xterm.js');
  // Expose only the real pinned bundle's module loader in memory, without changing
  // the shipped asset. Its DOM measurement fallback is the affected production path.
  const bundle = fs.readFileSync(path.join(__dirname, '..', 'vendor', 'xterm.js'), 'utf8');
  const publicEntry = bundle.indexOf('var s={};return(()=>{var e=s;');
  assert.notEqual(publicEntry, -1, 'Pinned xterm module entry changed');
  const internals = vm.createContext({ module: { exports: {} }, exports: {} });
  vm.runInContext(bundle.slice(0, publicEntry) + 'return {getModule:i};})()));', internals);
  const { CharSizeService } = internals.module.exports.getModule(4792);
  let hidden = false;
  const host = {
    get clientWidth() { return hidden ? 0 : 800; },
    get clientHeight() { return hidden ? 0 : 600; },
    setAttribute() {}
  };
  class MeasuredTerminal extends Xterm {
    open() {
      const terminal = this;
      const measurement = {
        style: {}, classList: { add() {} }, setAttribute() {}, remove() {},
        get offsetWidth() {
          return hidden ? 0 : 32 * (terminal.options.fontSize === 14 ? 8 : 11);
        },
        get offsetHeight() { return hidden ? 0 : terminal.options.fontSize + 4; }
      };
      this.metrics = new CharSizeService({ createElement: () => measurement }, { appendChild() {} }, this._core.optionsService);
      this.metrics.measure();
      this.measurement = measurement;
    }
    loadAddon() {}
    focus() {}
    refresh() { this.refreshes = (this.refreshes ?? 0) + 1; }
  }
  const { terminal, receive, flushAnimationFrames, fitCalls } = boot(MeasuredTerminal, host);
  try {
    assert.equal(terminal.metrics.width, 8);
    hidden = true;
    receive({ type: 'visibility', active: false });
    receive({ type: 'preferences', fontFamily: 'noto-sans-sc' });
    receive({ type: 'font', size: 18 });
    flushAnimationFrames();
    // Eagerly applying the new size retained width 8 while hidden,
    // and revealing it left that stale width valid indefinitely.
    const hiddenFont = terminal.options.fontFamily;
    const hiddenSize = terminal.options.fontSize;
    const hiddenWidth = terminal.metrics.width;
    hidden = false;
    receive({ type: 'visibility', active: true });
    flushAnimationFrames();
    assert.equal(terminal.metrics.width, 11);
    assert.equal(terminal.metrics.height, 22);
    assert.equal(hiddenFont, "Consolas, 'Courier New', monospace");
    assert.equal(hiddenSize, 14);
    assert.equal(hiddenWidth, 8);
    assert.equal(terminal.options.fontSize, 18);
    assert.equal(terminal.options.fontFamily, "Consolas, 'Courier New', monospace");
    assert.ok(terminal.refreshes > 0);
    const stableFitCalls = fitCalls();
    receive({ type: 'preferences', fontFamily: 'noto-sans-sc' });
    flushAnimationFrames();
    assert.equal(fitCalls(), stableFitCalls);
  } finally { terminal.metrics.dispose(); terminal.dispose(); }
});

test('light terminal background is transparent over the native Mica surface while dark stays opaque', () => {
  const { terminal, receive } = boot();
  assert.equal(terminal.options.allowTransparency, true);
  receive({ type: 'theme', theme: 'light' });
  assert.equal(terminal.options.theme.background, '#00000000');
  assert.equal(terminal.options.theme.foreground, '#30363d');
  receive({ type: 'theme', theme: 'dark' });
  assert.equal(terminal.options.theme.background, '#11161d');
});

test('font changes with zero host dimensions wait for resize before applying', () => {
  const { terminal, receive, root, resizeHost, flushAnimationFrames, fitCalls } = boot();
  root.clientWidth = root.clientHeight = 0;
  receive({ type: 'preferences', fontFamily: 'system', language: 'zh-CN' });
  receive({ type: 'font', size: 22 });
  flushAnimationFrames();
  assert.equal(terminal.options.fontFamily, "Consolas, 'Courier New', monospace");
  assert.equal(terminal.options.fontSize, 14);
  const fitsBeforeReveal = fitCalls();
  root.clientWidth = 800; root.clientHeight = 600;
  resizeHost();
  flushAnimationFrames();
  assert.equal(terminal.options.fontFamily, "Consolas, 'Courier New', monospace");
  assert.equal(terminal.options.fontSize, 22);
  assert.equal(fitCalls(), fitsBeforeReveal + 1);
});

test('terminal CSS keeps outer padding on body and zero padding on #terminal for FitAddon', () => {
  const css = fs.readFileSync(path.join(__dirname, '..', 'terminal.css'), 'utf8');
  assert.match(css, /body\s*\{[^}]*padding:/s);
  assert.match(css, /#terminal\s*\{[^}]*padding:\s*0\s*;/s);
});

test('terminal fit guard trims a row when subpixel rounding overflows the host bottom edge', () => {
  const resizes = [];
  const handlers = {};
  let fitCallback;
  const host = {
    clientWidth: 800,
    clientHeight: 400,
    getBoundingClientRect: () => ({ top: 12, bottom: 412, left: 16, right: 816 }),
    querySelector: (selector) => selector === '.xterm-screen'
      ? { getBoundingClientRect: () => ({ top: 12, bottom: 414, left: 16, right: 800 }) }
      : null,
    setAttribute() {}
  };
  let term;
  class OverflowTerminal {
    constructor(options) { term = this; this.options = options; this.cols = 90; this.rows = 22; }
    loadAddon() {}
    open() {}
    onData() {}
    onBinary() {}
    onResize() {}
    onSelectionChange() {}
    attachCustomKeyEventHandler() {}
    resize(cols, rows) { this.cols = cols; this.rows = rows; resizes.push({ cols, rows }); }
    focus() {}
    refresh() {}
    reset() {}
  }
  const webview = { postMessage() {}, addEventListener(type, cb) { handlers[type] = cb; } };
  const context = vm.createContext({
    window: { chrome: { webview }, matchMedia: () => ({ matches: false }), addEventListener() {} },
    document: { getElementById: () => host, documentElement: { style: { setProperty() {} } }, addEventListener() {} },
    Terminal: OverflowTerminal,
    FitAddon: { FitAddon: class { fit() {} } },
    ResizeObserver: class { constructor(cb) { fitCallback = cb; } observe() {} },
    requestAnimationFrame: (cb) => { cb(); return 1; }, cancelAnimationFrame() {},
    TextEncoder, Uint8Array, atob, btoa
  });
  vm.runInContext(source, context);
  assert.deepEqual(resizes[0], { cols: 90, rows: 21 });
  assert.equal(term.rows, 21);
  assert.equal(typeof fitCallback, 'function');
});

test('right-click context menu preserves selection and forwards coordinates/selection to native host', () => {
  const { terminal, messages, contextMenu, receive } = boot();
  assert.equal(terminal.options.rightClickSelectsWord, false);
  terminal.selection = 'sudo apt update';
  const event = { clientX: 142, clientY: 238, prevented: false, preventDefault() { this.prevented = true; } };
  contextMenu(event);
  assert.equal(event.prevented, true);
  assert.deepEqual(messages.at(-1), {
    type: 'context-menu', x: 142, y: 238, hasSelection: true, selection: 'sudo apt update'
  });
  receive({ type: 'select-all' });
  assert.equal(terminal.selectedAll, true);
  terminal.selection = ''; // User clears their selection before a later context request.
  contextMenu({ clientX: 12, clientY: 34, preventDefault() {} });
  assert.deepEqual(messages.at(-1), {
    type: 'context-menu', x: 12, y: 34, hasSelection: false, selection: ''
  });
});

test('Ctrl+Insert copies selection and Shift+Insert requests native paste', () => {
  const { terminal, messages } = boot();
  terminal.selection = 'insert-copy';
  assert.equal(terminal.key(keyEvent('Insert', { ctrlKey: true, shiftKey: false })), false);
  assert.deepEqual(messages.at(-1), { type: 'copy', text: 'insert-copy' });
  assert.equal(terminal.key(keyEvent('Insert', { type: 'keyup', ctrlKey: false })), false);

  assert.equal(terminal.key(keyEvent('Insert', { ctrlKey: false, shiftKey: true })), false);
  assert.equal(messages.at(-1).type, 'paste-request');
  assert.equal(terminal.key(keyEvent('Insert', { type: 'keyup', ctrlKey: false, shiftKey: false })), false);
});
