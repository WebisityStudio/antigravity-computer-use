using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace WinCuaHelper;

internal sealed class InputInjector
{
    private readonly EscapeKillSwitch _killSwitch;
    private readonly Dispatcher _uiDispatcher;
    private readonly ConcurrentDictionary<long, IntPtr> _lastBgTarget = new();
    private readonly ConcurrentDictionary<long, (IntPtr TargetHwnd, IntPtr FocusSnapshot)> _overrideBgTarget = new();

    private static readonly Dictionary<string, (ushort Vk, bool Extended)> SpecialKeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // Modifiers
        ["ctrl"] = (0x11, false), ["control"] = (0x11, false), ["control_l"] = (0xA2, false), ["control_r"] = (0xA3, true),
        ["shift"] = (0x10, false), ["shift_l"] = (0xA0, false), ["shift_r"] = (0xA1, false),
        ["alt"] = (0x12, false), ["alt_l"] = (0xA4, false), ["alt_r"] = (0xA5, true),

        // Core controls
        ["return"] = (0x0D, false), ["enter"] = (0x0D, false), ["kp_enter"] = (0x0D, true), ["numpad_enter"] = (0x0D, true),
        ["tab"] = (0x09, false),
        ["space"] = (0x20, false),
        ["backspace"] = (0x08, false),
        ["escape"] = (0x1B, false), ["esc"] = (0x1B, false),
        ["delete"] = (0x2E, true), ["del"] = (0x2E, true),
        ["insert"] = (0x2D, true), ["ins"] = (0x2D, true),
        ["home"] = (0x24, true),
        ["end"] = (0x23, true),
        ["page_up"] = (0x21, true), ["prior"] = (0x21, true), ["pgup"] = (0x21, true), ["pageup"] = (0x21, true),
        ["page_down"] = (0x22, true), ["next"] = (0x22, true), ["pgdn"] = (0x22, true), ["pagedown"] = (0x22, true),

        // Arrows
        ["left"] = (0x25, true), ["arrowleft"] = (0x25, true),
        ["up"] = (0x26, true), ["arrowup"] = (0x26, true),
        ["right"] = (0x27, true), ["arrowright"] = (0x27, true),
        ["down"] = (0x28, true), ["arrowdown"] = (0x28, true),

        // Locks & specials
        ["caps_lock"] = (0x14, false), ["capslock"] = (0x14, false),
        ["num_lock"] = (0x90, true), ["numlock"] = (0x90, true),
        ["scroll_lock"] = (0x91, false),
        ["print"] = (0x2C, true), ["printscreen"] = (0x2C, true),
        ["pause"] = (0x13, false),
        ["menu"] = (0x5D, true), ["apps"] = (0x5D, true),

        // Function keys
        ["f1"] = (0x70, false), ["f2"] = (0x71, false), ["f3"] = (0x72, false), ["f4"] = (0x73, false),
        ["f5"] = (0x74, false), ["f6"] = (0x75, false), ["f7"] = (0x76, false), ["f8"] = (0x77, false),
        ["f9"] = (0x78, false), ["f10"] = (0x79, false), ["f11"] = (0x7A, false), ["f12"] = (0x7B, false),
        ["f13"] = (0x7C, false), ["f14"] = (0x7D, false), ["f15"] = (0x7E, false), ["f16"] = (0x7F, false),
        ["f17"] = (0x80, false), ["f18"] = (0x81, false), ["f19"] = (0x82, false), ["f20"] = (0x83, false),
        ["f21"] = (0x84, false), ["f22"] = (0x85, false), ["f23"] = (0x86, false), ["f24"] = (0x87, false),

        // Numpad
        ["kp_0"] = (0x60, false), ["numpad_0"] = (0x60, false),
        ["kp_1"] = (0x61, false), ["numpad_1"] = (0x61, false),
        ["kp_2"] = (0x62, false), ["numpad_2"] = (0x62, false),
        ["kp_3"] = (0x63, false), ["numpad_3"] = (0x63, false),
        ["kp_4"] = (0x64, false), ["numpad_4"] = (0x64, false),
        ["kp_5"] = (0x65, false), ["numpad_5"] = (0x65, false),
        ["kp_6"] = (0x66, false), ["numpad_6"] = (0x66, false),
        ["kp_7"] = (0x67, false), ["numpad_7"] = (0x67, false),
        ["kp_8"] = (0x68, false), ["numpad_8"] = (0x68, false),
        ["kp_9"] = (0x69, false), ["numpad_9"] = (0x69, false),
        ["kp_multiply"] = (0x6A, false), ["numpad_multiply"] = (0x6A, false),
        ["kp_add"] = (0x6B, false), ["numpad_add"] = (0x6B, false),
        ["kp_subtract"] = (0x6D, false), ["numpad_subtract"] = (0x6D, false),
        ["kp_decimal"] = (0x6E, false), ["numpad_decimal"] = (0x6E, false),
        ["kp_divide"] = (0x6F, true), ["numpad_divide"] = (0x6F, true),
    };

    // Named X11 punctuation keysyms mapped to exact characters so VkKeyScanEx applies target layout + Shift!
    private static readonly Dictionary<string, char> NamedCharMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["semicolon"] = ';', ["colon"] = ':',
        ["equal"] = '=', ["plus"] = '+',
        ["comma"] = ',', ["less"] = '<',
        ["minus"] = '-', ["underscore"] = '_',
        ["period"] = '.', ["greater"] = '>',
        ["slash"] = '/', ["question"] = '?',
        ["grave"] = '`', ["asciitilde"] = '~',
        ["bracketleft"] = '[', ["braceleft"] = '{',
        ["backslash"] = '\\', ["bar"] = '|',
        ["bracketright"] = ']', ["braceright"] = '}',
        ["apostrophe"] = '\'', ["quotedbl"] = '"',
        ["exclam"] = '!', ["at"] = '@', ["numbersign"] = '#',
        ["dollar"] = '$', ["percent"] = '%', ["asciicircum"] = '^',
        ["ampersand"] = '&', ["asterisk"] = '*',
        ["parenleft"] = '(', ["parenright"] = ')',
    };

    public InputInjector(EscapeKillSwitch killSwitch, Dispatcher uiDispatcher)
    {
        _killSwitch = killSwitch;
        _uiDispatcher = uiDispatcher;
    }

    public void ClearBackgroundTarget(long windowId)
    {
        _lastBgTarget.TryRemove(windowId, out _);
        _overrideBgTarget.TryRemove(windowId, out _);
    }

    public void SetBackgroundElementTarget(long windowId, IntPtr rootWindow, IntPtr elementHwnd)
    {
        if (elementHwnd == IntPtr.Zero || !NativeMethods.IsWindow(elementHwnd))
        {
            ClearBackgroundTarget(windowId);
            return;
        }
        if (elementHwnd != rootWindow && !NativeMethods.IsChild(rootWindow, elementHwnd))
        {
            ClearBackgroundTarget(windowId);
            return;
        }
        IntPtr focusSnap = GetGuiFocusHwnd(rootWindow);
        _lastBgTarget[windowId] = elementHwnd;
        _overrideBgTarget[windowId] = (elementHwnd, focusSnap);
    }

    public void BackgroundClickAt(IntPtr targetWindow, int screenX, int screenY, string button = "left", int clickCount = 1)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        IntPtr child = DeepestChildAtScreenPoint(targetWindow, screenX, screenY);
        _overrideBgTarget.TryRemove(targetWindow.ToInt64(), out _);
        _lastBgTarget[targetWindow.ToInt64()] = child;

        var pt = new NativeMethods.POINT { X = screenX, Y = screenY };
        NativeMethods.ScreenToClient(child, ref pt);
        IntPtr lParam = MakeLParam(pt.X, pt.Y);

        var (downMsg, upMsg, dblMsg, wParamDown) = ResolveBgMouseButton(button);
        PostMessageChecked(child, NativeMethods.WM_MOUSEMOVE, IntPtr.Zero, lParam);

        int count = Math.Clamp(clickCount, 1, 3);
        for (int i = 0; i < count; i++)
        {
            _killSwitch.ThrowIfCancelled();
            uint msgDown = (i == 1 && dblMsg != 0) ? dblMsg : downMsg;
            PostMessageChecked(child, msgDown, (IntPtr)wParamDown, lParam);
            Thread.Sleep(15);
            PostMessageChecked(child, upMsg, IntPtr.Zero, lParam);
            if (i < count - 1) Thread.Sleep(30);
        }

        Thread.Sleep(55);
    }

    public void BackgroundDrag(IntPtr targetWindow, int fromX, int fromY, int toX, int toY, string button = "left")
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        IntPtr child = DeepestChildAtScreenPoint(targetWindow, fromX, fromY);
        _lastBgTarget[targetWindow.ToInt64()] = child;

        var p1 = new NativeMethods.POINT { X = fromX, Y = fromY };
        var p2 = new NativeMethods.POINT { X = toX, Y = toY };
        NativeMethods.ScreenToClient(child, ref p1);
        NativeMethods.ScreenToClient(child, ref p2);

        var (downMsg, upMsg, _, wParamDown) = ResolveBgMouseButton(button);
        PostMessageChecked(child, NativeMethods.WM_MOUSEMOVE, IntPtr.Zero, MakeLParam(p1.X, p1.Y));
        PostMessageChecked(child, downMsg, (IntPtr)wParamDown, MakeLParam(p1.X, p1.Y));
        try
        {
            Thread.Sleep(25);
            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                _killSwitch.ThrowIfCancelled();
                double t = (double)i / steps;
                int ix = p1.X + (int)Math.Round((p2.X - p1.X) * t);
                int iy = p1.Y + (int)Math.Round((p2.Y - p1.Y) * t);
                PostMessageChecked(child, NativeMethods.WM_MOUSEMOVE, (IntPtr)wParamDown, MakeLParam(ix, iy));
                Thread.Sleep(10);
            }
        }
        finally
        {
            NativeMethods.PostMessage(child, upMsg, IntPtr.Zero, MakeLParam(p2.X, p2.Y));
        }

        Thread.Sleep(60);
    }

    public void BackgroundScrollAt(IntPtr targetWindow, int screenX, int screenY, int scrollX, int scrollY)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        IntPtr child = DeepestChildAtScreenPoint(targetWindow, screenX, screenY);
        IntPtr lParam = MakeLParam(screenX, screenY);

        // Clamp wheel deltas to signed 16-bit safe chunks so >32767 never overflows
        if (scrollY != 0)
        {
            int remaining = -scrollY;
            while (remaining != 0)
            {
                int chunk = Math.Clamp(remaining, -30000, 30000);
                remaining -= chunk;
                IntPtr wParam = (IntPtr)(((short)chunk) << 16);
                PostMessageChecked(child, NativeMethods.WM_MOUSEWHEEL, wParam, lParam);
            }
        }
        if (scrollX != 0)
        {
            int remaining = scrollX;
            while (remaining != 0)
            {
                int chunk = Math.Clamp(remaining, -30000, 30000);
                remaining -= chunk;
                IntPtr wParam = (IntPtr)(((short)chunk) << 16);
                PostMessageChecked(child, NativeMethods.WM_MOUSEHWHEEL, wParam, lParam);
            }
        }

        Thread.Sleep(60);
    }

    // Item 1 fix: properly synthesize target-thread modifier state via AttachThreadInput + SetKeyboardState!
    public void BackgroundPressKey(IntPtr targetWindow, string keySpec)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);
        SafetyGuard.EnsureKeyChordAllowed(keySpec);

        IntPtr target = ResolveBackgroundTextTarget(targetWindow);
        uint targetThread = NativeMethods.GetWindowThreadProcessId(target, out _);
        IntPtr hkl = NativeMethods.GetKeyboardLayout(targetThread);

        var (modFlags, mainKey) = ParseKeyChord(keySpec, hkl);
        if (mainKey.Vk == 0x09) // Tab moves focus within the app
        {
            _overrideBgTarget.TryRemove(targetWindow.ToInt64(), out _);
        }
        bool hasModifiers = modFlags.Ctrl || modFlags.Shift || modFlags.Alt;

        // If chord has modifiers (e.g. Ctrl+A, Ctrl+S, Alt+F4, Shift+Tab, or shifted punctuation like '?'),
        // we MUST attach to the target thread's keyboard state so the target reads the modifiers cleanly!
        if (hasModifiers)
        {
            uint curThread = NativeMethods.GetCurrentThreadId();
            bool attached = false;
            byte[] savedState = new byte[256];
            bool gotState = false;

            try
            {
                if (targetThread != 0 && targetThread != curThread)
                {
                    attached = NativeMethods.AttachThreadInput(curThread, targetThread, true);
                    if (!attached)
                    {
                        throw new InvalidOperationException(
                            $"BACKGROUND_CHORD_UNSUPPORTED: Could not attach to target window thread for key chord '{keySpec}' (target may be elevated or isolated). Retry with foreground=true.");
                    }
                }

                gotState = NativeMethods.GetKeyboardState(savedState);
                byte[] modified = (byte[])savedState.Clone();
                if (modFlags.Ctrl)
                {
                    modified[NativeMethods.VK_CONTROL] = 0x80;
                    modified[NativeMethods.VK_LCONTROL] = 0x80;
                }
                if (modFlags.Shift)
                {
                    modified[NativeMethods.VK_SHIFT] = 0x80;
                    modified[NativeMethods.VK_LSHIFT] = 0x80;
                }
                if (modFlags.Alt)
                {
                    modified[NativeMethods.VK_MENU] = 0x80;
                    modified[NativeMethods.VK_LMENU] = 0x80;
                }
                NativeMethods.SetKeyboardState(modified);

                PostSingleKey(target, mainKey.Vk, mainKey.Extended, modFlags.Alt, hkl);
                Thread.Sleep(35);
            }
            finally
            {
                if (gotState)
                {
                    NativeMethods.SetKeyboardState(savedState);
                }
                if (attached)
                {
                    NativeMethods.AttachThreadInput(curThread, targetThread, false);
                }
            }
        }
        else
        {
            // Standalone non-modifier key (Enter, Tab, Escape, Delete, F5, or unshifted char)
            if (mainKey.CharForWmChar.HasValue && !char.IsControl(mainKey.CharForWmChar.Value))
            {
                PostMessageChecked(target, NativeMethods.WM_CHAR, (IntPtr)mainKey.CharForWmChar.Value, (IntPtr)1);
                Thread.Sleep(35);
            }
            else
            {
                PostSingleKey(target, mainKey.Vk, mainKey.Extended, isAlt: false, hkl);
                Thread.Sleep(35);
            }
        }
    }

    private static void PostSingleKey(IntPtr target, ushort vk, bool extended, bool isAlt, IntPtr hkl)
    {
        uint scan = NativeMethods.MapVirtualKeyEx(vk, NativeMethods.MAPVK_VK_TO_VSC, hkl);
        int extBit = extended ? (1 << 24) : 0;
        int altBit = isAlt ? (1 << 29) : 0;

        uint downMsg = isAlt ? NativeMethods.WM_SYSKEYDOWN_MSG : NativeMethods.WM_KEYDOWN_MSG;
        uint upMsg = isAlt ? NativeMethods.WM_SYSKEYUP_MSG : NativeMethods.WM_KEYUP_MSG;

        IntPtr lParamDown = (IntPtr)(1 | ((int)scan << 16) | extBit | altBit);
        IntPtr lParamUp = (IntPtr)(1 | ((int)scan << 16) | extBit | altBit | (1 << 30) | unchecked((int)(1u << 31)));

        PostMessageChecked(target, downMsg, (IntPtr)vk, lParamDown);
        Thread.Sleep(30);
        PostMessageChecked(target, upMsg, (IntPtr)vk, lParamUp);
        Thread.Sleep(30);
    }

    public void BackgroundTypeText(IntPtr targetWindow, string text)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        if (string.IsNullOrEmpty(text)) return;
        IntPtr target = ResolveBackgroundTextTarget(targetWindow);

        foreach (char ch in text)
        {
            _killSwitch.ThrowIfCancelled();
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                PostMessageChecked(target, NativeMethods.WM_KEYDOWN_MSG, (IntPtr)0x0D, (IntPtr)1);
                PostMessageChecked(target, NativeMethods.WM_KEYUP_MSG, (IntPtr)0x0D, (IntPtr)unchecked((int)0xC0000001));
                continue;
            }
            PostMessageChecked(target, NativeMethods.WM_CHAR, (IntPtr)ch, (IntPtr)1);
        }

        Thread.Sleep(50);
    }

    public void BackgroundPaste(IntPtr targetWindow, string text, string format = "text")
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        string? previousClipboardText = null;
        bool hadText = false;
        _uiDispatcher.Invoke(() =>
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    previousClipboardText = System.Windows.Clipboard.GetText();
                    hadText = true;
                }
            }
            catch { }

            SetClipboardContent(text, format);
        });

        try
        {
            IntPtr target = ResolveBackgroundTextTarget(targetWindow);
            PostMessageChecked(target, NativeMethods.WM_PASTE, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(80);
        }
        finally
        {
            if (hadText && previousClipboardText != null)
            {
                RestoreClipboardTextDelayed(previousClipboardText);
            }
        }
    }

    public void RunWithOptionalFocusRestore(IntPtr targetWindow, bool restoreFocus, Action action)
    {
        IntPtr prevFg = restoreFocus ? NativeMethods.GetForegroundWindow() : IntPtr.Zero;
        NativeMethods.POINT prevCursor = default;
        bool hasCursor = restoreFocus && NativeMethods.GetCursorPos(out prevCursor);
        try
        {
            action();
        }
        finally
        {
            if (restoreFocus)
            {
                if (hasCursor) NativeMethods.SetCursorPos(prevCursor.X, prevCursor.Y);
                if (prevFg != IntPtr.Zero && prevFg != targetWindow && NativeMethods.IsWindow(prevFg))
                {
                    WindowDiscovery.RestoreForegroundQuietly(prevFg);
                }
            }
        }
    }

    // Item 2 fix: prefer GetGUIThreadInfo(threadId).hwndFocus (respecting explicit UIA element selection overrides
    // when Win32 focus hasn't moved since) before falling back to _lastBgTarget!
    private static IntPtr GetGuiFocusHwnd(IntPtr rootWindow)
    {
        uint tid = NativeMethods.GetWindowThreadProcessId(rootWindow, out _);
        if (tid != 0)
        {
            var gti = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
            if (NativeMethods.GetGUIThreadInfo(tid, ref gti) && gti.hwndFocus != IntPtr.Zero && NativeMethods.IsWindow(gti.hwndFocus))
            {
                if (gti.hwndFocus == rootWindow || NativeMethods.IsChild(rootWindow, gti.hwndFocus))
                {
                    return gti.hwndFocus;
                }
            }
        }
        return IntPtr.Zero;
    }

    private IntPtr ResolveBackgroundTextTarget(IntPtr rootWindow)
    {
        long winId = rootWindow.ToInt64();
        IntPtr guiFocus = GetGuiFocusHwnd(rootWindow);

        if (_overrideBgTarget.TryGetValue(winId, out var ov))
        {
            if (ov.TargetHwnd != IntPtr.Zero &&
                NativeMethods.IsWindow(ov.TargetHwnd) &&
                (ov.TargetHwnd == rootWindow || NativeMethods.IsChild(rootWindow, ov.TargetHwnd)) &&
                guiFocus == ov.FocusSnapshot)
            {
                return ov.TargetHwnd;
            }
            // Win32 focus moved away (e.g. user clicked or pressed Tab) — clear stale override
            _overrideBgTarget.TryRemove(winId, out _);
        }

        if (guiFocus != IntPtr.Zero)
        {
            return guiFocus;
        }

        if (_lastBgTarget.TryGetValue(winId, out IntPtr cached) &&
            cached != IntPtr.Zero &&
            NativeMethods.IsWindow(cached) &&
            (cached == rootWindow || NativeMethods.IsChild(rootWindow, cached)))
        {
            return cached;
        }

        IntPtr editable = FindEditableChildHwnd(rootWindow);
        return editable != IntPtr.Zero ? editable : rootWindow;
    }

    private static IntPtr DeepestChildAtScreenPoint(IntPtr root, int sx, int sy)
    {
        IntPtr cur = root;
        for (int depth = 0; depth < 16; depth++)
        {
            var pt = new NativeMethods.POINT { X = sx, Y = sy };
            if (!NativeMethods.ScreenToClient(cur, ref pt)) break;
            IntPtr child = NativeMethods.ChildWindowFromPointEx(
                cur,
                pt,
                NativeMethods.CWP_SKIPINVISIBLE | NativeMethods.CWP_SKIPDISABLED);
            if (child == IntPtr.Zero || child == cur) break;
            cur = child;
        }
        return cur;
    }

    private static IntPtr FindEditableChildHwnd(IntPtr parent)
    {
        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumChildWindows(parent, (h, _) =>
        {
            if (!NativeMethods.IsWindowVisible(h)) return true;
            string cls = NativeMethods.GetWindowClass(h);
            if (cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Scintilla", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static void PostMessageChecked(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (!NativeMethods.PostMessage(hWnd, msg, wParam, lParam))
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"POST_MESSAGE_FAILED: PostMessage(0x{msg:X}) failed (Win32 error {err}). The target window may be running elevated (Administrator) or no longer accepting messages.");
        }
    }

    private static IntPtr MakeLParam(int low, int high) =>
        (IntPtr)(((high & 0xFFFF) << 16) | (low & 0xFFFF));

    private static (uint Down, uint Up, uint Dbl, int WParam) ResolveBgMouseButton(string button) =>
        button.Trim().ToLowerInvariant() switch
        {
            "left" or "l" => (NativeMethods.WM_LBUTTONDOWN, NativeMethods.WM_LBUTTONUP, NativeMethods.WM_LBUTTONDBLCLK, NativeMethods.MK_LBUTTON),
            "right" or "r" => (NativeMethods.WM_RBUTTONDOWN, NativeMethods.WM_RBUTTONUP, NativeMethods.WM_RBUTTONDBLCLK, NativeMethods.MK_RBUTTON),
            "middle" or "m" => (NativeMethods.WM_MBUTTONDOWN, NativeMethods.WM_MBUTTONUP, 0, NativeMethods.MK_MBUTTON),
            _ => throw new ArgumentException($"Unsupported mouse button '{button}'. Use left, right, or middle.")
        };

    // ---- Foreground SendInput Actions (explicit foreground=true escape hatch) ----

    public void ClickAt(IntPtr targetWindow, int screenX, int screenY, string button = "left", int clickCount = 1)
    {
        _killSwitch.ThrowIfCancelled();
        EnsurePointTargetsWindow(targetWindow, screenX, screenY);

        var (downFlag, upFlag) = ResolveMouseButton(button);
        MoveMouse(screenX, screenY);
        Thread.Sleep(15);

        int count = Math.Clamp(clickCount, 1, 3);
        for (int i = 0; i < count; i++)
        {
            _killSwitch.ThrowIfCancelled();
            SendMouseFlags(downFlag);
            try
            {
                Thread.Sleep(14);
            }
            finally
            {
                SendMouseFlags(upFlag);
            }
            if (i < count - 1) Thread.Sleep(35);
        }

        Thread.Sleep(55);
    }

    public void Drag(IntPtr targetWindow, int fromX, int fromY, int toX, int toY, string button = "left")
    {
        _killSwitch.ThrowIfCancelled();
        EnsurePointTargetsWindow(targetWindow, fromX, fromY);

        var (downFlag, upFlag) = ResolveMouseButton(button);
        MoveMouse(fromX, fromY);
        Thread.Sleep(30);
        SendMouseFlags(downFlag);
        try
        {
            Thread.Sleep(35);
            const int steps = 14;
            for (int i = 1; i <= steps; i++)
            {
                _killSwitch.ThrowIfCancelled();
                double t = (double)i / steps;
                int ix = fromX + (int)Math.Round((toX - fromX) * t);
                int iy = fromY + (int)Math.Round((toY - fromY) * t);
                MoveMouse(ix, iy);
                Thread.Sleep(12);
            }
        }
        finally
        {
            // Always release mouse button even on Esc cancel or error!
            try { SendMouseFlags(upFlag); } catch { }
        }

        Thread.Sleep(100);
    }

    public void ScrollAt(IntPtr targetWindow, int screenX, int screenY, int scrollX, int scrollY)
    {
        _killSwitch.ThrowIfCancelled();
        EnsurePointTargetsWindow(targetWindow, screenX, screenY);

        MoveMouse(screenX, screenY);
        Thread.Sleep(25);

        if (scrollY != 0)
        {
            int remaining = -scrollY;
            while (remaining != 0)
            {
                int chunk = Math.Clamp(remaining, -30000, 30000);
                remaining -= chunk;
                SendMouseWheel(NativeMethods.MOUSEEVENTF_WHEEL, chunk);
            }
        }
        if (scrollX != 0)
        {
            int remaining = scrollX;
            while (remaining != 0)
            {
                int chunk = Math.Clamp(remaining, -30000, 30000);
                remaining -= chunk;
                SendMouseWheel(NativeMethods.MOUSEEVENTF_HWHEEL, chunk);
            }
        }

        Thread.Sleep(100);
    }

    public void PressKey(IntPtr targetWindow, string keySpec)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureKeyChordAllowed(keySpec);
        EnsureForegroundActivated(targetWindow);

        uint targetThread = NativeMethods.GetWindowThreadProcessId(targetWindow, out _);
        IntPtr hkl = NativeMethods.GetKeyboardLayout(targetThread);
        var (modFlags, mainKey) = ParseKeyChord(keySpec, hkl);

        var keys = new List<(ushort Vk, bool Extended)>();
        if (modFlags.Ctrl) keys.Add((NativeMethods.VK_LCONTROL, false));
        if (modFlags.Alt) keys.Add((NativeMethods.VK_LMENU, false));
        if (modFlags.Shift) keys.Add((NativeMethods.VK_LSHIFT, false));
        keys.Add((mainKey.Vk, mainKey.Extended));

        var inputs = new List<NativeMethods.INPUT>(keys.Count * 2);
        foreach (var k in keys) inputs.Add(MakeKeyInput(k.Vk, k.Extended, keyUp: false, hkl));
        for (int i = keys.Count - 1; i >= 0; i--) inputs.Add(MakeKeyInput(keys[i].Vk, keys[i].Extended, keyUp: true, hkl));

        SendInputs(inputs.ToArray());
        Thread.Sleep(45);
    }

    public void TypeText(IntPtr targetWindow, string text)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);
        EnsureForegroundActivated(targetWindow);

        if (string.IsNullOrEmpty(text)) return;

        const int chunkSize = 64;
        for (int offset = 0; offset < text.Length; offset += chunkSize)
        {
            _killSwitch.ThrowIfCancelled();

            // Item 6 fix: verify target is STILL foreground before every chunk!
            if (NativeMethods.GetForegroundWindow() != targetWindow)
            {
                throw new InvalidOperationException(
                    "ACTIVATION_LOST: Target window lost foreground focus while typing. Aborting remaining text to avoid typing into the wrong window.");
            }

            int len = Math.Min(chunkSize, text.Length - offset);
            var inputs = new List<NativeMethods.INPUT>(len * 2);
            for (int i = 0; i < len; i++)
            {
                char ch = text[offset + i];
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    inputs.Add(MakeKeyInput(0x0D, false, false, IntPtr.Zero));
                    inputs.Add(MakeKeyInput(0x0D, false, true, IntPtr.Zero));
                    continue;
                }
                inputs.Add(MakeUnicodeInput(ch, keyUp: false));
                inputs.Add(MakeUnicodeInput(ch, keyUp: true));
            }
            if (inputs.Count > 0)
            {
                SendInputs(inputs.ToArray());
            }
            if (offset + chunkSize < text.Length) Thread.Sleep(5);
        }

        Thread.Sleep(45);
    }

    public void Paste(IntPtr targetWindow, string text, string format = "text")
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);
        EnsureForegroundActivated(targetWindow);

        string? previousClipboardText = null;
        bool hadText = false;
        _uiDispatcher.Invoke(() =>
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    previousClipboardText = System.Windows.Clipboard.GetText();
                    hadText = true;
                }
            }
            catch { }

            SetClipboardContent(text, format);
        });

        try
        {
            Thread.Sleep(40);
            PressKey(targetWindow, "Control_L+v");
            Thread.Sleep(110);
        }
        finally
        {
            if (hadText && previousClipboardText != null)
            {
                RestoreClipboardTextDelayed(previousClipboardText);
            }
        }
    }

    private static void SetClipboardContent(string text, string format)
    {
        if (format.Equals("html", StringComparison.OrdinalIgnoreCase))
        {
            var data = new System.Windows.DataObject();
            data.SetData(System.Windows.DataFormats.Html, FormatCfHtml(text));
            data.SetData(System.Windows.DataFormats.UnicodeText, text);
            System.Windows.Clipboard.SetDataObject(data, true);
        }
        else
        {
            System.Windows.Clipboard.SetText(text);
        }
    }

    private void RestoreClipboardTextDelayed(string previousText)
    {
        Thread.Sleep(80);
        try
        {
            _uiDispatcher.Invoke(() =>
            {
                try { System.Windows.Clipboard.SetText(previousText); } catch { }
            });
        }
        catch { }
    }

    private static void EnsureForegroundActivated(IntPtr targetWindow)
    {
        if (!WindowDiscovery.ActivateWindow(targetWindow))
        {
            throw new InvalidOperationException(
                $"ACTIVATION_FAILED: Could not bring target window {targetWindow.ToInt64()} to the foreground. Aborting foreground input to prevent typing into the wrong window.");
        }
    }

    private void EnsurePointTargetsWindow(IntPtr targetWindow, int screenX, int screenY)
    {
        SafetyGuard.EnsureWindowAllowed(targetWindow);
        EnsureForegroundActivated(targetWindow);

        if (!IsPointOnTargetProcess(targetWindow, screenX, screenY))
        {
            Thread.Sleep(120);
            EnsureForegroundActivated(targetWindow);
            if (!IsPointOnTargetProcess(targetWindow, screenX, screenY))
            {
                IntPtr hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = screenX, Y = screenY });
                IntPtr root = hit != IntPtr.Zero ? NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT) : IntPtr.Zero;
                string hitTitle = root != IntPtr.Zero ? NativeMethods.GetWindowTitle(root) : "unknown";
                NativeMethods.GetWindowThreadProcessId(root, out uint hitPid);
                string hitProc = SafetyGuard.GetProcessNameSafe((int)hitPid);
                throw new InvalidOperationException(
                    $"Point ({screenX}, {screenY}) is occluded by non-target window '{hitTitle}' ({hitProc}).");
            }
        }
    }

    private static bool IsPointOnTargetProcess(IntPtr targetWindow, int screenX, int screenY)
    {
        IntPtr hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = screenX, Y = screenY });
        if (hit == IntPtr.Zero) return false;

        IntPtr root = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT);
        if (root == targetWindow || hit == targetWindow) return true;

        NativeMethods.GetWindowThreadProcessId(targetWindow, out uint targetPid);
        NativeMethods.GetWindowThreadProcessId(root != IntPtr.Zero ? root : hit, out uint hitPid);

        if (hitPid == targetPid) return true;

        IntPtr rootOwner = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOTOWNER);
        return rootOwner == targetWindow;
    }

    private static (uint Down, uint Up) ResolveMouseButton(string button) =>
        button.Trim().ToLowerInvariant() switch
        {
            "left" or "l" => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP),
            "right" or "r" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP),
            "middle" or "m" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP),
            _ => throw new ArgumentException($"Unsupported mouse button '{button}'. Use left, right, or middle.")
        };

    private static void MoveMouse(int screenX, int screenY)
    {
        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round(((screenX - vx) * 65535.0) / Math.Max(1, vw - 1));
        int absY = (int)Math.Round(((screenY - vy) * 65535.0) / Math.Max(1, vh - 1));

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = Math.Clamp(absX, 0, 65535),
                    dy = Math.Clamp(absY, 0, 65535),
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK
                }
            }
        };
        SendInputs([input]);
    }

    private static void SendMouseFlags(uint flags)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT { dwFlags = flags }
            }
        };
        SendInputs([input]);
    }

    private static void SendMouseWheel(uint flag, int delta)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dwFlags = flag,
                    mouseData = delta
                }
            }
        };
        SendInputs([input]);
    }

    private readonly record struct ModifierFlags(bool Ctrl, bool Shift, bool Alt);
    private readonly record struct ResolvedMainKey(ushort Vk, bool Extended, char? CharForWmChar);

    private static (ModifierFlags Mods, ResolvedMainKey MainKey) ParseKeyChord(string keySpec, IntPtr hkl)
    {
        var tokens = keySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) throw new ArgumentException("Empty key specification.");

        bool ctrl = false, shift = false, alt = false;
        ResolvedMainKey? main = null;

        foreach (string token in tokens)
        {
            string lower = token.ToLowerInvariant();
            if (lower is "ctrl" or "control" or "control_l" or "control_r")
            {
                ctrl = true;
                continue;
            }
            if (lower is "shift" or "shift_l" or "shift_r")
            {
                shift = true;
                continue;
            }
            if (lower is "alt" or "alt_l" or "alt_r")
            {
                alt = true;
                continue;
            }

            if (SpecialKeyMap.TryGetValue(token, out var special))
            {
                main = new ResolvedMainKey(special.Vk, special.Extended, null);
                continue;
            }

            // Layout-aware punctuation & character resolution via VkKeyScanEx
            char? ch = null;
            if (NamedCharMap.TryGetValue(token, out char mappedChar))
            {
                ch = mappedChar;
            }
            else if (token.Length == 1)
            {
                ch = token[0];
            }

            if (ch.HasValue)
            {
                short vkScan = NativeMethods.VkKeyScanEx(ch.Value, hkl != IntPtr.Zero ? hkl : NativeMethods.GetKeyboardLayout(0));
                if (vkScan == -1)
                {
                    throw new ArgumentException($"Character '{ch.Value}' cannot be mapped on the target keyboard layout. Use type_text for arbitrary Unicode characters.");
                }
                ushort vk = (ushort)(vkScan & 0xFF);
                int shiftState = (vkScan >> 8) & 0xFF;
                if ((shiftState & 1) != 0) shift = true;
                if ((shiftState & 2) != 0) ctrl = true;
                if ((shiftState & 4) != 0) alt = true;
                main = new ResolvedMainKey(vk, false, ch.Value);
                continue;
            }

            throw new ArgumentException($"Unknown key name '{token}'. Use X11 keysym or standard key names (e.g. Return, Tab, Control_L+s, KP_0).");
        }

        if (main == null)
        {
            throw new ArgumentException($"Key chord '{keySpec}' must include a non-modifier key.");
        }

        return (new ModifierFlags(ctrl, shift, alt), main.Value);
    }

    private static NativeMethods.INPUT MakeKeyInput(ushort vk, bool extended, bool keyUp, IntPtr hkl)
    {
        ushort scan = (ushort)(hkl != IntPtr.Zero
            ? NativeMethods.MapVirtualKeyEx(vk, NativeMethods.MAPVK_VK_TO_VSC, hkl)
            : NativeMethods.MapVirtualKey(vk, NativeMethods.MAPVK_VK_TO_VSC));
        uint flags = 0;
        if (extended) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= NativeMethods.KEYEVENTF_KEYUP;

        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = flags
                }
            }
        };
    }

    private static NativeMethods.INPUT MakeUnicodeInput(char ch, bool keyUp)
    {
        uint flags = NativeMethods.KEYEVENTF_UNICODE;
        if (keyUp) flags |= NativeMethods.KEYEVENTF_KEYUP;
        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = 0,
                    wScan = ch,
                    dwFlags = flags
                }
            }
        };
    }

    private static void SendInputs(NativeMethods.INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent != inputs.Length)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"SendInput failed (sent {sent}/{inputs.Length}, Win32 error {err}). The target window may be running elevated (Administrator) while Antigravity is non-elevated.");
        }
    }

    private static string FormatCfHtml(string htmlFragment)
    {
        const string header =
            "Version:0.9\r\n" +
            "StartHTML:0000000000\r\n" +
            "EndHTML:0000000000\r\n" +
            "StartFragment:0000000000\r\n" +
            "EndFragment:0000000000\r\n";
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";

        int startHtml = Encoding.UTF8.GetByteCount(header);
        int startFragment = startHtml + Encoding.UTF8.GetByteCount(prefix);
        int endFragment = startFragment + Encoding.UTF8.GetByteCount(htmlFragment);
        int endHtml = endFragment + Encoding.UTF8.GetByteCount(suffix);

        return $"Version:0.9\r\n" +
               $"StartHTML:{startHtml:D10}\r\n" +
               $"EndHTML:{endHtml:D10}\r\n" +
               $"StartFragment:{startFragment:D10}\r\n" +
               $"EndFragment:{endFragment:D10}\r\n" +
               prefix + htmlFragment + suffix;
    }
}
