using System.Buffers;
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

    // 自定义浮点底图和它的邻域仍使用原生匹配器。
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

// 每次候选比较独占两块数组，原图和遮罩在同一次拟合完成后一起归还。
// 借出的数组可能比请求大，调用方只接触实际写入的行。
internal sealed class MapMatchBuffer : IDisposable
{
    private MapMatchRow[]? _rows;
    private MapNeighbor[]? _entries;

    // 下一次匹配会覆盖旧结果。需要倒序展开遮罩行时，调用方先借足最终行数。
    public Span<MapMatchRow> Rows(int count)
    {
        if (_rows != null && _rows.Length < count)
        {
            ArrayPool<MapMatchRow>.Shared.Return(_rows, clearArray: true);
            _rows = null;
        }
        _rows ??= ArrayPool<MapMatchRow>.Shared.Rent(count);
        return _rows.AsSpan(0, count);
    }

    public MapNeighbor[] Entries(int count)
    {
        if (_entries != null && _entries.Length < count)
        {
            ArrayPool<MapNeighbor>.Shared.Return(_entries);
            _entries = null;
        }
        return _entries ??= ArrayPool<MapNeighbor>.Shared.Rent(count);
    }

    public void Dispose()
    {
        if (_rows != null) ArrayPool<MapMatchRow>.Shared.Return(_rows, clearArray: true);
        if (_entries != null) ArrayPool<MapNeighbor>.Shared.Return(_entries);
        _rows = null;
        _entries = null;
    }
}

/// <summary>只读的 128 维 SIFT 近邻索引。直接使用缓存的字节行，树中只保留行号和切分信息。</summary>
internal sealed class MapFeatureIndex
{
    private const int Dimensions = 128;
    private const int LeafSize = 12;
    private const int Trees = 2;
    // 两棵树按先序连续存储。左孩子总是当前节点的下一项，分支只需记录右孩子、
    // 切分列和字节阈值。叶子的首行取反，与非负的右孩子下标区分。
    private readonly record struct Node(int Right, int Data)
    {
        public static Node Leaf(int start, int end) => new(~start, end);
        public static Node Branch(int right, int column, int cut) => new(right, (column << 8) | cut);
        public int Column => Data >> 8;
        public int Threshold => Data & 255;
        public int Start => ~Right;
        public int End => Data;
    }

    private readonly int[] _roots;
    private readonly int[] _order;
    private readonly List<Node> _nodes;
    private readonly Mat _data;
    private readonly int _visits;
    private readonly int[] _distanceOffsets = [];
    private static bool UseDotProduct => AvxVnni.IsSupported && Avx2.IsSupported;
    internal long StorageBytes => 4L * (_roots.Length + _order.Length + _distanceOffsets.Length) + 8L * _nodes.Capacity;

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
        if (UseDotProduct)
        {
            _distanceOffsets = new int[rows];
            var source = descriptors.AsRows<byte>();
            for (var i = 0; i < rows; i++) _distanceOffsets[i] = SquaredNorm(source[i], centered: true);
        }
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
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int Split(ReadOnlySpan<byte> data, int start, int end, Random random, int depth)
    {
        var id = _nodes.Count;
        var count = end - start;
        _nodes.Add(Node.Leaf(start, end));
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
        Split(data, start, middle, random, depth + 1);
        var right = Split(data, middle, end, random, depth + 1);
        _nodes[id] = Node.Branch(right, column, cut);
        return id;
    }

    // 检索同步执行，队列里只保留数值。每个工作线程独用一份，绝不共享查询行。
    [ThreadStatic] private static PriorityQueue<int, int>? _queue;

    public MapMatchRow[] KnnMatch(Mat queries, int k, bool refine = false)
    {
        if (queries.Cols != Dimensions || queries.Type() != MatType.CV_32FC1)
            throw new ArgumentException("查询应为 128 维 SIFT 描述子。", nameof(queries));
        using var packed = new Mat();
        queries.ConvertTo(packed, MatType.CV_8UC1);
        return MatchPacked(packed, k, refine).ToArray();
    }

    internal ReadOnlySpan<MapMatchRow> MatchPacked(Mat packed, int k, bool refine, MapMatchBuffer? buffer = null)
    {
        if (packed.Cols != Dimensions || packed.Type() != MatType.CV_8UC1)
            throw new ArgumentException("查询应为 128 维字节行。", nameof(packed));
        if (k is <= 0 or > 12 || k > _data.Rows)
            throw new ArgumentOutOfRangeException(nameof(k));
        var samples = packed.AsRows<byte>();
        var data = _data.AsSpan<byte>();
        var length = packed.Rows;
        Span<MapMatchRow> result = buffer != null ? buffer.Rows(length) : new MapMatchRow[length];
        var entries = buffer?.Entries(checked(length * k)) ?? new MapNeighbor[checked(length * k)];
        var queue = _visits == 0 ? null : _queue ??= new PriorityQueue<int, int>(128);
        // 只扩大本次查询的范围。两路可以同时按不同精度读同一份索引。
        var budget = refine ? _visits + _visits / 2 : _visits;
        Span<(int Id, int Distance)> nearest = stackalloc (int, int)[k];
        for (var i = 0; i < result.Length; i++)
        {
            var query = samples[i];
            var norm = UseDotProduct ? SquaredNorm(query, centered: false) : 0;
            var count = 0;
            if (queue == null)
                Scan(query, norm, data, [], nearest, ref count);
            else
            {
                queue.Clear();
                foreach (var root in _roots) queue.Enqueue(root, 0);
                Search(query, norm, data, queue, nearest, ref count, budget);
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
    private void Search(ReadOnlySpan<byte> query, int norm, ReadOnlySpan<byte> data, PriorityQueue<int, int> queue,
        Span<(int Id, int Distance)> nearest, ref int count, int budget)
    {
        var visited = 0;
        // 建树后节点表不再变化，两路共享只读视图。
        ReadOnlySpan<Node> nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_nodes);
        // 按原访问顺序合并几个叶节点，减少反复读取查询向量和近邻表。
        Span<int> batch = stackalloc int[4 * LeafSize];
        var used = 0;
        while ((visited < budget || count < nearest.Length) && queue.TryDequeue(out var index, out var cost))
        {
            var node = nodes[index];
            while (node.Right >= 0)
            {
                var diff = query[node.Column] - node.Threshold;
                var left = index + 1;
                // 负数时取右孩子与左孩子的下标差，否则为零，避免每层两次条件分支。
                var offset = (node.Right - left) & (diff >> 31);
                queue.Enqueue(left + offset, cost + diff * diff);
                index = node.Right - offset;
                node = nodes[index];
            }
            visited++;
            var rows = _order.AsSpan(node.Start, node.End - node.Start);
            // 极端偏斜的树在深度上限处可能留下较大的叶子。
            if (rows.Length > batch.Length - used)
            {
                if (used != 0) Scan(query, norm, data, batch[..used], nearest, ref count);
                used = 0;
                Scan(query, norm, data, rows, nearest, ref count);
                continue;
            }
            rows.CopyTo(batch[used..]);
            used += rows.Length;
            // 到达访问上限时先算出真实的去重行数，只有不足 k 行才访问额外叶子。
            if (visited >= budget || used > batch.Length - LeafSize || queue.Count == 0)
            {
                Scan(query, norm, data, batch[..used], nearest, ref count);
                used = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Scan(ReadOnlySpan<byte> query, int norm, ReadOnlySpan<byte> data, ReadOnlySpan<int> rows,
        Span<(int Id, int Distance)> nearest, ref int count)
    {
        var k = nearest.Length;
        // 先把查询行移到有符号范围，四组向量在这一批候选间复用。
        // 查询固定为 128 字节，最后一组从第 96 字节开始，不会跨行。
        var bias = Vector256.Create((byte)128);
        var q0 = (Vector256.LoadUnsafe(in query[0]) ^ bias).AsSByte();
        var q1 = (Vector256.LoadUnsafe(in query[32]) ^ bias).AsSByte();
        var q2 = (Vector256.LoadUnsafe(in query[64]) ^ bias).AsSByte();
        var q3 = (Vector256.LoadUnsafe(in query[96]) ^ bias).AsSByte();
        // 只有小楼层的精确查询没有行号表，直接顺序扫描整张图。
        var length = rows.IsEmpty ? data.Length / Dimensions : rows.Length;
        for (var row = 0; row < length; row++)
        {
            var source = rows.IsEmpty ? row : rows[row];
            var target = data.Slice(source * Dimensions, Dimensions);
            int distance;
            if (UseDotProduct)
            {
                var lo = AvxVnni.MultiplyWideningAndAdd(Vector256<int>.Zero, Vector256.LoadUnsafe(in target[0]), q0);
                var hi = AvxVnni.MultiplyWideningAndAdd(Vector256<int>.Zero, Vector256.LoadUnsafe(in target[32]), q1);
                lo = AvxVnni.MultiplyWideningAndAdd(lo, Vector256.LoadUnsafe(in target[64]), q2);
                hi = AvxVnni.MultiplyWideningAndAdd(hi, Vector256.LoadUnsafe(in target[96]), q3);
                distance = norm + _distanceOffsets[source] - 2 * Vector256.Sum(lo + hi);
            }
            else distance = SquaredDistance(query, target);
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

    // VNNI 计算无符号 t 与有符号 (q-128) 的点积。每行只计算一次固定项，
    // Σ(q-t)² = Σq² + Σ(t²-256t) - 2Σt(q-128)。128 维的各项之和都在 int 范围内。
    private static int SquaredNorm(ReadOnlySpan<byte> row, bool centered)
    {
        var sum = Vector256<int>.Zero;
        var values = Vector256<int>.Zero;
        var bias = Vector256.Create((byte)128);
        for (var i = 0; i < Dimensions; i += 32)
        {
            var v = Vector256.LoadUnsafe(in row[i]);
            sum = AvxVnni.MultiplyWideningAndAdd(sum, v, (v ^ bias).AsSByte());
            values += Avx2.SumAbsoluteDifferences(v, Vector256<byte>.Zero).AsInt32();
        }
        return Vector256.Sum(sum) + (centered ? -128 : 128) * Vector256.Sum(values);
    }

    // 无 VNNI 时，字节差先扩展至 16 位，再将平方和累加到 32 位。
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
