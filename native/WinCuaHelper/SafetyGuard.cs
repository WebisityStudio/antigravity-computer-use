using System.Diagnostics;
using System.IO;

namespace WinCuaHelper;

internal static class SafetyGuard
{
    private static readonly HashSet<string> BlockedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // Terminals, shells & script hosts (Item 12)
        "windowsterminal",
        "wt",
        "openconsole",
        "cmd",
        "powershell",
        "powershell_ise",
        "pwsh",
        "conhost",
        "wsl",
        "wslhost",
        "bash",
        "sh",
        "zsh",
        "git-bash",
        "mintty",
        "alacritty",
        "wezterm-gui",
        "kitty",
        "hyper",
        "tabby",
        "wscript",
        "cscript",
        "mshta",

        // Windows lock, login, elevation, credential, security & registry tools
        "lockapp",
        "logonui",
        "consent",
        "credentialuibroker",
        "cmdkey",
        "runas",
        "sechealthui",
        "msascuil",
        "securityhealthsystray",
        "smartscreen",
        "mmc",
        "regedit",
        "regedt32",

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

    // Item 12: Block console / terminal window classes regardless of process name (e.g. node.exe/python.exe console)
    private static readonly HashSet<string> BlockedWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConsoleWindowClass",
        "CASCADIA_HOSTING_WINDOW_CLASS",
        "mintty",
        "PseudoConsoleWindow"
    };

    // Blocked friendly names / Store AUMID fragments for shells, terminals & registry tools
    private static readonly string[] BlockedAppNameKeywords =
    [
        "command prompt",
        "windows powershell",
        "powershell",
        "windows terminal",
        "registry editor",
        "git bash",
        "ubuntu",
        "debian",
        "kali linux",
        "windows subsystem for linux"
    ];

    private static readonly string[] BlockedStoreAumidFragments =
    [
        "windowsterminal",
        "powershell",
        "canonicalgrouplimited",
        "debian",
        "kalilinux",
        "opensuse",
        "suse",
        "wsl"
    ];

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

        // Item 12: Block console / terminal window classes even if hosted by node.exe / python.exe / custom exe
        if (BlockedWindowClasses.Contains(className))
        {
            return $"SAFETY_DENY: Automating console/terminal window class '{className}' (process '{procName}', window '{title}') is blocked by Windows Computer Use safety policy.";
        }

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

    public static bool IsAppDisplayNameBlocked(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return false;
        string trimmed = displayName.Trim();
        if (IsProcessBlocked(trimmed)) return true;
        foreach (string kw in BlockedAppNameKeywords)
        {
            if (trimmed.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsStoreAumidBlocked(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return false;
        foreach (string frag in BlockedStoreAumidFragments)
        {
            if (aumid.Contains(frag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static (string TargetPath, string Arguments) ResolveShortcutTarget(string lnkPath)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return ("", "");
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return ("", "");
            dynamic? shortcut = shell.CreateShortcut(lnkPath);
            if (shortcut == null) return ("", "");

            string rawTarget = shortcut.TargetPath as string ?? "";
            string rawArgs = shortcut.Arguments as string ?? "";
            string expanded = string.IsNullOrWhiteSpace(rawTarget)
                ? ""
                : Environment.ExpandEnvironmentVariables(rawTarget.Trim());
            return (expanded, rawArgs.Trim());
        }
        catch
        {
            return ("", "");
        }
    }

    public static bool IsShortcutTargetBlocked(string lnkPath, out string? reason)
    {
        reason = null;
        string lnkName = Path.GetFileNameWithoutExtension(lnkPath);
        if (IsAppDisplayNameBlocked(lnkName))
        {
            reason = $"Shortcut '{lnkName}' matches a blocked application name.";
            return true;
        }

        var (targetPath, args) = ResolveShortcutTarget(lnkPath);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            // Cannot verify target of shortcut — deny when launching explicitly or hide suspicious entries
            return false;
        }

        string ext = Path.GetExtension(targetPath);
        if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"Shortcut '{lnkName}' targets non-executable '{Path.GetFileName(targetPath)}'.";
            return true;
        }

        string targetName = Path.GetFileNameWithoutExtension(targetPath);
        if (IsProcessBlocked(targetName))
        {
            reason = $"Shortcut '{lnkName}' resolves to blocked process '{targetName}.exe'.";
            return true;
        }

        // Also reject shortcuts whose arguments chain into a blocked shell/script host
        if (!string.IsNullOrWhiteSpace(args))
        {
            string lowerArgs = args.ToLowerInvariant();
            if (lowerArgs.Contains("cmd.exe") ||
                lowerArgs.Contains("powershell") ||
                lowerArgs.Contains("pwsh") ||
                lowerArgs.Contains("wscript") ||
                lowerArgs.Contains("cscript") ||
                lowerArgs.Contains("mshta") ||
                lowerArgs.Contains("regedit") ||
                lowerArgs.Contains(".bat") ||
                lowerArgs.Contains(".cmd") ||
                lowerArgs.Contains(".ps1"))
            {
                reason = $"Shortcut '{lnkName}' passes shell/script arguments.";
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

    // Preliminary check on raw user appSpec before lookup
    public static void EnsureAppLaunchAllowed(string appSpec)
    {
        EnsureDesktopUnlocked();
        if (string.IsNullOrWhiteSpace(appSpec))
        {
            throw new ArgumentException("App identifier cannot be empty.");
        }

        string cleaned = appSpec.Trim().Trim('"');
        if (IsAppDisplayNameBlocked(cleaned))
        {
            throw new InvalidOperationException($"SAFETY_DENY: Launching '{appSpec}' is blocked by Windows Computer Use safety policy.");
        }

        string fileName = Path.GetFileNameWithoutExtension(cleaned);
        if (IsProcessBlocked(fileName))
        {
            throw new InvalidOperationException($"SAFETY_DENY: Launching '{appSpec}' is blocked by Windows Computer Use safety policy.");
        }

        if (cleaned.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            if (!cleaned.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SAFETY_DENY: Shell URI '{appSpec}' is not allowed. Only shell:AppsFolder\\... Store apps are permitted.");
            }
            if (IsStoreAumidBlocked(cleaned))
            {
                throw new InvalidOperationException($"SAFETY_DENY: Launching Store app '{appSpec}' is blocked by Windows Computer Use safety policy.");
            }
            return;
        }

        // If caller explicitly passed a file path (exists or has path separator) or a known script/non-exe extension, block non-(.exe/.lnk) immediately!
        string ext = Path.GetExtension(cleaned);
        bool looksLikePath = cleaned.Contains('\\') || cleaned.Contains('/') || cleaned.Contains(':') || File.Exists(cleaned);
        if (!string.IsNullOrEmpty(ext) &&
            !cleaned.Contains('!') && // Store AUMIDs like Foo.Bar_hash!App have dots before '!'
            !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            bool isBlockedScriptExt = ext.ToLowerInvariant() is
                ".bat" or ".cmd" or ".ps1" or ".psm1" or ".vbs" or ".vbe" or ".js" or ".jse" or
                ".wsf" or ".wsh" or ".hta" or ".msc" or ".reg" or ".scr" or ".pif" or ".com" or
                ".msi" or ".sh" or ".py" or ".url";
            if (looksLikePath || isBlockedScriptExt)
            {
                throw new InvalidOperationException(
                    $"SAFETY_DENY: Launching '{appSpec}' (extension '{ext}') is blocked. Only .exe executables, verified .lnk shortcuts, and Microsoft Store apps are allowed.");
            }
        }
    }

    // Final strict validation on the resolved target right before process creation (Item 12)
    public static void EnsureResolvedLaunchTargetAllowed(string resolvedTarget)
    {
        EnsureDesktopUnlocked();
        if (string.IsNullOrWhiteSpace(resolvedTarget))
        {
            throw new ArgumentException("Resolved launch target cannot be empty.");
        }

        string cleaned = resolvedTarget.Trim().Trim('"');

        // 1. Packaged Microsoft Store app via shell:AppsFolder\<AUMID>
        if (cleaned.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
        {
            if (IsStoreAumidBlocked(cleaned))
            {
                throw new InvalidOperationException($"SAFETY_DENY: Launching Store app '{cleaned}' is blocked by Windows Computer Use safety policy.");
            }
            return;
        }

        // Reject any other shell: URI
        if (cleaned.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"SAFETY_DENY: Shell URI '{cleaned}' is blocked by safety policy.");
        }

        // Reject URL schemes (http:, ms-settings:, etc. that ShellExecute would run)
        if (cleaned.Contains("://", StringComparison.Ordinal) && !File.Exists(cleaned))
        {
            throw new InvalidOperationException($"SAFETY_DENY: Launching URL/protocol '{cleaned}' is blocked. Only .exe, verified .lnk, and Store apps are allowed.");
        }

        string ext = Path.GetExtension(cleaned);
        if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(cleaned))
            {
                throw new InvalidOperationException($"Shortcut file not found: '{cleaned}'.");
            }

            if (IsShortcutTargetBlocked(cleaned, out string? reason))
            {
                throw new InvalidOperationException($"SAFETY_DENY: {reason}");
            }

            var (targetPath, _) = ResolveShortcutTarget(cleaned);
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                throw new InvalidOperationException(
                    $"SAFETY_DENY: Could not resolve executable target for shortcut '{cleaned}'. Launch the .exe or Store AUMID directly.");
            }
            // Recursively verify the resolved .exe target
            EnsureResolvedLaunchTargetAllowed(targetPath);
            return;
        }

        if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SAFETY_DENY: Launching '{cleaned}' is blocked. Only .exe applications, verified .lnk shortcuts, and Microsoft Store apps are allowed.");
        }

        string procName = Path.GetFileNameWithoutExtension(cleaned);
        if (IsProcessBlocked(procName))
        {
            throw new InvalidOperationException($"SAFETY_DENY: Launching '{cleaned}' is blocked by Windows Computer Use safety policy.");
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
