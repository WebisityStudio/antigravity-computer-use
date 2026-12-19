// Cross-platform PreToolUse safety gate for Antigravity Computer Use tools.
// Reads camelCase Antigravity hook JSON on stdin and emits protojson decision on stdout.

const BLOCKED_APPS = new Set([
  // Windows terminals & system tools
  "cmd",
  "cmd.exe",
  "powershell",
  "powershell.exe",
  "pwsh",
  "pwsh.exe",
  "windowsterminal",
  "wt",
  "wt.exe",
  "conhost",
  "regedit",
  "regedit.exe",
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

const BLOCKED_WIN_KEY_RE = /(?:^|[+\s])(win|windows|lwin|rwin|meta|meta_l|meta_r|super|super_l|super_r|cmd|command|os)(?:$|[+\s])/i;
const BLOCKED_MAC_KEY_RE = /(?:^|[+\s])(win|windows|lwin|rwin|os)(?:$|[+\s])|((?:cmd|command|meta|super)[^'"]*\+[^'"]*space)/i;
const BLOCKED_JS_RE = /\b(child_process|powershell(?:\.exe)?|cmd\.exe|osascript|wscript|cscript|process\.mainModule|constructor\.constructor)\b/i;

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

function isBlockedKeyChord(keyStr) {
  if (process.platform === "darwin") {
    return BLOCKED_MAC_KEY_RE.test(keyStr);
  }
  return BLOCKED_WIN_KEY_RE.test(keyStr);
}

try {
  const raw = await readStdin();
  if (!raw.trim()) {
    allow();
    process.exit(0);
  }

  const payload = JSON.parse(raw);
  const toolName = String(payload?.toolCall?.name || "");
  const args = payload?.toolCall?.args || {};

  if (toolName.includes("cua_press_key")) {
    const key = String(args.key || "");
    if (isBlockedKeyChord(key)) {
      deny(`Blocked key chord '${key}': restricted OS/system shortcuts are forbidden by Computer Use safety policy.`);
      process.exit(0);
    }
  }

  if (toolName.includes("cua_launch_app")) {
    const app = String(args.app || "").trim().replace(/^["']|["']$/g, "");
    const base = app.split(/[\\/]/).pop()?.toLowerCase() || "";
    const stripped = base.replace(/\.(exe|app)$/i, "");
    if (BLOCKED_APPS.has(base) || BLOCKED_APPS.has(stripped)) {
      deny(`Blocked app launch '${app}': Terminals, keychains, registry editors, and password managers cannot be automated via Computer Use.`);
      process.exit(0);
    }
  }

  if (toolName.includes("cua_js")) {
    const code = String(args.code || "");
    if (BLOCKED_JS_RE.test(code)) {
      deny("Blocked script inside cua_js: Embedding shell commands, PowerShell, osascript, or process escapes inside Computer Use JS is forbidden.");
      process.exit(0);
    }
    if (/pressKey|press_key/.test(code) && isBlockedKeyChord(code)) {
      deny("Blocked OS/system key shortcut inside cua_js.");
      process.exit(0);
    }
  }

  allow();
} catch {
  allow();
}
