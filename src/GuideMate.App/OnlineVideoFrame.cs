using System.Buffers;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Cv = OpenCvSharp;

namespace GuideMate.App;

internal sealed record OnlineVideoFrame(byte[] Image, int Width, int Height, double Time, string MediaKey, string Method, int DetailPixels);

public sealed partial class MainWindow
{
    private readonly record struct OnlinePreviewGeometry(double X, double Y, double Width, double Height, double ViewportWidth, double ViewportHeight);

    private sealed record OnlineFrameCapture(int Width, int Height, double Time, string MediaKey, string Method,
        string? FrameId, bool Paused, long CaptureStarted)
    {
        public string? CanvasData { get; init; }
        public ReadOnlyMemory<byte> PreviewData { get; init; }
        public OnlinePreviewGeometry PreviewGeometry { get; init; }
    }

    private async Task<OnlineVideoFrame?> CaptureOnlineFrameAsync(ArrowRegion? region = null, bool mapDetail = false)
    {
        var capture = await CaptureOnlineFrameSourceAsync(region, mapDetail);
        if (capture == null) return null;
        if (capture.CanvasData is { } canvas)
        {
            var bytes = await Task.Run(() => DecodeCanvasFrame(canvas));
            return new(bytes, capture.Width, capture.Height, capture.Time, capture.MediaKey, capture.Method,
                region == null ? Math.Min(1280, capture.Width) : (int)Math.Round(region.Width * capture.Width));
        }

        return await Task.Run(() =>
        {
            using var crop = DecodeOnlinePreview(capture, region, mapDetail, out var detailPixels);
            Cv.Cv2.ImEncode(mapDetail ? ".bmp" : ".png", crop, out var encoded);
            return new OnlineVideoFrame(encoded, capture.Width, capture.Height, capture.Time, capture.MediaKey, capture.Method, detailPixels);
        });
    }

    private async Task<OnlineFrameCapture?> CaptureOnlineFrameSourceAsync(ArrowRegion? region, bool mapDetail, string? previousFrameId = null)
    {
        var router = _videoRouter;
        if (router == null || !IsVisible || WindowState == WindowState.Minimized || !_browser.IsVisible) return null;
        var route = router.ActiveFrame;
        var requestedAt = Environment.TickCount64;
        var json = await router.ExecuteAsync("window.guideMate?.captureFrame(" + JsonSerializer.Serialize(region) + "," + (mapDetail ? "true" : "false") + "," + JsonSerializer.Serialize(previousFrameId) + ") ?? null");
        if (router.ActiveFrame != route) return null;
        using var document = JsonDocument.Parse(json);
        var info = document.RootElement;
        if (info.ValueKind != JsonValueKind.Object) return null;
        var width = (int)Finite(info, "width", 0); var height = (int)Finite(info, "height", 0);
        if (width <= 0 || height <= 0 || info.GetProperty("seeking").GetBoolean()) return null;
        var time = Finite(info, "time", 0); var key = info.GetProperty("mediaKey").GetString()!;
        var method = info.GetProperty("method").GetString()!;
        var frameId = info.TryGetProperty("frameId", out var identity) && identity.ValueKind == JsonValueKind.String ? identity.GetString() : null;
        var paused = info.TryGetProperty("paused", out var pause) && pause.ValueKind == JsonValueKind.True;
        if (method == "unchanged") return new(width, height, time, key, method, frameId, paused, requestedAt);
        if (method == "canvas")
            return new(width, height, time, key, method, frameId, paused, requestedAt) { CanvasData = info.GetProperty("data").GetString()! };

        // Canvas may be tainted by a cross-origin video. Keep only the WebView calls on its dispatcher.
        using var stream = new MemoryStream();
        var captureStarted = Environment.TickCount64;
        await _browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        if (router.ActiveFrame != route) return null;
        // Reject a preview if the route, media or playback position changed while taking it.
        var afterJson = await router.ExecuteAsync("window.guideMate?.frameInfo() ?? null");
        using var after = JsonDocument.Parse(afterJson);
        if (router.ActiveFrame != route || after.RootElement.ValueKind != JsonValueKind.Object
            || after.RootElement.GetProperty("mediaKey").GetString() != key
            || after.RootElement.GetProperty("seeking").GetBoolean()
            || Math.Abs(Finite(after.RootElement, "time", 0) - time) > 0.35) return null;
        return new(width, height, time, key, method, frameId, paused, captureStarted)
        {
            PreviewData = new(stream.GetBuffer(), 0, (int)stream.Length),
            PreviewGeometry = new(Finite(info, "x", 0), Finite(info, "y", 0), Finite(info, "displayWidth", 0),
                Finite(info, "displayHeight", 0), Finite(info, "viewportWidth", 1), Finite(info, "viewportHeight", 1))
        };
    }

    private static byte[] DecodeCanvasFrame(string data) => Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);

    private static Cv.Mat DecodeMapCanvas(string data)
    {
        // 直接读取数据网址内的字符。整帧检索时不再额外复制一份大字符串和 JPEG 数组。
        var input = data.AsSpan(data.IndexOf(',') + 1);
        var buffer = ArrayPool<byte>.Shared.Rent(input.Length / 4 * 3);
        try
        {
            if (!Convert.TryFromBase64Chars(input, buffer, out var length) || length == 0)
                throw new FormatException("无法解码地图截图。");
            return Cv.Cv2.ImDecode(buffer.AsSpan(0, length), Cv.ImreadModes.Color);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static Cv.Mat DecodeOnlinePreview(OnlineFrameCapture capture, ArrowRegion? region, bool mapDetail, out int detailPixels)
    {
        using var image = Cv.Cv2.ImDecode(capture.PreviewData.Span, Cv.ImreadModes.Color);
        var geometry = capture.PreviewGeometry;
        var sx = image.Width / geometry.ViewportWidth; var sy = image.Height / geometry.ViewportHeight;
        var selection = region ?? new ArrowRegion(0, 0, 1, 1);
        var x = (int)Math.Round((geometry.X + selection.X * geometry.Width) * sx);
        var y = (int)Math.Round((geometry.Y + selection.Y * geometry.Height) * sy);
        var cropWidth = (int)Math.Round(selection.Width * geometry.Width * sx);
        var cropHeight = (int)Math.Round(selection.Height * geometry.Height * sy);
        if (cropWidth < 8 || cropHeight < 8) throw new InvalidOperationException("箭头画面太小，请放大播放器后重试。");
        if (x < 0 || y < 0 || x + cropWidth > image.Width || y + cropHeight > image.Height)
            throw new InvalidOperationException("箭头区域不完整，请把播放器滚动到可见位置。");
        var size = mapDetail ? new Cv.Size(Math.Min(3840, cropWidth), (int)Math.Round(cropHeight * Math.Min(1, 3840d / cropWidth)))
            : region == null ? new Cv.Size(Math.Min(1280, capture.Width), (int)Math.Round(capture.Height * Math.Min(1, 1280d / capture.Width))) : new Cv.Size(160, 160);
        detailPixels = Math.Min(cropWidth, size.Width);
        var roi = new Cv.Rect(x, y, cropWidth, cropHeight);
        if (size.Width == cropWidth && size.Height == cropHeight) return new Cv.Mat(image, roi);
        using var crop = new Cv.Mat(image, roi);
        var scaled = new Cv.Mat();
        try
        {
            Cv.Cv2.Resize(crop, scaled, size);
            return scaled;
        }
        catch
        {
            scaled.Dispose();
            throw;
        }
    }
}
