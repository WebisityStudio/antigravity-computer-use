using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace WinCuaHelper;

internal static class WindowDiscovery
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "EdgeUiInputTopWndClass",
        "DummyDWMListenerWindow",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "MultitaskingViewFrame",
        "TaskListThumbnailWnd"
    };

    private static readonly object InstalledCacheLock = new();
    private static List<(string Name, string Target)>? _installedAppsCache;
    private static DateTime _installedAppsCachedAtUtc = DateTime.MinValue;
    private static readonly TimeSpan InstalledCacheTtl = TimeSpan.FromSeconds(120);

    public static void PrewarmInstalledAppsCache()
    {
        _ = Task.Run(() =>
        {
            try { GetInstalledAppsCached(); } catch { }
        });
    }

    private static List<(string Name, string Target)> GetInstalledAppsCached(bool forceRefresh = false)
    {
        lock (InstalledCacheLock)
        {
            if (!forceRefresh && _installedAppsCache != null && (DateTime.UtcNow - _installedAppsCachedAtUtc) < InstalledCacheTtl)
            {
                return _installedAppsCache;
            }
        }

        var fresh = DiscoverInstalledApps();
        lock (InstalledCacheLock)
        {
            _installedAppsCache = fresh;
            _installedAppsCachedAtUtc = DateTime.UtcNow;
            return fresh;
        }
    }

    private static readonly Dictionary<string, string> WellKnownApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = "notepad.exe",
        ["calculator"] = "calc.exe",
        ["calc"] = "calc.exe",
        ["paint"] = "mspaint.exe",
        ["mspaint"] = "mspaint.exe",
        ["explorer"] = "explorer.exe",
        ["file explorer"] = "explorer.exe",
        ["wordpad"] = "wordpad.exe",
        ["snipping tool"] = "SnippingTool.exe"
    };

    public static List<WindowDto> ListWindows(bool includeBlocked = false)
    {
        SafetyGuard.EnsureDesktopUnlocked();

        var result = new List<WindowDto>();
        IntPtr fg = NativeMethods.GetForegroundWindow();
        int selfPid = Environment.ProcessId;

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;
            if (NativeMethods.IsWindowCloaked(hWnd)) return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == (uint)selfPid) return true;

            // Skip owned tool/popup windows here; top-level app windows have no owner
            if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != IntPtr.Zero) return true;

            int exStyle = NativeMethods.GetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE);
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;

            string className = NativeMethods.GetWindowClass(hWnd);
            if (IgnoredClasses.Contains(className)) return true;

            string title = NativeMethods.GetWindowTitle(hWnd);
            bool isMinimized = NativeMethods.IsIconic(hWnd);
            var rect = NativeMethods.GetAccurateWindowRect(hWnd);

            if (!isMinimized && (rect.Width < 30 || rect.Height < 30)) return true;
            if (string.IsNullOrWhiteSpace(title) && className != "ApplicationFrameWindow") return true;

            string procName = SafetyGuard.GetProcessNameSafe((int)pid);
            if (!includeBlocked && SafetyGuard.GetWindowBlockReason(hWnd) != null) return true;

            string procPath = SafetyGuard.GetProcessPathSafe((int)pid);
            uint dpi = NativeMethods.GetDpiForWindow(hWnd);
            double dpiScale = dpi > 0 ? Math.Round(dpi / 96.0, 3) : 1.0;

            result.Add(new WindowDto
            {
                Id = hWnd.ToInt64(),
                App = string.IsNullOrWhiteSpace(procPath) ? procName : procPath,
                ProcessName = procName,
                Pid = (int)pid,
                Title = title,
                ClassName = className,
                Bounds = new WindowBounds
                {
                    X = rect.Left,
                    Y = rect.Top,
                    Width = rect.Width,
                    Height = rect.Height
                },
                IsMinimized = isMinimized,
                IsForeground = hWnd == fg,
                DpiScale = dpiScale
            });

            return true;
        }, IntPtr.Zero);

        return result;
    }

    public static List<IntPtr> ListOwnedPopupsAndDialogs(IntPtr targetWindow)
    {
        var popups = new List<IntPtr>();
        if (targetWindow == IntPtr.Zero || !NativeMethods.IsWindow(targetWindow)) return popups;

        NativeMethods.GetWindowThreadProcessId(targetWindow, out uint targetPid);
        int selfPid = Environment.ProcessId;

        // EnumWindows visits in Z-order from top to bottom
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (hWnd == targetWindow) return true;
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;
            if (NativeMethods.IsWindowCloaked(hWnd)) return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == (uint)selfPid) return true;

            IntPtr owner = NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER);
            bool isOwnedByTarget = owner == targetWindow;
            bool isSamePidPopup = pid == targetPid && !NativeMethods.IsIconic(hWnd);

            if (!isOwnedByTarget && !isSamePidPopup) return true;

            string cls = NativeMethods.GetWindowClass(hWnd);
            if (IgnoredClasses.Contains(cls)) return true;

            var rect = NativeMethods.GetAccurateWindowRect(hWnd);
            if (rect.Width < 16 || rect.Height < 16) return true;

            // Include owned dialogs, popup menus (#32768), drop-downs, WinUI/WPF popups
            bool looksLikeTransient =
                isOwnedByTarget ||
                cls == "#32768" ||
                cls == "#32770" ||
                cls.Contains("Popup", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Menu", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("DropDown", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("Dialog", StringComparison.OrdinalIgnoreCase);

            if (looksLikeTransient && SafetyGuard.GetWindowBlockReason(hWnd) == null)
            {
                popups.Add(hWnd);
            }

            return true;
        }, IntPtr.Zero);

        return popups;
    }

    public static WindowDto GetWindow(long windowId)
    {
        IntPtr hWnd = new(windowId);
        SafetyGuard.EnsureWindowAllowed(hWnd);

        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        string procName = SafetyGuard.GetProcessNameSafe((int)pid);
        string procPath = SafetyGuard.GetProcessPathSafe((int)pid);
        var rect = NativeMethods.GetAccurateWindowRect(hWnd);
        uint dpi = NativeMethods.GetDpiForWindow(hWnd);

        return new WindowDto
        {
            Id = windowId,
            App = string.IsNullOrWhiteSpace(procPath) ? procName : procPath,
            ProcessName = procName,
            Pid = (int)pid,
            Title = NativeMethods.GetWindowTitle(hWnd),
            ClassName = NativeMethods.GetWindowClass(hWnd),
            Bounds = new WindowBounds
            {
                X = rect.Left,
                Y = rect.Top,
                Width = rect.Width,
                Height = rect.Height
            },
            IsMinimized = NativeMethods.IsIconic(hWnd),
            IsForeground = NativeMethods.GetForegroundWindow() == hWnd,
            DpiScale = dpi > 0 ? Math.Round(dpi / 96.0, 3) : 1.0
        };
    }

    public static List<AppDto> ListApps()
    {
        var openWindows = ListWindows();
        var appsById = new Dictionary<string, AppDto>(StringComparer.OrdinalIgnoreCase);

        // 1. Add currently running apps with their open windows
        foreach (var win in openWindows)
        {
            string key = string.IsNullOrWhiteSpace(win.App) ? win.ProcessName : win.App;
            if (!appsById.TryGetValue(key, out var app))
            {
                string display = string.IsNullOrWhiteSpace(win.ProcessName)
                    ? Path.GetFileNameWithoutExtension(key)
                    : win.ProcessName;
                app = new AppDto
                {
                    Id = key,
                    DisplayName = display,
                    IsRunning = true,
                    Windows = new List<WindowDto>()
                };
                appsById[key] = app;
            }
            app.Windows.Add(win);
        }

        // 2. Discover Start Menu shortcuts (.lnk) and App Paths registry entries
        var discoveredNames = new HashSet<string>(
            appsById.Values.Select(a => a.DisplayName),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (name, target) in GetInstalledAppsCached())
        {
            if (SafetyGuard.IsProcessBlocked(Path.GetFileNameWithoutExtension(target), name)) continue;
            if (appsById.ContainsKey(target) || discoveredNames.Contains(name)) continue;

            appsById[target] = new AppDto
            {
                Id = target,
                DisplayName = name,
                IsRunning = false,
                Windows = new List<WindowDto>()
            };
            discoveredNames.Add(name);
        }

        // Put running apps first, then alphabetical
        return appsById.Values
            .OrderByDescending(a => a.IsRunning)
            .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static void LaunchApp(string appSpec, bool background = true)
    {
        SafetyGuard.EnsureAppLaunchAllowed(appSpec);

        IntPtr prevForeground = background ? NativeMethods.GetForegroundWindow() : IntPtr.Zero;
        var existingHwnds = background
            ? new HashSet<long>(ListWindows(includeBlocked: true).Select(w => w.Id))
            : null;

        string resolved = appSpec.Trim();
        if (WellKnownApps.TryGetValue(resolved, out string? known))
        {
            resolved = known;
        }
        else if (!resolved.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) &&
                 !File.Exists(resolved) &&
                 !resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                 !resolved.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var installed = GetInstalledAppsCached();
            var match = installed.FirstOrDefault(x =>
                            x.Name.Equals(resolved, StringComparison.OrdinalIgnoreCase) ||
                            x.Target.Equals(resolved, StringComparison.OrdinalIgnoreCase))
                        switch
                        {
                            { Target: { Length: > 0 } } exact => exact,
                            _ => installed.FirstOrDefault(x =>
                                x.Name.Contains(resolved, StringComparison.OrdinalIgnoreCase) ||
                                x.Target.Contains(resolved, StringComparison.OrdinalIgnoreCase))
                        };
            if (!string.IsNullOrWhiteSpace(match.Target))
            {
                resolved = match.Target;
            }
        }

        SafetyGuard.EnsureAppLaunchAllowed(resolved);

        // Packaged MSIX / Store AUMIDs contain '!' (e.g. "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")
        if (resolved.Contains('!') && !File.Exists(resolved) && !resolved.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            resolved = $"shell:AppsFolder\\{resolved}";
        }

        int launchedPid = 0;
        bool launchedViaCreateProcess = false;

        // For direct .exe launches in background mode, use Win32 CreateProcess with SW_SHOWMINNOACTIVE
        // so the window never flashes on top of the user's active screen at startup.
        if (background &&
            !resolved.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) &&
            resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(resolved))
        {
            var si = new NativeMethods.STARTUPINFO
            {
                cb = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.STARTUPINFO>(),
                dwFlags = NativeMethods.STARTF_USESHOWWINDOW,
                wShowWindow = NativeMethods.SW_SHOWMINNOACTIVE
            };
            string workDir = Path.GetDirectoryName(resolved) ?? Environment.CurrentDirectory;
            if (NativeMethods.CreateProcess(
                resolved,
                $"\"{resolved}\"",
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                0,
                IntPtr.Zero,
                workDir,
                ref si,
                out var pi))
            {
                launchedPid = pi.dwProcessId;
                launchedViaCreateProcess = true;
                NativeMethods.CloseHandle(pi.hThread);
                NativeMethods.CloseHandle(pi.hProcess);
            }
        }

        if (!launchedViaCreateProcess)
        {
            ProcessStartInfo psi;
            if (resolved.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = resolved,
                    UseShellExecute = true
                };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = resolved,
                    UseShellExecute = true,
                    WindowStyle = background ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal
                };
            }

            var launchedProc = Process.Start(psi);
            try { launchedPid = launchedProc?.Id ?? 0; } catch { }
        }

        if (background && prevForeground != IntPtr.Zero && existingHwnds != null)
        {
            // Continuously guard for 6s in case WPF/WebView2/Electron/UWP ignores SW_SHOWMINNOACTIVE
            // or grabs focus a second time after its webview finishes initializing.
            var snapshotExisting = existingHwnds;
            IntPtr savedFg = prevForeground;
            string expectedProcName = Path.GetFileNameWithoutExtension(resolved);
            _ = Task.Run(() =>
            {
                var trackedNewWindows = new HashSet<long>();
                var deadline = DateTime.UtcNow.AddSeconds(6.0);
                while (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(45);

                    // Stop guarding immediately if the user physically presses the mouse button
                    if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0)
                    {
                        break;
                    }

                    IntPtr curFg = NativeMethods.GetForegroundWindow();
                    if (curFg == IntPtr.Zero || curFg == savedFg) continue;
                    long id = curFg.ToInt64();
                    if (snapshotExisting.Contains(id)) continue;

                    NativeMethods.GetWindowThreadProcessId(curFg, out uint curPid);
                    string procName = SafetyGuard.GetProcessNameSafe((int)curPid);
                    bool matchesLaunched =
                        trackedNewWindows.Contains(id) ||
                        (launchedPid > 0 && curPid == (uint)launchedPid) ||
                        procName.Equals(expectedProcName, StringComparison.OrdinalIgnoreCase) ||
                        procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);

                    if (matchesLaunched || trackedNewWindows.Count == 0)
                    {
                        trackedNewWindows.Add(id);
                        SendWindowToBackground(curFg, savedFg);
                    }
                }
            });
            Thread.Sleep(350);
        }
        else
        {
            Thread.Sleep(250);
        }
    }

    public static void EnsureRenderableInBackground(IntPtr hWnd)
    {
        SafetyGuard.EnsureWindowAllowed(hWnd);
        if (NativeMethods.IsIconic(hWnd))
        {
            IntPtr prevFg = NativeMethods.GetForegroundWindow();
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_SHOWNOACTIVATE);
            NativeMethods.SetWindowPos(
                hWnd,
                NativeMethods.HWND_BOTTOM,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            if (prevFg != IntPtr.Zero && prevFg != hWnd && NativeMethods.GetForegroundWindow() != prevFg)
            {
                RestoreForegroundQuietly(prevFg);
            }
            Thread.Sleep(100);
        }
    }

    public static bool IsChromiumOrWebViewWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd)) return false;
        string cls = NativeMethods.GetWindowClass(hWnd);
        if (cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase)) return true;

        bool hasChromeChild = false;
        NativeMethods.EnumChildWindows(hWnd, (child, _) =>
        {
            string c = NativeMethods.GetWindowClass(child);
            if (c.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("WebView", StringComparison.OrdinalIgnoreCase))
            {
                hasChromeChild = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return hasChromeChild;
    }

    public static void SendWindowToBackground(IntPtr hWnd, IntPtr restoreForeground)
    {
        if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd)) return;

        // First try zero-flash instant Z-order + thread-attached foreground restore (NO minimize animation!)
        if (restoreForeground != IntPtr.Zero && restoreForeground != hWnd && NativeMethods.IsWindow(restoreForeground))
        {
            uint curTid = NativeMethods.GetCurrentThreadId();
            uint thiefTid = NativeMethods.GetWindowThreadProcessId(hWnd, out _);
            uint rightTid = NativeMethods.GetWindowThreadProcessId(restoreForeground, out uint rightPid);

            NativeMethods.AllowSetForegroundWindow((int)rightPid);
            bool attachedThief = false;
            bool attachedRight = false;
            try
            {
                if (thiefTid != 0 && thiefTid != curTid)
                    attachedThief = NativeMethods.AttachThreadInput(curTid, thiefTid, true);
                if (rightTid != 0 && rightTid != curTid)
                    attachedRight = NativeMethods.AttachThreadInput(curTid, rightTid, true);

                NativeMethods.SetWindowPos(
                    hWnd,
                    NativeMethods.HWND_BOTTOM,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                NativeMethods.BringWindowToTop(restoreForeground);
                NativeMethods.SetForegroundWindow(restoreForeground);
            }
            finally
            {
                if (attachedRight) NativeMethods.AttachThreadInput(curTid, rightTid, false);
                if (attachedThief) NativeMethods.AttachThreadInput(curTid, thiefTid, false);
            }

            if (NativeMethods.GetForegroundWindow() == restoreForeground)
            {
                return;
            }
        }

        // Fallback if Windows still holds focus on the new window: disable DWM transition animation
        // while demoting via SW_MINIMIZE -> SW_SHOWNOACTIVATE so there is no flashing animation.
        int disable = 1;
        int enable = 0;
        NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disable, sizeof(int));
        try
        {
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_MINIMIZE);
            Thread.Sleep(30);
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_SHOWNOACTIVATE);
            NativeMethods.SetWindowPos(
                hWnd,
                NativeMethods.HWND_BOTTOM,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        finally
        {
            NativeMethods.DwmSetWindowAttribute(hWnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref enable, sizeof(int));
        }

        if (restoreForeground != IntPtr.Zero && restoreForeground != hWnd && NativeMethods.IsWindow(restoreForeground) &&
            NativeMethods.GetForegroundWindow() != restoreForeground)
        {
            RestoreForegroundQuietly(restoreForeground);
        }
    }

    public static void RestoreForegroundQuietly(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd)) return;
        if (NativeMethods.GetForegroundWindow() == hWnd) return;

        IntPtr curFg = NativeMethods.GetForegroundWindow();
        uint currentThread = NativeMethods.GetCurrentThreadId();
        uint fgThread = curFg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(curFg, out _) : 0;
        uint targetThread = NativeMethods.GetWindowThreadProcessId(hWnd, out uint targetPid);

        NativeMethods.AllowSetForegroundWindow((int)targetPid);
        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != currentThread)
                attachedFg = NativeMethods.AttachThreadInput(currentThread, fgThread, true);
            if (targetThread != 0 && targetThread != currentThread)
                attachedTarget = NativeMethods.AttachThreadInput(currentThread, targetThread, true);

            NativeMethods.BringWindowToTop(hWnd);
            NativeMethods.SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attachedTarget) NativeMethods.AttachThreadInput(currentThread, targetThread, false);
            if (attachedFg) NativeMethods.AttachThreadInput(currentThread, fgThread, false);
        }
    }

    public static bool ActivateWindow(IntPtr hWnd)
    {
        SafetyGuard.EnsureWindowAllowed(hWnd);

        bool wasInactive = NativeMethods.GetForegroundWindow() != hWnd;

        if (NativeMethods.IsIconic(hWnd))
        {
            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_RESTORE);
            Thread.Sleep(80);
            wasInactive = true;
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == hWnd) return false;

        uint currentThread = NativeMethods.GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        uint targetThread = NativeMethods.GetWindowThreadProcessId(hWnd, out uint targetPid);

        NativeMethods.AllowSetForegroundWindow((int)targetPid);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != currentThread)
            {
                attachedFg = NativeMethods.AttachThreadInput(currentThread, fgThread, true);
            }
            if (targetThread != 0 && targetThread != currentThread)
            {
                attachedTarget = NativeMethods.AttachThreadInput(currentThread, targetThread, true);
            }

            NativeMethods.BringWindowToTop(hWnd);
            NativeMethods.SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attachedTarget) NativeMethods.AttachThreadInput(currentThread, targetThread, false);
            if (attachedFg) NativeMethods.AttachThreadInput(currentThread, fgThread, false);
        }

        // Poll until foreground settles instead of blind long sleep
        for (int i = 0; i < 8; i++)
        {
            if (NativeMethods.GetForegroundWindow() == hWnd) break;
            Thread.Sleep(15);
        }
        // Small extra settle when waking Electron/Chromium renderer focus
        if (wasInactive) Thread.Sleep(45);
        return wasInactive;
    }

    private static List<(string Name, string Target)> DiscoverInstalledApps()
    {
        var results = new List<(string Name, string Target)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, string target)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(target)) return;
            if (seen.Add(name))
            {
                results.Add((name, target));
            }
        }

        // Well-known built-ins
        Add("Notepad", "notepad.exe");
        Add("Calculator", "calc.exe");
        Add("Paint", "mspaint.exe");
        Add("File Explorer", "explorer.exe");

        // Registry App Paths (HKLM & HKCU)
        foreach (RegistryKey root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (key == null) continue;
                foreach (string subName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = key.OpenSubKey(subName);
                        string? path = sub?.GetValue(null)?.ToString()?.Trim('"');
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        {
                            string display = Path.GetFileNameWithoutExtension(subName);
                            Add(display, path);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Start Menu .lnk shortcuts
        string[] startDirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs)
        ];

        foreach (string dir in startDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("README", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Help", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    Add(name, lnk);
                }
            }
            catch { }
        }

        // Packaged MSIX / Microsoft Store apps via Shell.Application AppsFolder
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType != null)
            {
                dynamic? shell = Activator.CreateInstance(shellType);
                dynamic? folder = shell?.NameSpace("shell:AppsFolder");
                dynamic? items = folder?.Items();
                if (items != null)
                {
                    foreach (dynamic item in items)
                    {
                        try
                        {
                            string? itemName = item.Name as string;
                            string? itemPath = item.Path as string;
                            if (!string.IsNullOrWhiteSpace(itemName) && !string.IsNullOrWhiteSpace(itemPath))
                            {
                                Add(itemName, itemPath);
                            }
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }

        return results;
    }
}
