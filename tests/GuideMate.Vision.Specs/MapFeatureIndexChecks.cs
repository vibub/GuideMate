using GuideMate.Vision;
using OpenCvSharp;

internal static class MapFeatureIndexChecks
{
    public static void Run(Action<bool, string> check)
    {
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
        var index = new MapFeatureIndex(data, 8);
        var reference = index.KnnMatch(query, 12);
        check(reference.All(hits => hits.Length == 12 && hits[0].Distance == 0
            && hits.Matches.ToArray().Select(m => m.TrainIdx).Distinct().Count() == 12)
            && reference[1][1].Distance == 0, "近邻只按行号去重，保留相同描述子的竞争地标");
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
