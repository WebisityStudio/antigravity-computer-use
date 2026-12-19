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

    // Small fix: attach an error handler to child.stdin so writing to a dying helper never crashes the MCP server
    child.stdin.on("error", (err) => {
      if (err && err.code !== "EPIPE" && err.code !== "ERR_STREAM_DESTROYED") {
        process.stderr.write(`[helper-client] stdin error: ${err.message}\n`);
      }
    });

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
      } catch {
        process.stderr.write(`[helper-client] Bad JSON from helper: ${line.slice(0, 200)}\n`);
        return;
      }
      if (msg.id != null && this.pending.has(msg.id)) {
        const entry = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        entry.cleanup();
        if (msg.error) {
          entry.reject(new Error(msg.error.message || JSON.stringify(msg.error)));
        } else {
          entry.resolve(msg.result);
        }
      }
    });

    child.on("exit", (code, signal) => {
      if (this.proc === child) {
        this.proc = null;
        this.rl = null;
      }
      const reason = this.closing
        ? "Helper process closed."
        : `Computer Use helper exited unexpectedly (code=${code}, signal=${signal}).`;
      for (const [id, entry] of this.pending) {
        if (entry.child === child) {
          this.pending.delete(id);
          entry.cleanup();
          entry.reject(new Error(reason));
        }
      }
    });

    child.on("error", (err) => {
      if (this.proc === child) {
        this.proc = null;
        this.rl = null;
      }
      for (const [id, entry] of this.pending) {
        if (entry.child === child) {
          this.pending.delete(id);
          entry.cleanup();
          entry.reject(err);
        }
      }
    });
  }

  // Item 13 fix: forcefully kill a wedged helper after an RPC timeout so it doesn't hang or linger
  _restartWedgedHelper(wedgedChild) {
    if (this.proc === wedgedChild) {
      this.proc = null;
      this.rl = null;
    }
    try {
      wedgedChild.stdin?.end();
    } catch {}
    try {
      wedgedChild.kill(process.platform === "win32" ? undefined : "SIGKILL");
    } catch {}
  }

  request(method, params = {}, timeoutMsOrOpts = 20000) {
    const opts =
      typeof timeoutMsOrOpts === "number"
        ? { timeoutMs: timeoutMsOrOpts, signal: null }
        : { timeoutMs: timeoutMsOrOpts?.timeoutMs ?? 20000, signal: timeoutMsOrOpts?.signal ?? null };

    const { timeoutMs, signal } = opts;

    // Item 10 fix: check AbortSignal before dispatching any helper call
    if (signal?.aborted) {
      return Promise.reject(new Error("REQUEST_CANCELLED: Operation was cancelled."));
    }

    this._ensureStarted();
    const child = this.proc;
    const id = this.nextId++;
    const payload = JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n";

    return new Promise((resolve, reject) => {
      let settled = false;
      const onAbort = () => {
        if (settled) return;
        settled = true;
        this.pending.delete(id);
        cleanup();
        reject(new Error("REQUEST_CANCELLED: Operation was cancelled."));
      };

      const timer = setTimeout(() => {
        if (settled) return;
        settled = true;
        this.pending.delete(id);
        cleanup();
        // Item 13 fix: restart wedged helper on timeout
        this._restartWedgedHelper(child);
        reject(new Error(`Computer Use helper RPC '${method}' timed out after ${timeoutMs}ms (helper restarted).`));
      }, timeoutMs);

      const cleanup = () => {
        clearTimeout(timer);
        if (signal) {
          signal.removeEventListener("abort", onAbort);
        }
      };

      if (signal) {
        signal.addEventListener("abort", onAbort, { once: true });
      }

      this.pending.set(id, {
        child,
        cleanup,
        resolve: (val) => {
          if (settled) return;
          settled = true;
          resolve(val);
        },
        reject: (err) => {
          if (settled) return;
          settled = true;
          reject(err);
        },
      });

      try {
        if (!child || !child.stdin || child.stdin.destroyed) {
          throw new Error("Helper stdin is not writable.");
        }
        child.stdin.write(payload, "utf8", (err) => {
          if (err && !settled) {
            settled = true;
            this.pending.delete(id);
            cleanup();
            reject(err);
          }
        });
      } catch (err) {
        if (!settled) {
          settled = true;
          this.pending.delete(id);
          cleanup();
          reject(err);
        }
      }
    });
  }

  async close() {
    this.closing = true;
    const child = this.proc;
    if (child) {
      try {
        await this.request("turn_ended", {}, 800).catch(() => {});
      } catch {}
      try {
        child.stdin?.end();
      } catch {}
      setTimeout(() => {
        if (!child.killed && child.exitCode === null) {
          try {
            child.kill(process.platform === "win32" ? undefined : "SIGKILL");
          } catch {}
        }
      }, 300).unref();
    }
  }
}
