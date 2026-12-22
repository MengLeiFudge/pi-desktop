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
// 只把窗口的实际尺寸通知宿主。回放旧帧时临时使用的网格不能反向改变 ConPTY。
let viewport;
let pendingSelection = false;
function fitViewport() {
  if (!screenElement.clientWidth || !screenElement.clientHeight) return;
  const size = fit.proposeDimensions();
  if (!size || !Number.isFinite(size.cols) || !Number.isFinite(size.rows)) return;
  if (!pendingSelection && viewport?.cols === size.cols && viewport.rows === size.rows) return;
  viewport = size;
  if (!writing) resizeGrid(viewport);
  if (pendingSelection) {
    pendingSelection = false;
    host.postMessage({ op: 'snapshot', generation: selectionGeneration, ...size });
    waitForSnapshot();
  } else {
    host.postMessage({ op: 'size', generation: selectionGeneration, ...size });
  }
}
function resizeGrid(size) {
  if (!size?.cols || !size.rows || (size.cols === term.cols && size.rows === term.rows)) return;
  const shrinking = size.cols < term.cols;
  term.resize(size.cols, size.rows);
  // 与后台解析器一样裁掉备用屏幕的旧列，避免再次放宽时旧字符重新出现。
  if (shrinking) {
    const alt = term._core.buffers.alt;
    const blank = alt.getNullCell();
    for (let i = 0; i < alt.lines.length; i++) {
      const line = alt.lines.get(i);
      if (line.length > term.cols) line.resize(term.cols, blank);
    }
  }
}
function zoom(value) {
  points = Math.max(7, Math.min(36, value));
  term.options.fontSize = Math.round(points * 4 / 3 * devicePixelRatio) / devicePixelRatio;
  fitViewport();
  host.postMessage({ op: 'font', points });
}
const selectInput = bindTerminalInput(term, host, screenElement, zoom);
new ResizeObserver(fitViewport).observe(screenElement);

// 只在等待快照或写入回调时检查进度。空闲终端没有输出也不需要重绘。
const recoveryDelay = 3000;
let snapshotTimer;
let writeTimer;
let writeStarted = 0;
let selectionGeneration = -1;
function waitForSnapshot(delay = recoveryDelay) {
  clearTimeout(snapshotTimer);
  if (inputEpoch < 0) return;
  snapshotTimer = setTimeout(() => {
    if (pendingSelection) {
      fitViewport();
      if (!pendingSelection) return;
    } else {
      host.postMessage({ op: 'retrySnapshot', generation: selectionGeneration });
    }
    waitForSnapshot(Math.min(delay * 2, 30000));
  }, delay);
}
function checkWrite() {
  writeTimer = undefined;
  if (!writing) return;
  const remaining = recoveryDelay - (performance.now() - writeStarted);
  if (remaining > 0) {
    writeTimer = setTimeout(checkWrite, remaining);
  } else if (inputEpoch >= 0) {
    host.postMessage({ op: 'writeStalled', generation: selectionGeneration });
  }
}

// 顺序写入完整的 VT 流。切换时等上一次 write 结束后再 reset，旧数据不会落入新标签。
function render() {
  if (writing || !frames.length) return;
  const frame = frames.shift();
  backlog -= frame.data.length;
  writing = true;
  writeStarted = performance.now();
  writeTimer ??= setTimeout(checkWrite, recoveryDelay);
  if (frame.reset) term.reset();
  // 增量与快照都按产生时的行列数解析，避免在一笔 VT 写入中途改变换行位置。
  resizeGrid(frame);
  term.write(frame.data, () => {
    writing = false;
    if (!frames.length) resizeGrid(viewport);
    render();
  });
}
host.addEventListener('message', ({ data: msg }) => {
  if (msg.op === 'selection') {
    inputEpoch = msg.inputEpoch;
    selectionGeneration = msg.generation;
    clearTimeout(snapshotTimer);
    pendingSelection = inputEpoch >= 0;
    if (writing && inputEpoch >= 0) writeTimer ??= setTimeout(checkWrite, recoveryDelay);
    selectInput(msg);
    screenElement.classList.toggle('pi-session', msg.piSession);
    term.options.overviewRuler = msg.piSession ? { width: 1 } : {};
    fitViewport();
    if (pendingSelection) waitForSnapshot();
    return;
  }
  if (msg.op === 'focus') return term.focus();
  if (msg.op === 'font') return zoom(msg.points);
  if (msg.op === 'paste' && msg.inputEpoch === inputEpoch) return term.paste(msg.data);
  if (msg.op !== 'output') return;
  if (msg.reset) {
    if (msg.generation === selectionGeneration) clearTimeout(snapshotTimer);
    generation = msg.generation;
    frames = [];
    backlog = 0;
    stalled = false;
  }
  if (generation !== msg.generation || stalled) return;
  if (!msg.reset && backlog > 1024 * 1024) {
    stalled = true;
    frames = [];
    waitForSnapshot();
    host.postMessage({ op: 'resync', generation });
    return;
  }
  frames.push(msg);
  backlog += msg.data.length;
  render();
});
fitViewport();
host.postMessage({ op: 'ready', cols: term.cols, rows: term.rows });
