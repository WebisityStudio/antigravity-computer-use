# Computer Use API Reference (Windows & macOS)

## 1. Persistent JS REPL (`cua_js`, `cua_reset`, `cua_turn_ended`)

Preloaded globals inside `cua_js`:
- `cua` — high-level cross-platform desktop API (`cua.computer.target` is `"windows"` or `"mac"`)
- `sky` — low-level window API (mirrors `cua.computer`)
- `repl` / `nodeRepl` — `{ write(value), emitImage(base64OrBytes, mimeType?) }`
- `sleep(ms)` — bounded async wait (max 10s; rarely needed since actions settle automatically)

Top-level `let`/`const`/`var` (including uninitialized `let a;` and destructuring), `function`, and `class` declarations automatically persist across consecutive `cua_js` calls (or store on `globalThis`).

```ts
type Vec2 = [x: number, y: number];

interface WindowInfo {
  id: number;
  app: string;
  processName: string;
  pid: number;
  title: string;
  className: string;
  bounds: { x: number; y: number; width: number; height: number };
  isMinimized: boolean;
  isForeground: boolean;
  dpiScale: number;
}

interface AppInfo {
  id: string;
  displayName: string;
  isRunning: boolean;
  windows: WindowInfo[];
}

interface ScreenshotRegion {
  id: string;
  zIndex: number;
  originX: number;
  originY: number;
  width: number;        // image width in pixels (coordinate space for x/y)
  height: number;       // image height in pixels (coordinate space for x/y)
  captureWidth: number; // physical (Windows) or logical (macOS) window width
  captureHeight: number;
  windowId: number;
  title?: string;
  mimeType: "image/jpeg" | "image/png";
  base64: string;
  warning?: string;
}

interface AppHandle {
  readonly window: WindowInfo;
  readonly windowId: number;

  activate(opts?: { force?: boolean; foreground?: boolean }): Promise<WindowInfo>;
  getAXState(opts?: { disableDiffing?: boolean; emit?: boolean }): Promise<string>;
  getScreenshot(opts?: { maxWidth?: number; format?: "jpeg" | "png"; quality?: number; emit?: boolean }): Promise<ScreenshotRegion[]>;
  getAXStateAndScreenshot(opts?: {
    disableDiffing?: boolean;
    maxWidth?: number;
    format?: "jpeg" | "png";
    quality?: number;
    emit?: boolean;
  }): Promise<{
    window: WindowInfo;
    state: string;
    accessibility: object | null;
    screenshots: ScreenshotRegion[];
  }>;

  click(
    target: number | Vec2,
    opts?: { mouseButton?: "left" | "right" | "middle"; clickCount?: number; screenshotId?: string; foreground?: boolean; restoreFocus?: boolean }
  ): Promise<{ ok: true; screenX?: number; screenY?: number; mode?: string; background?: boolean }>;

  drag(
    from: Vec2,
    to: Vec2,
    opts?: { mouseButton?: "left" | "right" | "middle"; screenshotId?: string; foreground?: boolean; restoreFocus?: boolean }
  ): Promise<{ ok: true; background?: boolean }>;

  scroll(
    target: number | Vec2,
    direction: "up" | "down" | "left" | "right" | "u" | "d" | "l" | "r",
    amount?: number | { pixels?: number; notches?: number; pages?: number; screenshotId?: string; foreground?: boolean; restoreFocus?: boolean }
  ): Promise<{ ok: true; background?: boolean }>;

  typeText(text: string, opts?: { foreground?: boolean; restoreFocus?: boolean }): Promise<{ ok: true; background?: boolean }>;
  paste(text: string, opts?: { format?: "text" | "html"; foreground?: boolean; restoreFocus?: boolean }): Promise<{ ok: true; background?: boolean }>;
  pressKey(key: string, opts?: { foreground?: boolean; restoreFocus?: boolean }): Promise<{ ok: true; background?: boolean }>;
  setValue(elementIndex: number, value: string, opts?: { foreground?: boolean; restoreFocus?: boolean }): Promise<{ ok: true; usedPattern: boolean; background?: boolean }>;
  performSecondaryAction(elementIndex: number, action: string): Promise<{ ok: true; background?: boolean }>;
}

declare const cua: {
  getState(opts?: { emit?: boolean }): Promise<{ windows: WindowInfo[] }>;
  listWindows(opts?: { emit?: boolean }): Promise<WindowInfo[]>;
  listApps(opts?: { emit?: boolean }): Promise<AppInfo[]>;
  launchApp(app: string | { app: string }): Promise<WindowInfo[]>;
  openApp(
    nameOrSpec: string,
    opts?: { foreground?: boolean; activate?: boolean; maxWaitMs?: number; screenshot?: boolean; autoScreenshot?: boolean; maxWidth?: number }
  ): Promise<AppHandle>;
  getApp(
    target: { windowId: number } | number | string,
    opts?: { emit?: boolean; emitInitialState?: boolean; screenshot?: boolean; autoScreenshot?: boolean; maxWidth?: number }
  ): Promise<AppHandle>;
  computer: typeof sky;
};
```

### Supported Secondary Actions (`performSecondaryAction` / `cua_perform_action`)
Case-insensitive: `Invoke`, `Toggle`, `Expand`, `Collapse`, `Select`, `ShowMenu` (macOS), `Confirm`, `Cancel`, `Increment`, `Decrement`, `Scroll Up`, `Scroll Down`, `Scroll Left`, `Scroll Right`, `Page Up`, `Page Down`, `Focus`, `Raise`.

### Key Names (`pressKey` / `cua_press_key`)
Use `+`-separated chords with X11 keysyms or standard aliases:
- Modifiers: `Control_L` / `Ctrl`, `Shift_L` / `Shift`, `Alt_L` / `Alt` / `Option`, and on macOS `Command` / `Cmd` (restricted system shortcuts such as `Win+...` on Windows and `Command+Space` / `Command+Option+Escape` on macOS are blocked)
- Controls: `Return` / `Enter`, `Tab`, `space`, `BackSpace`, `Escape`, `Delete`, `Home`, `End`, `Page_Up`, `Page_Down`, `Up`, `Down`, `Left`, `Right`
- Function & Numpad: `F1`–`F12`, `KP_0`–`KP_9` / `Numpad_0`–`Numpad_9`, `KP_Add`, `KP_Subtract`, `KP_Multiply`, `KP_Divide`, `KP_Decimal`, `KP_Enter`

---

## 2. Discrete MCP Tools

| Tool | Purpose |
| :--- | :--- |
| `cua_list_windows` | List open targetable desktop windows |
| `cua_list_apps` | List running apps + discoverable installed apps |
| `cua_launch_app` | Launch an app by name, bundle ID, `.lnk`, or path |
| `cua_activate_window` | Prepare a window in background (default), or bring it to foreground when `force: true` |
| `cua_get_window_state` | Capture screenshot(s) and/or indexed AX tree (with diffing) |
| `cua_click` | Click `element_index` or `(x, y)` (optional `screenshotId`, `mouse_button`, `click_count`) |
| `cua_type_text` | Type literal Unicode text at current focus |
| `cua_paste` | Paste plain text or HTML via clipboard (`Ctrl+V` / `Cmd+V`) |
| `cua_press_key` | Press a key or `+`-separated chord |
| `cua_scroll` | Scroll at `element_index` or `(x, y)` with `scrollX`/`scrollY` |
| `cua_drag` | Smooth drag from `(from_x, from_y)` to `(to_x, to_y)` |
| `cua_set_value` | Replace editable element text via UIA `ValuePattern` / macOS `AXValue` |
| `cua_perform_action` | Run Accessibility secondary action (`Invoke`, `Expand`, `Toggle`, etc.) |
| `cua_js` | Execute stateful JavaScript in the persistent `cua` REPL |
| `cua_reset` | Clear JS REPL bindings and AX diff baselines |
| `cua_turn_ended` | Hide overlay and disarm Esc hook (user Esc cancellation resets only on Stop hook) |
