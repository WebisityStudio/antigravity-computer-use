using System.Diagnostics;
using System.IO;

namespace WinCuaHelper;

internal static class SafetyGuard
{
    private static readonly HashSet<string> BlockedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // Terminals & shells
        "windowsterminal",
        "openconsole",
        "cmd",
        "powershell",
        "pwsh",
        "conhost",
        "mintty",
        "alacritty",
        "wezterm-gui",
        "kitty",
        "hyper",
        "tabby",

        // Windows lock, login, elevation, credential, security & registry tools
        "lockapp",
        "logonui",
        "consent",
        "credentialuibroker",
        "sechealthui",
        "msascuil",
        "securityhealthsystray",
        "smartscreen",
        "mmc",
        "regedit",

        // Password managers
        "1password",
        "1password-browser-support",
        "bitwarden",
        "keepass",
        "keepassxc",
        "dashlane",
        "lastpass",
        "nordpass",
        "protonpass",
        "roboform",
        "enpass",
        "keeperpasswordmanager"
    };

    private static readonly HashSet<string> BlockedKeyModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "win", "windows", "lwin", "rwin", "meta", "meta_l", "meta_r",
        "super", "super_l", "super_r", "cmd", "command", "os", "gui"
    };

    private static bool AllowSelf =>
        string.Equals(Environment.GetEnvironmentVariable("AGY_CUA_ALLOW_SELF"), "1", StringComparison.OrdinalIgnoreCase);

    public static bool IsDesktopLocked()
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
            string proc = GetProcessNameSafe((int)pid);
            if (proc.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                proc.Equals("LogonUI", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        IntPtr hDesktop = NativeMethods.OpenInputDesktop(0, false, NativeMethods.DESKTOP_SWITCHDESKTOP);
        if (hDesktop == IntPtr.Zero)
        {
            return true;
        }
        NativeMethods.CloseDesktop(hDesktop);
        return false;
    }

    public static void EnsureDesktopUnlocked()
    {
        if (IsDesktopLocked())
        {
            throw new InvalidOperationException("DESKTOP_LOCKED: The Windows desktop is locked. Ask the user to unlock the desktop before continuing.");
        }
    }

    public static string? GetWindowBlockReason(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
        {
            return "Window handle is invalid or no longer exists.";
        }

        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
        {
            return "Cannot automate the Computer Use helper overlay itself.";
        }

        string procName = GetProcessNameSafe((int)pid);
        string title = NativeMethods.GetWindowTitle(hWnd);
        string className = NativeMethods.GetWindowClass(hWnd);

        if (IsProcessBlocked(procName, title))
        {
            return $"SAFETY_DENY: Automating '{procName}' (window '{title}') is blocked by Windows Computer Use safety policy.";
        }

        // Block Windows Run dialog
        if (className == "#32770" &&
            procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
            title.Equals("Run", StringComparison.OrdinalIgnoreCase))
        {
            return "SAFETY_DENY: Automating the Windows Run dialog is blocked by safety policy.";
        }

        // Block UAC / Windows Security credential prompts
        if (title.Equals("Windows Security", StringComparison.OrdinalIgnoreCase) ||
            title.Equals("User Account Control", StringComparison.OrdinalIgnoreCase))
        {
            return $"SAFETY_DENY: Automating authentication/security dialog '{title}' is blocked by safety policy.";
        }

        return null;
    }

    public static bool IsProcessBlocked(string processName, string? windowTitle = null)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;

        string normalized = Path.GetFileNameWithoutExtension(processName.Trim());
        if (BlockedProcesses.Contains(normalized))
        {
            return true;
        }

        if (!AllowSelf && normalized.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            if (windowTitle.Contains("Windows Security", StringComparison.OrdinalIgnoreCase) ||
                windowTitle.Contains("1Password", StringComparison.OrdinalIgnoreCase) ||
                windowTitle.Contains("Bitwarden", StringComparison.OrdinalIgnoreCase) ||
                windowTitle.Contains("KeePass", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static void EnsureWindowAllowed(IntPtr hWnd)
    {
        EnsureDesktopUnlocked();
        string? reason = GetWindowBlockReason(hWnd);
        if (reason != null)
        {
            throw new InvalidOperationException(reason);
        }
    }

    public static void EnsureAppLaunchAllowed(string appSpec)
    {
        EnsureDesktopUnlocked();
        if (string.IsNullOrWhiteSpace(appSpec))
        {
            throw new ArgumentException("App identifier cannot be empty.");
        }

        string fileName = Path.GetFileNameWithoutExtension(appSpec.Trim().Trim('"'));
        if (IsProcessBlocked(fileName))
        {
            throw new InvalidOperationException($"SAFETY_DENY: Launching '{appSpec}' is blocked by Windows Computer Use safety policy.");
        }
    }

    public static void EnsureKeyChordAllowed(string keySpec)
    {
        EnsureDesktopUnlocked();
        if (string.IsNullOrWhiteSpace(keySpec))
        {
            throw new ArgumentException("Key specification cannot be empty.");
        }

        var parts = keySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool hasCtrl = false, hasAlt = false, hasShift = false, hasDel = false, hasEsc = false;

        foreach (string part in parts)
        {
            if (BlockedKeyModifiers.Contains(part))
            {
                throw new InvalidOperationException($"SAFETY_DENY: Key chord '{keySpec}' uses a blocked Windows/Meta/Super key.");
            }

            string lower = part.ToLowerInvariant();
            if (lower is "ctrl" or "control" or "control_l" or "control_r") hasCtrl = true;
            else if (lower is "alt" or "alt_l" or "alt_r") hasAlt = true;
            else if (lower is "shift" or "shift_l" or "shift_r") hasShift = true;
            else if (lower is "del" or "delete") hasDel = true;
            else if (lower is "esc" or "escape") hasEsc = true;
        }

        if (hasCtrl && hasAlt && hasDel)
        {
            throw new InvalidOperationException("SAFETY_DENY: Ctrl+Alt+Delete is blocked.");
        }
        if (hasCtrl && hasShift && hasEsc)
        {
            throw new InvalidOperationException("SAFETY_DENY: Ctrl+Shift+Escape is blocked.");
        }
    }

    public static string GetProcessNameSafe(int pid)
    {
        if (pid <= 0) return string.Empty;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string GetProcessPathSafe(int pid)
    {
        if (pid <= 0) return string.Empty;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.MainModule?.FileName ?? proc.ProcessName;
        }
        catch
        {
            return GetProcessNameSafe(pid);
        }
    }
}
