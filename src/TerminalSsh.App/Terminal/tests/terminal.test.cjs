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
    window: { chrome: { webview }, matchMedia: () => ({ matches: false }) },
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
  return { terminal, messages, document: context.document, root, receive: (data) => handlers.message({ data }) };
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

test('native clipboard shortcuts do not send shell keystrokes or duplicate on keyup', () => {
  const { terminal, messages } = boot();
  terminal.selection = 'selected text';
  const event = { ctrlKey: true, shiftKey: true, altKey: false, metaKey: false, repeat: false, preventDefault() {} };
  assert.equal(terminal.key({ ...event, code: 'KeyC', type: 'keydown' }), false);
  assert.equal(messages.at(-1).type, 'copy');
  assert.equal(messages.at(-1).text, 'selected text');
  const count = messages.length;
  terminal.key({ ...event, code: 'KeyC', type: 'keyup' });
  assert.equal(messages.length, count);
  terminal.key({ ...event, code: 'KeyV', type: 'keydown' });
  assert.equal(messages.at(-1).type, 'paste-request');
  assert.equal(terminal.key({ ...event, shiftKey: false, code: 'KeyC', type: 'keydown' }), true);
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
