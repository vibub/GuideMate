using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

internal static class MapReuseChecks
{
    private sealed class Resource(long bytes) : IDisposable
    {
        internal long Bytes = bytes;
        internal int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    public static void Run(string directory, Action<bool, string> check)
    {
        CheckKeypointLayout(directory, check);
        CheckBudget(check);
        CheckLayerWarmup(directory, check);
        CheckConcurrentReaders(check);
        CheckPixels(check);
        CheckScales(check);
        CheckSmallProjection(check);
        CheckLayerVotes(check);
        CheckLayerRecheck(check);
        CheckRetryWidth(check);
        CheckMaskedFallback(check);
        CheckLabelMask(check);
    }

    private static void CheckKeypointLayout(string directory, Action<bool, string> check)
    {
        // 跨两个完整读取块再留一行。旧缓存不含坐标副本时，按响应值在两格之间轮选。
        var path = Path.Combine(directory, "legacy.kp.bin");
        static Point2f Position(int i) => new(i % 2 == 0 ? 10.25f : 140.25f, i / 8f + .125f);
        using (var writer = new BinaryWriter(File.Create(path)))
            for (var i = 0; i < 513; i++)
            {
                var pt = Position(i);
                writer.Write(pt.X); writer.Write(pt.Y); writer.Write(4f); writer.Write(32f);
                writer.Write(i / 512f); writer.Write(513 - i); writer.Write(-1);
            }
        Point2f[] Read() => MapLocator.ReadSearchPoints(null, path, 6, new(256, 128));
        check(Read().SequenceEqual(Enumerable.Range(507, 6).Reverse().Select(Position)),
            "分块读取保留原始关键点坐标、响应值和旧版候选抽样顺序");

        bool Rejected()
        {
            try { Read(); return false; }
            catch (InvalidDataException) { return true; }
        }
        using (var writer = new BinaryWriter(File.OpenWrite(path)))
        {
            writer.BaseStream.Position = 512 * 28;
            writer.Write(float.NaN);
        }
        check(Rejected(), "旧缓存最后一个读取块的无效坐标也会被拒绝");
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length - 1);
        check(Rejected(), "拒绝最后一个关键点记录不完整的缓存");
    }

    private static void CheckLayerWarmup(string directory, Action<bool, string> check)
    {
        const int count = 4096;
        const string points = "warmup.kp.bin", table = "warmup.png";
        using (var writer = new BinaryWriter(File.Create(Path.Combine(directory, points))))
            for (var i = 0; i < count; i++)
            {
                writer.Write((float)(i % 64)); writer.Write((float)(i / 64));
                writer.Write(3f); writer.Write(0f); writer.Write(.1f);
                writer.Write(0); writer.Write(-1);
            }
        using var bytes = new Mat(count, 128, MatType.CV_8UC1);
        new Random(46).NextBytes(bytes.AsSpan<byte>());
        MapLocator.WriteDescriptors(Path.Combine(directory, table), bytes);

        // 七层共用测试文件，载入后的索引独立。预热最多一批，其余由首个读者按需载入。
        var layers = Enumerable.Range(0, 7).Select(i =>
            new MapAsset($"Teyvat/LayeredMap_20_{i}", $"楼层 {i}", 64, 64, points, table, table)
                { Placement = new("20", i, 0, 0, 1) }).ToArray();
        using var partial = new Mat(bytes, new Rect(0, 0, 128, count / 2));
        const string small = "warmup-small.png";
        MapLocator.WriteDescriptors(Path.Combine(directory, small), partial);
        var ordinary = layers[0] with { Id = "Teyvat/LayeredMap_20_8", SearchDescriptorsPath = small };
        using var maps = new MapAtlasSet(directory, [ordinary, .. layers]);
        var cancelled = false;
        try { maps.WarmUpScenes(new CancellationToken(canceled: true)); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && maps.IdleLayerBytes == 0, "预热开始前取消不会加载新楼层");
        maps.WarmUpScenes();
        var retained = maps.IdleLayerBytes;
        using (var first = maps.AcquireLocator(layers[0].Id))
            check(retained == 6 * first.Value.StorageBytes && maps.IdleLayerBytes == retained - first.Value.StorageBytes,
                "大图预热限制为一批，借出的楼层不计入闲置预算");
        using (var cold = maps.AcquireLocator(ordinary.Id))
            check(maps.IdleLayerBytes == retained, "全局采样未达上限的楼层不占用预热名额");
        retained = maps.IdleLayerBytes;
        using (var last = maps.AcquireLocator(layers[^1].Id))
            check(maps.IdleLayerBytes == retained, "未预热的第七层在使用时载入，不挤掉闲置楼层");
        check(maps.IdleLayerBytes > retained, "预热与按需载入的楼层在归还后都可以淘汰");
    }

    private static void CheckBudget(Action<bool, string> check)
    {
        using var cache = new MapResourceCache<Resource>(10, _ => new(4), r => r.Bytes);
        Resource Load(string key, bool pin = false)
        {
            using var lease = cache.Acquire(key, pin);
            return lease.Value;
        }

        var a = Load("a");
        var b = Load("b");
        var same = Load("a");
        var c = Load("c");
        check(ReferenceEquals(a, same) && a.Disposals == 0 && b.Disposals == 1 && cache.RetainedBytes == 8,
            "按字节淘汰最久未用的楼层，重新访问的楼层保留");
        var pinned = Load("a", pin: true);
        using (var lease = cache.Acquire("c")) lease.Value.Bytes = 12;
        check(ReferenceEquals(a, pinned) && a.Disposals == 0 && c.Disposals == 1 && cache.RetainedBytes == 0,
            "局部索引增长后重新计量，超预算楼层释放且公开引用仍有效");
        cache.Dispose();
        cache.Dispose();
        var rejected = false;
        try { using var _ = cache.Acquire("after-stop"); }
        catch (ObjectDisposedException) { rejected = true; }
        check(rejected && a.Disposals == 1 && b.Disposals == 1 && c.Disposals == 1,
            "停止后不能重新借用，多次关闭不会重复释放原生资源");

        var opens = 0;
        using var retry = new MapResourceCache<Resource>(10, _ =>
            ++opens == 1 ? throw new InvalidDataException() : new(4), r => r.Bytes);
        var failed = false;
        try { using var _ = retry.Acquire("broken"); }
        catch (InvalidDataException) { failed = true; }
        using var recovered = retry.Acquire("broken");
        check(failed && opens == 2 && recovered.Value.Disposals == 0, "解码失败不会永久缓存异常，下一次可重新载入");
    }

    private static void CheckConcurrentReaders(Action<bool, string> check)
    {
        var opens = 0;
        using var cache = new MapResourceCache<Resource>(6, _ =>
        {
            Interlocked.Increment(ref opens);
            return new(6);
        }, r => r.Bytes);
        var readers = Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => cache.Acquire("same")))).GetAwaiter().GetResult();
        var active = readers[0].Value;
        check(opens == 1 && readers.All(r => ReferenceEquals(active, r.Value)), "两路同时访问同一楼层只载入一次");
        cache.Acquire("other").Dispose();
        cache.Acquire("last").Dispose();
        foreach (var reader in readers.Skip(1)) reader.Dispose();
        readers[1].Dispose();
        cache.Dispose();
        check(active.Disposals == 0, "淘汰与停止跟随都要等待在途读者，重复归还不影响其他读者");
        readers[0].Dispose();
        check(active.Disposals == 1 && cache.RetainedBytes == 0, "最后一个读者退出后立即回收已关闭缓存");
    }

    private static void CheckPixels(Action<bool, string> check)
    {
        using var image = new Mat(64, 64, MatType.CV_8UC3);
        new Random(734).NextBytes(image.AsSpan<byte>());
        using var pixels = new MapLocator.Query.CropPixels();
        var rect = new Rect(5, 7, 64, 64);
        pixels.For(rect);
        var gray = pixels.Grayscale(image);
        var icons = pixels.Icons(image);
        var color = pixels.Color(image);
        var terrain = pixels.TerrainIcons(image);
        check(!ReferenceEquals(terrain, icons) && ReferenceEquals(terrain, pixels.TerrainIcons(image)),
            "极小图的低饱和标点只用于明暗复核，多次比较不同楼层复用同一份复核遮罩");
        using var snapshot = image.Clone();
        using var expanded = new MapLocator.Query(image, new(32, 32), 3, true, pixels: pixels);
        expanded.PrepareMasked();
        expanded.PrepareBytes();
        var packed = expanded.RawBytes;
        expanded.PrepareBytes();
        using var second = new MapLocator.Query(image, new(32, 32), 2, true, pixels: pixels.For(rect));
        second.PrepareMasked();
        check(ReferenceEquals(expanded.CrossScale, second.CrossScale) && expanded.CrossScale != null
            && packed != null && ReferenceEquals(packed, expanded.RawBytes)
            && ReferenceEquals(gray, pixels.Grayscale(image)) && ReferenceEquals(icons, pixels.Icons(image))
            && ReferenceEquals(color, pixels.Color(image)) && image.AsSpan<byte>().SequenceEqual(snapshot.AsSpan<byte>()),
            "同一帧精确裁切可复用灰度、遮罩、颜色和字节描述子，不修改输入");
        using var otherAnchor = new MapLocator.Query(image, new(30, 32), 2, true, pixels: pixels.For(rect));
        check(otherAnchor.CrossScale == null && ReferenceEquals(gray, pixels.Grayscale(image)),
            "裁切不变但箭心发生变化时只复用像素，不联合不同中心的地标");
        using var shifted = new MapLocator.Query(image, new(32, 32), 2, true, pixels: pixels.For(new(6, 7, 64, 64)));
        check(shifted.CrossScale == null && gray.IsDisposed && icons.IsDisposed && color.IsDisposed && terrain.IsDisposed,
            "裁切偏移一像素也不能沿用之前的地标和中间图");
    }

    private static void CheckRetryWidth(Action<bool, string> check)
    {
        using var image = new Mat(64, 64, MatType.CV_8UC3);
        new Random(509).NextBytes(image.AsSpan<byte>());
        using var pixels = new MapLocator.Query.CropPixels();
        var rect = new Rect(0, 0, 64, 64);
        var anchor = new MapPoint(32, 32);
        using var triple = new MapLocator.Query(image, anchor, 3, true, pixels: pixels.For(rect));
        using var middle = new MapLocator.Query(image, anchor, 2, true, prepareBoth: true,
            pixels: pixels.For(rect), targetWidth: 160);
        var retry = MinimapRetry.ForNextFrame(2, true, MinimapChannel.Gray, 160, combined: false);
        check(middle.FeatureWidth == 160 && middle.CrossScale == null && middle.RawPoints.Length > 0
            && middle.RawPoints.All(k => k.Pt.X >= 0 && k.Pt.Y >= 0 && k.Pt.X < 64 && k.Pt.Y < 64)
            && retry is { TargetWidth: 160 } method && method.Supports(rect.Size) && !method.Supports(new(160, 160)),
            "中间尺度只在合适尺寸复用，取点回到原图且不冒充二倍地标");
        var joint = MinimapRetry.ForNextFrame(2, true, MinimapChannel.Gray, 0, combined: true);
        check(joint is { Scale: 3, Enhanced: true, Channel: MinimapChannel.Gray, TargetWidth: 0 } pair
            && pair.Supports(rect.Size) && !pair.Supports(new(160, 160))
            && MinimapRetry.ForNextFrame(1, false, MinimapChannel.Gray, 0, combined: false) == null,
            "联合解下一帧从三倍开始独立复核，原图命中无需改变搜索顺序");
    }

    private static void CheckLabelMask(Action<bool, string> check)
    {
        using var crop = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(130));
        Cv2.Rectangle(crop, new(19, 0, 26, 15), Scalar.White, -1);
        using var pale = MapIconMask.BrightLabels(crop);
        check(pale == null, "浅色背景与白色海岸没有深色描边时不额外去标");
        var random = new Random(62);
        for (var i = 0; i < 500; i++)
            Cv2.Circle(crop, new(random.Next(64), random.Next(64)), 1, Scalar.All(random.Next(90, 200)), -1);
        Cv2.Rectangle(crop, new(15, 0, 34, 17), Scalar.Black, -1);
        for (var i = 0; i < 4; i++)
            Cv2.Rectangle(crop, new(17 + 8 * i, 1, 5, 13), Scalar.White, -1);
        using var labels = MapIconMask.BrightLabels(crop);
        using var original = crop.Clone();
        using var pixels = new MapLocator.Query.CropPixels();
        pixels.For(new(0, 0, 64, 64));
        using var before = pixels.Grayscale(crop).Clone();
        using var color = pixels.Color(crop).Clone();
        using var query = new MapLocator.Query(crop, new(32, 32), 2, true, prepareBoth: true, pixels: pixels,
            channel: MinimapChannel.MaskedGray, labels: labels);
        query.PrepareMasked();
        bool Visible(KeyPoint key)
        {
            // 读回二倍取点时的坐标，遮罩沿用最近邻缩放。
            var x = (int)((key.Pt.X + .25) * 2 + .5) / 2;
            var y = (int)((key.Pt.Y + .25) * 2 + .5) / 2;
            return labels!.At<byte>(y, x) == 0;
        }
        check(labels != null && labels.At<byte>(6, 20) != 0
            && query.RawPoints.Length > 0 && query.MaskedPoints.Length > 0
            && query.RawPoints.All(Visible) && query.MaskedPoints.All(Visible),
            "白字补查的两组地标都不得落在被遮住的笔画或其描边上");
        check(original.AsSpan<byte>().SequenceEqual(crop.AsSpan<byte>())
            && before.AsSpan<byte>().SequenceEqual(pixels.Grayscale(crop).AsSpan<byte>())
            && color.AsSpan<byte>().SequenceEqual(pixels.Color(crop).AsSpan<byte>()),
            "去除白字亮边不会改写原图、楼层复核灰度或下一次复查的增强图");
    }

    private static void CheckMaskedFallback(Action<bool, string> check)
    {
        // 刻意仅留下零星纹理。遮罩先缩小，随后回退到去亮边提取时不能重复缩放或改变占比。
        using var image = new Mat(304, 304, MatType.CV_8UC3, Scalar.All(55));
        for (var y = 45; y < 290; y += 70)
        for (var x = 45; x < 290; x += 70) Cv2.Circle(image, new(x, y), 8, Scalar.White, -1);
        using var pixels = new MapLocator.Query.CropPixels();
        using var shared = new MapLocator.Query(image, new(152, 152), -2, prepareBoth: true,
            pixels: pixels.For(new(0, 0, image.Width, image.Height)));
        using var separate = new MapLocator.Query(image, new(152, 152), -2);
        shared.PrepareMasked();
        separate.PrepareMasked();
        check(shared.DenseIcons && separate.DenseIcons && shared.RawPoints.Length > 0
            && shared.RawPoints.SequenceEqual(separate.RawPoints) && shared.MaskedPoints.SequenceEqual(separate.MaskedPoints)
            && (shared.Masked.Empty() || shared.Masked.AsSpan<float>().SequenceEqual(separate.Masked.AsSpan<float>())),
            "低纹理缩小图回退到独立去标时保持原遮罩密度、地标和描述子");
    }

    private static void CheckLayerVotes(Action<bool, string> check)
    {
        var votes = new MapLayerVotes();
        var size = new Size(64, 64);
        votes.Reset(size, 4);
        Point2f[] sites = [new(10, 18), new(36, 20), new(28, 43), new(45, 43)];
        for (var i = 0; i < sites.Length; i++)
        {
            var p = sites[i];
            var target = new Point2f(5 * p.X + 70, 5 * p.Y + 140);
            votes.Add(0, p, target, 240);
            votes.Add(1, p, new(target.Y, target.X), 100);
            if (i < 3) votes.Add(2, p, target, 120);
            if (i < 2)
                for (var j = 0; j < 12; j++) votes.Add(3, p, target, 70);
        }
        check(votes.Best().SequenceEqual([0, 2]),
            "北向补查按独立区域排序，排除镜像与重复地标，不让两格高票压过分散的地形");
        votes.Reset(size, 4);
        check(!votes.Best().Any(), "下一次裁切不沿用上轮的空间投票");
        foreach (var p in sites)
        {
            votes.Add(0, p, new(p.X + 4, p.Y + (p.X < 20 ? 10 : 0)), 120);
            votes.Add(1, p, new(p.X + 4, p.Y), 190);
            votes.Add(2, p, new(p.X + 2, p.Y), 140);
        }
        check(votes.Best().SequenceEqual([2, 1]), "相同覆盖面按描述子距离分出优先级，最多补两张候选");
    }

    private static void CheckLayerRecheck(Action<bool, string> check)
    {
        var pose = new MapLocation(3, 0, 40, 10, 54, 54, 1);
        var upper = new MapAtlasSet.MapHit("upper", new(pose, 10, Supplemental: true));
        var lower = new MapAtlasSet.MapHit("lower", new(pose with { Tx = 200 }, 12, Supplemental: true));
        var first = new MapAtlasSet.LayerRecheck(upper.Id, [upper, lower]);
        var shifted = lower with { Match = lower.Match with { Location = pose with { Tx = 260 } } };
        var combined = upper with { Match = upper.Match with { CombinedScales = true } };
        check(first.Confirms(upper.Id, upper.Id, [lower, upper])
            && !first.Confirms(lower.Id, upper.Id, [lower, upper])
            && !first.Confirms(upper.Id, lower.Id, [lower, upper])
            && !first.Confirms(null, upper.Id, [lower, upper]),
            "二倍图须独立胜出，两种尺度的通道明暗与胜出楼层一致");
        check(!first.Confirms(upper.Id, upper.Id, [upper])
            && !first.Confirms(upper.Id, upper.Id, [shifted, upper])
            && !first.Confirms(upper.Id, upper.Id, [combined, lower]),
            "失去对手、任一层投影错位或复用另一尺度的地标均不能消除冲突");
    }

    private static void CheckSmallProjection(Action<bool, string> check)
    {
        static MapLocator.Landmark At(int x, int y) => new(new(x, y), new(6 * x, 6 * y), 6, .01, 220);
        var center = new MapPoint(28, 28);
        var a = At(18, 18); var b = At(38, 38); var c = At(36, 19);
        bool Aligned(MapLocator.Landmark other) => MapLocator.CanProjectTriangle([a, b, other], .01, 6, center, 28);
        check(Aligned(c) && !Aligned(At(28, 28)) && !Aligned(a) && !Aligned(c with { Scale = 3 })
            && !Aligned(c with { Angle = .15 }), "局部补查仅采用尺度方向相符、覆盖多个方向的三角地标");
        check(!MapLocator.CanProjectTriangle([a, b, c], .2, 6, center, 28)
            && !MapLocator.CanProjectTriangle([a, b, c], .01, 6, new(58, 58), 28)
            && !MapLocator.IndependentScales([a, b, c], [a, b, c], new(6, 0, 0, 0, 56, 56, 1)),
            "远离玩家、非北向的三角地标不能引导检索，少量重复点不足以给出联合解");
    }

    private static void CheckScales(Action<bool, string> check)
    {
        static MapLocator.Landmark Point(int n)
        {
            var x = 5 + n % 4 * 9;
            var y = 10 + n / 4 * 11;
            return new(new(x, y), new(x * 3 + 40, y * 3 + 10), 3, 0, 170);
        }
        var pose = new MapLocation(3, 0, 40, 10, 64, 64, 1);
        var first = Enumerable.Range(0, 6).Select(Point).ToList();
        var second = Enumerable.Range(6, 4).Select(Point).ToList();
        var repeats = first.Select(p => p with
        {
            Image = new(p.Image.X + .6f, p.Image.Y), Atlas = new(p.Atlas.X + 1, p.Atlas.Y)
        }).ToList();
        check(MapLocator.IndependentScales(first, second, pose)
            && !MapLocator.IndependentScales(first, repeats, pose)
            && !MapLocator.IndependentScales(first, [.. second.Take(3), .. repeats], pose)
            && !MapLocator.IndependentScales(first, second, pose with { Tx = 120 }),
            "跨倍率要求两边各有支持且投影一致，同一原像素或同一地标不能重复计数");
    }
}
