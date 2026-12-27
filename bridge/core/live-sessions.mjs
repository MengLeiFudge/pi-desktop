import { existsSync, readdirSync, statSync } from "node:fs";
import { basename, join } from "node:path";
import { runtimeDir, statePath, termsDir } from "./config.mjs";
import { formatDuration, isPidAlive, readJsonSafe } from "./fs-utils.mjs";
import { applyLegacyProcessFallback, matchesPiProcess } from "./legacy-wt.mjs";
import { readSessionMeta, readSessionNames } from "./session-meta.mjs";

const wtRecordCache = new Map();

function readWtRecord(fullPath) {
  let st = null;
  try {
    st = statSync(fullPath);
  } catch {
    // 文件可能在枚举后被移除，回退为直接读取
  }
  if (st) {
    const cached = wtRecordCache.get(fullPath);
    if (cached && cached.mtimeMs === st.mtimeMs && cached.size === st.size) {
      return { data: cached.data, mtimeMs: st.mtimeMs };
    }
    const data = readJsonSafe(fullPath);
    if (!data) {
      wtRecordCache.delete(fullPath);
      return null;
    }
    wtRecordCache.set(fullPath, { mtimeMs: st.mtimeMs, size: st.size, data });
    return { data, mtimeMs: st.mtimeMs };
  }
  const data = readJsonSafe(fullPath);
  if (!data) return null;
  return { data, mtimeMs: 0 };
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
    const files = new Set(readdirSync(termsDir));
    for (const file of wtRecordCache.keys()) {
      if (!files.has(basename(file))) wtRecordCache.delete(file);
    }
    for (const name of files) {
      const m = name.match(/^([a-f0-9]{32})\.wt\.json$/i);
      if (!m) continue;
      const tag = m[1].toLowerCase();
      const fullPath = join(termsDir, name);
      const record = readWtRecord(fullPath);
      if (!record) continue;
      const { data, mtimeMs } = record;
      if (includeLegacy) termRecords.set(tag, { tag, ...data, mtimeMs });

      const hasPid = Number.isInteger(data.pid);
      if (hasPid && data.alive !== false && isPidAlive(data.pid) && matchesPiProcess(data, mtimeMs)) {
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

  if (includeLegacy) {
    const knownPids = new Set(Array.from(byTag.values()).map((s) => s.pid).filter(Boolean));
    applyLegacyProcessFallback({ byTag, termRecords, knownPids });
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
