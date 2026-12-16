import { createInterface } from "node:readline";
import {
  abortSession,
  archiveSession,
  closeSession,
  configureSession,
  focusSession,
  getHostStatus,
  listModels,
  listSessions,
  listWorkspaces,
  openSession,
  readSession,
  sendMessage,
} from "./pidesk-core.mjs";

const SERVER_INFO = {
  name: "pidesk",
  version: "1.0.0",
};

const SERVER_INSTRUCTIONS = `PiDesk MCP orchestration rules:
1. Proactive Parallel vs. Serial Multi-Session Dispatch (EFFICIENCY FIRST):
   - NEVER restrict one conversation to a single Pi session. Decide session topology upfront by dependency structure and wall-clock efficiency, without waiting for the user to explicitly ask for multiple sessions.
   - PARALLEL (proactively open 2-N Pi sessions): Whenever work splits into independent workstreams — e.g. multiple workspaces/repos, disjoint modules or file sets, independent bug fixes, parallel research/audit alongside implementation, or independent verification tracks — call open_session(..., activate=false, sessionName="<workstream>") multiple times, dispatch all of them concurrently via send_message, and watch them asynchronously (one background wait per session for immediate per-stream wakeup, or pidesk-ctl wait-many for a batch). When multiple sessions edit the SAME git repo, assign explicit non-overlapping file/module scopes (or separate git worktrees) to prevent edit conflicts. Keep active concurrency practical (typically 2-4 sessions unless more clearly speeds delivery; avoid overlapping heavy full builds/benchmarks on the same repo/CPU).
   - SERIAL (reuse 1 Pi session): When steps have strict sequential dependencies, modify the same files/interfaces together, or are small enough that splitting adds coordination overhead instead of speed.
2. Dynamic Watchdog for Long-Running Tasks (MANDATORY, HARD CAP <= 10 min / 600s): Whenever you dispatch task(s) to Pi session(s) via send_message and wait in the background, you MUST ALSO schedule a check-in timer (auto-cancelled if the wait task completes earlier). Choose the interval dynamically by task phase and expected speed (e.g. 60-180s during fast screening, risky changes, or right after steering; up to at most 600s for steady long runs — NEVER exceed 10 min / 600s). When running multiple Pi sessions in parallel, use ONE shared watchdog timer that checks all still-running sessions concisely in a single wakeup.
3. Purpose of Watchdog Check-Ins (Fastest, Best Execution — NOT Just Error Watching): On each check-in, call read_session(target, turns=1, tailMessages=6, maxChars=800, includeToolCalls=true) and actively judge: (a) is the output/direction right? (b) is there a faster or better approach than what the session is currently doing? (c) are intermediate numbers, iteration counts, and wall time justifying the work? NEVER treat "no errors" as healthy.
4. Immediate Live Steering & Course Correction: The moment you spot a wrong direction, a clearly faster/better approach, wasted compute (e.g. heavy multi-seed runs on candidates already slower on 1-2 seeds), or repeated technical failures (>=2 retries), IMMEDIATELY call send_message(target, message, mode="steer") to inject a concrete course correction into the active turn (or abort_session if the current approach must be scrapped). Never wait for a suboptimal run to finish before intervening.
5. Strict Non-Interference Boundaries (HARD RULES):
   - NEVER switch any Pi session's model without explicit user instruction.
   - NEVER call abort_session or intervene when Pi hits 503, 429, rate limits, or other API/server errors; leave retry/backoff entirely to Pi's built-in backoff plugin.
   - NEVER close, abort, or archive user-created sessions (createdByMcp=false) or sessions opened by other conversations. You may ONLY close/archive sessions that THIS conversation itself created via open_session(cwd=...) (PiDesk host also hard-blocks closing/archiving user-created sessions).
   - Scope boundary: ONLY govern task direction, architecture, cost/compute efficiency, and code quality — NEVER interfere with server/API/account availability issues.
6. Dynamic Interval Adjustment (ALWAYS <= 600s):
   - Confirmed making real progress on track (or waiting on API backoff): relax interval dynamically as appropriate, capped strictly at <= 10 min (600s).
   - Slow/wasted runs, technical/direction problems detected, or just steered: tighten interval to 1-3 min (60-180s) until verified resolved.
7. Mandatory Session Reuse & Lifecycle Cleanup (OWN SESSIONS ONLY — NO IDLE / -v2/-v3/-v4 CLUTTER):
   - REUSE FIRST: For follow-up iterations, fixes, or next steps of the SAME workstream/topic, ALWAYS reuse the existing live Pi session via send_message (preserves context and avoids 10s+ WT/extension cold start). Do NOT spawn duplicate -v2/-v3/-v4 sessions for the same workstream unless the old context is genuinely polluted or a separate parallel workstream is required.
   - RETIRE ONLY YOUR OWN SUPERSEDED & FINISHED WORKERS IMMEDIATELY: Whenever a one-off parallel worker that YOU created finishes and will not be reused, or an older attempt that YOU created is superseded by a newer session, IMMEDIATELY call close_session(target, archive=true) (or archive_session(target, archived=true) for your already-closed sessions) so idle WT terminals are closed and the sidebar stays clean (.jsonl history is preserved in Archived). NEVER close or archive user-created sessions or sessions belonging to other conversations.
   - END-OF-TASK HYGIENE: Before concluding a multi-session orchestration run, audit ONLY the sessions THIS conversation created (recorded in pi-binding.md) and close+archive every finished temporary/superseded one; leave all user-created sessions untouched.`;

const TOOLS = [
  {
    name: "list_workspaces",
    description:
      "List all PiDesk workspaces (project directories) along with open terminal count, running count, and total persisted Pi sessions.",
    inputSchema: {
      type: "object",
      properties: {},
      additionalProperties: false,
    },
  },
  {
    name: "list_sessions",
    description:
      "List PiDesk live and/or historical Pi sessions with state (working/idle/starting/closed), model, thinkingLevel, turnSeq, sessionId, and tag.",
    inputSchema: {
      type: "object",
      properties: {
        query: {
          type: "string",
          description: "Optional case-insensitive filter across sessionId, shortId, tag, workspace, cwd, title, or firstMessage.",
        },
        workspace: {
          type: "string",
          description: "Optional workspace path or folder name filter.",
        },
        includeClosed: {
          type: "boolean",
          description: "Include persisted closed sessions from ~/.pi/agent/sessions (default false).",
        },
        limit: {
          type: "integer",
          description: "Maximum sessions to return (default 50).",
          minimum: 1,
          maximum: 500,
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "list_models",
    description:
      "List available Pi models (queries live CPA-discovered ModelRegistry if a PiDesk session is open, otherwise reads ~/.pi/agent/models.json).",
    inputSchema: {
      type: "object",
      properties: {
        target: {
          type: "string",
          description: "Optional target session (sessionId, tag, shortId, or unique workspace/title) to inspect live models from.",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "open_session",
    description:
      "Open a new Pi session (automatically adding its workspace in PiDesk if new) or reopen an existing persisted Pi session inside PiDesk. Waits until the session inbox is ready. Call multiple times (with activate=false and distinct sessionName labels) to fan out independent workstreams in parallel across the same or different workspaces.",
    inputSchema: {
      type: "object",
      properties: {
        cwd: {
          type: "string",
          description: "Working directory (required when creating a new session; optional when reopening by sessionId/sessionFile).",
        },
        sessionId: {
          type: "string",
          description: "Existing Pi sessionId (or unique >=8-char suffix) to reopen.",
        },
        sessionFile: {
          type: "string",
          description: "Existing Pi session .jsonl file path to reopen.",
        },
        activate: {
          type: "boolean",
          description: "Focus this terminal tab in PiDesk (default false so background work does not steal desktop focus).",
        },
        sessionName: {
          type: "string",
          description: "Optional display name to label this session/workstream immediately after opening.",
        },
        thinkingLevel: {
          type: "string",
          enum: ["off", "minimal", "low", "medium", "high", "xhigh", "max"],
          description: "Optional thinking level to set immediately after opening (never switches model).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "configure_session",
    description:
      "Switch model, thinkingLevel, or display sessionName on a live PiDesk Pi session without restarting it.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
        model: {
          type: "string",
          description: "Model spec, e.g. 'custom/deepseek-flash' or 'gpt-6.2-sol'.",
        },
        thinkingLevel: {
          type: "string",
          enum: ["off", "minimal", "low", "medium", "high", "xhigh", "max"],
          description: "Optional thinking level to set.",
        },
        sessionName: {
          type: "string",
          description: "Optional display name for the Pi session.",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "send_message",
    description:
      "Send a task or follow-up prompt into a live PiDesk Pi session non-blockingly. Can be called concurrently across multiple Pi sessions to execute independent workstreams in parallel. Returns baseTurnSeq and the exact background waitCommand to watch for agent_settled. For long-running tasks, pair background waits with a shared dynamic watchdog timer (interval chosen by phase, hard-capped at <= 10 min / 600s) and use mode='steer' immediately to stop wasted compute, drift, or repeated technical errors.",
    inputSchema: {
      type: "object",
      required: ["target", "message"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
        message: {
          type: "string",
          description: "Prompt text to deliver into the Pi terminal session.",
        },
        mode: {
          type: "string",
          enum: ["followUp", "steer", "idle"],
          description: "Delivery mode: followUp (default, queued after current turn), steer (inject immediately), or idle (fail if busy).",
        },
        expandPromptTemplates: {
          type: "boolean",
          description: "Whether Pi expands prompt templates/slash commands (default true).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "read_session",
    description:
      "Read recent turns and the latest assistant response from a Pi session JSONL file (works whether live or closed). Returns compact tail messages by default to save tokens. For watchdog check-ins, pass turns=1, tailMessages=6, maxChars=800.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target session (sessionId, tag, shortId, sessionFile, or unique workspace/title).",
        },
        turns: {
          type: "integer",
          description: "Number of recent user turns to include (default 3).",
          minimum: 1,
          maximum: 50,
        },
        tailMessages: {
          type: "integer",
          description: "Maximum trailing messages to return after slicing turns (default 10; use 6 for low-token watchdog check-ins).",
          minimum: 1,
          maximum: 200,
        },
        maxChars: {
          type: "integer",
          description: "Maximum characters per message block (default 1500; use 800 for watchdog check-ins).",
          minimum: 200,
          maximum: 32000,
        },
        includeToolCalls: {
          type: "boolean",
          description: "Include compact tool call names and truncated tool errors (default true).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "abort_session",
    description: "Abort the currently running agent turn inside a live PiDesk Pi session.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "focus_session",
    description: "Switch the visible right-hand Windows Terminal tab in PiDesk to the target live session.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "close_session",
    description:
      "Close a live MCP-created Pi terminal tab in PiDesk while preserving its persisted session history (PiDesk rejects closing user-created terminals). Set archive=true to also soft-archive the session out of PiDesk's main sidebar when retiring your own finished or superseded worker sessions.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live MCP-created session (sessionId, tag, shortId, or unique workspace/title).",
        },
        archive: {
          type: "boolean",
          description: "Also soft-archive this session out of PiDesk's main sidebar (default false; preserves .jsonl file).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "archive_session",
    description:
      "Soft-archive or unarchive an MCP-created Pi session (live or closed) in PiDesk (metadata-only, preserves .jsonl history; PiDesk rejects archiving user-created sessions). When archiving a live session, its terminal tab is closed first.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target MCP-created session (sessionId, tag, shortId, sessionFile, or unique workspace/title).",
        },
        archived: {
          type: "boolean",
          description: "True to archive (default), false to unarchive back into the main sidebar.",
        },
      },
      additionalProperties: false,
    },
  },
];

async function callTool(name, args = {}) {
  switch (name) {
    case "list_workspaces":
      return { host: getHostStatus(), workspaces: listWorkspaces() };
    case "list_sessions":
      return {
        host: getHostStatus(),
        sessions: listSessions({
          query: args.query || "",
          workspace: args.workspace || "",
          includeClosed: Boolean(args.includeClosed),
          limit: typeof args.limit === "number" ? args.limit : 50,
        }),
      };
    case "list_models":
      return await listModels(args.target);
    case "open_session":
      return await openSession({
        cwd: args.cwd,
        sessionId: args.sessionId,
        sessionFile: args.sessionFile,
        activate: args.activate,
        sessionName: args.sessionName,
        thinkingLevel: args.thinkingLevel,
      });
    case "configure_session":
      return await configureSession(args.target, {
        model: args.model,
        thinkingLevel: args.thinkingLevel,
        sessionName: args.sessionName,
      });
    case "send_message":
      return await sendMessage(args.target, args.message, {
        mode: args.mode || "followUp",
        expandPromptTemplates: args.expandPromptTemplates !== false,
      });
    case "read_session":
      return readSession(args.target, {
        turns: typeof args.turns === "number" ? args.turns : 3,
        tailMessages: typeof args.tailMessages === "number" ? args.tailMessages : 10,
        maxChars: typeof args.maxChars === "number" ? args.maxChars : 1500,
        includeToolCalls: args.includeToolCalls !== false,
      });
    case "abort_session":
      return await abortSession(args.target);
    case "focus_session":
      return await focusSession(args.target);
    case "close_session":
      return await closeSession(args.target, { archive: Boolean(args.archive) });
    case "archive_session":
      return await archiveSession(args.target, { archived: args.archived !== false });
    default:
      throw new Error(`Unknown tool: ${name}`);
  }
}

function sendResponse(id, result) {
  process.stdout.write(`${JSON.stringify({ jsonrpc: "2.0", id, result })}\n`);
}

function sendError(id, code, message) {
  process.stdout.write(`${JSON.stringify({ jsonrpc: "2.0", id, error: { code, message } })}\n`);
}

async function handleMessage(msg) {
  if (!msg || typeof msg !== "object") return;
  const { id, method, params } = msg;
  const hasId = id !== undefined && id !== null;

  if (method === "notifications/initialized" || method === "notifications/cancelled") {
    return;
  }

  if (!hasId) {
    return;
  }

  try {
    if (method === "initialize") {
      sendResponse(id, {
        protocolVersion: params?.protocolVersion || "2024-11-05",
        capabilities: { tools: {} },
        serverInfo: SERVER_INFO,
        instructions: SERVER_INSTRUCTIONS,
      });
      return;
    }

    if (method === "ping") {
      sendResponse(id, {});
      return;
    }

    if (method === "tools/list") {
      sendResponse(id, { tools: TOOLS });
      return;
    }

    if (method === "tools/call") {
      const toolName = params?.name;
      const toolArgs = params?.arguments && typeof params.arguments === "object" ? params.arguments : {};
      try {
        const result = await callTool(toolName, toolArgs);
        sendResponse(id, {
          content: [{ type: "text", text: JSON.stringify(result, null, 2) }],
          isError: false,
        });
      } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        sendResponse(id, {
          content: [{ type: "text", text: message }],
          isError: true,
        });
      }
      return;
    }

    sendError(id, -32601, `Method not found: ${method}`);
  } catch (err) {
    const message = err instanceof Error ? err.message : String(err);
    sendError(id, -32603, message);
  }
}

const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on("line", (line) => {
  const trimmed = line.trim();
  if (!trimmed) return;
  let parsed;
  try {
    parsed = JSON.parse(trimmed);
  } catch (err) {
    process.stderr.write(`Invalid JSON-RPC input: ${err instanceof Error ? err.message : String(err)}\n`);
    return;
  }
  void handleMessage(parsed);
});
