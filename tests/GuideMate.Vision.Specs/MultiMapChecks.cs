using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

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

        var directory = Directory.CreateTempSubdirectory("GuideMate-atlas-test-");
        try
        {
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
