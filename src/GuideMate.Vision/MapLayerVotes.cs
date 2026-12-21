using System.Numerics;
using OpenCvSharp;

namespace GuideMate.Vision;

/// <summary>用北向地标的一致性补选楼层。只决定再查哪张图，不直接给出位置。</summary>
internal sealed class MapLayerVotes
{
    internal const int NeighborLimit = 8;
    private const int PairLimit = 32;
    private readonly record struct Pair(Point2f Source, Point2f Target, float Distance, ulong Cell);

    private List<Pair>?[] _pairs = [];
    private Size _size;

    public void Reset(Size size, int count)
    {
        _size = size;
        if (_pairs.Length != count) _pairs = new List<Pair>?[count];
        else foreach (var list in _pairs) list?.Clear();
    }

    public void Add(int id, Point2f source, Point2f target, float distance)
    {
        var x = Math.Clamp((int)(source.X * 8 / _size.Width), 0, 7);
        var y = Math.Clamp((int)(source.Y * 8 / _size.Height), 0, 7);
        (_pairs[id] ??= []).Add(new(source, target, distance, 1UL << (y * 8 + x)));
    }

    public IEnumerable<int> Best()
    {
        var candidates = new List<(int Id, int Cells, double Quality)>();
        for (var i = 0; i < _pairs.Length; i++)
        {
            if (_pairs[i] is not { Count: >= 3 } pairs) continue;
            var (cells, quality) = Score(pairs);
            if (cells >= 3) candidates.Add((i, cells, quality));
        }
        return candidates.OrderByDescending(c => c.Cells).ThenByDescending(c => c.Quality).Take(2).Select(c => c.Id);
    }

    private static (int Cells, double Quality) Score(List<Pair> pairs)
    {
        // 每张底图只用最相似的少量近邻。相隔至少 12 个原像素的两点提出
        // 近北向的相似变换，另一区域的地标也须投到距目标 1.5 个像素以内。
        pairs.Sort((left, right) => left.Distance.CompareTo(right.Distance));
        var rows = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pairs);
        rows = rows[..Math.Min(rows.Length, PairLimit)];
        var best = (Cells: 0, Quality: 0d);
        for (var i = 1; i < rows.Length; i++)
        {
            var p = rows[i];
            foreach (var q in rows[..i])
            {
                var x = q.Source.X - p.Source.X;
                var y = q.Source.Y - p.Source.Y;
                var length = x * x + y * y;
                if (length < 12 * 12) continue;
                var u = q.Target.X - p.Target.X;
                var v = q.Target.Y - p.Target.Y;
                var a = (x * u + y * v) / length;
                var b = (x * v - y * u) / length;
                if (a is < .2f or > 15 || Math.Abs(b) > .04 * a) continue;

                // 原图和去标地标都已换回原像素。每格只取最相似的一票，避免标点周围重复计数。
                ulong used = 0;
                double quality = 0;
                foreach (var other in rows)
                {
                    if ((used & other.Cell) != 0) continue;
                    var dx = other.Source.X - p.Source.X;
                    var dy = other.Source.Y - p.Source.Y;
                    var du = p.Target.X + a * dx - b * dy - other.Target.X;
                    var dv = p.Target.Y + a * dy + b * dx - other.Target.Y;
                    if (du * du + dv * dv > 2.25 * a * a) continue;
                    used |= other.Cell;
                    quality += 1 - other.Distance / 350;
                }
                var cells = BitOperations.PopCount(used);
                if (cells > best.Cells || cells == best.Cells && quality > best.Quality)
                    best = (cells, quality);
            }
        }
        return best;
    }
}
