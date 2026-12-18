import { execFileSync } from "node:child_process";
import { existsSync, statSync } from "node:fs";
import { readRange } from "./fs-utils.mjs";
import { resolveSession } from "./history.mjs";
import { extractText, truncate } from "./text.mjs";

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

export function readGitSummary(cwd) {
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
