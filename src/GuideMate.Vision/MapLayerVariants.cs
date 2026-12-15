using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GuideMate.Vision;

/// <summary>将同一楼层在不同任务阶段出现的地形投影回主图。只在安装时运行。</summary>
internal static class MapLayerVariants
{
    public static int Append(string directory, MapAssetSource source, Size size, ref KeyPoint[] points,
        Mat descriptors, CancellationToken token)
    {
        if (source.AlternateImages.Count == 0) return 0;
        var combined = new List<KeyPoint>(points);
        var occupied = points.Select(p => Cell(p.Pt)).ToHashSet();
        var accepted = 0;
        using var features = SIFT.Create(4000);
        using var matcher = new BFMatcher(NormTypes.L2);
        using var primary = descriptors.Clone();
        foreach (var file in source.AlternateImages)
        {
            token.ThrowIfCancellationRequested();
            using var gray = Cv2.ImRead(Path.Combine(directory, file), ImreadModes.Grayscale);
            if (gray.Empty() || gray.Width > 8192 || gray.Height > 8192) continue;
            using var extra = new Mat();
            features.DetectAndCompute(gray, null, out var alternate, extra);
            if (alternate.Length < 48) continue;
            var matches = matcher.KnnMatch(extra, primary, 2);
            var transform = Register(points, alternate, matches, gray.Size());
            if (transform == null) continue;
            var indices = new List<int>();
            foreach (var row in matches)
            {
                // 不重复添加已有地标。重复的近邻会干扰描述子的距离比检验。
                if (row.Length == 0 || row[0].Distance < 150) continue;
                var p = alternate[row[0].QueryIdx];
                var at = transform.ToAtlas(new(p.Pt.X, p.Pt.Y));
                if (at.X < 0 || at.Y < 0 || at.X >= size.Width || at.Y >= size.Height) continue;
                var point = new Point2f((float)at.X, (float)at.Y);
                if (!occupied.Add(Cell(point))) continue;
                combined.Add(new(point.X, point.Y, (float)(p.Size * transform.A), p.Angle, p.Response, p.Octave, p.ClassId));
                indices.Add(row[0].QueryIdx);
            }
            if (indices.Count == 0) continue;
            using var rows = new Mat(indices.Count, 128, MatType.CV_32FC1);
            var input = extra.AsRows<float>();
            var output = rows.AsRows<float>();
            for (var i = 0; i < indices.Count; i++) input[indices[i]].CopyTo(output[i]);
            using var updated = new Mat();
            Cv2.VConcat([descriptors, rows], updated);
            updated.CopyTo(descriptors);
            accepted++;
        }
        points = combined.ToArray();
        return accepted;
    }

    private static (int, int) Cell(Point2f p) => ((int)p.X / 3, (int)p.Y / 3);

    private static MapLocation? Register(KeyPoint[] primary, KeyPoint[] alternate, DMatch[][] neighbors, Size size)
    {
        // 底图均为北向，允许裁边、偏移以及不同比例。来自多个方向的同一地标只计一次。
        var pairs = neighbors.Where(r => r.Length == 2 && r[0].Distance < .7 * r[1].Distance)
            .Select(r => (Q: alternate[r[0].QueryIdx], T: primary[r[0].TrainIdx]))
            .DistinctBy(p => p.Q.Pt).DistinctBy(p => p.T.Pt).ToArray();
        if (pairs.Length < 48) return null;
        double Median(Func<(KeyPoint Q, KeyPoint T), double> value) => pairs.Select(value).Order().ElementAt(pairs.Length / 2);
        var scale = Math.Round(Median(p => p.T.Size / p.Q.Size) * 2) / 2;
        if (scale is < .5 or > 3) return null;
        var dx = Median(p => p.T.Pt.X - scale * p.Q.Pt.X);
        var dy = Median(p => p.T.Pt.Y - scale * p.Q.Pt.Y);
        var aligned = pairs.Where(p => Math.Abs(p.T.Pt.X - scale * p.Q.Pt.X - dx) < 2
            && Math.Abs(p.T.Pt.Y - scale * p.Q.Pt.Y - dy) < 2).ToArray();
        if (aligned.Length < 48 || aligned.Length < .8 * pairs.Length ||
            aligned.Select(p => ((int)(p.Q.Pt.X * 4 / size.Width), (int)(p.Q.Pt.Y * 4 / size.Height))).Distinct().Count() < 5)
            return null;
        return new(scale, 0, dx, dy, size.Width, size.Height, 1);
    }
}
