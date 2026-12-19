import Foundation

struct WindowBounds: Codable {
    let x: Int
    let y: Int
    let width: Int
    let height: Int
}

struct WindowDto: Codable {
    let id: Int64
    let app: String
    let processName: String
    let pid: Int32
    let title: String
    let className: String
    let bounds: WindowBounds
    let isMinimized: Bool
    let isForeground: Bool
    let dpiScale: Double
}

struct AppDto: Codable {
    let id: String
    let displayName: String
    let isRunning: Bool
    let windows: [WindowDto]
}

struct ScreenshotDto: Codable {
    let id: String
    let zIndex: Int
    let originX: Int
    let originY: Int
    let width: Int
    let height: Int
    let captureWidth: Int
    let captureHeight: Int
    let windowId: Int64
    let title: String?
    let mimeType: String
    let base64: String
}

struct AccessibilityStateDto: Codable {
    let tree: String
    let focused_element: String?
    let selected_text: String?
    let selected_elements: [String]?
    let document_text: String?
    let element_count: Int
    let truncated: Bool
}

struct WindowStateDto: Codable {
    let window: WindowDto
    let accessibility: AccessibilityStateDto?
    let screenshots: [ScreenshotDto]
}

struct CuaError: Error, LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}
