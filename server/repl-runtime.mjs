import { spawn } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { OutputCollector } from "./cua-api.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const WORKER_SCRIPT = path.join(__dirname, "repl-worker.mjs");

const FORBIDDEN_CODE_PATTERNS = [
  { re: /\bchild_process\b/i, msg: "Spawning shell/child processes inside cua_js is blocked by safety policy." },
  { re: /\bpowershell(?:\.exe)?\b/i, msg: "Embedding PowerShell commands inside cua_js is blocked by safety policy." },
  { re: /\bcmd\.exe\b/i, msg: "Embedding cmd.exe commands inside cua_js is blocked by safety policy." },
  { re: /\bprocess\.mainModule\b|\bconstructor\.constructor\b/i, msg: "Sandbox escape patterns are blocked inside cua_js." },
];

function getPermissionFlag() {
  const major = Number(String(process.versions.node || "22").split(".")[0]);
  return major >= 22 ? "--permission" : "--experimental-permission";
}

export class PersistentJsRepl {
  constructor(engine) {
    this.engine = engine;
    this.worker = null;
    this.workerReadyPromise = null;
    this.nextExecId = 1;
    this.nextHandleId = 1;
    this.handles = new Map();
    this.cuaApi = null;
    this.skyApi = null;
    this.activeExec = null; // { execId, collector, signal, resolve, reject, timer, cleanup }
  }

  _killWorker(reason = "REPL worker reset.") {
    const w = this.worker;
    this.worker = null;
    this.workerReadyPromise = null;
    this.handles.clear();
    this.cuaApi = null;
    this.skyApi = null;

    if (w) {
      try {
        w.kill("SIGKILL");
      } catch {}
    }

    if (this.activeExec) {
      const exec = this.activeExec;
      this.activeExec = null;
      exec.cleanup();
      const err = new Error(reason);
      err.partialContent = exec.collector.items.slice();
      exec.reject(err);
    }
  }

  reset() {
    this._killWorker("Computer Use JS REPL was reset.");
  }

  abortActive(reason = "REQUEST_CANCELLED: cua_js execution was cancelled.") {
    if (this.activeExec) {
      // Kill the worker process immediately so even infinite loops (`while (true) {}`) stop instantly!
      this._killWorker(reason);
    }
  }

  dispose() {
    this._killWorker("MCP server shutting down.");
  }

  _ensureWorker() {
    if (this.worker && !this.worker.killed && this.worker.exitCode === null && this.workerReadyPromise) {
      return this.workerReadyPromise;
    }

    this.handles.clear();
    this.cuaApi = this.engine.createCuaApi();
    this.skyApi = this.engine.createSkyApi();

    const permFlag = getPermissionFlag();
    const args = [
      permFlag,
      "--disallow-code-generation-from-strings",
      `--allow-fs-read=${__dirname}`,
      WORKER_SCRIPT,
    ];

    const child = spawn(process.execPath, args, {
      stdio: ["ignore", "pipe", "pipe", "ipc"],
      windowsHide: true,
      env: {
        // Minimal environment for sandboxed worker
        PATH: process.env.PATH || "",
        SystemRoot: process.env.SystemRoot || "",
        NODE_NO_WARNINGS: "1",
      },
    });

    this.worker = child;

    child.stderr.on("data", (chunk) => {
      process.stderr.write(`[repl-worker] ${chunk}`);
    });

    let resolveReady;
    let rejectReady;
    this.workerReadyPromise = new Promise((res, rej) => {
      resolveReady = res;
      rejectReady = rej;
    });

    const readyTimer = setTimeout(() => {
      rejectReady(new Error("Sandboxed cua_js worker failed to start within 5s."));
      this._killWorker("Sandboxed cua_js worker startup timed out.");
    }, 5000);

    child.on("message", (msg) => {
      if (!msg || typeof msg !== "object") return;

      if (msg.type === "ready") {
        clearTimeout(readyTimer);
        resolveReady();
        return;
      }

      if (msg.type === "io") {
        if (this.activeExec && this.activeExec.execId === msg.execId) {
          if (msg.kind === "text") {
            this.activeExec.collector.writeText(msg.value);
          } else if (msg.kind === "image") {
            this.activeExec.collector.emitImage(msg.value, msg.mimeType || "image/png");
          }
        }
        return;
      }

      if (msg.type === "rpc") {
        void this._handleWorkerRpc(child, msg);
        return;
      }

      if (msg.type === "exec_done") {
        if (!this.activeExec || this.activeExec.execId !== msg.execId) return;
        const exec = this.activeExec;
        this.activeExec = null;
        exec.cleanup();
        if (msg.ok) {
          if (exec.collector.items.length === 0) {
            if (msg.formattedReturn !== undefined) {
              exec.collector.writeText(msg.formattedReturn);
            } else {
              exec.collector.writeText("OK (completed with no output).");
            }
          }
          exec.resolve(exec.collector.items);
        } else {
          const err = new Error(msg.error || "cua_js execution failed.");
          err.partialContent = exec.collector.items.slice();
          exec.reject(err);
        }
      }
    });

    child.on("exit", (code, signal) => {
      clearTimeout(readyTimer);
      if (this.worker === child) {
        this.worker = null;
        this.workerReadyPromise = null;
      }
      rejectReady(new Error(`Sandboxed cua_js worker exited before ready (code=${code}, signal=${signal}).`));
      if (this.activeExec) {
        const exec = this.activeExec;
        this.activeExec = null;
        exec.cleanup();
        const err = new Error(`Sandboxed cua_js worker exited unexpectedly (code=${code}, signal=${signal}).`);
        err.partialContent = exec.collector.items.slice();
        exec.reject(err);
      }
    });

    child.on("error", (err) => {
      clearTimeout(readyTimer);
      rejectReady(err);
      if (this.activeExec) {
        const exec = this.activeExec;
        this.activeExec = null;
        exec.cleanup();
        err.partialContent = exec.collector.items.slice();
        exec.reject(err);
      }
    });

    return this.workerReadyPromise;
  }

  async _handleWorkerRpc(child, msg) {
    const { callId, execId, target, handleId, method, args = [] } = msg;
    const sendReply = (payload) => {
      if (child && !child.killed && child.connected) {
        try {
          child.send({ type: "rpc_result", callId, ...payload });
        } catch {}
      }
    };

    // Item 10 fix: never execute any helper action if this run was cancelled or superseded
    if (!this.activeExec || this.activeExec.execId !== execId || this.activeExec.signal?.aborted) {
      sendReply({ error: "REQUEST_CANCELLED: Operation was cancelled." });
      return;
    }

    try {
      const { collector, signal } = this.activeExec;
      const result = await this.engine.withCollector(
        collector,
        async () => {
          if (target === "sky") {
            if (typeof this.skyApi?.[method] !== "function") throw new Error(`Unknown sky method '${method}'.`);
            return await this.skyApi[method](...args);
          }

          if (target === "cua") {
            if (typeof this.cuaApi?.[method] !== "function") throw new Error(`Unknown cua method '${method}'.`);
            const res = await this.cuaApi[method](...args);
            if ((method === "openApp" || method === "getApp") && res && res.window) {
              const id = this.nextHandleId++;
              this.handles.set(id, res);
              return { __cuaAppHandle: true, handleId: id, window: res.window };
            }
            return res;
          }

          if (target === "app") {
            const handle = this.handles.get(handleId);
            if (!handle) {
              throw new Error("App handle is no longer valid (the REPL worker was reset). Re-acquire with cua.getApp() or cua.openApp().");
            }
            if (typeof handle[method] !== "function") throw new Error(`Unknown app method '${method}'.`);
            const value = await handle[method](...args);
            return { __cuaUpdatedWindow: handle.window, value };
          }

          throw new Error(`Unknown RPC target '${target}'.`);
        },
        signal
      );

      sendReply({ result });
    } catch (err) {
      sendReply({ error: err?.message || String(err) });
    }
  }

  async execute(code, timeoutMsOrOpts = 45000) {
    if (typeof code !== "string" || !code.trim()) {
      throw new Error("cua_js requires a non-empty JavaScript `code` string.");
    }

    const opts =
      typeof timeoutMsOrOpts === "number"
        ? { timeoutMs: timeoutMsOrOpts, signal: null }
        : { timeoutMs: timeoutMsOrOpts?.timeoutMs ?? 45000, signal: timeoutMsOrOpts?.signal ?? null };

    const { timeoutMs, signal } = opts;

    if (signal?.aborted) {
      throw new Error("REQUEST_CANCELLED: Operation was cancelled.");
    }

    for (const rule of FORBIDDEN_CODE_PATTERNS) {
      if (rule.re.test(code)) {
        throw new Error(`SAFETY_DENY: ${rule.msg}`);
      }
    }

    // Medium fix: snapshot AX diff baseline so if cua_js errors or times out, baseline never silently shifts
    const axSnapshot = this.engine.axDiffer.snapshot();

    try {
      await this._ensureWorker();

      if (signal?.aborted) {
        throw new Error("REQUEST_CANCELLED: Operation was cancelled.");
      }

      const collector = new OutputCollector();
      const execId = this.nextExecId++;

      return await new Promise((resolve, reject) => {
        const onAbort = () => {
          // Item 10 fix: immediately SIGKILL worker so cancelled scripts stop acting right away
          this._killWorker("REQUEST_CANCELLED: cua_js execution was cancelled.");
        };

        const timer = setTimeout(() => {
          // Item 10 fix: kill worker on timeout so timed-out scripts & infinite loops stop permanently
          this._killWorker(`cua_js execution timed out after ${timeoutMs}ms (sandbox worker restarted).`);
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

        this.activeExec = { execId, collector, signal, resolve, reject, timer, cleanup };

        try {
          this.worker.send({ type: "exec", execId, code, timeoutMs });
        } catch (err) {
          this.activeExec = null;
          cleanup();
          err.partialContent = collector.items.slice();
          reject(err);
        }
      });
    } catch (err) {
      // Roll back AX diff baseline on error so the next observation never skips unseen changes
      this.engine.axDiffer.restore(axSnapshot);
      throw err;
    }
  }
}
