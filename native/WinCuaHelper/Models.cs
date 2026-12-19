using System.Text.Json.Serialization;

namespace WinCuaHelper;

public sealed class WindowBounds
{
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
}

public sealed class WindowDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("app")] public string App { get; set; } = string.Empty;
    [JsonPropertyName("processName")] public string ProcessName { get; set; } = string.Empty;
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("className")] public string ClassName { get; set; } = string.Empty;
    [JsonPropertyName("bounds")] public WindowBounds Bounds { get; set; } = new();
    [JsonPropertyName("isMinimized")] public bool IsMinimized { get; set; }
    [JsonPropertyName("isForeground")] public bool IsForeground { get; set; }
    [JsonPropertyName("dpiScale")] public double DpiScale { get; set; } = 1.0;
}

public sealed class AppDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("isRunning")] public bool IsRunning { get; set; }
    [JsonPropertyName("windows")] public List<WindowDto> Windows { get; set; } = new();
}

public sealed class ScreenshotDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("zIndex")] public int ZIndex { get; set; }
    [JsonPropertyName("originX")] public int OriginX { get; set; }
    [JsonPropertyName("originY")] public int OriginY { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("captureWidth")] public int CaptureWidth { get; set; }
    [JsonPropertyName("captureHeight")] public int CaptureHeight { get; set; }
    [JsonPropertyName("windowId")] public long WindowId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("mimeType")] public string MimeType { get; set; } = "image/png";
    [JsonPropertyName("base64")] public string Base64 { get; set; } = string.Empty;
    [JsonPropertyName("warning")] public string? Warning { get; set; }
}

public sealed class AccessibilityStateDto
{
    [JsonPropertyName("tree")] public string Tree { get; set; } = string.Empty;
    [JsonPropertyName("focused_element")] public string? FocusedElement { get; set; }
    [JsonPropertyName("selected_text")] public string? SelectedText { get; set; }
    [JsonPropertyName("selected_elements")] public List<string>? SelectedElements { get; set; }
    [JsonPropertyName("document_text")] public string? DocumentText { get; set; }
    [JsonPropertyName("element_count")] public int ElementCount { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
}

public sealed class WindowStateDto
{
    [JsonPropertyName("window")] public WindowDto Window { get; set; } = new();
    [JsonPropertyName("accessibility")] public AccessibilityStateDto? Accessibility { get; set; }
    [JsonPropertyName("screenshots")] public List<ScreenshotDto> Screenshots { get; set; } = new();
}
