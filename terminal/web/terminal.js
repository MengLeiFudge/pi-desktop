const host = window.chrome.webview;
const screenElement = document.querySelector('#screen');
let generation = -1;
// 输入跟随选中的终端，重取画面不改变输入目标。
let inputEpoch = -1;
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
function zoom(value) {
  points = Math.max(7, Math.min(36, value));
  term.options.fontSize = Math.round(points * 4 / 3 * devicePixelRatio) / devicePixelRatio;
  fit.fit();
  host.postMessage({ op: 'font', points });
}
const selectInput = bindTerminalInput(term, host, screenElement, zoom);
new ResizeObserver(() => fit.fit()).observe(screenElement);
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
    inputEpoch = msg.inputEpoch;
    selectInput(msg);
    screenElement.classList.toggle('pi-session', msg.piSession);
    term.options.overviewRuler = msg.piSession ? { width: 1 } : {};
    fit.fit();
    return;
  }
  if (msg.op === 'focus') return term.focus();
  if (msg.op === 'font') return zoom(msg.points);
  if (msg.op === 'paste' && msg.inputEpoch === inputEpoch) return term.paste(msg.data);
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
    host.postMessage({ op: 'resync', generation });
    return;
  }
  frames.push(msg);
  backlog += msg.data.length;
  render();
});
fit.fit();
host.postMessage({ op: 'ready', cols: term.cols, rows: term.rows });
