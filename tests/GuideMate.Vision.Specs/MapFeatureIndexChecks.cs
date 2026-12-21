using GuideMate.Vision;
using OpenCvSharp;

internal static class MapFeatureIndexChecks
{
    private static void CheckPairOrder(Action<bool, string> check)
    {
        var random = new Random(63);
        var output = new (Point2f Q, Point2f T, bool Strong)[MapLocator.PairLimit];
        // 先查长表再查短表。等距、重复行号、同位置不同方向和单格溢出要保持原先的取样顺序。
        foreach (var length in new[] { 1051, 257, 256, 41 })
        {
            var neighbors = new MapMatchRow[length];
            var queries = new KeyPoint[length];
            var targets = new KeyPoint[length];
            for (var i = 0; i < length; i++)
            {
                queries[i] = new(random.Next(32) * 8, random.Next(32) * 8, 1);
                targets[i] = new(random.Next(32) * 8, random.Next(32) * 8, 1);
                neighbors[i] = new(i, [new(random.Next(length), random.Next(10) * 10), new(0, 100)], 0, i % 7 == 0 ? 1 : 2);
            }
            foreach (var distinct in new[] { false, true })
            {
                var ratio = distinct ? .84 : .70;
                var ordered = neighbors.Where(row => row.Length >= 2 && row[0].Distance < ratio * row[1].Distance)
                    .OrderBy(row => row[0].Distance).DistinctBy(row => row[0].TrainIdx);
                if (distinct)
                    ordered = ordered.DistinctBy(row => queries[row.QueryIdx].Pt)
                        .DistinctBy(row => targets[row[0].TrainIdx].Pt);
                var expected = ordered.GroupBy(row => ((int)queries[row.QueryIdx].Pt.X / 64, (int)queries[row.QueryIdx].Pt.Y / 64))
                    .SelectMany(group => group.Take(12))
                    .Select(row => (queries[row.QueryIdx].Pt, targets[row[0].TrainIdx].Pt, row[0].Distance < .70 * row[1].Distance));
                var count = MapLocator.CollectPairs(neighbors, queries, new(256, 256), new(null, targets), ratio, distinct, output);
                check(output.Take(count).SequenceEqual(expected), $"近邻分格与稳定排序后逐级去重一致，行数 {length}，像素去重 {distinct}");
            }
        }
    }

    public static void Run(Action<bool, string> check)
    {
        CheckPairOrder(check);
        using var data = new Mat(1051, 128, MatType.CV_8UC1);
        new Random(372).NextBytes(data.AsSpan<byte>());
        // 不同地标可以有相同描述子。两棵树检索到的相同行号只能算一次。
        var rows = data.AsRows<byte>();
        rows[1].CopyTo(rows[2]);
        rows[3].Clear();
        rows[4].Fill(255);
        using var sample = new Mat(data, new Rect(0, 0, 128, 20));
        using var query = new Mat();
        sample.ConvertTo(query, MatType.CV_32FC1);
        var exact = new MapFeatureIndex(data, 0).KnnMatch(query, 12);
        var valid = true;
        for (var i = 0; i < exact.Length; i++)
        {
            var distances = new int[data.Rows];
            for (var j = 0; j < distances.Length; j++)
            {
                for (var k = 0; k < 128; k++)
                {
                    var delta = rows[i][k] - rows[j][k];
                    distances[j] += delta * delta;
                }
            }
            var expected = Enumerable.Range(0, distances.Length).OrderBy(j => distances[j]).Take(12);
            valid &= exact[i].Matches.ToArray().Select(m => m.TrainIdx).SequenceEqual(expected)
                && exact[i].QueryIdx == i && exact[i].Matches.ToArray().All(m => m.Distance == MathF.Sqrt(distances[m.TrainIdx]));
        }
        check(valid, "字节近邻的行号、排序和欧氏距离与逐维计算一致");
        static bool Same(MapMatchRow[] a, MapMatchRow[] b) =>
            a.Length == b.Length && a.Zip(b).All(pair => pair.First.QueryIdx == pair.Second.QueryIdx
                && pair.First.Matches.SequenceEqual(pair.Second.Matches));
        // 让两棵树都走到最后一个叶子，包括不足一个批次的尾行。等距地标的访问顺序
        // 可能与原顺序不同，但前十二个距离和唯一行数必须和全表扫描完全相同。
        var exhaustive = new MapFeatureIndex(data, 2 * data.Rows).KnnMatch(query, 12);
        check(exact.Zip(exhaustive).All(pair =>
            pair.First.Matches.ToArray().Select(m => m.Distance)
                .SequenceEqual(pair.Second.Matches.ToArray().Select(m => m.Distance))
            && pair.Second.Matches.ToArray().Select(m => m.TrainIdx).Distinct().Count() == 12),
            "分批访问树叶不丢尾行，重复地标只按行号去重，完整搜索与逐行距离一致");
        var index = new MapFeatureIndex(data, 8);
        var reference = index.KnnMatch(query, 12);
        using (var padded = new Mat(sample.Rows, 146, MatType.CV_8UC1, Scalar.White))
        using (var view = new Mat(padded, new Rect(5, 0, 128, sample.Rows)))
        {
            sample.CopyTo(view);
            check(!view.IsContinuous() && Same(reference, index.MatchPacked(view, 12, false).ToArray()),
                "带行间距的查询只读取本行的 128 个字节");
        }
        check(reference.All(hits => hits.Length == 12 && hits[0].Distance == 0
            && hits.Matches.ToArray().Select(m => m.TrainIdx).Distinct().Count() == 12)
            && reference[1][1].Distance == 0, "近邻只按行号去重，保留相同描述子的竞争地标");
        using (var buffer = new MapMatchBuffer())
        {
            var table = buffer.Rows(64);
            var packed = index.MatchPacked(sample, 12, false, buffer);
            check(packed.Length == 20 && Same(reference, packed.ToArray())
                && ReferenceEquals(packed[0].Data, table[0].Data), "借用更大缓冲区时只输出实际行，字节表与浮点查询完全一致");
            // 每轮用小于上次的查询，不能把尾部旧行或另一路的结果带入本轮。
            using var partial = new Mat(sample, new Rect(0, 0, 128, 5));
            var small = index.MatchPacked(partial, 12, false, buffer);
            check(small.Length == 5 && Same(reference[..5], small.ToArray()), "复用近邻缓冲区不会读取上一轮的尾行");
        }
        using (var buffer = new MapMatchBuffer())
        {
            using var one = new Mat(sample, new Rect(0, 0, 128, 1));
            _ = index.MatchPacked(one, 2, false, buffer);
            check(Same(reference, index.MatchPacked(sample, 12, false, buffer).ToArray()),
                "从小查询换成更大的表时同时扩充行数和近邻容量");
        }
        var copy = new MapFeatureIndex(data, 8);
        check(Same(reference, copy.KnnMatch(query, 12)), "重复构建同一张底图索引检索顺序一致");
        var refined = index.KnnMatch(query, 12, refine: true);
        check(refined.Zip(reference).All(pair => pair.First.Length == pair.Second.Length
            && pair.First[11].Distance <= pair.Second[11].Distance)
            && Same(exact, new MapFeatureIndex(data, 0).KnnMatch(query, 12, refine: true)),
            "放大补查只增加近邻候选，小楼层的精确距离和顺序不变");
        var dual = Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() =>
            Same(i % 2 == 0 ? reference : refined, index.KnnMatch(query, 12, refine: i % 2 != 0))))).GetAwaiter().GetResult();
        check(dual.All(x => x), "原图与放大图同时读取同一索引时不改变对方的检索范围");
        var shared = Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            using var buffer = new MapMatchBuffer();
            return Same(i % 2 == 0 ? reference : refined, index.MatchPacked(sample, 12, i % 2 != 0, buffer).ToArray());
        }))).GetAwaiter().GetResult();
        check(shared.All(x => x), "并发借用的近邻表互相独立，读取同一批打包描述子可重复");
        static bool Refines(int side, int scale)
        {
            using var image = new Mat(side, side, MatType.CV_8UC3, Scalar.Black);
            using var details = new MapLocator.Query(image, null, scale);
            return details.RefineNeighbors;
        }
        check(Refines(112, 2) && Refines(142, 2) && !Refines(111, 2) && !Refines(54, 3)
            && !Refines(142, 1) && !Refines(380, -2), "仅对二倍放大且原始细节足够的选区加深近邻检索");
        using var flat = new Mat(1027, 128, MatType.CV_8UC1, Scalar.All(255));
        var equal = new MapFeatureIndex(flat, 1).KnnMatch(query, 12);
        check(equal[3].Length == 12 && equal[3].Matches.ToArray().All(m => m.Distance == MathF.Sqrt(128 * 255 * 255))
            && equal[4].Matches.ToArray().All(m => m.Distance == 0), "重复切分和最大字节差不溢出，叶节点不足时补满候选");
    }
}
