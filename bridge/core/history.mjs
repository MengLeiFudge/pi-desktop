import { existsSync, readdirSync } from "node:fs";
import { basename, join, resolve } from "node:path";
import { sessionsRoot } from "./config.mjs";
import { collectLiveSessions } from "./live-sessions.mjs";
import { readSessionMeta, readSessionNames } from "./session-meta.mjs";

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
