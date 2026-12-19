import AppKit
import ApplicationServices
import Foundation

struct IndexedAxElement {
    let index: Int
    let element: AXUIElement
    let bounds: CGRect
    let role: String
    let name: String
    let actions: [String]
    let windowId: Int64
}

final class AxEngine {
    private static let maxNodes = 450
    private static let maxDepth = 14
    private static let maxDocTextLen = 4000
    private static let timeoutSeconds: TimeInterval = 4.5

    private let lock = NSLock()
    private var elementCache: [Int64: [Int: IndexedAxElement]] = [:]

    static func ensureAccessibilityPermission() throws {
        if !AXIsProcessTrusted() {
            throw CuaError(
                "PERMISSION_REQUIRED: macOS Accessibility permission is not granted. Open System Settings -> Privacy & Security -> Accessibility and allow Antigravity (or your host terminal / MacCuaHelper), then retry."
            )
        }
    }

    static func findAxWindow(for win: WindowDto) -> AXUIElement? {
        let appEl = AXUIElementCreateApplication(win.pid)
        var windowsVal: AnyObject?
        if AXUIElementCopyAttributeValue(appEl, kAXWindowsAttribute as CFString, &windowsVal) == .success,
           let axWindows = windowsVal as? [AXUIElement], !axWindows.isEmpty {
            // Prefer exact title + close bounds match
            var best: AXUIElement?
            var bestScore = Int.max
            for axWin in axWindows {
                let t = copyStringAttr(axWin, kAXTitleAttribute) ?? ""
                let rect = copyFrame(axWin)
                var score = 0
                if !win.title.isEmpty && t == win.title {
                    score -= 1000
                } else if !win.title.isEmpty && !t.isEmpty && (t.contains(win.title) || win.title.contains(t)) {
                    score -= 400
                }
                if !rect.isNull {
                    score += abs(Int(rect.origin.x) - win.bounds.x) + abs(Int(rect.origin.y) - win.bounds.y)
                    score += abs(Int(rect.width) - win.bounds.width) + abs(Int(rect.height) - win.bounds.height)
                }
                if score < bestScore {
                    bestScore = score
                    best = axWin
                }
            }
            if let matched = best { return matched }
        }

        var focusedWin: AnyObject?
        if AXUIElementCopyAttributeValue(appEl, kAXFocusedWindowAttribute as CFString, &focusedWin) == .success,
           let fw = focusedWin {
            return (fw as! AXUIElement)
        }
        var mainWin: AnyObject?
        if AXUIElementCopyAttributeValue(appEl, kAXMainWindowAttribute as CFString, &mainWin) == .success,
           let mw = mainWin {
            return (mw as! AXUIElement)
        }
        return nil
    }

    func captureTree(for win: WindowDto) throws -> AccessibilityStateDto {
        try SafetyGuard.ensureWindowAllowed(win)
        try AxEngine.ensureAccessibilityPermission()

        let appEl = AXUIElementCreateApplication(win.pid)
        // Enable Chromium/Electron accessibility if supported
        AXUIElementSetAttributeValue(appEl, "AXEnhancedUserInterface" as CFString, kCFBooleanTrue)

        guard let rootWin = AxEngine.findAxWindow(for: win) else {
            return AccessibilityStateDto(
                tree: "[1] Window \"\(Self.clean(win.title, 100))\"",
                focused_element: nil,
                selected_text: nil,
                selected_elements: nil,
                document_text: nil,
                element_count: 1,
                truncated: false
            )
        }

        var indexMap: [Int: IndexedAxElement] = [:]
        var lines: [String] = []
        var selectedElements: [String] = []
        var focusedLine: String?
        var selectedText: String?
        var documentText: String?
        var nextIndex = 1
        var truncated = false
        let startTime = Date()

        func walk(_ el: AXUIElement, depth: Int) {
            if depth > Self.maxDepth || nextIndex > Self.maxNodes || Date().timeIntervalSince(startTime) > Self.timeoutSeconds {
                truncated = true
                return
            }

            let rawRole = Self.copyStringAttr(el, kAXRoleAttribute) ?? "AXUnknown"
            let role = rawRole.hasPrefix("AX") ? String(rawRole.dropFirst(2)) : rawRole
            let title = Self.copyStringAttr(el, kAXTitleAttribute) ?? ""
            let desc = Self.copyStringAttr(el, kAXDescriptionAttribute) ?? ""
            let help = Self.copyStringAttr(el, kAXHelpAttribute) ?? ""
            let label = Self.clean(!title.isEmpty ? title : (!desc.isEmpty ? desc : help), 100)

            let rect = Self.copyFrame(el)
            let hasValidBounds = !rect.isNull && rect.width >= 1 && rect.height >= 1

            let isStructural = ["Window", "Group", "SplitGroup", "ScrollArea", "WebArea", "Sheet", "Dialog", "Toolbar", "TabGroup", "List", "Outline", "Table", "MenuBar", "Menu"].contains(role)
            if depth > 0 && !hasValidBounds && !isStructural {
                return
            }

            let enabled = Self.copyBoolAttr(el, kAXEnabledAttribute) ?? true
            let focused = Self.copyBoolAttr(el, kAXFocusedAttribute) ?? false
            let selected = Self.copyBoolAttr(el, kAXSelectedAttribute) ?? false
            let actions = Self.copyActions(el)

            var valueStr: String?
            if let rawVal = Self.copyValueString(el) {
                let cleaned = Self.clean(rawVal, 120)
                if !cleaned.isEmpty { valueStr = cleaned }
                if documentText == nil && (role == "TextArea" || role == "TextField" || role == "WebArea") && !rawVal.isEmpty {
                    documentText = rawVal.count > Self.maxDocTextLen ? String(rawVal.prefix(Self.maxDocTextLen)) + "..." : rawVal
                }
            }

            if selectedText == nil, let sel = Self.copyStringAttr(el, kAXSelectedTextAttribute), !sel.isEmpty {
                selectedText = sel.count > 500 ? String(sel.prefix(500)) : sel
            }

            var attrs: [String] = []
            if role == "TextField" || role == "TextArea" || role == "ComboBox" || role == "SearchField" {
                attrs.append("editable")
            }
            if !enabled { attrs.append("disabled") }
            if focused { attrs.append("focused") }
            if selected { attrs.append("selected") }

            let isContainer = ["Group", "SplitGroup", "ScrollArea", "Toolbar", "Generic"].contains(role)
            let isMeaningful = depth == 0 || (hasValidBounds && (
                !actions.isEmpty ||
                focused ||
                valueStr != nil ||
                (!isContainer && !label.isEmpty)
            ))

            var nextDepth = depth
            if isMeaningful {
                let idx = nextIndex
                nextIndex += 1

                indexMap[idx] = IndexedAxElement(
                    index: idx,
                    element: el,
                    bounds: rect,
                    role: role,
                    name: label,
                    actions: actions,
                    windowId: win.id
                )

                var line = String(repeating: " ", count: depth * 2) + "[\(idx)] \(role)"
                if !label.isEmpty { line += " \"\(label)\"" }
                if !attrs.isEmpty { line += " (\(attrs.joined(separator: ", ")))" }
                if let v = valueStr { line += " value=\"\(v)\"" }
                if !actions.isEmpty { line += " actions=[\(actions.joined(separator: ", "))]" }

                lines.append(line)
                if focused { focusedLine = line.trimmingCharacters(in: .whitespaces) }
                if selected { selectedElements.append(line.trimmingCharacters(in: .whitespaces)) }
                nextDepth = depth + 1
            }

            // Walk children
            var childrenVal: AnyObject?
            if AXUIElementCopyAttributeValue(el, kAXChildrenAttribute as CFString, &childrenVal) == .success,
               let children = childrenVal as? [AXUIElement] {
                var siblingCount = 0
                for child in children {
                    siblingCount += 1
                    if siblingCount > 120 || nextIndex > Self.maxNodes || Date().timeIntervalSince(startTime) > Self.timeoutSeconds {
                        truncated = true
                        break
                    }
                    walk(child, depth: nextDepth)
                }
            }
        }

        walk(rootWin, depth: 0)

        // Check app-level focused element if not caught during bounded walk
        if focusedLine == nil {
            var focVal: AnyObject?
            if AXUIElementCopyAttributeValue(appEl, kAXFocusedUIElementAttribute as CFString, &focVal) == .success,
               let focEl = focVal {
                let el = focEl as! AXUIElement
                let r = Self.copyStringAttr(el, kAXRoleAttribute) ?? "Control"
                let shortR = r.hasPrefix("AX") ? String(r.dropFirst(2)) : r
                let nm = Self.clean(Self.copyStringAttr(el, kAXTitleAttribute) ?? Self.copyStringAttr(el, kAXDescriptionAttribute) ?? "", 80)
                focusedLine = "\(shortR) \"\(nm)\" (focused)"
                if selectedText == nil, let sel = Self.copyStringAttr(el, kAXSelectedTextAttribute), !sel.isEmpty {
                    selectedText = sel
                }
                if documentText == nil, let doc = Self.copyValueString(el), !doc.isEmpty {
                    documentText = doc.count > Self.maxDocTextLen ? String(doc.prefix(Self.maxDocTextLen)) + "..." : doc
                }
            }
        }

        lock.lock()
        elementCache[win.id] = indexMap
        lock.unlock()

        return AccessibilityStateDto(
            tree: lines.joined(separator: "\n"),
            focused_element: focusedLine,
            selected_text: selectedText,
            selected_elements: selectedElements.isEmpty ? nil : selectedElements,
            document_text: documentText,
            element_count: indexMap.count,
            truncated: truncated
        )
    }

    func getElementClickPoint(windowId: Int64, elementIndex: Int) throws -> CGPoint {
        let entry = try getIndexedElement(windowId: windowId, elementIndex: elementIndex)
        let liveRect = Self.copyFrame(entry.element)
        let rect = (!liveRect.isNull && liveRect.width > 0 && liveRect.height > 0) ? liveRect : entry.bounds
        guard !rect.isNull && rect.width > 0 && rect.height > 0 else {
            throw CuaError("Element [\(elementIndex)] has no valid on-screen bounding rectangle.")
        }
        return CGPoint(x: rect.midX, y: rect.midY)
    }

    private static let editableRoles: Set<String> = ["TextField", "TextArea", "SearchField", "ComboBox"]

    func tryBackgroundClickElement(windowId: Int64, elementIndex: Int) throws -> Bool {
        let entry = try getIndexedElement(windowId: windowId, elementIndex: elementIndex)
        if Self.editableRoles.contains(entry.role) {
            return false
        }
        let err = AXUIElementPerformAction(entry.element, kAXPressAction as CFString)
        if err == .success {
            Thread.sleep(forTimeInterval: 0.06)
            return true
        }
        return false
    }

    // Section E / Item 4 fix: ALWAYS check live AX frame before trusting a cached element!
    func findInteractiveElementAtPoint(windowId: Int64, point: CGPoint) -> Int? {
        lock.lock()
        let snapshot = elementCache[windowId]
        lock.unlock()
        guard let map = snapshot else { return nil }

        var bestIdx: Int?
        var bestArea = CGFloat.greatestFiniteMagnitude
        for (idx, entry) in map {
            if idx == 1 || entry.actions.isEmpty { continue }
            if Self.editableRoles.contains(entry.role) { continue }
            let liveRect = Self.copyFrame(entry.element)
            if liveRect.isNull || liveRect.width <= 0 || liveRect.height <= 0 { continue }
            if liveRect.contains(point) {
                let area = liveRect.width * liveRect.height
                if area < bestArea {
                    bestArea = area
                    bestIdx = idx
                }
            }
        }
        return bestIdx
    }

    func trySetValue(windowId: Int64, elementIndex: Int, value: String) throws -> Bool {
        let entry = try getIndexedElement(windowId: windowId, elementIndex: elementIndex)
        let err = AXUIElementSetAttributeValue(entry.element, kAXValueAttribute as CFString, value as CFTypeRef)
        if err == .success {
            Thread.sleep(forTimeInterval: 0.06)
            return true
        }
        return false
    }

    func performSecondaryAction(windowId: Int64, elementIndex: Int, action: String) throws {
        let entry = try getIndexedElement(windowId: windowId, elementIndex: elementIndex)
        let act = action.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()

        if act == "focus" {
            AXUIElementSetAttributeValue(entry.element, kAXFocusedAttribute as CFString, kCFBooleanTrue)
            Thread.sleep(forTimeInterval: 0.05)
            return
        }

        let mapped: String
        switch act {
        case "invoke", "press", "click", "toggle", "expand", "collapse", "select":
            mapped = kAXPressAction as String
        case "show menu", "showmenu", "menu":
            mapped = kAXShowMenuAction as String
        case "confirm":
            mapped = kAXConfirmAction as String
        case "cancel":
            mapped = kAXCancelAction as String
        case "increment":
            mapped = kAXIncrementAction as String
        case "decrement":
            mapped = kAXDecrementAction as String
        case "raise":
            mapped = kAXRaiseAction as String
        default:
            // Try direct match against exposed AX actions
            if let exact = entry.actions.first(where: { $0.lowercased() == act || "ax\(act)" == $0.lowercased() }) {
                mapped = exact.hasPrefix("AX") ? exact : "AX\(exact)"
            } else {
                mapped = action.hasPrefix("AX") ? action : "AX\(action)"
            }
        }

        let err = AXUIElementPerformAction(entry.element, mapped as CFString)
        if err != .success {
            throw CuaError("AX action '\(mapped)' failed on element [\(elementIndex)] (AXError \(err.rawValue)).")
        }
        Thread.sleep(forTimeInterval: 0.08)
    }

    private func getIndexedElement(windowId: Int64, elementIndex: Int) throws -> IndexedAxElement {
        lock.lock()
        defer { lock.unlock() }
        guard let map = elementCache[windowId], let entry = map[elementIndex] else {
            throw CuaError("Element index \(elementIndex) is not in the latest accessibility tree for window \(windowId). Call get_window_state with include_text=true first.")
        }
        return entry
    }

    private static func copyStringAttr(_ el: AXUIElement, _ attr: String) -> String? {
        var val: AnyObject?
        guard AXUIElementCopyAttributeValue(el, attr as CFString, &val) == .success else { return nil }
        return val as? String
    }

    private static func copyBoolAttr(_ el: AXUIElement, _ attr: String) -> Bool? {
        var val: AnyObject?
        guard AXUIElementCopyAttributeValue(el, attr as CFString, &val) == .success else { return nil }
        if let num = val as? NSNumber { return num.boolValue }
        return nil
    }

    private static func copyValueString(_ el: AXUIElement) -> String? {
        var val: AnyObject?
        guard AXUIElementCopyAttributeValue(el, kAXValueAttribute as CFString, &val) == .success else { return nil }
        if let s = val as? String { return s }
        if let n = val as? NSNumber { return n.stringValue }
        return nil
    }

    private static func copyActions(_ el: AXUIElement) -> [String] {
        var names: CFArray?
        guard AXUIElementCopyActionNames(el, &names) == .success, let arr = names as? [String] else {
            return []
        }
        let interesting: Set<String> = [
            "AXPress", "AXShowMenu", "AXConfirm", "AXCancel", "AXIncrement", "AXDecrement", "AXPick", "AXRaise"
        ]
        return arr.filter { interesting.contains($0) }.map {
            $0 == "AXPress" ? "Invoke" : ($0.hasPrefix("AX") ? String($0.dropFirst(2)) : $0)
        }
    }

    private static func copyFrame(_ el: AXUIElement) -> CGRect {
        var posVal: AnyObject?
        var sizeVal: AnyObject?
        guard AXUIElementCopyAttributeValue(el, kAXPositionAttribute as CFString, &posVal) == .success,
              AXUIElementCopyAttributeValue(el, kAXSizeAttribute as CFString, &sizeVal) == .success else {
            return .null
        }
        var pt = CGPoint.zero
        var sz = CGSize.zero
        guard let pRef = posVal, let sRef = sizeVal,
              AXValueGetValue(pRef as! AXValue, .cgPoint, &pt),
              AXValueGetValue(sRef as! AXValue, .cgSize, &sz) else {
            return .null
        }
        return CGRect(origin: pt, size: sz)
    }

    private static func clean(_ s: String, _ maxLen: Int) -> String {
        let single = s
            .replacingOccurrences(of: "\r\n", with: " ")
            .replacingOccurrences(of: "\n", with: " ")
            .replacingOccurrences(of: "\r", with: " ")
            .replacingOccurrences(of: "\t", with: " ")
            .trimmingCharacters(in: .whitespaces)
        return single.count > maxLen ? String(single.prefix(maxLen)) + "..." : single
    }
}
