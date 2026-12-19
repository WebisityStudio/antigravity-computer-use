import AppKit
import ApplicationServices
import CoreGraphics
import Darwin
import Foundation

final class MacCuaHost {
    private static let instanceDir = "/tmp/antigravity-cua-instances"

    private let socketPath: String
    private let stdoutLock = NSLock()
    private let killSwitch = EscapeKillSwitch()
    private let overlay = OverlayManager()
    private let axEngine = AxEngine()
    private let screenCapture = ScreenCaptureEngine()
    private lazy var inputInjector = InputInjector(killSwitch: killSwitch)
    private var controlSocketFd: Int32 = -1
    private var shuttingDown = false

    init() {
        if let custom = ProcessInfo.processInfo.environment["AGY_CUA_CONTROL_PIPE"],
           !custom.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            self.socketPath = custom.trimmingCharacters(in: .whitespacesAndNewlines)
        } else {
            self.socketPath = "\(Self.instanceDir)/cua-\(ProcessInfo.processInfo.processIdentifier).sock"
        }
    }

    func run() {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)

        overlay.initializeOnMainThread()
        overlay.onIdleHidden = { [weak self] in
            self?.killSwitch.disarm()
        }
        killSwitch.onEscPressed = { [weak self] in
            self?.overlay.showCancelledFlash()
            self?.writeStderr("[MacCuaHelper] User pressed Esc — Computer Use cancelled.")
        }
        killSwitch.installOnMainThread()
        WindowDiscovery.prewarmInstalledAppsCache()

        DispatchQueue.global(qos: .utility).async { [weak self] in
            self?.runControlSocketServer()
        }

        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            self?.runRpcLoop()
            self?.cleanupAndExit()
        }

        app.run()
    }

    private func cleanupAndExit() {
        shuttingDown = true
        if controlSocketFd >= 0 {
            close(controlSocketFd)
            controlSocketFd = -1
        }
        // Section E / Item 11 fix: only unlink THIS instance's socket, never a sibling instance's!
        unlink(socketPath)
        DispatchQueue.main.async { [weak self] in
            self?.killSwitch.dispose()
            self?.overlay.hide()
            NSApplication.shared.terminate(nil)
        }
    }

    private func runRpcLoop() {
        while let line = readLine(strippingNewline: true) {
            let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.isEmpty { continue }

            guard let data = trimmed.data(using: .utf8),
                  let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                writeStderr("[MacCuaHelper] Invalid JSON input")
                continue
            }

            let id = obj["id"]
            let method = obj["method"] as? String ?? ""
            let params = obj["params"] as? [String: Any] ?? [:]

            do {
                let result = try dispatch(method: method, params: params)
                if let idVal = id {
                    writeJsonResponse(id: idVal, result: result, error: nil)
                }
            } catch {
                if let idVal = id {
                    writeJsonResponse(id: idVal, result: nil, error: error.localizedDescription)
                } else {
                    writeStderr("[MacCuaHelper] Notification error: \(error.localizedDescription)")
                }
            }
        }
    }

    private func dispatch(method: String, params: [String: Any]) throws -> Any {
        switch method {
        case "ping":
            return [
                "ok": true,
                "pid": Int(ProcessInfo.processInfo.processIdentifier),
                "socket": socketPath,
                "cancelled": killSwitch.isCancelled,
                "accessibilityTrusted": AXIsProcessTrusted(),
                "screenCaptureTrusted": CGPreflightScreenCaptureAccess()
            ]

        // Item 11 fix: Agent-callable turn_ended hides the overlay and disarms the hook,
        // but NEVER clears a user-triggered Esc cancellation! Only the Stop hook socket clears Esc.
        case "turn_ended":
            killSwitch.disarm()
            overlay.hide()
            return ["ok": true, "cancelled": killSwitch.isCancelled]

        case "list_windows":
            return try toJsonObject(WindowDiscovery.listWindows())

        case "list_apps":
            return try toJsonObject(WindowDiscovery.listApps())

        case "get_window":
            let wid = try reqWindowId(params)
            return try toJsonObject(WindowDiscovery.getWindow(windowId: wid))

        case "launch_app":
            try killSwitch.throwIfCancelled()
            let appSpec = try reqString(params, "app")
            let bg = isBackgroundCall(params)
            killSwitch.arm()
            overlay.showActive(detail: "Launching \(appSpec)", isBackground: bg)
            try WindowDiscovery.launchApp(appSpec, background: bg)
            return ["ok": true, "background": bg]

        case "activate_window":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let forceForeground = ((params["force"] as? Bool) ?? false) || !isBackgroundCall(params)
            killSwitch.arm()
            if !forceForeground {
                overlay.showActive(detail: "Preparing \(win.processName) in background", targetBounds: win.bounds, isBackground: true, targetIsForeground: win.isForeground)
                return ["ok": true, "background": true, "note": "Kept window in background to avoid stealing focus. Pass force=true only if foreground activation is explicitly required."]
            }
            overlay.showActive(detail: "Activating \(win.processName)", targetBounds: win.bounds, isBackground: false, targetIsForeground: true)
            guard try WindowDiscovery.activateWindow(win) else {
                throw CuaError("ACTIVATION_FAILED: Could not bring window \(wid) to the foreground.")
            }
            return ["ok": true, "background": false]

        case "get_window_state":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let includeScreenshot = (params["include_screenshot"] as? Bool) ?? true
            let includeText = (params["include_text"] as? Bool) ?? false
            let maxWidth = (params["max_width"] as? Int) ?? 1024
            let format = (params["format"] as? String) ?? "jpeg"
            let quality = (params["quality"] as? Int) ?? 74

            killSwitch.arm()
            overlay.showActive(detail: "Inspecting \(win.processName)", targetBounds: win.bounds, isBackground: true, targetIsForeground: win.isForeground)

            let ax: AccessibilityStateDto? = includeText ? try axEngine.captureTree(for: win) : nil
            let shots: [ScreenshotDto] = includeScreenshot
                ? try screenCapture.captureWindow(win, maxWidth: maxWidth, format: format, quality: quality)
                : []

            return try toJsonObject(WindowStateDto(window: win, accessibility: ax, screenshots: shots))

        case "click":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let button = (params["mouse_button"] as? String) ?? "left"
            let clickCount = (params["click_count"] as? Int) ?? 1
            let shotId = params["screenshotId"] as? String
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Clicking in \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)

            if bg && button.lowercased() == "left" && clickCount == 1 {
                if let elemIndex = intVal(params["element_index"]), try axEngine.tryBackgroundClickElement(windowId: wid, elementIndex: elemIndex) {
                    return ["ok": true, "mode": "ax:Press", "background": true]
                }
            }

            let point: CGPoint
            if let elemIndex = intVal(params["element_index"]) {
                point = try axEngine.getElementClickPoint(windowId: wid, elementIndex: elemIndex)
            } else {
                let x = try reqDouble(params, "x")
                let y = try reqDouble(params, "y")
                point = try screenCapture.resolveCoordinates(windowId: wid, x: x, y: y, screenshotId: shotId)

                if bg && button.lowercased() == "left" && clickCount == 1,
                   let hitIdx = axEngine.findInteractiveElementAtPoint(windowId: wid, point: point),
                   try axEngine.tryBackgroundClickElement(windowId: wid, elementIndex: hitIdx) {
                    return ["ok": true, "screenX": Int(point.x.rounded()), "screenY": Int(point.y.rounded()), "mode": "ax:Press", "background": true]
                }
            }

            try inputInjector.clickAt(win: win, point: point, button: button, clickCount: clickCount, background: bg, restoreFocus: restoreFocus)
            return ["ok": true, "screenX": Int(point.x.rounded()), "screenY": Int(point.y.rounded()), "mode": bg ? "postToPid" : "cgEvent", "background": bg]

        case "drag":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let fromX = try reqDouble(params, "from_x")
            let fromY = try reqDouble(params, "from_y")
            let toX = try reqDouble(params, "to_x")
            let toY = try reqDouble(params, "to_y")
            let button = (params["mouse_button"] as? String) ?? "left"
            let shotId = params["screenshotId"] as? String
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Dragging in \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)

            let p1 = try screenCapture.resolveCoordinates(windowId: wid, x: fromX, y: fromY, screenshotId: shotId)
            let p2 = try screenCapture.resolveCoordinates(windowId: wid, x: toX, y: toY, screenshotId: shotId)
            try inputInjector.drag(win: win, from: p1, to: p2, button: button, background: bg, restoreFocus: restoreFocus)
            return ["ok": true, "background": bg]

        case "scroll":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let scrollX = intVal(params["scrollX"]) ?? 0
            let scrollY = intVal(params["scrollY"]) ?? 0
            let shotId = params["screenshotId"] as? String
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Scrolling in \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)

            let point: CGPoint
            if let elemIndex = intVal(params["element_index"]) {
                point = try axEngine.getElementClickPoint(windowId: wid, elementIndex: elemIndex)
            } else {
                let x = try reqDouble(params, "x")
                let y = try reqDouble(params, "y")
                point = try screenCapture.resolveCoordinates(windowId: wid, x: x, y: y, screenshotId: shotId)
            }

            try inputInjector.scrollAt(win: win, point: point, scrollX: scrollX, scrollY: scrollY, background: bg, restoreFocus: restoreFocus)
            return ["ok": true, "background": bg]

        case "press_key":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let key = try reqString(params, "key")
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Key '\(key)' in \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)
            try inputInjector.pressKey(win: win, keySpec: key, background: bg, restoreFocus: restoreFocus)
            return ["ok": true, "background": bg]

        case "type_text":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let text = try reqString(params, "text")
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Typing in \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)
            try inputInjector.typeText(win: win, text: text, background: bg, restoreFocus: restoreFocus)
            return ["ok": true, "background": bg]

        case "paste":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let text = try reqString(params, "text")
            let format = (params["format"] as? String) ?? "text"
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Pasting into \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)
            try inputInjector.paste(win: win, text: text, format: format, background: bg, restoreFocus: restoreFocus)
            return ["ok": true, "background": bg]

        case "set_value":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let elemIndex = try reqInt(params, "element_index")
            let value = try reqString(params, "value")
            let bg = isBackgroundCall(params)
            let restoreFocus = (params["restore_focus"] as? Bool) ?? true

            killSwitch.arm()
            overlay.showActive(detail: "Setting value in \(win.processName)", targetBounds: win.bounds, isBackground: bg, targetIsForeground: !bg || win.isForeground)

            let usedPattern = try axEngine.trySetValue(windowId: wid, elementIndex: elemIndex, value: value)
            if !usedPattern {
                let pt = try axEngine.getElementClickPoint(windowId: wid, elementIndex: elemIndex)
                try inputInjector.clickAt(win: win, point: pt, background: bg, restoreFocus: false)
                try inputInjector.pressKey(win: win, keySpec: "Command+a", background: bg, restoreFocus: false)
                try inputInjector.typeText(win: win, text: value, background: bg, restoreFocus: restoreFocus)
            }
            return ["ok": true, "usedPattern": usedPattern, "background": bg]

        case "perform_secondary_action":
            try killSwitch.throwIfCancelled()
            let wid = try reqWindowId(params)
            let win = try WindowDiscovery.getWindow(windowId: wid)
            let elemIndex = try reqInt(params, "element_index")
            let action = try reqString(params, "action")

            killSwitch.arm()
            overlay.showActive(detail: "\(action) in \(win.processName)", targetBounds: win.bounds, isBackground: true, targetIsForeground: win.isForeground)
            try axEngine.performSecondaryAction(windowId: wid, elementIndex: elemIndex, action: action)
            return ["ok": true, "background": true]

        default:
            throw CuaError("Unknown RPC method '\(method)'.")
        }
    }

    private func runControlSocketServer() {
        let dir = (socketPath as NSString).deletingLastPathComponent
        if !dir.isEmpty {
            try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        }
        unlink(socketPath)
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return }
        controlSocketFd = fd

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let pathBytes = Array(socketPath.utf8)
        withUnsafeMutableBytes(of: &addr.sun_path) { raw in
            for (i, b) in pathBytes.enumerated() where i < raw.count - 1 {
                raw[i] = b
            }
        }

        let bindRes = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                bind(fd, sa, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard bindRes == 0, listen(fd, 8) == 0 else {
            close(fd)
            controlSocketFd = -1
            return
        }

        var buffer = [UInt8](repeating: 0, count: 1024)
        while !shuttingDown {
            let client = accept(fd, nil, nil)
            if client < 0 { break }
            let n = read(client, &buffer, buffer.count)
            close(client)
            if n > 0 {
                let data = Data(buffer[0..<n])
                if let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                   let action = obj["action"] as? String,
                   action.lowercased() == "turn_ended" {
                    let source = (obj["source"] as? String)?.lowercased()
                    killSwitch.disarm()
                    if source == "stop_hook" {
                        killSwitch.resetCancellation()
                    }
                    overlay.hide()
                }
            }
        }
    }

    private func isBackgroundCall(_ p: [String: Any]) -> Bool {
        if let fg = p["foreground"] as? Bool { return !fg }
        if let bg = p["background"] as? Bool { return bg }
        return ProcessInfo.processInfo.environment["AGY_CUA_MODE"]?.lowercased() != "foreground"
    }

    private func reqWindowId(_ p: [String: Any]) throws -> Int64 {
        if let v = int64Val(p["windowId"]) { return v }
        if let v = int64Val(p["id"]) { return v }
        if let w = p["window"] as? [String: Any], let v = int64Val(w["id"]) { return v }
        throw CuaError("Missing required numeric windowId / window.id.")
    }

    private func reqString(_ p: [String: Any], _ key: String) throws -> String {
        guard let s = p[key] as? String else {
            throw CuaError("Missing required string parameter '\(key)'.")
        }
        return s
    }

    private func reqInt(_ p: [String: Any], _ key: String) throws -> Int {
        guard let v = intVal(p[key]) else {
            throw CuaError("Missing required integer parameter '\(key)'.")
        }
        return v
    }

    private func reqDouble(_ p: [String: Any], _ key: String) throws -> Double {
        if let d = p[key] as? Double { return d }
        if let i = p[key] as? Int { return Double(i) }
        if let n = p[key] as? NSNumber { return n.doubleValue }
        throw CuaError("Missing required numeric parameter '\(key)'.")
    }

    private func intVal(_ any: Any?) -> Int? {
        if let i = any as? Int { return i }
        if let n = any as? NSNumber { return n.intValue }
        return nil
    }

    private func int64Val(_ any: Any?) -> Int64? {
        if let i = any as? Int64 { return i }
        if let i = any as? Int { return Int64(i) }
        if let n = any as? NSNumber { return n.int64Value }
        return nil
    }

    private func toJsonObject<T: Encodable>(_ value: T) throws -> Any {
        let data = try JSONEncoder().encode(value)
        return try JSONSerialization.jsonObject(with: data)
    }

    private func writeJsonResponse(id: Any, result: Any?, error: String?) {
        var payload: [String: Any] = ["jsonrpc": "2.0", "id": id]
        if let err = error {
            payload["error"] = ["code": -32000, "message": err]
        } else if let res = result {
            payload["result"] = res
        } else {
            payload["result"] = NSNull()
        }

        guard let data = try? JSONSerialization.data(withJSONObject: payload),
              var str = String(data: data, encoding: .utf8) else { return }
        str += "\n"

        stdoutLock.lock()
        FileHandle.standardOutput.write(Data(str.utf8))
        stdoutLock.unlock()
    }

    private func writeStderr(_ msg: String) {
        FileHandle.standardError.write(Data((msg + "\n").utf8))
    }
}

let host = MacCuaHost()
host.run()
