using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace WinCuaHelper;

internal sealed class InputInjector
{
    private readonly EscapeKillSwitch _killSwitch;
    private readonly Dispatcher _uiDispatcher;

    private static readonly Dictionary<string, (ushort Vk, bool Extended)> KeyMap = new(StringComparer.OrdinalIgnoreCase)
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

        // Punctuation (US OEM keysyms)
        ["semicolon"] = (0xBA, false), [";"] = (0xBA, false), ["colon"] = (0xBA, false),
        ["equal"] = (0xBB, false), ["="] = (0xBB, false), ["plus"] = (0xBB, false),
        ["comma"] = (0xBC, false), [","] = (0xBC, false), ["less"] = (0xBC, false),
        ["minus"] = (0xBD, false), ["-"] = (0xBD, false), ["underscore"] = (0xBD, false),
        ["period"] = (0xBE, false), ["."] = (0xBE, false), ["greater"] = (0xBE, false),
        ["slash"] = (0xBF, false), ["/"] = (0xBF, false), ["question"] = (0xBF, false),
        ["grave"] = (0xC0, false), ["`"] = (0xC0, false), ["asciitilde"] = (0xC0, false),
        ["bracketleft"] = (0xDB, false), ["["] = (0xDB, false), ["braceleft"] = (0xDB, false),
        ["backslash"] = (0xDC, false), ["\\"] = (0xDC, false), ["bar"] = (0xDC, false),
        ["bracketright"] = (0xDD, false), ["]"] = (0xDD, false), ["braceright"] = (0xDD, false),
        ["apostrophe"] = (0xDE, false), ["'"] = (0xDE, false), ["quotedbl"] = (0xDE, false),
    };

    public InputInjector(EscapeKillSwitch killSwitch, Dispatcher uiDispatcher)
    {
        _killSwitch = killSwitch;
        _uiDispatcher = uiDispatcher;
    }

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
            Thread.Sleep(14);
            SendMouseFlags(upFlag);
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
        Thread.Sleep(35);

        const int steps = 14;
        for (int i = 1; i <= steps; i++)
        {
            if (_killSwitch.IsCancelled)
            {
                SendMouseFlags(upFlag);
                _killSwitch.ThrowIfCancelled();
            }
            double t = (double)i / steps;
            int ix = fromX + (int)Math.Round((toX - fromX) * t);
            int iy = fromY + (int)Math.Round((toY - fromY) * t);
            MoveMouse(ix, iy);
            Thread.Sleep(12);
        }

        SendMouseFlags(upFlag);
        Thread.Sleep(120);
    }

    public void ScrollAt(IntPtr targetWindow, int screenX, int screenY, int scrollX, int scrollY)
    {
        _killSwitch.ThrowIfCancelled();
        EnsurePointTargetsWindow(targetWindow, screenX, screenY);

        MoveMouse(screenX, screenY);
        Thread.Sleep(25);

        // Convention matches Codex: positive scrollY scrolls DOWN (negative Windows wheel delta),
        // negative scrollY scrolls UP (positive Windows wheel delta).
        if (scrollY != 0)
        {
            int delta = -scrollY;
            SendMouseWheel(NativeMethods.MOUSEEVENTF_WHEEL, delta);
        }
        if (scrollX != 0)
        {
            SendMouseWheel(NativeMethods.MOUSEEVENTF_HWHEEL, scrollX);
        }

        Thread.Sleep(120);
    }

    public void PressKey(IntPtr targetWindow, string keySpec)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureKeyChordAllowed(keySpec);
        WindowDiscovery.ActivateWindow(targetWindow);

        var tokens = keySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            throw new ArgumentException("Empty key specification.");
        }

        var keys = new List<(ushort Vk, bool Extended)>();
        foreach (string token in tokens)
        {
            keys.Add(ResolveKey(token));
        }

        var inputs = new List<NativeMethods.INPUT>(keys.Count * 2);
        // Key down in order
        foreach (var k in keys)
        {
            inputs.Add(MakeKeyInput(k.Vk, k.Extended, keyUp: false));
        }
        // Key up in reverse order
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            inputs.Add(MakeKeyInput(keys[i].Vk, keys[i].Extended, keyUp: true));
        }

        SendInputs(inputs.ToArray());
        Thread.Sleep(45);
    }

    public void TypeText(IntPtr targetWindow, string text)
    {
        _killSwitch.ThrowIfCancelled();
        SafetyGuard.EnsureWindowAllowed(targetWindow);
        WindowDiscovery.ActivateWindow(targetWindow);

        if (string.IsNullOrEmpty(text)) return;

        // Send in fast chunks while keeping Esc kill-switch responsive on long strings
        const int chunkSize = 64;
        for (int offset = 0; offset < text.Length; offset += chunkSize)
        {
            _killSwitch.ThrowIfCancelled();
            int len = Math.Min(chunkSize, text.Length - offset);
            var inputs = new List<NativeMethods.INPUT>(len * 2);
            for (int i = 0; i < len; i++)
            {
                char ch = text[offset + i];
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    inputs.Add(MakeKeyInput(0x0D, false, false));
                    inputs.Add(MakeKeyInput(0x0D, false, true));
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
        WindowDiscovery.ActivateWindow(targetWindow);

        _uiDispatcher.Invoke(() =>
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
        });

        Thread.Sleep(40);
        PressKey(targetWindow, "Control_L+v");
        Thread.Sleep(120);
    }

    private void EnsurePointTargetsWindow(IntPtr targetWindow, int screenX, int screenY)
    {
        SafetyGuard.EnsureWindowAllowed(targetWindow);
        WindowDiscovery.ActivateWindow(targetWindow);

        if (!IsPointOnTargetProcess(targetWindow, screenX, screenY))
        {
            // One retry after foreground activation settles
            Thread.Sleep(120);
            WindowDiscovery.ActivateWindow(targetWindow);
            if (!IsPointOnTargetProcess(targetWindow, screenX, screenY))
            {
                IntPtr hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = screenX, Y = screenY });
                IntPtr root = hit != IntPtr.Zero ? NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT) : IntPtr.Zero;
                string hitTitle = root != IntPtr.Zero ? NativeMethods.GetWindowTitle(root) : "unknown";
                NativeMethods.GetWindowThreadProcessId(root, out uint hitPid);
                string hitProc = SafetyGuard.GetProcessNameSafe((int)hitPid);
                throw new InvalidOperationException(
                    $"Point ({screenX}, {screenY}) is occluded by non-target window '{hitTitle}' ({hitProc}). Activate the target window and refresh state before retrying.");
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

        // UWP / ApplicationFrameHost wraps child content in another PID; check owner chain too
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

    private static (ushort Vk, bool Extended) ResolveKey(string token)
    {
        if (KeyMap.TryGetValue(token, out var mapped))
        {
            return mapped;
        }

        if (token.Length == 1)
        {
            char c = token[0];
            if (c >= 'a' && c <= 'z') return ((ushort)(c - 'a' + 0x41), false);
            if (c >= 'A' && c <= 'Z') return ((ushort)c, false);
            if (c >= '0' && c <= '9') return ((ushort)c, false);

            short vkScan = NativeMethods.VkKeyScanEx(c, NativeMethods.GetKeyboardLayout(0));
            if (vkScan != -1)
            {
                return ((ushort)(vkScan & 0xFF), false);
            }
        }

        throw new ArgumentException($"Unknown key name '{token}'. Use X11 keysym or standard key names (e.g. Return, Tab, Control_L+s, KP_0).");
    }

    private static NativeMethods.INPUT MakeKeyInput(ushort vk, bool extended, bool keyUp)
    {
        ushort scan = (ushort)NativeMethods.MapVirtualKey(vk, NativeMethods.MAPVK_VK_TO_VSC);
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
        if (sent == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"SendInput failed (Win32 error {err}). The target window may be running elevated (Administrator) while Antigravity is non-elevated.");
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
