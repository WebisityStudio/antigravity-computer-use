using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinCuaHelper;

internal sealed class EscapeKillSwitch : IDisposable
{
    private IntPtr _hookId = IntPtr.Zero;
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private volatile bool _armed;
    private volatile bool _cancelled;

    public event Action? EscPressed;

    public bool IsCancelled => _cancelled;
    public bool HookInstalled => _hookId != IntPtr.Zero;

    public EscapeKillSwitch()
    {
        _proc = HookCallback;
    }

    public void InstallOnUiThread()
    {
        if (_hookId != IntPtr.Zero) return;
        using Process curProc = Process.GetCurrentProcess();
        using ProcessModule? curMod = curProc.MainModule;
        IntPtr hMod = NativeMethods.GetModuleHandle(curMod?.ModuleName);
        _hookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, hMod, 0);
        if (_hookId == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            Console.Error.WriteLine($"[WinCuaHelper] WARNING: Failed to install Esc kill-switch keyboard hook (Win32 error {err}). Esc cancellation will be unavailable.");
            Console.Error.Flush();
        }
    }

    public void Arm()
    {
        _armed = true;
    }

    public void Disarm()
    {
        _armed = false;
    }

    public void TriggerCancel()
    {
        _cancelled = true;
        _armed = false;
        try
        {
            EscPressed?.Invoke();
        }
        catch { }
    }

    public void ResetCancellation()
    {
        _cancelled = false;
    }

    public void ThrowIfCancelled()
    {
        if (_cancelled)
        {
            throw new OperationCanceledException("USER_CANCELLED: Computer Use was cancelled by the user pressing Esc. Stop issuing app input until the next turn.");
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _armed)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
            {
                var kbd = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                bool isInjected = (kbd.flags & NativeMethods.LLKHF_INJECTED) != 0;
                if (!isInjected && kbd.vkCode == NativeMethods.VK_ESCAPE)
                {
                    _cancelled = true;
                    _armed = false;
                    try
                    {
                        EscPressed?.Invoke();
                    }
                    catch
                    {
                        // Never crash inside low-level keyboard hook
                    }
                }
            }
        }
        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
