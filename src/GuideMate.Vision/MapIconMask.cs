using OpenCvSharp;

namespace GuideMate.Vision;

internal static class MapIconMask
{
    // 小窗中单个传送点常只剩一两个亮像素，压缩后饱和度也会下降。仅在比较
    // 楼层明暗时把它们和相邻一圈排除，保留原图供玩家检测和地标匹配。
    public static Mat ForTerrain(Mat image)
    {
        if (!MinimapDetector.IsTinyCrop(image.Size())) return Create(image);
        using var hsv = new Mat();
        using var white = new Mat();
        using var cyan = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new(0, 0, 175), new(179, 90, 255), white);
        Cv2.InRange(hsv, new(80, 90, 165), new(113, 255, 255), cyan);
        Cv2.BitwiseOr(white, cyan, white);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new(3, 3));
        var mask = new Mat();
        Cv2.Dilate(white, mask, kernel);
        return mask;
    }

    // 极小画面中，方向文字的亮笔画与附近的白色图标会连成一片。
    // 只有亮笔画占据一定范围时才准备额外的遮罩。
    internal static Mat? BrightLabels(Mat image)
    {
        using var hsv = new Mat();
        using var bright = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new(0, 0, 212), new(179, 110, 255), bright);
        if (Cv2.CountNonZero(bright) < .05 * image.Total()) return null;
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new(5, 5));
        using var mask = new Mat();
        Cv2.Dilate(bright, mask, kernel);
        // 方位字带有深色描边。大片白雾或明亮的海岸没有这种相邻的明暗结构。
        Cv2.InRange(hsv, new(0, 0, 0), new(179, 255, 80), bright);
        Cv2.BitwiseAnd(mask, bright, bright);
        return Cv2.CountNonZero(bright) >= .03 * image.Total() ? mask.Clone() : null;
    }

    // 只排除小型高亮标记及其边缘，不填补被遮挡的地形，也不把整片浅色山体涂黑。
    public static Mat Create(Mat image, bool maskEdgeLabels = false)
    {
        using var hsv = new Mat(); Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        using var white = new Mat(); using var cyan = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 220), new Scalar(179, 60, 255), white);
        Cv2.InRange(hsv, new Scalar(80, 140, 190), new Scalar(106, 255, 255), cyan);
        Cv2.BitwiseOr(white, cyan, white);
        Cv2.FindContours(white, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var result = new Mat(image.Size(), MatType.CV_8UC1, Scalar.Black);
        var size = image.Size();
        var side = Math.Min(size.Width, size.Height);
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour); var box = Cv2.BoundingRect(contour);
            // 攻略常在小地图四边压上白色方位字。固定笔画不随地形移动，
            // 只在跟踪小选区时排除触边的较大标注，内部山地仍沿用小图标限制。
            var label = maskEdgeLabels && (box.Left == 0 || box.Top == 0 || box.Right == size.Width || box.Bottom == size.Height)
                && area < size.Width * size.Height * .08 && Math.Max(box.Width, box.Height) < side * .5;
            if (area < 4 || !label && (area > size.Width * size.Height * .035 || Math.Max(box.Width, box.Height) > side * .3))
                continue;
            Cv2.DrawContours(result, new[] { contour }, -1, Scalar.White, -1);
        }
        var padding = Math.Clamp((int)(side * .012), 2, 8);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new(padding * 2 + 1, padding * 2 + 1));
        Cv2.Dilate(result, result, kernel);
        return result;
    }
}
