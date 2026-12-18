import { randomUUID } from "node:crypto";
import { existsSync, mkdirSync, watch } from "node:fs";
import { join, resolve } from "node:path";
import {
  ctlScriptPath,
  hostCmdDir,
  hostReceiptsDir,
  modelsConfigPath,
  selfDir,
  settingsConfigPath,
  statePath,
  termsDir,
} from "./config.mjs";
import { isPidAlive, readJsonSafe, removeFileQuietly, writeJsonAtomic } from "./fs-utils.mjs";
import { resolveSession } from "./history.mjs";
import { collectLiveSessions } from "./live-sessions.mjs";

export function getHostStatus() {
  const hostState = readJsonSafe(statePath);
  const alive = Boolean(hostState && hostState.alive !== false && isPidAlive(hostState.pid));
  return {
    alive,
    pid: alive ? hostState.pid : null,
    activeKey: alive ? hostState.activeKey ?? null : null,
    terminalsCount: alive && Array.isArray(hostState.terminals) ? hostState.terminals.length : 0,
  };
}

export async function sendHostCommand(payload, timeoutMs = 10000) {
  const host = getHostStatus();
  if (!host.alive) {
    throw new Error(`PiDesk host is not running. Launch ${join(selfDir, "PiDesk.exe")} first.`);
  }

  const msgId = `${Date.now()}-${randomUUID().slice(0, 8)}`;
  mkdirSync(hostReceiptsDir, { recursive: true });
  const cmdFile = join(hostCmdDir, `${msgId}.json`);
  const receiptFile = join(hostReceiptsDir, `${msgId}.json`);
  const deadline = Date.now() + timeoutMs;
  writeJsonAtomic(cmdFile, { ...payload, id: msgId, expires: deadline });

  try {
    while (Date.now() <= deadline) {
      if (existsSync(receiptFile)) {
        const receipt = readJsonSafe(receiptFile);
        if (receipt) {
          if (!receipt.ok) {
            throw new Error(`PiDesk host rejected ${payload.action}: ${receipt.error || "unknown_error"}`);
          }
          return receipt;
        }
      }
      await new Promise((r) => setTimeout(r, 40));
    }
    throw new Error(`Timed out waiting ${timeoutMs}ms for PiDesk host receipt (${payload.action}).`);
  } finally {
    // 超时/出错后收回请求，避免宿主稍后重启或空闲时把已放弃的动作补执行。
    removeFileQuietly(cmdFile);
    removeFileQuietly(receiptFile);
  }
}

function waitForTermReady(tag, timeoutMs = 15000) {
  const targetFile = join(termsDir, `${tag}.wt.json`);
  const isReady = () => {
    const data = readJsonSafe(targetFile);
    if (data && data.alive !== false && Number.isInteger(data.pid) && isPidAlive(data.pid) && data.inbox) {
      return data;
    }
    return null;
  };

  const immediate = isReady();
  if (immediate) return Promise.resolve(immediate);

  return new Promise((resolveReady, rejectReady) => {
    let settled = false;
    let watcher = null;
    let poll = null;
    let timer = null;

    const cleanup = () => {
      if (watcher) {
        try {
          watcher.close();
        } catch {
          // ignore
        }
        watcher = null;
      }
      if (poll) clearInterval(poll);
      if (timer) clearTimeout(timer);
    };

    const check = () => {
      if (settled) return;
      const ready = isReady();
      if (ready) {
        settled = true;
        cleanup();
        resolveReady(ready);
      }
    };

    try {
      mkdirSync(termsDir, { recursive: true });
      watcher = watch(termsDir, () => check());
      watcher.on("error", () => {});
    } catch {
      // fallback to timer
    }

    poll = setInterval(check, 120);
    timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      cleanup();
      rejectReady(new Error(`Timed out waiting ${timeoutMs}ms for Pi session terminal (tag=${tag}) inbox to become ready.`));
    }, timeoutMs);
    check();
  });
}

export async function openSession({
  cwd,
  sessionId,
  sessionFile,
  activate = false,
  sessionName,
  thinkingLevel,
  waitReadyMs = 15000,
} = {}) {
  const payload = { action: "open_session", activate: activate === true };
  if (cwd) payload.cwd = resolve(cwd);
  if (sessionId) payload.sessionId = sessionId;
  if (sessionFile) payload.sessionFile = resolve(sessionFile);

  const receipt = await sendHostCommand(payload, 12000);
  if (!receipt.tag) {
    throw new Error("PiDesk open_session receipt did not include terminal tag.");
  }

  await waitForTermReady(receipt.tag, waitReadyMs);
  let configureReceipt = null;
  if (sessionName || thinkingLevel) {
    const cfg = await configureSession(receipt.tag, { sessionName, thinkingLevel });
    configureReceipt = cfg.receipt;
  }
  // 刚打开的终端来自宿主 state.json / wt.json，legacy 进程扫描只会白白启动 PowerShell CIM。
  const live = collectLiveSessions({ includeLegacy: false }).find(
    (s) => s.tag && s.tag.toLowerCase() === receipt.tag.toLowerCase(),
  );
  return {
    receipt,
    ...(configureReceipt ? { configureReceipt } : {}),
    session: live || {
      tag: receipt.tag,
      key: receipt.key,
      cwd: receipt.cwd,
      sessionFile: receipt.sessionFile || null,
      sessionId: receipt.sessionId || null,
      sessionName: sessionName || null,
      thinkingLevel: thinkingLevel || null,
      inboxReady: true,
    },
  };
}

export async function sendInboxCommand(session, payload, timeoutMs = 8000) {
  if (!session.inboxReady || !session.inbox) {
    throw new Error(
      `Session ${session.shortId} [${session.workspace}] (tag=${session.tag}) does not have an active inbox listener.`,
    );
  }
  const msgId = `${Date.now()}-${randomUUID().slice(0, 8)}`;
  const inboxDir = session.inbox;
  const receiptsDir = join(inboxDir, "receipts");
  mkdirSync(receiptsDir, { recursive: true });

  const msgFile = join(inboxDir, `${msgId}.json`);
  const receiptFile = join(receiptsDir, `${msgId}.json`);
  const deadline = Date.now() + timeoutMs;
  writeJsonAtomic(msgFile, { ...payload, id: msgId, expires: deadline });

  try {
    while (Date.now() <= deadline) {
      if (existsSync(receiptFile)) {
        const receipt = readJsonSafe(receiptFile);
        if (receipt) return receipt;
      }
      await new Promise((r) => setTimeout(r, 40));
    }
    throw new Error(`Timed out waiting ${timeoutMs}ms for receipt from session ${session.shortId} (${session.tag}).`);
  } finally {
    // 超时后收回消息文件，避免终端稍后才拉取到并执行已放弃的 send/configure/abort。
    removeFileQuietly(msgFile);
    removeFileQuietly(receiptFile);
  }
}

export async function configureSession(target, { model, thinkingLevel, sessionName, timeoutMs = 8000 } = {}) {
  const session = resolveSession(target);
  const payload = { action: "configure" };
  if (model) payload.model = model;
  if (thinkingLevel) payload.thinkingLevel = thinkingLevel;
  if (sessionName) payload.sessionName = sessionName;

  const receipt = await sendInboxCommand(session, payload, timeoutMs);
  if (!receipt.ok) {
    throw new Error(`configure failed for ${session.shortId}: ${receipt.error || "unknown_error"}`);
  }
  return { session, receipt };
}

export async function sendMessage(
  target,
  message,
  { mode = "followUp", expandPromptTemplates = true, timeoutMs = 8000 } = {},
) {
  if (!["followUp", "steer", "idle"].includes(mode)) {
    throw new Error(`Invalid mode "${mode}". Expected followUp, steer, or idle.`);
  }
  const session = resolveSession(target);
  const baseTurnSeq = Number.isInteger(session.turnSeq) ? session.turnSeq : 0;
  const receipt = await sendInboxCommand(
    session,
    {
      action: "send",
      content: message,
      deliverAs: mode === "steer" ? "steer" : "followUp",
      expandPromptTemplates,
      onlyIfIdle: mode === "idle",
    },
    timeoutMs,
  );

  if (!receipt.ok) {
    throw new Error(`Message rejected by ${session.shortId} [${session.workspace}]: ${receipt.error}`);
  }

  const waitTarget = session.sessionId || session.tag;
  const waitCommand = `node "${ctlScriptPath}" wait ${waitTarget} --after-seq ${baseTurnSeq} --json`;
  return {
    session: {
      tag: session.tag,
      sessionId: session.sessionId,
      shortId: session.shortId,
      workspace: session.workspace,
      cwd: session.cwd,
      sessionFile: session.sessionFile,
      model: receipt.model || session.model,
    },
    receipt,
    baseTurnSeq,
    waitCommand,
  };
}

export async function abortSession(target, timeoutMs = 6000) {
  const session = resolveSession(target);
  const receipt = await sendInboxCommand(session, { action: "abort" }, timeoutMs);
  if (!receipt.ok) {
    throw new Error(`Abort failed for ${session.shortId}: ${receipt.error || "unknown_error"}`);
  }
  return { session, receipt };
}

export async function focusSession(target) {
  const session = resolveSession(target);
  const receipt = await sendHostCommand({
    action: "focus_session",
    tag: session.tag,
    key: session.key,
    sessionFile: session.sessionFile,
    sessionId: session.sessionId,
  });
  return { session, receipt };
}

export async function closeSession(target, { archive = false } = {}) {
  const session = resolveSession(target);
  const receipt = await sendHostCommand({
    action: "close_session",
    tag: session.tag,
    key: session.key,
    sessionFile: session.sessionFile,
    sessionId: session.sessionId,
    archive: Boolean(archive),
  });
  return { session, receipt };
}

export async function archiveSession(target, { archived = true } = {}) {
  const session = resolveSession(target, { includeClosed: true });
  const receipt = await sendHostCommand({
    action: "archive_session",
    tag: session.tag,
    key: session.key,
    sessionFile: session.sessionFile,
    sessionId: session.sessionId,
    archive: Boolean(archived),
  });
  return { session, receipt };
}

export async function listModels(target) {
  // legacy 进程分支永远没有 inbox，扫描 CIM 对 list_models 没有意义。
  const live = collectLiveSessions({ includeLegacy: false }).filter((s) => s.inboxReady);
  let session = null;
  if (target) {
    session = resolveSession(target);
  } else if (live.length > 0) {
    session = live[0];
  }

  if (session && session.inboxReady) {
    const receipt = await sendInboxCommand(session, { action: "list_models" }, 6000);
    if (receipt.ok) {
      return {
        source: "live_session",
        sessionTag: session.tag,
        currentModel: receipt.currentModel ?? null,
        thinkingLevel: receipt.thinkingLevel ?? null,
        models: receipt.models || [],
      };
    }
  }

  const modelsJson = readJsonSafe(modelsConfigPath);
  const settingsJson = readJsonSafe(settingsConfigPath);
  const fallbackModels = [];
  if (modelsJson?.providers && typeof modelsJson.providers === "object") {
    for (const [provider, cfg] of Object.entries(modelsJson.providers)) {
      if (!cfg || !Array.isArray(cfg.models)) continue;
      for (const m of cfg.models) {
        if (!m?.id) continue;
        fallbackModels.push({
          provider,
          id: m.id,
          name: m.name || m.id,
          reasoning: Boolean(m.reasoning),
        });
      }
    }
  }
  return {
    source: "models.json",
    defaultProvider: settingsJson?.defaultProvider ?? null,
    defaultModel: settingsJson?.defaultModel ?? null,
    defaultThinkingLevel: settingsJson?.defaultThinkingLevel ?? null,
    models: fallbackModels,
  };
}
