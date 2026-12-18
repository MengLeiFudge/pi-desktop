import { mkdirSync, watch } from "node:fs";
import { join } from "node:path";
import { termsDir } from "./config.mjs";
import { isPidAlive, readJsonSafe } from "./fs-utils.mjs";
import { resolveSession } from "./history.mjs";
import { readGitSummary, readSession } from "./transcript.mjs";

export async function waitForTurn(target, { afterSeq, timeoutMs = 1800000, readTurns = 4, signal } = {}) {
  const session = resolveSession(target);
  if (!session.tag || session.tag.startsWith("pid-")) {
    throw new Error(`Session ${session.shortId} does not have a PiDesk window tag for waiting.`);
  }
  const statusFile = join(termsDir, `${session.tag}.wt.json`);
  const initialData = readJsonSafe(statusFile);
  const baselineSeq = Number.isInteger(afterSeq)
    ? afterSeq
    : Number.isInteger(initialData?.turnSeq)
      ? initialData.turnSeq
      : 0;
  let sawWorking = Boolean(initialData?.workingSince);

  const checkDone = () => {
    const data = readJsonSafe(statusFile);
    if (!data) return null;
    if (data.workingSince) sawWorking = true;
    const seq = Number.isInteger(data.turnSeq) ? data.turnSeq : 0;

    if (data.alive === false || (Number.isInteger(data.pid) && !isPidAlive(data.pid))) {
      return { reason: "session_exited", data };
    }
    if (!data.workingSince) {
      if (Number.isInteger(afterSeq)) {
        if (seq > baselineSeq) return { reason: "turn_settled", data };
      } else if (seq > baselineSeq || sawWorking) {
        return { reason: "turn_settled", data };
      }
    }
    return null;
  };

  const immediate = checkDone();
  const completion =
    immediate ||
    (await new Promise((resolveWait, rejectWait) => {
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
        signal?.removeEventListener("abort", onAbort);
      };

      const onAbort = () => {
        if (settled) return;
        settled = true;
        cleanup();
        rejectWait(new Error("wait_aborted"));
      };
      if (signal) {
        if (signal.aborted) {
          onAbort();
          return;
        }
        signal.addEventListener("abort", onAbort, { once: true });
      }

      const evaluate = () => {
        if (settled) return;
        const done = checkDone();
        if (done) {
          settled = true;
          cleanup();
          resolveWait(done);
        }
      };

      try {
        mkdirSync(termsDir, { recursive: true });
        watcher = watch(termsDir, (_ev, filename) => {
          if (!filename || filename.toString().toLowerCase() === `${session.tag}.wt.json`) {
            evaluate();
          }
        });
        watcher.on("error", () => {});
      } catch {
        // fallback to timer
      }

      poll = setInterval(evaluate, 1000);
      timer = setTimeout(() => {
        if (settled) return;
        settled = true;
        cleanup();
        rejectWait(new Error(`Timed out waiting ${timeoutMs}ms for session ${session.shortId} (${session.tag}) to settle.`));
      }, timeoutMs);
      evaluate();
    }));

  // Refresh session view (sessionFile may have been created during this turn)
  const refreshedTarget = completion.data?.sessionId || session.tag;
  const readResult = readSession(refreshedTarget, { turns: readTurns });
  const git = readGitSummary(completion.data?.cwd || session.cwd);

  return {
    reason: completion.reason,
    turnSeq: completion.data?.turnSeq ?? null,
    lastSettledAt: completion.data?.lastSettledAt ?? null,
    model: completion.data?.model ?? readResult.session.model,
    session: readResult.session,
    lastAssistantText: readResult.lastAssistantText,
    messages: readResult.messages,
    git,
  };
}

export function parseWaitSpec(spec) {
  const raw = String(spec || "").trim();
  const at = raw.lastIndexOf("@");
  if (at > 0) {
    const seqStr = raw.slice(at + 1);
    if (/^\d+$/.test(seqStr)) {
      return { target: raw.slice(0, at), afterSeq: Number(seqStr) };
    }
  }
  return { target: raw, afterSeq: undefined };
}

export async function waitForMany(specs, { mode = "all", timeoutMs = 1800000, readTurns = 3 } = {}) {
  if (!Array.isArray(specs) || specs.length === 0) {
    throw new Error("waitForMany requires at least one target spec.");
  }
  if (mode !== "all" && mode !== "any") {
    throw new Error(`Invalid waitForMany mode "${mode}". Expected "all" or "any".`);
  }
  const normalized = specs.map((item) =>
    typeof item === "string"
      ? parseWaitSpec(item)
      : { target: String(item.target || ""), afterSeq: item.afterSeq },
  );

  if (mode === "any") {
    const controller = new AbortController();
    const promises = normalized.map((item, index) =>
      waitForTurn(item.target, { afterSeq: item.afterSeq, timeoutMs, readTurns, signal: controller.signal }).then((result) => ({
        index,
        spec: item,
        ok: true,
        result,
      })),
    );
    // Avoid unhandled rejection warnings when losing waiters are aborted after the first settles.
    for (const p of promises) p.catch(() => {});
    try {
      const first = await Promise.race(promises);
      return { mode: "any", completed: first };
    } finally {
      controller.abort();
    }
  }

  const settled = await Promise.allSettled(
    normalized.map((item) => waitForTurn(item.target, { afterSeq: item.afterSeq, timeoutMs, readTurns })),
  );
  const results = settled.map((entry, index) =>
    entry.status === "fulfilled"
      ? { index, spec: normalized[index], ok: true, result: entry.value }
      : {
          index,
          spec: normalized[index],
          ok: false,
          error: entry.reason instanceof Error ? entry.reason.message : String(entry.reason),
        },
  );
  return {
    mode: "all",
    allOk: results.every((r) => r.ok),
    results,
  };
}
