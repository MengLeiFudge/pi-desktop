const host = window.chrome.webview;
const screenElement = document.querySelector('#screen');
let generation = -1;
let piGeneration = null;
let wheelX = 0;
let wheelY = 0;
let points = 12;
let writing = false;
let frames = [];
let backlog = 0;
let stalled = false;
const term = new Terminal({
  fontFamily: '"Cascadia Mono", Consolas, "Microsoft YaHei UI", monospace',
  fontSize: 16, fontWeightBold: 600, lineHeight: 1, cursorStyle: 'bar', cursorWidth: 1, cursorBlink: true,
  cursorInactiveStyle: 'none', scrollback: 1000, allowProposedApi: true,
  theme: {
    background: '#0c0c0c', foreground: '#cccccc', cursor: '#ffffff', selectionBackground: '#ffffff50',
    black: '#0c0c0c', red: '#c50f1f', green: '#13a10e', yellow: '#c19c00',
    blue: '#0037da', magenta: '#881798', cyan: '#3a96dd', white: '#cccccc',
    brightBlack: '#767676', brightRed: '#e74856', brightGreen: '#16c60c', brightYellow: '#f9f1a5',
    brightBlue: '#3b78ff', brightMagenta: '#b4009e', brightCyan: '#61d6d6', brightWhite: '#f2f2f2',
  },
});
const fit = new FitAddon.FitAddon();
term.loadAddon(fit);
term.open(screenElement);
term.focus();
window.addEventListener('focus', () => term.focus());
// 后台解析器负责回答设备和光标查询，快照回放时不再向进程重复发送应答。
for (const final of ['c', 'n', 't']) {
  for (const prefix of ['', '?', '>']) term.parser.registerCsiHandler({ prefix, final }, () => true);
}
term.onData(data => {
  if (generation >= 0 && !stalled && !/^\x1b(?:\]|P)/.test(data)) host.postMessage({ op: 'input', generation, data });
});
function zoom(value) {
  points = Math.max(7, Math.min(36, value));
  term.options.fontSize = Math.round(points * 4 / 3 * devicePixelRatio) / devicePixelRatio;
  fit.fit();
  host.postMessage({ op: 'font', points });
}
term.attachCustomKeyEventHandler(event => {
  if (event.type !== 'keydown') return true;
  const key = event.key.toLowerCase();
  const piPaste = key === 'v' && generation === piGeneration && event.altKey && !event.ctrlKey;
  if (!piPaste && (!event.ctrlKey || event.altKey)) return true;
  if (key === 'v') {
    host.postMessage({ op: 'paste', generation });
  } else if (key === 'c' && term.hasSelection()) {
    host.postMessage({ op: 'copy', data: term.getSelection() });
    term.clearSelection();
  } else if (['0', '=', '+', '-'].includes(key)) {
    zoom(key === '0' ? 12 : points + (key === '-' ? -1 : 1));
  } else return true;
  event.preventDefault();
  return false;
});
const grid = screenElement.querySelector('.xterm-screen');
// ConPTY 可能吃掉模式切换指令。全屏 Pi 直接接收 SGR，普通终端继续由 xterm 处理。
function piMouseActive() {
  return generation === piGeneration && !stalled && term.buffer.active.type === 'alternate';
}
function mouseCell(event) {
  const rect = grid.getBoundingClientRect();
  const col = Math.min(term.cols, Math.max(1, 1 + Math.floor((event.clientX - rect.left) * term.cols / rect.width)));
  const row = Math.min(term.rows, Math.max(1, 1 + Math.floor((event.clientY - rect.top) * term.rows / rect.height)));
  return `${col};${row}`;
}
function reportMouse(event, button, release = false) {
  const modifiers = (event.shiftKey ? 4 : 0) | (event.altKey ? 8 : 0) | (event.ctrlKey ? 16 : 0);
  return `\x1b[<${button | modifiers};${mouseCell(event)}${release ? 'm' : 'M'}`;
}
function consume(event) {
  event.preventDefault();
  event.stopPropagation();
}
const buttonMasks = [1, 4, 2, 8, 16];
const buttonCodes = [0, 1, 2, 128, 129];
let capturedPointer = null;
let lastMotion = '';
function resetPointer() {
  const id = capturedPointer;
  capturedPointer = null;
  lastMotion = '';
  if (id !== null && screenElement.hasPointerCapture(id)) screenElement.releasePointerCapture(id);
}
function cancelGesture() {
  if (capturedPointer !== null && piMouseActive()) host.postMessage({ op: 'mouse', generation, data: '\x1b[O', held: false });
  resetPointer();
}
function forwardPointer(event) {
  if (!piMouseActive() || event.pointerType !== 'mouse') return;
  consume(event);
  // 同时按多个键时，浏览器把后续的按下和松开编码在 pointermove.button 中。
  const changed = event.button;
  let data;
  if (changed >= 0) {
    if (!buttonMasks[changed]) return;
    const release = !(event.buttons & buttonMasks[changed]);
    if (!release && capturedPointer === null) {
      term.focus();
      screenElement.setPointerCapture(event.pointerId);
      capturedPointer = event.pointerId;
    }
    if (event.pointerId !== capturedPointer) return;
    data = reportMouse(event, buttonCodes[changed], release);
    lastMotion = '';
  } else {
    if (event.buttons && event.pointerId !== capturedPointer) return;
    const held = buttonMasks.findIndex(bit => event.buttons & bit);
    data = reportMouse(event, 32 | (buttonCodes[held] ?? 3));
    if (data === lastMotion) return;
    lastMotion = data;
  }
  host.postMessage({ op: 'mouse', generation, data, held: !!event.buttons });
  if (!event.buttons && capturedPointer !== null) resetPointer();
}
for (const type of ['pointerdown', 'pointermove', 'pointerup']) screenElement.addEventListener(type, forwardPointer, true);
for (const type of ['pointercancel', 'lostpointercapture']) {
  screenElement.addEventListener(type, event => { if (event.pointerId === capturedPointer) cancelGesture(); });
}
screenElement.addEventListener('pointerleave', () => { lastMotion = ''; });
window.addEventListener('blur', cancelGesture);
for (const type of ['contextmenu', 'auxclick', 'mousedown', 'mouseup', 'mousemove']) {
  screenElement.addEventListener(type, event => { if (piMouseActive()) consume(event); }, true);
}
function wheelSteps(delta, previous, mode) {
  // 整格滚轮常见步长为 100 或 120，触控板的小增量按同一方向累积。
  if (mode !== WheelEvent.DOM_DELTA_PIXEL) return [Math.sign(delta), 0];
  if (delta && delta % 120 === 0) return [delta / 120, 0];
  if (delta * previous < 0) previous = 0;
  const total = previous + delta / 100;
  return [Math.trunc(total), total % 1];
}
window.addEventListener('wheel', event => {
  if (!piMouseActive()) {
    if (event.ctrlKey && event.deltaY) {
      consume(event);
      zoom(points - Math.sign(event.deltaY));
    }
    return;
  }
  consume(event);
  let dx, dy;
  [dx, wheelX] = wheelSteps(event.deltaX, wheelX, event.deltaMode);
  [dy, wheelY] = wheelSteps(event.deltaY, wheelY, event.deltaMode);
  if (dy) term.input(reportMouse(event, dy < 0 ? 64 : 65).repeat(Math.abs(dy)));
  if (dx) term.input(reportMouse(event, dx < 0 ? 66 : 67).repeat(Math.abs(dx)));
}, { capture: true, passive: false });
let resizeTimer;
new ResizeObserver(() => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => fit.fit(), 80);
}).observe(screenElement);
term.onResize(({ cols, rows }) => host.postMessage({ op: 'size', cols, rows }));

// 顺序写入完整的 VT 流。切换时等上一次 write 结束后再 reset，旧数据不会落入新标签。
function render() {
  if (writing || !frames.length) return;
  const frame = frames.shift();
  backlog -= frame.data.length;
  if (frame.reset) {
    term.reset();
    if (frame.cols && frame.rows) term.resize(frame.cols, frame.rows);
  }
  writing = true;
  term.write(frame.data, () => {
    writing = false;
    if (frame.reset && frame.generation === generation) fit.fit();
    render();
  });
}
host.addEventListener('message', ({ data: msg }) => {
  if (msg.op === 'selection') {
    piGeneration = msg.piSession ? msg.generation : null;
    resetPointer();
    wheelX = wheelY = 0;
    screenElement.classList.toggle('pi-session', msg.piSession);
    term.options.overviewRuler = msg.piSession ? { width: 1 } : {};
    fit.fit();
    return;
  }
  if (msg.op === 'focus') return term.focus();
  if (msg.op === 'font') return zoom(msg.points);
  if (msg.op === 'paste' && msg.generation === generation) return term.paste(msg.data);
  if (msg.op !== 'output') return;
  if (msg.reset) {
    generation = msg.generation;
    frames = [];
    backlog = 0;
    stalled = false;
  }
  if (generation !== msg.generation || stalled) return;
  if (!msg.reset && backlog > 1024 * 1024) {
    stalled = true;
    frames = [];
    host.postMessage({ op: 'resync' });
    return;
  }
  frames.push(msg);
  backlog += msg.data.length;
  render();
});
fit.fit();
host.postMessage({ op: 'ready', cols: term.cols, rows: term.rows });
