import { randomUUID } from "node:crypto";
import {
  closeSync,
  mkdirSync,
  openSync,
  readFileSync,
  readSync,
  renameSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { dirname } from "node:path";

export function isPidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return Boolean(err && err.code === "EPERM");
  }
}

export function readJsonSafe(filePath) {
  try {
    return JSON.parse(readFileSync(filePath, "utf8"));
  } catch {
    return null;
  }
}

export function writeJsonAtomic(targetPath, payload) {
  mkdirSync(dirname(targetPath), { recursive: true });
  const tmpFile = `${targetPath}.${process.pid}.${randomUUID().slice(0, 8)}.tmp`;
  writeFileSync(tmpFile, JSON.stringify(payload));
  renameSync(tmpFile, targetPath);
}

export function removeFileQuietly(targetPath) {
  try {
    unlinkSync(targetPath);
  } catch {
    // 已被对端移走或删除时无需处理
  }
}

export function readRange(filePath, start, length) {
  if (length <= 0) return "";
  const fd = openSync(filePath, "r");
  try {
    const buf = Buffer.allocUnsafe(length);
    let total = 0;
    while (total < length) {
      const n = readSync(fd, buf, total, length - total, start + total);
      if (n <= 0) break;
      total += n;
    }
    return buf.subarray(0, total).toString("utf8");
  } finally {
    closeSync(fd);
  }
}

export function formatDuration(iso) {
  if (!iso) return "";
  const ms = Date.now() - Date.parse(iso);
  if (!Number.isFinite(ms) || ms < 0) return "";
  const sec = Math.floor(ms / 1000);
  if (sec < 60) return `${sec}s`;
  const min = Math.floor(sec / 60);
  if (min < 60) return `${min}m ${sec % 60}s`;
  const hr = Math.floor(min / 60);
  if (hr < 24) return `${hr}h ${min % 60}m`;
  return `${Math.floor(hr / 24)}d ${hr % 24}h`;
}
