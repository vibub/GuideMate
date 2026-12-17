using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

/// <summary>在两层共享大量地标时，比较地标之间的地形。只有本帧几何匹配产生的位姿才参与。</summary>
internal static class MapTerrainContrast
{
    private const int Step = 4;
    private const int Window = 7;

    public static void Write(Mat gray, string path)
    {
        using var small = new Mat();
        Cv2.Resize(gray, small, new(Math.Max(1, gray.Width / Step), Math.Max(1, gray.Height / Step)),
            interpolation: InterpolationFlags.Area);
        using var mean = new Mat();
        Cv2.Blur(small, mean, new(Window, Window));
        var pixels = small.AsRows<byte>();
        var average = mean.AsRows<byte>();
        var height = small.Height;
        for (var y = 0; y < height; y++)
        {
            var row = pixels[y]; var background = average[y];
            for (var x = 0; x < row.Length; x++)
                row[x] = (byte)Math.Clamp(128 + row[x] - background[x], 0, 255);
        }
        // 上半部分保留细节，下半部分只保存量化后的局部平均亮度。
        // 印在其他层上的暗色通道可能与当前层轮廓相同，单靠边缘无法分辨。
        for (var y = 0; y < height; y++)
        {
            var row = average[y];
            for (var x = 0; x < row.Length; x++) row[x] = (byte)((row[x] & 248) + 4);
        }
        using var features = new Mat();
        Cv2.VConcat([small, mean], features);
        if (!Cv2.ImWrite(path, features)) throw new IOException("无法保存分层地形特征。");
    }

    internal readonly record struct Sample(float Observed, float Expected, int Cell, float Tone, float ExpectedTone);
    internal sealed record Evidence(double Score, Sample[] Samples, double ToneError, double CoverageScore);

    // 对同一张小地图采样，排除中心箭头、图标、圆周和近乎无纹理的画面。
    public static Evidence? Measure(Mat gray, Mat icons, MapLocation pose, MapAsset asset, Mat reference)
    {
        var rw = asset.Width / Step; var rh = asset.Height / Step;
        var hasTone = reference.Height == rh * 2;
        if (reference.Empty() || reference.Width != rw || !hasTone && reference.Height != rh) return null;
        var sx = (double)rw / asset.Width; var sy = (double)rh / asset.Height;
        var pitch = Step / Math.Sqrt(pose.A * pose.A + pose.B * pose.B);
        var side = Math.Clamp((int)Math.Round(pitch * Window) | 1, 5, 101);
        using var background = new Mat(); using var smoothed = new Mat();
        Cv2.Blur(gray, background, new(side, side));
        var block = Math.Clamp((int)Math.Round(pitch) | 1, 1, 15);
        Cv2.Blur(gray, smoothed, new(block, block));
        var center = pose.PlayerPixel ?? new(gray.Width / 2d, gray.Height / 2d);
        var radius = Math.Min(gray.Width, gray.Height) / 2d;
        // 补足到 54–64 像素的选区包含圆外画面。缩小取样范围后逐像素比较，
        // 避免跳过仅剩一两个像素宽的通道。两张竞争图必须使用相同采样网格。
        var tiny = MinimapDetector.IsTinyCrop(gray.Size());
        var stride = tiny ? 1 : Math.Max(2, (int)Math.Round(radius / 30));
        var outerSquared = tiny ? .60 : .74;
        var count = 0;
        double xx = 0, yy = 0, xy = 0, toneError = 0, outside = 0;
        var contrast = reference.AsRows<byte>();
        var image = smoothed.AsRows<byte>();
        var mean = background.AsRows<byte>();
        var mask = icons.AsRows<byte>();
        var height = gray.Height; var width = gray.Width;
        var columns = (width + stride - 1) / stride;
        var samples = new Sample[columns * ((height + stride - 1) / stride)];
        for (var y = 0; y < height; y += stride)
        for (var x = 0; x < width; x += stride)
        {
            var dx = x - center.X; var dy = y - center.Y;
            var r2 = (dx * dx + dy * dy) / (radius * radius);
            if (r2 < .04 || r2 > outerSquared || mask[y][x] != 0) continue;
            var p = pose.ToAtlas(new(x, y));
            // 每个缩略像素对应一块原图的中心。双线性采样避免半个像素的位移偏向某个楼层。
            var left = (p.X + .5) * sx - .5; var top = (p.Y + .5) * sy - .5;
            var u = (int)Math.Floor(left); var v = (int)Math.Floor(top);
            var a = image[y][x] - mean[y][x];
            if ((uint)u >= rw - 1 || (uint)v >= rh - 1)
            {
                // 相邻层裁边不同。底图之外只有画面实际存在的纹理才提供反证，空白区域不扣分。
                outside += a * a;
                continue;
            }
            var fx = left - u; var fy = top - v;
            var upper = contrast[v]; var lower = contrast[v + 1];
            var b = (1 - fy) * ((1 - fx) * upper[u] + fx * upper[u + 1])
                + fy * ((1 - fx) * lower[u] + fx * lower[u + 1]) - 128;
            var tone = mean[y][x];
            double expectedTone = 0;
            if (hasTone)
            {
                upper = contrast[v + rh]; lower = contrast[v + rh + 1];
                expectedTone = (1 - fy) * ((1 - fx) * upper[u] + fx * upper[u + 1])
                    + fy * ((1 - fx) * lower[u] + fx * lower[u + 1]);
                toneError += Math.Abs(tone - expectedTone);
            }
            samples[y / stride * columns + x / stride] = new(a, (float)b,
                x * 6 / width + 6 * (y * 6 / height), tone, (float)expectedTone);
            xx += a * a; yy += b * b; xy += a * b;
            count++;
        }
        // 非当前楼层通常仍能看见相同轮廓，但亮暗起伏明显减弱。
        // 用两边的能量之和归一化，等比例变暗的纹理也会降低得分。
        return count >= 240 && xx >= count * 16 && yy >= count * 16
            ? new(2 * xy / (xx + yy), samples, hasTone ? toneError / count : double.PositiveInfinity,
                2 * xy / (xx + yy + outside)) : null;
    }

    // 环形建筑的内墙可能在两张地图上都能匹配。仅当整体纹理也很弱时，检查
    // 至少四个分区中的大面积明暗冲突，避免一处图标或半透明边缘否决整个楼层。
    public static bool ContradictsPassages(Evidence terrain)
    {
        if (terrain.Score >= .30 || terrain.ToneError < 18 || !double.IsFinite(terrain.ToneError)) return false;
        Span<int> cells = stackalloc int[36];
        cells.Clear();
        var blocks = 0;
        var count = 0;
        foreach (var point in terrain.Samples)
        {
            if (point == default || Math.Abs(point.Tone - point.ExpectedTone) < 32) continue;
            if (++cells[point.Cell] == 8) blocks++;
            count++;
        }
        return blocks >= 4 && count >= 96;
    }

    // 两张图都通过当前帧几何验证后，只比较它们有明显分歧的通道。压缩、透明度及
    // 地图外的背景会改变整体亮度，故还要限制绝对误差并要求多个区域一致。
    public static bool MatchesPassages(Evidence first, Evidence other)
    {
        if (first.ToneError > 14 || !double.IsFinite(other.ToneError)) return false;
        Span<int> votes = stackalloc int[36];
        votes.Clear();
        var count = 0; var wins = 0; var blocks = 0;
        double error = 0, rivalError = 0;
        for (var i = 0; i < first.Samples.Length; i++)
        {
            var a = first.Samples[i]; var b = other.Samples[i];
            if (a == default || b == default || Math.Abs(a.ExpectedTone - b.ExpectedTone) < 24) continue;
            var actual = Math.Abs(a.Tone - a.ExpectedTone);
            var rival = Math.Abs(b.Tone - b.ExpectedTone);
            count++;
            error += actual;
            rivalError += rival;
            if (actual > 12 || actual * 2 >= rival) continue;
            wins++;
            if (++votes[a.Cell] == 8) blocks++;
        }
        return count >= 64 && blocks >= 4 && wins >= count * .75
            && error < count * 11 && error * 3 < rivalError;
    }

    // 两层共用走廊时，计入另一层记录范围之外、画面中实际出现的边缘。
    // 纹理需要分布在多个格子，有方向一致的明暗起伏，且通道平均亮度相符。
    internal static bool MatchesUncoveredEdges(Evidence first, Evidence other)
    {
        if (first.ToneError > 14 || !double.IsFinite(other.ToneError) || first.CoverageScore - other.CoverageScore < .06) return false;
        Span<int> cells = stackalloc int[36];
        cells.Clear();
        var count = 0;
        var blocks = 0;
        double xx = 0, yy = 0, xy = 0, error = 0;
        for (var i = 0; i < first.Samples.Length; i++)
        {
            var p = first.Samples[i];
            if (p == default || other.Samples[i] != default) continue;
            count++;
            xx += p.Observed * p.Observed;
            yy += p.Expected * p.Expected;
            xy += p.Observed * p.Expected;
            error += Math.Abs(p.Tone - p.ExpectedTone);
            if (Math.Abs(p.Expected) >= 8 && Math.Abs(p.Observed - p.Expected) < .6 * Math.Abs(p.Expected)
                && ++cells[p.Cell] == 5) blocks++;
        }
        return count >= 64 && blocks >= 4 && error <= count * 12 && 2 * xy >= .70 * (xx + yy);
    }

    // 两张图的走廊、边线可能大部分重合。只在可分辨的区域比较误差，要求多个分散的
    // 地块给出相同结论。另一张底图边界外只计本帧确实看得见且与主图吻合的纹理。
    public static bool DistinctAcrossCells(Evidence first, Evidence other)
    {
        Span<(double FirstError, double OtherError, int Count)> cells = stackalloc (double, double, int)[36];
        cells.Clear();
        var count = 0;
        double totalFirst = 0, totalOther = 0;
        for (var i = 0; i < first.Samples.Length; i++)
        {
            var point = first.Samples[i];
            var rival = other.Samples[i];
            if (point == default || Math.Abs(point.Expected - rival.Expected) < 10) continue;
            var a = point.Observed - point.Expected;
            var b = rival == default ? point.Observed : rival.Observed - rival.Expected;
            ref var cell = ref cells[point.Cell];
            cell.FirstError += a * a;
            cell.OtherError += b * b;
            cell.Count++;
            totalFirst += a * a;
            totalOther += b * b;
            count++;
        }
        if (count < 96 || totalOther < 2.5 * totalFirst) return false;
        var wins = 0;
        var losses = 0;
        foreach (var cell in cells)
        {
            if (cell.Count < 4) continue;
            if (cell.OtherError > 2 * cell.FirstError) wins++;
            if (cell.FirstError > 2 * cell.OtherError) losses++;
        }
        return wins >= 8 && wins >= 4 * losses;
    }
}
