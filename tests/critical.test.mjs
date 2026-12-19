import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';
import { once } from 'node:events';
import { Worker } from 'node:worker_threads';
import { ScreenRecovery } from '../terminal/broker/recovery.mjs';

// 复用前端实际事件入口，刻意让上一笔画面写入一直未完成。
test('切换后首帧和积压重同步期间的输入只发往当前会话', () => {
  const sent = [];
  let receive, type;
  const host = { postMessage: m => sent.push(m), addEventListener: (_, fn) => { receive = data => fn({ data }); } };
  const element = { addEventListener() {}, classList: { toggle() {} }, querySelector() { return element; } };
  class Terminal {
    options = {};
    parser = { registerCsiHandler() {} };
    open() {} focus() {} loadAddon() {} attachCustomKeyEventHandler() {} onResize() {} reset() {} write() {}
    onData(fn) { type = fn; }
  }
  const source = ['input.js', 'terminal.js'].map(name => readFileSync(new URL(`../terminal/web/${name}`, import.meta.url), 'utf8')).join('\n');
  runInNewContext(source, {
    Terminal, document: element, window: { chrome: { webview: host }, addEventListener() {} },
    FitAddon: { FitAddon: class { proposeDimensions() {} } }, ResizeObserver: class { observe() {} },
  });
  receive({ op: 'selection', inputEpoch: 1, generation: 1, piSession: true });
  type('甲');
  receive({ op: 'output', generation: 1, reset: true, data: '首屏' });
  receive({ op: 'output', generation: 1, data: 'x'.repeat(1024 * 1024 + 1) });
  receive({ op: 'output', generation: 1, data: '触发同步' });
  assert.equal(sent.at(-1).op, 'resync');
  type('乙');
  receive({ op: 'selection', inputEpoch: 2, generation: 3, piSession: true });
  type('丙');
  receive({ op: 'selection', inputEpoch: -1, generation: 4, piSession: false });
  type('忽略');
  assert.deepEqual(sent.filter(m => m.op === 'input').map(m => [m.inputEpoch, m.data]), [[1, '甲'], [1, '乙'], [2, '丙']]);
});

test('解析线程替换后恢复检查点、增量和尺寸，避免重放查询应答', { timeout: 8000 }, async t => {
  const history = new ScreenRecovery(80, 24);
  const tag = 'sample';
  assert.ok(history.record({ type: 'data', tag, data: 'x'.repeat(512 * 1024) }));
  history.record({ type: 'resize', tag, cols: 90, rows: 30 });
  history.record({ type: 'data', tag, data: '\r\n恢复后\x1b[6n' });
  history.commit({ cols: 80, rows: 24, data: '已保存' });
  const worker = new Worker(new URL('../terminal/broker/terminal-worker.mjs', import.meta.url));
  t.after(() => worker.terminate());
  const result = new Promise((resolve, reject) => {
    worker.on('error', reject);
    worker.on('message', m => {
      if (m.type === 'snapshot') resolve(m);
      if (m.type === 'reply' || m.type === 'error') reject(new Error(JSON.stringify(m)));
    });
  });
  history.replay(tag, m => worker.postMessage(m));
  worker.postMessage({ type: 'snapshot', tag, id: 1 });
  const snapshot = await result;
  assert.deepEqual([snapshot.cols, snapshot.rows], [90, 30]);
  assert.match(snapshot.data, /已保存[\s\S]*恢复后/);
});

test('全屏终端缩窄一列后，快照不会把旧边框末尾挤到输入行', { timeout: 8000 }, async t => {
  const worker = new Worker(new URL('../terminal/broker/terminal-worker.mjs', import.meta.url));
  t.after(() => worker.terminate());
  const tag = 'resize';
  const border = '─'.repeat(81);
  worker.postMessage({ type: 'create', tag, cols: 81, rows: 12 });
  worker.postMessage({ type: 'data', tag, data: `\x1b[?1049h\x1b[5;1H${border}\x1b[7;1H${border}\x1b[6;1H` });
  await once(worker, 'message');
  worker.postMessage({ type: 'resize', tag, cols: 80, rows: 12 });
  worker.postMessage({ type: 'snapshot', tag, id: 1 });
  const [snapshot] = await once(worker, 'message');
  assert.equal(snapshot.cols, 80);
  assert.deepEqual(snapshot.data.match(/─+/g), ['─'.repeat(80), '─'.repeat(80)]);
});
