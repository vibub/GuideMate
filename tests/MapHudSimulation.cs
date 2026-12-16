using OpenCvSharp;

// 冷定位、连续传送与双路投影使用相同的画中画比例。不给识别程序原片的选区或箭心。
internal static class MapHudSimulation
{
    public static int Height(string mode) => mode switch
    {
        "hud-720" => 720,
        "hud-1080" => 1080,
        "hud-1440" => 1440,
        _ => 0
    };

    public static Rect Inset(int height) =>
        new(42 * height / 720, 16 * height / 720, 512 * height / 720, 288 * height / 720);

    public static Mat Create(Mat source, int height)
    {
        var window = new Mat(height, height * 16 / 9, MatType.CV_8UC3, Scalar.All(60));
        try
        {
            using var inset = new Mat(window, Inset(height));
            Cv2.Resize(source, inset, inset.Size(), interpolation: InterpolationFlags.Area);
            return window;
        }
        catch
        {
            window.Dispose();
            throw;
        }
    }
}
