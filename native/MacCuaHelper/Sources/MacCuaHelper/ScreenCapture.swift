import AppKit
import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers
#if canImport(ScreenCaptureKit)
import ScreenCaptureKit
#endif

struct CachedScreenshotMeta {
    let id: String
    let windowId: Int64
    let originX: Int
    let originY: Int
    let captureWidth: Int
    let captureHeight: Int
    let imageWidth: Int
    let imageHeight: Int
    let capturedAt: Date
}

final class ScreenCaptureEngine {
    private static let defaultMaxWidth = 1024
    private static let targetMaxBytes = 42_000

    private let lock = NSLock()
    private var cache: [String: CachedScreenshotMeta] = [:]
    private var latestByWindow: [Int64: String] = [:]
    private var counter: Int64 = 0

    func captureWindow(_ win: WindowDto, maxWidth: Int = defaultMaxWidth, format: String = "jpeg", quality: Int = 74) throws -> [ScreenshotDto] {
        try SafetyGuard.ensureWindowAllowed(win)

        if !CGPreflightScreenCaptureAccess() {
            throw CuaError(
                "PERMISSION_REQUIRED: macOS Screen Recording permission is not granted. Open System Settings -> Privacy & Security -> Screen & System Audio Recording and allow Antigravity (or your host terminal / MacCuaHelper), then restart/retry."
            )
        }

        guard let cgImage = captureImage(windowId: CGWindowID(win.id)) else {
            throw CuaError("Failed to capture screenshot for window \(win.id) ('\(win.title)').")
        }

        let targetW = (maxWidth > 0 && cgImage.width > maxWidth) ? maxWidth : cgImage.width
        let targetH = targetW == cgImage.width
            ? cgImage.height
            : max(1, Int((Double(cgImage.height) * Double(targetW) / Double(cgImage.width)).rounded()))

        let finalImage: CGImage
        if targetW != cgImage.width {
            finalImage = resizeImage(cgImage, width: targetW, height: targetH) ?? cgImage
        } else {
            finalImage = cgImage
        }

        let (data, mimeType) = try encodeImage(finalImage, format: format, quality: quality)
        let b64 = data.base64EncodedString()

        lock.lock()
        counter += 1
        let shotId = "shot_\(win.id)_\(counter)"
        let meta = CachedScreenshotMeta(
            id: shotId,
            windowId: win.id,
            originX: win.bounds.x,
            originY: win.bounds.y,
            captureWidth: win.bounds.width,
            captureHeight: win.bounds.height,
            imageWidth: finalImage.width,
            imageHeight: finalImage.height,
            capturedAt: Date()
        )
        cache[shotId] = meta
        latestByWindow[win.id] = shotId
        pruneLocked()
        lock.unlock()

        return [
            ScreenshotDto(
                id: shotId,
                zIndex: 0,
                originX: win.bounds.x,
                originY: win.bounds.y,
                width: finalImage.width,
                height: finalImage.height,
                captureWidth: win.bounds.width,
                captureHeight: win.bounds.height,
                windowId: win.id,
                title: win.title,
                mimeType: mimeType,
                base64: b64
            )
        ]
    }

    // Section E / Item 4 fix: require valid cached screenshot, fail on resize, shift origin by live window bounds!
    func resolveCoordinates(windowId: Int64, x: Double, y: Double, screenshotId: String? = nil) throws -> CGPoint {
        lock.lock()
        let meta: CachedScreenshotMeta?
        if let sid = screenshotId, !sid.isEmpty {
            guard let found = cache[sid] else {
                lock.unlock()
                throw CuaError("STALE_SCREENSHOT: Unknown or expired screenshotId '\(sid)'. Capture a fresh screenshot first.")
            }
            meta = found
        } else if let latestId = latestByWindow[windowId] {
            meta = cache[latestId]
        } else {
            meta = nil
        }
        lock.unlock()

        guard let m = meta, m.imageWidth > 0, m.imageHeight > 0 else {
            throw CuaError("STALE_SCREENSHOT: No cached screenshot found for window \(windowId). Capture a fresh screenshot before using coordinate actions.")
        }

        let liveWin = try WindowDiscovery.getWindow(windowId: m.windowId)
        if abs(liveWin.bounds.width - m.captureWidth) > 2 || abs(liveWin.bounds.height - m.captureHeight) > 2 {
            throw CuaError(
                "STALE_SCREENSHOT: Window \(m.windowId) resized from \(m.captureWidth)x\(m.captureHeight) to \(liveWin.bounds.width)x\(liveWin.bounds.height) since screenshot '\(m.id)'. Capture a fresh screenshot first."
            )
        }

        // Shift origin by live window position so moved windows still hit exact targets!
        let scaleX = Double(m.captureWidth) / Double(m.imageWidth)
        let scaleY = Double(m.captureHeight) / Double(m.imageHeight)
        return CGPoint(
            x: Double(liveWin.bounds.x) + x * scaleX,
            y: Double(liveWin.bounds.y) + y * scaleY
        )
    }

    private func captureImage(windowId: CGWindowID) -> CGImage? {
        #if canImport(ScreenCaptureKit)
        if #available(macOS 14.0, *) {
            if let scImg = captureWithScreenCaptureKit(windowId: windowId) {
                return scImg
            }
        }
        #endif
        return captureWithScreencaptureCli(windowId: windowId)
    }

    #if canImport(ScreenCaptureKit)
    private final class ImageBox: @unchecked Sendable {
        var image: CGImage?
    }

    @available(macOS 14.0, *)
    private func captureWithScreenCaptureKit(windowId: CGWindowID) -> CGImage? {
        let sem = DispatchSemaphore(value: 0)
        let box = ImageBox()

        Task {
            defer { sem.signal() }
            do {
                let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false)
                guard let scWin = content.windows.first(where: { $0.windowID == windowId }) else {
                    return
                }
                let filter = SCContentFilter(desktopIndependentWindow: scWin)
                let scale = await MainActor.run { Self.backingScaleFactor(for: scWin.frame) }
                let config = SCStreamConfiguration()
                config.scalesToFit = false
                config.showsCursor = false
                // Section E fix: capture at native Retina backing scale before downscaling to maxWidth
                config.width = max(1, Int((scWin.frame.width * scale).rounded()))
                config.height = max(1, Int((scWin.frame.height * scale).rounded()))
                box.image = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config)
            } catch {
                box.image = nil
            }
        }

        _ = sem.wait(timeout: .now() + 4.0)
        return box.image
    }

    @MainActor
    private static func backingScaleFactor(for quartzFrame: CGRect) -> CGFloat {
        if let primaryH = NSScreen.screens.first?.frame.height {
            let center = NSPoint(x: quartzFrame.midX, y: primaryH - quartzFrame.midY)
            if let scr = NSScreen.screens.first(where: { $0.frame.contains(center) }) {
                return max(1.0, scr.backingScaleFactor)
            }
        }
        return max(1.0, NSScreen.main?.backingScaleFactor ?? 2.0)
    }
    #endif

    private func captureWithScreencaptureCli(windowId: CGWindowID) -> CGImage? {
        let tmpPath = (NSTemporaryDirectory() as NSString).appendingPathComponent("agy_cua_\(windowId)_\(UUID().uuidString).png")
        defer { try? FileManager.default.removeItem(atPath: tmpPath) }

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        proc.arguments = ["-l", String(windowId), "-x", "-o", "-t", "png", tmpPath]
        do {
            try proc.run()
            proc.waitUntilExit()
        } catch {
            return nil
        }

        guard proc.terminationStatus == 0,
              let src = CGImageSourceCreateWithURL(URL(fileURLWithPath: tmpPath) as CFURL, nil) else {
            return nil
        }
        return CGImageSourceCreateImageAtIndex(src, 0, nil)
    }

    private func resizeImage(_ image: CGImage, width: Int, height: Int) -> CGImage? {
        let colorSpace = image.colorSpace ?? CGColorSpaceCreateDeviceRGB()
        guard let ctx = CGContext(
            data: nil,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: 0,
            space: colorSpace,
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ) else { return nil }
        ctx.interpolationQuality = .high
        ctx.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        return ctx.makeImage()
    }

    private func encodeImage(_ image: CGImage, format: String, quality: Int) throws -> (Data, String) {
        if format.lowercased() == "png" {
            guard let data = encodeData(image, uti: UTType.png.identifier as CFString, quality: nil) else {
                throw CuaError("Failed to encode PNG screenshot.")
            }
            return (data, "image/png")
        }

        let q = Double(min(max(quality, 35), 92)) / 100.0
        guard var data = encodeData(image, uti: UTType.jpeg.identifier as CFString, quality: q) else {
            throw CuaError("Failed to encode JPEG screenshot.")
        }
        if data.count > Self.targetMaxBytes && q > 0.58 {
            if let smaller = encodeData(image, uti: UTType.jpeg.identifier as CFString, quality: 0.58) {
                data = smaller
            }
        }
        if data.count > Self.targetMaxBytes && q > 0.44 {
            if let smaller = encodeData(image, uti: UTType.jpeg.identifier as CFString, quality: 0.44) {
                data = smaller
            }
        }
        return (data, "image/jpeg")
    }

    private func encodeData(_ image: CGImage, uti: CFString, quality: Double?) -> Data? {
        let mutable = NSMutableData()
        guard let dest = CGImageDestinationCreateWithData(mutable, uti, 1, nil) else { return nil }
        var props: [CFString: Any] = [:]
        if let q = quality {
            props[kCGImageDestinationLossyCompressionQuality] = q
        }
        CGImageDestinationAddImage(dest, image, props as CFDictionary)
        guard CGImageDestinationFinalize(dest) else { return nil }
        return mutable as Data
    }

    private func pruneLocked() {
        if cache.count <= 48 { return }
        let sorted = cache.sorted { $0.value.capturedAt < $1.value.capturedAt }
        for (key, _) in sorted.prefix(cache.count - 32) {
            cache.removeValue(forKey: key)
        }
    }
}
