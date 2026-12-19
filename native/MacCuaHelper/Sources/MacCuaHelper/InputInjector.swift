import AppKit
import CoreGraphics
import Foundation

final class InputInjector {
    private let killSwitch: EscapeKillSwitch

    private static let keyCodeMap: [String: CGKeyCode] = [
        // Letters
        "a": 0, "s": 1, "d": 2, "f": 3, "h": 4, "g": 5, "z": 6, "x": 7, "c": 8, "v": 9,
        "b": 11, "q": 12, "w": 13, "e": 14, "r": 15, "y": 16, "t": 17, "o": 31, "u": 32,
        "i": 34, "p": 35, "l": 37, "j": 38, "k": 40, "n": 45, "m": 46,

        // Digits
        "1": 18, "2": 19, "3": 20, "4": 21, "6": 22, "5": 23, "9": 25, "7": 26, "8": 28, "0": 29,

        // Punctuation
        "equal": 24, "=": 24, "plus": 24, "+": 24,
        "minus": 27, "-": 27, "underscore": 27, "_": 27,
        "bracketright": 30, "]": 30, "braceright": 30, "}": 30,
        "bracketleft": 33, "[": 33, "braceleft": 33, "{": 33,
        "apostrophe": 39, "'": 39, "quotedbl": 39, "\"": 39,
        "semicolon": 41, ";": 41, "colon": 41, ":": 41,
        "backslash": 42, "\\": 42, "bar": 42, "|": 42,
        "comma": 43, ",": 43, "less": 43, "<": 43,
        "slash": 44, "/": 44, "question": 44, "?": 44,
        "period": 47, ".": 47, "greater": 47, ">": 47,
        "grave": 50, "`": 50, "asciitilde": 50, "~": 50,
        "exclam": 18, "!": 18,
        "at": 19, "@": 19,
        "numbersign": 20, "#": 20,
        "dollar": 21, "$": 21,
        "percent": 23, "%": 23,
        "asciicircum": 22, "^": 22,
        "ampersand": 26, "&": 26,
        "asterisk": 28, "*": 28,
        "parenleft": 25, "(": 25,
        "parenright": 29, ")": 29,

        // Controls
        "return": 36, "enter": 36,
        "tab": 48,
        "space": 49,
        "backspace": 51,
        "escape": 53, "esc": 53,
        "delete": 117, "del": 117,
        "home": 115,
        "end": 119,
        "page_up": 116, "prior": 116, "pgup": 116, "pageup": 116,
        "page_down": 121, "next": 121, "pgdn": 121, "pagedown": 121,

        // Arrows
        "left": 123, "arrowleft": 123,
        "right": 124, "arrowright": 124,
        "down": 125, "arrowdown": 125,
        "up": 126, "arrowup": 126,

        // Function keys
        "f1": 122, "f2": 120, "f3": 99, "f4": 118, "f5": 96, "f6": 97,
        "f7": 98, "f8": 100, "f9": 101, "f10": 109, "f11": 103, "f12": 111,

        // Numpad
        "kp_0": 82, "numpad_0": 82, "kp_1": 83, "numpad_1": 83, "kp_2": 84, "numpad_2": 84,
        "kp_3": 85, "numpad_3": 85, "kp_4": 86, "numpad_4": 86, "kp_5": 87, "numpad_5": 87,
        "kp_6": 88, "numpad_6": 88, "kp_7": 89, "numpad_7": 89, "kp_8": 91, "numpad_8": 91,
        "kp_9": 92, "numpad_9": 92, "kp_decimal": 65, "numpad_decimal": 65,
        "kp_multiply": 67, "numpad_multiply": 67, "kp_add": 69, "numpad_add": 69,
        "kp_divide": 75, "numpad_divide": 75, "kp_enter": 76, "numpad_enter": 76,
        "kp_subtract": 78, "numpad_subtract": 78
    ]

    private static let shiftedKeyTokens: Set<String> = [
        "plus", "+", "underscore", "_", "braceright", "}", "braceleft", "{",
        "quotedbl", "\"", "colon", ":", "bar", "|", "less", "<", "question", "?",
        "greater", ">", "asciitilde", "~", "exclam", "!", "at", "@",
        "numbersign", "#", "dollar", "$", "percent", "%", "asciicircum", "^",
        "ampersand", "&", "asterisk", "*", "parenleft", "(", "parenright", ")"
    ]

    init(killSwitch: EscapeKillSwitch) {
        self.killSwitch = killSwitch
    }

    private func ensureForegroundActivated(_ win: WindowDto) throws {
        guard try WindowDiscovery.activateWindow(win) else {
            throw CuaError("ACTIVATION_FAILED: Could not bring '\(win.processName)' (window \(win.id)) to the foreground. Refusing to send foreground input to another application.")
        }
    }

    func clickAt(win: WindowDto, point: CGPoint, button: String = "left", clickCount: Int = 1, background: Bool = true, restoreFocus: Bool = true) throws {
        try killSwitch.throwIfCancelled()
        try AxEngine.ensureAccessibilityPermission()

        let prevApp = (!background && restoreFocus) ? NSWorkspace.shared.frontmostApplication : nil
        if !background { try ensureForegroundActivated(win) }
        defer { restorePreviousApp(prevApp, targetPid: win.pid) }

        let (downType, upType, cgButton) = try resolveMouseButton(button)
        postMouse(type: .mouseMoved, point: point, button: cgButton, clickState: 0, pid: background ? win.pid : nil)
        Thread.sleep(forTimeInterval: 0.015)

        let count = min(max(clickCount, 1), 3)
        for i in 1...count {
            try killSwitch.throwIfCancelled()
            postMouse(type: downType, point: point, button: cgButton, clickState: Int64(i), pid: background ? win.pid : nil)
            Thread.sleep(forTimeInterval: 0.015)
            postMouse(type: upType, point: point, button: cgButton, clickState: Int64(i), pid: background ? win.pid : nil)
            if i < count { Thread.sleep(forTimeInterval: 0.035) }
        }
        Thread.sleep(forTimeInterval: 0.055)
    }

    func drag(win: WindowDto, from: CGPoint, to: CGPoint, button: String = "left", background: Bool = true, restoreFocus: Bool = true) throws {
        try killSwitch.throwIfCancelled()
        try AxEngine.ensureAccessibilityPermission()

        let prevApp = (!background && restoreFocus) ? NSWorkspace.shared.frontmostApplication : nil
        if !background { try ensureForegroundActivated(win) }
        defer { restorePreviousApp(prevApp, targetPid: win.pid) }

        let (downType, upType, cgButton) = try resolveMouseButton(button)
        let dragType: CGEventType = (cgButton == .right) ? .rightMouseDragged : (cgButton == .center ? .otherMouseDragged : .leftMouseDragged)
        let targetPid: pid_t? = background ? win.pid : nil

        postMouse(type: .mouseMoved, point: from, button: cgButton, clickState: 0, pid: targetPid)
        Thread.sleep(forTimeInterval: 0.02)
        postMouse(type: downType, point: from, button: cgButton, clickState: 1, pid: targetPid)
        var currentPt = from
        defer {
            postMouse(type: upType, point: currentPt, button: cgButton, clickState: 1, pid: targetPid)
        }
        Thread.sleep(forTimeInterval: 0.03)

        let steps = 14
        for i in 1...steps {
            try killSwitch.throwIfCancelled()
            let t = CGFloat(i) / CGFloat(steps)
            currentPt = CGPoint(x: from.x + (to.x - from.x) * t, y: from.y + (to.y - from.y) * t)
            postMouse(type: dragType, point: currentPt, button: cgButton, clickState: 1, pid: targetPid)
            Thread.sleep(forTimeInterval: 0.012)
        }

        currentPt = to
        Thread.sleep(forTimeInterval: 0.08)
    }

    func scrollAt(win: WindowDto, point: CGPoint, scrollX: Int, scrollY: Int, background: Bool = true, restoreFocus: Bool = true) throws {
        try killSwitch.throwIfCancelled()
        try AxEngine.ensureAccessibilityPermission()

        let prevApp = (!background && restoreFocus) ? NSWorkspace.shared.frontmostApplication : nil
        if !background { try ensureForegroundActivated(win) }
        defer { restorePreviousApp(prevApp, targetPid: win.pid) }

        postMouse(type: .mouseMoved, point: point, button: .left, clickState: 0, pid: background ? win.pid : nil)
        Thread.sleep(forTimeInterval: 0.015)

        let src = CGEventSource(stateID: .hidSystemState)
        if let ev = CGEvent(
            scrollWheelEvent2Source: src,
            units: .pixel,
            wheelCount: 2,
            wheel1: Int32(-scrollY),
            wheel2: Int32(-scrollX),
            wheel3: 0
        ) {
            ev.setIntegerValueField(.eventSourceUserData, value: EscapeKillSwitch.injectedMagicTag)
            postEvent(ev, pid: background ? win.pid : nil)
        }
        Thread.sleep(forTimeInterval: 0.08)
    }

    func pressKey(win: WindowDto, keySpec: String, background: Bool = true, restoreFocus: Bool = true) throws {
        try killSwitch.throwIfCancelled()
        try AxEngine.ensureAccessibilityPermission()
        try SafetyGuard.ensureKeyChordAllowed(keySpec)

        let prevApp = (!background && restoreFocus) ? NSWorkspace.shared.frontmostApplication : nil
        if !background { try ensureForegroundActivated(win) }
        defer { restorePreviousApp(prevApp, targetPid: win.pid) }

        let tokens = keySpec
            .split(separator: "+")
            .map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
            .filter { !$0.isEmpty }

        var flags: CGEventFlags = []
        var mainKey: CGKeyCode?

        for tok in tokens {
            switch tok {
            case "ctrl", "control", "control_l", "control_r":
                flags.insert(.maskControl)
            case "shift", "shift_l", "shift_r":
                flags.insert(.maskShift)
            case "alt", "alt_l", "alt_r", "option", "option_l", "option_r":
                flags.insert(.maskAlternate)
            case "cmd", "command", "meta", "meta_l", "meta_r", "super", "super_l", "super_r":
                flags.insert(.maskCommand)
            default:
                guard let code = Self.keyCodeMap[tok] else {
                    throw CuaError("Unknown macOS key name '\(tok)'.")
                }
                if Self.shiftedKeyTokens.contains(tok) {
                    flags.insert(.maskShift)
                }
                mainKey = code
            }
        }

        guard let keyCode = mainKey else {
            throw CuaError("Key chord '\(keySpec)' must include a non-modifier key.")
        }

        let src = CGEventSource(stateID: .hidSystemState)
        guard let down = CGEvent(keyboardEventSource: src, virtualKey: keyCode, keyDown: true),
              let up = CGEvent(keyboardEventSource: src, virtualKey: keyCode, keyDown: false) else {
            throw CuaError("Failed to create CGEvent for key '\(keySpec)'.")
        }
        down.flags = flags
        up.flags = flags
        down.setIntegerValueField(.eventSourceUserData, value: EscapeKillSwitch.injectedMagicTag)
        up.setIntegerValueField(.eventSourceUserData, value: EscapeKillSwitch.injectedMagicTag)
        postEvent(down, pid: background ? win.pid : nil)
        Thread.sleep(forTimeInterval: 0.015)
        postEvent(up, pid: background ? win.pid : nil)
        Thread.sleep(forTimeInterval: 0.045)
    }

    // Section E + Item 6 fix:
    // - Verify foreground activation before typing AND before every chunk.
    // - Chunk on Swift Character (grapheme cluster) boundaries so emojis / surrogate pairs are NEVER split!
    func typeText(win: WindowDto, text: String, background: Bool = true, restoreFocus: Bool = true) throws {
        try killSwitch.throwIfCancelled()
        try AxEngine.ensureAccessibilityPermission()

        let prevApp = (!background && restoreFocus) ? NSWorkspace.shared.frontmostApplication : nil
        if !background { try ensureForegroundActivated(win) }
        defer { restorePreviousApp(prevApp, targetPid: win.pid) }

        if text.isEmpty { return }
        let src = CGEventSource(stateID: .hidSystemState)
        let maxUtf16Units = 20

        var chunks: [[UniChar]] = []
        var current: [UniChar] = []
        for ch in text {
            let units = Array(ch.utf16)
            if !current.isEmpty && current.count + units.count > maxUtf16Units {
                chunks.append(current)
                current = []
            }
            current.append(contentsOf: units)
            if current.count >= maxUtf16Units {
                chunks.append(current)
                current = []
            }
        }
        if !current.isEmpty {
            chunks.append(current)
        }

        for (i, chunk) in chunks.enumerated() {
            try killSwitch.throwIfCancelled()
            if !background && NSWorkspace.shared.frontmostApplication?.processIdentifier != win.pid {
                throw CuaError("ACTIVATION_LOST: Target app '\(win.processName)' lost foreground focus during typing. Stopping to avoid typing into another window.")
            }

            var slice = chunk
            if let down = CGEvent(keyboardEventSource: src, virtualKey: 0, keyDown: true),
               let up = CGEvent(keyboardEventSource: src, virtualKey: 0, keyDown: false) {
                down.keyboardSetUnicodeString(stringLength: slice.count, unicodeString: &slice)
                up.keyboardSetUnicodeString(stringLength: slice.count, unicodeString: &slice)
                down.setIntegerValueField(.eventSourceUserData, value: EscapeKillSwitch.injectedMagicTag)
                up.setIntegerValueField(.eventSourceUserData, value: EscapeKillSwitch.injectedMagicTag)
                postEvent(down, pid: background ? win.pid : nil)
                postEvent(up, pid: background ? win.pid : nil)
            }
            if i + 1 < chunks.count { Thread.sleep(forTimeInterval: 0.008) }
        }
        Thread.sleep(forTimeInterval: 0.045)
    }

    func paste(win: WindowDto, text: String, format: String = "text", background: Bool = true, restoreFocus: Bool = true) throws {
        try killSwitch.throwIfCancelled()
        try AxEngine.ensureAccessibilityPermission()

        let prevApp = (!background && restoreFocus) ? NSWorkspace.shared.frontmostApplication : nil
        if !background { try ensureForegroundActivated(win) }
        defer { restorePreviousApp(prevApp, targetPid: win.pid) }

        var previousClipboardText: String?
        DispatchQueue.main.sync {
            let pb = NSPasteboard.general
            previousClipboardText = pb.string(forType: .string)
            pb.clearContents()
            if format.lowercased() == "html", let htmlData = text.data(using: .utf8) {
                pb.setData(htmlData, forType: .html)
            }
            pb.setString(text, forType: .string)
        }

        defer {
            if let prior = previousClipboardText {
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) {
                    let pb = NSPasteboard.general
                    pb.clearContents()
                    pb.setString(prior, forType: .string)
                }
            }
        }

        Thread.sleep(forTimeInterval: 0.03)
        try pressKey(win: win, keySpec: "Command+v", background: background, restoreFocus: false)
        Thread.sleep(forTimeInterval: 0.08)
    }

    private func resolveMouseButton(_ button: String) throws -> (CGEventType, CGEventType, CGMouseButton) {
        switch button.trimmingCharacters(in: .whitespaces).lowercased() {
        case "left", "l": return (.leftMouseDown, .leftMouseUp, .left)
        case "right", "r": return (.rightMouseDown, .rightMouseUp, .right)
        case "middle", "m": return (.otherMouseDown, .otherMouseUp, .center)
        default:
            throw CuaError("Unsupported mouse button '\(button)'. Use left, right, or middle.")
        }
    }

    private func postMouse(type: CGEventType, point: CGPoint, button: CGMouseButton, clickState: Int64, pid: pid_t?) {
        let src = CGEventSource(stateID: .hidSystemState)
        guard let ev = CGEvent(mouseEventSource: src, mouseType: type, mouseCursorPosition: point, mouseButton: button) else {
            return
        }
        if clickState > 0 {
            ev.setIntegerValueField(.mouseEventClickState, value: clickState)
        }
        ev.setIntegerValueField(.eventSourceUserData, value: EscapeKillSwitch.injectedMagicTag)
        postEvent(ev, pid: pid)
    }

    private func postEvent(_ ev: CGEvent, pid: pid_t?) {
        if let targetPid = pid {
            ev.postToPid(targetPid)
        } else {
            ev.post(tap: .cghidEventTap)
        }
    }

    private func restorePreviousApp(_ prevApp: NSRunningApplication?, targetPid: pid_t) {
        guard let prev = prevApp, prev.processIdentifier != targetPid else { return }
        if #available(macOS 14.0, *) {
            prev.activate()
        } else {
            prev.activate(options: [.activateIgnoringOtherApps])
        }
    }
}
