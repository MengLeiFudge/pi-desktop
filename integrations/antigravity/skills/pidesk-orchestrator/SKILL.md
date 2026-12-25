---
name: pidesk-orchestrator
description: Use when dispatching coding work from Antigravity to PiDesk Pi sessions, proactively orchestrating parallel multi-session or serial single-session workflows based on task dependencies, configuring workspaces or session metadata in PiDesk, waiting asynchronously for Pi turns to settle, or reviewing Pi code changes in a full-auto loop.
---

# PiDesk Multi-Session Orchestrator

Default delegation hierarchy: **AGY (`Gemini`) -> 1..N Pi Main (`GPT`) -> L1 Subagent (`DeepSeek`) -> L2 Subagent (`DeepSeek`)**.
AGY acts as high-level architect, parallel dispatcher, and final reviewer: **proactively delegating coding, multi-file investigation, and implementation to Pi by default**, deciding **parallel vs. serial** Pi sessions purely by task structure and wall-clock efficiency, and stepping in directly only when direct action is obviously faster/simpler or lower-layer execution slows down or degrades in quality.

## Hard Guardrails (Non-Negotiable)

- **Never use `followUp` delivery mode**: `followUp` is permanently removed and forbidden. `send_message` only supports `mode: "steer"` (default, immediate injection) and `mode: "idle"` (fail if busy). Never queue `followUp` messages.
- **Never switch any Pi model without explicit user instruction**: Do NOT call `configure_session` to change a Pi session's model unless the user explicitly asks to switch models.
- **Never `abort_session` or intervene on 503 / 429 / rate-limit / upstream server errors**: Leave Pi alone and let Pi's own backoff/retry plugin handle transient API or server errors automatically.
- **Never close, abort, or archive user-created sessions (or another conversation's sessions)**: You may ONLY call `close_session` / `archive_session` on sessions that **this conversation itself created** via `open_session(cwd=...)` and tracked in its own `pi-binding.md`. PiDesk host also hard-blocks MCP from closing or archiving user-created sessions (`createdByMcp: false`).
- **Role boundary**: Focus strictly on task direction, architecture, and code quality; do NOT meddle with server or account availability issues.

## Tool Access

- **Preferred**: Use the `pidesk` MCP tools (`list_workspaces`, `list_sessions`, `list_models`, `open_session`, `configure_session`, `send_message`, `read_session`, `abort_session`, `focus_session`, `close_session`, `archive_session`).
- **CLI fallback** (always available, also used for background `wait` / `wait-many`):
  `node "<PIDESK_DIR>\out\pidesk-ctl.mjs" <subcommand> --json`

## 1. Adaptive Session Topology (Parallel vs. Serial — Efficiency First)

**Do NOT restrict an AGY conversation to a single Pi session.** Never wait for the user to ask you to open multiple sessions — evaluate dependencies upfront and pick the fastest safe topology:

- **Parallel (proactively open 2–N Pi sessions)**:
  - Use whenever a task decomposes into **independent workstreams** that do not block each other:
    - Multiple repos / workspaces (e.g., frontend + backend, PiDesk + Pi agent config, multiple plugins/mods).
    - Disjoint modules or non-overlapping file sets inside the same repo.
    - Independent bug fixes, independent refactors, or parallel read-only audit/research alongside implementation.
    - Independent benchmark/experiment or test tracks.
  - **Conflict avoidance in the same repo**: Explicitly assign **disjoint file/module ownership** in each Pi session's prompt (or isolate via git worktrees/branches when edits touch shared core files) so parallel sessions never overwrite each other's changes.
  - **Practical concurrency**: Typically keep **2–4** active concurrent Pi sessions (scale higher only when workstreams are clearly independent and lightweight; avoid running multiple CPU-heavy full builds/benchmarks simultaneously on the same repo/machine).
- **Serial (reuse 1 Pi session)**:
  - Use when steps have strict sequential dependencies, modify the same tightly coupled files/interfaces, or when the task is small enough that splitting adds coordination overhead instead of speed.
- **Session Reuse & Lifecycle Hygiene (MANDATORY — NO IDLE / `-v2/-v3/-v4` CLUTTER)**:
  - **Reuse First**: For follow-up iterations, bug fixes, or next steps of the **same workstream/topic**, ALWAYS reuse the existing live Pi session via `send_message` (preserves full context and avoids 10s+ WT/extension cold start). Only open a fresh session when the previous context is genuinely polluted or a distinct parallel workstream is needed.
  - **Retire ONLY Your Own Superseded & Finished Workers Immediately**: When a one-off parallel worker that **this conversation created** finishes and will not be reused, or an older version (`v1/v2/v3`) that **this conversation created** is superseded by a new session, IMMEDIATELY call `close_session(target, archive=true)` (or `archive_session(target, archived=true)` for your already-closed sessions). NEVER touch user-created sessions or sessions belonging to other conversations.
  - **Session Roster Persistence**:
    - Persist active/bound Pi sessions in the current conversation's artifact `pi-binding.md` as a roster table (`Workstream`, `sessionId`, `sessionFile`, `tag`, `cwd`, `Owned Scope`, `Status`, `Rework Count`) plus confirmed plan steps and dependencies.
    - Prefer permanent `sessionId` (or `sessionFile`) over transient terminal `tag` so reopening after a PiDesk restart works seamlessly.
    - If a previously bound session is closed when resuming, reopen it via `open_session(sessionId=..., activate=false)`.

## 2. Opening & Configuring Pi Sessions

1. Check `list_workspaces` / `list_sessions` (`includeClosed: true` when looking for historical sessions) to see what is already running or reusable.
2. Call `open_session` (can be called multiple times in parallel in one turn to spin up N workstreams):
   - Pass `cwd` to create a new session (PiDesk automatically creates the workspace entry if new).
   - Or pass `sessionId` / `sessionFile` to reopen an existing session.
   - Pass `sessionName` to clearly label each parallel workstream (e.g., `"UI 布局优化"`, `"MCP 并行调度"`), and `thinkingLevel` if needed.
   - Keep `activate: false` unless the user asks to bring a terminal to the front.
3. Call `configure_session` only for `thinkingLevel` / `sessionName` (or when setting the initial model on a brand-new session if explicitly instructed). **Never switch an existing Pi session's model without explicit user instruction.** Call `list_models` first if model IDs are uncertain.

## 2.5. Execution Track Selection (Inside Each Pi Session)

Combine **outer parallelism** (AGY fanning out across 1..N Pi main sessions) with **inner parallelism** (each Pi main session fanning out L1/L2 DeepSeek subagents). Choose the track per Pi session based on risk and scope, and remind Pi to enforce the speed & quality gate (stop subagent delegation and act directly if subagents slow delivery or fail quality after 2 rework rounds):

- **Track A (Parallel / Multi-file module — Default for multi-file work)**: Pi main session (`GPT`) follows `subagent-workflow`: define interfaces, fan out parallel `scout`/`worker` subagents on disjoint scopes (L1 `worker`/`frontend` may spawn bounded L2 `scout`/`worker` subagents up to depth 2 when faster and `>= 60s` remains), review/rework via `resume` until clean, then report.
- **Track B (Routine / Scoped single-line work)**: If explicitly using a lightweight Pi main session, instruct it to run an independent `subagent` (`role: "reviewer"`) gate and fix all blockers before concluding.
- **Track C (Core algorithm / High-risk refactor)**: Pi main session (`GPT`) implements directly (using `scout` subagents only for fast read-only search when faster) and skips redundant internal review.

## 3. Non-Blocking Dispatch + Background Wakeup (Single or Parallel)

Never block the conversation waiting for Pi to finish. Always decouple dispatch from waiting:

1. Call `send_message` with `mode: "steer"` (default; `followUp` is removed and permanently forbidden; use `"idle"` only when you want delivery to fail if the session is busy, and `abort_session` only when cancelling the current work outright). For parallel workstreams, call `send_message` across all target sessions in the same turn.
2. Read `baseTurnSeq` and `waitCommand` from each response.
3. Launch zero-token `fs.watch` waiter(s) in the background via `run_command` (`WaitMsBeforeAsync: 500`, `NotificationTimeoutSeconds: 1800`, `IsDaemon: false`):
   - **Per-session reactive wakeup (preferred for independent streams so you can review each as soon as it finishes)**: launch one background `wait` per active session using the `waitCommand` returned by `send_message`:
     `node "<PIDESK_DIR>\out\pidesk-ctl.mjs" wait <sessionId-or-tag> --after-seq <baseTurnSeq> --json`
   - **Batch barrier wait (optional when all streams must finish before integration)**:
     `node "<PIDESK_DIR>\out\pidesk-ctl.mjs" wait-many <tag1@seq1> <tag2@seq2> ... --mode all --json` (or `--mode any` to wake on first completion).
4. **Zero-Token Wait by Default — Watchdog ONLY for Course Correction**:
   - **Core principle**: The sole purpose of a watchdog check-in is **course correction**. For clear-scope work (normal coding, bug-audit, scoped refactor, review, build/test), do NOT schedule periodic check-ins — rely SOLELY on zero-token `fs.watch` background `wait` / `wait-many`.
   - **When a watchdog IS warranted**: Only on long-running tasks with genuine drift risk (open-ended exploration, blind parameter sweeps, heavy multi-seed optimization) or when the user explicitly requests monitoring. Pair with ONE shared one-shot `schedule` timer (capped at `≤ 10 min / 600s`).
   - **Hard Boundary — NEVER Touch Model or Abort on API/Server/Rate-Limit Errors**:
     - **NEVER** switch a Pi session's model without explicit user instruction.
     - **NEVER** call `abort_session` or intervene when Pi encounters API/server errors (`503`, `429`, rate limits, temporary service unavailability, etc.). Leave it running to retry on its own.
   - **Respect Manual User Takeover**: If the user manually messaged or paused the Pi session, DO NOT resume, steer, or close it; leave it untouched for the user.
5. Immediately reply to the user confirming the dispatch (topology: parallel vs. serial, each session's workstream/scope, and step) so the user can keep chatting with AGY without interrupting Pi.

## 4. Reactive Wakeup, Independent Review & Full-Auto Loop

When a background `wait` (or `wait-many`) command finishes and wakes AGY up:

1. Inspect the `wait` JSON output (`reason`, `turnSeq`, `model`, `lastAssistantText`, `git`) and call `read_session` if more context is needed. On `timeout` or `session_exited`, immediately inspect the actual workspace changes and last saved turns, then either take over directly to finish or resume/re-dispatch the remaining scope — never abandon the task on a timeout (only stop and report for plugin/tool/launch infrastructure failures).
2. **Mandatory Parent Review Gate**: A child/worker completion report never closes the task on its own. Always verify against the **actual workspace state** (`git diff`, recent commits, build/test output) rather than trusting Pi's self-summary alone; the workstream is done only after parent review passes.
3. Evaluate against the agreed plan and acceptance criteria:
   - **If defects found**:
     - If rework rounds for this workstream `< 2`: send concrete, file/line-referenced fix instructions back to that **same** Pi session via `send_message`, re-run background `wait`, and yield (or fix directly if faster).
     - If rework rounds reach `2` or a requirement ambiguity emerges: take over directly if clear, or escalate to the user with the concrete diff and blockers.
   - **If workstream passes**:
     - Update `pi-binding.md` roster status.
     - **Immediate cleanup or reuse**: If this worker session is finished and will NOT be reused for a downstream step, call `close_session(target, archive=true)` right away instead of leaving an idle terminal sitting in the sidebar. If a downstream step belongs to the same workstream, reuse this same live session directly.
     - If sibling parallel sessions are still running, let them continue (keep watchdog armed if needed); as soon as all prerequisites for a downstream/integration step settle, **automatically** dispatch the next step (preferring reuse of an idle live session over spawning duplicates).
     - If all steps are complete: run final cross-workstream integration/build verification, call `close_session(..., archive=true)` on every finished temporary/superseded session opened during this run (leaving only actively working sessions or a clearly named primary session the user intends to keep), and present a concise final summary with files changed, verification evidence, and git commit/status.
