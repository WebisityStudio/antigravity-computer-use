import AppKit
import Foundation

final class OverlayManager {
    private let enabled: Bool
    private var pillWindow: NSPanel?
    private var highlightWindow: NSPanel?
    private var statusField: NSTextField?
    private var detailField: NSTextField?
    private var dotView: NSView?
    private var idleTimer: Timer?
    private var flashTimer: Timer?

    var onIdleHidden: (() -> Void)?

    init() {
        enabled = ProcessInfo.processInfo.environment["AGY_CUA_OVERLAY"] != "0"
    }

    func initializeOnMainThread() {
        guard enabled else { return }
        pillWindow = createPillWindow()
        highlightWindow = createHighlightWindow()
    }

    func showActive(detail: String? = nil, targetBounds: WindowBounds? = nil, isBackground: Bool = true, targetIsForeground: Bool = false) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.idleTimer?.invalidate()
            self.idleTimer = Timer.scheduledTimer(withTimeInterval: 15.0, repeats: false) { [weak self] _ in
                self?.hideOnMain()
                self?.onIdleHidden?()
            }

            guard self.enabled, let pill = self.pillWindow else { return }
            self.flashTimer?.invalidate()
            self.flashTimer = nil

            self.statusField?.stringValue = isBackground
                ? "Antigravity is working in background"
                : "Antigravity is using your computer"
            if let d = detail, !d.isEmpty {
                let clipped = d.count > 46 ? String(d.prefix(43)) + "..." : d
                self.detailField?.stringValue = clipped
                self.detailField?.isHidden = false
            } else {
                self.detailField?.isHidden = true
            }
            self.dotView?.layer?.backgroundColor = NSColor(calibratedRed: 0.23, green: 0.51, blue: 0.96, alpha: 1.0).cgColor

            self.positionPillTopCenter(targetBounds: isBackground ? nil : targetBounds)
            pill.orderFrontRegardless()

            // Only draw the highlight frame when the target window is actually frontmost
            self.updateHighlight(targetBounds: targetIsForeground ? targetBounds : nil)
        }
    }

    func showCancelledFlash() {
        guard enabled else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self = self, let pill = self.pillWindow else { return }
            self.idleTimer?.invalidate()
            self.highlightWindow?.orderOut(nil)

            self.statusField?.stringValue = "Computer Use cancelled"
            self.detailField?.stringValue = "Stopped by Esc"
            self.detailField?.isHidden = false
            self.dotView?.layer?.backgroundColor = NSColor(calibratedRed: 0.94, green: 0.27, blue: 0.27, alpha: 1.0).cgColor

            self.positionPillTopCenter(targetBounds: nil)
            pill.orderFrontRegardless()

            self.flashTimer?.invalidate()
            self.flashTimer = Timer.scheduledTimer(withTimeInterval: 1.6, repeats: false) { [weak self] _ in
                self?.hideOnMain()
            }
        }
    }

    func hide() {
        guard enabled else { return }
        DispatchQueue.main.async { [weak self] in
            self?.hideOnMain()
        }
    }

    private func hideOnMain() {
        idleTimer?.invalidate()
        idleTimer = nil
        flashTimer?.invalidate()
        flashTimer = nil
        pillWindow?.orderOut(nil)
        highlightWindow?.orderOut(nil)
    }

    private func createPillWindow() -> NSPanel {
        let panel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 390, height: 48),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.level = .floating
        panel.ignoresMouseEvents = true
        panel.hasShadow = true
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]

        let container = NSView(frame: NSRect(x: 0, y: 0, width: 390, height: 48))
        container.wantsLayer = true
        container.layer?.cornerRadius = 20
        container.layer?.backgroundColor = NSColor(calibratedRed: 0.07, green: 0.09, blue: 0.15, alpha: 0.93).cgColor
        container.layer?.borderColor = NSColor(calibratedRed: 0.23, green: 0.51, blue: 0.96, alpha: 0.85).cgColor
        container.layer?.borderWidth = 1.5

        let dot = NSView(frame: NSRect(x: 16, y: 19, width: 10, height: 10))
        dot.wantsLayer = true
        dot.layer?.cornerRadius = 5
        dot.layer?.backgroundColor = NSColor(calibratedRed: 0.23, green: 0.51, blue: 0.96, alpha: 1.0).cgColor
        container.addSubview(dot)
        dotView = dot

        let status = NSTextField(labelWithString: "Antigravity is using your computer")
        status.frame = NSRect(x: 34, y: 21, width: 245, height: 18)
        status.textColor = .white
        status.font = NSFont.systemFont(ofSize: 12.5, weight: .semibold)
        container.addSubview(status)
        statusField = status

        let detail = NSTextField(labelWithString: "")
        detail.frame = NSRect(x: 34, y: 6, width: 245, height: 15)
        detail.textColor = NSColor(calibratedRed: 0.61, green: 0.64, blue: 0.69, alpha: 1.0)
        detail.font = NSFont.systemFont(ofSize: 11, weight: .regular)
        detail.isHidden = true
        container.addSubview(detail)
        detailField = detail

        let badge = NSView(frame: NSRect(x: 286, y: 12, width: 90, height: 24))
        badge.wantsLayer = true
        badge.layer?.cornerRadius = 10
        badge.layer?.backgroundColor = NSColor(white: 1.0, alpha: 0.16).cgColor
        badge.layer?.borderColor = NSColor(white: 1.0, alpha: 0.30).cgColor
        badge.layer?.borderWidth = 1

        let badgeText = NSTextField(labelWithString: "Esc to cancel")
        badgeText.frame = NSRect(x: 8, y: 4, width: 74, height: 16)
        badgeText.alignment = .center
        badgeText.textColor = NSColor(white: 0.92, alpha: 1.0)
        badgeText.font = NSFont.systemFont(ofSize: 10.5, weight: .medium)
        badge.addSubview(badgeText)
        container.addSubview(badge)

        panel.contentView = container
        return panel
    }

    private func createHighlightWindow() -> NSPanel {
        let panel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 100, height: 100),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.level = .floating
        panel.ignoresMouseEvents = true
        panel.hasShadow = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]

        let border = NSView(frame: NSRect(x: 0, y: 0, width: 100, height: 100))
        border.autoresizingMask = [.width, .height]
        border.wantsLayer = true
        border.layer?.cornerRadius = 8
        border.layer?.borderWidth = 3
        border.layer?.borderColor = NSColor(calibratedRed: 0.23, green: 0.51, blue: 0.96, alpha: 0.85).cgColor
        panel.contentView = border
        return panel
    }

    private func positionPillTopCenter(targetBounds: WindowBounds?) {
        guard let pill = pillWindow else { return }
        let screen = findScreen(for: targetBounds) ?? NSScreen.main ?? NSScreen.screens.first
        guard let scr = screen else { return }
        let vis = scr.visibleFrame
        let w = pill.frame.width
        let h = pill.frame.height
        let x = vis.origin.x + (vis.width - w) / 2.0
        let y = vis.origin.y + vis.height - h - 10.0
        pill.setFrameOrigin(NSPoint(x: x, y: y))
    }

    private func updateHighlight(targetBounds: WindowBounds?) {
        guard let hl = highlightWindow else { return }
        guard let b = targetBounds, b.width >= 20, b.height >= 20 else {
            hl.orderOut(nil)
            return
        }
        // Convert top-left Quartz global coords to bottom-left AppKit screen coords
        guard let primaryHeight = NSScreen.screens.first?.frame.height else {
            hl.orderOut(nil)
            return
        }
        let appKitY = primaryHeight - CGFloat(b.y + b.height)
        hl.setFrame(NSRect(x: CGFloat(b.x), y: appKitY, width: CGFloat(b.width), height: CGFloat(b.height)), display: true)
        hl.orderFrontRegardless()
    }

    private func findScreen(for bounds: WindowBounds?) -> NSScreen? {
        guard let b = bounds, let primaryHeight = NSScreen.screens.first?.frame.height else {
            return NSScreen.main
        }
        let cx = CGFloat(b.x) + CGFloat(b.width) / 2.0
        let cy = primaryHeight - (CGFloat(b.y) + CGFloat(b.height) / 2.0)
        let pt = NSPoint(x: cx, y: cy)
        return NSScreen.screens.first(where: { $0.frame.contains(pt) }) ?? NSScreen.main
    }
}
