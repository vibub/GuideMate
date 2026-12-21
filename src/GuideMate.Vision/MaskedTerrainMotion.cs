using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

/// <summary>在密集标点之间采样地形边缘，直接估计相对绝对参考帧的平移。</summary>
internal sealed class MaskedTerrainMotion(Mat reference, Mat referenceIcons)
{
    private readonly int _referenceIconCount = Cv2.CountNonZero(referenceIcons);
    private Search? _coarse, _fine;
    private double[,]? _scores;

    public (MapPoint Shift, double Confidence)? Find(Mat current, Mat currentIcons, MapPoint? narrowShift,
        out MapPoint? candidateShift)
    {
        candidateShift = null;
        var denseIcons = Math.Max(_referenceIconCount, Cv2.CountNonZero(currentIcons)) >= reference.Total() * .015;
        // 无密集标点时，只有多个地形块已指向同一位移、但分布偏向一侧，才做边缘复核。
        if (!denseIcons && narrowShift == null) return null;

        var coarse = _coarse ??= new Search(reference, referenceIcons, 128);
        if (!coarse.HasTexture) return null;
        coarse.SetCurrent(current, currentIcons);
        const int radius = Search.CoarseRadius;
        var scores = _scores ??= new double[2 * radius + 1, 2 * radius + 1];
        coarse.ScoreGrid(scores);
        double peak = -1;
        int bx = 0, by = 0;
        for (var y = -radius; y <= radius; y++)
        for (var x = -radius; x <= radius; x++)
        {
            var score = scores[y + radius, x + radius];
            if (score > peak) { peak = score; bx = x; by = y; }
        }
        if (peak < .4) return null;
        // 相隔多个像素的相似峰常来自重复图案或规则图标阵列。
        for (var y = -radius; y <= radius; y++)
        for (var x = -radius; x <= radius; x++)
            if ((Math.Abs(x - bx) > 2 || Math.Abs(y - by) > 2) && scores[y + radius, x + radius] >= peak - .07)
                return null;

        var fine = _fine ??= new Search(reference, referenceIcons, 256);
        if (!fine.HasTexture) return null;
        fine.SetCurrent(current, currentIcons);
        double best = -1;
        int dx = 0, dy = 0;
        for (var y = Math.Max(-32, 2 * by - 2); y <= Math.Min(32, 2 * by + 2); y++)
        for (var x = Math.Max(-32, 2 * bx - 2); x <= Math.Min(32, 2 * bx + 2); x++)
        {
            var score = fine.Score(x, y);
            if (score > best) { best = score; dx = x; dy = y; }
        }
        if (Math.Abs(dx) == 32 || Math.Abs(dy) == 32) return null;
        if (!denseIcons && narrowShift is { } patch
            && (Math.Abs(dx - patch.X) > 2.5 || Math.Abs(dy - patch.Y) > 2.5)) return null;
        if (best < .68 || !fine.HasAreaSupport(dx, dy))
        {
            // 只有粗搜索存在唯一峰、细搜索也有支持时，才允许另一种图像独立复核。
            // 这个整数位移不能作为匹配结果或用于更新参考。
            if (best >= .4) candidateShift = new(dx, dy);
            return null;
        }
        static double Refine(double left, double mid, double right)
        {
            var curve = left - 2 * mid + right;
            return curve >= -1e-6 ? 0 : Math.Clamp(.5 * (left - right) / curve, -.5, .5);
        }
        return (new(dx + Refine(fine.Score(dx - 1, dy), best, fine.Score(dx + 1, dy)),
            dy + Refine(fine.Score(dx, dy - 1), best, fine.Score(dx, dy + 1))), best);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly struct Gradient(sbyte x, sbyte y)
    {
        public readonly sbyte X = x, Y = y;
    }

    internal sealed class Search
    {
        internal const int CoarseRadius = 16;
        private readonly int _side;
        private readonly Gradient[] _reference, _current;
        private readonly int[] _samples;
        private const sbyte Masked = -128;

        public Search(Mat reference, Mat referenceIcons, int side)
        {
            _side = side;
            _reference = new Gradient[side * side];
            _current = new Gradient[side * side];
            Gradients(reference, referenceIcons, _reference, side);
            var samples = new List<int>();
            var margin = side / 8;
            var step = side == 128 ? 2 : 3;
            for (var y = margin; y < side - margin; y += step)
            for (var x = margin; x < side - margin; x += step)
            {
                var i = y * side + x;
                if (_reference[i].X != Masked && (_reference[i].X != 0 || _reference[i].Y != 0)) samples.Add(i);
            }
            _samples = samples.ToArray();
        }

        public bool HasTexture => _samples.Length >= 48;

        public void SetCurrent(Mat terrain, Mat icons) => Gradients(terrain, icons, _current, _side);

        private static void Gradients(Mat terrain, Mat icons, Gradient[] result, int side)
        {
            if (terrain.Width == side && terrain.Height == side && terrain.IsContinuous() && icons.IsContinuous())
            {
                ReadGradients(terrain, icons, result, side);
                return;
            }
            using var gray = new Mat(); using var mask = new Mat();
            Cv2.Resize(terrain, gray, new(side, side), interpolation: InterpolationFlags.Area);
            // 面积缩小时只要有一个被遮挡像素就排除，不让图标颜色混入低分辨率地形。
            Cv2.Resize(icons, mask, gray.Size(), interpolation: InterpolationFlags.Area);
            ReadGradients(gray, mask, result, side);
        }

        private static void ReadGradients(Mat gray, Mat mask, Gradient[] result, int side)
        {
            var pixels = gray.AsSpan<byte>(); var excluded = mask.AsSpan<byte>();
            Array.Fill(result, new Gradient(Masked, 0));
            var inner = side * .16; var outer = side * .42;
            for (var y = 1; y < side - 1; y++)
            for (var x = 1; x < side - 1; x++)
            {
                var cx = x - side / 2; var cy = y - side / 2; var r2 = cx * cx + cy * cy;
                if (r2 < inner * inner || r2 > outer * outer) continue;
                var i = y * side + x;
                if ((excluded[i] | excluded[i - 1] | excluded[i + 1] | excluded[i - side] | excluded[i + side]) != 0) continue;
                var gx = pixels[i + 1] - pixels[i - 1]; var gy = pixels[i + side] - pixels[i - side];
                var magnitude = gx * gx + gy * gy;
                if (magnitude < 64) { result[i] = default; continue; }
                var scale = 100 / Math.Sqrt(magnitude);
                result[i] = new((sbyte)Math.Round(gx * scale), (sbyte)Math.Round(gy * scale));
            }
        }

        // 粗搜索中，同一参考像素会与连续 33 个横向位置比较。一次计算相邻八个位移，
        // 仍按原先的顺序选峰。最后一列和无 AVX2 的机器都用单个位移的算法。
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        internal void ScoreGrid(double[,] scores)
        {
            const int r = CoarseRadius;
            ReadOnlySpan<sbyte> current = MemoryMarshal.Cast<Gradient, sbyte>(_current.AsSpan());
            for (var y = -r; y <= r; y++)
            {
                var x = -r;
                if (Avx2.IsSupported)
                {
                    var maskedPair = Vector256.Create(Masked & 0xffff);
                    for (; x + 7 <= r; x += 8)
                    {
                        var offset = y * _side + x;
                        var sums = Vector256<int>.Zero;
                        var counts = Vector256.Create(_samples.Length);
                        foreach (var i in _samples)
                        {
                            // 每个梯度按 X、Y 两个有符号字节存储，扩展到 16 位后成对点乘。
                            // 采样留有 16 像素边距，横向八个像素始终在同一行。
                            var g = _reference[i];
                            var source = Vector256.Create((g.X & 0xffff) | (g.Y << 16)).AsInt16();
                            var bytes = Vector128.Create(current[(2 * (i + offset))..]);
                            var targets = Avx2.ConvertToVector256Int16(bytes);
                            // (-128, 0) 专用于遮挡。相等时掩码为 -1，同时扣除样本数和点积。
                            var mask = Avx2.CompareEqual(targets.AsInt32(), maskedPair);
                            counts += mask;
                            sums += Avx2.MultiplyAddAdjacent(source, targets) & ~mask;
                        }
                        for (var lane = 0; lane < 8; lane++)
                            scores[y + r, x + r + lane] = Normalize(sums[lane], counts[lane]);
                    }
                }
                for (; x <= r; x++) scores[y + r, x + r] = Score(x, y);
            }
        }

        private double Normalize(int sum, int common) =>
            common >= Math.Max(32, _samples.Length / 4) ? Math.Min(1, sum / (common * 10000d)) : -1;

        // 对两帧共同可见区域比较梯度方向。平坦的当前像素计零，拒绝只剩少量巧合边缘的位移。
        public double Score(int dx, int dy, Span<int> cellSums = default, Span<int> cellCounts = default)
        {
            var offset = dy * _side + dx;
            int common = 0, sum = 0;
            foreach (var i in _samples)
            {
                var target = _current[i + offset];
                if (target.X == Masked) continue;
                var source = _reference[i];
                var dot = source.X * target.X + source.Y * target.Y;
                sum += dot; common++;
                if (cellCounts.IsEmpty) continue;
                var cell = (i / _side * 6 / _side) * 6 + i % _side * 6 / _side;
                cellSums[cell] += dot; cellCounts[cell]++;
            }
            return Normalize(sum, common);
        }

        public bool HasAreaSupport(int dx, int dy)
        {
            Span<int> sums = stackalloc int[36]; Span<int> counts = stackalloc int[36];
            sums.Clear(); counts.Clear();
            Score(dx, dy, sums, counts);
            int cells = 0;
            double sx = 0, sy = 0, xx = 0, yy = 0, xy = 0;
            for (var i = 0; i < counts.Length; i++)
            {
                if (counts[i] < 8 || sums[i] < counts[i] * 7000) continue;
                var x = i % 6; var y = i / 6;
                cells++; sx += x; sy += y; xx += x * x; yy += y * y; xy += x * y;
            }
            if (cells < 4) return false;
            xx = xx / cells - Math.Pow(sx / cells, 2); yy = yy / cells - Math.Pow(sy / cells, 2);
            xy = xy / cells - sx * sy / (cells * cells);
            // 支持区域至少沿两个方向展开，拒绝只剩一条海岸线或一小簇相似笔画。
            var minorVariance = (xx + yy - Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy)) / 2;
            return minorVariance >= .3;
        }
    }
}
