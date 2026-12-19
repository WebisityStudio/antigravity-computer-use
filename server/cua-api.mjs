// Shared Computer Use engine providing both Codex-style high-level `cua` / `sky` APIs
// and backing all discrete MCP tools cleanly.

export function sanitizeForLog(key, value) {
  if ((key === "base64" || key === "data") && typeof value === "string" && value.length > 256) {
    return `<base64 omitted: ${value.length} chars>`;
  }
  if (typeof value === "string" && value.length > 2000 && /^data:image\/[^;]+;base64,/.test(value)) {
    return `<data-uri image omitted: ${value.length} chars>`;
  }
  return value;
}

export function formatForLog(val) {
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

export class OutputCollector {
  constructor() {
    this.items = [];
  }

  writeText(value) {
    const text = typeof value === "string" ? formatForLog(value) : formatForLog(value);
    if (text != null && text !== "") {
      this.items.push({ type: "text", text });
    }
  }

  emitImage(input, mimeType = "image/png") {
    if (!input) return;
    let base64 = null;
    let mime = mimeType;

    if (typeof input === "string") {
      const match = /^data:([^;]+);base64,(.+)$/s.exec(input);
      if (match) {
        mime = match[1];
        base64 = match[2];
      } else {
        base64 = input;
      }
    } else if (input instanceof Uint8Array || Buffer.isBuffer(input)) {
      base64 = Buffer.from(input).toString("base64");
    } else if (typeof input === "object") {
      if (input.base64) {
        base64 = input.base64;
        mime = input.mimeType || mime;
      } else if (input.bytes) {
        base64 = Buffer.from(input.bytes).toString("base64");
        mime = input.mimeType || mime;
      }
    }

    if (base64) {
      this.items.push({ type: "image", data: base64, mimeType: mime });
    }
  }
}

function extractWindowId(winOrId) {
  if (typeof winOrId === "number") return winOrId;
  if (typeof winOrId === "string" && /^\d+$/.test(winOrId.trim())) return Number(winOrId.trim());
  if (winOrId && typeof winOrId === "object") {
    if (typeof winOrId.id === "number") return winOrId.id;
    if (typeof winOrId.windowId === "number") return winOrId.windowId;
    if (winOrId.window && typeof winOrId.window.id === "number") return winOrId.window.id;
  }
  throw new Error("Expected a valid numeric windowId or Window object.");
}

function baseNameWithoutExt(p) {
  if (!p) return "";
  const base = String(p).split(/[\\/]/).pop() || "";
  return base.replace(/\.(exe|app|lnk)$/i, "").toLowerCase();
}

// Medium fix: tiered window matching so `openApp("Character Map")` never binds to a browser tab
// titled "How to use Character Map - Browser", and multiple matches raise a disambiguation error!
export function matchWindowsBySpec(windows, spec, { allowTitleSubstring = false } = {}) {
  const needle = String(spec || "").trim().toLowerCase();
  const needleStripped = needle.replace(/\.(exe|app|lnk)$/i, "");
  if (!needle) return [];

  // Tier 1: Exact processName, exact app path/basename, or exact window title
  const exact = windows.filter((w) => {
    const proc = String(w.processName || "").toLowerCase();
    const appFull = String(w.app || "").toLowerCase();
    const appBase = baseNameWithoutExt(w.app);
    const title = String(w.title || "").toLowerCase();
    return (
      proc === needle ||
      proc === needleStripped ||
      appFull === needle ||
      appBase === needleStripped ||
      title === needle
    );
  });
  if (exact.length > 0) return exact;

  // Tier 2: Process name or app basename contains needle (never matches arbitrary browser tab titles)
  const byApp = windows.filter((w) => {
    const proc = String(w.processName || "").toLowerCase();
    const appBase = baseNameWithoutExt(w.app);
    return proc.includes(needleStripped) || appBase.includes(needleStripped);
  });
  if (byApp.length > 0) return byApp;

  // Tier 3 (for getApp only, or if explicitly opted in): window title contains needle
  if (allowTitleSubstring) {
    return windows.filter((w) => String(w.title || "").toLowerCase().includes(needle));
  }

  return [];
}

function assertSingleMatch(matches, spec) {
  if (matches.length > 1) {
    const summary = matches.map((m) => `  [${m.id}] ${m.processName}: "${m.title}"`).join("\n");
    throw new Error(
      `Multiple open windows matched "${spec}". Pass { windowId } explicitly:\n${summary}`
    );
  }
  return matches[0] || null;
}

export class ComputerUseEngine {
  constructor(helperClient, axDiffer) {
    this.helper = helperClient;
    this.axDiffer = axDiffer;
    this.activeCollector = null;
    this.activeSignal = null;
  }

  withCollector(collector, fn, signal = null) {
    const prevCollector = this.activeCollector;
    const prevSignal = this.activeSignal;
    this.activeCollector = collector;
    if (signal !== undefined) {
      this.activeSignal = signal;
    }
    return Promise.resolve()
      .then(fn)
      .finally(() => {
        this.activeCollector = prevCollector;
        this.activeSignal = prevSignal;
      });
  }

  _rpc(method, params, timeoutMs = 20000) {
    return this.helper.request(method, params, {
      timeoutMs,
      signal: this.activeSignal,
    });
  }

  _emitText(text, emit = true) {
    if (emit && this.activeCollector) {
      this.activeCollector.writeText(text);
    }
  }

  _emitScreenshots(screenshots, emit = true) {
    if (!emit || !this.activeCollector || !Array.isArray(screenshots)) return;
    for (const s of screenshots) {
      const warnText = s.warning ? ` [WARNING: ${s.warning}]` : "";
      this.activeCollector.writeText(
        `Screenshot ${s.id} (windowId=${s.windowId}, zIndex=${s.zIndex}, size=${s.width}x${s.height}, origin=${s.originX},${s.originY}${s.title ? `, title=${JSON.stringify(s.title)}` : ""})${warnText}`
      );
      this.activeCollector.emitImage(s.base64, s.mimeType || "image/png");
    }
  }

  // ---- Low-level `sky` API (mirrors @oai/sky Window2ComputerUseClient) ----

  createSkyApi() {
    const self = this;
    return {
      target: process.platform === "darwin" ? "mac" : "windows",

      async list_windows() {
        return await self._rpc("list_windows", {});
      },

      async list_apps() {
        return await self._rpc("list_apps", {});
      },

      async get_window(input) {
        const windowId = extractWindowId(input);
        return await self._rpc("get_window", { windowId });
      },

      async launch_app(input) {
        const app = typeof input === "string" ? input : input?.app;
        if (!app) throw new Error("launch_app requires { app }");
        return await self._rpc("launch_app", {
          app,
          foreground: input?.foreground,
          background: input?.background,
        });
      },

      async activate_window(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("activate_window", {
          windowId,
          force: input?.force,
          foreground: input?.foreground,
          background: input?.background,
        });
      },

      async get_window_state(input) {
        const windowId = extractWindowId(input?.window ?? input);
        const include_screenshot = input?.include_screenshot ?? true;
        const include_text = input?.include_text ?? false;
        const max_width = input?.max_width ?? 1024;
        const format = input?.format ?? "jpeg";
        const quality = input?.quality ?? 74;
        const state = await self._rpc("get_window_state", {
          windowId,
          include_screenshot,
          include_text,
          max_width,
          format,
          quality,
        });
        if (include_screenshot && state.screenshots?.length) {
          self._emitScreenshots(state.screenshots, input?.emit !== false);
        }
        return state;
      },

      async click(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("click", {
          windowId,
          element_index: input?.element_index ?? input?.elementIndex,
          x: input?.x,
          y: input?.y,
          mouse_button: input?.mouse_button ?? input?.mouseButton ?? "left",
          click_count: input?.click_count ?? input?.clickCount ?? 1,
          screenshotId: input?.screenshotId,
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async drag(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("drag", {
          windowId,
          from_x: input?.from_x,
          from_y: input?.from_y,
          to_x: input?.to_x,
          to_y: input?.to_y,
          mouse_button: input?.mouse_button ?? "left",
          screenshotId: input?.screenshotId,
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async scroll(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("scroll", {
          windowId,
          element_index: input?.element_index,
          x: input?.x,
          y: input?.y,
          scrollX: input?.scrollX ?? 0,
          scrollY: input?.scrollY ?? 0,
          screenshotId: input?.screenshotId,
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async press_key(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("press_key", {
          windowId,
          key: input?.key,
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async type_text(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("type_text", {
          windowId,
          text: input?.text ?? "",
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async paste(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("paste", {
          windowId,
          text: input?.text ?? "",
          format: input?.format ?? "text",
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async set_value(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("set_value", {
          windowId,
          element_index: input?.element_index ?? input?.elementIndex,
          value: String(input?.value ?? ""),
          foreground: input?.foreground,
          background: input?.background,
          restore_focus: input?.restore_focus ?? input?.restoreFocus,
        });
      },

      async perform_secondary_action(input) {
        const windowId = extractWindowId(input?.window ?? input);
        return await self._rpc("perform_secondary_action", {
          windowId,
          element_index: input?.element_index ?? input?.elementIndex,
          action: input?.action,
        });
      },
    };
  }

  // ---- High-level `cua` API (mirrors @oai/cua TinySky) ----

  createCuaApi() {
    const self = this;
    const sky = this.createSkyApi();

    const makeAppHandle = (winObj) => {
      let currentWindow = winObj;

      const handle = {
        get window() {
          return currentWindow;
        },
        get windowId() {
          return currentWindow.id;
        },

        async activate(options = {}) {
          const force = options.force ?? (options.foreground === true ? true : undefined);
          await sky.activate_window({
            window: currentWindow,
            force,
            foreground: options.foreground,
            background: options.background,
          });
          currentWindow = await sky.get_window({ id: currentWindow.id });
          return currentWindow;
        },

        async getAXState(options = {}) {
          const emit = options.emit !== false;
          const state = await self._rpc("get_window_state", {
            windowId: currentWindow.id,
            include_screenshot: false,
            include_text: true,
          });
          currentWindow = state.window;
          // Medium fix: when emit=false, do NOT shift the displayed AX diff baseline!
          const formatted = self.axDiffer.format(currentWindow.id, state.accessibility, {
            disableDiffing: Boolean(options.disableDiffing),
            updateBaseline: emit,
          });
          self._emitText(
            `Window [${currentWindow.id}] "${currentWindow.title}" (${currentWindow.processName})\n${formatted}`,
            emit
          );
          return formatted;
        },

        async getScreenshot(options = {}) {
          const emit = options.emit !== false;
          const state = await self._rpc("get_window_state", {
            windowId: currentWindow.id,
            include_screenshot: true,
            include_text: false,
            max_width: options.maxWidth ?? 1024,
            format: options.format ?? "jpeg",
            quality: options.quality ?? 74,
          });
          currentWindow = state.window;
          self._emitScreenshots(state.screenshots, emit);
          return state.screenshots || [];
        },

        async getAXStateAndScreenshot(options = {}) {
          const emit = options.emit !== false;
          const state = await self._rpc("get_window_state", {
            windowId: currentWindow.id,
            include_screenshot: true,
            include_text: true,
            max_width: options.maxWidth ?? 1024,
            format: options.format ?? "jpeg",
            quality: options.quality ?? 74,
          });
          currentWindow = state.window;
          const formatted = self.axDiffer.format(currentWindow.id, state.accessibility, {
            disableDiffing: Boolean(options.disableDiffing),
            updateBaseline: emit,
          });
          self._emitText(
            `Window [${currentWindow.id}] "${currentWindow.title}" (${currentWindow.processName})\n${formatted}`,
            emit
          );
          self._emitScreenshots(state.screenshots, emit);
          return {
            window: currentWindow,
            state: formatted,
            accessibility: state.accessibility,
            screenshots: state.screenshots || [],
          };
        },

        async click(target, options = {}) {
          if (typeof target === "number") {
            return await sky.click({
              window: currentWindow,
              element_index: target,
              mouse_button: options.mouseButton ?? options.mouse_button ?? "left",
              click_count: options.clickCount ?? options.click_count ?? 1,
              foreground: options.foreground,
              background: options.background,
              restore_focus: options.restoreFocus ?? options.restore_focus,
            });
          }
          if (Array.isArray(target) && target.length >= 2) {
            return await sky.click({
              window: currentWindow,
              x: Number(target[0]),
              y: Number(target[1]),
              mouse_button: options.mouseButton ?? options.mouse_button ?? "left",
              click_count: options.clickCount ?? options.click_count ?? 1,
              screenshotId: options.screenshotId,
              foreground: options.foreground,
              background: options.background,
              restore_focus: options.restoreFocus ?? options.restore_focus,
            });
          }
          throw new Error("app.click(target) expects an elementIndex number or [x, y] coordinate array.");
        },

        async drag(from, to, options = {}) {
          if (!Array.isArray(from) || !Array.isArray(to)) {
            throw new Error("app.drag([x1, y1], [x2, y2]) expects coordinate arrays.");
          }
          return await sky.drag({
            window: currentWindow,
            from_x: Number(from[0]),
            from_y: Number(from[1]),
            to_x: Number(to[0]),
            to_y: Number(to[1]),
            mouse_button: options.mouseButton ?? "left",
            screenshotId: options.screenshotId,
            foreground: options.foreground,
            background: options.background,
            restore_focus: options.restoreFocus ?? options.restore_focus,
          });
        },

        async scroll(target, direction, amount = 3) {
          let pixels = 360;
          let screenshotId;
          let foreground;
          let background;
          let restore_focus;
          if (typeof amount === "number") {
            pixels = Math.round(amount * 120);
          } else if (amount && typeof amount === "object") {
            // Small fix: `pages` scales as ~4 wheel notches (480 units) per page; `notches` is 120 units each
            if (amount.pixels != null) {
              pixels = Math.round(amount.pixels);
            } else if (amount.notches != null) {
              pixels = Math.round(amount.notches * 120);
            } else if (amount.pages != null) {
              pixels = Math.round(amount.pages * 480);
            } else {
              pixels = 360;
            }
            screenshotId = amount.screenshotId;
            foreground = amount.foreground;
            background = amount.background;
            restore_focus = amount.restoreFocus ?? amount.restore_focus;
          }

          let scrollX = 0;
          let scrollY = 0;
          const d = String(direction || "down").toLowerCase();
          if (d === "down" || d === "d") scrollY = Math.abs(pixels);
          else if (d === "up" || d === "u") scrollY = -Math.abs(pixels);
          else if (d === "right" || d === "r") scrollX = Math.abs(pixels);
          else if (d === "left" || d === "l") scrollX = -Math.abs(pixels);
          else throw new Error(`Unsupported scroll direction '${direction}'. Use up, down, left, or right.`);

          if (typeof target === "number") {
            return await sky.scroll({ window: currentWindow, element_index: target, scrollX, scrollY, foreground, background, restore_focus });
          }
          if (Array.isArray(target) && target.length >= 2) {
            return await sky.scroll({
              window: currentWindow,
              x: Number(target[0]),
              y: Number(target[1]),
              scrollX,
              scrollY,
              screenshotId,
              foreground,
              background,
              restore_focus,
            });
          }
          throw new Error("app.scroll(target, direction, amount) expects an elementIndex or [x, y].");
        },

        async typeText(text, options = {}) {
          return await sky.type_text({
            window: currentWindow,
            text: String(text ?? ""),
            foreground: options.foreground,
            background: options.background,
            restore_focus: options.restoreFocus ?? options.restore_focus,
          });
        },

        async paste(text, options = {}) {
          return await sky.paste({
            window: currentWindow,
            text: String(text ?? ""),
            format: options.format ?? "text",
            foreground: options.foreground,
            background: options.background,
            restore_focus: options.restoreFocus ?? options.restore_focus,
          });
        },

        async pressKey(key, options = {}) {
          return await sky.press_key({
            window: currentWindow,
            key: String(key),
            foreground: options.foreground,
            background: options.background,
            restore_focus: options.restoreFocus ?? options.restore_focus,
          });
        },

        async setValue(elementIndex, value, options = {}) {
          return await sky.set_value({
            window: currentWindow,
            element_index: Number(elementIndex),
            value: String(value ?? ""),
            foreground: options.foreground,
            background: options.background,
            restore_focus: options.restoreFocus ?? options.restore_focus,
          });
        },

        async performSecondaryAction(elementIndex, action) {
          return await sky.perform_secondary_action({
            window: currentWindow,
            element_index: Number(elementIndex),
            action: String(action),
          });
        },
      };

      return handle;
    };

    return {
      computer: sky,

      async listWindows(options = {}) {
        const windows = await sky.list_windows();
        if (options.emit !== false) {
          const lines = windows.map(
            (w) =>
              `- [${w.id}] ${w.processName} | "${w.title}" (${w.bounds.width}x${w.bounds.height}${w.isMinimized ? ", minimized" : ""}${w.isForeground ? ", foreground" : ""})`
          );
          self._emitText(
            lines.length ? `Open Windows (${windows.length}):\n${lines.join("\n")}` : "No open targetable windows found."
          );
        }
        return windows;
      },

      async listApps(options = {}) {
        const apps = await sky.list_apps();
        if (options.emit !== false) {
          const running = apps.filter((a) => a.isRunning);
          const installed = apps.filter((a) => !a.isRunning);
          const out = [];
          out.push(`Running Apps (${running.length}):`);
          for (const a of running) {
            const wins = a.windows.map((w) => `[${w.id}] "${w.title}"`).join(", ");
            out.push(`  - ${a.displayName} (id=${a.id}) -> ${wins}`);
          }
          out.push(`\nInstalled Launchable Apps (${installed.length}, showing first 40):`);
          for (const a of installed.slice(0, 40)) {
            out.push(`  - ${a.displayName} (id=${a.id})`);
          }
          self._emitText(out.join("\n"));
        }
        return apps;
      },

      async getState(options = {}) {
        const windows = await sky.list_windows();
        if (options.emit !== false) {
          const runningLines = windows.map(
            (w) => `- [${w.id}] ${w.processName} | "${w.title}" (${w.bounds.width}x${w.bounds.height}${w.isMinimized ? ", minimized" : ""})`
          );
          self._emitText(
            `Open Windows (${windows.length}):\n${runningLines.join("\n") || "  (none)"}\n\nCall cua.getApp({ windowId }) to bind a window, cua.openApp("Notepad") to find/launch+bind in one step, or cua.listApps() for all installed apps.`
          );
        }
        return { windows };
      },

      async launchApp(appOrInput) {
        const app = typeof appOrInput === "string" ? appOrInput : appOrInput?.app;
        const foreground = typeof appOrInput === "object" ? appOrInput?.foreground : undefined;
        await sky.launch_app({ app, foreground });
        const windows = await sky.list_windows();
        return windows;
      },

      async openApp(nameOrSpec, options = {}) {
        const spec = String(nameOrSpec || "").trim();
        if (!spec) throw new Error("cua.openApp requires an app name, title, AUMID, or .exe path.");

        let wins = await sky.list_windows();
        // Medium fix: prefer exact app/process/title match (never bind to a browser tab mentioning the app name)
        // and throw a disambiguation error when multiple open windows match!
        let matches = matchWindowsBySpec(wins, spec, { allowTitleSubstring: false });
        let win = assertSingleMatch(matches, spec);

        if (!win) {
          const preLaunchIds = new Set(wins.map((w) => w.id));
          await sky.launch_app({ app: spec, foreground: Boolean(options.foreground) });
          const maxAttempts = options.maxWaitMs ? Math.ceil(options.maxWaitMs / 150) : 35;
          for (let i = 0; i < maxAttempts; i++) {
            if (self.activeSignal?.aborted) {
              throw new Error("REQUEST_CANCELLED: Operation was cancelled.");
            }
            await new Promise((r) => setTimeout(r, 150));
            wins = await sky.list_windows();
            const newWins = wins.filter((w) => !preLaunchIds.has(w.id));
            matches = matchWindowsBySpec(newWins, spec, { allowTitleSubstring: true });
            if (matches.length === 0) {
              matches = matchWindowsBySpec(wins, spec, { allowTitleSubstring: false });
            }
            if (matches.length === 0 && newWins.length === 1) {
              matches = newWins;
            }
            if (matches.length > 0) {
              win = assertSingleMatch(matches, spec);
              break;
            }
          }
        }
        if (!win) {
          throw new Error(`App "${spec}" did not expose a visible window after launch.`);
        }
        // Medium fix: actually pass force: true when caller explicitly asks for foreground/activate!
        if (options.foreground === true || options.activate === true) {
          await sky.activate_window({ window: win, force: true, foreground: true });
          win = await sky.get_window({ id: win.id });
        }
        return await this.getApp({ windowId: win.id }, options);
      },

      async getApp(target, options = {}) {
        let winObj = null;

        if (typeof target === "number" || (target && typeof target === "object" && (target.windowId != null || target.id != null))) {
          const id = extractWindowId(target);
          winObj = await sky.get_window({ id });
        } else if (typeof target === "string") {
          const windows = await sky.list_windows();
          const matches = matchWindowsBySpec(windows, target, { allowTitleSubstring: true });
          if (matches.length === 0) {
            throw new Error(
              `No open window matched "${target}". Call cua.listWindows() or cua.openApp("${target}") first.`
            );
          }
          winObj = assertSingleMatch(matches, target);
        } else {
          throw new Error("cua.getApp expects { windowId }, a windowId number, or an app/title string.");
        }

        const handle = makeAppHandle(winObj);
        self.axDiffer.reset(winObj.id);
        if (options.emitInitialState !== false) {
          const emit = options.emit !== false;
          const forceShot = Boolean(options.screenshot);
          const state = await self._rpc("get_window_state", {
            windowId: winObj.id,
            include_screenshot: forceShot,
            include_text: true,
            max_width: options.maxWidth ?? 1024,
            format: options.format ?? "jpeg",
            quality: options.quality ?? 74,
          });
          winObj = state.window;
          const formatted = self.axDiffer.format(winObj.id, state.accessibility, {
            disableDiffing: true,
            updateBaseline: emit,
          });
          self._emitText(`Window [${winObj.id}] "${winObj.title}" (${winObj.processName})\n${formatted}`, emit);

          // Auto-capture a fast inline screenshot if UIA tree is sparse (e.g. Electron/Chromium/canvas)
          if (!forceShot && options.autoScreenshot !== false && (state.accessibility?.element_count ?? 0) <= 8) {
            await handle.getScreenshot({ emit, maxWidth: options.maxWidth ?? 1024 });
          } else if (forceShot && state.screenshots?.length) {
            self._emitScreenshots(state.screenshots, emit);
          }
        }
        return handle;
      },
    };
  }
}
