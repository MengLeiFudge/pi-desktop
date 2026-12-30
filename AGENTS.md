# PiDesk Engineering & Agent Guidelines

## Product Positioning

PiDesk is a **Windows multi-workspace, multi-session Pi desktop workbench**: it hosts Pi sessions in an independent ConPTY service and renders the selected terminal in WebView2, while exposing an MCP / CLI control plane (`bridge/`) so orchestrators such as Antigravity can run and coordinate multiple Pi sessions concurrently in the background.

## Core Design Invariants (Do Not Violate)

1. **Never Auto-Kill Unmanaged Pi Processes in Background Scans**
   - A live Pi process not embedded in the current PiDesk window may belong to an external terminal, another workflow, or an idle background agent waiting for its next turn.
   - Periodic scans (`ScanExternalTerms`) are strictly **read-only observation**. Never terminate processes or delete active status files during periodic polling.
   - Takeover of a conflicting session requires explicit user confirmation (or explicit caller refusal) and uses target-verified graceful shutdown (`action: "shutdown"` checking `pid`, `procStartMs`, `file`, `onlyIfIdle`, and `expires`).
   - MCP `close_session` / `archive_session` must ONLY operate on MCP-created sessions (`CreatedByMcp` / `mcp-sessions.json`) and hard-refuse closing or archiving user-created sessions.

2. **Never Mutate or Move Original Pi `.jsonl` Session Files**
   - Archiving is **metadata-only soft archive** stored in `%LOCALAPPDATA%\PiDesk\archived-sessions.json` (auto-unarchived when the session receives newer writes).
   - Never move, truncate, or auto-rewrite `~/.pi/agent/sessions/**/*.jsonl`; native `pi /resume` must always see the user's real sessions intact.
   - Permanent deletion must verify no live terminal holds the session and delete through a single handle that prevents concurrent modification/rename between validation and delete.

3. **ConPTY, legacy WT restoration, and Chinese IME focus**
   - Launch new terminals through the broker. Subscribe only to the selected terminal, unsubscribe on minimize, and preserve sessions on normal panel close.
   - Restore existing Windows Terminal (WT) sessions in place. The following WT rules apply to these inherited windows.
   - Embedded WT hierarchy is `CASCADIA_HOSTING_WINDOW_CLASS` -> `Windows.UI.Composition.DesktopWindowContentBridge` -> `Windows.UI.Input.InputSite.WindowClass`.
   - Wait for `InputSite` on cold start and focus `InputSite` directly (checking foreground GUI thread focus first; avoid injecting `WM_ACTIVATE` or focusing the outer WT frame; suspend pending focus recovery immediately on `Deactivated`).
   - Keep embedded WT child windows visible inside per-window `SS_BLACKRECT` containers; switch tabs by resizing, showing/raising the new container, then hiding the previous container without hiding `TerminalHost`.
   - Background launches (`activate=false` / `PreserveBackground=true`) must never steal foreground focus from the user's active application.

4. **Safe Persistence, Single-Instance, and Large-Scale Performance**
   - Use atomic write-temp-and-rename for state/index files; never overwrite a corrupted or unreadable state file (`detached.json`, `archived-sessions.json`) with an empty fallback.
   - Multi-file config imports must stage in the target directory, back up replaced files, and roll back in reverse order on partial failure; `auth.json` writes must respect Pi's `.lock` directory protocol.
   - Keep the sidebar flat-virtualized (`VirtualizedSidebarList` + realized-only UIA peer) to handle thousands of sessions without UIA stalls.
   - Keep idle CPU low: rely on `FileSystemWatcher` + long fallback interval for session scans, cache unchanged `.wt.json` status reads, and avoid full-list work on idle ticks or window activation.

5. **Repository Hygiene & Runtime Safety**
   - Never commit personal paths, usernames, tokens, or API keys.
   - Configuration exports must contain no absolute filesystem paths or hardcoded usernames. Check all archive entry names and contents after substitution, including scripts and the manifest.
   - Distribute customized Pi plugins through the owner's scoped npm packages, as with pi-collab. Verify registry availability before switching the live installation or declaring an export ready for other machines. Never substitute the upstream package for a local fork.
   - During development/verification, **never kill or restart a running `PiDesk.exe`** and **never run `rebuild.ps1` / `rebuild.cmd` automatically** unless the user explicitly asks to restart.

## Standard Verification Checklist

Before considering changes ready:
- `dotnet build PiDesk.csproj -c Release --nologo` (must pass with `0 warnings, 0 errors`)
- `node --check` on `bridge/pidesk-core.mjs`, `bridge/pidesk-ctl.mjs`, `bridge/pidesk-mcp.mjs`, `bridge/pidesk-terminal-status.ts`, `scripts/pidesk-update-terminal.mjs`, all scripts in `bridge/core/`, `terminal/broker/`, `terminal/web/` and `scripts/prepare-terminal.mjs`
- `git diff --check`
- Verify no personal local paths or secrets appear in tracked files
