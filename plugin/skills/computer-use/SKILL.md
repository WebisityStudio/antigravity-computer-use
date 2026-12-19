---
name: computer-use
description: >-
  Control native Windows and macOS desktop applications using Windows UI Automation /
  macOS Accessibility (AXUIElement), compact per-window JPEG screenshots (even when
  occluded), and native input injection via a persistent JavaScript REPL (`cua_js`) or
  discrete MCP tools (`cua_*`). Use this skill whenever the user asks to inspect, test,
  click, type in, or automate a native desktop app.
---

# Desktop Computer Use (Windows & macOS)

Use this skill to inspect and operate **native Windows and macOS desktop apps** via the `computer-use_cua` MCP server.

> **Browser tasks:** Prefer Antigravity's built-in `browser` subagent for web pages and web apps.
> **Speed tip:** For multi-step desktop UI workflows when running on a heavy reasoning model, delegate the UI loop to `invoke_subagent` (`TypeName: "desktop-operator"`, `Model: "flash"`).

## Fast Quick Start (`cua_js`)

Call `call_mcp_tool` directly with `ServerName: "computer-use_cua"`, `ToolName: "cua_js"`, `Arguments: { "title": "...", "code": "..." }`:

1. **Open (or find) + bind + inspect in ONE call (runs in background without stealing focus):**
   ```js
   let app = await cua.openApp("Calculator");
   ```
   - Automatically finds an already-open window or launches the app (supports Start Menu / `.exe` / MSIX Store apps on Windows and `/Applications` / bundle IDs on macOS).
   - Emits the full Accessibility tree, and automatically attaches a compact JPEG screenshot if the tree is sparse (e.g. Electron/Chromium/canvas apps).
2. **Batch deterministic actions + re-observe in ONE call:**
   ```js
   await app.click(5);                  // or [x, y] in screenshot coordinates
   await app.typeText("Hello World");
   await app.getAXState();              // or await app.getScreenshot()
   ```
3. **Inspect screenshots efficiently:** If the image is inlined in the tool response, act immediately; only call `read_file` on an offloaded path if no inline image was included.
4. **No manual cleanup call required** — the plugin's `Stop` hook hides the floating overlay automatically when the turn ends.

## Bundled Reference Docs
- [guidance.md](./docs/guidance.md) — observe-act-refresh loop, AX diffing, coordinates, popups/modals, macOS permissions, recovery.
- [api.md](./docs/api.md) — full `cua` / `sky` API and discrete `cua_*` tool list.
- [confirmations.md](./docs/confirmations.md) — 4-tier confirmation policy for actions with external/destructive side effects.
