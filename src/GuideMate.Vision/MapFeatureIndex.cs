using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OpenCvSharp;

namespace GuideMate.Vision;

// 同一批地标共用连续的近邻表。原图和去图标后的同一地标只改查询行号，不复制近邻。
internal readonly record struct MapNeighbor(int TrainIdx, float Distance);
internal readonly record struct MapMatchRow(int QueryIdx, MapNeighbor[] Data, int Offset, int Length)
{
    public ReadOnlySpan<MapNeighbor> Matches => Data.AsSpan(Offset, Length);
    public MapNeighbor this[int index] => Matches[index];

    // 邻域 FLANN 与自定义底图仍使用原生匹配器。
    public static MapMatchRow[] FromNative(DMatch[][] source)
    {
        var entries = new MapNeighbor[source.Sum(row => row.Length)];
        var rows = new MapMatchRow[source.Length];
        var offset = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            var row = source[i];
            rows[i] = new(row.Length == 0 ? i : row[0].QueryIdx, entries, offset, row.Length);
            foreach (var hit in row) entries[offset++] = new(hit.TrainIdx, hit.Distance);
        }
        return rows;
    }
}

/// <summary>只读的 128 维 SIFT 近邻索引。直接使用缓存的字节行，树中只保留行号和切分信息。</summary>
internal sealed class MapFeatureIndex
{
    private const int Dimensions = 128;
    private const int LeafSize = 12;
    private const int Trees = 2;
    private readonly record struct Node(int Left, int Right, int Column, int Threshold);
    private readonly int[] _roots;
    private readonly int[] _order;
    private readonly List<Node> _nodes;
    private readonly Mat _data;
    private readonly int _visits;

    // 描述子由调用方持有，生命周期与索引相同。固定抽样顺序让两路回放可复现。
    public MapFeatureIndex(Mat descriptors, int visits)
    {
        if (descriptors.Type() != MatType.CV_8UC1 || descriptors.Cols != Dimensions
            || descriptors.Rows is <= 0 or > int.MaxValue / Dimensions || !descriptors.IsContinuous())
            throw new ArgumentException("地标表应为连续的 128 维字节行。", nameof(descriptors));
        if (visits < 0) throw new ArgumentOutOfRangeException(nameof(visits));
        _data = descriptors;
        _visits = visits;
        var rows = descriptors.Rows;
        // 小楼层直接扫描字节行。无需为一张小图另建两棵树或展开为浮点矩阵。
        if (visits == 0)
        {
            _roots = [];
            _order = [];
            _nodes = [];
            return;
        }
        _roots = new int[Trees];
        _order = new int[checked(rows * Trees)];
        _nodes = new List<Node>(_order.Length / 3);
        var random = new Random(577);
        for (var tree = 0; tree < Trees; tree++)
        {
            var begin = tree * rows;
            for (var i = 0; i < rows; i++) _order[begin + i] = i;
            _roots[tree] = Split(descriptors.AsSpan<byte>(), begin, begin + rows, random, 0);
        }
    }

    // 在随机采样的维度中按方差择优，均值划分。重复行和偏斜分布不能造成无限递归。
    private int Split(ReadOnlySpan<byte> data, int start, int end, Random random, int depth)
    {
        var id = _nodes.Count;
        var count = end - start;
        _nodes.Add(new(start, end, -1, 0));
        if (count <= LeafSize || depth >= 40) return id;
        var column = 0;
        var cut = 0;
        var best = 0;
        var n = Math.Min(24, count);
        Span<int> samples = stackalloc int[n];
        for (var i = 0; i < n; i++) samples[i] = _order[random.Next(start, end)] * Dimensions;
        for (var d = 0; d < 32; d++)
        {
            var axis = random.Next(Dimensions);
            var sum = 0;
            var squares = 0;
            foreach (var row in samples)
            {
                var value = data[row + axis];
                sum += value;
                squares += value * value;
            }
            var variance = n * squares - sum * sum;
            if (variance <= best) continue;
            best = variance;
            column = axis;
            cut = (sum + n - 1) / n;
        }
        var middle = start;
        for (var i = start; i < end; i++)
            if (data[_order[i] * Dimensions + column] < cut)
            {
                (_order[i], _order[middle]) = (_order[middle], _order[i]);
                middle++;
            }
        if (middle == start || middle == end) middle = start + count / 2;
        var left = Split(data, start, middle, random, depth + 1);
        var right = Split(data, middle, end, random, depth + 1);
        _nodes[id] = new(left, right, column, cut);
        return id;
    }

    public MapMatchRow[] KnnMatch(Mat queries, int k, bool refine = false)
    {
        if (queries.Cols != Dimensions || queries.Type() != MatType.CV_32FC1)
            throw new ArgumentException("查询应为 128 维 SIFT 描述子。", nameof(queries));
        if (k is <= 0 or > 12 || k > _data.Rows)
            throw new ArgumentOutOfRangeException(nameof(k));
        // SIFT 返回浮点类型的整数。整批转换后，近邻排序仍使用原来的欧氏距离。
        using var packed = new Mat();
        queries.ConvertTo(packed, MatType.CV_8UC1);
        var samples = packed.AsRows<byte>();
        var data = _data.AsSpan<byte>();
        var result = new MapMatchRow[packed.Rows];
        var entries = new MapNeighbor[checked(result.Length * k)];
        var rowCount = _data.Rows;
        var queue = _visits == 0 ? null : new PriorityQueue<int, int>(64);
        // 只扩大本次查询的范围。两路可以同时按不同精度读同一份索引。
        var budget = refine ? _visits + _visits / 2 : _visits;
        Span<(int Id, int Distance)> nearest = stackalloc (int, int)[k];
        for (var i = 0; i < result.Length; i++)
        {
            var query = samples[i];
            var count = 0;
            if (queue == null)
                Scan(query, data, 0, rowCount, nearest, ref count);
            else
            {
                queue.Clear();
                foreach (var root in _roots) queue.Enqueue(root, 0);
                Search(query, data, queue, nearest, ref count, budget);
            }
            result[i] = new(i, entries, i * k, count);
            for (var j = 0; j < count; j++)
                entries[i * k + j] = new(nearest[j].Id, MathF.Sqrt(nearest[j].Distance));
        }
        return result;
    }

    // 一张图就会遍历大量树节点和描述子。只对这两个热循环从首次调用起优化，
    // 避免初次定位和传送后的前几张图在未优化代码上耗尽显示时间。
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Search(ReadOnlySpan<byte> query, ReadOnlySpan<byte> data, PriorityQueue<int, int> queue,
        Span<(int Id, int Distance)> nearest, ref int count, int budget)
    {
        var visited = 0;
        while ((visited < budget || count < nearest.Length) && queue.TryDequeue(out var index, out var cost))
        {
            var node = _nodes[index];
            while (node.Column >= 0)
            {
                var diff = query[node.Column] - node.Threshold;
                queue.Enqueue(diff < 0 ? node.Right : node.Left, cost + diff * diff);
                node = _nodes[diff < 0 ? node.Left : node.Right];
            }
            visited++;
            Scan(query, data, node.Left, node.Right, nearest, ref count);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Scan(ReadOnlySpan<byte> query, ReadOnlySpan<byte> data, int start, int end,
        Span<(int Id, int Distance)> nearest, ref int count)
    {
        var k = nearest.Length;
        for (var row = start; row < end; row++)
        {
            var source = _visits == 0 ? row : _order[row];
            var distance = SquaredDistance(query, data.Slice(source * Dimensions, Dimensions));
            if (count == k && distance >= nearest[k - 1].Distance) continue;
            var at = count;
            while (at > 0 && nearest[at - 1].Distance > distance) at--;
            // 两棵树可能返回同一行。相同描述子的不同地标仍保留，供比例测试排除。
            var duplicate = false;
            for (var t = at - 1; t >= 0 && nearest[t].Distance == distance; t--)
                if (nearest[t].Id == source) { duplicate = true; break; }
            if (duplicate) continue;
            if (count < k) count++;
            for (var j = count - 1; j > at; j--) nearest[j] = nearest[j - 1];
            nearest[at] = (source, distance);
        }
    }

    // 字节差先扩展至 16 位，再将平方和累加到 32 位。旧处理器使用同一距离公式。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SquaredDistance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (Avx2.IsSupported)
        {
            var sum = Vector256<int>.Zero;
            for (var i = 0; i < Dimensions; i += 32)
            {
                var x = Vector256.LoadUnsafe(in a[i]);
                var y = Vector256.LoadUnsafe(in b[i]);
                var delta = Avx2.Max(x, y) - Avx2.Min(x, y);
                var low = Avx2.UnpackLow(delta, Vector256<byte>.Zero).AsInt16();
                var high = Avx2.UnpackHigh(delta, Vector256<byte>.Zero).AsInt16();
                sum += Avx2.MultiplyAddAdjacent(low, low) + Avx2.MultiplyAddAdjacent(high, high);
            }
            return Vector256.Sum(sum);
        }
        var distance = 0;
        for (var i = 0; i < Dimensions; i++)
        {
            var d = a[i] - b[i];
            distance += d * d;
        }
        return distance;
    }
}
