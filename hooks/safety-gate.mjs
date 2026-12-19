// Cross-platform PreToolUse safety gate for Antigravity Computer Use tools (Item 9).
// Reads camelCase Antigravity hook JSON on stdin, unwraps both MCP wrapper payloads
// (`mcp_tool` / `call_mcp_tool` with `{ ServerName, ToolName, Arguments }`) and direct
// `cua_*` payloads, fails CLOSED on empty/invalid JSON, and emits protojson decision on stdout.

const BLOCKED_APPS = new Set([
  // Windows terminals, script hosts & system tools
  "cmd",
  "cmd.exe",
  "command prompt",
  "powershell",
  "powershell.exe",
  "powershell_ise",
  "powershell_ise.exe",
  "windows powershell",
  "pwsh",
  "pwsh.exe",
  "windowsterminal",
  "windows terminal",
  "wt",
  "wt.exe",
  "wsl",
  "wsl.exe",
  "bash",
  "bash.exe",
  "git bash",
  "git-bash",
  "conhost",
  "wscript",
  "wscript.exe",
  "cscript",
  "cscript.exe",
  "mshta",
  "mshta.exe",
  "regedit",
  "regedit.exe",
  "registry editor",
  "sechealthui",

  // macOS terminals & security tools
  "terminal",
  "terminal.app",
  "com.apple.terminal",
  "iterm",
  "iterm2",
  "iterm.app",
  "com.googlecode.iterm2",
  "warp",
  "warp.app",
  "ghostty",
  "ghostty.app",
  "alacritty",
  "kitty",
  "wezterm",
  "keychain access",
  "com.apple.keychainaccess",
  "passwords",
  "com.apple.passwords",

  // Password managers
  "1password",
  "bitwarden",
  "keepass",
  "keepassxc",
  "dashlane",
  "lastpass",
  "nordpass",
  "protonpass",
  "enpass",
]);

const BLOCKED_LAUNCH_EXT_RE = /\.(bat|cmd|ps1|psm1|vbs|vbe|js|jse|wsf|wsh|hta|msc|reg|scr|pif|com|command|sh|zsh|bash|scpt|applescript|terminal|workflow)$/i;

const BLOCKED_WIN_MODIFIERS = new Set([
  "win", "windows", "lwin", "rwin", "meta", "meta_l", "meta_r",
  "super", "super_l", "super_r", "cmd", "command", "os", "gui",
]);

const BLOCKED_JS_RE = /\b(child_process|powershell(?:\.exe)?|cmd\.exe|osascript|wscript|cscript|mshta|process\.mainModule|constructor\.constructor)\b/i;

async function readStdin() {
  const chunks = [];
  for await (const chunk of process.stdin) {
    chunks.push(chunk);
  }
  return Buffer.concat(chunks).toString("utf8");
}

function deny(reason) {
  process.stdout.write(JSON.stringify({ decision: "deny", reason }) + "\n");
}

function allow() {
  process.stdout.write(JSON.stringify({ decision: "allow" }) + "\n");
}

function isBlockedKeyChord(keyStr, platform = process.platform) {
  const raw = String(keyStr || "").trim();
  if (!raw) return false;
  const parts = raw
    .split("+")
    .map((p) => p.trim().toLowerCase())
    .filter(Boolean);

  let hasCtrl = false;
  let hasAlt = false;
  let hasShift = false;
  let hasDel = false;
  let hasEsc = false;
  let hasCmd = false;
  let hasSpace = false;

  for (const part of parts) {
    if (platform === "darwin") {
      if (part === "win" || part === "windows" || part === "lwin" || part === "rwin" || part === "os") {
        return true;
      }
      if (part === "cmd" || part === "command" || part === "meta" || part === "super" || part === "super_l" || part === "super_r") {
        hasCmd = true;
      }
    } else if (BLOCKED_WIN_MODIFIERS.has(part)) {
      return true;
    }

    if (part === "ctrl" || part === "control" || part === "control_l" || part === "control_r") hasCtrl = true;
    else if (part === "alt" || part === "alt_l" || part === "alt_r" || part === "option" || part === "opt") hasAlt = true;
    else if (part === "shift" || part === "shift_l" || part === "shift_r") hasShift = true;
    else if (part === "del" || part === "delete") hasDel = true;
    else if (part === "esc" || part === "escape") hasEsc = true;
    else if (part === "space") hasSpace = true;
  }

  if (platform === "darwin") {
    if (hasCmd && hasSpace) return true; // Spotlight
    if (hasCmd && hasAlt && hasEsc) return true; // Force Quit
    return false;
  }

  if (hasCtrl && hasAlt && hasDel) return true;
  if (hasCtrl && hasShift && hasEsc) return true;
  return false;
}

function isBlockedAppSpec(appStr) {
  const app = String(appStr || "").trim().replace(/^["']|["']$/g, "");
  if (!app) return false;
  if (BLOCKED_LAUNCH_EXT_RE.test(app)) return true;

  const lower = app.toLowerCase();
  const base = lower.split(/[\\/]/).pop() || "";
  const stripped = base.replace(/\.(exe|app|lnk)$/i, "");

  return (
    BLOCKED_APPS.has(lower) ||
    BLOCKED_APPS.has(base) ||
    BLOCKED_APPS.has(stripped)
  );
}

// Extract string literal arguments passed specifically to pressKey(...), press_key({ key: ... }),
// launchApp(...), launch_app(...), or openApp(...) inside cua_js code so harmless identifiers
// like `const win = ...` are NEVER falsely flagged while `app.pressKey("Win+r")` IS caught!
function extractCallStringArgs(code, fnNames, objKeyName = null) {
  const found = [];
  const fnAlternation = fnNames.join("|");

  // Direct string arg: pressKey("Win+r") / pressKey('Win+r') / pressKey(`Win+r`)
  const directRe = new RegExp(`\\b(?:${fnAlternation})\\s*\\(\\s*(["'\`])((?:\\\\.|(?!\\1)[^\\\\])*)\\1`, "g");
  let m;
  while ((m = directRe.exec(code)) !== null) {
    found.push(m[2]);
  }

  // Object-property string arg: press_key({ ..., key: "Win+r" })
  if (objKeyName) {
    const objRe = new RegExp(
      `\\b(?:${fnAlternation})\\s*\\(\\s*\\{[^}]*\\b${objKeyName}\\s*:\\s*(["'\`])((?:\\\\.|(?!\\1)[^\\\\])*)\\1`,
      "g"
    );
    while ((m = objRe.exec(code)) !== null) {
      found.push(m[2]);
    }
  }

  return found;
}

// Unwrap both Antigravity's wrapped MCP call shape ({ ServerName, ToolName, Arguments })
// and direct flat tool calls ({ name: "cua_*", args: { ... } }).
function unwrapToolCall(payload) {
  const tc = payload?.toolCall;
  if (!tc || typeof tc !== "object") {
    return { error: "Missing toolCall object in PreToolUse hook payload." };
  }

  const outerName = String(tc.name || "");
  const outerArgs = tc.args && typeof tc.args === "object" ? tc.args : {};

  // Wrapped MCP call (`call_mcp_tool` / `mcp_tool`)
  const serverName = outerArgs.ServerName ?? outerArgs.serverName ?? outerArgs.server_name;
  const innerToolName = outerArgs.ToolName ?? outerArgs.toolName ?? outerArgs.tool_name;
  if (serverName !== undefined || innerToolName !== undefined) {
    const sName = String(serverName || "").toLowerCase();
    const tName = String(innerToolName || "");
    const isCuaTarget =
      sName.includes("computer-use") ||
      sName.includes("cua") ||
      tName.startsWith("cua_");

    if (!isCuaTarget) {
      return { irrelevant: true };
    }

    let innerArgs = outerArgs.Arguments ?? outerArgs.arguments ?? {};
    if (typeof innerArgs === "string") {
      try {
        innerArgs = JSON.parse(innerArgs);
      } catch {
        return { error: "Could not parse JSON string in MCP tool Arguments." };
      }
    }
    if (!innerArgs || typeof innerArgs !== "object") {
      return { error: "Invalid MCP tool Arguments object." };
    }
    return { toolName: tName, args: innerArgs };
  }

  // Direct flat tool call
  if (!outerName.includes("cua_")) {
    return { irrelevant: true };
  }

  return { toolName: outerName, args: outerArgs };
}

try {
  const raw = await readStdin();
  if (!raw.trim()) {
    deny("Computer Use safety gate received an empty payload (failing closed).");
    process.exit(0);
  }

  let payload;
  try {
    payload = JSON.parse(raw);
  } catch {
    deny("Computer Use safety gate could not parse hook JSON payload (failing closed).");
    process.exit(0);
  }

  const unwrapped = unwrapToolCall(payload);
  if (unwrapped.error) {
    deny(`Computer Use safety gate rejected malformed payload: ${unwrapped.error}`);
    process.exit(0);
  }
  if (unwrapped.irrelevant) {
    allow();
    process.exit(0);
  }

  const { toolName, args } = unwrapped;

  if (toolName.includes("cua_press_key")) {
    const key = String(args.key || "");
    if (isBlockedKeyChord(key)) {
      deny(`Blocked key chord '${key}': restricted OS/system shortcuts are forbidden by Computer Use safety policy.`);
      process.exit(0);
    }
  }

  if (toolName.includes("cua_launch_app")) {
    const app = String(args.app || "");
    if (isBlockedAppSpec(app)) {
      deny(`Blocked app launch '${app}': Terminals, script files, keychains, registry editors, and password managers cannot be automated via Computer Use.`);
      process.exit(0);
    }
  }

  if (toolName.includes("cua_js")) {
    const code = String(args.code || "");
    if (BLOCKED_JS_RE.test(code)) {
      deny("Blocked script inside cua_js: Embedding shell commands, PowerShell, osascript, or process escapes inside Computer Use JS is forbidden.");
      process.exit(0);
    }

    const keys = extractCallStringArgs(code, ["pressKey", "press_key"], "key");
    for (const key of keys) {
      if (isBlockedKeyChord(key)) {
        deny(`Blocked OS/system key shortcut '${key}' inside cua_js.`);
        process.exit(0);
      }
    }

    const apps = extractCallStringArgs(code, ["launchApp", "launch_app", "openApp"], "app");
    for (const app of apps) {
      if (isBlockedAppSpec(app)) {
        deny(`Blocked app launch '${app}' inside cua_js.`);
        process.exit(0);
      }
    }
  }

  allow();
} catch (err) {
  deny(`Computer Use safety gate encountered an unexpected error (failing closed): ${err?.message || err}`);
}
