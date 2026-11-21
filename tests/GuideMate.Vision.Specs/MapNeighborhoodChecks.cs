using System.Runtime.InteropServices;
using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;
using OpenCvSharp.Features2D;

internal static class MapNeighborhoodChecks
{
    private const int AtlasX = 1800, AtlasY = 2100;
    private sealed record Feature(float X, float Y, byte[] Descriptor);

    public static int Run()
    {
        using var terrain = new Mat(256, 256, MatType.CV_8UC1);
        var random = new Random(19236);
        var pixels = new byte[256 * 256];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)random.Next(30, 197);
        Marshal.Copy(pixels, 0, terrain.Data, pixels.Length);
        Cv2.GaussianBlur(terrain, terrain, new(3, 3), .8);

        // 使用真实像素提取的 SIFT 描述子，构造具有确定全图歧义的缩小版资源。
        using var sift = SIFT.Create(2000);
        using var descriptors = new Mat();
        sift.DetectAndCompute(terrain, null, out var points, descriptors);
        var eligible = Enumerable.Range(0, points.Length).Where(i =>
        {
            var p = points[i].Pt;
            var r = Math.Sqrt(Math.Pow(p.X - 128, 2) + Math.Pow(p.Y - 128, 2));
            return r > 30 && r < 92 && points[i].Size < 7;
        }).ToList();
        var chosen = new List<int>();
        void Select(int index)
        {
            chosen.Add(index);
            var p = points[index].Pt;
            eligible.RemoveAll(i => Math.Abs(points[i].Pt.X - p.X) < 8 && Math.Abs(points[i].Pt.Y - p.Y) < 8);
        }
        for (var i = 0; i < 9; i++)
        {
            var angle = 2 * Math.PI * i / 9;
            var x = 128 + 72 * Math.Cos(angle);
            var y = 128 + 72 * Math.Sin(angle);
            Select(eligible.MinBy(k => Math.Pow(points[k].Pt.X - x, 2) + Math.Pow(points[k].Pt.Y - y, 2)));
        }
        while (chosen.Count < 42) Select(eligible.MaxBy(k => points[k].Response));
        var landmarks = chosen.Select(i => new Feature(points[i].Pt.X, points[i].Pt.Y,
            Enumerable.Range(0, 128).Select(k => (byte)descriptors.At<float>(i, k)).ToArray())).ToArray();

        using var frame = new Mat();
        Cv2.CvtColor(terrain, frame, ColorConversionCodes.GRAY2BGR);
        foreach (var y in new[] { 10, 26, 229, 245 })
        for (var x = 9; x < 250; x += 16)
            Cv2.Circle(frame, new(x, y), 3, Scalar.White, -1);
        Cv2.FillPoly(frame, [new Point[] { new(128, 116), new(137, 139), new(128, 133), new(119, 139) }], new Scalar(255, 220, 20));

        var folder = Path.Combine(Path.GetTempPath(), "GuideMate-local-map-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var added in new[] { 33, 3, 0 })
            {
                var data = new List<Feature>();
                for (var i = 0; i < landmarks.Length; i++)
                {
                    var f = landmarks[i];
                    if (i < 9 + added) data.Add(f with { X = f.X + AtlasX, Y = f.Y + AtlasY });
                    if (i < 9) continue;
                    // 同一描述子在地图远处有多个分散副本，全图最近邻比值无法确认此地标。
                    for (var copy = 0; copy < 5; copy++)
                        data.Add(f with { X = 7000 + i * 97 + copy * 428, Y = 9000 + (i * 499 + copy * 151) % 2300 });
                }
                var distractors = new Random(87021);
                for (var i = 0; i < 36; i++)
                {
                    var descriptor = new byte[128];
                    distractors.NextBytes(descriptor);
                    data.Add(new(AtlasX + 20 + i * 5, AtlasY + 63 + i * 3, descriptor));
                }
                WriteFeatures(folder, data);
                using var locator = new MapLocator(folder);
                var fix = locator.Locate(frame, requirePlayerArrow: true);
                var name = $"9 个全图唯一地标，邻域另有 {added} 个可验证地标";
                var ok = added == 33
                    ? fix != null && Math.Abs(fix.Position.X - AtlasX - 128) < 3 && Math.Abs(fix.Position.Y - AtlasY - 128) < 3
                    : fix == null;
                if (!ok) throw new Exception($"FAILED: {name}, position={fix?.Position}");
                Console.WriteLine($"PASS map neighborhood: {name}，{(fix == null ? "拒绝定位" : "坐标正确")}");
            }
        }
        finally
        {
            File.Delete(Path.Combine(folder, BuiltInMapAssets.KeypointsFile));
            File.Delete(Path.Combine(folder, BuiltInMapAssets.DescriptorsFile));
            Directory.Delete(folder);
        }
        return 3;
    }

    private static void WriteFeatures(string folder, List<Feature> features)
    {
        using var writer = new BinaryWriter(File.Create(Path.Combine(folder, BuiltInMapAssets.KeypointsFile)));
        var bytes = new byte[features.Count * 128];
        for (var i = 0; i < features.Count; i++)
        {
            var f = features[i];
            writer.Write(f.X); writer.Write(f.Y);
            writer.Write(3f); writer.Write(0f); writer.Write(.1f); writer.Write(0); writer.Write(-1);
            f.Descriptor.CopyTo(bytes, i * 128);
        }
        using var packed = new Mat(features.Count, 128, MatType.CV_8UC1);
        Marshal.Copy(bytes, 0, packed.Data, bytes.Length);
        Cv2.ImWrite(Path.Combine(folder, BuiltInMapAssets.DescriptorsFile), packed);
    }
}
