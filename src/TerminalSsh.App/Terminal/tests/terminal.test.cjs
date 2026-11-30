'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const test = require('node:test');
const source = fs.readFileSync(path.join(__dirname, '..', 'terminal.js'), 'utf8');

function boot(Backend) {
  const messages = [];
  const handlers = {};
  let terminal;
  const root = { clientWidth: 800, clientHeight: 600, setAttribute(name, value) { this[name] = value; } };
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
    clear() { this.cleared = true; }
    paste(text) { this.pasted = text; }
    hasSelection() { return !!this.selection; }
    getSelection() { return this.selection; }
  }
  const webview = {
    postMessage(message) { messages.push(message); },
    addEventListener(type, callback) { handlers[type] = callback; }
  };
  const context = vm.createContext({
    window: { chrome: { webview }, matchMedia: () => ({ matches: false }), addEventListener(type, callback) { handlers[`window:${type}`] = callback; } },
    document: {
      getElementById: () => root,
      documentElement: { style: { setProperty() {} } },
      addEventListener() {}
    },
    Terminal: class extends (Backend ?? FakeTerminal) {
      constructor(options) { super(options); terminal = this; }
    },
    FitAddon: { FitAddon: class { fit() {} } },
    ResizeObserver: class { observe() {} },
    requestAnimationFrame: () => 1, cancelAnimationFrame() {},
    TextEncoder, Uint8Array, atob, btoa
  });
  vm.runInContext(source, context);
  return { terminal, messages, document: context.document, root, receive: (data) => handlers.message({ data }), blur: () => handlers['window:blur']() };
}

test('announces a ready terminal and its initial dimensions', () => {
  const { terminal, messages } = boot();
  assert.equal(messages[0].type, 'ready');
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

test('clipboard menu copy remains available and terminal control bytes reach the remote shell', () => {
  const { terminal, messages, receive } = boot();
  assert.equal(typeof terminal.key, 'function');
  terminal.selection = 'selected text';
  receive({ type: 'copy-selection' });
  assert.equal(messages.at(-1).type, 'copy');
  assert.equal(messages.at(-1).text, 'selected text');
  terminal.selection = '';
  const count = messages.length;
  receive({ type: 'copy-selection' });
  assert.equal(messages.length, count);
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
    assert.equal(terminal.buffer.active.type, 'normal');
    assert.equal(terminal.modes.bracketedPasteMode, false);
    assert.equal(terminal.modes.mouseTrackingMode, 'none');
    receive({ type: 'output', data: Buffer.from('new shell 你好').toString('base64') });
    await flush();
    assert.equal(terminal.buffer.active.getLine(0).translateToString(true), 'new shell 你好');
  } finally { terminal.dispose(); }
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
