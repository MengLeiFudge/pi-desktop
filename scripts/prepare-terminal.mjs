import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
function fail(message) { throw new Error(message); }
const stageDir = resolve(root, process.argv[3] || "");
if (process.argv[2] !== "--out" || !relative(root, stageDir).replaceAll("\\", "/").startsWith("obj/") ||
    !stageDir.endsWith("pidesk-terminal")) fail("Expected --out obj/.../pidesk-terminal");
const terminalDir = join(root, "terminal");
const modulesDir = join(terminalDir, "node_modules");
const packageJsonPath = join(terminalDir, "package.json");
const lockPath = join(terminalDir, "package-lock.json");

function readJson(path) {
  try {
    return JSON.parse(readFileSync(path, "utf8"));
  } catch {
    return null;
  }
}

function digestFiles(paths) {
  const hash = createHash("sha256");
  for (const path of paths) {
    hash.update(readFileSync(path));
    hash.update(Buffer.from([0]));
  }
  return hash.digest("hex");
}

function dependenciesMatchLock() {
  const lock = readJson(lockPath);
  const packages = lock?.packages;
  if (!packages || typeof packages !== "object") return false;
  for (const [key, info] of Object.entries(packages)) {
    if (!key || !key.startsWith("node_modules/") || typeof info?.version !== "string") continue;
    const installed = readJson(join(terminalDir, key, "package.json"));
    if (!installed || installed.version !== info.version) return false;
  }
  return true;
}

function installTerminalDependencies() {
  if (!existsSync(packageJsonPath) || !existsSync(lockPath)) {
    fail("terminal/package.json and terminal/package-lock.json are required");
  }
  const lockDigest = digestFiles([packageJsonPath, lockPath]);
  const stampPath = join(modulesDir, ".pidesk-lock");
  const hasStamp = existsSync(stampPath);
  const stamped = hasStamp && readFileSync(stampPath, "utf8").trim() === lockDigest;
  // node_modules from an older checkout can be reused once if it already matches the lockfile.
  if ((!hasStamp || stamped) && dependenciesMatchLock() && requiredFiles.every(file => existsSync(join(modulesDir, file)))) {
    if (stamped) return;
    writeFileSync(stampPath, `${lockDigest}\n`);
    return;
  }

  console.log("[prepare-terminal] terminal/node_modules is out of date; running npm ci");
  const npmArgs = ["ci", "--prefix", "terminal", "--ignore-scripts", "--no-audit", "--no-fund"];
  const result =
    process.platform === "win32"
      ? spawnSync(process.env.ComSpec || "cmd.exe", ["/d", "/s", "/c", `npm ${npmArgs.join(" ")}`], {
          cwd: root,
          stdio: "inherit",
          windowsHide: true,
        })
      : spawnSync("npm", npmArgs, { cwd: root, stdio: "inherit", windowsHide: true });
  if (result.error) fail(`cannot run npm ci: ${result.error.message}`);
  if (result.status !== 0) fail(`npm ci failed with exit code ${result.status ?? result.signal}`);

  writeFileSync(stampPath, `${lockDigest}\n`);
}

function copyRequired(source, destination) {
  if (!existsSync(source)) fail(`missing required file: ${relative(root, source)}`);
  mkdirSync(dirname(destination), { recursive: true });
  copyFileSync(source, destination);
}

function copyPackageLicense(packageName, destinationDir) {
  const packageDir = join(modulesDir, packageName);
  const entries = readdirSync(packageDir, { withFileTypes: true });
  let copied = false;
  for (const entry of entries) {
    if (!entry.isFile() || !/^(license|licence|copying)(\.|$)/i.test(entry.name)) continue;
    copyRequired(join(packageDir, entry.name), join(destinationDir, entry.name));
    copied = true;
  }
  if (!copied && packageName.startsWith("@xterm/")) {
    copyRequired(join(modulesDir, "@xterm", "xterm", "LICENSE"), join(destinationDir, "LICENSE"));
    copied = true;
  }
  if (!copied) fail(`no license file found for ${packageName}`);
}

function copyRuntimePackage(packageName, files) {
  const destinationDir = join(stageDir, "terminal", "node_modules", ...packageName.split("/"));
  copyPackageLicense(packageName, destinationDir);
  for (const file of files) {
    copyRequired(join(modulesDir, packageName, file), join(destinationDir, file));
  }
}

function hashDirectory(dir) {
  const files = [];
  const walk = (current) => {
    for (const entry of readdirSync(current, { withFileTypes: true })) {
      const full = join(current, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.isFile()) files.push(full);
    }
  };
  walk(dir);
  files.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
  const hash = createHash("sha256");
  for (const file of files) {
    hash.update(Buffer.from(relative(dir, file), "utf8"));
    hash.update(createHash("sha256").update(readFileSync(file)).digest());
  }
  return hash.digest("hex");
}

const runtime = {
  "node-pty": [
    "package.json",
    "lib/index.js",
    "lib/terminal.js",
    "lib/windowsTerminal.js",
    "lib/windowsPtyAgent.js",
    "lib/windowsConoutConnection.js",
    "lib/eventEmitter2.js",
    "lib/utils.js",
    "lib/conpty_console_list_agent.js",
    "lib/shared/conout.js",
    "lib/worker/conoutSocketWorker.js",
    "prebuilds/win32-x64/conpty.node",
    "prebuilds/win32-x64/conpty/conpty.dll",
    "prebuilds/win32-x64/conpty/OpenConsole.exe",
    "prebuilds/win32-x64/conpty_console_list.node",
    "prebuilds/win32-x64/pty.node",
    "prebuilds/win32-x64/winpty-agent.exe",
    "prebuilds/win32-x64/winpty.dll",
  ],
  "@xterm/headless": ["package.json", "lib-headless/xterm-headless.js"],
  "@xterm/addon-serialize": ["package.json", "lib/addon-serialize.js"],
};
const requiredFiles = Object.entries(runtime).flatMap(([name, files]) => files.map(file => join(name, file)))
  .concat("@xterm/xterm/lib/xterm.js", "@xterm/xterm/css/xterm.css", "@xterm/addon-fit/lib/addon-fit.js");

function prepare() {
  installTerminalDependencies();

  rmSync(stageDir, { recursive: true, force: true });
  mkdirSync(stageDir, { recursive: true });

  const terminalStage = join(stageDir, "terminal");
  const webStage = join(stageDir, "web");
  mkdirSync(terminalStage, { recursive: true });
  mkdirSync(webStage, { recursive: true });

  // Broker scripts move to terminal/broker in source and publish flat under terminal/.
  for (const name of readdirSync(join(terminalDir, "broker"))) {
    if (name.endsWith(".mjs")) copyRequired(join(terminalDir, "broker", name), join(terminalStage, name));
  }

  // Slim runtime allowlist: only files actually loaded by broker.mjs and terminal-worker.mjs.
  for (const [name, files] of Object.entries(runtime)) copyRuntimePackage(name, files);

  // Web assets: terminal/web/*.js and *.css publish to web/, plus fixed vendor assets.
  const webSourceDir = join(terminalDir, "web");
  copyRequired(join(webSourceDir, "terminal.html"), join(webStage, "terminal.html"));

  for (const entry of readdirSync(webSourceDir, { withFileTypes: true })) {
    if (!entry.isFile()) continue;
    if (!/\.(?:js|css)$/i.test(entry.name)) continue;
    copyRequired(join(webSourceDir, entry.name), join(webStage, entry.name));
  }
  copyRequired(join(modulesDir, "@xterm", "xterm", "lib", "xterm.js"), join(webStage, "xterm.js"));
  copyRequired(join(modulesDir, "@xterm", "xterm", "css", "xterm.css"), join(webStage, "xterm.css"));
  copyRequired(join(modulesDir, "@xterm", "addon-fit", "lib", "addon-fit.js"), join(webStage, "addon-fit.js"));

  copyPackageLicense("@xterm/xterm", join(webStage, "licenses", "xterm"));
  copyPackageLicense("@xterm/addon-fit", join(webStage, "licenses", "addon-fit"));
  const manifest = hashDirectory(terminalStage);
  writeFileSync(join(stageDir, "broker.sha256"), manifest);
  console.log(`[prepare-terminal] staged terminal runtime at ${relative(root, stageDir)} (broker ${manifest})`);
}

try {
  prepare();
} catch (error) {
  fail(error?.message ?? String(error));
}
