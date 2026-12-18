import { existsSync, statSync } from "node:fs";
import { basename } from "node:path";
import { namesPath } from "./config.mjs";
import { readJsonSafe, readRange } from "./fs-utils.mjs";
import { cleanText, extractText, truncate } from "./text.mjs";

const META_CACHE_LIMIT = 8192;
let namesCache = { mtimeMs: null, size: null, map: new Map() };

export function readSessionNames() {
  let st = null;
  try {
    st = statSync(namesPath);
  } catch {
    // 文件不存在或暂不可读时按空表处理
  }
  if (st && namesCache.mtimeMs === st.mtimeMs && namesCache.size === st.size) {
    return namesCache.map;
  }
  const raw = readJsonSafe(namesPath);
  const map = new Map();
  if (raw && typeof raw === "object") {
    for (const [k, v] of Object.entries(raw)) {
      if (typeof v !== "string") continue;
      const sep = v.indexOf("|");
      const cleaned = sep > 0 ? v.slice(sep + 1) : v;
      if (cleaned) map.set(k.toLowerCase(), cleaned);
    }
  }
  namesCache = st && raw ? { mtimeMs: st.mtimeMs, size: st.size, map } : { mtimeMs: null, size: null, map };
  return map;
}

// 宿主 session-index.json 缺少 lastModel，且会把与首句重复的 title 清空，和本模块输出语义不等价，
// 因此不复用该索引；这里按 size + mtimeMs 校验自有缓存，只缓存完全同构的 readSessionMeta 结果。
const metaCache = new Map();

function createEmptyMeta() {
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

function metaFromNameFallback(nameTitle) {
  return {
    ...createEmptyMeta(),
    title: nameTitle.replace(/\s*·\s*[0-9A-Za-z-]+$/, "").trim(),
  };
}

function cloneMeta(meta) {
  return {
    ...meta,
    lastModel: meta.lastModel ? { ...meta.lastModel } : null,
  };
}

function computeSessionMeta(sessionFile, title, st) {
  let sessionId = null;
  let cwd = null;
  let firstMessage = "";
  let tailTitle = "";
  let updatedAt = null;
  let lastModel = null;

  try {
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

export function readSessionMeta(sessionFile, namesMap) {
  if (!sessionFile || !existsSync(sessionFile)) return createEmptyMeta();
  const key = sessionFile.toLowerCase();
  const nameTitle = namesMap.get(key) || "";
  let st;
  try {
    st = statSync(sessionFile);
  } catch {
    return metaFromNameFallback(nameTitle);
  }
  const cached = metaCache.get(key);
  if (cached && cached.size === st.size && cached.mtimeMs === st.mtimeMs && cached.nameTitle === nameTitle) {
    return cloneMeta(cached.meta);
  }
  const meta = computeSessionMeta(sessionFile, nameTitle, st);
  if (metaCache.size >= META_CACHE_LIMIT) {
    const oldest = metaCache.keys().next().value;
    if (oldest !== undefined) metaCache.delete(oldest);
  }
  metaCache.set(key, { size: st.size, mtimeMs: st.mtimeMs, nameTitle, meta });
  return cloneMeta(meta);
}
