import { execFileSync } from "node:child_process";
import { existsSync, readFileSync, statSync } from "node:fs";
import { logPath, runtimeDir } from "./config.mjs";

let legacyProcCache = { ts: 0, list: [], ttlMs: 0 };

function queryNodeProcesses(startedAfter = 0) {
  const now = Date.now();
  if ((startedAfter > now || startedAfter <= legacyProcCache.ts) && now - legacyProcCache.ts < legacyProcCache.ttlMs) return legacyProcCache.list;
  try {
    const psScript =
      "Get-CimInstance Win32_Process -Filter \"Name='node.exe'\" | " +
      "Select-Object ProcessId, @{N='CreationTime';E={$_.CreationDate.ToString('o')}}, " +
      "@{N='PiCommand';E={if ($_.CommandLine -match 'pidesk-terminal-status' -and $_.CommandLine -match 'cli\\.js') { $_.CommandLine } else { '' }}} | " +
      "ConvertTo-Json -Compress";
    const out = execFileSync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", psScript], {
      encoding: "utf8",
      windowsHide: true,
      timeout: 6000,
    }).trim();
    const parsed = out ? JSON.parse(out) : [];
    const list = Array.isArray(parsed) ? parsed : [parsed];
    legacyProcCache = { ts: now, list, ttlMs: 5000 };
    return list;
  } catch {
    // 失败也短暂缓存，避免每次调用都重启 PowerShell 却仍拿不到结果。
    legacyProcCache = { ts: Date.now(), list: [], ttlMs: 5000 };
    return [];
  }
}

// 与 TerminalStatus.IsVerifiedPiNodeProcess 保持一致。新启动的 Pi 不能沿用启动前的进程快照。
export function matchesPiProcess(data, mtimeMs) {
  const expected = Number.isSafeInteger(data.procStartMs) ? data.procStartMs : null;
  const proc = queryNodeProcesses(expected ?? 0).find(p => p.ProcessId === data.pid);
  const start = Date.parse(proc?.CreationTime);
  return Number.isFinite(start) && (expected === null ? start <= mtimeMs : Math.abs(start - expected) <= 5000);
}

let logEntriesCache = { mtimeMs: null, size: null, entries: [] };

export function parseLogEntries() {
  let st = null;
  try {
    st = statSync(logPath);
  } catch {
    // 日志不存在或暂不可读时按空表处理
  }
  if (st && logEntriesCache.mtimeMs === st.mtimeMs && logEntriesCache.size === st.size) {
    return logEntriesCache.entries;
  }
  const entries = [];
  if (!existsSync(logPath)) {
    logEntriesCache = { mtimeMs: null, size: null, entries };
    return entries;
  }
  try {
    const lines = readFileSync(logPath, "utf8").split(/\r?\n/);
    for (const line of lines) {
      const req = line.match(/^(\d{2}:\d{2}:\d{2})\s+请求 Windows Terminal tag=([a-f0-9]{32}) cwd=(.+?) session=(.+)$/);
      if (req) {
        entries.push({ kind: "request", time: req[1], tag: req[2], cwd: req[3], session: req[4] });
        continue;
      }
      const bind = line.match(/^(\d{2}:\d{2}:\d{2})\s+标签绑定 tag=([a-f0-9]{32}) session=(.+)$/);
      if (bind) {
        entries.push({ kind: "rebind", time: bind[1], tag: bind[2], session: bind[3] });
      }
    }
  } catch {
    // ignore log read error
  }
  if (st) logEntriesCache = { mtimeMs: st.mtimeMs, size: st.size, entries };
  return entries;
}

// 仅在 state.json / wt.json 未覆盖到存活进程时，按日志与终端记录补出 legacy WT 会话。
export function applyLegacyProcessFallback({ byTag, termRecords, knownPids }) {
  const legacyProcs = queryNodeProcesses().filter((p) => typeof p.PiCommand === "string" && p.PiCommand && !knownPids.has(p.ProcessId));
  if (legacyProcs.length === 0) return;

  const logEntries = parseLogEntries();
  const requestByTag = new Map();
  const rebindByTag = new Map();
  for (const e of logEntries) {
    if (e.kind === "request") requestByTag.set(e.tag, e);
    else if (e.kind === "rebind") rebindByTag.set(e.tag, e);
  }

  const sortedTerms = Array.from(termRecords.values()).sort((a, b) => b.mtimeMs - a.mtimeMs);
  const usedTags = new Set(byTag.keys());
  const unmatchedProcs = [];
  for (const proc of legacyProcs) {
    const m = proc.PiCommand.match(/--session\s+"?([^"]+\.jsonl)"?/i);
    const cliSession = m ? m[1] : null;
    let matchedTag = null;
    if (cliSession) {
      for (const rec of sortedTerms) {
        if (usedTags.has(rec.tag)) continue;
        const req = requestByTag.get(rec.tag);
        const sameFile =
          (rec.file && rec.file.toLowerCase() === cliSession.toLowerCase()) ||
          (req && req.session.toLowerCase() === cliSession.toLowerCase());
        if (sameFile) {
          matchedTag = rec.tag;
          break;
        }
      }
    }
    if (matchedTag) {
      usedTags.add(matchedTag);
      const rec = termRecords.get(matchedTag);
      const req = requestByTag.get(matchedTag);
      byTag.set(matchedTag, {
        tag: matchedTag,
        key: rec?.file || cliSession,
        kind: "Session",
        cwd: req?.cwd || null,
        sessionFile: rec?.file || cliSession,
        sessionId: rec?.sessionId || null,
        startedAt: proc.CreationTime || null,
        starting: false,
        open: true,
        active: false,
        workingSince: rec?.workingSince ?? null,
        turnSeq: Number.isInteger(rec?.turnSeq) ? rec.turnSeq : 0,
        lastSettledAt: rec?.lastSettledAt ?? null,
        model: rec?.model ?? null,
        thinkingLevel: rec?.thinkingLevel ?? null,
        sessionName: rec?.sessionName ?? null,
        pid: proc.ProcessId,
        inbox: null,
        inboxReady: false,
        source: "legacy-process",
      });
    } else {
      unmatchedProcs.push({ proc, cliSession });
    }
  }

  for (const { proc, cliSession } of unmatchedProcs) {
    const created = proc.CreationTime ? new Date(proc.CreationTime) : null;
    let bestTag = null;
    let bestDiff = Infinity;
    if (created && !Number.isNaN(created.getTime())) {
      const procSec = created.getHours() * 3600 + created.getMinutes() * 60 + created.getSeconds();
      for (const [tag, req] of requestByTag.entries()) {
        if (usedTags.has(tag)) continue;
        const [hh, mm, ss] = req.time.split(":").map(Number);
        const reqSec = hh * 3600 + mm * 60 + ss;
        let diff = procSec - reqSec;
        if (diff < -43200) diff += 86400;
        if (diff >= -5 && diff <= 30 && Math.abs(diff) < bestDiff) {
          bestDiff = Math.abs(diff);
          bestTag = tag;
        }
      }
    }
    if (bestTag) {
      usedTags.add(bestTag);
      const rec = termRecords.get(bestTag);
      const req = requestByTag.get(bestTag);
      byTag.set(bestTag, {
        tag: bestTag,
        key: rec?.file || cliSession || (rebindByTag.get(bestTag)?.session ?? null),
        kind: "Session",
        cwd: req?.cwd || null,
        sessionFile: rec?.file || cliSession || (rebindByTag.get(bestTag)?.session ?? null),
        sessionId: rec?.sessionId || null,
        startedAt: proc.CreationTime || null,
        starting: false,
        open: true,
        active: false,
        workingSince: rec?.workingSince ?? null,
        turnSeq: Number.isInteger(rec?.turnSeq) ? rec.turnSeq : 0,
        lastSettledAt: rec?.lastSettledAt ?? null,
        model: rec?.model ?? null,
        thinkingLevel: rec?.thinkingLevel ?? null,
        sessionName: rec?.sessionName ?? null,
        pid: proc.ProcessId,
        inbox: null,
        inboxReady: false,
        source: "legacy-process",
      });
    } else {
      const syntheticTag = `pid-${proc.ProcessId}`;
      byTag.set(syntheticTag, {
        tag: syntheticTag,
        key: cliSession || syntheticTag,
        kind: "Session",
        cwd: null,
        sessionFile: cliSession,
        sessionId: null,
        startedAt: proc.CreationTime || null,
        starting: false,
        open: true,
        active: false,
        workingSince: null,
        turnSeq: 0,
        lastSettledAt: null,
        model: null,
        thinkingLevel: null,
        sessionName: null,
        pid: proc.ProcessId,
        inbox: null,
        inboxReady: false,
        source: "legacy-process",
      });
    }
  }
}
