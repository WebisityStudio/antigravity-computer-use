using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace WinCuaHelper;

internal static class Program
{
    private const string ModalPendingNote =
        "Action is still pending after 3s — a modal dialog or blocking prompt may have opened. Call get_window_state or list_windows to inspect and interact with it.";

    private static readonly string ControlPipeName = ResolveControlPipeName();
    private static readonly bool IsCustomControlPipe = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AGY_CUA_CONTROL_PIPE"));
    private static readonly string InstanceRegistryPath = Path.Combine(
        Path.GetTempPath(),
        "antigravity-cua-instances",
        $"{Environment.ProcessId}.json");

    private static readonly object StdoutLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static string ResolveControlPipeName()
    {
        string? envPipe = Environment.GetEnvironmentVariable("AGY_CUA_CONTROL_PIPE");
        if (!string.IsNullOrWhiteSpace(envPipe))
        {
            return envPipe.Trim();
        }
        return $"antigravity-cua-control-{Environment.ProcessId}";
    }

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

        RegisterInstanceFile();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => UnregisterInstanceFile();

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

        // Disarm Esc hook once the idle pill hides so Esc pressed later in another app never cancels future runs
        overlay.IdleHidden += () =>
        {
            killSwitch.Disarm();
        };

        app.Startup += (_, _) =>
        {
            overlay.InitializeOnUiThread();
            killSwitch.InstallOnUiThread();
            WindowDiscovery.PrewarmInstalledAppsCache();

            // Start per-instance control named pipe server so Stop hooks dismiss overlay and clear Esc cleanly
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
                    UnregisterInstanceFile();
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
        UnregisterInstanceFile();
        return 0;
    }

    private static void RegisterInstanceFile()
    {
        if (IsCustomControlPipe) return; // Keep custom/test pipes isolated from live registry
        try
        {
            string? dir = Path.GetDirectoryName(InstanceRegistryPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string payload = JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                pipe = ControlPipeName,
                startedAtUtc = DateTime.UtcNow.ToString("O")
            });
            File.WriteAllText(InstanceRegistryPath, payload, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            WriteStderr($"[WinCuaHelper] Could not register instance file: {ex.Message}");
        }
    }

    private static void UnregisterInstanceFile()
    {
        if (IsCustomControlPipe) return;
        try
        {
            if (File.Exists(InstanceRegistryPath))
            {
                File.Delete(InstanceRegistryPath);
            }
        }
        catch { }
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
                return new
                {
                    ok = true,
                    pid = Environment.ProcessId,
                    pipe = ControlPipeName,
                    hookInstalled = killSwitch.HookInstalled,
                    cancelled = killSwitch.IsCancelled
                };

            // Item 11 fix: Agent-callable turn_ended hides the overlay and disarms the hook,
            // but NEVER clears a user-triggered Esc cancellation! Only the out-of-band Stop hook pipe clears Esc.
            case "turn_ended":
                killSwitch.Disarm();
                overlay.Hide();
                return new { ok = true, cancelled = killSwitch.IsCancelled };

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
                    overlay.ShowActive($"Preparing {ShortTitle(hwnd)} in background", hwnd, isBackground: true);
                    WindowDiscovery.EnsureRenderableInBackground(hwnd);
                    return new
                    {
                        ok = true,
                        background = true,
                        note = "Kept window in background to avoid stealing focus. Pass force=true only if foreground activation is explicitly required."
                    };
                }
                overlay.ShowActive($"Activating {ShortTitle(hwnd)}", hwnd, isBackground: false);
                if (!WindowDiscovery.ActivateWindow(hwnd))
                {
                    throw new InvalidOperationException($"ACTIVATION_FAILED: Could not bring window {windowId} to the foreground.");
                }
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

                // Medium fix: if window was minimized before inspection, silently re-minimize it afterward!
                bool wasMinimized = WindowDiscovery.EnsureRenderableInBackground(hwnd);
                try
                {
                    var winDto = WindowDiscovery.GetWindow(windowId);
                    if (wasMinimized)
                    {
                        winDto = new WindowDto
                        {
                            Id = winDto.Id,
                            App = winDto.App,
                            ProcessName = winDto.ProcessName,
                            Pid = winDto.Pid,
                            Title = winDto.Title,
                            ClassName = winDto.ClassName,
                            Bounds = winDto.Bounds,
                            IsMinimized = true,
                            IsForeground = winDto.IsForeground,
                            DpiScale = winDto.DpiScale
                        };
                    }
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
                finally
                {
                    if (wasMinimized)
                    {
                        WindowDiscovery.RestoreMinimizedSilently(hwnd);
                    }
                }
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

                bool isChromium = bg && WindowDiscovery.IsChromiumOrWebViewWindow(hwnd);
                if (bg && !isChromium && button.Equals("left", StringComparison.OrdinalIgnoreCase) && clickCount == 1)
                {
                    if (elemIndex.HasValue && uia.TryBackgroundClickElement(windowId, elemIndex.Value, out string uiaMethod, out bool pending, out IntPtr elemHwnd))
                    {
                        input.SetBackgroundElementTarget(windowId, hwnd, elemHwnd);
                        GuardBackgroundFocus(hwnd, fgBeforeClick);
                        return new
                        {
                            ok = true,
                            mode = uiaMethod,
                            background = true,
                            pending = pending ? (bool?)true : null,
                            note = pending ? ModalPendingNote : null
                        };
                    }
                }

                int sx, sy;
                IntPtr resolvedWin;
                if (elemIndex.HasValue)
                {
                    uia.RememberClickedElement(windowId, elemIndex.Value);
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
                        if (hitIdx.HasValue && uia.TryBackgroundClickElement(windowId, hitIdx.Value, out string uiaMethod, out bool pending, out IntPtr elemHwnd))
                        {
                            input.SetBackgroundElementTarget(windowId, hwnd, elemHwnd);
                            GuardBackgroundFocus(hwnd, fgBeforeClick);
                            return new
                            {
                                ok = true,
                                screenX = sx,
                                screenY = sy,
                                mode = uiaMethod,
                                background = true,
                                pending = pending ? (bool?)true : null,
                                note = pending ? ModalPendingNote : null
                            };
                        }
                    }
                }

                if (bg)
                {
                    uia.RememberClickedElementAtPoint(windowId, resolvedWin, sx, sy);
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

                if (bg && !WindowDiscovery.IsChromiumOrWebViewWindow(hwnd) && elemIndex.HasValue &&
                    uia.TryBackgroundScrollElement(windowId, elemIndex.Value, scrollX, scrollY, out bool pending))
                {
                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new
                    {
                        ok = true,
                        mode = "uia:Scroll",
                        background = true,
                        pending = pending ? (bool?)true : null,
                        note = pending ? ModalPendingNote : null
                    };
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

                    // Medium fix: snapshot active editable text so we detect no-op PostMessage in WPF/HWND-less controls
                    bool hasPrintable = text.Any(c => !char.IsControl(c));
                    System.Windows.Automation.AutomationElement? editEl = null;
                    string? beforeVal = null;
                    bool canUseVp = false;
                    bool isPassword = false;
                    bool hasSnapshot = hasPrintable && uia.TryReadActiveEditableText(
                        hwnd,
                        out editEl,
                        out beforeVal,
                        out canUseVp,
                        out isPassword);

                    input.BackgroundTypeText(hwnd, text);

                    string mode = "postMessage";
                    bool pending = false;

                    if (hasSnapshot && !isPassword && editEl != null && beforeVal != null)
                    {
                        Thread.Sleep(30);
                        if (UiaEngine.TryReadElementText(editEl, out string? afterVal) && afterVal == beforeVal)
                        {
                            // Background WM_CHAR had no effect (typical for inactive WPF TextBox): fall back to ValuePattern
                            bool appended = canUseVp && UiaEngine.TryAppendValueToElement(editEl, text, out pending);
                            if (appended && !pending)
                            {
                                Thread.Sleep(30);
                                if (UiaEngine.TryReadElementText(editEl, out string? afterVp) && afterVp != beforeVal)
                                {
                                    mode = "uia:ValuePattern";
                                }
                                else
                                {
                                    appended = false;
                                }
                            }
                            else if (appended && pending)
                            {
                                mode = "uia:ValuePattern";
                            }

                            if (!appended)
                            {
                                GuardBackgroundFocus(hwnd, fgBefore);
                                throw new InvalidOperationException(
                                    "BACKGROUND_TYPING_IGNORED: Background typing did not change the target control's text (common for inactive WPF or custom controls). Use set_value(element_index, text) or retry with foreground=true.");
                            }
                        }
                    }

                    GuardBackgroundFocus(hwnd, fgBefore);
                    return new
                    {
                        ok = true,
                        background = true,
                        mode,
                        pending = pending ? (bool?)true : null,
                        note = pending ? ModalPendingNote : null
                    };
                }

                input.RunWithOptionalFocusRestore(hwnd, restoreFocus, () =>
                {
                    input.TypeText(hwnd, text);
                });
                return new { ok = true, background = false, mode = "sendInput" };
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

                bool usedPattern = uia.TrySetValue(windowId, elemIndex, value, out bool pending);
                if (!usedPattern)
                {
                    var (sx, sy, resolvedWin) = uia.GetElementClickPoint(windowId, elemIndex);
                    if (bg)
                    {
                        // Medium fix: select and delete existing text before typing so background set_value replaces instead of inserting!
                        input.BackgroundClickAt(resolvedWin, sx, sy, "left", 1);
                        input.BackgroundPressKey(resolvedWin, "Control_L+a");
                        input.BackgroundPressKey(resolvedWin, "BackSpace");
                        if (!string.IsNullOrEmpty(value))
                        {
                            input.BackgroundTypeText(resolvedWin, value);
                        }
                    }
                    else
                    {
                        input.RunWithOptionalFocusRestore(resolvedWin, restoreFocus, () =>
                        {
                            input.ClickAt(resolvedWin, sx, sy, "left", 1);
                            input.PressKey(resolvedWin, "Control_L+a");
                            input.PressKey(resolvedWin, "BackSpace");
                            if (!string.IsNullOrEmpty(value))
                            {
                                input.TypeText(resolvedWin, value);
                            }
                        });
                    }
                }
                if (bg) GuardBackgroundFocus(hwnd, fgBefore);
                return new
                {
                    ok = true,
                    usedPattern,
                    background = bg,
                    pending = pending ? (bool?)true : null,
                    note = pending ? ModalPendingNote : null
                };
            }

            case "perform_secondary_action":
            {
                killSwitch.ThrowIfCancelled();
                long windowId = GetRequiredWindowId(p);
                IntPtr hwnd = new(windowId);
                int elemIndex = GetRequiredInt(p, "element_index");
                string action = GetRequiredString(p, "action");
                bool isRaise = action.Trim().Equals("raise", StringComparison.OrdinalIgnoreCase);

                killSwitch.Arm();
                overlay.ShowActive($"{action} in {ShortTitle(hwnd)}", hwnd, isBackground: !isRaise);
                // Item 7 fix: skip focus guard for Raise (otherwise it immediately undoes Raise!)
                IntPtr fgBeforeAct = isRaise ? IntPtr.Zero : CaptureUserForeground(hwnd);
                bool pending = uia.PerformSecondaryAction(windowId, elemIndex, action);
                if (!isRaise)
                {
                    GuardBackgroundFocus(hwnd, fgBeforeAct);
                }
                return new
                {
                    ok = true,
                    background = !isRaise,
                    pending = pending ? (bool?)true : null,
                    note = pending ? ModalPendingNote : null
                };
            }

            default:
                throw new InvalidOperationException($"Unknown RPC method '{method}'.");
        }
    }

    private static async Task RunControlPipeServer(EscapeKillSwitch killSwitch, OverlayManager overlay, CancellationToken ct)
    {
        bool allowTestControl = IsCustomControlPipe &&
            string.Equals(Environment.GetEnvironmentVariable("AGY_CUA_ALLOW_TEST_CONTROL"), "1", StringComparison.Ordinal);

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
                if (string.IsNullOrWhiteSpace(msg)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(msg);
                    var root = doc.RootElement;
                    string? action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                    string? source = root.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;

                    // Item 11 fix: ONLY the Stop hook over this instance's control pipe may reset Esc cancellation!
                    if (string.Equals(action, "turn_ended", StringComparison.OrdinalIgnoreCase))
                    {
                        killSwitch.Disarm();
                        if (string.Equals(source, "stop_hook", StringComparison.OrdinalIgnoreCase))
                        {
                            killSwitch.ResetCancellation();
                        }
                        overlay.Hide();
                    }
                    else if (allowTestControl && string.Equals(action, "test_cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        killSwitch.TriggerCancel();
                    }
                }
                catch { }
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

    // Item 7 fix: if the user ALREADY has targetWindow in front when the call starts,
    // return IntPtr.Zero so GuardBackgroundFocus does NOT demote the user's window!
    private static IntPtr CaptureUserForeground(IntPtr targetWindow)
    {
        IntPtr cur = NativeMethods.GetForegroundWindow();
        if (cur == IntPtr.Zero || cur == targetWindow || !NativeMethods.IsWindow(cur))
        {
            return IntPtr.Zero;
        }
        return cur;
    }

    private static void GuardBackgroundFocus(IntPtr targetWindow, IntPtr prevForeground)
    {
        if (prevForeground == IntPtr.Zero || prevForeground == targetWindow || !NativeMethods.IsWindow(prevForeground))
        {
            return;
        }

        IntPtr curFg = NativeMethods.GetForegroundWindow();
        if (curFg == targetWindow)
        {
            WindowDiscovery.SendWindowToBackground(targetWindow, prevForeground);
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
