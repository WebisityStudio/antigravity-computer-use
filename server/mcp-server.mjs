#!/usr/bin/env node
import { createInterface } from "node:readline";
import { HelperClient } from "./helper-client.mjs";
import { AxTreeDiffer } from "./ax-diff.mjs";
import { ComputerUseEngine, OutputCollector } from "./cua-api.mjs";
import { PersistentJsRepl } from "./repl-runtime.mjs";

const SERVER_INFO = {
  name: "antigravity-computer-use",
  version: "1.0.0",
};

const SERVER_INSTRUCTIONS = [
  "Native Windows & macOS desktop automation operating in NON-DISRUPTIVE BACKGROUND MODE by default (UI Automation / Accessibility + occluded per-window screenshots + background message/PID input without stealing focus or hijacking the user's cursor).",
  "Prefer Antigravity's built-in browser subagent for web pages; use Computer Use for native desktop apps.",
  "Do NOT call activate_window or pass { foreground: true } unless a target app (such as a sandboxed canvas/Electron surface) visibly ignores background input.",
  "Always stop immediately if `USER_CANCELLED` (Esc kill-switch), `DESKTOP_LOCKED`, or `PERMISSION_REQUIRED` is reported.",
].join(" ");

const helper = new HelperClient();
const axDiffer = new AxTreeDiffer();
const engine = new ComputerUseEngine(helper, axDiffer);
const repl = new PersistentJsRepl(engine);
const sky = engine.createSkyApi();

const TOOLS = [
  // ---- Persistent JS REPL Tools (Codex-style) ----
  {
    name: "cua_js",
    description:
      "Execute JavaScript in a persistent Computer Use REPL with preloaded `cua` (high-level TinySky-style API), `sky` (low-level Window API), `repl.write(...)`, and `repl.emitImage(...)`. State persists across calls, top-level `await` is supported, and observation calls automatically return diffed accessibility trees and inline screenshots.",
    inputSchema: {
      type: "object",
      properties: {
        title: {
          type: "string",
          description: "Short present-progressive description of this step (e.g. 'Inspecting Notepad window').",
        },
        code: {
          type: "string",
          description:
            "JavaScript to execute. Examples: `await cua.getState();`, `let app = await cua.getApp({ windowId: 12345 });`, `await app.click(4); await app.typeText('Hello'); await app.getAXState();`.",
        },
      },
      required: ["code"],
    },
  },
  {
    name: "cua_reset",
    description:
      "Reset the persistent `cua_js` JavaScript session bindings and AX diff baselines without closing any open Windows apps.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: "cua_turn_ended",
    description:
      "Signal that the current Computer Use turn ended; hides the floating status overlay and resets the Esc cancellation latch.",
    inputSchema: { type: "object", properties: {} },
  },

  // ---- Discrete Atomic MCP Tools ----
  {
    name: "cua_list_windows",
    description: "List currently open, visible, targetable desktop windows with their numeric windowId, processName, title, and bounds.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: "cua_list_apps",
    description: "List running apps (with their open windows) and discoverable installed desktop apps.",
    inputSchema: { type: "object", properties: {} },
  },
  {
    name: "cua_launch_app",
    description: "Launch a desktop app in the background by default (without stealing focus) by name, bundle ID, Start Menu shortcut, or explicit path.",
    inputSchema: {
      type: "object",
      properties: {
        app: { type: "string", description: "App name (e.g. 'Calculator', 'Notes', 'Notepad'), bundle ID, or path." },
        foreground: { type: "boolean", description: "Set true to bring the launched app to the foreground. Default false (background)." },
      },
      required: ["app"],
    },
  },
  {
    name: "cua_activate_window",
    description: "Ensure a window is renderable in background (default), or bring it to the foreground only when `force: true` is passed.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number", description: "Numeric windowId returned by cua_list_windows or cua_list_apps." },
        force: { type: "boolean", description: "Set true to actually bring the window to the foreground. Default false (background-safe)." },
      },
      required: ["windowId"],
    },
  },
  {
    name: "cua_get_window_state",
    description:
      "Capture a window's screenshot(s) (works even when occluded, plus owned popups/dialogs) and/or its indexed Windows UI Automation accessibility tree (with token-saving diffing).",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number", description: "Numeric windowId to inspect." },
        include_screenshot: { type: "boolean", description: "Include window screenshot(s) inline as images. Default true." },
        include_text: { type: "boolean", description: "Include indexed accessibility tree & focused/document text. Default true." },
        disable_diffing: { type: "boolean", description: "If true, emit the full accessibility tree instead of a diff. Default false." },
        max_width: { type: "number", description: "Maximum screenshot width in pixels. Default 1024." },
        format: { type: "string", enum: ["jpeg", "png"], description: "Screenshot format. Default 'jpeg' (fast inline)." },
      },
      required: ["windowId"],
    },
  },
  {
    name: "cua_click",
    description: "Click either an indexed accessibility element (`element_index`) or window-relative `(x, y)` coordinates in a target window.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        element_index: { type: "number", description: "Element index from the latest accessibility tree." },
        x: { type: "number", description: "Window-relative X coordinate (in screenshot pixel coordinates)." },
        y: { type: "number", description: "Window-relative Y coordinate (in screenshot pixel coordinates)." },
        screenshotId: { type: "string", description: "Optional screenshotId when clicking inside a popup/dialog screenshot." },
        mouse_button: { type: "string", enum: ["left", "right", "middle"], description: "Default 'left'." },
        click_count: { type: "number", description: "1 for single click, 2 for double click, 3 for triple click. Default 1." },
        foreground: { type: "boolean", description: "Default false (runs silently in background via UIA/AX/PostMessage/postToPid). Set true only if the app ignores background input." },
        restore_focus: { type: "boolean", description: "When foreground=true, restore the user's cursor and active window afterward. Default true." },
      },
      required: ["windowId"],
    },
  },
  {
    name: "cua_type_text",
    description: "Type literal Unicode text into the currently focused control in a window. Use `cua_press_key` for Enter, Tab, Escape, or shortcuts.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        text: { type: "string" },
        foreground: { type: "boolean", description: "Default false (background). Set true only if app ignores background input." },
        restore_focus: { type: "boolean", description: "When foreground=true, restore user focus afterward. Default true." },
      },
      required: ["windowId", "text"],
    },
  },
  {
    name: "cua_paste",
    description: "Paste text or HTML into the currently focused control via the clipboard (Ctrl+V). Ideal for multiline or formatted text.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        text: { type: "string" },
        format: { type: "string", enum: ["text", "html"], description: "Default 'text'." },
      },
      required: ["windowId", "text"],
    },
  },
  {
    name: "cua_press_key",
    description:
      "Send a key or `+`-separated key chord (e.g. `Return`, `Tab`, `Escape`, `Control_L+s`, `Control_L+Shift_L+p`, `KP_0`). Windows/Meta/Super keys are blocked.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        key: { type: "string" },
        foreground: { type: "boolean", description: "Default false (background). Set true only if app ignores background input." },
        restore_focus: { type: "boolean", description: "When foreground=true, restore user focus afterward. Default true." },
      },
      required: ["windowId", "key"],
    },
  },
  {
    name: "cua_scroll",
    description: "Scroll at an `element_index` or window-relative `(x, y)` coordinate. Positive `scrollY` scrolls down; negative scrolls up.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        element_index: { type: "number" },
        x: { type: "number" },
        y: { type: "number" },
        scrollX: { type: "number", description: "Horizontal scroll delta. Default 0." },
        scrollY: { type: "number", description: "Vertical scroll delta (positive = down, negative = up). Default 360." },
        screenshotId: { type: "string" },
      },
      required: ["windowId"],
    },
  },
  {
    name: "cua_drag",
    description: "Click and smoothly drag from `(from_x, from_y)` to `(to_x, to_y)` in window-relative screenshot coordinates.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        from_x: { type: "number" },
        from_y: { type: "number" },
        to_x: { type: "number" },
        to_y: { type: "number" },
        mouse_button: { type: "string", enum: ["left", "right", "middle"] },
        screenshotId: { type: "string" },
      },
      required: ["windowId", "from_x", "from_y", "to_x", "to_y"],
    },
  },
  {
    name: "cua_set_value",
    description: "Replace the value of an editable UIA element by `element_index` (uses UIA ValuePattern, with Ctrl+A + typing fallback).",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        element_index: { type: "number" },
        value: { type: "string" },
      },
      required: ["windowId", "element_index", "value"],
    },
  },
  {
    name: "cua_perform_action",
    description:
      "Invoke a UIA secondary action on an indexed element: `Invoke`, `Toggle`, `Expand`, `Collapse`, `Select`, `Scroll Up`, `Scroll Down`, `Scroll Left`, `Scroll Right`, `Page Up`, `Page Down`, `Focus`, or `Raise`.",
    inputSchema: {
      type: "object",
      properties: {
        windowId: { type: "number" },
        element_index: { type: "number" },
        action: { type: "string" },
      },
      required: ["windowId", "element_index", "action"],
    },
  },
];

async function handleToolCall(name, args = {}) {
  switch (name) {
    case "cua_js": {
      const content = await repl.execute(args.code);
      return { content };
    }

    case "cua_reset": {
      repl.reset();
      axDiffer.reset();
      return { content: [{ type: "text", text: "Computer Use JS REPL and AX diff state reset." }] };
    }

    case "cua_turn_ended": {
      await helper.request("turn_ended", {});
      return { content: [{ type: "text", text: "Computer Use turn ended; overlay hidden and cancellation state reset." }] };
    }

    case "cua_list_windows": {
      const windows = await sky.list_windows();
      return { content: [{ type: "text", text: JSON.stringify(windows, null, 2) }] };
    }

    case "cua_list_apps": {
      const apps = await sky.list_apps();
      return { content: [{ type: "text", text: JSON.stringify(apps, null, 2) }] };
    }

    case "cua_launch_app": {
      await sky.launch_app({ app: args.app, foreground: args.foreground });
      const windows = await sky.list_windows();
      return {
        content: [
          {
            type: "text",
            text: `Launched '${args.app}'. Current open windows:\n${JSON.stringify(windows, null, 2)}`,
          },
        ],
      };
    }

    case "cua_activate_window": {
      const res = await sky.activate_window({ windowId: args.windowId, force: args.force });
      return { content: [{ type: "text", text: res?.background ? `Prepared window ${args.windowId} in background (pass force=true to bring to foreground).` : `Activated window ${args.windowId}.` }] };
    }

    case "cua_get_window_state": {
      const include_screenshot = args.include_screenshot ?? true;
      const include_text = args.include_text ?? true;
      const disableDiffing = Boolean(args.disable_diffing);
      const collector = new OutputCollector();

      await engine.withCollector(collector, async () => {
        const state = await helper.request("get_window_state", {
          windowId: args.windowId,
          include_screenshot,
          include_text,
          max_width: args.max_width ?? 1024,
          format: args.format ?? "jpeg",
          quality: args.quality ?? 74,
        });
        const w = state.window;
        collector.writeText(`Window [${w.id}] ${w.processName} | "${w.title}" (${w.bounds.width}x${w.bounds.height})`);
        if (include_text && state.accessibility) {
          collector.writeText(axDiffer.format(w.id, state.accessibility, { disableDiffing }));
        }
        if (include_screenshot && state.screenshots?.length) {
          for (const s of state.screenshots) {
            collector.writeText(
              `Screenshot ${s.id} (windowId=${s.windowId}, zIndex=${s.zIndex}, size=${s.width}x${s.height}, origin=${s.originX},${s.originY})`
            );
            collector.emitImage(s.base64, s.mimeType || "image/png");
          }
        }
      });

      return { content: collector.items };
    }

    case "cua_click": {
      const res = await sky.click(args);
      return { content: [{ type: "text", text: `Clicked in window ${args.windowId} (${JSON.stringify(res)}).` }] };
    }

    case "cua_type_text": {
      await sky.type_text(args);
      return { content: [{ type: "text", text: `Typed ${String(args.text || "").length} characters into window ${args.windowId}.` }] };
    }

    case "cua_paste": {
      await sky.paste(args);
      return { content: [{ type: "text", text: `Pasted ${String(args.text || "").length} characters into window ${args.windowId}.` }] };
    }

    case "cua_press_key": {
      await sky.press_key(args);
      return { content: [{ type: "text", text: `Pressed '${args.key}' in window ${args.windowId}.` }] };
    }

    case "cua_scroll": {
      await sky.scroll({
        ...args,
        scrollX: args.scrollX ?? 0,
        scrollY: args.scrollY ?? 360,
      });
      return { content: [{ type: "text", text: `Scrolled in window ${args.windowId}.` }] };
    }

    case "cua_drag": {
      await sky.drag(args);
      return { content: [{ type: "text", text: `Dragged in window ${args.windowId}.` }] };
    }

    case "cua_set_value": {
      const res = await sky.set_value(args);
      return { content: [{ type: "text", text: `Set value on element [${args.element_index}] (${JSON.stringify(res)}).` }] };
    }

    case "cua_perform_action": {
      await sky.perform_secondary_action(args);
      return { content: [{ type: "text", text: `Performed '${args.action}' on element [${args.element_index}].` }] };
    }

    default:
      throw new Error(`Unknown MCP tool '${name}'.`);
  }
}

// ---- Spec-compliant MCP stdio JSON-RPC 2.0 loop ----

function sendMessage(msg) {
  process.stdout.write(JSON.stringify(msg) + "\n");
}

function sendResult(id, result) {
  sendMessage({ jsonrpc: "2.0", id, result });
}

function sendError(id, code, message) {
  sendMessage({ jsonrpc: "2.0", id, error: { code, message } });
}

const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });
let requestChain = Promise.resolve();

async function handleLine(line) {
  if (!line.trim()) return;
  let req;
  try {
    req = JSON.parse(line);
  } catch (err) {
    process.stderr.write(`[mcp-server] Invalid JSON: ${err.message}\n`);
    return;
  }

  const { id, method, params } = req;

  // Notifications have no id
  if (id === undefined || id === null) {
    if (method === "notifications/cancelled") {
      await helper.request("turn_ended", {}, 1000).catch(() => {});
    }
    return;
  }

  try {
    switch (method) {
      case "initialize": {
        const clientVersion = params?.protocolVersion || "2024-11-05";
        sendResult(id, {
          protocolVersion: clientVersion,
          capabilities: {
            tools: { listChanged: false },
          },
          serverInfo: SERVER_INFO,
          instructions: SERVER_INSTRUCTIONS,
        });
        break;
      }

      case "ping": {
        sendResult(id, {});
        break;
      }

      case "tools/list": {
        sendResult(id, { tools: TOOLS });
        break;
      }

      case "tools/call": {
        const toolName = params?.name;
        const toolArgs = params?.arguments || {};
        try {
          const result = await handleToolCall(toolName, toolArgs);
          sendResult(id, result);
        } catch (err) {
          sendResult(id, {
            isError: true,
            content: [{ type: "text", text: `Error: ${err?.message || String(err)}` }],
          });
        }
        break;
      }

      default:
        sendError(id, -32601, `Method not found: ${method}`);
    }
  } catch (err) {
    sendError(id, -32603, err?.message || String(err));
  }
}

rl.on("line", (line) => {
  requestChain = requestChain.then(() => handleLine(line)).catch((err) => {
    process.stderr.write(`[mcp-server] Unhandled error: ${err?.stack || err}\n`);
  });
});

async function shutdown() {
  await requestChain.catch(() => {});
  await helper.close().catch(() => {});
  process.exit(0);
}

rl.on("close", () => {
  void shutdown();
});
process.on("SIGINT", () => {
  void shutdown();
});
process.on("SIGTERM", () => {
  void shutdown();
});
