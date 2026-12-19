# Antigravity Computer Use (Windows & macOS)

Native **Windows** and **macOS** desktop Computer Use plugin & hybrid MCP server for **Google Antigravity** (and any MCP-compatible AI client).

Gives AI agents the ability to visually inspect and operate **arbitrary native desktop applications** using OS accessibility trees, per-window screenshots (even when occluded), native input injection, a persistent JavaScript REPL for batched multi-step workflows, a floating `"Esc to cancel"` status overlay, and multi-layer safety guardrails — with **zero external npm or NuGet/SPM dependencies**.

---

## Architecture

```text
Antigravity / MCP Client
   │  • desktop-operator subagent (runs on `flash` for ~1s GUI steps)
   │  • Skills + Rules + PreToolUse safety gate + Stop cleanup hook
   ▼
Hybrid Node.js MCP Server  (server/mcp-server.mjs — pure Node 20+ ESM)
   │  • Persistent JS REPL (`cua_js`, `cua_reset`, `cua_turn_ended`)
   │    - Preloaded `cua` + `sky` APIs, top-level variable persistence
   │    - One-step `cua.openApp()`, auto-screenshot on sparse Electron UIA trees
   │    - Token-efficient Accessibility Tree diffing (`ax-diff.mjs`)
   │  • 13 Discrete Atomic MCP Tools (`cua_list_windows`, `cua_click`, ...)
   ▼
Native OS Engine (stdio JSON-RPC 2.0 + local control pipe/socket)
   ├── Windows: WinCuaHelper.exe (C# / .NET 8)
   │     • Windows UI Automation (Win32, WPF, Electron, UWP/MSIX)
   │     • PrintWindow (PW_RENDERFULLCONTENT) + adaptive JPEG capture
   │     • Win32 SendInput (multi-monitor virtual desktop, hit-test protected)
   │     • Click-through WPF floating pill + target highlight + WH_KEYBOARD_LL Esc hook
   │
   └── macOS: MacCuaHelper (Swift / SwiftPM)
         • macOS Accessibility API (AXUIElement) + App/Bundle discovery
         • ScreenCaptureKit (macOS 14+) + screencapture fallback, adaptive JPEG
         • CGEvent input injection (tagged so injected Esc never trips kill-switch)
         • Click-through AppKit floating pill + target highlight + CGEventTap Esc hook
```

---

## Quick Install

### Windows (Windows 10 / 11 x64)

**Prerequisites:** [Node.js 20+](https://nodejs.org/) and [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/WebisityStudio/antigravity-computer-use.git
cd antigravity-computer-use
.\install.ps1
```

To uninstall:
```powershell
.\uninstall.ps1
```

### macOS (macOS 13+ Apple Silicon or Intel)

**Prerequisites:** [Node.js 20+](https://nodejs.org/) and Xcode Command Line Tools (`xcode-select --install`).

```bash
git clone https://github.com/WebisityStudio/antigravity-computer-use.git
cd antigravity-computer-use
chmod +x install.sh uninstall.sh
./install.sh
```

**One-time macOS permissions:**
1. Open **System Settings → Privacy & Security → Accessibility** and allow **Antigravity** (and/or your terminal / `~/.gemini/config/plugins/computer-use/bin/MacCuaHelper`).
2. Open **System Settings → Privacy & Security → Screen & System Audio Recording** and allow **Antigravity** (and/or your terminal / `MacCuaHelper`).

To uninstall:
```bash
./uninstall.sh
```

---

## Using as a Standalone MCP Server (Any MCP Client)

Even outside Antigravity, you can point any MCP client (Claude Desktop, Cursor, custom agents) directly at `server/mcp-server.mjs` after building the native helper (`install.ps1` / `install.sh` or building inside `native/`):

```json
{
  "mcpServers": {
    "computer-use": {
      "command": "node",
      "args": ["/path/to/antigravity-computer-use/server/mcp-server.mjs"]
    }
  }
}
```

`server/helper-client.mjs` automatically discovers the built Windows (`WinCuaHelper.exe`) or macOS (`MacCuaHelper`) helper, or respects `AGY_CUA_HELPER_PATH`.

---

## MCP Tools Included (`16` Total)

### Persistent JS REPL (Codex-style batching)
- `cua_js` — Run JavaScript in a process-isolated sandboxed worker (`node --permission --disallow-code-generation-from-strings`) with preloaded `cua`, `sky`, `repl.write`, `repl.emitImage`, and `sleep`. Top-level `let`/`const`/`var`/destructuring/`function`/`class` bindings persist across calls, and observation calls automatically emit diffed AX trees and compact JPEG screenshots.
- `cua_reset` — Clear persistent JS bindings and AX diff baselines without closing apps.
- `cua_turn_ended` — Dismiss the floating overlay and disarm the hook (user `Esc` cancellation resets only at turn end via Antigravity's `Stop` hook).

### Discrete Atomic Tools
`cua_list_windows`, `cua_list_apps`, `cua_launch_app`, `cua_activate_window`, `cua_get_window_state`, `cua_click`, `cua_type_text`, `cua_paste`, `cua_press_key`, `cua_scroll`, `cua_drag`, `cua_set_value`, `cua_perform_action`.

### Example `cua_js` Workflow
```js
// 1. Find or launch in background, bind, and inspect in ONE call
let app = await cua.openApp("Calculator");

// 2. Batch deterministic actions + re-observe in ONE call
await app.click(55);
await app.click(43);
await app.click(54);
await app.click(46);
await app.getAXStateAndScreenshot();
```

---

## Safety & User Control

- **Physical `Esc` Kill-Switch:** Pressing physical `Esc` at any time while Computer Use is active immediately cancels execution, flashes `"Computer Use cancelled"`, and blocks further input until the next turn. Agent-injected `Escape` keys do not trip the kill-switch.
- **Floating Indicator Pill & Target Highlight:** Click-through translucent pill (`"Antigravity is using your computer · Esc to cancel"`) plus a subtle highlight frame around the active target window.
- **Hard Native + Hook Denies:** Blocks automating terminals/shells (`WindowsTerminal`, `cmd`, `powershell`, `pwsh`, `Terminal`, `iTerm2`, `Warp`, `Ghostty`), password managers (`1Password`, `Bitwarden`, `KeePassXC`, `Keychain Access`, `Passwords`), UAC/Security/auth prompts, Windows Run dialog, Registry Editor, `Win`/`Meta`/`Super` shortcuts (Windows), and Spotlight/Force Quit/Lock Screen shortcuts (macOS).
- **Sandboxed JS REPL:** `cua_js` runs in a separate Node worker process launched with `--permission --disallow-code-generation-from-strings --allow-fs-read=<serverDir>` — blocking `Function(...)` escapes, `child_process`, filesystem writes, filesystem reads outside the server directory, worker threads, and native addons at the Node runtime boundary, and allowing instant termination (`SIGKILL`) on timeout or cancellation.
- **4-Tier Confirmation Policy:** Bundled in `plugin/skills/computer-use/docs/confirmations.md`.

### Environment Variables
| Variable | Default | Description |
| :--- | :--- | :--- |
| `AGY_CUA_MODE` | `background` | Runs **in the background by default** without stealing focus or moving the user's mouse (UIA/`AXUIElement` patterns + `PrintWindow`/`ScreenCaptureKit` + `PostMessage`/`CGEvent.postToPid`). Set to `foreground` to force foreground input globally, or pass `{ foreground: true }` per call (automatically restores cursor & active window). |
| `AGY_CUA_OVERLAY` | `1` | Set to `0` to disable the floating pill & target border overlay. |
| `AGY_CUA_ALLOW_SELF` | `0` | Set to `1` to allow targeting Antigravity itself (blocked by default). |
| `AGY_CUA_HELPER_PATH` | auto | Override the path to `WinCuaHelper.exe` or `MacCuaHelper`. |

---

## Development & Tests

```bash
npm test
```

## License

[MIT](./LICENSE)
