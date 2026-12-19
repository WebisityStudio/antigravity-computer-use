// Cross-platform Stop hook for Antigravity Computer Use (Item 11).
// Signals EVERY active per-instance native helper control pipe/socket with
// `{"action":"turn_ended","source":"stop_hook"}` so overlays hide and user Esc
// cancellation resets cleanly at the real end of a turn.
// When AGY_CUA_CONTROL_PIPE is set (e.g. in tests), signals ONLY that endpoint.

import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";

const INSTANCE_DIR =
  process.platform === "win32"
    ? path.join(os.tmpdir(), "antigravity-cua-instances")
    : "/tmp/antigravity-cua-instances";

const PAYLOAD = JSON.stringify({ action: "turn_ended", source: "stop_hook" }) + "\n";

function isPidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return err?.code === "EPERM";
  }
}

function sendToEndpoint(endpoint) {
  return new Promise((resolve) => {
    let settled = false;
    const done = (ok) => {
      if (!settled) {
        settled = true;
        resolve(ok);
      }
    };

    const timer = setTimeout(() => done(false), 300);
    const socket = net.createConnection(endpoint, () => {
      socket.write(PAYLOAD, () => {
        socket.end();
        clearTimeout(timer);
        done(true);
      });
    });

    socket.on("error", () => {
      clearTimeout(timer);
      done(false);
    });
  });
}

async function notifyAllInstances() {
  // Explicit override (used by isolated tests so they never signal live helpers!)
  const customPipe = process.env.AGY_CUA_CONTROL_PIPE;
  if (customPipe && customPipe.trim()) {
    const endpoint =
      process.platform === "win32"
        ? customPipe.startsWith("\\\\.\\pipe\\")
          ? customPipe
          : `\\\\.\\pipe\\${customPipe.trim()}`
        : customPipe.trim();
    await sendToEndpoint(endpoint);
    return;
  }

  const endpoints = [];
  const staleFiles = [];

  if (fs.existsSync(INSTANCE_DIR)) {
    let entries = [];
    try {
      entries = fs.readdirSync(INSTANCE_DIR);
    } catch {}

    if (process.platform === "win32") {
      for (const name of entries) {
        if (!name.endsWith(".json")) continue;
        const full = path.join(INSTANCE_DIR, name);
        try {
          const data = JSON.parse(fs.readFileSync(full, "utf8"));
          const pid = Number(data?.pid);
          const pipe = String(data?.pipe || "").trim();
          if (!pipe || (pid > 0 && !isPidAlive(pid))) {
            staleFiles.push(full);
            continue;
          }
          endpoints.push({ endpoint: `\\\\.\\pipe\\${pipe}`, file: full });
        } catch {
          staleFiles.push(full);
        }
      }
    } else {
      for (const name of entries) {
        if (!name.endsWith(".sock")) continue;
        const full = path.join(INSTANCE_DIR, name);
        const m = /^cua-(\d+)\.sock$/.exec(name);
        if (m && !isPidAlive(Number(m[1]))) {
          staleFiles.push(full);
          continue;
        }
        endpoints.push({ endpoint: full, file: full });
      }
    }
  }

  // Signal all discovered per-instance pipes/sockets concurrently
  await Promise.all(
    endpoints.map(async ({ endpoint, file }) => {
      const ok = await sendToEndpoint(endpoint);
      if (!ok && process.platform !== "win32") {
        // Check if pid died right as we connected
        const m = /cua-(\d+)\.sock$/.exec(file);
        if (m && !isPidAlive(Number(m[1]))) {
          staleFiles.push(file);
        }
      }
    })
  );

  // Clean up stale registry entries / dead sockets
  for (const stale of staleFiles) {
    try {
      fs.unlinkSync(stale);
    } catch {}
  }
}

process.stdin.resume();
await notifyAllInstances();
process.stdout.write("{}\n");
