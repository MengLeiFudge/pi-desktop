import { mkdirSync, readdirSync, readFileSync, renameSync, unlinkSync, watch, writeFileSync, type FSWatcher } from "node:fs";
import { dirname, join } from "node:path";
import type { ExtensionAPI, ExtensionContext, ImageContent, TextContent } from "@earendil-works/pi-coding-agent";

type MessageContent = string | Array<TextContent | ImageContent>;

interface InboxMessage {
  id?: string;
  action?: "send" | "configure" | "abort" | "list_models" | "shutdown";
  pid?: number;
  procStartMs?: number;
  expires?: number;
  file?: string;
  content?: MessageContent;
  deliverAs?: "followUp" | "steer";
  expandPromptTemplates?: boolean;
  onlyIfIdle?: boolean;
  model?: string;
  thinkingLevel?: string;
  sessionName?: string;
}

export default function (pi: ExtensionAPI) {
  const tag = process.env.PI_DESK_WINDOW_TOKEN;
  const local = process.env.LOCALAPPDATA;
  if (!tag || !/^[a-f0-9]{32}$/.test(tag) || !local) return;

  const runtimeDir = process.env.PI_DESK_HOME || process.env.PI_DESK_PREVIEW_HOME || join(local, "PiDesk");
  const termsDir = join(runtimeDir, "terms");
  const statusFile = join(termsDir, `${tag}.wt.json`);
  const inboxDir = join(runtimeDir, "inbox", tag);
  const receiptsDir = join(inboxDir, "receipts");

  let workingSince: string | null = null;
  let lastFile: string | null = null;
  let lastSessionId: string | null = null;
  let lastCtx: ExtensionContext | null = null;
  let turnSeq = 0;
  let lastSettledAt: string | null = null;
  let writeSeq = 0;
  let started = false;
  let draining = false;
  let drainAgain = false;
  let watcher: FSWatcher | null = null;
  let pollTimer: ReturnType<typeof setInterval> | null = null;

  const writeJsonAtomic = (targetPath: string, data: unknown) => {
    try {
      mkdirSync(dirname(targetPath), { recursive: true });
      const temp = `${targetPath}.${process.pid}.${writeSeq++}.tmp`;
      writeFileSync(temp, JSON.stringify(data));
      renameSync(temp, targetPath);
    } catch {
      // 忽略瞬时文件锁或清理中的写失败，避免影响主会话
    }
  };

  const currentModelInfo = (ctx: ExtensionContext | null) => {
    const model = ctx?.model;
    return model ? { provider: model.provider, id: model.id, name: model.name } : null;
  };

  const currentThinkingLevel = (ctx: ExtensionContext | null) => {
    if (typeof pi.getThinkingLevel === "function") {
      try {
        return pi.getThinkingLevel();
      } catch {
        // ignore
      }
    }
    return ctx?.thinkingLevel ?? null;
  };

  const currentSessionName = () => {
    if (typeof pi.getSessionName === "function") {
      try {
        return pi.getSessionName() ?? null;
      } catch {
        // ignore
      }
    }
    return null;
  };

  const procStartMs = Math.round(Date.now() - process.uptime() * 1000);

  const publish = (ctx: ExtensionContext | null, alive: boolean) => {
    if (ctx) lastCtx = ctx;
    const activeCtx = ctx ?? lastCtx;
    if (activeCtx?.sessionManager) {
      const file = activeCtx.sessionManager.getSessionFile?.();
      if (file) lastFile = file;
      const sessionId = activeCtx.sessionManager.getSessionId?.();
      if (sessionId) lastSessionId = sessionId;
    }
    writeJsonAtomic(statusFile, {
      tag,
      file: lastFile,
      sessionId: lastSessionId,
      cwd: process.cwd(),
      pid: process.pid,
      procStartMs,
      alive,
      workingSince,
      turnSeq,
      lastSettledAt,
      model: currentModelInfo(activeCtx),
      thinkingLevel: currentThinkingLevel(activeCtx),
      sessionName: currentSessionName(),
      updatedAt: new Date().toISOString(),
      inbox: inboxDir,
    });
  };

  const hasValidContent = (content: unknown): content is MessageContent => {
    if (typeof content === "string") return content.length > 0;
    if (Array.isArray(content)) return content.length > 0;
    return false;
  };

  const resolveModel = (ctx: ExtensionContext, requested: string) => {
    const trimmed = requested.trim();
    if (!trimmed) return undefined;
    const slash = trimmed.indexOf("/");
    if (slash > 0) {
      const provider = trimmed.slice(0, slash);
      const modelId = trimmed.slice(slash + 1);
      const direct = ctx.modelRegistry.find(provider, modelId);
      if (direct) return direct;
      const lowerProvider = provider.toLowerCase();
      const lowerId = modelId.toLowerCase();
      return ctx.modelRegistry.getAll().find(
        (m) => m.provider.toLowerCase() === lowerProvider && m.id.toLowerCase() === lowerId,
      );
    }
    const all = ctx.modelRegistry.getAll();
    const exactCustom = all.find((m) => m.provider === "custom" && m.id === trimmed);
    if (exactCustom) return exactCustom;
    const exactId = all.find((m) => m.id === trimmed);
    if (exactId) return exactId;
    const lower = trimmed.toLowerCase();
    return (
      all.find((m) => m.provider === "custom" && m.id.toLowerCase() === lower) ??
      all.find((m) => m.id.toLowerCase() === lower)
    );
  };

  const drainInbox = async () => {
    if (draining) {
      drainAgain = true;
      return;
    }
    draining = true;
    try {
      do {
        drainAgain = false;
        let files: string[] = [];
        try {
          files = readdirSync(inboxDir, { withFileTypes: true })
            .filter((entry) => entry.isFile() && entry.name.endsWith(".json"))
            .map((entry) => entry.name)
            .sort();
        } catch {
          break;
        }

        for (const name of files) {
          const src = join(inboxDir, name);
          const procPath = join(inboxDir, `${name}.${process.pid}.processing`);
          try {
            renameSync(src, procPath);
          } catch {
            continue;
          }

          const fileStem = name.replace(/\.json$/i, "");
          const receiptPath = join(receiptsDir, `${fileStem}.json`);
          try {
            let payload: InboxMessage;
            try {
              payload = JSON.parse(readFileSync(procPath, "utf8")) as InboxMessage;
            } catch (error) {
              writeJsonAtomic(receiptPath, {
                id: fileStem,
                ok: false,
                error: error instanceof Error ? error.message : "invalid_json",
                handledAt: new Date().toISOString(),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
              continue;
            }

            const msgId = typeof payload?.id === "string" && payload.id.length > 0 ? payload.id : fileStem;
            const action = payload?.action ?? "send";

            if (typeof payload.expires === "number" && Date.now() > payload.expires) continue;
            if (action === "shutdown") {
              const file = lastCtx?.sessionManager.getSessionFile?.();
              if (lastCtx && file && typeof payload.file === "string" && file.toLowerCase() === payload.file.toLowerCase()
                && payload.pid === process.pid && payload.procStartMs === procStartMs
                && typeof payload.expires === "number" && Date.now() <= payload.expires
                && (!payload.onlyIfIdle || (workingSince === null && lastCtx.isIdle()))) {
                lastCtx.shutdown();
              }
              continue;
            }

            if (action === "list_models") {
              const all = (lastCtx?.modelRegistry?.getAll() ?? []).map((m) => ({
                provider: m.provider,
                id: m.id,
                name: m.name,
                reasoning: Boolean(m.reasoning),
              }));
              writeJsonAtomic(receiptPath, {
                id: msgId,
                ok: true,
                action: "list_models",
                currentModel: currentModelInfo(lastCtx),
                thinkingLevel: currentThinkingLevel(lastCtx),
                models: all,
                handledAt: new Date().toISOString(),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
              continue;
            }

            if (action === "abort") {
              const wasWorking = workingSince !== null;
              try {
                lastCtx?.abort();
                writeJsonAtomic(receiptPath, {
                  id: msgId,
                  ok: true,
                  action: "abort",
                  wasWorking,
                  turnSeq,
                  handledAt: new Date().toISOString(),
                  pid: process.pid,
                  tag,
                  file: lastFile,
                  sessionId: lastSessionId,
                });
              } catch (error) {
                writeJsonAtomic(receiptPath, {
                  id: msgId,
                  ok: false,
                  action: "abort",
                  error: error instanceof Error ? error.message : String(error),
                  handledAt: new Date().toISOString(),
                  pid: process.pid,
                  tag,
                  file: lastFile,
                  sessionId: lastSessionId,
                });
              }
              continue;
            }

            if (action === "configure") {
              if (!lastCtx) {
                writeJsonAtomic(receiptPath, {
                  id: msgId,
                  ok: false,
                  action: "configure",
                  error: "session_context_not_ready",
                  handledAt: new Date().toISOString(),
                  pid: process.pid,
                  tag,
                  file: lastFile,
                  sessionId: lastSessionId,
                });
                continue;
              }
              try {
                if (typeof payload.model === "string" && payload.model.trim().length > 0) {
                  const found = resolveModel(lastCtx, payload.model);
                  if (!found) {
                    writeJsonAtomic(receiptPath, {
                      id: msgId,
                      ok: false,
                      action: "configure",
                      error: "model_not_found",
                      requestedModel: payload.model,
                      handledAt: new Date().toISOString(),
                      pid: process.pid,
                      tag,
                      file: lastFile,
                      sessionId: lastSessionId,
                    });
                    continue;
                  }
                  const switched = await pi.setModel(found);
                  if (!switched) {
                    writeJsonAtomic(receiptPath, {
                      id: msgId,
                      ok: false,
                      action: "configure",
                      error: "set_model_failed",
                      requestedModel: payload.model,
                      handledAt: new Date().toISOString(),
                      pid: process.pid,
                      tag,
                      file: lastFile,
                      sessionId: lastSessionId,
                    });
                    continue;
                  }
                }

                if (typeof payload.thinkingLevel === "string" && payload.thinkingLevel.trim().length > 0) {
                  pi.setThinkingLevel(payload.thinkingLevel.trim() as Parameters<typeof pi.setThinkingLevel>[0]);
                }

                if (typeof payload.sessionName === "string" && payload.sessionName.trim().length > 0) {
                  pi.setSessionName(payload.sessionName.trim());
                }

                publish(lastCtx, true);
                writeJsonAtomic(receiptPath, {
                  id: msgId,
                  ok: true,
                  action: "configure",
                  model: currentModelInfo(lastCtx),
                  thinkingLevel: currentThinkingLevel(lastCtx),
                  sessionName: currentSessionName(),
                  turnSeq,
                  handledAt: new Date().toISOString(),
                  pid: process.pid,
                  tag,
                  file: lastFile,
                  sessionId: lastSessionId,
                });
              } catch (error) {
                writeJsonAtomic(receiptPath, {
                  id: msgId,
                  ok: false,
                  action: "configure",
                  error: error instanceof Error ? error.message : String(error),
                  handledAt: new Date().toISOString(),
                  pid: process.pid,
                  tag,
                  file: lastFile,
                  sessionId: lastSessionId,
                });
              }
              continue;
            }

            if (action !== "send") {
              writeJsonAtomic(receiptPath, {
                id: msgId,
                ok: false,
                error: `unsupported_action:${String(action)}`,
                handledAt: new Date().toISOString(),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
              continue;
            }

            if (!payload || !hasValidContent(payload.content)) {
              writeJsonAtomic(receiptPath, {
                id: msgId,
                ok: false,
                error: "invalid_content",
                handledAt: new Date().toISOString(),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
              continue;
            }

            if (payload.onlyIfIdle === true && workingSince !== null) {
              writeJsonAtomic(receiptPath, {
                id: msgId,
                ok: false,
                error: "busy",
                workingSince,
                turnSeq,
                handledAt: new Date().toISOString(),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
              continue;
            }

            const deliverAs = payload.deliverAs === "steer" ? "steer" : "followUp";
            const expandPromptTemplates = payload.expandPromptTemplates ?? true;
            const wasWorking = workingSince !== null;

            try {
              pi.sendUserMessage(payload.content, { deliverAs, expandPromptTemplates });
              writeJsonAtomic(receiptPath, {
                id: msgId,
                ok: true,
                action: "send",
                deliveredAt: new Date().toISOString(),
                wasWorking,
                deliverAs,
                expandPromptTemplates,
                turnSeq,
                model: currentModelInfo(lastCtx),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
            } catch (error) {
              writeJsonAtomic(receiptPath, {
                id: msgId,
                ok: false,
                action: "send",
                error: error instanceof Error ? error.message : String(error),
                handledAt: new Date().toISOString(),
                pid: process.pid,
                tag,
                file: lastFile,
                sessionId: lastSessionId,
              });
            }
          } finally {
            try {
              unlinkSync(procPath);
            } catch {
              // 忽略清理失败
            }
          }
        }
      } while (drainAgain);
    } finally {
      draining = false;
    }
  };

  const triggerDrain = () => {
    void drainInbox();
  };

  const startInbox = () => {
    if (started) return;
    started = true;
    let watchOk = false;
    const resetPollTimer = (ms: number) => {
      if (pollTimer) clearInterval(pollTimer);
      pollTimer = setInterval(triggerDrain, ms);
      pollTimer.unref?.();
    };
    try {
      mkdirSync(receiptsDir, { recursive: true });
      watcher = watch(inboxDir, () => triggerDrain());
      watchOk = true;
      watcher.on("error", () => {
        resetPollTimer(500);
      });
    } catch {
      // 目录监听失败时仍由轮询兜底
    }
    resetPollTimer(watchOk ? 5000 : 500);
    triggerDrain();
  };

  const stopInbox = () => {
    if (watcher) {
      try {
        watcher.close();
      } catch {
        // 忽略关闭异常
      }
      watcher = null;
    }
    if (pollTimer) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
    started = false;
  };

  pi.on("session_start", (_event, ctx) => {
    publish(ctx, true);
    startInbox();
  });
  pi.on("session_info_changed", (_event, ctx) => publish(ctx, true));
  pi.on("model_select", (_event, ctx) => publish(ctx, true));

  const start = (_event: unknown, ctx: ExtensionContext) => {
    if (workingSince === null) {
      workingSince = new Date().toISOString();
    }
    publish(ctx, true);
  };
  const stop = (_event: unknown, ctx: ExtensionContext) => {
    turnSeq += 1;
    workingSince = null;
    lastSettledAt = new Date().toISOString();
    publish(ctx, true);
  };

  pi.on("agent_start", start);
  pi.on("agent_settled", stop);
  pi.on("session_shutdown", (_event, ctx) => {
    stopInbox();
    workingSince = null;
    publish(ctx, false);
  });
  process.once("exit", () => stopInbox());
}
