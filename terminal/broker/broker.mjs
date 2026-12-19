import { timingSafeEqual } from "node:crypto";
import { readFileSync } from "node:fs";
import net from "node:net";
import os from "node:os";
import { join, resolve } from "node:path";
import { createRequire } from "node:module";
import { ScreenRecovery } from "./recovery.mjs";
import { Worker } from "node:worker_threads";

const require = createRequire(import.meta.url);
const pty = require("node-pty");

const MAX_LINE_CHARS = 32 * 1024 * 1024;
const AUTH_TIMEOUT_MS = 5000;
const MAX_PENDING_CHARS = 1024 * 1024;
const WORKER_DATA_BATCH = 128 * 1024;
const WORKER_HIGH_WATER = 1024 * 1024;
const WORKER_LOW_WATER = 256 * 1024;
const IDLE_AFTER_ACTIVITY_MS = 3000;
const IDLE_INITIAL_MS = 30000;

function fail(message, code = 1) {
  console.error(`[pidesk-broker] ${message}`);
  process.exit(code);
}

const stateDirArg = process.argv[2];
const pipeName = process.argv[3];
if (!stateDirArg || !pipeName) {
  fail("usage: node broker.mjs <stateDir> <pipeName>");
}
if (pipeName.length > 200 || /[\\/\0]/.test(pipeName) || pipeName === "." || pipeName === "..") {
  fail("invalid pipe name");
}
const stateDir = resolve(stateDirArg);
let keyBytes;
try {
  keyBytes = readFileSync(join(stateDir, "broker.key"));
} catch (err) {
  fail(`cannot read broker.key: ${err?.message ?? err}`);
}
if (keyBytes.length === 0) {
  fail("broker.key is empty");
}

const PIPE_PATH = `\\\\.\\pipe\\${pipeName}`;
const terminals = new Map();
const clients = new Set();
const allSockets = new Set();
const workers = [];
const workerFailureTimes = [];
let snapshotSeq = 0;
let shuttingDown = false;
let hadActivity = false;
let idleTimer = null;

function normalizeDimension(value, fallback) {
  const n = Number(value);
  if (!Number.isFinite(n)) return fallback;
  const i = Math.floor(n);
  if (i < 1) return fallback;
  return Math.min(i, 1000);
}

function postWorker(worker, message) {
  try {
    worker.postMessage(message);
    return true;
  } catch (err) {
    console.error(`[pidesk-broker] worker post failed: ${err?.message ?? err}`);
    return false;
  }
}

function onWorkerMessage(message) {
  if (!message || typeof message !== "object") return;
  switch (message.type) {
    case "ack":
      onWorkerAck(message.tag, message.bytes);
      break;
    case "reply": {
      const term = terminals.get(message.tag);
      if (!term || term.exited || typeof message.data !== "string" || message.data.length === 0) return;
      try {
        term.pty.write(message.data);
      } catch {}
      break;
    }
    case "checkpoint":
      terminals.get(message.tag)?.recovery.commit(message);
      break;
    case "snapshot":
      onSnapshotMessage(message);
      break;
    case "error":
      console.error(`[pidesk-broker] worker error tag=${message.tag}: ${message.message}`);
      break;
    default:
      break;
  }
}

function onWorkerExit(worker, code) {
  if (shuttingDown) return;
  const index = workers.indexOf(worker);
  if (index < 0) return;
  const now = Date.now();
  while (workerFailureTimes.length > 0 && now - workerFailureTimes[0] > 10000) {
    workerFailureTimes.shift();
  }
  workerFailureTimes.push(now);
  if (workerFailureTimes.length > 5) {
    // 快照解析异常时保留 ConPTY，短暂退避，避免重启循环拖垮所有终端。
    const timer = setTimeout(() => onWorkerExit(worker, code), 11000);
    timer.unref();
    return;
  }
  console.error(`[pidesk-broker] worker exited unexpectedly (${code}); replacing`);
  const replacement = spawnWorker();
  workers[index] = replacement;
  for (const term of terminals.values()) {
    if (term.worker !== worker) continue;
    term.worker = replacement;
    term.workerOutstanding = term.recovery.replay(term.tag, message => postWorker(replacement, message));
    term.workerPaused = false;
    for (const client of clients) {
      if (client.sub?.tag === term.tag) requestSnapshot(client, term, client.sub);
    }
    if (typeof term.pty.resume === "function") {
      try {
        term.pty.resume();
      } catch {}
    }
  }
}

function spawnWorker() {
  const worker = new Worker(new URL("./terminal-worker.mjs", import.meta.url));
  worker.on("message", onWorkerMessage);
  worker.on("error", (err) => {
    console.error(`[pidesk-broker] worker error: ${err?.stack ?? err}`);
  });
  worker.on("exit", (code) => onWorkerExit(worker, code));
  return worker;
}

const workerCount = Math.max(1, Math.min(4, (os.availableParallelism?.() ?? os.cpus().length) - 1));
function pickWorker() {
  const loads = new Map(workers.map(worker => [worker, 0]));
  for (const term of terminals.values()) loads.set(term.worker, loads.get(term.worker) + 1 + term.workerOutstanding / WORKER_DATA_BATCH);
  const idle = workers.find(worker => loads.get(worker) === 0);
  if (idle) return idle;
  if (workers.length < workerCount) {
    const worker = spawnWorker();
    workers.push(worker);
    return worker;
  }
  return workers.reduce((a, b) => loads.get(a) <= loads.get(b) ? a : b);
}

function armIdle() {
  if (shuttingDown) return;
  if (clients.size > 0 || terminals.size > 0) {
    if (idleTimer) {
      clearTimeout(idleTimer);
      idleTimer = null;
    }
    return;
  }
  if (idleTimer) clearTimeout(idleTimer);
  const delay = hadActivity ? IDLE_AFTER_ACTIVITY_MS : IDLE_INITIAL_MS;
  idleTimer = setTimeout(() => {
    idleTimer = null;
    if (clients.size === 0 && terminals.size === 0) shutdown(false);
    else armIdle();
  }, delay);
}

function shutdown(killTerminals) {
  if (shuttingDown) return;
  shuttingDown = true;
  if (idleTimer) {
    clearTimeout(idleTimer);
    idleTimer = null;
  }
  if (killTerminals) {
    for (const term of [...terminals.values()]) {
      try {
        term.pty.kill();
      } catch {}
    }
    terminals.clear();
  }
  for (const client of [...clients]) destroyClient(client);
  for (const socket of [...allSockets]) {
    try {
      socket.destroy();
    } catch {}
  }
  allSockets.clear();
  try {
    server.close();
  } catch {}
  if (workers.length === 0) {
    process.exit(0);
    return;
  }
  let remaining = workers.length;
  const done = () => {
    remaining -= 1;
    if (remaining <= 0) process.exit(0);
  };
  for (const worker of workers) {
    try {
      Promise.resolve(worker.terminate()).then(done, done);
    } catch {
      done();
    }
  }
  setTimeout(() => process.exit(0), 1000);
}

function writeLine(client, payload) {
  if (client.closed || client.socket.destroyed) return false;
  let line;
  try {
    line = `${JSON.stringify(payload)}\n`;
  } catch {
    return false;
  }
  try {
    const ok = client.socket.write(line);
    if (!ok) client.paused = true;
    return ok;
  } catch {
    destroyClient(client);
    return false;
  }
}

function clearSub(client) {
  client.sub = null;
}

function destroyClient(client) {
  if (client.closed) return;
  client.closed = true;
  if (client.authTimer) {
    clearTimeout(client.authTimer);
    client.authTimer = null;
  }
  const sub = client.sub;
  if (sub) {
    const term = terminals.get(sub.tag);
    if (term?.pendingExitClients?.delete(client)) maybeFinalizeExitedTerminal(term);
  }
  clearSub(client);
  clients.delete(client);
  allSockets.delete(client.socket);
  try {
    client.socket.destroy();
  } catch {}
  armIdle();
}

function tokenMatches(token) {
  if (typeof token !== "string") return false;
  const tokenBytes = Buffer.from(token, "utf8");
  if (tokenBytes.length !== keyBytes.length) return false;
  return timingSafeEqual(tokenBytes, keyBytes);
}

function handleHello(client, message) {
  if (!message || typeof message !== "object" || message.op !== "hello" || !tokenMatches(message.token)) {
    destroyClient(client);
    return false;
  }
  if (client.authTimer) {
    clearTimeout(client.authTimer);
    client.authTimer = null;
  }
  client.authed = true;
  clients.add(client);
  hadActivity = true;
  armIdle();
  const items = [...terminals.values()].filter((term) => !term.exited).map((term) => ({ ...term.item }));
  writeLine(client, { op: "list", protocol: 1, version: process.argv[4], items });
  return true;
}

function maybePauseWorker(term) {
  if (term.workerPaused || term.workerOutstanding <= WORKER_HIGH_WATER) return;
  term.workerPaused = true;
  if (typeof term.pty.pause === "function") {
    try {
      term.pty.pause();
    } catch {}
  }
}

function updateScreen(term, message) {
  const checkpoint = term.recovery.record(message);
  postWorker(term.worker, message);
  if (checkpoint) postWorker(term.worker, { type: "checkpoint", tag: term.tag });
}

function flushWorkerPendingNow(term) {
  if (term.workerTimer) {
    clearTimeout(term.workerTimer);
    term.workerTimer = null;
  }
  if (!term.workerPending) return;
  const data = term.workerPending;
  term.workerPending = "";
  term.workerOutstanding += data.length;
  updateScreen(term, { type: "data", tag: term.tag, data });
  maybePauseWorker(term);
}

function queueWorkerData(term, data) {
  term.workerPending += data;
  // 前台输出以及终端查询优先送解析器，后台连续文本短暂合并，切换和改尺寸前强制排空。
  let selected = false;
  for (const client of clients) { if (client.sub?.tag === term.tag) { selected = true; break; } }
  if (selected || term.workerPending.length >= WORKER_DATA_BATCH || /\x1b(?:\[[?>0-9;]*[cnt]|\])/.test(term.workerPending)) {
    flushWorkerPendingNow(term);
  } else if (!term.workerTimer) {
    term.workerTimer = setTimeout(() => flushWorkerPendingNow(term), 24);
  }
}

function onWorkerAck(tag, bytes) {
  const term = terminals.get(tag);
  if (!term) return;
  const n = Number(bytes);
  if (Number.isFinite(n) && n > 0) {
    term.workerOutstanding = Math.max(0, term.workerOutstanding - n);
  }
  if (term.workerPaused && term.workerOutstanding <= WORKER_LOW_WATER) {
    term.workerPaused = false;
    if (typeof term.pty.resume === "function") {
      try {
        term.pty.resume();
      } catch {}
    }
  }
}

function appendPending(client, sub, data) {
  sub.pending.push(data);
  sub.pendingBytes += data.length;
  if (sub.pendingBytes > MAX_PENDING_CHARS) markOverflow(client, sub);
}

function markOverflow(client, sub) {
  sub.pending = [];
  sub.pendingBytes = 0;
  sub.pendingReset = null;
  sub.needsSnapshot = true;
  sub.phase = "stalled";
  if (!client.paused) {
    const term = terminals.get(sub.tag);
    if (term) requestSnapshot(client, term, sub);
  }
}

// 当前终端一有输出就写管道。只有在等快照或管道反压时才积累增量。
function sendOutput(client, sub, data) {
  writeLine(client, {
    op: "output",
    tag: sub.tag,
    generation: sub.generation,
    data,
    reset: false,
    cols: sub.cols,
    rows: sub.rows,
  });
}

function flushPending(client, sub) {
  if (client.paused || !sub.pending.length) return;
  const data = sub.pending.join("");
  sub.pending = [];
  sub.pendingBytes = 0;
  sendOutput(client, sub, data);
}

function deliverSnapshot(client, sub, snapshot) {
  sub.pendingReset = null;
  sub.phase = "streaming";
  sub.needsSnapshot = false;
  sub.cols = snapshot.cols;
  sub.rows = snapshot.rows;
  const ok = writeLine(client, {
    op: "output",
    tag: sub.tag,
    generation: sub.generation,
    data: snapshot.data,
    reset: true,
    cols: snapshot.cols,
    rows: snapshot.rows,
  });
  if (!ok) return;
  flushPending(client, sub);
}

function requestSnapshot(client, term, sub) {
  if (client.closed || term.exited) return;
  sub.phase = "pending";
  sub.needsSnapshot = false;
  sub.requestId = ++snapshotSeq;
  sub.pending = [];
  sub.pendingBytes = 0;
  sub.pendingReset = null;
  sub.cols = term.cols;
  sub.rows = term.rows;
  flushWorkerPendingNow(term);
  postWorker(term.worker, { type: "snapshot", tag: term.tag, id: sub.requestId });
}

function deliverIncremental(client, sub, data, term) {
  if (sub.phase === "waiting") {
    requestSnapshot(client, term, sub);
    return;
  }
  if (sub.phase === "stalled") return;
  if (sub.phase === "pending" || client.paused) appendPending(client, sub, data);
  else sendOutput(client, sub, data);
}

function onDrain(client) {
  if (client.closed) return;
  client.paused = false;
  const sub = client.sub;
  if (!sub) return;
  if (sub.needsSnapshot) {
    const term = terminals.get(sub.tag);
    if (term) requestSnapshot(client, term, sub);
    return;
  }
  if (sub.pendingReset) {
    deliverSnapshot(client, sub, sub.pendingReset);
    if (client.paused) return;
  }
  if (sub.phase === "streaming") flushPending(client, sub);
}

function onSnapshotMessage(message) {
  const term = terminals.get(message.tag);
  if (!term) return;
  const cols = normalizeDimension(message.cols, term.cols);
  const rows = normalizeDimension(message.rows, term.rows);
  const data = typeof message.data === "string" ? message.data : "";
  if (term.exited) {
    let resolved = false;
    for (const client of [...clients]) {
      const sub = client.sub;
      if (!sub || sub.tag !== message.tag || sub.requestId !== message.id || sub.phase !== "pending") continue;
      writeLine(client, {
        op: "output",
        tag: message.tag,
        generation: sub.generation,
        data,
        reset: true,
        cols,
        rows,
      });
      if (sub.pending.length > 0) {
        writeLine(client, {
          op: "output",
          tag: message.tag,
          generation: sub.generation,
          data: sub.pending.join(""),
          reset: false,
          cols,
          rows,
        });
      }
      clearSub(client);
      writeLine(client, { op: "exit", tag: message.tag, code: term.exitCode ?? -1 });
      term.pendingExitClients?.delete(client);
      resolved = true;
    }
    if (resolved) maybeFinalizeExitedTerminal(term);
    return;
  }
  for (const client of clients) {
    const sub = client.sub;
    if (!sub || sub.tag !== message.tag || sub.requestId !== message.id || sub.phase !== "pending") continue;
    if (client.paused) {
      sub.pendingReset = { data, cols, rows };
    } else {
      deliverSnapshot(client, sub, { data, cols, rows });
    }
  }
}

function resizeTerminal(term, cols, rows) {
  if (!term || term.exited) return;
  if (cols === term.cols && rows === term.rows) return;
  term.cols = cols;
  term.rows = rows;
  try {
    term.pty.resize(cols, rows);
  } catch {}
  flushWorkerPendingNow(term);
  updateScreen(term, { type: "resize", tag: term.tag, cols, rows });
  for (const client of clients) {
    const sub = client.sub;
    if (sub && sub.tag === term.tag) {
      // 旧快照和积压输出属于旧网格，不能用新尺寸合并发送。
      if (sub.phase === "pending" || sub.pending.length) {
        requestSnapshot(client, term, sub);
      } else {
        sub.cols = cols;
        sub.rows = rows;
      }
    }
  }
}

function attachWaitingSubscribers(term) {
  for (const client of clients) {
    const sub = client.sub;
    if (!sub || sub.tag !== term.tag || sub.phase !== "waiting") continue;
    if (sub.cols > 0 && sub.rows > 0) resizeTerminal(term, sub.cols, sub.rows);
    requestSnapshot(client, term, sub);
  }
}

function onPtyData(term, data) {
  if (term.exited || typeof data !== "string" || data.length === 0) return;
  queueWorkerData(term, data);
  for (const client of clients) {
    const sub = client.sub;
    if (sub && sub.tag === term.tag) deliverIncremental(client, sub, data, term);
  }
}

function finalizeTerminal(term) {
  if (!term || terminals.get(term.tag) !== term) return;
  if (term.exitFallbackTimer) {
    clearTimeout(term.exitFallbackTimer);
    term.exitFallbackTimer = null;
  }
  terminals.delete(term.tag);
  postWorker(term.worker, { type: "dispose", tag: term.tag });
  armIdle();
}

function maybeFinalizeExitedTerminal(term) {
  if (!term || !term.exited) return;
  if (term.pendingExitClients && term.pendingExitClients.size > 0) return;
  finalizeTerminal(term);
}

function finishTerminal(term, code) {
  if (term.exited) return;
  flushWorkerPendingNow(term);
  term.exited = true;
  const exitCode = Number.isInteger(code) ? code : -1;
  term.exitCode = exitCode;
  term.pendingExitClients = new Set();
  term.exitFallbackTimer = setTimeout(() => {
    term.exitFallbackTimer = null;
    for (const client of [...(term.pendingExitClients ?? [])]) {
      const sub = client.sub;
      if (sub && sub.tag === term.tag) clearSub(client);
      writeLine(client, { op: "exit", tag: term.tag, code: exitCode });
      term.pendingExitClients.delete(client);
    }
    maybeFinalizeExitedTerminal(term);
  }, 2000);
  for (const client of [...clients]) {
    const sub = client.sub;
    if (sub && sub.tag === term.tag) {
      if (sub.phase === "pending" && !sub.pendingReset) {
        term.pendingExitClients.add(client);
        continue;
      }
      if (sub.pendingReset) {
        writeLine(client, {
          op: "output",
          tag: term.tag,
          generation: sub.generation,
          data: sub.pendingReset.data,
          reset: true,
          cols: sub.pendingReset.cols,
          rows: sub.pendingReset.rows,
        });
      }
      if (sub.pending.length > 0 && (sub.phase === "streaming" || sub.pendingReset)) {
        writeLine(client, {
          op: "output",
          tag: term.tag,
          generation: sub.generation,
          data: sub.pending.join(""),
          reset: false,
          cols: sub.cols,
          rows: sub.rows,
        });
      }
      clearSub(client);
    }
    writeLine(client, { op: "exit", tag: term.tag, code: exitCode });
  }
  maybeFinalizeExitedTerminal(term);
}

function onPtyExit(term, event) {
  // node-pty 1.1 的 DLL 模式在输出管道关闭后仍保留转发线程和输入句柄。
  // 只在收到退出事件后释放本终端的资源，不对退出中的子进程再次发信号。
  const agent = term.pty._agent;
  agent?.inSocket?.destroy();
  agent?._conoutSocketWorker?.dispose();
  const code = Number.isInteger(event?.exitCode) ? event.exitCode : -1;
  finishTerminal(term, code);
}

function buildEnv(overrides) {
  const env = {};
  for (const [key, value] of Object.entries(process.env)) {
    if (value === undefined) continue;
    const upper = key.toUpperCase();
    if (upper === "PI_DESK_TERM" || upper === "PI_DESK_WINDOW_TOKEN") continue;
    env[key] = value;
  }
  for (const [key, value] of Object.entries(overrides)) {
    if (!key) continue;
    const upper = key.toUpperCase();
    for (const existing of Object.keys(env)) {
      if (existing.toUpperCase() === upper) delete env[existing];
    }
    if (value === null || value === undefined) continue;
    env[key] = String(value);
  }
  return env;
}

function sendOpenError(client, tag, message) {
  writeLine(client, { op: "error", tag: typeof tag === "string" ? tag : null, message });
}

function handleOpen(client, message) {
  const tag = message.tag;
  if (typeof tag !== "string" || tag.length === 0) {
    sendOpenError(client, tag, "invalid tag");
    return;
  }
  if (terminals.has(tag)) {
    sendOpenError(client, tag, "terminal tag already exists");
    return;
  }
  const exe = message.exe;
  if (typeof exe !== "string" || exe.length === 0) {
    sendOpenError(client, tag, "invalid exe");
    return;
  }
  if (!Array.isArray(message.args) || message.args.some((arg) => typeof arg !== "string")) {
    sendOpenError(client, tag, "invalid args");
    return;
  }
  const cwd = message.cwd;
  if (typeof cwd !== "string" || cwd.length === 0) {
    sendOpenError(client, tag, "invalid cwd");
    return;
  }
  if (message.env !== undefined && message.env !== null && (typeof message.env !== "object" || Array.isArray(message.env))) {
    sendOpenError(client, tag, "invalid env");
    return;
  }
  const cols = normalizeDimension(message.cols, 80);
  const rows = normalizeDimension(message.rows, 24);
  const env = buildEnv(message.env && typeof message.env === "object" ? message.env : {});

  let proc;
  try {
    proc = pty.spawn(exe, message.args, {
      name: "xterm-256color",
      cols,
      rows,
      cwd,
      env,
      useConpty: true,
      // 随 node-pty 发布的 ConPTY 可直接转发 VT 输出，避免系统控制台按约 16 ms 重绘。
      useConptyDll: true,
      windowsHide: true,
    });
  } catch (err) {
    sendOpenError(client, tag, String(err?.message ?? err));
    return;
  }

  const item = { ...message };
  delete item.args;
  delete item.exe;
  delete item.env;
  delete item.op;
  delete item.cols;
  delete item.rows;
  item.pid = proc.pid;

  const term = {
    tag,
    item,
    pty: proc,
    pid: proc.pid,
    cols,
    rows,
    worker: pickWorker(),
    workerPending: "",
    workerTimer: null,
    recovery: new ScreenRecovery(cols, rows),
    workerOutstanding: 0,
    workerPaused: false,
    exited: false,
  };
  terminals.set(tag, term);
  hadActivity = true;
  armIdle();
  postWorker(term.worker, { type: "create", tag, cols, rows });
  proc.onData((data) => onPtyData(term, data));
  proc.onExit((event) => onPtyExit(term, event));
  writeLine(client, { op: "opened", tag, pid: proc.pid });
  attachWaitingSubscribers(term);
}

function handleSelect(client, message) {
  clearSub(client);
  const tag = message.tag;
  if (tag === null || tag === undefined) return;
  if (typeof tag !== "string" || tag.length === 0) return;
  const generation = Number.isInteger(message.generation) ? message.generation : 0;
  const cols = normalizeDimension(message.cols, 0);
  const rows = normalizeDimension(message.rows, 0);
  const sub = {
    tag,
    generation,
    cols,
    rows,
    phase: "waiting",
    requestId: 0,
    pending: [],
    pendingBytes: 0,
    pendingReset: null,
    needsSnapshot: false,
  };
  client.sub = sub;
  const term = terminals.get(tag);
  if (!term || term.exited) return;
  if (cols > 0 && rows > 0) resizeTerminal(term, cols, rows);
  requestSnapshot(client, term, sub);
}

function handleInput(message) {
  if (typeof message.tag !== "string" || typeof message.data !== "string") return;
  const term = terminals.get(message.tag);
  if (!term || term.exited) return;
  try {
    term.pty.write(message.data);
  } catch {}
}

function handleResize(message) {
  if (typeof message.tag !== "string") return;
  const cols = normalizeDimension(message.cols, 0);
  const rows = normalizeDimension(message.rows, 0);
  if (!cols || !rows) return;
  const term = terminals.get(message.tag);
  if (!term) return;
  resizeTerminal(term, cols, rows);
}

function handleClose(message) {
  if (typeof message.tag !== "string") return;
  const term = terminals.get(message.tag);
  if (!term || term.exited) return;
  try {
    term.pty.kill();
  } catch (error) {
    for (const client of clients) writeLine(client, { op: 'close_failed', tag: term.tag, message: error.message });
  }
}

function handleMessage(client, message) {
  if (!message || typeof message !== "object" || Array.isArray(message)) return;
  switch (message.op) {
    case "open":
      handleOpen(client, message);
      break;
    case "select":
      handleSelect(client, message);
      break;
    case "input":
      handleInput(message);
      break;
    case "resize":
      handleResize(message);
      break;
    case "close":
      handleClose(message);
      break;
    default:
      break;
  }
}

function onClientData(client, chunk) {
  if (client.closed) return;
  client.buffer += chunk;
  if (!client.authed && client.buffer.length > 4096 && client.buffer.indexOf("\n") === -1) {
    destroyClient(client);
    return;
  }
  if (client.buffer.length > MAX_LINE_CHARS) {
    destroyClient(client);
    return;
  }
  let newlineIndex;
  while (!client.closed && (newlineIndex = client.buffer.indexOf("\n")) !== -1) {
    let line = client.buffer.slice(0, newlineIndex);
    client.buffer = client.buffer.slice(newlineIndex + 1);
    if (line.endsWith("\r")) line = line.slice(0, -1);
    if (line.length === 0) continue;
    let message;
    if (!client.authed) {
      if (line.length > 4096) {
        destroyClient(client);
        return;
      }
      try {
        message = JSON.parse(line);
      } catch {
        destroyClient(client);
        return;
      }
      if (!handleHello(client, message)) return;
      continue;
    }
    try {
      message = JSON.parse(line);
    } catch {
      destroyClient(client);
      return;
    }
    handleMessage(client, message);
  }
}

const server = net.createServer((socket) => {
  if (shuttingDown) {
    socket.destroy();
    return;
  }
  allSockets.add(socket);
  const client = {
    socket,
    authed: false,
    buffer: "",
    authTimer: null,
    sub: null,
    paused: false,
    closed: false,
  };
  client.authTimer = setTimeout(() => {
    if (!client.authed) destroyClient(client);
  }, AUTH_TIMEOUT_MS);
  socket.setEncoding("utf8");
  socket.on("data", (chunk) => onClientData(client, chunk));
  socket.on("error", () => destroyClient(client));
  socket.on("close", () => destroyClient(client));
  socket.on("drain", () => onDrain(client));
});

server.on("error", (err) => {
  if (err && err.code === "EADDRINUSE") {
    console.error(`[pidesk-broker] pipe already in use: ${PIPE_PATH}`);
    process.exit(0);
  }
  console.error(`[pidesk-broker] server error: ${err?.stack ?? err}`);
  process.exit(1);
});

server.listen(PIPE_PATH);
armIdle();

process.on("SIGINT", () => shutdown(true));
process.on("SIGTERM", () => shutdown(true));
