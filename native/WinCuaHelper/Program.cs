using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace WinCuaHelper;

internal static class Program
{
    private const string ControlPipeName = "antigravity-cua-control";
    private static readonly object StdoutLock = new();
    private static IntPtr _lastUserForeground = IntPtr.Zero;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch { }

        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        var app = new System.Windows.Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };

        var killSwitch = new EscapeKillSwitch();
        var overlay = new OverlayManager(app.Dispatcher);
        var uia = new UiaEngine();
        var capture = new ScreenCaptureEngine();
        var input = new InputInjector(killSwitch, app.Dispatcher);
        var cts = new CancellationTokenSource();

        killSwitch.EscPressed += () =>
        {
            overlay.ShowCancelledFlash();
            WriteStderr("[WinCuaHelper] User pressed Esc — Computer Use cancelled.");
        };

        app.Startup += (_, _) =>
        {
            overlay.InitializeOnUiThread();
            killSwitch.InstallOnUiThread();
            WindowDiscovery.PrewarmInstalledAppsCache();

            // Start control named pipe server so Stop hooks can dismiss overlay
            _ = Task.Run(() => RunControlPipeServer(killSwitch, overlay, cts.Token));

            // Start stdin JSON-RPC loop on background MTA thread (keeps UIA off STA!)
            _ = Task.Run(() =>
            {
                try
                {
                    RunRpcLoop(killSwitch, overlay, uia, capture, input);
                }
                catch (Exception ex)
                {
                    WriteStderr($"[WinCuaHelper] Fatal RPC loop error: {ex}");
                }
                finally
                {
                    cts.Cancel();
                    app.Dispatcher.BeginInvoke(() =>
                    {
                        killSwitch.Dispose();
                        overlay.Dispose();
                        app.Shutdown();
                    });
                }
            });
        };

        app.Run();
        return 0;
    }

    private static void RunRpcLoop(
        EscapeKillSwitch killSwitch,
        OverlayManager overlay,
        UiaEngine uia,
        ScreenCaptureEngine capture,
        InputInjector input)
    {
        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonElement idEl = default;
            bool hasId = false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var rawId))
                {
                    idEl = rawId.Clone();
                    hasId = true;
                }
                string method = root.GetProperty("method").GetString() ?? "";
                JsonElement @params = root.TryGetProperty("params", out var p) ? p : default;

                object? result = Dispatch(method, @params, killSwitch, overlay, uia, capture, input);
                if (hasId)
                {
                    WriteJsonResponse(idEl, result, null);
                }
            }
            catch (Exception ex)
            {
                if (hasId)
                {
                    WriteJsonResponse(idEl, null, ex.Message);
                }
                else
                {
                    WriteStderr($"[WinCuaHelper] Notification error: {ex.Message}");
                }
            }
        }
    }

    private static object? Dispatch(
        string method,
        JsonElement p,
        EscapeKillSwitch killSwitch,
        OverlayManager overlay,
        UiaEngine uia,
        ScreenCaptureEngine capture,
        InputInjector input)
    {
        switch (method)
        {
            case "ping":
                return new { ok = true, pid = Environment.ProcessId, cancelled = killSwitch.IsCancelled };

            case "turn_ended":
                killSwitch.Disarm();
                killSwitch.ResetCancellation();
                _lastUserForeground = IntPtr.Zero;
                overlay.Hide();
                return new { ok = true };

            case "reset_cancel":
                killSwitch.ResetCancellation();
                return new { ok = true };

            case "list_windows":
                return WindowDiscovery.ListWindows();

            case "list_apps":
                return WindowDiscovery.ListApps();

            case "get_window":
            {
                long id = GetRequiredWindowId(p);
                return WindowDiscovery.GetWindow(id);
            }

            case "launch_app":
            {
                killSwitch.ThrowIfCancelled();
                string appName = GetRequiredString(p, "app");
                bool bg = IsBackgroundCall(p);
                killSwitch.Arm();
                overlay.ShowActive($"Launching {Path.GetFileNameWithoutExtension(appName)}", IntPtr.Zero, bg);
                WindowDiscovery.LaunchApp(appName, background: bg);
                return new { ok = true, background = bg };
            }

            case "activate_window":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                bool forceForeground = GetBool(p, "force", defaultValue: false) || !IsBackgroundCall(p);
                killSwitch.Arm();
                if (!forceForeground)
                {
                    // Stay strictly non-disruptive in background mode: only unminimize behind active windows if minimized
                    overlay.ShowActive($"Preparing {ShortTitle(hwnd)} in background", hwnd, isBackground: true);
                    WindowDiscovery.EnsureRenderableInBackground(hwnd);
                    return new { ok = true, background = true, note = "Kept window in background to avoid stealing focus. Pass force=true only if foreground activation is explicitly required." };
                }
                overlay.ShowActive($"Activating {ShortTitle(hwnd)}", hwnd, isBackground: false);
                WindowDiscovery.ActivateWindow(hwnd);
                return new { ok = true, background = false };
            }

            case "get_window_state":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                bool includeScreenshot = GetBool(p, "include_screenshot", defaultValue: true);
                bool includeText = GetBool(p, "include_text", defaultValue: false);
                int maxWidth = GetInt(p, "max_width", 1024);
                string format = GetString(p, "format") ?? "jpeg";
                int quality = GetInt(p, "quality", 74);

                SafetyGuard.EnsureWindowAllowed(hwnd);
                IntPtr userFg = CaptureUserForeground(hwnd);
                killSwitch.Arm();
                overlay.ShowActive($"Inspecting {ShortTitle(hwnd)}", hwnd, isBackground: true);

                // If minimized, restore behind current windows without stealing focus so PrintWindow/UIA can inspect it
                WindowDiscovery.EnsureRenderableInBackground(hwnd);

                var winDto = WindowDiscovery.GetWindow(windowId);
                AccessibilityStateDto? ax = includeText ? uia.CaptureTree(hwnd) : null;
                List<ScreenshotDto> shots = includeScreenshot
                    ? capture.CaptureWindowAndPopups(hwnd, maxWidth, format, quality)
                    : new List<ScreenshotDto>();
                GuardBackgroundFocus(hwnd, userFg);

                return new WindowStateDto
                {
                    Window = winDto,
                    Accessibility = ax,
                    Screenshots = shots
                };
            }

            case "click":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                string button = GetString(p, "mouse_button") ?? "left";
                int clickCount = GetInt(p, "click_count", 1);
                int? elemIndex = GetNullableInt(p, "element_index");
                string? shotId = GetString(p, "screenshotId");
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                IntPtr fgBeforeClick = bg ? CaptureUserForeground(hwnd) : IntPtr.Zero;
                killSwitch.Arm();
                overlay.ShowActive($"Clicking in {ShortTitle(hwnd)}", hwnd, bg);

                // On native Win32/UWP/WPF apps, UIA Invoke/Toggle/Select runs silently in background.
                // On Chromium/WebView2/Electron windows, Chromium's InvokePattern calls SetFocus() and steals foreground,
                // so prefer non-activating PostMessage mouse input instead!
                bool isChromium = bg && WindowDiscovery.IsChromiumOrWebViewWindow(hwnd);
                if (bg && !isChromium && button.Equals("left", StringComparison.OrdinalIgnoreCase) && clickCount == 1)
                {
                    if (elemIndex.HasValue && uia.TryBackgroundClickElement(windowId, elemIndex.Value, out string uiaMethod))
                    {
                        GuardBackgroundFocus(hwnd, fgBeforeClick);
                        return new { ok = true, mode = uiaMethod, background = true };
                    }
                }

                int sx, sy;
                IntPtr resolvedWin;
                if (elemIndex.HasValue)
                {
                    (sx, sy, resolvedWin) = uia.GetElementClickPoint(windowId, elemIndex.Value);
                }
                else
                {
                    double x = GetRequiredDouble(p, "x");
                    double y = GetRequiredDouble(p, "y");
                    (sx, sy, resolvedWin) = capture.ResolveCoordinates(windowId, x, y, shotId);

                    if (bg && !isChromium && button.Equals("left", StringComparison.OrdinalIgnoreCase) && clickCount == 1)
                    {
                        int? hitIdx = uia.FindInteractiveElementAtPoint(windowId, sx, sy);
                        if (hitIdx.HasValue && uia.TryBackgroundClickElement(windowId, hitIdx.Value, out string uiaMethod))
                        {
                            GuardBackgroundFocus(hwnd, fgBeforeClick);
                            return new { ok = true, screenX = sx, screenY = sy, mode = uiaMethod, background = true };
                        }
                    }
                }

                if (bg)
                {
                    input.BackgroundClickAt(resolvedWin, sx, sy, button, clickCount);
                    GuardBackgroundFocus(hwnd, fgBeforeClick);
                    return new { ok = true, screenX = sx, screenY = sy, mode = "postMessage", background = true };
                }

                input.RunWithOptionalFocusRestore(resolvedWin, restoreFocus, () =>
                {
                    input.ClickAt(resolvedWin, sx, sy, button, clickCount);
                });
                return new { ok = true, screenX = sx, screenY = sy, mode = "sendInput", background = false };
            }

            case "drag":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                double fromX = GetRequiredDouble(p, "from_x");
                double fromY = GetRequiredDouble(p, "from_y");
                double toX = GetRequiredDouble(p, "to_x");
                double toY = GetRequiredDouble(p, "to_y");
                string button = GetString(p, "mouse_button") ?? "left";
                string? shotId = GetString(p, "screenshotId");
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                IntPtr fgBefore = bg ? CaptureUserForeground(hwnd) : IntPtr.Zero;
                killSwitch.Arm();
                overlay.ShowActive($"Dragging in {ShortTitle(hwnd)}", hwnd, bg);

                var (sx1, sy1, resolvedWin) = capture.ResolveCoordinates(windowId, fromX, fromY, shotId);
                var (sx2, sy2, _) = capture.ResolveCoordinates(windowId, toX, toY, shotId);
                if (bg)
                {
                    input.BackgroundDrag(resolvedWin, sx1, sy1, sx2, sy2, button);
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new { ok = true, background = true };
                }

                input.RunWithOptionalFocusRestore(resolvedWin, restoreFocus, () =>
                {
                    input.Drag(resolvedWin, sx1, sy1, sx2, sy2, button);
                });
                return new { ok = true, background = false };
            }

            case "scroll":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                int scrollX = GetInt(p, "scrollX", 0);
                int scrollY = GetInt(p, "scrollY", 0);
                int? elemIndex = GetNullableInt(p, "element_index");
                string? shotId = GetString(p, "screenshotId");
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                IntPtr fgBefore = bg ? CaptureUserForeground(hwnd) : IntPtr.Zero;
                killSwitch.Arm();
                overlay.ShowActive($"Scrolling in {ShortTitle(hwnd)}", hwnd, bg);

                if (bg && !WindowDiscovery.IsChromiumOrWebViewWindow(hwnd) && elemIndex.HasValue && uia.TryBackgroundScrollElement(windowId, elemIndex.Value, scrollX, scrollY))
                {
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new { ok = true, mode = "uia:Scroll", background = true };
                }

                int sx, sy;
                IntPtr resolvedWin;
                if (elemIndex.HasValue)
                {
                    (sx, sy, resolvedWin) = uia.GetElementClickPoint(windowId, elemIndex.Value);
                }
                else
                {
                    double x = GetRequiredDouble(p, "x");
                    double y = GetRequiredDouble(p, "y");
                    (sx, sy, resolvedWin) = capture.ResolveCoordinates(windowId, x, y, shotId);
                }

                if (bg)
                {
                    input.BackgroundScrollAt(resolvedWin, sx, sy, scrollX, scrollY);
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new { ok = true, mode = "postMessage", background = true };
                }

                input.RunWithOptionalFocusRestore(resolvedWin, restoreFocus, () =>
                {
                    input.ScrollAt(resolvedWin, sx, sy, scrollX, scrollY);
                });
                return new { ok = true, mode = "sendInput", background = false };
            }

            case "press_key":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                string key = GetRequiredString(p, "key");
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                killSwitch.Arm();
                overlay.ShowActive($"Key '{key}' in {ShortTitle(hwnd)}", hwnd, bg);
                if (bg)
                {
                    IntPtr fgBefore = CaptureUserForeground(hwnd);
                    input.BackgroundPressKey(hwnd, key);
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new { ok = true, background = true };
                }

                input.RunWithOptionalFocusRestore(hwnd, restoreFocus, () =>
                {
                    input.PressKey(hwnd, key);
                });
                return new { ok = true, background = false };
            }

            case "type_text":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                string text = GetRequiredString(p, "text");
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                killSwitch.Arm();
                overlay.ShowActive($"Typing in {ShortTitle(hwnd)}", hwnd, bg);
                if (bg)
                {
                    IntPtr fgBefore = CaptureUserForeground(hwnd);
                    input.BackgroundTypeText(hwnd, text);
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new { ok = true, background = true };
                }

                input.RunWithOptionalFocusRestore(hwnd, restoreFocus, () =>
                {
                    input.TypeText(hwnd, text);
                });
                return new { ok = true, background = false };
            }

            case "paste":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                string text = GetRequiredString(p, "text");
                string format = GetString(p, "format") ?? "text";
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                killSwitch.Arm();
                overlay.ShowActive($"Pasting into {ShortTitle(hwnd)}", hwnd, bg);
                if (bg)
                {
                    IntPtr fgBefore = CaptureUserForeground(hwnd);
                    input.BackgroundPaste(hwnd, text, format);
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new { ok = true, background = true };
                }

                input.RunWithOptionalFocusRestore(hwnd, restoreFocus, () =>
                {
                    input.Paste(hwnd, text, format);
                });
                return new { ok = true, background = false };
            }

            case "set_value":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                int elemIndex = GetRequiredInt(p, "element_index");
                string value = GetRequiredString(p, "value");
                bool bg = IsBackgroundCall(p);
                bool restoreFocus = GetBool(p, "restore_focus", defaultValue: true);

                IntPtr fgBefore = bg ? CaptureUserForeground(hwnd) : IntPtr.Zero;
                killSwitch.Arm();
                overlay.ShowActive($"Setting value in {ShortTitle(hwnd)}", hwnd, bg);

                bool usedPattern = uia.TrySetValue(windowId, elemIndex, value);
                if (!usedPattern)
                {
                    var (sx, sy, resolvedWin) = uia.GetElementClickPoint(windowId, elemIndex);
                    if (bg)
                    {
                        input.BackgroundClickAt(resolvedWin, sx, sy, "left", 1);
                        input.BackgroundTypeText(resolvedWin, value);
                    }
                    else
                    {
                        input.RunWithOptionalFocusRestore(resolvedWin, restoreFocus, () =>
                        {
                            input.ClickAt(resolvedWin, sx, sy, "left", 1);
                            input.PressKey(resolvedWin, "Control_L+a");
                            input.TypeText(resolvedWin, value);
                        });
                    }
                }
                if (bg) GuardBackgroundFocus(hwnd, fgBefore);
                return new { ok = true, usedPattern, background = bg };
            }

            case "perform_secondary_action":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                int elemIndex = GetRequiredInt(p, "element_index");
                string action = GetRequiredString(p, "action");

                killSwitch.Arm();
                overlay.ShowActive($"{action} in {ShortTitle(hwnd)}", hwnd, isBackground: true);
                IntPtr fgBeforeAct = CaptureUserForeground(hwnd);
                uia.PerformSecondaryAction(windowId, elemIndex, action);
                GuardBackgroundFocus(hwnd, fgBeforeAct);
                return new { ok = true, background = true };
            }

            default:
                throw new InvalidOperationException($"Unknown RPC method '{method}'.");
        }
    }

    private static async Task RunControlPipeServer(EscapeKillSwitch killSwitch, OverlayManager overlay, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    ControlPipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8);
                string? msg = await reader.ReadLineAsync(ct);
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    if (msg.Contains("turn_ended", StringComparison.OrdinalIgnoreCase))
                    {
                        killSwitch.Disarm();
                        killSwitch.ResetCancellation();
                        overlay.Hide();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                WriteStderr($"[WinCuaHelper] Control pipe warning: {ex.Message}");
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    private static IntPtr CaptureUserForeground(IntPtr targetWindow)
    {
        IntPtr cur = NativeMethods.GetForegroundWindow();
        if (cur != IntPtr.Zero && cur != targetWindow && NativeMethods.IsWindow(cur))
        {
            _lastUserForeground = cur;
            return cur;
        }
        if (_lastUserForeground != IntPtr.Zero && _lastUserForeground != targetWindow && NativeMethods.IsWindow(_lastUserForeground))
        {
            return _lastUserForeground;
        }
        return IntPtr.Zero;
    }

    private static void GuardBackgroundFocus(IntPtr targetWindow, IntPtr prevForeground)
    {
        IntPtr rightful = (prevForeground != IntPtr.Zero && prevForeground != targetWindow)
            ? prevForeground
            : _lastUserForeground;
        if (rightful == IntPtr.Zero || rightful == targetWindow || !NativeMethods.IsWindow(rightful)) return;

        IntPtr curFg = NativeMethods.GetForegroundWindow();
        if (curFg == targetWindow)
        {
            WindowDiscovery.SendWindowToBackground(targetWindow, rightful);
        }
    }

    private static bool IsBackgroundCall(JsonElement p)
    {
        if (p.ValueKind == JsonValueKind.Object)
        {
            if (p.TryGetProperty("foreground", out var fg))
            {
                if (fg.ValueKind == JsonValueKind.True) return false;
                if (fg.ValueKind == JsonValueKind.False) return true;
            }
            if (p.TryGetProperty("background", out var bg))
            {
                if (bg.ValueKind == JsonValueKind.True) return true;
                if (bg.ValueKind == JsonValueKind.False) return false;
            }
        }
        return !string.Equals(Environment.GetEnvironmentVariable("AGY_CUA_MODE"), "foreground", StringComparison.OrdinalIgnoreCase);
    }

    private static string ShortTitle(IntPtr hwnd)
    {
        string title = NativeMethods.GetWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title))
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            title = SafetyGuard.GetProcessNameSafe((int)pid);
        }
        return title.Length > 32 ? title[..29] + "..." : title;
    }

    private static long GetRequiredWindowId(JsonElement p)
    {
        if (p.ValueKind == JsonValueKind.Object)
        {
            if (p.TryGetProperty("windowId", out var wid) && wid.TryGetInt64(out long v1)) return v1;
            if (p.TryGetProperty("id", out var id) && id.TryGetInt64(out long v2)) return v2;
            if (p.TryGetProperty("window", out var w) && w.ValueKind == JsonValueKind.Object &&
                w.TryGetProperty("id", out var wId) && wId.TryGetInt64(out long v3)) return v3;
        }
        throw new ArgumentException("Missing required numeric windowId / window.id.");
    }

    private static string GetRequiredString(JsonElement p, string name)
    {
        string? val = GetString(p, name);
        if (val == null) throw new ArgumentException($"Missing required string parameter '{name}'.");
        return val;
    }

    private static string? GetString(JsonElement p, string name)
    {
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }
        return null;
    }

    private static bool GetBool(JsonElement p, string name, bool defaultValue)
    {
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var el))
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
        }
        return defaultValue;
    }

    private static int GetInt(JsonElement p, string name, int defaultValue)
    {
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var el) && el.TryGetInt32(out int v))
        {
            return v;
        }
        return defaultValue;
    }

    private static int GetRequiredInt(JsonElement p, string name)
    {
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var el) && el.TryGetInt32(out int v))
        {
            return v;
        }
        throw new ArgumentException($"Missing required integer parameter '{name}'.");
    }

    private static int? GetNullableInt(JsonElement p, string name)
    {
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var el) && el.TryGetInt32(out int v))
        {
            return v;
        }
        return null;
    }

    private static double GetRequiredDouble(JsonElement p, string name)
    {
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var el) && el.TryGetDouble(out double v))
        {
            return v;
        }
        throw new ArgumentException($"Missing required numeric parameter '{name}'.");
    }

    private static void WriteJsonResponse(JsonElement id, object? result, string? error)
    {
        object payload = error != null
            ? new { jsonrpc = "2.0", id, error = new { code = -32000, message = error } }
            : new { jsonrpc = "2.0", id, result };

        string json = JsonSerializer.Serialize(payload, JsonOptions);
        lock (StdoutLock)
        {
            Console.Out.WriteLine(json);
            Console.Out.Flush();
        }
    }

    private static void WriteStderr(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.Flush();
    }
}
