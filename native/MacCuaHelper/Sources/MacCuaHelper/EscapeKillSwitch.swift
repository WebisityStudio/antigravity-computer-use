import AppKit
import CoreGraphics
import Foundation

final class EscapeKillSwitch {
    static let injectedMagicTag: Int64 = 0x41475943 // "AGYC"

    private let lock = NSLock()
    private var _armed = false
    private var _cancelled = false
    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var globalMonitor: Any?

    var onEscPressed: (() -> Void)?

    var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return _cancelled
    }

    func installOnMainThread() {
        // Prefer passive CGEventTap so we can check injectedMagicTag cleanly
        let mask = CGEventMask(1 << CGEventType.keyDown.rawValue)
        let refcon = Unmanaged.passUnretained(self).toOpaque()

        if let tap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .listenOnly,
            eventsOfInterest: mask,
            callback: { _, type, event, userInfo in
                // Section E fix: re-enable the event tap if macOS disables it on timeout or user input!
                if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
                    if let userInfo = userInfo {
                        let me = Unmanaged<EscapeKillSwitch>.fromOpaque(userInfo).takeUnretainedValue()
                        if let tap = me.eventTap {
                            CGEvent.tapEnable(tap: tap, enable: true)
                        }
                    }
                    return Unmanaged.passUnretained(event)
                }
                guard type == .keyDown, let userInfo = userInfo else {
                    return Unmanaged.passUnretained(event)
                }
                let me = Unmanaged<EscapeKillSwitch>.fromOpaque(userInfo).takeUnretainedValue()
                let keyCode = event.getIntegerValueField(.keyboardEventKeycode)
                let userData = event.getIntegerValueField(.eventSourceUserData)
                if keyCode == 53 && userData != EscapeKillSwitch.injectedMagicTag {
                    me.handlePhysicalEscape()
                }
                return Unmanaged.passUnretained(event)
            },
            userInfo: refcon
        ) {
            eventTap = tap
            let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
            runLoopSource = source
            CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
            CGEvent.tapEnable(tap: tap, enable: true)
            return
        }

        // Fallback if tap creation fails before Accessibility is granted
        globalMonitor = NSEvent.addGlobalMonitorForEvents(matching: .keyDown) { [weak self] ev in
            if ev.keyCode == 53 {
                self?.handlePhysicalEscape()
            }
        }
    }

    private func handlePhysicalEscape() {
        var shouldTrigger = false
        lock.lock()
        if _armed {
            _cancelled = true
            _armed = false
            shouldTrigger = true
        }
        lock.unlock()

        if shouldTrigger {
            onEscPressed?()
        }
    }

    func arm() {
        lock.lock()
        _armed = true
        lock.unlock()
    }

    func disarm() {
        lock.lock()
        _armed = false
        lock.unlock()
    }

    func resetCancellation() {
        lock.lock()
        _cancelled = false
        lock.unlock()
    }

    func throwIfCancelled() throws {
        if isCancelled {
            throw CuaError("USER_CANCELLED: Computer Use was cancelled by the user pressing Esc. Stop issuing app input until the next turn.")
        }
    }

    func dispose() {
        if let source = runLoopSource {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
            runLoopSource = nil
        }
        if let tap = eventTap {
            CGEvent.tapEnable(tap: tap, enable: false)
            eventTap = nil
        }
        if let mon = globalMonitor {
            NSEvent.removeMonitor(mon)
            globalMonitor = nil
        }
    }
}
