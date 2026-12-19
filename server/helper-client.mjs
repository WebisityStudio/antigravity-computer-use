import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import path from "node:path";
import fs from "node:fs";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));

export class HelperClient {
  constructor(options = {}) {
    this.helperPath = options.helperPath || this._resolveHelperPath();
    this.env = options.env || {};
    this.proc = null;
    this.rl = null;
    this.nextId = 1;
    this.pending = new Map();
    this.closing = false;
  }

  _resolveHelperPath() {
    if (process.env.AGY_CUA_HELPER_PATH && fs.existsSync(process.env.AGY_CUA_HELPER_PATH)) {
      return process.env.AGY_CUA_HELPER_PATH;
    }

    const candidates =
      process.platform === "darwin"
        ? [
            path.resolve(__dirname, "..", "bin", "MacCuaHelper"),
            path.resolve(__dirname, "..", "native", "MacCuaHelper", ".build", "release", "MacCuaHelper"),
            path.resolve(__dirname, "..", "native", "MacCuaHelper", ".build", "debug", "MacCuaHelper"),
          ]
        : process.platform === "win32"
          ? [
              path.resolve(__dirname, "..", "bin", "WinCuaHelper.exe"),
              path.resolve(__dirname, "..", "native", "WinCuaHelper", "bin", "Release", "net8.0-windows", "WinCuaHelper.exe"),
            ]
          : [];

    for (const c of candidates) {
      if (fs.existsSync(c)) return c;
    }
    throw new Error(
      `Native Computer Use helper binary not found for platform '${process.platform}'. Checked: ${candidates.join(", ")}. Run install.ps1 (Windows) or ./install.sh (macOS) to build it.`
    );
  }

  _ensureStarted() {
    if (this.proc && !this.proc.killed && this.proc.exitCode === null) {
      return;
    }
    this.closing = false;

    const child = spawn(this.helperPath, [], {
      stdio: ["pipe", "pipe", "pipe"],
      windowsHide: true,
      env: { ...process.env, ...this.env },
    });

    this.proc = child;

    child.stderr.on("data", (chunk) => {
      process.stderr.write(chunk);
    });

    const rl = createInterface({ input: child.stdout, crlfDelay: Infinity });
    this.rl = rl;

    rl.on("line", (line) => {
      if (!line.trim()) return;
      let msg;
      try {
        msg = JSON.parse(line);
      } catch (err) {
        process.stderr.write(`[helper-client] Bad JSON from helper: ${line.slice(0, 200)}\n`);
        return;
      }
      if (msg.id != null && this.pending.has(msg.id)) {
        const entry = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        clearTimeout(entry.timer);
        if (msg.error) {
          entry.reject(new Error(msg.error.message || JSON.stringify(msg.error)));
        } else {
          entry.resolve(msg.result);
        }
      }
    });

    child.on("exit", (code, signal) => {
      this.proc = null;
      this.rl = null;
      const reason = this.closing
        ? "Helper process closed."
        : `WinCuaHelper exited unexpectedly (code=${code}, signal=${signal}).`;
      for (const [, entry] of this.pending) {
        clearTimeout(entry.timer);
        entry.reject(new Error(reason));
      }
      this.pending.clear();
    });

    child.on("error", (err) => {
      for (const [, entry] of this.pending) {
        clearTimeout(entry.timer);
        entry.reject(err);
      }
      this.pending.clear();
    });
  }

  request(method, params = {}, timeoutMs = 20000) {
    this._ensureStarted();
    const id = this.nextId++;
    const payload = JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n";

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        if (this.pending.has(id)) {
          this.pending.delete(id);
          reject(new Error(`WinCuaHelper RPC '${method}' timed out after ${timeoutMs}ms.`));
        }
      }, timeoutMs);

      this.pending.set(id, { resolve, reject, timer });

      try {
        this.proc.stdin.write(payload, "utf8");
      } catch (err) {
        this.pending.delete(id);
        clearTimeout(timer);
        reject(err);
      }
    });
  }

  async close() {
    this.closing = true;
    if (this.proc) {
      try {
        await this.request("turn_ended", {}, 1000).catch(() => {});
      } catch {}
      try {
        this.proc.stdin.end();
      } catch {}
      setTimeout(() => {
        if (this.proc && !this.proc.killed) {
          try {
            this.proc.kill();
          } catch {}
        }
      }, 300).unref();
    }
  }
}
