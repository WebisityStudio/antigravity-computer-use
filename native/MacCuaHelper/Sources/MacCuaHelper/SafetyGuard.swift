import AppKit
import CoreGraphics
import Foundation

enum SafetyGuard {
    private static let blockedNames: Set<String> = [
        // Terminals & shells
        "terminal",
        "iterm",
        "iterm2",
        "warp",
        "alacritty",
        "kitty",
        "wezterm",
        "wezterm-gui",
        "ghostty",
        "hyper",
        "tabby",

        // Password managers & keychains
        "1password",
        "bitwarden",
        "keepassxc",
        "keepass",
        "dashlane",
        "lastpass",
        "nordpass",
        "proton pass",
        "protonpass",
        "enpass",
        "passwords",
        "keychain access",

        // macOS auth, lock, security & system agents
        "securityagent",
        "coreservicesuiagent",
        "loginwindow",
        "screensaverengine",
        "localauthenticationui"
    ]

    private static let blockedBundlePrefixes: [String] = [
        "com.apple.terminal",
        "com.googlecode.iterm2",
        "dev.warp.warp",
        "com.mitchellh.ghostty",
        "com.apple.keychainaccess",
        "com.apple.passwords",
        "com.apple.securityagent",
        "com.1password.",
        "com.bitwarden.",
        "org.keepassxc."
    ]

    private static var allowSelf: Bool {
        ProcessInfo.processInfo.environment["AGY_CUA_ALLOW_SELF"] == "1"
    }

    static func isScreenLocked() -> Bool {
        guard let dict = CGSessionCopyCurrentDictionary() as? [String: Any] else {
            return false
        }
        if let locked = dict["CGSSessionScreenIsLocked"] as? Bool, locked {
            return true
        }
        if let onConsole = dict["kCGSSessionOnConsoleKey"] as? Bool, !onConsole {
            return true
        }
        return false
    }

    static func ensureDesktopUnlocked() throws {
        if isScreenLocked() {
            throw CuaError("DESKTOP_LOCKED: The macOS screen is locked. Ask the user to unlock macOS before continuing.")
        }
    }

    static func isProcessBlocked(processName: String, bundleId: String? = nil, title: String? = nil) -> Bool {
        let lowerName = processName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if blockedNames.contains(lowerName) {
            return true
        }
        if !allowSelf && (lowerName == "antigravity" || lowerName == "antigravity ide") {
            return true
        }
        if let bid = bundleId?.lowercased(), !bid.isEmpty {
            for prefix in blockedBundlePrefixes {
                if bid == prefix || bid.hasPrefix(prefix) {
                    return true
                }
            }
            if !allowSelf && bid.contains("antigravity") {
                return true
            }
        }
        if let t = title?.lowercased(), !t.isEmpty {
            if t.contains("1password") || t.contains("bitwarden") || t.contains("keepass") || t.contains("keychain access") {
                return true
            }
        }
        return false
    }

    static func ensureWindowAllowed(_ win: WindowDto) throws {
        try ensureDesktopUnlocked()
        if win.pid == ProcessInfo.processInfo.processIdentifier {
            throw CuaError("Cannot automate the Computer Use helper overlay itself.")
        }
        let running = NSRunningApplication(processIdentifier: win.pid)
        if isProcessBlocked(processName: win.processName, bundleId: running?.bundleIdentifier, title: win.title) {
            throw CuaError("SAFETY_DENY: Automating '\(win.processName)' (window '\(win.title)') is blocked by Computer Use safety policy.")
        }
    }

    private static let blockedLaunchExtensions: Set<String> = [
        "command", "sh", "zsh", "bash", "csh", "fish",
        "scpt", "scptd", "applescript", "osa", "workflow",
        "terminal", "tool", "pkg", "dmg", "py", "rb", "pl", "js"
    ]

    static func ensureAppLaunchAllowed(_ appSpec: String) throws {
        try ensureDesktopUnlocked()
        let trimmed = appSpec.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty {
            throw CuaError("App identifier cannot be empty.")
        }
        let url = URL(fileURLWithPath: trimmed)
        let ext = url.pathExtension.lowercased()
        if !ext.isEmpty && blockedLaunchExtensions.contains(ext) {
            throw CuaError("SAFETY_DENY: Launching script/command file '\(appSpec)' (.\(ext)) is blocked. Only .app applications and bundle IDs can be launched.")
        }
        let base = url.deletingPathExtension().lastPathComponent
        if isProcessBlocked(processName: base, bundleId: trimmed) {
            throw CuaError("SAFETY_DENY: Launching '\(appSpec)' is blocked by Computer Use safety policy.")
        }
    }

    static func ensureKeyChordAllowed(_ keySpec: String) throws {
        try ensureDesktopUnlocked()
        let parts = keySpec
            .split(separator: "+")
            .map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
            .filter { !$0.isEmpty }
        if parts.isEmpty {
            throw CuaError("Key specification cannot be empty.")
        }

        var hasCmd = false
        var hasAlt = false
        var hasCtrl = false
        var hasSpace = false
        var hasEsc = false
        var hasQ = false

        for p in parts {
            // Block explicit Windows/OS launcher keys
            if p == "win" || p == "windows" || p == "lwin" || p == "rwin" || p == "os" {
                throw CuaError("SAFETY_DENY: Key chord '\(keySpec)' uses a blocked OS key.")
            }
            if p == "cmd" || p == "command" || p == "meta" || p == "meta_l" || p == "meta_r" || p == "super" || p == "super_l" || p == "super_r" {
                hasCmd = true
            } else if p == "alt" || p == "alt_l" || p == "alt_r" || p == "option" || p == "option_l" || p == "option_r" {
                hasAlt = true
            } else if p == "ctrl" || p == "control" || p == "control_l" || p == "control_r" {
                hasCtrl = true
            } else if p == "space" {
                hasSpace = true
            } else if p == "esc" || p == "escape" {
                hasEsc = true
            } else if p == "q" {
                hasQ = true
            }
        }

        // Block Spotlight (Cmd+Space), Force Quit (Cmd+Opt+Esc), Lock Screen (Ctrl+Cmd+Q)
        if hasCmd && hasSpace {
            throw CuaError("SAFETY_DENY: Command+Space (Spotlight) is blocked by safety policy.")
        }
        if hasCmd && hasAlt && hasEsc {
            throw CuaError("SAFETY_DENY: Command+Option+Escape (Force Quit) is blocked by safety policy.")
        }
        if hasCmd && hasCtrl && hasQ {
            throw CuaError("SAFETY_DENY: Control+Command+Q (Lock Screen) is blocked by safety policy.")
        }
    }
}
