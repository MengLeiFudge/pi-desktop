const host = window.chrome.webview;
const screenElement = document.querySelector('#screen');
let generation = -1;
let piGeneration = null;
let wheelDelta = 0;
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
// ConPTY 没有透传鼠标模式时，给全屏 Pi 补发 SGR 鼠标事件。
function needsPiMouse() {
  return generation === piGeneration && !stalled && term.buffer.active.type === 'alternate' && term.modes.mouseTrackingMode === 'none';
}
function mouseCell(event) {
  const rect = grid.getBoundingClientRect();
  const col = Math.min(term.cols, Math.max(1, 1 + Math.floor((event.clientX - rect.left) * term.cols / rect.width)));
  const row = Math.min(term.rows, Math.max(1, 1 + Math.floor((event.clientY - rect.top) * term.rows / rect.height)));
  return `${col};${row}`;
}
// 等单击完成再发送按下与松开，拖选文字时不会误触展开或跳转。
let press;
grid.addEventListener('mousedown', event => {
  press = event.button === 0 && needsPiMouse() ? { generation, cell: mouseCell(event) } : null;
}, true);
grid.addEventListener('click', event => {
  const start = press;
  press = null;
  if (event.button !== 0 || start?.generation !== generation || !needsPiMouse() || term.hasSelection()) return;
  const cell = mouseCell(event);
  if (start.cell !== cell) return;
  const button = (event.shiftKey ? 4 : 0) | (event.altKey ? 8 : 0) | (event.ctrlKey ? 16 : 0);
  const report = `\x1b[<${button};${cell}`;
  term.input(`${report}M${report}m`);
}, true);
window.addEventListener('wheel', event => {
  if (event.ctrlKey) {
    event.preventDefault();
    event.stopPropagation();
    zoom(points - Math.sign(event.deltaY));
    return;
  }
  if (!needsPiMouse()) return;
  event.preventDefault();
  event.stopPropagation();
  if (!event.deltaY) return;
  if (wheelDelta * event.deltaY < 0) wheelDelta = 0;
  wheelDelta += event.deltaMode === WheelEvent.DOM_DELTA_PIXEL ? event.deltaY / 100 : Math.sign(event.deltaY);
  const steps = Math.trunc(wheelDelta);
  wheelDelta -= steps;
  if (steps) term.input(`\x1b[<${steps < 0 ? 64 : 65};${mouseCell(event)}M`.repeat(Math.min(12, Math.abs(steps))));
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
    wheelDelta = 0;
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
