import { randomUUID } from "node:crypto";
import { execFileSync } from "node:child_process";
import {
  closeSync,
  existsSync,
  mkdirSync,
  openSync,
  readdirSync,
  readFileSync,
  readSync,
  renameSync,
  statSync,
  unlinkSync,
  watch,
  writeFileSync,
} from "node:fs";
import { homedir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const localAppData = process.env.LOCALAPPDATA || join(homedir(), "AppData", "Local");
const userHome = process.env.USERPROFILE || homedir();

const preview = existsSync(join(dirname(fileURLToPath(import.meta.url)), "preview", "broker.mjs"));
const previewHome = preview && process.env.PI_DESK_PREVIEW_HOME;
export const piDeskDir = previewHome || join(localAppData, preview ? "PiDeskPreview" : "PiDesk");
const runtimeDir = previewHome || join(localAppData, "PiDesk");
export const statePath = join(piDeskDir, "state.json");
export const termsDir = join(runtimeDir, "terms");
export const hostCmdDir = join(piDeskDir, "host-cmd");
export const hostReceiptsDir = join(hostCmdDir, "receipts");
export const logPath = join(piDeskDir, "log.txt");
export const namesPath = join(runtimeDir, "session-names.json");

export const agentDir = previewHome ? join(previewHome, "agent") : join(userHome, ".pi", "agent");
export const sessionsRoot = join(agentDir, "sessions");
export const modelsConfigPath = join(agentDir, "models.json");
export const settingsConfigPath = join(agentDir, "settings.json");

const selfDir = dirname(fileURLToPath(import.meta.url));
export const ctlScriptPath = join(selfDir, "pidesk-ctl.mjs");

export function isPidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return Boolean(err && err.code === "EPERM");
  }
}

export function readJsonSafe(filePath) {
  try {
    return JSON.parse(readFileSync(filePath, "utf8"));
  } catch {
    return null;
  }
}

function writeJsonAtomic(targetPath, payload) {
  mkdirSync(dirname(targetPath), { recursive: true });
  const tmpFile = `${targetPath}.${process.pid}.${randomUUID().slice(0, 8)}.tmp`;
  writeFileSync(tmpFile, JSON.stringify(payload));
  renameSync(tmpFile, targetPath);
}

function removeFileQuietly(targetPath) {
  try {
    unlinkSync(targetPath);
  } catch {
    // 已被对端移走或删除时无需处理
  }
}

function readSessionNames() {
  const raw = readJsonSafe(namesPath);
  const map = new Map();
  if (!raw || typeof raw !== "object") return map;
  for (const [k, v] of Object.entries(raw)) {
    if (typeof v !== "string") continue;
    const sep = v.indexOf("|");
    const cleaned = sep > 0 ? v.slice(sep + 1) : v;
    if (cleaned) map.set(k.toLowerCase(), cleaned);
  }
  return map;
}

function readRange(filePath, start, length) {
  if (length <= 0) return "";
  const fd = openSync(filePath, "r");
  try {
    const buf = Buffer.allocUnsafe(length);
    let total = 0;
    while (total < length) {
      const n = readSync(fd, buf, total, length - total, start + total);
      if (n <= 0) break;
      total += n;
    }
    return buf.subarray(0, total).toString("utf8");
  } finally {
    closeSync(fd);
  }
}

function extractText(content) {
  if (typeof content === "string") return content;
  if (Array.isArray(content)) {
    return content
      .filter((p) => p && typeof p === "object" && p.type === "text" && typeof p.text === "string")
      .map((p) => p.text)
      .join("\n");
  }
  return "";
}

function cleanText(raw) {
  return String(raw || "")
    .replace(/<[^>]+>/g, " ")
    .replace(/\s+/g, " ")
    .trim();
}

function truncate(text, max) {
  if (!text) return "";
  return text.length <= max ? text : `${text.slice(0, max)}…`;
}

function readSessionMeta(sessionFile, namesMap) {
  if (!sessionFile || !existsSync(sessionFile)) {
    return {
      sessionId: null,
      shortId: null,
      cwd: null,
      workspace: null,
      title: "",
      firstMessage: "",
      updatedAt: null,
      lastModel: null,
    };
  }
  let sessionId = null;
  let cwd = null;
  let title = namesMap.get(sessionFile.toLowerCase()) || "";
  let firstMessage = "";
  let tailTitle = "";
  let updatedAt = null;
  let lastModel = null;

  try {
    const st = statSync(sessionFile);
    const size = st.size;
    const fallbackMtime = st.mtime ? st.mtime.toISOString() : null;
    let headUpdatedAt = null;
    let headTitle = "";
    let headModel = null;
    const headBytes = Math.min(size, 32 * 1024);
    const headLines = readRange(sessionFile, 0, headBytes).split(/\r?\n/);
    for (const line of headLines) {
      if (!line.trim()) continue;
      try {
        const rec = JSON.parse(line);
        if (rec.type === "session") {
          if (typeof rec.id === "string") sessionId = rec.id;
          if (typeof rec.cwd === "string") cwd = rec.cwd;
        } else if (rec.type === "session_info" && typeof rec.name === "string" && rec.name) {
          headTitle = rec.name;
        } else if (rec.type === "message") {
          if (typeof rec.timestamp === "string" && rec.timestamp) headUpdatedAt = rec.timestamp;
          if (!firstMessage && rec.message?.role === "user") {
            const t = cleanText(extractText(rec.message.content));
            if (t) firstMessage = t;
          }
          if (rec.message?.role === "assistant" && rec.message.model) {
            headModel = {
              provider: rec.message.provider || null,
              id: rec.message.model,
              name: rec.message.model,
            };
          }
        }
      } catch {
        // ignore partial or malformed line
      }
    }

    let tailUpdatedAt = null;
    let tailModel = null;
    if (size > headBytes) {
      const tailLen = Math.min(size, 64 * 1024);
      const tailLines = readRange(sessionFile, size - tailLen, tailLen).split(/\r?\n/).slice(1);
      for (let i = tailLines.length - 1; i >= 0; i--) {
        const line = tailLines[i].trim();
        if (!line) continue;
        try {
          const rec = JSON.parse(line);
          if (!tailTitle && rec.type === "session_info" && typeof rec.name === "string" && rec.name) {
            tailTitle = rec.name;
          }
          if (rec.type === "message") {
            if (!tailUpdatedAt && typeof rec.timestamp === "string" && rec.timestamp) {
              tailUpdatedAt = rec.timestamp;
            }
            if (!tailModel && rec.message?.role === "assistant" && rec.message.model) {
              tailModel = {
                provider: rec.message.provider || null,
                id: rec.message.model,
                name: rec.message.model,
              };
            }
          }
          if (tailTitle && tailModel && tailUpdatedAt) break;
        } catch {
          // ignore
        }
      }
    }
    if (tailTitle) title = tailTitle;
    else if (headTitle) title = headTitle;
    lastModel = tailModel || headModel;
    updatedAt = tailUpdatedAt || headUpdatedAt || fallbackMtime;
  } catch {
    // ignore read error
  }

  const cleanedTitle = title.replace(/\s*·\s*[0-9A-Za-z-]+$/, "").trim();
  const shortId = sessionId && sessionId.length > 8 ? sessionId.slice(-8) : sessionId;
  return {
    sessionId,
    shortId,
    cwd,
    workspace: cwd ? basename(cwd.replace(/[\\/]+$/, "")) || cwd : null,
    title: cleanedTitle,
    firstMessage: truncate(firstMessage, 120),
    updatedAt,
    lastModel,
  };
}

let legacyProcCache = { ts: 0, list: [], ttlMs: 0 };

function queryLegacyPiProcesses() {
  const now = Date.now();
  if (now - legacyProcCache.ts < legacyProcCache.ttlMs) return legacyProcCache.list;
  try {
    const psScript =
      "Get-CimInstance Win32_Process -Filter \"Name='node.exe'\" | " +
      "Where-Object { $_.CommandLine -match 'pidesk-terminal-status' -and $_.CommandLine -match 'cli\\.js' } | " +
      "Select-Object ProcessId, ParentProcessId, @{N='CreationTime';E={$_.CreationDate.ToString('o')}}, CommandLine | " +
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

function parseLogEntries() {
  const entries = [];
  if (!existsSync(logPath)) return entries;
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
  return entries;
}

export function formatDuration(iso) {
  if (!iso) return "";
  const ms = Date.now() - Date.parse(iso);
  if (!Number.isFinite(ms) || ms < 0) return "";
  const sec = Math.floor(ms / 1000);
  if (sec < 60) return `${sec}s`;
  const min = Math.floor(sec / 60);
  if (min < 60) return `${min}m ${sec % 60}s`;
  const hr = Math.floor(min / 60);
  if (hr < 24) return `${hr}h ${min % 60}m`;
  return `${Math.floor(hr / 24)}d ${hr % 24}h`;
}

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

export function collectLiveSessions({ includeLegacy = true } = {}) {
  const namesMap = readSessionNames();
  const byTag = new Map();

  const hostState = readJsonSafe(statePath);
  const hostAlive = Boolean(hostState && hostState.alive !== false && isPidAlive(hostState.pid));
  const hostTags = new Set();
  if (hostAlive && Array.isArray(hostState.terminals)) {
    for (const t of hostState.terminals) {
      if (!t || typeof t.tag !== "string") continue;
      hostTags.add(t.tag.toLowerCase());
      byTag.set(t.tag, {
        tag: t.tag,
        key: t.key || null,
        kind: t.kind || "Session",
        cwd: t.cwd || null,
        sessionFile: t.sessionFile || null,
        sessionId: null,
        startedAt: t.startedAt || null,
        starting: Boolean(t.starting),
        open: Boolean(t.open),
        active: Boolean(t.active),
        createdByMcp: Boolean(t.createdByMcp),
        workingSince: t.workingSince || null,
        turnSeq: 0,
        lastSettledAt: null,
        model: null,
        thinkingLevel: null,
        sessionName: null,
        pid: null,
        inbox: null,
        inboxReady: false,
        source: "state.json",
      });
    }
  }

  const termRecords = new Map();
  if (existsSync(termsDir)) {
    for (const name of readdirSync(termsDir)) {
      const m = name.match(/^([a-f0-9]{32})\.wt\.json$/i);
      if (!m) continue;
      const tag = m[1].toLowerCase();
      const fullPath = join(termsDir, name);
      const data = readJsonSafe(fullPath);
      if (!data) continue;
      let mtimeMs = 0;
      try {
        mtimeMs = statSync(fullPath).mtimeMs;
      } catch {
        // ignore
      }
      termRecords.set(tag, { tag, ...data, mtimeMs });

      const hasPid = Number.isInteger(data.pid);
      if (hasPid && data.alive !== false && isPidAlive(data.pid)) {
        const existing = byTag.get(tag) || {
          tag,
          key: data.file || null,
          kind: "Session",
          cwd: data.cwd || null,
          sessionFile: data.file || null,
          sessionId: data.sessionId || null,
          startedAt: null,
          starting: false,
          open: true,
          active: false,
          workingSince: null,
          turnSeq: 0,
          lastSettledAt: null,
          model: null,
          thinkingLevel: null,
          sessionName: null,
          source: "wt.json",
        };
        existing.pid = data.pid;
        existing.cwd = data.cwd || existing.cwd;
        existing.sessionFile = data.file || existing.sessionFile;
        existing.sessionId = data.sessionId || existing.sessionId;
        existing.workingSince = data.workingSince ?? null;
        existing.turnSeq = Number.isInteger(data.turnSeq) ? data.turnSeq : 0;
        existing.lastSettledAt = data.lastSettledAt ?? null;
        existing.model = data.model ?? null;
        existing.thinkingLevel = data.thinkingLevel ?? null;
        existing.sessionName = data.sessionName ?? null;
        existing.inbox = typeof data.inbox === "string" ? data.inbox : join(runtimeDir, "inbox", tag);
        existing.inboxReady = true;
        existing.open = true;
        existing.starting = false;
        byTag.set(tag, existing);
      } else if (byTag.has(tag)) {
        const existing = byTag.get(tag);
        if (data.file && !existing.sessionFile) existing.sessionFile = data.file;
        if (data.sessionId && !existing.sessionId) existing.sessionId = data.sessionId;
        if ("workingSince" in data) existing.workingSince = data.workingSince ?? null;
        if (Number.isInteger(data.turnSeq)) existing.turnSeq = data.turnSeq;
        if (data.model) existing.model = data.model;
        if (data.thinkingLevel) existing.thinkingLevel = data.thinkingLevel;
      }
    }
  }

  const knownPids = new Set(Array.from(byTag.values()).map((s) => s.pid).filter(Boolean));
  const legacyProcs = includeLegacy ? queryLegacyPiProcesses().filter((p) => !knownPids.has(p.ProcessId)) : [];
  if (legacyProcs.length > 0) {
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
      const m = String(proc.CommandLine || "").match(/--session\s+"?([^"]+\.jsonl)"?/i);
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

  const fileCounts = new Map();
  for (const s of byTag.values()) {
    if (s.kind !== "Session" || !s.sessionFile) continue;
    const key = s.sessionFile.toLowerCase();
    fileCounts.set(key, (fileCounts.get(key) || 0) + 1);
  }

  const sessions = [];
  for (const s of byTag.values()) {
    if (s.kind !== "Session") continue;
    const meta = readSessionMeta(s.sessionFile, namesMap);
    const cwd = s.cwd || meta.cwd;
    const workspace = meta.workspace || (cwd ? basename(cwd.replace(/[\\/]+$/, "")) || cwd : "(new)");
    const state = s.starting ? "starting" : s.workingSince ? "working" : "idle";
    const sessionId = s.sessionId || meta.sessionId;
    const shortId = sessionId && sessionId.length > 8 ? sessionId.slice(-8) : (meta.shortId || "PI");
    const trackedByHost = hostAlive ? hostTags.has(String(s.tag || "").toLowerCase()) : null;
    const orphaned = hostAlive ? !trackedByHost : false;
    const duplicateLiveCount = s.sessionFile ? (fileCounts.get(s.sessionFile.toLowerCase()) || 1) : 1;
    sessions.push({
      tag: s.tag,
      key: s.key,
      pid: s.pid,
      state,
      workingSince: s.workingSince,
      workingFor: s.workingSince ? formatDuration(s.workingSince) : "",
      turnSeq: s.turnSeq ?? 0,
      lastSettledAt: s.lastSettledAt ?? null,
      model: s.model ?? meta.lastModel ?? null,
      thinkingLevel: s.thinkingLevel ?? null,
      active: s.active,
      createdByMcp: Boolean(s.createdByMcp),
      trackedByHost,
      orphaned,
      ...(duplicateLiveCount > 1 ? { duplicateLiveCount } : {}),
      inboxReady: s.inboxReady,
      inbox: s.inbox,
      sessionId,
      shortId,
      workspace,
      cwd,
      sessionFile: s.sessionFile,
      title: s.sessionName || meta.title,
      firstMessage: meta.firstMessage,
      updatedAt: meta.updatedAt || s.startedAt || null,
      startedAt: s.startedAt,
      source: s.source,
    });
  }

  sessions.sort((a, b) => {
    const rank = (x) => (x.state === "working" ? 0 : x.state === "idle" ? 1 : 2);
    const dr = rank(a) - rank(b);
    if (dr !== 0) return dr;
    return String(a.workspace).localeCompare(String(b.workspace));
  });

  return sessions;
}

export function scanDiskSessions() {
  const namesMap = readSessionNames();
  const list = [];
  if (!existsSync(sessionsRoot)) return list;

  for (const dirEntry of readdirSync(sessionsRoot, { withFileTypes: true })) {
    if (!dirEntry.isDirectory()) continue;
    const dirPath = join(sessionsRoot, dirEntry.name);
    let files;
    try {
      files = readdirSync(dirPath, { withFileTypes: true })
        .filter((f) => f.isFile() && f.name.endsWith(".jsonl"))
        .map((f) => join(dirPath, f.name));
    } catch {
      continue;
    }

    for (const file of files) {
      const meta = readSessionMeta(file, namesMap);
      if (!meta.cwd) continue;
      list.push({
        tag: null,
        key: file,
        pid: null,
        state: "closed",
        workingSince: null,
        workingFor: "",
        turnSeq: 0,
        lastSettledAt: null,
        model: meta.lastModel,
        thinkingLevel: null,
        active: false,
        inboxReady: false,
        inbox: null,
        sessionId: meta.sessionId || basename(file, ".jsonl"),
        shortId: meta.shortId || "PI",
        workspace: meta.workspace || basename(meta.cwd),
        cwd: meta.cwd,
        sessionFile: file,
        title: meta.title,
        firstMessage: meta.firstMessage,
        updatedAt: meta.updatedAt,
        startedAt: null,
        source: "disk",
      });
    }
  }

  list.sort((a, b) => (Date.parse(b.updatedAt || "") || 0) - (Date.parse(a.updatedAt || "") || 0));
  return list;
}

function matchesQuery(session, query) {
  if (!query) return true;
  const q = query.toLowerCase();
  return [
    session.tag,
    session.shortId,
    session.sessionId,
    session.workspace,
    session.cwd,
    session.sessionFile,
    session.title,
    session.firstMessage,
  ].some((v) => typeof v === "string" && v.toLowerCase().includes(q));
}

export function listSessions({ query = "", workspace = "", includeClosed = false, limit = 50 } = {}) {
  const live = collectLiveSessions();
  const liveFiles = new Set(live.map((s) => (s.sessionFile || "").toLowerCase()).filter(Boolean));
  const liveIds = new Set(live.map((s) => (s.sessionId || "").toLowerCase()).filter(Boolean));

  let combined = [...live];
  if (includeClosed) {
    for (const disk of scanDiskSessions()) {
      const f = (disk.sessionFile || "").toLowerCase();
      const id = (disk.sessionId || "").toLowerCase();
      if ((f && liveFiles.has(f)) || (id && liveIds.has(id))) continue;
      combined.push(disk);
    }
  }

  if (workspace) {
    const wsLower = resolve(workspace).toLowerCase();
    const wsName = workspace.toLowerCase();
    combined = combined.filter((s) => {
      const sCwd = (s.cwd || "").toLowerCase();
      const sWs = (s.workspace || "").toLowerCase();
      return sCwd === wsLower || sWs === wsName || sCwd.includes(wsName);
    });
  }

  if (query) {
    combined = combined.filter((s) => matchesQuery(s, query));
  }

  if (Number.isInteger(limit) && limit > 0) {
    combined = combined.slice(0, limit);
  }
  return combined;
}

export function listWorkspaces() {
  const live = collectLiveSessions();
  const disk = scanDiskSessions();
  const map = new Map();

  const ensure = (cwd) => {
    const norm = resolve(cwd);
    const key = norm.toLowerCase();
    let entry = map.get(key);
    if (!entry) {
      entry = {
        cwd: norm,
        name: basename(norm.replace(/[\\/]+$/, "")) || norm,
        totalSessions: 0,
        openCount: 0,
        workingCount: 0,
        lastUpdatedAt: null,
        _files: new Set(),
      };
      map.set(key, entry);
    }
    return entry;
  };

  for (const s of disk) {
    if (!s.cwd) continue;
    const entry = ensure(s.cwd);
    const fileKey = (s.sessionFile || s.sessionId || "").toLowerCase();
    if (fileKey) entry._files.add(fileKey);
    if (s.updatedAt && (!entry.lastUpdatedAt || Date.parse(s.updatedAt) > Date.parse(entry.lastUpdatedAt))) {
      entry.lastUpdatedAt = s.updatedAt;
    }
  }

  for (const s of live) {
    if (!s.cwd) continue;
    const entry = ensure(s.cwd);
    const fileKey = (s.sessionFile || s.tag || "").toLowerCase();
    if (fileKey) entry._files.add(fileKey);
    entry.openCount += 1;
    if (s.state === "working") entry.workingCount += 1;
    if (s.updatedAt && (!entry.lastUpdatedAt || Date.parse(s.updatedAt) > Date.parse(entry.lastUpdatedAt))) {
      entry.lastUpdatedAt = s.updatedAt;
    }
  }

  return Array.from(map.values())
    .map(({ _files, ...rest }) => ({
      ...rest,
      totalSessions: _files.size,
    }))
    .sort((a, b) => {
      if (b.openCount !== a.openCount) return b.openCount - a.openCount;
      return (Date.parse(b.lastUpdatedAt || "") || 0) - (Date.parse(a.lastUpdatedAt || "") || 0);
    });
}

// 精确字段（tag / sessionId / shortId / 文件路径 / sessionId 后缀）全部验证完才考虑 tag 前缀，
// 避免某个 tag 恰好以查询串开头时抢走本应命中的精确 id 或文件路径。
function matchTargetInList(sessions, ql) {
  const matches = [
    s => s.tag?.toLowerCase() === ql,
    s => s.sessionId?.toLowerCase() === ql,
    s => s.shortId?.toLowerCase() === ql,
    s => s.sessionFile?.toLowerCase() === ql,
    s => ql.length >= 6 && s.sessionId?.toLowerCase().endsWith(ql),
    s => s.tag?.toLowerCase().startsWith(ql),
  ];
  for (const predicate of matches) {
    const hits = sessions.filter(predicate);
    if (hits.length > 1) throw new Error(`Target "${ql}" matched ${hits.length} sessions. Use a full terminal tag.`);
    if (hits.length === 1) return hits[0];
  }
  return null;
}

export function resolveSession(target, { includeClosed = false } = {}) {
  if (!target || typeof target !== "string" || !target.trim()) {
    throw new Error("Target session identifier is required.");
  }
  const q = target.trim();
  const ql = q.toLowerCase();

  // 快速路径：先在不启动 PowerShell CIM 且不全盘扫历史会话的前提下按活终端精确匹配（< 10 ms）。
  const fastLive = collectLiveSessions({ includeLegacy: false });
  const exactTag = fastLive.find(s => s.tag?.toLowerCase() === ql);
  if (exactTag) return exactTag;
  if (ql.endsWith(".jsonl")) {
    const hit = matchTargetInList(fastLive, ql);
    if (hit) return hit;
  }

  // 若传入存在的绝对 .jsonl 路径且允许已关闭会话，直接读单个文件元数据，不扫全盘 2000+ 会话。
  if (includeClosed && ql.endsWith(".jsonl") && existsSync(q)) {
    const namesMap = readSessionNames();
    const meta = readSessionMeta(q, namesMap);
    if (meta.cwd) {
      return {
        tag: null,
        key: q,
        pid: null,
        state: "closed",
        workingSince: null,
        workingFor: "",
        turnSeq: 0,
        lastSettledAt: null,
        model: meta.lastModel,
        thinkingLevel: null,
        active: false,
        inboxReady: false,
        inbox: null,
        sessionId: meta.sessionId || basename(q, ".jsonl"),
        shortId: meta.shortId || "PI",
        workspace: meta.workspace || basename(meta.cwd),
        cwd: meta.cwd,
        sessionFile: q,
        title: meta.title,
        firstMessage: meta.firstMessage,
        updatedAt: meta.updatedAt,
        startedAt: null,
        source: "disk",
      };
    }
  }

  const sessions = listSessions({ includeClosed, limit: 0 });
  const exactHit = matchTargetInList(sessions, ql);
  if (exactHit) return exactHit;

  const wsOrTitle = sessions.filter(
    (s) =>
      (s.workspace || "").toLowerCase().includes(ql) ||
      (s.title || "").toLowerCase().includes(ql) ||
      (s.firstMessage || "").toLowerCase().includes(ql),
  );
  if (wsOrTitle.length === 1) return wsOrTitle[0];

  const candidates = wsOrTitle;

  if (candidates.length === 0) {
    throw new Error(
      `No ${includeClosed ? "" : "live "}Pi session matches "${target}". Run list_sessions (or pidesk-ctl status${includeClosed ? " --all" : ""}) to inspect sessions.`,
    );
  }
  const summary = candidates
    .slice(0, 10)
    .map((c) => `  - ${c.shortId} [${c.workspace}] state=${c.state} tag=${c.tag ? c.tag.slice(0, 8) : "-"} ${c.title || c.firstMessage || ""}`)
    .join("\n");
  throw new Error(`Target "${target}" matched ${candidates.length} sessions:\n${summary}`);
}

export async function sendHostCommand(payload, timeoutMs = 10000) {
  const host = getHostStatus();
  if (!host.alive) {
    throw new Error(`PiDesk host is not running. Launch ${join(selfDir, preview ? "PiDesk.Preview.exe" : "PiDesk.exe")} first.`);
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

function summarizeMessageContent(content, includeToolCalls, maxChars) {
  if (typeof content === "string") {
    return { text: truncate(content, maxChars), toolCalls: [] };
  }
  if (!Array.isArray(content)) return { text: "", toolCalls: [] };

  const textParts = [];
  const toolCalls = [];
  for (const part of content) {
    if (!part || typeof part !== "object") continue;
    if (part.type === "text" && typeof part.text === "string") {
      textParts.push(part.text);
    } else if (includeToolCalls && part.type === "toolCall") {
      const argKeys = part.arguments && typeof part.arguments === "object" ? Object.keys(part.arguments) : [];
      toolCalls.push({
        name: part.name || "tool",
        args: argKeys.length > 0 ? argKeys.join(",") : undefined,
      });
    }
  }
  return {
    text: truncate(textParts.join("\n").trim(), maxChars),
    toolCalls,
  };
}

export function readSession(target, { turns = 6, maxChars = 4000, includeToolCalls = true, tailMessages = 12 } = {}) {
  const session = resolveSession(target, { includeClosed: true });
  if (!session.sessionFile || !existsSync(session.sessionFile)) {
    return {
      session: {
        tag: session.tag,
        sessionId: session.sessionId,
        shortId: session.shortId,
        workspace: session.workspace,
        cwd: session.cwd,
        state: session.state,
        model: session.model,
        turnSeq: session.turnSeq,
      },
      messages: [],
      lastAssistantText: "",
      note: "session_not_persisted_yet",
    };
  }

  const size = statSync(session.sessionFile).size;
  const maxTail = Math.min(size, 2 * 1024 * 1024);
  const start = Math.max(0, size - maxTail);
  const raw = readRange(session.sessionFile, start, size - start);
  const lines = raw.split(/\r?\n/);
  const effectiveLines = start > 0 ? lines.slice(1) : lines;

  const entries = [];
  for (const line of effectiveLines) {
    const trimmed = line.trim();
    if (!trimmed) continue;
    let rec;
    try {
      rec = JSON.parse(trimmed);
    } catch {
      continue;
    }
    if (rec.type === "message" && rec.message) {
      const role = rec.message.role;
      if (role === "user") {
        const text = truncate(extractText(rec.message.content).trim(), maxChars);
        if (text) {
          entries.push({ role: "user", timestamp: rec.timestamp || null, text });
        }
      } else if (role === "assistant") {
        const { text, toolCalls } = summarizeMessageContent(rec.message.content, includeToolCalls, maxChars);
        entries.push({
          role: "assistant",
          timestamp: rec.timestamp || null,
          model: rec.message.model || null,
          provider: rec.message.provider || null,
          stopReason: rec.message.stopReason || null,
          text,
          ...(toolCalls.length > 0 ? { toolCalls } : {}),
        });
      } else if (role === "toolResult" && includeToolCalls && rec.message.isError) {
        entries.push({
          role: "toolError",
          timestamp: rec.timestamp || null,
          toolName: rec.message.toolName || null,
          text: truncate(extractText(rec.message.content).trim(), 600),
        });
      }
    } else if (rec.type === "custom_message" && rec.customType === "collab.message") {
      entries.push({
        role: "collab",
        timestamp: rec.timestamp || null,
        text: truncate(String(rec.content || ""), 1000),
      });
    }
  }

  // Slice by user turns (each turn begins at a "user" message)
  let sliced = entries;
  if (Number.isInteger(turns) && turns > 0) {
    let userCount = 0;
    let cutIndex = 0;
    for (let i = entries.length - 1; i >= 0; i--) {
      if (entries[i].role === "user") {
        userCount += 1;
        if (userCount >= turns) {
          cutIndex = i;
          break;
        }
      }
    }
    sliced = entries.slice(cutIndex);
  }

  let lastAssistantText = "";
  let lastAssistantModel = null;
  for (let i = sliced.length - 1; i >= 0; i--) {
    if (sliced[i].role === "assistant" && sliced[i].text) {
      lastAssistantText = sliced[i].text;
      lastAssistantModel = sliced[i].model;
      break;
    }
  }

  let omittedMessages = 0;
  if (Number.isInteger(tailMessages) && tailMessages > 0 && sliced.length > tailMessages) {
    omittedMessages = sliced.length - tailMessages;
    sliced = sliced.slice(-tailMessages);
  }

  const compactMessages = sliced.map((entry) => {
    if (entry.role === "assistant") {
      const item = { role: "assistant", timestamp: entry.timestamp };
      if (entry.text) item.text = entry.text;
      if (entry.toolCalls?.length) item.tools = entry.toolCalls.map((tc) => tc.name);
      return item;
    }
    if (entry.role === "toolError") {
      return {
        role: "toolError",
        timestamp: entry.timestamp,
        toolName: entry.toolName,
        text: truncate(entry.text || "", 300),
      };
    }
    return entry;
  });

  return {
    session: {
      tag: session.tag,
      sessionId: session.sessionId,
      shortId: session.shortId,
      workspace: session.workspace,
      cwd: session.cwd,
      sessionFile: session.sessionFile,
      state: session.state,
      model: session.model || (lastAssistantModel ? { id: lastAssistantModel } : null),
      turnSeq: session.turnSeq,
    },
    lastAssistantText,
    ...(omittedMessages > 0 ? { omittedMessages } : {}),
    messages: compactMessages,
  };
}

function readGitSummary(cwd) {
  if (!cwd || !existsSync(cwd)) return null;
  try {
    const inside = execFileSync("git", ["-C", cwd, "rev-parse", "--is-inside-work-tree"], {
      encoding: "utf8",
      windowsHide: true,
      timeout: 3000,
    }).trim();
    if (inside !== "true") return null;
    const status = execFileSync("git", ["-C", cwd, "status", "--short"], {
      encoding: "utf8",
      windowsHide: true,
      timeout: 3000,
    }).trim();
    const head = execFileSync("git", ["-C", cwd, "log", "-1", "--oneline"], {
      encoding: "utf8",
      windowsHide: true,
      timeout: 3000,
    }).trim();
    return { head, dirtyCount: status ? status.split(/\r?\n/).length : 0, status: truncate(status, 2000) };
  } catch {
    return null;
  }
}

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
