using System.Diagnostics;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Cv = OpenCvSharp;

namespace GuideMate.App;

internal static class GameMapCapture
{
    internal sealed record Frame(byte[] Image, Drawing.Rectangle Bounds, nint Handle);
    internal sealed record PixelFrame(Cv.Mat Image, Drawing.Rectangle Bounds, nint Handle, long CaptureStarted) : IDisposable
    {
        public void Dispose() => Image.Dispose();
    }

    public static nint ForegroundGame()
    {
        var handle = GetForegroundWindow();
        GetWindowThreadProcessId(handle, out var id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            return process.ProcessName is "YuanShen" or "GenshinImpact" ? handle : 0;
        }
        catch (ArgumentException) { return 0; }
    }

    public static Drawing.Rectangle Bounds(nint handle)
    {
        if (!GetClientRect(handle, out var rect) || !ClientToScreen(handle, ref rect)) return Drawing.Rectangle.Empty;
        // ClientToScreen converts the first POINT (left/top); right/bottom still hold client size.
        return new(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private static Drawing.Rectangle CropBounds(Drawing.Rectangle bounds, ArrowRegion? region)
    {
        if (region is not { } r) return bounds;
        return new(bounds.X + (int)Math.Round(bounds.Width * r.X), bounds.Y + (int)Math.Round(bounds.Height * r.Y),
            (int)Math.Round(bounds.Width * r.Width), (int)Math.Round(bounds.Height * r.Height));
    }

    public static bool IsCurrentWindow(nint handle, Drawing.Rectangle fullBounds) =>
        handle != 0 && GetForegroundWindow() == handle && Bounds(handle) == fullBounds;

    public static Frame? Capture(ArrowRegion? region = null)
    {
        var handle = ForegroundGame();
        using var frame = CapturePixels(handle, Bounds(handle), region);
        if (frame == null) return null;
        // 仅手动校准窗口需要编码图片；实时识别直接传递独立拥有的像素矩阵。
        Cv.Cv2.ImEncode(".bmp", frame.Image, out var bytes);
        return new(bytes, frame.Bounds, frame.Handle);
    }

    public static PixelFrame? CapturePixels(nint handle, Drawing.Rectangle fullBounds, ArrowRegion? region)
    {
        if (!IsCurrentWindow(handle, fullBounds)) return null;
        var bounds = CropBounds(fullBounds, region);
        if (bounds.Width < 32 || bounds.Height < 32 || bounds.Width > 7680 || bounds.Height > 4320) return null;
        var captureStarted = 0L;
        var image = DrawPixels(bounds.Size, graphics =>
        {
            // 图像有效期从实际截图开始计，排除后台任务排队及截图准备时间。
            captureStarted = Environment.TickCount64;
            graphics.CopyFromScreen(bounds.Location, Drawing.Point.Empty, bounds.Size, Drawing.CopyPixelOperation.SourceCopy);
        });
        if (IsCurrentWindow(handle, fullBounds)) return new(image, bounds, handle, captureStarted);
        image.Dispose();
        return null;
    }

    private static Cv.Mat DrawPixels(Drawing.Size size, Action<Drawing.Graphics> draw)
    {
        // 直接写入 OpenCV 拥有的 BGR 缓冲，失锁时也不用锁定再克隆整张游戏窗口。
        // GDI+ 要求行跨度为四的倍数。额外列只用于对齐，返回的视图持有同一块像素。
        var width = (size.Width + 3) & ~3;
        using var pixels = new Cv.Mat(size.Height, width, Cv.MatType.CV_8UC3);
        using (var bitmap = new Drawing.Bitmap(size.Width, size.Height, checked((int)pixels.Step()),
            Drawing.Imaging.PixelFormat.Format24bppRgb, pixels.Data))
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
            draw(graphics);
        return new Cv.Mat(pixels, new Cv.Rect(0, 0, size.Width, size.Height));
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint id);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint handle, ref NativeRect point);
}
