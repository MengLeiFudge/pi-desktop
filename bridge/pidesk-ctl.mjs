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
  waitForMany,
  waitForTurn,
} from "./pidesk-core.mjs";

function printStatusTable(sessions) {
  const host = getHostStatus();
  console.log(`PiDesk Host: ${host.alive ? `ALIVE (pid=${host.pid})` : "NOT RUNNING"}`);
  if (sessions.length === 0) {
    console.log("No matching Pi sessions found.");
    return;
  }
  for (const s of sessions) {
    const icon =
      s.state === "working"
        ? "▶ WORKING"
        : s.state === "starting"
          ? "◌ STARTING"
          : s.state === "closed"
            ? "○ CLOSED "
            : "● IDLE   ";
    const dur = s.workingFor ? ` (${s.workingFor})` : "";
    const modelStr = s.model ? ` | model=${s.model.provider ? `${s.model.provider}/` : ""}${s.model.id}` : "";
    const inbox = s.state === "closed" ? "closed" : s.inboxReady ? `inbox=ready seq=${s.turnSeq}` : "inbox=legacy";
    const label = s.title || s.firstMessage || "(untitled)";
    console.log(
      `${icon}${dur} | ${s.shortId.padEnd(8)} | ${String(s.workspace).padEnd(18)} | tag=${(s.tag || "-").slice(0, 8)} | ${inbox}${modelStr}`,
    );
    console.log(`   ${label}`);
    if (s.cwd) console.log(`   cwd: ${s.cwd}`);
  }
}

function parseFlags(args) {
  const flags = {};
  const positional = [];
  for (let i = 0; i < args.length; i++) {
    const a = args[i];
    if (a === "--activate" || a.startsWith("--activate=")) {
      const value = a === "--activate"
        ? (args[i + 1]?.startsWith("--") ? undefined : args[++i])
        : a.slice("--activate=".length);
      if (value !== undefined && value !== "true" && value !== "false") {
        throw new Error("--activate expects true or false");
      }
      flags.activate = value !== "false";
    } else if (a === "--json" || a === "--all" || a === "--no-expand" || a === "--archive" || a === "--unarchive") {
      flags[a.slice(2)] = true;
    } else if (a.startsWith("--") && i + 1 < args.length) {
      flags[a.slice(2)] = args[++i];
    } else {
      positional.push(a);
    }
  }
  return { flags, positional };
}

function usage() {
  console.error(`Usage:
  node pidesk-ctl.mjs status [--all] [--workspace <dir|name>] [--json] [query]
  node pidesk-ctl.mjs workspaces [--json]
  node pidesk-ctl.mjs models [target] [--json]
  node pidesk-ctl.mjs open [--cwd <dir>] [--session <id|file>] [--name <title>] [--thinking <level>] [--activate[=true|false]] [--json]
  node pidesk-ctl.mjs configure <target> [--model <provider/id>] [--thinking <level>] [--name <title>] [--json]
  node pidesk-ctl.mjs send <target> <message> [--mode followUp|steer|idle] [--no-expand] [--timeout ms] [--json]
  node pidesk-ctl.mjs read <target> [--turns N] [--max-chars N] [--json]
  node pidesk-ctl.mjs wait <target> [--after-seq N] [--timeout ms] [--turns N] [--json]
  node pidesk-ctl.mjs wait-many <target[@afterSeq]> [<target[@afterSeq]> ...] [--mode all|any] [--timeout ms] [--turns N] [--json]
  node pidesk-ctl.mjs abort <target> [--json]
  node pidesk-ctl.mjs focus <target> [--json]
  node pidesk-ctl.mjs close <target> [--archive] [--json]
  node pidesk-ctl.mjs archive <target> [--unarchive] [--json]`);
}

async function main() {
  const [cmd = "status", ...rest] = process.argv.slice(2);
  const { flags, positional } = parseFlags(rest);
  const jsonOut = Boolean(flags.json);

  if (cmd === "status") {
    const query = positional.join(" ");
    const sessions = listSessions({
      query,
      workspace: flags.workspace || "",
      includeClosed: Boolean(flags.all),
      limit: flags.limit ? Number(flags.limit) : 50,
    });
    if (jsonOut) {
      console.log(JSON.stringify({ host: getHostStatus(), sessions }, null, 2));
    } else {
      printStatusTable(sessions);
    }
    return;
  }

  if (cmd === "workspaces") {
    const workspaces = listWorkspaces();
    if (jsonOut) {
      console.log(JSON.stringify(workspaces, null, 2));
    } else {
      for (const w of workspaces) {
        console.log(`${w.name.padEnd(20)} | open=${w.openCount} working=${w.workingCount} total=${w.totalSessions} | ${w.cwd}`);
      }
    }
    return;
  }

  if (cmd === "models") {
    const result = await listModels(positional[0]);
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else {
      console.log(`Source: ${result.source}`);
      for (const m of result.models) {
        console.log(`  ${m.provider}/${m.id}${m.reasoning ? " [reasoning]" : ""}`);
      }
    }
    return;
  }

  if (cmd === "open") {
    const result = await openSession({
      cwd: flags.cwd,
      sessionId: flags.session && !String(flags.session).endsWith(".jsonl") ? flags.session : undefined,
      sessionFile: flags.session && String(flags.session).endsWith(".jsonl") ? flags.session : undefined,
      activate: flags.activate,
      sessionName: flags.name,
      thinkingLevel: flags.thinking,
    });
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else {
      console.log(`Opened Pi session tag=${result.session.tag} cwd=${result.session.cwd} sessionId=${result.session.sessionId || "(new)"}`);
    }
    return;
  }

  if (cmd === "configure") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const result = await configureSession(positional[0], {
      model: flags.model,
      thinkingLevel: flags.thinking,
      sessionName: flags.name,
    });
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else {
      const m = result.receipt.model;
      console.log(`Configured ${result.session.shortId}: model=${m ? `${m.provider}/${m.id}` : "?"} thinking=${result.receipt.thinkingLevel || "?"}`);
    }
    return;
  }

  if (cmd === "send") {
    if (positional.length < 2) {
      usage();
      process.exit(1);
    }
    const result = await sendMessage(positional[0], positional.slice(1).join(" "), {
      mode: flags.mode || "followUp",
      expandPromptTemplates: !flags["no-expand"],
      timeoutMs: flags.timeout ? Number(flags.timeout) : 8000,
    });
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else {
      console.log(
        `Delivered to ${result.session.shortId} [${result.session.workspace}] (deliverAs=${result.receipt.deliverAs}, baseTurnSeq=${result.baseTurnSeq}).`,
      );
    }
    return;
  }

  if (cmd === "read") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const result = readSession(positional[0], {
      turns: flags.turns ? Number(flags.turns) : 6,
      maxChars: flags["max-chars"] ? Number(flags["max-chars"]) : 4000,
    });
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else {
      for (const m of result.messages) {
        console.log(`[${m.role}${m.model ? ` ${m.model}` : ""}] ${m.text}`);
      }
    }
    return;
  }

  if (cmd === "wait") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const result = await waitForTurn(positional[0], {
      afterSeq: flags["after-seq"] !== undefined ? Number(flags["after-seq"]) : undefined,
      timeoutMs: flags.timeout ? Number(flags.timeout) : 1800000,
      readTurns: flags.turns ? Number(flags.turns) : 4,
    });
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else {
      console.log(`Settled (${result.reason}, turnSeq=${result.turnSeq}):\n${result.lastAssistantText}`);
    }
    return;
  }

  if (cmd === "wait-many") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const mode = flags.mode === "any" ? "any" : "all";
    const result = await waitForMany(positional, {
      mode,
      timeoutMs: flags.timeout ? Number(flags.timeout) : 1800000,
      readTurns: flags.turns ? Number(flags.turns) : 3,
    });
    if (jsonOut) {
      console.log(JSON.stringify(result, null, 2));
    } else if (result.mode === "any") {
      const c = result.completed.result;
      console.log(`First settled: ${c.session.shortId} (${c.reason}, turnSeq=${c.turnSeq})\n${c.lastAssistantText}`);
    } else {
      for (const item of result.results) {
        if (item.ok) {
          console.log(`[OK] ${item.result.session.shortId} (${item.result.reason}, turnSeq=${item.result.turnSeq})`);
        } else {
          console.log(`[ERR] ${item.spec.target}: ${item.error}`);
        }
      }
    }
    return;
  }

  if (cmd === "abort") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const result = await abortSession(positional[0]);
    console.log(jsonOut ? JSON.stringify(result, null, 2) : `Aborted ${result.session.shortId}.`);
    return;
  }

  if (cmd === "focus") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const result = await focusSession(positional[0]);
    console.log(jsonOut ? JSON.stringify(result, null, 2) : `Focused ${result.session.shortId}.`);
    return;
  }

  if (cmd === "close") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const archive = Boolean(flags.archive);
    const result = await closeSession(positional[0], { archive });
    console.log(
      jsonOut
        ? JSON.stringify(result, null, 2)
        : `Closed ${result.session.shortId}${archive ? " and archived" : ""}.`,
    );
    return;
  }

  if (cmd === "archive") {
    if (positional.length < 1) {
      usage();
      process.exit(1);
    }
    const archived = !flags.unarchive;
    const result = await archiveSession(positional[0], { archived });
    console.log(
      jsonOut
        ? JSON.stringify(result, null, 2)
        : `${archived ? "Archived" : "Unarchived"} ${result.session.shortId}.`,
    );
    return;
  }

  usage();
  process.exit(1);
}

main().catch((err) => {
  console.error(err instanceof Error ? err.message : String(err));
  process.exit(1);
});
