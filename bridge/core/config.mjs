import { homedir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const localAppData = process.env.LOCALAPPDATA || join(homedir(), "AppData", "Local");
const userHome = process.env.USERPROFILE || homedir();

const isolatedHome = process.env.PI_DESK_HOME || process.env.PI_DESK_PREVIEW_HOME;
export const piDeskDir = isolatedHome || join(localAppData, "PiDesk");
export const runtimeDir = piDeskDir;
export const statePath = join(piDeskDir, "state.json");
export const termsDir = join(runtimeDir, "terms");
export const hostCmdDir = join(piDeskDir, "host-cmd");
export const hostReceiptsDir = join(hostCmdDir, "receipts");
export const logPath = join(piDeskDir, "log.txt");
export const namesPath = join(runtimeDir, "session-names.json");

export const agentDir = isolatedHome ? join(isolatedHome, "agent") : join(userHome, ".pi", "agent");
export const sessionsRoot = join(agentDir, "sessions");
export const modelsConfigPath = join(agentDir, "models.json");
export const settingsConfigPath = join(agentDir, "settings.json");

const coreDir = dirname(fileURLToPath(import.meta.url));
export const selfDir = dirname(coreDir);
export const ctlScriptPath = join(selfDir, "pidesk-ctl.mjs");
