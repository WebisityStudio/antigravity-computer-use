// Sandboxed child process for `cua_js` execution (Items 8 & 10).
// Launched by `repl-runtime.mjs` with:
//   node --permission --disallow-code-generation-from-strings --allow-fs-read=<serverDir> repl-worker.mjs
// Even if script code tries to escape `vm`, Node's --disallow-code-generation-from-strings blocks
// HostFunction("return process") AND Node's --permission model denies child_process, fs writes,
// fs reads outside serverDir, worker_threads, and native addons at the runtime boundary.

import vm from "node:vm";
import { transformForPersistentRepl } from "./hoist.mjs";

let activeExecId = null;
let nextCallId = 1;
const pendingCalls = new Map();

function sanitizeForLog(key, value) {
  if ((key === "base64" || key === "data") && typeof value === "string" && value.length > 256) {
    return `<base64 omitted: ${value.length} chars>`;
  }
  if (typeof value === "string" && value.length > 2000 && /^data:image\/[^;]+;base64,/.test(value)) {
    return `<data-uri image omitted: ${value.length} chars>`;
  }
  return value;
}

function formatArg(val) {
  if (typeof val === "string") {
    if (val.length > 2000 && /^data:image\/[^;]+;base64,/.test(val)) {
      return `<data-uri image omitted: ${val.length} chars>`;
    }
    return val;
  }
  if (val === undefined) return "undefined";
  try {
    return JSON.stringify(val, sanitizeForLog, 2);
  } catch {
    return String(val);
  }
}

function rpcCall(target, method, args, handleId = null) {
  const execId = activeExecId;
  if (execId == null) {
    return Promise.reject(new Error("No active cua_js execution context."));
  }
  const callId = nextCallId++;
  return new Promise((resolve, reject) => {
    pendingCalls.set(callId, { resolve, reject });
    process.send({
      type: "rpc",
      callId,
      execId,
      target,
      handleId,
      method,
      args,
    });
  });
}

function wrapAppHandle(descriptor) {
  let currentWindow = descriptor.window;
  const handleId = descriptor.handleId;

  const callApp = async (method, ...args) => {
    const res = await rpcCall("app", method, args, handleId);
    if (res && typeof res === "object" && res.__cuaUpdatedWindow) {
      currentWindow = res.__cuaUpdatedWindow;
      return res.value;
    }
    return res;
  };

  return {
    get window() {
      return currentWindow;
    },
    get windowId() {
      return currentWindow.id;
    },
    activate: (...args) => callApp("activate", ...args),
    getAXState: (...args) => callApp("getAXState", ...args),
    getScreenshot: (...args) => callApp("getScreenshot", ...args),
    getAXStateAndScreenshot: (...args) => callApp("getAXStateAndScreenshot", ...args),
    click: (...args) => callApp("click", ...args),
    drag: (...args) => callApp("drag", ...args),
    scroll: (...args) => callApp("scroll", ...args),
    typeText: (...args) => callApp("typeText", ...args),
    paste: (...args) => callApp("paste", ...args),
    pressKey: (...args) => callApp("pressKey", ...args),
    setValue: (...args) => callApp("setValue", ...args),
    performSecondaryAction: (...args) => callApp("performSecondaryAction", ...args),
  };
}

const skyProxy = {
  target: process.platform === "darwin" ? "mac" : "windows",
  list_windows: (...args) => rpcCall("sky", "list_windows", args),
  list_apps: (...args) => rpcCall("sky", "list_apps", args),
  get_window: (...args) => rpcCall("sky", "get_window", args),
  launch_app: (...args) => rpcCall("sky", "launch_app", args),
  activate_window: (...args) => rpcCall("sky", "activate_window", args),
  get_window_state: (...args) => rpcCall("sky", "get_window_state", args),
  click: (...args) => rpcCall("sky", "click", args),
  drag: (...args) => rpcCall("sky", "drag", args),
  scroll: (...args) => rpcCall("sky", "scroll", args),
  press_key: (...args) => rpcCall("sky", "press_key", args),
  type_text: (...args) => rpcCall("sky", "type_text", args),
  paste: (...args) => rpcCall("sky", "paste", args),
  set_value: (...args) => rpcCall("sky", "set_value", args),
  perform_secondary_action: (...args) => rpcCall("sky", "perform_secondary_action", args),
};

const cuaProxy = {
  computer: skyProxy,
  listWindows: (...args) => rpcCall("cua", "listWindows", args),
  listApps: (...args) => rpcCall("cua", "listApps", args),
  getState: (...args) => rpcCall("cua", "getState", args),
  launchApp: (...args) => rpcCall("cua", "launchApp", args),
  openApp: async (...args) => {
    const res = await rpcCall("cua", "openApp", args);
    return res && res.__cuaAppHandle ? wrapAppHandle(res) : res;
  },
  getApp: async (...args) => {
    const res = await rpcCall("cua", "getApp", args);
    return res && res.__cuaAppHandle ? wrapAppHandle(res) : res;
  },
};

const replIo = {
  write(value) {
    if (activeExecId == null) return;
    process.send({
      type: "io",
      execId: activeExecId,
      kind: "text",
      value: formatArg(value),
    });
  },
  emitImage(image, mimeType = "image/png") {
    if (activeExecId == null) return;
    let payload = image;
    if (image instanceof Uint8Array) {
      payload = Buffer.from(image).toString("base64");
    } else if (image && typeof image === "object" && image.bytes instanceof Uint8Array) {
      payload = {
        base64: Buffer.from(image.bytes).toString("base64"),
        mimeType: image.mimeType || mimeType,
      };
    }
    process.send({
      type: "io",
      execId: activeExecId,
      kind: "image",
      value: payload,
      mimeType,
    });
  },
};

const safeConsole = {
  log: (...args) => replIo.write(args.map(formatArg).join(" ")),
  info: (...args) => replIo.write(args.map(formatArg).join(" ")),
  warn: (...args) => replIo.write("[warn] " + args.map(formatArg).join(" ")),
  error: (...args) => replIo.write("[error] " + args.map(formatArg).join(" ")),
};

const sleep = (ms) =>
  new Promise((resolve) => setTimeout(resolve, Math.min(Math.max(0, Number(ms) || 0), 10000)));

const sandbox = {
  cua: cuaProxy,
  sky: skyProxy,
  repl: replIo,
  nodeRepl: replIo,
  console: safeConsole,
  sleep,
  setTimeout,
  clearTimeout,
  URL,
  Uint8Array,
  TextEncoder,
  TextDecoder,
};
sandbox.globalThis = sandbox;

const vmContext = vm.createContext(sandbox, {
  codeGeneration: { strings: false, wasm: false },
});

process.on("message", async (msg) => {
  if (!msg || typeof msg !== "object") return;

  if (msg.type === "rpc_result") {
    const entry = pendingCalls.get(msg.callId);
    if (!entry) return;
    pendingCalls.delete(msg.callId);
    if (msg.error) {
      entry.reject(new Error(msg.error));
    } else {
      entry.resolve(msg.result);
    }
    return;
  }

  if (msg.type === "exec") {
    const { execId, code } = msg;
    activeExecId = execId;
    try {
      const { wrapped } = transformForPersistentRepl(code);
      const script = new vm.Script(wrapped, { filename: "cua_repl.js" });
      const promise = script.runInContext(vmContext, { timeout: 10000 });
      const returnValue = await promise;
      const formattedReturn = returnValue !== undefined ? formatArg(returnValue) : undefined;
      process.send({ type: "exec_done", execId, ok: true, formattedReturn });
    } catch (err) {
      process.send({
        type: "exec_done",
        execId,
        ok: false,
        error: err?.message || String(err),
      });
    } finally {
      if (activeExecId === execId) {
        activeExecId = null;
      }
    }
  }
});

// Signal parent that sandboxed worker is ready
process.send({ type: "ready" });
