using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

/// <summary>失锁时只合并相互配准的可见地形。窗口拥有自己的裁切，原帧可立即释放。</summary>
public sealed class MapEvidenceWindow : IDisposable
{
    private sealed record Sample(Mat Image, Mat Gray, Mat Mask, long Time) : IDisposable
    {
        public void Dispose() { Image.Dispose(); Gray.Dispose(); Mask.Dispose(); }
    }

    private readonly Queue<Sample> _previous = new();
    private Rect _region;

    public MapSearchResult? Recover(Mat frame, MapSearchResult failed, MapAtlasSet maps, long timestamp, Func<bool> expired)
    {
        if (failed.Ambiguous || failed.EvidenceRegion is not { } candidate || failed.Observation != null)
        { Clear(); return null; }
        var r = candidate.Region;
        if (_region.Size != r.Size || Math.Abs(_region.X - r.X) > r.Width * .04
            || Math.Abs(_region.Y - r.Y) > r.Height * .04) Clear();
        _region = r;
        while (_previous.TryPeek(out var old) && (timestamp <= old.Time || timestamp - old.Time > 400))
            _previous.Dequeue().Dispose();
        using var slice = new Mat(frame, r);
        var gray = MapLocator.Gray(slice);
        if (_previous.Any(s => Cv2.Norm(s.Gray, gray, NormTypes.L1) == 0))
        { gray.Dispose(); return null; }
        var sample = new Sample(slice.Clone(), gray, MapIconMask.Create(slice), timestamp);
        try
        {
            using var combined = sample.Image.Clone();
            using var missing = sample.Mask.Clone();
            // 上一帧圆外的 UI、圆周文字和玩家箭头均不能填入当前地形。
            var center = new Point((int)candidate.Player.X, (int)candidate.Player.Y);
            var radius = Math.Min(r.Width, r.Height) / 2;
            Cv2.Circle(sample.Mask, center, Math.Max(3, radius / 6), Scalar.White, -1);
            var restored = 0;
            foreach (var reference in _previous.Reverse())
            {
                if (expired()) break;
                var delta = Align(reference, sample, center, radius);
                if (delta == null) { Clear(); return null; }
                var dx = delta.Value.X; var dy = delta.Value.Y;
                var target = new Rect(Math.Max(dx, 0), Math.Max(dy, 0), r.Width - Math.Abs(dx), r.Height - Math.Abs(dy));
                var origin = new Rect(target.X - dx, target.Y - dy, target.Width, target.Height);
                using var icons = new Mat(reference.Mask, origin);
                using var holes = new Mat(missing, target);
                using var valid = new Mat();
                Cv2.BitwiseNot(icons, valid);
                Cv2.BitwiseAnd(valid, holes, valid);
                using var ring = new Mat(target.Size, MatType.CV_8UC1, Scalar.Black);
                Cv2.Circle(ring, new(center.X - origin.X, center.Y - origin.Y), (int)(radius * .90), Scalar.White, -1);
                Cv2.BitwiseAnd(valid, ring, valid);
                ring.SetTo(Scalar.Black);
                Cv2.Circle(ring, new(center.X - target.X, center.Y - target.Y), (int)(radius * .90), Scalar.White, -1);
                Cv2.BitwiseAnd(valid, ring, valid);
                Cv2.Circle(valid, new(center.X - target.X, center.Y - target.Y), radius / 6, Scalar.Black, -1);
                using var from = new Mat(reference.Image, origin);
                using var into = new Mat(combined, target);
                from.CopyTo(into, valid);
                holes.SetTo(Scalar.Black, valid);
                restored += Cv2.CountNonZero(valid);
            }
            if (restored < r.Width * r.Height * .004 || expired()) return null;
            var hit = maps.Search(combined, false, false, null, expired);
            if (hit.Observation is not { } obs || expired()) return null;
            var pose = obs.Location with { PlayerPixel = candidate.Player };
            using var locator = maps.AcquireLocator(hit.MapId!);
            if (!locator.Value.SupportsCurrentTerrain(slice, pose) || expired()) return null;
            return hit with { Observation = new(r, pose), EvidenceRegion = candidate };
        }
        finally
        {
            // 当前帧与最多两张历史帧组成三帧窗口。
            if (_previous.Count == 2) _previous.Dequeue().Dispose();
            _previous.Enqueue(sample);
        }
    }

    private static Point? Align(Sample previous, Sample current, Point center, int radius)
    {
        var patch = Math.Clamp(radius / 5, 10, 28); var reach = Math.Clamp(radius / 6, 6, 24);
        var shifts = new List<Point>();
        for (var y = -2; y <= 2; y++)
        for (var x = -2; x <= 2; x++)
        {
            if (x * x + y * y is < 2 or > 5) continue;
            var roi = new Rect(center.X + x * radius / 3 - patch / 2, center.Y + y * radius / 3 - patch / 2, patch, patch);
            var search = new Rect(roi.X - reach, roi.Y - reach, patch + reach * 2, patch + reach * 2);
            if (search.X < 0 || search.Y < 0 || search.Right > current.Gray.Width || search.Bottom > current.Gray.Height) continue;
            using var masked = new Mat(previous.Mask, roi); using var template = new Mat(previous.Gray, roi);
            if (Cv2.CountNonZero(masked) > patch * patch * .08) continue;
            Cv2.MeanStdDev(template, out _, out Scalar deviation);
            if (deviation.Val0 < 9) continue;
            using var area = new Mat(current.Gray, search); using var scores = new Mat();
            Cv2.MatchTemplate(area, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var best, out _, out var at);
            if (best < .86) continue;
            var shifted = new Rect(search.X + at.X, search.Y + at.Y, patch, patch);
            using var nowMask = new Mat(current.Mask, shifted);
            if (Cv2.CountNonZero(nowMask) > patch * patch * .08) continue;
            Cv2.Circle(scores, at, 3, Scalar.All(-1), -1);
            Cv2.MinMaxLoc(scores, out double _, out double second);
            if (best - second >= .06) shifts.Add(new(at.X - reach, at.Y - reach));
        }
        foreach (var shift in shifts)
        {
            var agreeing = shifts.Where(p => Math.Abs(p.X - shift.X) <= 1 && Math.Abs(p.Y - shift.Y) <= 1).ToArray();
            if (agreeing.Length >= 4 && agreeing.Length * 2 > shifts.Count)
                return new((int)Math.Round(agreeing.Average(p => p.X)), (int)Math.Round(agreeing.Average(p => p.Y)));
        }
        return null;
    }

    public void Clear() { while (_previous.TryDequeue(out var sample)) sample.Dispose(); }
    public void Dispose() => Clear();
}
