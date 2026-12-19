import vm from "node:vm";
import { OutputCollector } from "./cua-api.mjs";

const FORBIDDEN_CODE_PATTERNS = [
  { re: /\bchild_process\b/i, msg: "Spawning shell/child processes inside cua_js is blocked by safety policy." },
  { re: /\bpowershell(?:\.exe)?\b/i, msg: "Embedding PowerShell commands inside cua_js is blocked by safety policy." },
  { re: /\bcmd\.exe\b/i, msg: "Embedding cmd.exe commands inside cua_js is blocked by safety policy." },
  { re: /\bprocess\.mainModule\b|\bconstructor\.constructor\b/i, msg: "Sandbox escape patterns are blocked inside cua_js." },
];

// Rewrite top-level `let`/`const`/`var` declarations into `globalThis.<name> = ...`
// even when multiple statements share one line (e.g. `let a = 1; let b = 2;`),
// while leaving declarations inside `{ ... }`, `( ... )`, strings, and comments untouched.
function hoistTopLevelBindings(code) {
  let out = "";
  let i = 0;
  const n = code.length;
  let braceDepth = 0;
  let parenDepth = 0;
  let bracketDepth = 0;
  let atStatementStart = true;

  while (i < n) {
    const ch = code[i];
    const next = code[i + 1];

    // Skip single-line comments
    if (ch === "/" && next === "/") {
      const start = i;
      i += 2;
      while (i < n && code[i] !== "\n") i++;
      out += code.slice(start, i);
      continue;
    }

    // Skip block comments
    if (ch === "/" && next === "*") {
      const start = i;
      i += 2;
      while (i < n && !(code[i] === "*" && code[i + 1] === "/")) i++;
      i = Math.min(n, i + 2);
      out += code.slice(start, i);
      continue;
    }

    // Skip string & template literals
    if (ch === "'" || ch === '"' || ch === "`") {
      const quote = ch;
      const start = i++;
      while (i < n) {
        if (code[i] === "\\") {
          i += 2;
          continue;
        }
        if (code[i] === quote) {
          i++;
          break;
        }
        i++;
      }
      out += code.slice(start, i);
      atStatementStart = false;
      continue;
    }

    if (braceDepth === 0 && parenDepth === 0 && bracketDepth === 0 && atStatementStart) {
      // Match `let|const|var <ident> =`
      const slice = code.slice(i);
      const m = /^(?:let|const|var)\s+([A-Za-z_$][\w$]*)\s*=(?!=)/.exec(slice);
      if (m) {
        out += `globalThis.${m[1]} =`;
        i += m[0].length;
        atStatementStart = false;
        continue;
      }

      // Match simple top-level object destructuring `const { a, b } =`
      const dm = /^(?:let|const|var)\s*\{\s*([A-Za-z_$\w,\s]+)\s*\}\s*=(?!=)/.exec(slice);
      if (dm) {
        const props = dm[1]
          .split(",")
          .map((p) => p.trim())
          .filter((p) => /^[A-Za-z_$][\w$]*$/.test(p));
        if (props.length > 0) {
          out += `({ ${props.map((p) => `${p}: globalThis.${p}`).join(", ")} } =`;
          // Wrap until end of statement? Simpler: only rewrite simple single-ident, or skip complex destructuring if semicolon-ambiguous.
          // Actually avoid unbalanced parens by only rewriting single-ident cleanly unless on its own line!
          out = out.slice(0, out.length - `({ ${props.map((p) => `${p}: globalThis.${p}`).join(", ")} } =`.length);
        }
      }
    }

    if (ch === "{") {
      braceDepth++;
      atStatementStart = false;
    } else if (ch === "}") {
      braceDepth = Math.max(0, braceDepth - 1);
      if (braceDepth === 0 && parenDepth === 0 && bracketDepth === 0) atStatementStart = true;
    } else if (ch === "(") {
      parenDepth++;
      atStatementStart = false;
    } else if (ch === ")") {
      parenDepth = Math.max(0, parenDepth - 1);
    } else if (ch === "[") {
      bracketDepth++;
      atStatementStart = false;
    } else if (ch === "]") {
      bracketDepth = Math.max(0, bracketDepth - 1);
    } else if ((ch === ";" || ch === "\n") && braceDepth === 0 && parenDepth === 0 && bracketDepth === 0) {
      atStatementStart = true;
    } else if (!/\s/.test(ch)) {
      atStatementStart = false;
    }

    out += ch;
    i++;
  }

  return out;
}

export class PersistentJsRepl {
  constructor(engine) {
    this.engine = engine;
    this.context = null;
    this._activeCollector = null;
    this.reset();
  }

  reset() {
    const self = this;
    const cua = this.engine.createCuaApi();
    const sky = this.engine.createSkyApi();

    const replIo = {
      write(value) {
        if (self._activeCollector) {
          self._activeCollector.writeText(value);
        }
      },
      emitImage(image, mimeType = "image/png") {
        if (self._activeCollector) {
          self._activeCollector.emitImage(image, mimeType);
        }
      },
    };

    const safeConsole = {
      log: (...args) => replIo.write(args.map(formatArg).join(" ")),
      info: (...args) => replIo.write(args.map(formatArg).join(" ")),
      warn: (...args) => replIo.write("[warn] " + args.map(formatArg).join(" ")),
      error: (...args) => replIo.write("[error] " + args.map(formatArg).join(" ")),
    };

    const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, Math.min(Math.max(0, Number(ms) || 0), 10000)));

    const sandbox = {
      cua,
      sky,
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

    this.context = vm.createContext(sandbox, {
      codeGeneration: { strings: false, wasm: false },
    });
  }

  async execute(code, timeoutMs = 45000) {
    if (typeof code !== "string" || !code.trim()) {
      throw new Error("cua_js requires a non-empty JavaScript `code` string.");
    }

    for (const rule of FORBIDDEN_CODE_PATTERNS) {
      if (rule.re.test(code)) {
        throw new Error(`SAFETY_DENY: ${rule.msg}`);
      }
    }

    const collector = new OutputCollector();
    this._activeCollector = collector;

    const hoisted = hoistTopLevelBindings(code);
    // Wrap in async IIFE so top-level await works cleanly
    const wrapped = `(async () => {\n${hoisted}\n})()`;

    try {
      const returnValue = await this.engine.withCollector(collector, async () => {
        const script = new vm.Script(wrapped, { filename: "cua_repl.js" });
        const promise = script.runInContext(this.context, { timeout: 10000 });
        return await withTimeout(promise, timeoutMs, "cua_js execution timed out.");
      });

      if (collector.items.length === 0) {
        if (returnValue !== undefined) {
          collector.writeText(formatArg(returnValue));
        } else {
          collector.writeText("OK (completed with no output).");
        }
      }

      return collector.items;
    } finally {
      this._activeCollector = null;
    }
  }
}

function formatArg(val) {
  if (typeof val === "string") return val;
  if (val === undefined) return "undefined";
  try {
    return JSON.stringify(val, null, 2);
  } catch {
    return String(val);
  }
}

function withTimeout(promise, ms, msg) {
  let timer;
  return Promise.race([
    Promise.resolve(promise),
    new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error(msg)), ms);
    }),
  ]).finally(() => clearTimeout(timer));
}
