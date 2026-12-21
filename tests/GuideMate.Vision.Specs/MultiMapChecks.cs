using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;
using System.Security.Cryptography;
using System.Text.Json;

internal static class MultiMapChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("FAILED multi-map: " + name);
            Console.WriteLine("PASS multi-map: " + name); checks++;
        }

        MapFeatureIndexChecks.Run(Check);
        CheckLayerEdges(Check);
        var directory = Directory.CreateTempSubdirectory("GuideMate-atlas-test-");
        try
        {
            MapReuseChecks.Run(directory.FullName, Check);
            using var upper = Terrain(751);
            using var lower = Terrain(913);
            using var blank = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
            Cv2.ImWrite(Path.Combine(directory.FullName, "upper.png"), upper);
            Cv2.ImWrite(Path.Combine(directory.FullName, "lower.png"), lower);
            Cv2.ImWrite(Path.Combine(directory.FullName, "blank.png"), blank);
            var maps = MapAtlasSet.BuildAssets(directory.FullName,
                [new("Teyvat/test-upper", "测试地下上层", 0, 0, null, null, "upper.png"),
                 new("Teyvat/test-lower", "测试地下下层", 0, 0, null, null, "lower.png"),
                 new("Teyvat/test-blank", "空底图", 0, 0, null, null, "blank.png", Optional: true)], default);
            Check(maps.Count == 2 && maps.All(map => map.SearchDescriptorsPath != null),
                "生成可重载的楼层特征并跳过无地形图层");

            using var atlases = new MapAtlasSet(directory.FullName, maps);
            var region = new Rect(180, 140, 240, 240);
            using var upperHud = Hud(upper, region);
            using var lowerHud = Hud(lower, region);
            var first = atlases.Search(upperHud, false, false, null);
            var second = atlases.Search(lowerHud, false, false, first.MapId);
            Check(first.MapId == maps[0].Id && IsPosition(first, 300, 260), "独立定位到上层");
            Check(second.MapId == maps[1].Id && IsPosition(second, 300, 260),
                "相同平面位置仍可切换到底层");
            Check(maps.All(m => m.TerrainContrastPath != null && File.Exists(Path.Combine(directory.FullName, m.TerrainContrastPath))),
                "生成分层图间独立对比用的局部明暗特征");
            CheckHistory(directory.FullName, maps, upperHud, lowerHud, blank, Check);
            CheckCandidatePriority(directory.FullName, maps, upperHud, upper, lower, Check);
            CheckTerrainVariants(directory.FullName, upper, lower, region, Check);
            CheckPassageTone(directory.FullName, maps[0], maps[1], upper, region, Check);
            CheckRelativePosition(upper, lower, region, Check);
            CheckRotatingAnchor(upper, region, Check);
            CheckMotionReference(directory.FullName, upper, lower, region, Check);
            CheckGameHud(atlases, maps[0].Id, maps[1].Id, upperHud, lowerHud, Check);
            CheckCompressedHud(atlases, maps[0].Id, maps[1].Id, upper, lower, Check);
            CheckLayerCacheSelection(directory.FullName, maps[0], Check);
            var seed = first.Observation! with { Location = first.Observation!.Location with { MapId = first.MapId } };
            var freshFloor = atlases.VerifyCurrentFrame(lowerHud, seed, false, () => false);
            Check(freshFloor?.MapId == maps[1].Id, "旧楼层候选必须在新帧与其他楼层竞争");
            using var shiftedCurrent = Hud(upper, new Rect(region.X + 5, region.Y + 3, region.Width, region.Height));
            var freshPosition = atlases.VerifyCurrentFrame(shiftedCurrent, seed, false, () => false);
            Check(freshPosition?.MapId == first.MapId && IsPosition(freshPosition, 305, 263), "同层移动复核输出新帧位置");
            Check(atlases.VerifyCurrentFrame(upperHud, seed, false, () => true) == null, "取消等待中的验证不交付旧候选");

            using var unmarked = new Mat(upper, region);
            foreach (var symbol in new[] { "实心三角", "圆标", "五角星" })
            {
                using var iconHud = unmarked.Clone();
                var cyan = new Scalar(255, 220, 20);
                if (symbol == "实心三角")
                    Cv2.FillConvexPoly(iconHud, [new(120, 105), new(131, 132), new(109, 132)], cyan);
                else if (symbol == "圆标") Cv2.Circle(iconHud, new(120, 120), 13, cyan, -1);
                else
                {
                    var star = Enumerable.Range(0, 10).Select(i =>
                    {
                        var angle = i * Math.PI / 5 - Math.PI / 2;
                        var radius = i % 2 == 0 ? 15 : 7;
                        return new Point(120 + (int)Math.Round(radius * Math.Cos(angle)),
                            120 + (int)Math.Round(radius * Math.Sin(angle)));
                    }).ToArray();
                    Cv2.FillPoly(iconHud, [star], cyan);
                }
                Check(atlases.VerifyCurrentFrame(iconHud, seed, false, () => false)?.Observation == null,
                    "新帧中的" + symbol + "不能替代原位置上的玩家箭头");
            }

            using var history = new MapEvidenceWindow();
            var empty = first with { Observation = null, MapId = null,
                EvidenceRegion = new(new Rect(0, 0, upperHud.Width, upperHud.Height), new(120, 120), 1) };
            using var marked = upperHud.Clone();
            Cv2.Circle(marked, new(84, 98), 11, Scalar.White, -1);
            Check(history.Recover(upperHud, empty, atlases, 100, () => false) == null
                && history.Recover(upperHud, empty, atlases, 200, () => false) == null, "重复画面只提供一次地形证据");
            var fused = history.Recover(marked, empty, atlases, 300, () => false);
            Check(fused?.MapId == first.MapId && IsPosition(fused, 300, 260), "配准后仅恢复遮挡地形并以当前帧再次复核");
            Check(history.Recover(lowerHud, empty, atlases, 380, () => false) == null, "楼层改变时旧地形不参与确认");
            Check(history.Recover(marked, empty, atlases, 850, () => false) == null, "超过400毫秒的旧地形作废");
            using var desktop = new Mat(660, 960, MatType.CV_8UC3, Scalar.Black);
            using var hudRegion = new Mat(desktop, new Rect(20, 20, 240, 240));
            lowerHud.CopyTo(hudRegion);
            Cv2.Circle(desktop, new(140, 140), 118, Scalar.White, 2);
            var fullHud = atlases.Search(desktop, true, true, null);
            Check(fullHud.MapId == maps[1].Id && IsPosition(fullHud, 300, 260), "整窗游戏采样可检测并定位地下 HUD");
            Cv2.FillPoly(desktop, [new Point[] { new(580, 326), new(596, 364), new(580, 354), new(564, 364) }],
                new Scalar(255, 220, 20));
            var regions = MinimapDetector.FindCandidates(desktop).Take(4).ToArray();
            Check(regions[0].Region.X > 350 && regions.Skip(1).Any(candidate => candidate.Region.X < 100),
                "无地形的较大青色图标先于真实小地图成为裁切候选");
            using (var decoy = new Mat(desktop, regions[0].Region))
                Check(atlases.Search(decoy, false, false, null).Candidates.Count == 0, "首个裁切没有可投票的地图候选");
            var laterRegion = atlases.Search(desktop, true, false, null);
            Check(laterRegion.MapId == maps[1].Id && IsPosition(laterRegion, 300, 260),
                "候选裁切独立投票并定位到正确楼层");
            using var movedGuide = new Mat(660, 960, MatType.CV_8UC3, Scalar.Black);
            using var movedRegion = new Mat(movedGuide, new Rect(520, 240, 240, 240));
            lowerHud.CopyTo(movedRegion);
            Cv2.Circle(movedGuide, new(640, 360), 118, Scalar.White, 2);
            var offHud = atlases.Search(movedGuide, true, false, null);
            Check(offHud.MapId == maps[1].Id && IsPosition(offHud, 300, 260),
                "攻略优先尝试HUD位置后仍可定位移到画面中央的小地图");
            Check(atlases.Search(movedGuide, true, true, null).Observation == null,
                "游戏整窗复查不能使用移到画面中央的攻略小地图");
            using var fadedTerrain = new Mat(lower, new Rect(120, 80, 320, 320));
            using var faded = new Mat();
            fadedTerrain.ConvertTo(faded, MatType.CV_8UC3, .20, 100);
            Cv2.FillPoly(faded, [new Point[] { new(160, 148), new(169, 171), new(160, 165), new(151, 171) }],
                new Scalar(255, 220, 20));
            var recovered = atlases.Search(faded, false, false, null);
            Check(recovered.UsedContrastRetry && recovered.MapId == maps[1].Id && IsPosition(recovered, 280, 240),
                "低对比度地形增强后仍按原坐标确认地图，使用相同几何门槛");
            faded.SetTo(new Scalar(113, 113, 113));
            Cv2.FillPoly(faded, [new Point[] { new(160, 148), new(169, 171), new(160, 165), new(151, 171) }],
                new Scalar(255, 220, 20));
            var flat = atlases.Search(faded, false, false, null);
            Check(flat.UsedContrastRetry && flat.Observation == null, "只有箭头和平坦背景时增强后仍拒绝定位");
            Check(second.Candidates.Contains(maps[0].Id), "找回位置时重新复核原楼层");
            var blackFrame = atlases.Search(blank, false, false, second.MapId);
            Check(blackFrame.Observation == null && blackFrame.FailureStage == "arrow" && !blackFrame.UsedEnlargement,
                "黑帧报告找不到箭头且不产生位置");
            using var smallHud = new Mat();
            Cv2.Resize(lowerHud, smallHud, new(90, 90), interpolation: InterpolationFlags.Area);
            var small = atlases.Search(smallHud, false, false, first.MapId);
            Check(small.UsedEnlargement && small.MapId == maps[1].Id && IsPosition(small, 300, 260)
                && small.Observation!.Location.Width == smallHud.Width
                && small.Observation.Location.Height == smallHud.Height
                && small.Observation.Location.PlayerPixel is { X: > 42 and < 48, Y: > 42 and < 48 },
                "小地图一次放大后独立找到正确楼层，投影仍用原尺寸与箭心");
            using var smallTracker = new MinimapTracker();
            var smallLocator = atlases.GetLocator(small.MapId!);
            smallTracker.AcceptAbsolute(smallHud, smallLocator, small.Observation!, 0);
            using var shiftedHud = Hud(lower, new(region.X + 6, region.Y + 2, region.Width, region.Height));
            using var smallShift = new Mat();
            Cv2.Resize(shiftedHud, smallShift, new(90, 90), interpolation: InterpolationFlags.Area);
            var smallTracked = smallTracker.LocateCropped(smallShift, smallLocator, 80, allowGlobalSearch: false);
            Check(smallTracker.UsedTemporalMatch && smallTracked?.Location.Position is { } shiftedPosition
                && Math.Abs(shiftedPosition.X - 306) < 4 && Math.Abs(shiftedPosition.Y - 262) < 4,
                "放大取得的绝对参考仍能以原尺寸继续跟随小地图移动");
            using var tinyBlank = new Mat(90, 90, MatType.CV_8UC3, Scalar.Black);
            var tinyMiss = atlases.Search(tinyBlank, false, false, second.MapId);
            Check(tinyMiss.Observation == null && tinyMiss.FailureStage == "arrow",
                "小尺寸黑帧通过低清路径仍不能定位");
            var smallHint = small.Observation! with { Location = small.Observation!.Location with { MapId = small.MapId } };
            using var otherSide = new Mat();
            Cv2.Resize(upperHud, otherSide, smallHud.Size(), interpolation: InterpolationFlags.Area);
            var smallSwitch = atlases.VerifyCurrentFrame(otherSide, smallHint, false, () => false);
            Check(smallSwitch is { UsedEnlargement: true } && smallSwitch.MapId == first.MapId
                && IsPosition(smallSwitch, 300, 260), "复核放大小图时仍重新检索，不能让上次的楼层压过新落点");
            Check(atlases.VerifyCurrentFrame(tinyBlank, smallHint, false, () => false)?.Observation == null,
                "复核放大方式时，黑屏不能借用上一张图的玩家或地形");
            Check(atlases.Search(lowerHud, false, false, second.MapId, () => true).Observation == null, "超时搜索不返回部分候选的定位");

            using var tracker = new MinimapTracker();
            var firstMap = atlases.GetLocator(first.MapId!);
            tracker.AcceptAbsolute(upperHud, firstMap, first.Observation!, 0);
            Check(tracker.Locate(lowerHud, firstMap, false, false, 120, allowGlobalSearch: false) == null,
                "切层后旧图层不延用位置");
            tracker.Reset();
            Check(tracker.Locate(upperHud, firstMap, false, false, 240, allowGlobalSearch: false) == null,
                "失锁时旧图层的全图匹配交给多地图搜索");
            var lowerMap = atlases.GetLocator(second.MapId!);
            tracker.AcceptAbsolute(lowerHud, lowerMap, second.Observation!, 400);
            using var moved = Hud(lower, new(region.X + 3, region.Y + 2, region.Width, region.Height));
            var tracked = tracker.Locate(moved, lowerMap, false, false, 480);
            Check(tracked != null && tracker.UsedTemporalMatch &&
                  Math.Abs(tracked.Location.Position.X - 303) < 4 && Math.Abs(tracked.Location.Position.Y - 262) < 4,
                "新楼层确认后恢复连续位移跟踪");

            using var ambiguous = new MapAtlasSet(directory.FullName, [maps[0], maps[0] with { Id = "Teyvat/test-identical" }]);
            var conflicts = new MapSearchResult[2];
            Parallel.Invoke(
                () => conflicts[0] = ambiguous.Search(upperHud, false, false, maps[0].Id),
                () => conflicts[1] = ambiguous.Search(upperHud, false, false, maps[0].Id));
            Check(conflicts.All(uncertain => uncertain.Ambiguous && uncertain.Observation == null
                && uncertain.Candidates.Count == 2), "同步双路比对时相同纹理的楼层保持未定位");
            var deadlineChecks = 0;
            var incomplete = ambiguous.Search(upperHud, false, false, maps[0].Id,
                () => Interlocked.Increment(ref deadlineChecks) >= 7);
            Check(incomplete.Observation == null && incomplete.FailureStage == "expired",
                "并行比对中途过期不能发布已完成候选的部分结果");
            Cv2.Resize(upperHud, smallHud, new(90, 90), interpolation: InterpolationFlags.Area);
            var smallConflict = ambiguous.Search(smallHud, false, false, maps[0].Id);
            Check(smallConflict.UsedEnlargement && smallConflict.Ambiguous && smallConflict.Observation == null,
                "放大识别继续拒绝纹理相同的楼层冲突");
        }
        finally { directory.Delete(recursive: true); }
        return checks;
    }

    private static bool IsPosition(MapSearchResult? result, double x, double y)
        => result?.Observation?.Location.Position is { } position && Math.Abs(position.X - x) < 4 && Math.Abs(position.Y - y) < 4;

    private static void CheckHistory(string root, IReadOnlyList<MapAsset> maps, Mat upperHud, Mat lowerHud, Mat blank,
        Action<bool, string> check)
    {
        const string upper = "Teyvat/LayeredMap_3110101";
        const string lower = "Teyvat/LayeredMap_3110102";
        // 故意去掉目标的候选投票信息，确保找回它的证据确实来自分层索引和新帧几何。
        var old = maps[0] with { Id = upper, SearchDescriptorsPath = null, TerrainContrastPath = null };
        var other = maps[1] with { Id = lower, SearchDescriptorsPath = null, TerrainContrastPath = null };
        var pose = new MapLocation(1, 0, 180, 140, 240, 240, 1) { MapId = upper };
        using (var legacy = new MapAtlasSet(root, [old, other]))
        {
            var without = legacy.Search(lowerHud, false, false, upper);
            var restored = legacy.Search(lowerHud, false, false, upper, recentPosition: pose);
            check(without.MapId == null && restored.MapId == lower && IsPosition(restored, 300, 260),
                "没有配准表的旧缓存可按历史图组补回未得票的另一层");
            check(legacy.Search(blank, false, false, upper, recentPosition: pose).Observation == null,
                "即使同组只有一个相邻楼层，载入画面也不能沿用旧坐标");
        }
        var surface = old with { Id = "Teyvat", Width = BuiltInMapAssets.SurfaceMap.Width,
            Height = BuiltInMapAssets.SurfaceMap.Height };
        var place = new MapLayerPlacement("other", -2, -4100, -2110, 3);
        var target = other with { Placement = place };
        var far = other with { Id = "Teyvat/LayeredMap_12_-1", Placement = place with { Left = 8000 } };
        var world = place.ToWorld(new(300, 260));
        var fromSurface = pose with { MapId = "Teyvat", Tx = (16384 - world.X) * 2 - 120, Ty = (12288 - world.Y) * 2 - 120 };
        using (var missingLayout = new MapAtlasSet(root, [surface, old]))
            check(!missingLayout.HasCompetingLayer(fromSurface) && missingLayout.HasCompetingLayer(fromSurface, true),
                "地表旧缓存没有范围表时，明暗突变强制复核，普通短暂遮挡保留局部恢复");
        // 地表地标能独立定位。地下只有覆盖落点的明暗图与之相符，地标本身来自别处。
        // 即便传入同一落点的地表历史，也不能直接选择任何一层。
        var basement = other with { Placement = new("31101", -1, 16384, 12288, 2),
            TerrainContrastPath = maps[0].TerrainContrastPath };
        using var small = new Mat();
        Cv2.Resize(upperHud, small, new(104, 104), interpolation: InterpolationFlags.Area);
        var history = pose with { MapId = surface.Id };
        using (var overlap = new MapAtlasSet(root, [surface, basement]))
        {
            var seen = new List<MapCropComparison>();
            var result = overlap.Search(small, false, false, surface.Id, compared: seen.Add, recentPosition: history);
            check(result is { Ambiguous: true, Observation: null }
                && seen.Any(c => c.Layers?.Any(t => t.Id == lower && t.Inliers == 0 && t.Score >= .30) == true),
                "小图地表解与地下明暗重叠时保留冲突，投影不能代替地下地标");
        }
        using (var distinct = new MapAtlasSet(root, [surface, basement with { TerrainContrastPath = maps[1].TerrainContrastPath }]))
        {
            var result = distinct.Search(small, false, false, surface.Id, recentPosition: history);
            check(result.MapId == surface.Id && IsPosition(result, 300, 260),
                "地下图层覆盖落点但纹理不同，保留小图地表真实位置");
        }
        using (var located = new MapAtlasSet(root, [surface, target, far]))
        {
            var result = located.Search(lowerHud, false, false, surface.Id, recentPosition: fromSurface);
            check(result.MapId == lower && IsPosition(result, 300, 260) && !result.Candidates.Contains(far.Id),
                "地表位置按分层偏移及三倍比例补查，远端同纹理楼层不被历史引入");
            var remote = fromSurface with { Tx = 16000 };
            check(located.Search(lowerHud, false, false, surface.Id, recentPosition: remote).Observation == null,
                "地表历史与当前楼层范围不相交时不补猜");
        }
        using (var conflict = new MapAtlasSet(root, [old, old with { Id = lower }]))
            check(conflict.Search(upperHud, false, false, upper, recentPosition: pose) is { Ambiguous: true, Observation: null },
                "历史同层也不能打破完全相同地形的平局");
        var away = maps[1] with { Id = "Teyvat/LayeredMap_23_-2", Placement = place with { GroupId = "23", Left = 7000 } };
        using var teleported = new MapAtlasSet(root, [old, away]);
        var afterJump = teleported.Search(lowerHud, false, false, upper, recentPosition: pose);
        check(afterJump.MapId == away.Id && afterJump.Candidates.Contains(upper) && IsPosition(afterJump, 300, 260),
            "跨区传送后全局楼层可以击败历史位置");
        using var magnified = new Mat();
        Cv2.Resize(lowerHud, magnified, new(480, 480), interpolation: InterpolationFlags.Linear);
        var attempts = new List<MapCropComparison>();
        var arrival = teleported.Search(magnified, false, false, upper, compared: attempts.Add, recentPosition: pose);
        check(attempts.FirstOrDefault()?.Scale == -2 && arrival.MapId == away.Id && IsPosition(arrival, 300, 260)
            && arrival.Observation?.Region.Size == magnified.Size() && arrival.Candidates.Contains(upper),
            "传送后已锁定的大选区先按缩小尺度全图重定位，仍保留原像素的玩家坐标");
    }

    private static void CheckCandidatePriority(string root, IReadOnlyList<MapAsset> maps, Mat hud, Mat upper, Mat lower,
        Action<bool, string> check)
    {
        // 小 HUD 会补查两个独立图组。这些场景刻意不投票，便于验证首轮与补查的边界。
        using var small = new Mat(hud, new Rect(40, 40, 160, 160));
        var leader = maps[0] with { Id = "Teyvat/LayeredMap_31_-1", Placement = new("31", -1, 500, 300, 2) };
        var other = maps[1] with { Id = "Outside", SearchDescriptorsPath = null };
        MapAsset[] outside = [other, other with { Id = "Outside/-1" },
            other with { Id = "Island" }, other with { Id = "Island/-1" }];
        using (var fast = new MapAtlasSet(root, [leader, .. outside]))
        using (var full = new MapAtlasSet(root, [leader, .. outside]) { UseCandidatePriority = false })
        {
            var result = fast.Search(small, false, false, null);
            var baseline = full.Search(small, false, false, null);
            check(result.MapId == leader.Id && IsPosition(result, 300, 260) && baseline.MapId == result.MapId
                && result.Candidates.Count == 1 && baseline.Candidates.Count == 5,
                "单一强几何解不逐一检索无关场景，完整比对给出同一位置");
        }
        var duplicate = leader with { Id = "Teyvat/LayeredMap_42_-2", SearchDescriptorsPath = null,
            Placement = new("42", -2, 500, 300, 2) };
        using (var nearby = new MapAtlasSet(root, [leader, duplicate, .. outside]))
        {
            var arrival = nearby.Search(small, false, false, null);
            check(arrival.Ambiguous && arrival.Observation == null && arrival.Candidates.Contains(duplicate.Id),
                "强解仍按传送落点补查没有投票的异组楼层，重复地形保持隐藏");
        }
        // 两张图左半共用走廊，右半和亮度不同。两个几何解都必须真实存在。
        using var corridor = lower.Clone();
        var left = new Rect(0, 0, 290, upper.Height);
        using (var source = new Mat(upper, left))
        using (var destination = new Mat(corridor, left))
            source.CopyTo(destination);
        corridor.ConvertTo(corridor, MatType.CV_8UC3, 1, 50);
        Cv2.ImWrite(Path.Combine(root, "corridor.png"), corridor);
        var neighbor = MapAtlasSet.BuildAssets(root, [new("Teyvat/LayeredMap_31_-2", "共用走廊", 0, 0,
            null, null, "corridor.png") { Placement = new("31", -2, 500, 300, 2) }], default).Single()
            with { SearchDescriptorsPath = null };
        // 地表和地下覆盖同一个世界位置，只共享走廊左侧。缩小后普通地标不足以拉开差距。
        var surface = neighbor with { Id = BuiltInMapAssets.SurfaceMap.Id, Placement = null, TerrainContrastPath = null,
            Width = BuiltInMapAssets.SurfaceMap.Width, Height = BuiltInMapAssets.SurfaceMap.Height };
        var placed = leader with { Placement = new("31", -1, 16384, 12288, 2) };
        using (var overlay = Hud(upper, new Rect(136, 140, 240, 240)))
        using (var initial = new Mat(overlay, new Rect(15, 15, 210, 210)))
        using (var cut = new Mat())
        {
            Cv2.Resize(initial, cut, new(142, 142), interpolation: InterpolationFlags.Area);
            using var overlap = new MapAtlasSet(root, [surface, placed]);
            var result = overlap.Search(cut, false, false, surface.Id);
            check(result.MapId == placed.Id && IsPosition(result, 256, 260) && result.UsedContrastRetry
                && result.Candidates.Contains(surface.Id), "地表与地下同位时用增强后的全体对手复核领先层");
            foreach (var uncertain in new[] { placed with { Placement = placed.Placement! with { Left = 16400 } },
                         placed with { TerrainContrastPath = neighbor.TerrainContrastPath }, placed with { Placement = null } })
            {
                using var disputed = new MapAtlasSet(root, [surface, uncertain]);
                var rejected = disputed.Search(cut, false, false, placed.Id);
                check(rejected is { Ambiguous: true, Observation: null }, "配准偏移、明暗不符或缺少登记时不能沿用历史地下层");
            }
            using var same = new MapAtlasSet(root, [surface, placed, placed with { Id = duplicate.Id,
                Placement = placed.Placement! with { GroupId = "42" } }]);
            check(same.Search(cut, false, false, placed.Id) is { Ambiguous: true, Observation: null },
                "同位异组的第三张图有同样地标时不能消除歧义");
            using var ground = Hud(corridor, new Rect(136, 140, 240, 240));
            using var region = new Mat(ground, new Rect(15, 15, 210, 210));
            Cv2.Resize(region, cut, new(142, 142), interpolation: InterpolationFlags.Area);
            var back = overlap.Search(cut, false, false, placed.Id);
            check(back.MapId == surface.Id && IsPosition(back, 256, 260),
                "传送回共用走廊的地表时不受先前地下层影响");
        }

        using (var fast = new MapAtlasSet(root, [leader, neighbor, .. outside]))
        using (var full = new MapAtlasSet(root, [leader, neighbor, .. outside]) { UseCandidatePriority = false })
        {
            var seen = new List<MapCropComparison>();
            var result = fast.Search(small, false, false, null, compared: seen.Add);
            var baseline = full.Search(small, false, false, null);
            check(result.MapId == leader.Id && IsPosition(result, 300, 260) && baseline.MapId == result.MapId
                && seen.Any(c => c is { DeferredMaps: 4, Layers.Count: 2 } && c.Layers.All(t => t.Inliers > 0)),
                "上下层共用走廊时，当前落点、地标、明暗与分区细节一致才省去远处场景");
        }
        foreach (var uncertain in new[] { neighbor with { TerrainContrastPath = leader.TerrainContrastPath },
                     neighbor with { Placement = new("31", -2, 515, 300, 2) } })
        {
            using var competing = new MapAtlasSet(root, [leader, uncertain, .. outside]);
            var result = competing.Search(small, false, false, null);
            check(result.Candidates.Count == 6, "通道明暗相同或楼层登记位置偏移时仍比较其余场景");
        }
        // 两个图组只共享部分地标，较多的地标不能消除同一落点、同一明暗图的歧义。
        using (var shared = Hud(upper, new Rect(138, 140, 240, 240)))
        using (var compact = new Mat(shared, new Rect(66, 66, 108, 108)))
        using (var overlap = new MapAtlasSet(root, [leader, neighbor with { Id = duplicate.Id,
                   Placement = duplicate.Placement, TerrainContrastPath = leader.TerrainContrastPath }]))
        {
            var seen = new List<MapCropComparison>();
            var result = overlap.Search(compact, false, false, leader.Id, compared: seen.Add);
            check(result is { Ambiguous: true, Observation: null }
                && seen.Any(c => c.Layers is { Count: 2 } && c.Layers.All(t => t.Inliers > 0)
                    && c.Layers.Max(t => t.Inliers) - c.Layers.Min(t => t.Inliers) >= 6
                    && c.Layers.Max(t => t.Inliers) >= 1.3 * c.Layers.Min(t => t.Inliers)),
                "异组同位小图辨不清地形时，不能按地标数量或上次楼层打破平局");
        }
        using (var landing = new MapAtlasSet(root, [leader, neighbor, duplicate, .. outside]))
        {
            var result = landing.Search(small, false, false, null);
            check(result.Candidates.Contains(duplicate.Id) && result is { Observation: null, Ambiguous: true },
                "同组走廊有明显胜者时也不能漏查落点的异组同纹理层");
        }
        // 首轮的票投给另一张图，真正的目标只在第二批。旧位置可以命中同样纹理，但不能封住下一批。
        var weak = maps[1] with { Id = "Remote", SearchDescriptorsPath = leader.SearchDescriptorsPath,
            SearchPointsPath = leader.SearchPointsPath };
        var target = leader with { Id = "Outside/-1", SearchDescriptorsPath = null, Placement = null };
        outside[1] = target;
        using (var retry = new MapAtlasSet(root, [weak, .. outside]))
        {
            var result = retry.Search(small, false, false, null);
            check(result.MapId == target.Id && IsPosition(result, 300, 260) && result.Candidates.Count == 5,
                "领先图几何不符时继续检索第二批，从无票楼层找回落点");
        }
        using var history = new MapAtlasSet(root, [weak, duplicate, .. outside]);
        var conflict = history.Search(small, false, false, duplicate.Id);
        check(conflict.Ambiguous && conflict.Observation == null && conflict.Candidates.Contains(target.Id),
            "只有历史楼层给出强解也必须复查未投票的新场景，不能沿用旧层");
    }

    private static void CheckTerrainVariants(string root, Mat upper, Mat lower, Rect region, Action<bool, string> check)
    {
        const string id = "Teyvat/LayeredMap_3460401_4";
        using var stage = new Mat(upper.Height + 20, upper.Width + 50, MatType.CV_8UC3, Scalar.Black);
        using var shifted = new Mat(stage, new Rect(42, 16, upper.Width, upper.Height));
        upper.CopyTo(shifted);
        using var changed = new Mat(shifted, region);
        using var terrain = new Mat(lower, region);
        terrain.CopyTo(changed);
        Cv2.ImWrite(Path.Combine(root, "main.png"), upper);
        Cv2.ImWrite(Path.Combine(root, "stage.png"), stage);
        var source = new MapAssetSource(id, "任务阶段", 0, 0, null, null, "main.png")
            { AlternateImages = ["stage.png", "lower.png", "blank.png"] };
        var maps = MapAtlasSet.BuildAssets(root, [source], default);
        check(maps is [{ AdditionalTerrains: 1 }], "只合并能配准的同层阶段图，拒绝其他楼层和无地形图");
        using var atlas = new MapAtlasSet(root, maps);
        using var later = Hud(stage, new Rect(region.X + 42, region.Y + 16, region.Width, region.Height));
        using var original = Hud(upper, region);
        check(IsPosition(atlas.Search(later, false, false, id), 300, 260)
            && IsPosition(atlas.Search(original, false, false, id), 300, 260),
            "不同任务阶段的新地形、原地形都返回主图坐标，抵消裁边偏移");

        using var dim = new Mat();
        upper.ConvertTo(dim, MatType.CV_8UC3, .42, 6);
        using var darkHud = Hud(dim, region);
        using var tracker = new MinimapTracker();
        var locator = atlas.GetLocator(id);
        tracker.AcceptAbsolute(original, locator, atlas.Search(original, false, false, id).Observation!, 0);
        var stable = tracker.Locate(original, locator, false, false, 100, allowGlobalSearch: false);
        check(stable != null && !tracker.LayerAppearanceChanged, "稳定地形无需重新比较楼层");
        using var changedPassages = original.Clone();
        Cv2.Circle(changedPassages, new(65, 78), 9, new Scalar(65, 65, 65), -1);
        check(tracker.Locate(changedPassages, locator, false, false, 120, allowGlobalSearch: false) != null
            && !tracker.LayerAppearanceChanged, "单个标记变化不触发切层复核");
        // 两小段通道的明暗互换，大部分地形仍然吻合，整图平均亮度几乎不变。
        using var west = new Mat(changedPassages, new Rect(42, 65, 50, 56));
        using var east = new Mat(changedPassages, new Rect(148, 119, 50, 56));
        west.ConvertTo(west, MatType.CV_8UC3, .4, 0);
        east.ConvertTo(east, MatType.CV_8UC3, .4, 120);
        var partial = tracker.Locate(changedPassages, locator, false, false, 160, allowGlobalSearch: false);
        check(partial != null && tracker.UsedTemporalMatch && tracker.LayerAppearanceChanged,
            "共享地形仍可跟踪时，多处通道局部明暗互换也须复核楼层");
        var darker = tracker.Locate(darkHud, locator, false, false, 200, allowGlobalSearch: false);
        check(darker == null || tracker.LayerAppearanceChanged, "位置不动但地形整体变暗时不能只靠位移沿用楼层");
    }

    private static void CheckPassageTone(string root, MapAsset source, MapAsset unrelated, Mat upper, Rect region,
        Action<bool, string> check)
    {
        // 两个楼层使用完全相同的地标表，几何匹配得分相等，只有通道亮度可区分。
        using var bright = new Mat();
        upper.ConvertTo(bright, MatType.CV_8UC3, 1, 48);
        Cv2.ImWrite(Path.Combine(root, "bright.png"), bright);
        var extra = MapAtlasSet.BuildAssets(root, [new("test", "通道", 0, 0, null, null, "bright.png")], default).Single();
        var other = source with { Id = "Teyvat/test-bright", TerrainContrastPath = extra.TerrainContrastPath };
        using var maps = new MapAtlasSet(root, [source, other]);
        using var before = Hud(upper, region);
        using var after = Hud(bright, region);
        check(maps.Search(before, false, false, other.Id).MapId == source.Id
              && maps.Search(after, false, false, source.Id).MapId == other.Id,
              "两层轮廓重合时，同一位置的明暗特征可双向确认当前层");
        using var fading = new Mat();
        upper.ConvertTo(fading, MatType.CV_8UC3, 1, 24);
        using var middle = Hud(fading, region);
        check(maps.Search(middle, false, false, source.Id) is { Observation: null, Ambiguous: true },
            "重叠通道淡入淡出时证据不足，保持隐藏");
        // 几何候选只剩下错误层。邻层的明暗与新画面相符，但刻意换掉它的地标，
        // 确认被投影到该层的坐标既可以否决错层，也不能作为新层的定位结果。
        var dark = source with { Id = "Teyvat/LayeredMap_18_-1", Placement = new("18", -1, 300, 150, 2) };
        var brightLayer = unrelated with { Id = "Teyvat/LayeredMap_18_-2", Placement = new("18", -2, 300, 150, 2),
            TerrainContrastPath = extra.TerrainContrastPath };
        using var reduced = new MapAtlasSet(root, [dark, brightLayer]);
        var original = reduced.Search(before, false, false, dark.Id);
        var seen = new List<MapCropComparison>();
        var switched = reduced.Search(after, false, false, dark.Id, compared: seen.Add);
        check(original.MapId == dark.Id, "同组明暗不冲突时保留有地标的原层");
        if (switched is not { Observation: null, Ambiguous: true })
            Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { switched.MapId, switched.FailureStage,
                layers = seen.Select(c => c.Layers) }));
        check(switched is { Observation: null, Ambiguous: true }, "单一几何解仍检查同组通道明暗，不能直接采用相邻层的投影");
    }

    private static void CheckLayerCacheSelection(string root, MapAsset map, Action<bool, string> check)
    {
        // 复用测试地形建立带真实摘要的小清单，覆盖版本选择、回退和更新后的清理。
        string Install(string version, bool placement, DateTime modified)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "MapResources",
                $"BetterGI-{version}-{Guid.NewGuid():N}")).FullName;
            string[] ids = ["Teyvat", "MoonCanon", "TempleOfSpace", "TheChasm", "Enkanomiya", "SeaOfBygoneEras",
                "AncientSacredMountain", "Teyvat/LayeredMap_3110101"];
            var maps = ids.Select(id => map with
            {
                Id = id, SearchPointsPath = null, SearchDescriptorsPath = null,
                Placement = placement && id.Contains('/') ? new("31101", -1, 300, 420, 1) : null,
                TerrainContrastPath = placement ? map.TerrainContrastPath : null
            }).ToArray();
            var hashes = new Dictionary<string, string>();
            foreach (var file in new[] { map.KeypointsPath, map.DescriptorsPath, maps[0].TerrainContrastPath }.OfType<string>())
            {
                var path = Path.Combine(directory, file);
                File.Copy(Path.Combine(root, file), path);
                hashes.Add(file, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            }
            var manifest = Path.Combine(directory, "maps-v1.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new { Maps = maps, Hashes = hashes }));
            File.SetLastWriteTimeUtc(manifest, modified);
            return directory;
        }

        BuiltInMapAssets.CachedMap? Find() => BuiltInMapAssets.FindCachedAsync(root, default).GetAwaiter().GetResult();
        var now = DateTime.UtcNow;
        var rich = Install("1.0.28", true, now.AddDays(-2));
        var old = Install("1.0.28", false, now);
        check(Find() is { HasLayerLayout: true } selected && selected.Directory == rich,
            "同版本还原旧清单后仍优先使用已验证的分层索引");
        File.WriteAllText(Path.Combine(rich, map.TerrainContrastPath!), "invalid");
        check(Find() is { HasLayerLayout: false, HasMultipleMaps: true } fallback && fallback.Directory == old,
            "分层明暗特征损坏时回退同版本旧多地图");
        var newer = Install("1.0.29", false, now.AddDays(-3));
        check(Find()?.Directory == newer, "资源版本优先于目录时间");

        var resources = Path.Combine(root, "MapResources");
        var baseline = Directory.CreateDirectory(BuiltInMapAssets.CacheDirectory(root)).FullName;
        foreach (var name in new[] { BuiltInMapAssets.KeypointsFile, BuiltInMapAssets.DescriptorsFile })
            File.WriteAllText(Path.Combine(baseline, name), "old");
        var custom = Install("1.0.27", false, now);
        var customFile = Path.Combine(custom, "我的底图.png");
        File.WriteAllText(customFile, "keep");
        var staging = Directory.CreateDirectory(Path.Combine(resources, ".download-" + Guid.NewGuid().ToString("N")));
        var unrelated = Directory.CreateDirectory(Path.Combine(resources, "BetterGI-1.0.26-backup"));
        var future = Install("1.0.30", true, now);
        File.WriteAllText(Path.Combine(future, map.TerrainContrastPath!), "invalid");
        void Prune() => BuiltInMapAssets.PruneOldCachesAsync(root, default).GetAwaiter().GetResult();
        using (var tracking = Find()!.HoldForTracking())
        {
            var latest = Install("1.0.29", true, now.AddDays(-5));
            check(Find()?.Directory == latest && Directory.Exists(old) && Directory.Exists(baseline),
                "只读选择不清理缓存，同版本优先带楼层信息的完整地图");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { BuiltInMapAssets.PruneOldCachesAsync(root, canceled.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            check(Directory.Exists(baseline) && Directory.Exists(old), "取消时保留所有旧版本");
            Prune();
            check(!Directory.Exists(baseline) && !Directory.Exists(rich) && !Directory.Exists(old),
                "清理历史基础包、旧版和同版本重复目录");
            check(Directory.Exists(newer) && File.Exists(Path.Combine(newer, map.KeypointsPath)) && Find()?.Directory == latest,
                "正在跟随的旧版楼层文件保留，新会话选择已验证的新版");
        }
        Prune();
        check(!Directory.Exists(newer) && Find() is { HasLayerLayout: true, Version.Build: 29 },
            "占用释放后清理同版旧索引，最新版可离线读取");
        check(File.ReadAllText(customFile) == "keep" && File.Exists(Path.Combine(custom, "maps-v1.json"))
            && Directory.Exists(staging.FullName) && Directory.Exists(unrelated.FullName) && Directory.Exists(future),
            "跳过混入自定义文件的目录、下载暂存、非标准目录和更高版本");
    }

    private static void CheckRelativePosition(Mat upper, Mat lower, Rect region, Action<bool, string> check)
    {
        using var guide = Hud(upper, region);
        using var shifted = Hud(upper, new(region.X + 18, region.Y - 12, 240, 240));
        using var game = new Mat();
        Cv2.Resize(shifted, game, new(152, 152), interpolation: InterpolationFlags.Area);
        using var noArrow = new Mat(upper, region);
        using var unrelated = Hud(lower, region);
        using var flat = new Mat(upper.Size(), MatType.CV_8UC3, Scalar.All(110));
        using var featureless = Hud(flat, region);
        using var lowerFloor = new Mat();
        upper.ConvertTo(lowerFloor, MatType.CV_8UC3, 1, 42);
        using var sameWalls = Hud(lowerFloor, region);
        static MinimapOverlap? Read(Mat image) => MinimapOverlap.Read(image, new(0, 0, image.Width, image.Height));
        var a = Read(guide);
        var b = Read(game);
        var projected = a != null && b != null && a.ProjectTo(b) is { } p ? b.View.ToMinimap(p) : (MapPoint?)null;
        check(projected is { } at && Math.Abs(at.X - 102 * 152d / 240) < 2 && Math.Abs(at.Y - 132 * 152d / 240) < 2,
            "未收录地形可用两路重叠区域直接投影，保留游戏选区尺度和偏移");
        check(Read(unrelated) is { } away && a!.ProjectTo(away) == null, "相同位置的箭头不能把两片不同地形连起来");
        check(Read(sameWalls) is { } dark && a!.ProjectTo(dark) == null, "共用轮廓但通道亮度不同的两层不直接投影");
        check(Read(noArrow) == null && Read(featureless) == null, "无箭头或只有箭头都不能生成相对位置");
    }

    private static void CheckGameHud(MapAtlasSet atlases, string upper, string lower, Mat upperHud, Mat lowerHud,
        Action<bool, string> check)
    {
        // 同一屏幕位置连续出现两层。附近的青色装饰也有圆周，不能作为新箭心。
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, Scalar.All(60));
        var region = new Rect(42, 16, 152, 152);
        using var inset = new Mat(frame, region);
        void Paint(Mat hud)
        {
            Cv2.Resize(hud, inset, inset.Size(), interpolation: InterpolationFlags.Area);
            Cv2.Circle(inset, new(76, 76), 74, Scalar.White, 2);
        }
        Paint(upperHud);
        using (var waterway = frame.Clone())
        {
            // 保留底图和圆弧，单独用水道代替箭头。地形匹配本身无法发现这个错位。
            Cv2.Circle(waterway, new(118, 92), 20, Scalar.All(60), -1);
            Point[] shape = [new(118, 81), new(126, 101), new(118, 96), new(110, 101)];
            Cv2.FillPoly(waterway, [shape], new Scalar(145, 135, 49));
            check(atlases.Search(waterway, true, true, null).Observation == null, "环形建筑中心的暗青水道不能充当玩家位置");
            Cv2.FillPoly(waterway, [shape], new Scalar(255, 220, 20));
            check(IsPosition(atlases.Search(waterway, true, true, null), 300, 260), "同一圆周内的亮青箭身可以定位");
        }
        Cv2.Circle(frame, new(246, 156), 48, Scalar.White, 2);
        Cv2.FillConvexPoly(frame, [new(246, 146), new(255, 164), new(237, 164)], new Scalar(255, 220, 20));
        var start = atlases.Search(frame, true, true, null);
        check(start.MapId == upper && IsPosition(start, 300, 260), "小尺寸游戏窗从实测圆和地形定位，忽略带圆环的实心青色标记");
        var seed = start.Observation! with { Location = start.Observation!.Location with { MapId = upper } };
        Paint(lowerHud);
        var arrival = atlases.VerifyCurrentFrame(frame, seed, true, () => false);
        check(arrival?.MapId == lower && IsPosition(arrival, 300, 260), "小地图复核旧位置时仍能确认同坐标的其他楼层");

        // 等亮度的蓝绿色地形。灰度图中只有箭头和圆周，色差保留底图边界。
        using (var isoluminant = lowerHud.Clone())
        using (var gray = new Mat())
        {
            Cv2.CvtColor(lowerHud, gray, ColorConversionCodes.BGR2GRAY);
            var values = gray.AsRows<byte>();
            var pixels = isoluminant.AsRows<Vec3b>();
            var height = gray.Height;
            for (var y = 0; y < height; y++)
            {
                var row = pixels[y];
                for (var x = 0; x < row.Length; x++)
                {
                    var range = Math.Min((int)values[y][x], 180);
                    var bright = (byte)(130 + Math.Round(.299 * range));
                    row[x] = new(bright, bright, (byte)(bright - range));
                }
            }
            Paint(isoluminant);
            Point[] marker = [new(76, 68), new(82, 83), new(76, 79), new(70, 83)];
            Cv2.FillPoly(inset, [marker], new Scalar(255, 220, 20));
            var trials = new List<MapCropComparison>();
            var first = atlases.Search(frame, true, true, upper, compared: trials.Add);
            check(first.MapId == lower && IsPosition(first, 300, 260) && trials.Count(t => t.UsedChroma) == 1,
                "浅雾抹平明暗时只补查一次色差，仍需地形确认楼层与位置");
            var last = first.Observation! with { Location = first.Observation!.Location with { MapId = lower } };
            Paint(upperHud);
            var changed = atlases.VerifyCurrentFrame(frame, last, true, () => false);
            check(changed?.MapId == upper && IsPosition(changed, 300, 260),
                "色差定位后传送到相同坐标的另一楼层，复核只采用新画面");
            Paint(lowerHud);
        }

        // 用低亮青色填平尾凹口，模拟蓝描边在缩小后和玩家重叠。只有内芯仍带凹口时可以定位。
        using (var compressed = inset.Clone())
        {
            var edge = new Scalar(205, 167, 40);
            var body = new Scalar(250, 221, 34);
            Point[] triangle = [new(76, 66), new(84, 84), new(68, 84)];
            Cv2.FillConvexPoly(compressed, triangle, edge);
            Cv2.FillPoly(compressed, [new Point[] { new(76, 66), new(84, 84), new(76, 79), new(68, 84) }], body);
            var result = atlases.Search(compressed, false, false, upper);
            check(result.MapId == lower && IsPosition(result, 300, 260), "亮色内芯与窄色带的箭尾缺口相符时保留当前地形");
            Cv2.FillConvexPoly(compressed, triangle, body);
            check(atlases.Search(compressed, false, false, lower).Observation == null, "两条色带都没有凹口的同色三角形仍拒绝");
        }
        using var tracker = new MinimapTracker();
        var locator = atlases.GetLocator(lower);
        tracker.AcceptAbsolute(frame, locator, arrival!.Observation!, 0);
        // 保留全部真实小地图纹理和玩家箭头，只有大地图控件发生变化。
        void ZoomButton(int y) =>
            Cv2.Polylines(frame, [new Point[] { new(68, y), new(71, y - 3), new(74, y), new(71, y + 3) }],
                true, Scalar.All(145));
        ZoomButton(235);
        ZoomButton(307);
        Cv2.Line(frame, new(69, 240), new(69, 302), Scalar.All(98));
        ZoomButton(271);
        check(atlases.Search(frame, true, true, upper).MapId == lower, "只有单轨时保留真实游戏小地图的定位");
        Cv2.Line(frame, new(73, 240), new(73, 302), Scalar.All(88));
        ZoomButton(271);
        check(atlases.Search(frame, true, true, upper) is { FailureStage: "full_map", CropCount: 0 }
            && atlases.VerifyCurrentFrame(frame, seed, true, () => false) == null
            && MinimapOverlap.Read(frame, region, fullFrame: true) == null,
            "打开大地图时全局搜索、候选复核和双路相对配准均停止");
        check(tracker.Locate(frame, locator, true, true, 100, fixedPlayerCenter: true) == null
            && tracker.MatchState == "full_map" && !tracker.HasFreshReference(100),
            "整窗已锁定且地形不动时，打开大地图也清除旧位置");
    }

    private static void CheckLayerEdges(Action<bool, string> check)
    {
        static MapTerrainContrast.Evidence Texture(int cells, float contrast, float tone) =>
            new(.84, Enumerable.Range(0, 80).Select(i =>
            {
                var detail = i % 2 == 0 ? 18 : -18;
                return new MapTerrainContrast.Sample(detail, contrast * detail, i % cells, 110, tone);
            }).ToArray(), 4, .84);
        var clipped = new MapTerrainContrast.Evidence(.83, new MapTerrainContrast.Sample[80], 5, .72);
        var clear = Texture(5, 1, 112);
        check(MapTerrainContrast.MatchesUncoveredEdges(clear, clipped)
            && !MapTerrainContrast.MatchesUncoveredEdges(clipped, clear),
            "边界外的真实多区域地形能区分裁边不同的楼层");
        check(!MapTerrainContrast.MatchesUncoveredEdges(Texture(1, 1, 112), clipped)
            && !MapTerrainContrast.MatchesUncoveredEdges(Texture(5, -1, 112), clipped)
            && !MapTerrainContrast.MatchesUncoveredEdges(Texture(5, 1, 155), clipped)
            && !MapTerrainContrast.MatchesUncoveredEdges(clear, clear with { CoverageScore = .72 }),
            "单个图标、反向纹理、通道亮度冲突和两层共有的区域不能解除楼层冲突");
    }

    private static void CheckCompressedHud(MapAtlasSet atlases, string upper, string lower, Mat a, Mat b,
        Action<bool, string> check)
    {
        // 直径 56 的小窗，圆心故意偏离常见的游戏布局。同一落点使用两套独立地形。
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, Scalar.All(60));
        using var inset = new Mat(frame, new Rect(81, 43, 64, 64));
        Point[] arrow = [new(31, 29), new(34, 34), new(31, 33), new(29, 34)];
        void Paint(Mat terrain, bool ring = true, bool player = true, bool flat = false, int radius = 28)
        {
            using var crop = new Mat(terrain, new Rect(204, 164, 192, 192));
            using var gray = new Mat();
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.Resize(gray, gray, inset.Size(), interpolation: InterpolationFlags.Area);
            Cv2.CvtColor(gray, inset, ColorConversionCodes.GRAY2BGR);
            if (ring) Cv2.Circle(inset, new(32, 32), radius, Scalar.White, 1);
            if (!player) return;
            Cv2.FillPoly(inset, [arrow], new Scalar(250, 220, 25));
            if (!flat) Cv2.Line(inset, new(31, 29), new(31, 33), new Scalar(205, 194, 48));
        }

        Paint(a);
        var comparisons = new List<MapCropComparison>();
        var start = atlases.Search(frame, true, true, null, compared: comparisons.Add);
        check(start.MapId == upper && IsPosition(start, 300, 260) && start.Observation!.Region.Width is >= 60 and <= 64
            && comparisons.Any(t => t.Scale == 3), "小窗六像素箭身通过圆周和地形核对，三倍取点仍输出原图坐标");
        var seed = start.Observation! with { Location = start.Observation!.Location with { MapId = upper } };
        Paint(b);
        var arrived = atlases.VerifyCurrentFrame(frame, seed, true, () => false);
        check(arrived?.MapId == lower && IsPosition(arrived, 300, 260), "极小地图跨层复核不会沿用相同坐标的旧楼层");
        Paint(b, flat: true);
        check(atlases.Search(frame, true, true, upper).Observation == null
            && atlases.VerifyCurrentFrame(frame, seed, true, () => false)?.Observation == null,
            "极小地图中的纯色图标不能借地形和历史箭心定位");
        Paint(b, player: false);
        check(atlases.Search(frame, true, true, upper).Observation == null
            && atlases.VerifyCurrentFrame(frame, seed, true, () => false)?.Observation == null,
            "极小地图缺少箭头时不补点");
        Paint(b, ring: false);
        check(atlases.Search(frame, true, true, upper).Observation == null, "缺少圆周的微小亮青图形不触发地形搜索");
        Paint(a, radius: 23);
        var narrow = atlases.Search(frame, true, true, null);
        check(narrow.MapId == upper && IsPosition(narrow, 300, 260)
            && narrow.Observation!.Region.Width is >= 54 and < 64, "直径 46 像素的圆框按实测比例裁切并定位");
        var narrowHint = narrow.Observation! with { Location = narrow.Observation!.Location with { MapId = upper } };
        Paint(b, radius: 23);
        var newFloor = atlases.VerifyCurrentFrame(frame, narrowHint, true, () => false);
        check(newFloor?.MapId == lower && IsPosition(newFloor, 300, 260),
            "小于 64 像素的旧选区可以复核同坐标的异层传送");
        // 实心图标也可能贴在可定位的地形和圆框上。它不能提供位置或复用一次成功的箭心。
        foreach (var half in new[] { 4, 5, 6 })
        {
            Paint(a, player: false);
            Cv2.FillConvexPoly(inset, [new Point(32, 32 - half), new(32 + half, 32 + half), new(32 - half, 32 + half)],
                new Scalar(250, 220, 25));
            check(MinimapDetector.IsMapSymbol(inset, new(32, 32))
                && atlases.Search(frame, true, true, upper).Observation == null
                && atlases.VerifyCurrentFrame(frame, seed, true, () => false)?.Observation == null,
                $"排除 {2 * half + 1} 像素实心三角，不借助旧箭心定位");
        }
        frame.SetTo(Scalar.Black);
        check(atlases.VerifyCurrentFrame(frame, seed, true, () => false)?.Observation == null,
            "极小地图传送黑屏不复用旧位置");
    }

    private static void CheckRotatingAnchor(Mat atlas, Rect region, Action<bool, string> check)
    {
        // 同一处地形只旋转箭头。外接框中心会随箭尖摆动，测试输出的实际定位锚点。
        using var terrain = new Mat(atlas, region);
        using var gray = new Mat();
        using var image = new Mat();
        Cv2.CvtColor(terrain, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, gray, new(360, 360));
        Cv2.CvtColor(gray, image, ColorConversionCodes.GRAY2BGR);
        using (var inner = new Mat())
        {
            Cv2.Resize(image, inner, new(258, 258), interpolation: InterpolationFlags.Area);
            Cv2.FillPoly(inner, [new Point[] { new(135, 105), new(152, 148), new(135, 138), new(118, 148) }],
                new Scalar(255, 220, 20));
            check(MinimapOverlap.Read(inner, new(0, 0, 258, 258))?.View.PlayerPixel is { } adjusted
                && Math.Abs(adjusted.X - 135) < 1, "箭翼占满上限像素时仍从建筑内圈圆心校正到箭心");
        }
        var worst = 0d;
        var smallWorst = 0d;
        for (var degrees = 0; degrees < 360; degrees += 15)
        {
            var a = degrees * Math.PI / 180;
            Point At(int x, int y) => new(180 + (int)Math.Round(x * Math.Cos(a) - y * Math.Sin(a)),
                180 + (int)Math.Round(x * Math.Sin(a) + y * Math.Cos(a)));
            using var hud = image.Clone();
            Cv2.FillPoly(hud, [new[] { At(0, -24), At(18, 21), At(0, 11), At(-18, 21) }], new Scalar(255, 220, 20));
            var view = MinimapOverlap.Read(hud, new(0, 0, hud.Width, hud.Height));
            if (view?.View.PlayerPixel is not { } p) throw new Exception($"放大箭心丢失，角度 {degrees}");
            worst = Math.Max(worst, Math.Sqrt(Math.Pow(p.X - 180, 2) + Math.Pow(p.Y - 180, 2)));
            foreach (var side in new[] { 152, 228 })
            {
                using var compact = new Mat();
                Cv2.Resize(hud, compact, new(side, side), interpolation: InterpolationFlags.Area);
                var small = MinimapOverlap.Read(compact, new(0, 0, side, side));
                if (small?.View.PlayerPixel is not { } center) throw new Exception($"小尺寸箭心丢失，宽 {side}，角度 {degrees}");
                var expected = 180.5 * side / hud.Width - .5;
                smallWorst = Math.Max(smallWorst, Math.Sqrt(Math.Pow(center.X - expected, 2) + Math.Pow(center.Y - expected, 2)));
            }
        }
        check(worst < 2, $"放大 HUD 原地转向 24 个角度，最大箭心偏差 {worst:0.00} 像素");
        check(smallWorst < 2, $"两档小尺寸 HUD 各旋转 24 个角度，最大箭心偏差 {smallWorst:0.00} 像素");
        check(MinimapOverlap.Read(image, new(0, 0, 360, 360)) == null, "放大地形移除箭头后没有相对定位锚点");
        var rejected = 0;
        for (var degrees = 0; degrees < 360; degrees += 15)
        {
            var angle = degrees * Math.PI / 180;
            Point At(int x, int y) => new(180 + (int)Math.Round(x * Math.Cos(angle) - y * Math.Sin(angle)),
                180 + (int)Math.Round(x * Math.Sin(angle) + y * Math.Cos(angle)));
            using var hud = image.Clone();
            Cv2.FillConvexPoly(hud, [At(0, -24), At(18, 19), At(-18, 19)], new Scalar(255, 220, 20));
            using var small = new Mat();
            Cv2.Resize(hud, small, new(152, 152), interpolation: InterpolationFlags.Area);
            if (MinimapOverlap.Read(small, new(0, 0, 152, 152)) == null) rejected++;
        }
        check(rejected == 24, $"缩小的实心三角不能替代玩家箭头，拒绝 {rejected}/24 个角度");
    }

    private static void CheckMotionReference(string directory, Mat upper, Mat lower, Rect area, Action<bool, string> check)
    {
        // 两段相同的地形都在邻域内，单个描述子的最近邻不足以区分它们。
        // 已锁定后用本帧位移找到搜索范围，必须有新的分散地标才能更新绝对参考。
        using var tile = new Mat(upper, area);
        using var repeated = new Mat(area.Height, 2 * area.Width, tile.Type());
        using (var first = new Mat(repeated, new Rect(0, 0, area.Width, area.Height))) tile.CopyTo(first);
        using (var second = new Mat(repeated, new Rect(area.Width, 0, area.Width, area.Height))) tile.CopyTo(second);
        Cv2.ImWrite(Path.Combine(directory, "repeat.png"), repeated);
        var map = MapAtlasSet.BuildAssets(directory,
            [new("twins", "重复地形", 0, 0, null, null, "repeat.png")], default).Single();
        using var locator = new MapLocator(directory, map);
        using var tracker = new MinimapTracker();
        var cut = new Rect(44, 44, 152, 152);
        using var start = Hud(upper, area);
        using var next = Hud(upper, new Rect(area.X + 5, area.Y + 3, area.Width, area.Height));
        using var unrelated = Hud(lower, area);
        using var a = new Mat(start, cut);
        using var b = new Mat(next, cut);
        using var c = new Mat(unrelated, cut);
        var seed = new MinimapObservation(new(0, 0, cut.Width, cut.Height), new(1, 0, cut.X, cut.Y, cut.Width, cut.Height, 1)
            { PlayerPixel = new(76, 76), MapId = map.Id });
        tracker.AcceptAbsolute(a, locator, seed, 100);
        var found = tracker.LocateCropped(b, locator, 1650, allowGlobalSearch: false);
        check(found != null && tracker.Diagnostics.VerifiedMotion && tracker.Diagnostics.GlobalMatchMs == 0
            && Math.Abs(found.Location.Position.X - 125) < 2 && Math.Abs(found.Location.Position.Y - 123) < 2,
            "重复地标仍由当帧位移引导局部复核，按移动后的位置更新绝对参考");
        var fresh = tracker.LocateCropped(b, locator, 2700, allowGlobalSearch: false);
        check(fresh != null && tracker.Diagnostics.ReferenceAgeMs == 1050,
            "复核成功的新参考在最初的绝对定位过期后仍可独立跟踪");
        check(tracker.LocateCropped(c, locator, 3200, allowGlobalSearch: false) == null && !tracker.Diagnostics.VerifiedMotion,
            "相同箭心但地形已经改变时不沿用上次位移");
    }

    private static Mat Terrain(int seed)
    {
        var atlas = new Mat(550, 600, MatType.CV_8UC3, new Scalar(90, 110, 70));
        var random = new Random(seed);
        for (var i = 0; i < 750; i++)
        {
            var center = new Point(random.Next(atlas.Width), random.Next(atlas.Height));
            Cv2.Circle(atlas, center, random.Next(2, 13),
                new Scalar(random.Next(255), random.Next(255), random.Next(255)), random.Next(1, 3));
        }
        return atlas;
    }

    private static Mat Hud(Mat terrain, Rect region)
    {
        using var patch = new Mat(terrain, region);
        var hud = patch.Clone();
        Cv2.FillPoly(hud, [new Point[] { new(120, 108), new(129, 131), new(120, 125), new(111, 131) }],
            new Scalar(255, 220, 20));
        return hud;
    }
}
