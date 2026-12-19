import AppKit
import ApplicationServices
import CoreGraphics
import Foundation

final class WindowDiscovery {
    private static let cacheLock = NSLock()
    private static var installedCache: [(name: String, path: String, bundleId: String?)]?
    private static var cachedAt: Date = .distantPast
    private static let cacheTTL: TimeInterval = 120

    private static let ignoredOwners: Set<String> = [
        "Window Server",
        "Control Center",
        "Dock",
        "Notification Center",
        "Spotlight",
        "SystemUIServer",
        "Universal Control",
        "Wallpaper"
    ]

    static func prewarmInstalledAppsCache() {
        DispatchQueue.global(qos: .utility).async {
            _ = getInstalledAppsCached()
        }
    }

    private static func getInstalledAppsCached(forceRefresh: Bool = false) -> [(name: String, path: String, bundleId: String?)] {
        cacheLock.lock()
        if !forceRefresh, let cached = installedCache, Date().timeIntervalSince(cachedAt) < cacheTTL {
            cacheLock.unlock()
            return cached
        }
        cacheLock.unlock()

        let fresh = discoverInstalledApps()
        cacheLock.lock()
        installedCache = fresh
        cachedAt = Date()
        cacheLock.unlock()
        return fresh
    }

    static func listWindows(includeBlocked: Bool = false) throws -> [WindowDto] {
        try SafetyGuard.ensureDesktopUnlocked()

        // Section E fix: include minimized/offscreen app windows and regular-app popups/menus;
        // use uniquingKeysWith so duplicate PIDs (e.g. -1) never crash!
        let options: CGWindowListOption = [.excludeDesktopElements]
        guard let rawList = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] else {
            return []
        }

        let selfPid = ProcessInfo.processInfo.processIdentifier
        let frontPid = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? -1
        let runningByPid = Dictionary(
            NSWorkspace.shared.runningApplications.map { ($0.processIdentifier, $0) },
            uniquingKeysWith: { first, _ in first }
        )
        let primaryScale = NSScreen.main?.backingScaleFactor ?? 2.0

        var results: [WindowDto] = []
        for info in rawList {
            guard let layer = info[kCGWindowLayer as String] as? Int else { continue }
            guard let pidNum = info[kCGWindowOwnerPID as String] as? Int32, pidNum > 0 else { continue }
            if pidNum == selfPid { continue }

            let isOnscreen = (info[kCGWindowIsOnscreen as String] as? Bool) ?? false
            let alpha = (info[kCGWindowAlpha as String] as? Double) ?? 1.0
            let appObj = runningByPid[pidNum]
            let isRegularApp = appObj?.activationPolicy == .regular

            // Accept standard layer-0 windows (including minimized/offscreen windows of regular apps),
            // plus on-screen popup/sheet/menu layers (1..101) belonging to regular apps.
            let isNormalLayer = layer == 0
            let isPopupOrMenuLayer = layer > 0 && layer <= 101 && isOnscreen && isRegularApp
            if !isNormalLayer && !isPopupOrMenuLayer { continue }
            if alpha <= 0.01 { continue }

            guard let widNum = info[kCGWindowNumber as String] as? Int64 else { continue }
            let ownerName = (info[kCGWindowOwnerName as String] as? String) ?? ""
            if ignoredOwners.contains(ownerName) { continue }

            guard let boundsDict = info[kCGWindowBounds as String] as? [String: Any],
                  let rect = CGRect(dictionaryRepresentation: boundsDict as CFDictionary) else {
                continue
            }
            if rect.width < 30 || rect.height < 30 { continue }

            let title = (info[kCGWindowName as String] as? String) ?? ""
            // Skip invisible background helper windows that are neither on-screen nor titled
            if !isOnscreen && (!isRegularApp || title.isEmpty) { continue }

            let bundleId = appObj?.bundleIdentifier
            let appId = appObj?.bundleURL?.path ?? bundleId ?? ownerName

            if !includeBlocked && SafetyGuard.isProcessBlocked(processName: ownerName, bundleId: bundleId, title: title) {
                continue
            }

            let dto = WindowDto(
                id: widNum,
                app: appId,
                processName: ownerName,
                pid: pidNum,
                title: title.isEmpty ? ownerName : title,
                className: bundleId ?? ownerName,
                bounds: WindowBounds(
                    x: Int(rect.origin.x.rounded()),
                    y: Int(rect.origin.y.rounded()),
                    width: Int(rect.width.rounded()),
                    height: Int(rect.height.rounded())
                ),
                isMinimized: !isOnscreen,
                isForeground: pidNum == frontPid && isOnscreen,
                dpiScale: Double(primaryScale)
            )
            results.append(dto)
        }

        return results
    }

    static func getWindow(windowId: Int64) throws -> WindowDto {
        let windows = try listWindows(includeBlocked: true)
        guard let win = windows.first(where: { $0.id == windowId }) else {
            throw CuaError("Window \(windowId) not found or is no longer visible.")
        }
        try SafetyGuard.ensureWindowAllowed(win)
        return win
    }

    static func listApps() throws -> [AppDto] {
        let openWindows = try listWindows()
        var byId: [String: AppDto] = [:]
        var seenNames = Set<String>()

        for win in openWindows {
            let key = win.app
            if let existing = byId[key] {
                var wins = existing.windows
                wins.append(win)
                byId[key] = AppDto(id: existing.id, displayName: existing.displayName, isRunning: true, windows: wins)
            } else {
                byId[key] = AppDto(id: key, displayName: win.processName, isRunning: true, windows: [win])
                seenNames.insert(win.processName.lowercased())
            }
        }

        for item in getInstalledAppsCached() {
            if SafetyGuard.isProcessBlocked(processName: item.name, bundleId: item.bundleId) { continue }
            if byId[item.path] != nil || seenNames.contains(item.name.lowercased()) { continue }
            byId[item.path] = AppDto(id: item.path, displayName: item.name, isRunning: false, windows: [])
            seenNames.insert(item.name.lowercased())
        }

        return byId.values.sorted { a, b in
            if a.isRunning != b.isRunning { return a.isRunning && !b.isRunning }
            return a.displayName.localizedCaseInsensitiveCompare(b.displayName) == .orderedAscending
        }
    }

    static func launchApp(_ appSpec: String, background: Bool = true) throws {
        try SafetyGuard.ensureAppLaunchAllowed(appSpec)
        let trimmed = appSpec.trimmingCharacters(in: .whitespacesAndNewlines)
        let bgFlags = background ? ["-g"] : []

        // 1. Direct .app bundle path ONLY (Section E fix: never open arbitrary files like .command scripts!)
        var isDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: trimmed, isDirectory: &isDir) {
            guard isDir.boolValue && trimmed.lowercased().hasSuffix(".app") else {
                throw CuaError("SAFETY_DENY: Launching '\(trimmed)' is blocked. Only .app bundles, bundle IDs, and installed app names can be launched.")
            }
            let bundleId = Bundle(path: trimmed)?.bundleIdentifier
            let appName = URL(fileURLWithPath: trimmed).deletingPathExtension().lastPathComponent
            if SafetyGuard.isProcessBlocked(processName: appName, bundleId: bundleId) {
                throw CuaError("SAFETY_DENY: Launching '\(trimmed)' is blocked by Computer Use safety policy.")
            }
            try runOpen(args: bgFlags + [trimmed])
            Thread.sleep(forTimeInterval: 0.35)
            return
        }

        // Reject path-like specs that do not end in .app
        if trimmed.contains("/") && !trimmed.lowercased().hasSuffix(".app") {
            throw CuaError("SAFETY_DENY: Path '\(trimmed)' is not a .app bundle.")
        }

        // 2. Bundle identifier match
        if let bundleUrl = NSWorkspace.shared.urlForApplication(withBundleIdentifier: trimmed) {
            try SafetyGuard.ensureAppLaunchAllowed(bundleUrl.path)
            try runOpen(args: bgFlags + [bundleUrl.path])
            Thread.sleep(forTimeInterval: 0.35)
            return
        }

        // 3. Cached installed apps exact or substring match
        let installed = getInstalledAppsCached()
        if let exact = installed.first(where: {
            $0.name.caseInsensitiveCompare(trimmed) == .orderedSame ||
            ($0.bundleId?.caseInsensitiveCompare(trimmed) == .orderedSame)
        }) {
            try SafetyGuard.ensureAppLaunchAllowed(exact.path)
            try runOpen(args: bgFlags + [exact.path])
            Thread.sleep(forTimeInterval: 0.35)
            return
        }

        if let partial = installed.first(where: {
            $0.name.localizedCaseInsensitiveContains(trimmed) ||
            ($0.bundleId?.localizedCaseInsensitiveContains(trimmed) ?? false)
        }) {
            try SafetyGuard.ensureAppLaunchAllowed(partial.path)
            try runOpen(args: bgFlags + [partial.path])
            Thread.sleep(forTimeInterval: 0.35)
            return
        }

        // 4. Fallback to `/usr/bin/open [-g] -a <name>`
        try runOpen(args: bgFlags + ["-a", trimmed])
        Thread.sleep(forTimeInterval: 0.35)
    }

    // Section E / Item 6 fix: return whether the target app IS NOW actually frontmost!
    @discardableResult
    static func activateWindow(_ win: WindowDto) throws -> Bool {
        try SafetyGuard.ensureWindowAllowed(win)
        let wasInactive = NSWorkspace.shared.frontmostApplication?.processIdentifier != win.pid

        if let app = NSRunningApplication(processIdentifier: win.pid) {
            app.unhide()
            if #available(macOS 14.0, *) {
                app.activate()
            } else {
                app.activate(options: [.activateIgnoringOtherApps])
            }
        }

        if AXIsProcessTrusted(), let axWin = AxEngine.findAxWindow(for: win) {
            AXUIElementPerformAction(axWin, kAXRaiseAction as CFString)
            AXUIElementSetAttributeValue(axWin, kAXMainAttribute as CFString, kCFBooleanTrue)
        }

        for _ in 0..<8 {
            if NSWorkspace.shared.frontmostApplication?.processIdentifier == win.pid { break }
            Thread.sleep(forTimeInterval: 0.015)
        }
        var isFront = NSWorkspace.shared.frontmostApplication?.processIdentifier == win.pid
        if isFront && wasInactive {
            Thread.sleep(forTimeInterval: 0.05)
            isFront = NSWorkspace.shared.frontmostApplication?.processIdentifier == win.pid
        }
        return isFront
    }

    private static func runOpen(args: [String]) throws {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        proc.arguments = args
        let errPipe = Pipe()
        proc.standardError = errPipe
        try proc.run()
        proc.waitUntilExit()
        if proc.terminationStatus != 0 {
            let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
            let errText = String(data: errData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "unknown error"
            throw CuaError("Failed to launch application: \(errText)")
        }
    }

    private static func discoverInstalledApps() -> [(name: String, path: String, bundleId: String?)] {
        let fm = FileManager.default
        let searchDirs = [
            "/Applications",
            "/System/Applications",
            "/System/Applications/Utilities",
            (NSHomeDirectory() as NSString).appendingPathComponent("Applications")
        ]

        var results: [(String, String, String?)] = []
        var seen = Set<String>()

        for dir in searchDirs {
            guard let items = try? fm.contentsOfDirectory(atPath: dir) else { continue }
            for item in items {
                guard item.hasSuffix(".app") else { continue }
                let fullPath = (dir as NSString).appendingPathComponent(item)
                let name = (item as NSString).deletingPathExtension
                if seen.insert(name.lowercased()).inserted {
                    let bundleId = Bundle(path: fullPath)?.bundleIdentifier
                    results.append((name, fullPath, bundleId))
                }
            }
        }
        return results
    }
}
