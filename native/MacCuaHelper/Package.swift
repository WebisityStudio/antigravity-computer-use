// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "MacCuaHelper",
    platforms: [
        .macOS(.v13)
    ],
    products: [
        .executable(name: "MacCuaHelper", targets: ["MacCuaHelper"])
    ],
    targets: [
        .executableTarget(
            name: "MacCuaHelper",
            path: "Sources/MacCuaHelper",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("ApplicationServices"),
                .linkedFramework("CoreGraphics"),
                .linkedFramework("ImageIO"),
                .linkedFramework("UniformTypeIdentifiers"),
                .linkedFramework("ScreenCaptureKit")
            ]
        )
    ]
)
