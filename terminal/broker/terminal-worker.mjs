import { parentPort } from "node:worker_threads";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const { Terminal } = require("@xterm/headless");
const { SerializeAddon } = require("@xterm/addon-serialize");

const SCROLLBACK = 1000;
const DEFAULT_COLS = 80;
const DEFAULT_ROWS = 24;

/** @type {Map<string, {tag: string, ops: Array<string | ((q: any) => void)>, running: boolean, state: any}>} */
const queues = new Map();

function post(message) {
  try {
    parentPort.postMessage(message);
  } catch {
    // Parent is gone; nothing left to notify.
  }
}

function createState(tag, cols, rows, replay) {
  const terminal = new Terminal({
    cols: cols > 0 ? cols : DEFAULT_COLS,
    rows: rows > 0 ? rows : DEFAULT_ROWS,
    scrollback: SCROLLBACK,
    allowProposedApi: true,
    convertEol: false,
    cursorBlink: false,
  });
  const serializeAddon = new SerializeAddon();
  terminal.loadAddon(serializeAddon);
  // Headless xterm answers DA/DSR/OSC queries through onData; forward those replies to the PTY.
  const state = { terminal, serializeAddon, replay };
  state.onData = terminal.onData((data) => {
    if (state.replay) return;
    if (typeof data === "string" && data.length > 0) {
      post({ type: "reply", tag, data });
    }
  });
  return state;
}

function disposeState(state) {
  if (!state) return;
  try {
    state.onData?.dispose?.();
  } catch {}
  try {
    state.serializeAddon?.dispose?.();
  } catch {}
  try {
    state.terminal?.dispose?.();
  } catch {}
}

function enqueue(tag, op) {
  let q = queues.get(tag);
  if (!q) {
    q = { tag, ops: [], running: false, state: null };
    queues.set(tag, q);
  }
  // 解析器忙时只合并相邻输出，不能跨越快照或改尺寸操作。
  const last = q.ops.length - 1;
  if (typeof op === "string" && typeof q.ops[last] === "string") q.ops[last] += op;
  else q.ops.push(op);
  if (!q.running) void drainQueue(q);
}

async function drainQueue(q) {
  q.running = true;
  try {
    while (q.ops.length > 0) {
      const op = q.ops.shift();
      try {
        if (typeof op === "string") {
          if (q.state) await writeTerminal(q.state.terminal, op);
        } else op(q);
      } catch (err) {
        post({ type: "error", tag: q.tag, message: String(err?.message ?? err) });
      } finally {
        if (typeof op === "string") post({ type: "ack", tag: q.tag, bytes: op.length });
      }
    }
  } finally {
    q.running = false;
    if (q.ops.length === 0 && !q.state && queues.get(q.tag) === q) {
      queues.delete(q.tag);
    }
  }
}

function writeTerminal(terminal, data) {
  return new Promise((resolve) => {
    terminal.write(data, () => resolve());
  });
}

function handleMessage(message) {
  if (!message || typeof message !== "object") return;
  const tag = typeof message.tag === "string" ? message.tag : "";
  if (!tag) return;

  switch (message.type) {
    case "create": {
      const cols = Number.isInteger(message.cols) && message.cols > 0 ? message.cols : DEFAULT_COLS;
      const rows = Number.isInteger(message.rows) && message.rows > 0 ? message.rows : DEFAULT_ROWS;
      enqueue(tag, (q) => {
        if (q.state) {
          disposeState(q.state);
          q.state = null;
        }
        q.state = createState(tag, cols, rows, message.replay);
      });
      break;
    }
    case "live":
      enqueue(tag, q => { if (q.state) q.state.replay = false; });
      break;
    case "data": {
      if (typeof message.data !== "string" || message.data.length === 0) return;
      enqueue(tag, message.data);
      break;
    }
    case "resize": {
      const cols = Number.isInteger(message.cols) && message.cols > 0 ? message.cols : 0;
      const rows = Number.isInteger(message.rows) && message.rows > 0 ? message.rows : 0;
      if (!cols || !rows) return;
      enqueue(tag, (q) => {
        if (!q.state) return;
        const { terminal } = q.state;
        const shrinking = cols < terminal.cols;
        terminal.resize(cols, rows);
        // xterm 6 缩窄时只裁剪普通缓冲区。序列化器按备用缓冲区的实际行长读取，
        // 隐藏的旧列会在回放时多换一行，导致后续内容和光标错位。
        if (shrinking) {
          const alt = terminal._core.buffers.alt;
          const blank = alt.getNullCell();
          for (let i = 0; i < alt.lines.length; i++) {
            const line = alt.lines.get(i);
            if (line.length > terminal.cols) line.resize(terminal.cols, blank);
          }
        }
      });
      break;
    }
    case "checkpoint":
    case "snapshot": {
      const id = message.id;
      enqueue(tag, (q) => {
        if (!q.state) {
          if (message.type === "checkpoint") {
            post({ type: "checkpoint", tag, failed: true });
            return;
          }
          post({ type: "snapshot", tag, id, data: "", cols: 0, rows: 0 });
          return;
        }
        const { terminal, serializeAddon } = q.state;
        let data = "";
        try {
          data = serializeAddon.serialize({ scrollback: SCROLLBACK });
          // xterm 6 的快照不包含 DECTCEM，补回应用要求隐藏的光标。
          if (terminal._core?.coreService?.isCursorHidden) data += "\x1b[?25l";
        } catch (err) {
          post({ type: "error", tag, message: String(err?.message ?? err) });
          if (message.type === "checkpoint") {
            post({ type: "checkpoint", tag, failed: true, cols: terminal.cols, rows: terminal.rows });
            return;
          }
        }
        post({
          type: message.type,
          tag,
          id,
          data: typeof data === "string" ? data : "",
          cols: terminal.cols,
          rows: terminal.rows,
        });
      });
      break;
    }
    case "dispose": {
      enqueue(tag, (q) => {
        if (q.state) {
          disposeState(q.state);
          q.state = null;
        }
      });
      break;
    }
    default:
      break;
  }
}

parentPort.on("message", handleMessage);
