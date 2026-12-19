using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace WinCuaHelper;

internal sealed class CachedScreenshotMeta
{
    public required string Id { get; init; }
    public required long WindowId { get; init; }
    public required int OriginX { get; init; }
    public required int OriginY { get; init; }
    public required int CaptureWidth { get; init; }
    public required int CaptureHeight { get; init; }
    public required int ImageWidth { get; init; }
    public required int ImageHeight { get; init; }
    public required DateTime CapturedAtUtc { get; init; }
}

internal sealed class ScreenCaptureEngine
{
    private const int DefaultMaxWidth = 1024;
    private const int TargetMaxBytes = 42_000;
    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));

    private readonly ConcurrentDictionary<string, CachedScreenshotMeta> _cache = new();
    private readonly ConcurrentDictionary<long, string> _latestByWindow = new();
    private long _counter;

    public List<ScreenshotDto> CaptureWindowAndPopups(
        IntPtr targetWindow,
        int maxWidth = DefaultMaxWidth,
        string format = "jpeg",
        int quality = 74)
    {
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        var targets = new List<(IntPtr Hwnd, int ZIndex)>();
        var popups = WindowDiscovery.ListOwnedPopupsAndDialogs(targetWindow);

        targets.Add((targetWindow, 0));
        for (int i = 0; i < popups.Count && i < 3; i++)
        {
            targets.Add((popups[i], popups.Count - i));
        }

        var results = new List<ScreenshotDto>();
        foreach (var (hwnd, zIndex) in targets.OrderBy(t => t.ZIndex))
        {
            var shot = CaptureSingleWindow(hwnd, targetWindow.ToInt64(), zIndex, maxWidth, format, quality);
            if (shot != null)
            {
                results.Add(shot);
            }
        }

        if (results.Count > 0)
        {
            _latestByWindow[targetWindow.ToInt64()] = results[0].Id;
        }

        PruneOldCache();
        return results;
    }

    public (int ScreenX, int ScreenY, IntPtr ResolvedWindow) ResolveCoordinates(
        long windowId,
        double x,
        double y,
        string? screenshotId = null)
    {
        CachedScreenshotMeta? meta = null;

        if (!string.IsNullOrWhiteSpace(screenshotId))
        {
            if (!_cache.TryGetValue(screenshotId, out meta))
            {
                throw new InvalidOperationException($"STALE_SCREENSHOT: Unknown or expired screenshotId '{screenshotId}'. Capture a fresh screenshot first.");
            }
        }
        else if (_latestByWindow.TryGetValue(windowId, out string? latestId))
        {
            _cache.TryGetValue(latestId, out meta);
        }

        if (meta == null || meta.ImageWidth <= 0 || meta.ImageHeight <= 0)
        {
            throw new InvalidOperationException(
                $"STALE_SCREENSHOT: No cached screenshot found for window {windowId} (it may have expired or never been captured). Capture a fresh screenshot before using coordinate actions.");
        }

        IntPtr targetHwnd = new(meta.WindowId);
        if (!NativeMethods.IsWindow(targetHwnd))
        {
            throw new InvalidOperationException($"Window {meta.WindowId} no longer exists.");
        }

        // Compare live window geometry against capture-time geometry (Item 4)
        var liveRect = NativeMethods.GetAccurateWindowRect(targetHwnd);
        if (liveRect.Width > 0 && liveRect.Height > 0)
        {
            if (Math.Abs(liveRect.Width - meta.CaptureWidth) > 2 ||
                Math.Abs(liveRect.Height - meta.CaptureHeight) > 2)
            {
                throw new InvalidOperationException(
                    $"STALE_SCREENSHOT: Window {meta.WindowId} resized from {meta.CaptureWidth}x{meta.CaptureHeight} to {liveRect.Width}x{liveRect.Height} since screenshot '{meta.Id}'. Capture a fresh screenshot first.");
            }
        }

        // Shift origin by how far the window moved since capture time!
        int liveOriginX = liveRect.Width > 0 ? liveRect.Left : meta.OriginX;
        int liveOriginY = liveRect.Height > 0 ? liveRect.Top : meta.OriginY;

        double scaleX = (double)meta.CaptureWidth / meta.ImageWidth;
        double scaleY = (double)meta.CaptureHeight / meta.ImageHeight;
        int sx = liveOriginX + (int)Math.Round(x * scaleX);
        int sy = liveOriginY + (int)Math.Round(y * scaleY);
        return (sx, sy, targetHwnd);
    }

    private ScreenshotDto? CaptureSingleWindow(
        IntPtr hwnd,
        long ownerWindowId,
        int zIndex,
        int maxWidth,
        string format,
        int quality)
    {
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return null;
        }

        NativeMethods.GetWindowRect(hwnd, out var fullRect);
        var dwmRect = NativeMethods.GetAccurateWindowRect(hwnd);

        int capW = dwmRect.Width > 0 ? dwmRect.Width : fullRect.Width;
        int capH = dwmRect.Height > 0 ? dwmRect.Height : fullRect.Height;
        if (capW <= 0 || capH <= 0) return null;

        string? warning = null;
        Bitmap? raw = CaptureWithPrintWindow(hwnd, fullRect, dwmRect, out bool wasUniformBlack);

        // Item 14: ONLY fall back to CopyFromScreen if WindowFromPoint verifies the target window
        // is actually visible and uncovered across multiple sample points (never leak covering apps!).
        if (raw == null || wasUniformBlack)
        {
            if (IsWindowUncoveredOnScreen(hwnd, dwmRect))
            {
                raw?.Dispose();
                raw = CaptureWithScreenBitBlt(dwmRect);
            }
            else if (raw != null && wasUniformBlack)
            {
                warning = "PrintWindow returned a uniform black frame while window is occluded; screen BitBlt fallback skipped to avoid capturing covering windows.";
            }
            else
            {
                return null;
            }
        }

        if (raw == null) return null;

        using (raw)
        {
            Bitmap finalBmp = raw;
            bool disposeFinal = false;
            if (maxWidth > 0 && raw.Width > maxWidth)
            {
                double ratio = (double)maxWidth / raw.Width;
                int newW = maxWidth;
                int newH = Math.Max(1, (int)Math.Round(raw.Height * ratio));
                finalBmp = ResizeBitmap(raw, newW, newH);
                disposeFinal = true;
            }

            try
            {
                var (bytes, mimeType) = EncodeImage(finalBmp, format, quality);
                string base64 = Convert.ToBase64String(bytes);

                long idNum = Interlocked.Increment(ref _counter);
                string shotId = $"shot_{ownerWindowId}_{idNum}";

                var meta = new CachedScreenshotMeta
                {
                    Id = shotId,
                    WindowId = hwnd.ToInt64(),
                    OriginX = dwmRect.Left,
                    OriginY = dwmRect.Top,
                    CaptureWidth = capW,
                    CaptureHeight = capH,
                    ImageWidth = finalBmp.Width,
                    ImageHeight = finalBmp.Height,
                    CapturedAtUtc = DateTime.UtcNow
                };
                _cache[shotId] = meta;

                return new ScreenshotDto
                {
                    Id = shotId,
                    ZIndex = zIndex,
                    OriginX = dwmRect.Left,
                    OriginY = dwmRect.Top,
                    Width = finalBmp.Width,
                    Height = finalBmp.Height,
                    CaptureWidth = capW,
                    CaptureHeight = capH,
                    WindowId = hwnd.ToInt64(),
                    Title = NativeMethods.GetWindowTitle(hwnd),
                    MimeType = mimeType,
                    Base64 = base64,
                    Warning = warning
                };
            }
            finally
            {
                if (disposeFinal) finalBmp.Dispose();
            }
        }
    }

    private static bool IsWindowUncoveredOnScreen(IntPtr targetWindow, NativeMethods.RECT rect)
    {
        if (rect.Width < 10 || rect.Height < 10) return false;
        NativeMethods.GetWindowThreadProcessId(targetWindow, out uint targetPid);

        // Sample 5 points (center + 4 quadrants) to verify no covering app overlaps this area
        (double fx, double fy)[] fractions = [(0.5, 0.5), (0.2, 0.2), (0.8, 0.2), (0.2, 0.8), (0.8, 0.8)];
        foreach (var (fx, fy) in fractions)
        {
            int sx = rect.Left + (int)(rect.Width * fx);
            int sy = rect.Top + (int)(rect.Height * fy);
            IntPtr hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = sx, Y = sy });
            if (hit == IntPtr.Zero) return false;

            IntPtr root = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOT);
            IntPtr rootOwner = NativeMethods.GetAncestor(hit, NativeMethods.GA_ROOTOWNER);
            if (hit == targetWindow || root == targetWindow || rootOwner == targetWindow) continue;

            NativeMethods.GetWindowThreadProcessId(root != IntPtr.Zero ? root : hit, out uint hitPid);
            if (hitPid != targetPid) return false;
        }
        return true;
    }

    private static (byte[] Bytes, string MimeType) EncodeImage(Bitmap bmp, string format, int quality)
    {
        bool wantPng = format.Equals("png", StringComparison.OrdinalIgnoreCase) || JpegCodec == null;
        if (wantPng)
        {
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return (ms.ToArray(), "image/png");
        }

        int q = Math.Clamp(quality, 35, 92);
        byte[] encoded = EncodeJpeg(bmp, q);
        if (encoded.Length > TargetMaxBytes && q > 58)
        {
            encoded = EncodeJpeg(bmp, 58);
        }
        if (encoded.Length > TargetMaxBytes && q > 44)
        {
            encoded = EncodeJpeg(bmp, 44);
        }
        return (encoded, "image/jpeg");
    }

    private static byte[] EncodeJpeg(Bitmap bmp, int quality)
    {
        using var ms = new MemoryStream();
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        bmp.Save(ms, JpegCodec!, ep);
        return ms.ToArray();
    }

    private static Bitmap? CaptureWithPrintWindow(IntPtr hwnd, NativeMethods.RECT fullRect, NativeMethods.RECT dwmRect, out bool wasUniformBlack)
    {
        wasUniformBlack = false;
        if (fullRect.Width <= 0 || fullRect.Height <= 0) return null;

        using var fullBmp = new Bitmap(fullRect.Width, fullRect.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(fullBmp))
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                bool ok = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
                if (!ok)
                {
                    ok = NativeMethods.PrintWindow(hwnd, hdc, 0);
                }
                if (!ok) return null;
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        int cropX = Math.Clamp(dwmRect.Left - fullRect.Left, 0, Math.Max(0, fullBmp.Width - 1));
        int cropY = Math.Clamp(dwmRect.Top - fullRect.Top, 0, Math.Max(0, fullBmp.Height - 1));
        int cropW = Math.Clamp(dwmRect.Width, 1, fullBmp.Width - cropX);
        int cropH = Math.Clamp(dwmRect.Height, 1, fullBmp.Height - cropY);

        var cropped = new Bitmap(cropW, cropH, PixelFormat.Format32bppArgb);
        using (Graphics cg = Graphics.FromImage(cropped))
        {
            cg.DrawImage(fullBmp, new Rectangle(0, 0, cropW, cropH), new Rectangle(cropX, cropY, cropW, cropH), GraphicsUnit.Pixel);
        }

        wasUniformBlack = IsUniformBlack(cropped);
        return cropped;
    }

    private static Bitmap? CaptureWithScreenBitBlt(NativeMethods.RECT rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return null;
        var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(rect.Width, rect.Height), CopyPixelOperation.SourceCopy);
        }
        return bmp;
    }

    private static bool IsUniformBlack(Bitmap bmp)
    {
        int stepX = Math.Max(1, bmp.Width / 12);
        int stepY = Math.Max(1, bmp.Height / 12);
        for (int y = stepY / 2; y < bmp.Height; y += stepY)
        {
            for (int x = stepX / 2; x < bmp.Width; x += stepX)
            {
                Color c = bmp.GetPixel(x, y);
                if (c.R > 4 || c.G > 4 || c.B > 4)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static Bitmap ResizeBitmap(Bitmap src, int width, int height)
    {
        var dst = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.SmoothingMode = SmoothingMode.HighSpeed;
        g.PixelOffsetMode = PixelOffsetMode.HighSpeed;
        g.DrawImage(src, 0, 0, width, height);
        return dst;
    }

    private void PruneOldCache()
    {
        if (_cache.Count <= 48) return;
        var expired = _cache
            .OrderBy(kv => kv.Value.CapturedAtUtc)
            .Take(_cache.Count - 32)
            .Select(kv => kv.Key)
            .ToList();
        foreach (string key in expired)
        {
            _cache.TryRemove(key, out _);
        }
    }
}
