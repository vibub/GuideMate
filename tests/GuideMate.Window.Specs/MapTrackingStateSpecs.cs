using System.IO;
using System.Reflection;
using GuideMate.App;
using GuideMate.Core;
using GuideMate.Vision;
using Cv = OpenCvSharp;

internal static class MapTrackingStateSpecs
{
    public static void Run()
    {
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        var windowType = typeof(MainWindow);
        var laneType = windowType.GetNestedType("MapLane", BindingFlags.NonPublic)!;
        var unavailable = windowType.GetMethod("MapPositionUnavailableReason", methods)!;
        var reset = windowType.GetMethod("ResetMapLane", methods)!;
        var guide = Activator.CreateInstance(laneType, true)!;
        var game = Activator.CreateInstance(laneType, true)!;
        var checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("FAILED: " + name);
            Console.WriteLine("PASS map state: " + name); checks++;
        }
        FieldInfo Field(string name) => laneType.GetField(name, BindingFlags.Public | BindingFlags.Instance)!;
        void Set(object lane, string name, object? value) => Field(name).SetValue(lane, value);
        T Get<T>(object lane, string name) => (T)Field(name).GetValue(lane)!;
        string? Reason(long timestamp, double videoPosition = 0, double rate = 1) =>
            (string?)unavailable.Invoke(null, [guide, game, timestamp, videoPosition, rate]);
        var location = new MapLocation(1, 0, 200, 300, 240, 240, 1) { PlayerHeading = 15, HeadingConfidence = .95 };
        void Located(object lane, long stamp)
        {
            Set(lane, "Position", location); Set(lane, "Stamp", stamp); Set(lane, "VideoTime", 0d);
        }
        try
        {
            // 任务排队不计入截图图龄；本测试不创建窗口、用户资料或真实游戏进程。
            const long scheduledAt = 100, capturedAt = 300, completedAt = 650;
            var nextSample = windowType.GetMethod("MapSampleDelayMs", methods)!;
            int Delay(int interval, long cost) => (int)nextSample.Invoke(null, [interval, cost])!;
            Check(Delay(80, 30) == 50 && Delay(400, 20) == 380,
                "游戏和暂停攻略按已用时间扣除下一次采样等待");
            Check(Delay(80, 81) == 1 && Delay(80, 190) == 1,
                "识别超出采样间隔时直接采最新帧，不等完整下一拍");

            var currentGuideSource = windowType.GetMethod("IsCurrentGuideMapSource", methods)!;
            bool IsCurrentGuide(string state, int generation, bool seeking, string? captured) =>
                (bool)currentGuideSource.Invoke(null, ["episode-one", state, 8, generation, seeking, captured])!;
            Check(IsCurrentGuide("episode-one", 8, false, "episode-one"),
                "同一攻略来源可以应用当前帧");
            Check(!IsCurrentGuide("episode-one", 8, false, "episode-two"),
                "网页已换源但应用尚未收到状态时，拒绝以新截图更新旧攻略");
            Check(!IsCurrentGuide("episode-two", 8, false, "episode-one")
                && !IsCurrentGuide("episode-one", 9, false, "episode-one")
                && !IsCurrentGuide("episode-one", 8, true, "episode-one"),
                "媒体、跳转代次或拖动状态改变后丢弃旧任务");

            using var preview = new Cv.Mat(80, 100, Cv.MatType.CV_8UC3, Cv.Scalar.Black);
            Cv.Cv2.Rectangle(preview, new Cv.Rect(30, 20, 40, 30), new Cv.Scalar(10, 20, 30), -1);
            Cv.Cv2.ImEncode(".png", preview, out var previewBytes);
            var frameType = windowType.GetNestedType("OnlineFrameCapture", BindingFlags.NonPublic)!;
            var geometryType = windowType.GetNestedType("OnlinePreviewGeometry", BindingFlags.NonPublic)!;
            var previewFrame = Activator.CreateInstance(frameType, [80, 60, 0d, "episode-one", "preview", null, false, capturedAt])!;
            frameType.GetProperty("PreviewData")!.SetValue(previewFrame, new ReadOnlyMemory<byte>(previewBytes));
            frameType.GetProperty("PreviewGeometry")!.SetValue(previewFrame,
                Activator.CreateInstance(geometryType, [10d, 5d, 80d, 60d, 100d, 80d]));
            var decode = windowType.GetMethod("DecodeOnlinePreview", methods)!;
            var selection = new ArrowRegion(.25, .25, .5, .5);
            using var mapPixels = (Cv.Mat)decode.Invoke(null, [previewFrame, selection, true, 0])!;
            var mapPixel = mapPixels.At<Cv.Vec3b>(0, 0);
            Check(mapPixels.Width == 40 && mapPixels.Height == 30
                && mapPixel.Item0 == 10 && mapPixel.Item1 == 20 && mapPixel.Item2 == 30,
                "跨域攻略截图直接裁切得到原尺寸BGR像素，原大图释放后仍可读");
            using var arrowPixels = (Cv.Mat)decode.Invoke(null, [previewFrame, selection, false, 0])!;
            Check(arrowPixels.Width == 160 && arrowPixels.Height == 160,
                "旧方向识别仍使用160像素的预览裁切");
            Located(guide, capturedAt); Located(game, capturedAt);
            Check(completedAt - scheduledAt > 500 && Reason(completedAt) == null,
                "排队后取得的新截图按实际采集时间计算图龄，350毫秒有效而非任务年龄550毫秒过期");
            Check(Reason(800) == null, "游戏截图图龄恰好500毫秒仍有效");
            Check(Reason(801) == "game_expired", "游戏截图图龄501毫秒隐藏，不能长期冻结旧游戏坐标");

            Located(game, 1300);
            Check(Reason(1300) == null, "攻略截图图龄恰好1000毫秒仍有效");
            Check(Reason(1301) == "guide_expired", "攻略截图图龄1001毫秒隐藏");

            Located(guide, capturedAt); Located(game, capturedAt);
            Set(guide, "Position", null);
            Check(Reason(completedAt) == "guide_position_unavailable", "攻略尚未确认时不显示标记");
            Located(guide, capturedAt); Set(game, "Position", null);
            Check(Reason(completedAt) == "game_position_unavailable", "游戏无当前定位时不显示攻略旧点");
            Located(game, capturedAt);
            Check(Reason(completedAt, 1) == null && Reason(completedAt, 1.001) == "video_time_mismatch",
                "视频进度偏差超过正常播放容差后隐藏");
            Check(Reason(completedAt, 1.6, 2) == null && Reason(completedAt, 1.601, 2) == "video_time_mismatch",
                "视频进度容差随当前倍速变化且保留边界");

            var firstFloor = location with { MapId = "layer:3110101" };
            var secondFloor = location with { MapId = "layer:3110102" };
            Set(guide, "Position", firstFloor); Set(game, "Position", secondFloor);
            Check(Reason(completedAt) == "map_layer_mismatch", "两路相同像素坐标处于不同楼层时隐藏标记");
            Set(game, "Position", firstFloor);
            Check(Reason(completedAt) == null, "同楼层的两路有效坐标可以投影");

            var confirmation = Get<MapTrackConfirmation>(guide, "Confirmation");
            Check(confirmation.Accept(firstFloor) == null && confirmation.Accept(secondFloor) == null
                && confirmation.Accept(secondFloor) == secondFloor,
                "不同楼层的相同坐标不能互相确认，新楼层须再次验证");
            confirmation.Reset();
            Check(confirmation.Accept(location) == null && confirmation.Accept(location) == location,
                "首次位置仍须连续两帧确认");
            var distant = location with { Tx = location.Tx + 500 };
            Check(confirmation.Accept(distant) == null && confirmation.Accept(distant) == distant,
                "远距离跳变仍须连续两帧确认，不能由显示宽限绕过");
            var heading = Get<MapHeadingConfirmation>(guide, "Heading");
            heading.Accept(15, .95, capturedAt);
            heading.Accept(150, .95, capturedAt + 100);
            var revision = Get<int>(guide, "Revision");
            reset.Invoke(null, [guide]);
            Check(Get<MapLocation?>(guide, "Position") == null && Get<long>(guide, "Stamp") == 0
                && Get<int>(guide, "Revision") == revision + 1,
                "来源失效重置清除位置与图龄，并使旧后台任务版本失效");
            Check(Reason(completedAt) == "guide_position_unavailable",
                "来源重置后即使旧图龄原本有效也不能继续显示");
            Check(confirmation.Accept(distant) == null, "来源重置清空原位置的两帧确认状态");
            Check(heading.Accept(240, .95, capturedAt + 200) == 240,
                "来源重置清空原方向及待确认转向，不继承上个视频方向");
            Located(guide, capturedAt); reset.Invoke(null, [game]);
            Check(Reason(completedAt) == "game_position_unavailable", "游戏来源重置后立即失去显示资格");
            // 通过生产采样分派验证手动游戏选区。箭头的实际像素比选区几何中心向右偏 6。
            using var atlas = new Cv.Mat(340, 1040, Cv.MatType.CV_8UC3, new Cv.Scalar(100, 100, 100));
            var random = new Random(2843);
            for (var i = 0; i < 9600; i++)
            {
                var shade = random.Next(30, 199);
                Cv.Cv2.Circle(atlas, new(random.Next(atlas.Width), random.Next(atlas.Height)), random.Next(1, 5),
                    new(shade, shade, shade), -1);
            }
            using var locator = new MapLocator(atlas);
            using var firstTerrain = new Cv.Mat(atlas, new Cv.Rect(36, 47, 240, 240));
            using var firstHud = firstTerrain.Clone();
            Cv.Cv2.FillPoly(firstHud, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                new Cv.Scalar(255, 220, 20));
            using var shifted = new Cv.Mat(atlas, new Cv.Rect(45, 53, 240, 240));
            var locate = windowType.GetMethods(methods).Single(m => m.Name == "LocateMapFrame"
                && m.GetParameters()[2].ParameterType == typeof(Cv.Mat));
            var observation = locate.ReturnType.GetProperty("Observation")!;
            MapLocation? Sample(object lane, Cv.Mat frame, long time)
            {
                var result = locate.Invoke(null, [lane, Get<int>(lane, "Revision"), frame, locator, false, false, false, time]);
                return (observation.GetValue(result) as MinimapObservation)?.Location;
            }
            Set(game, "FixedPlayerCenter", true);
            Check(Sample(game, firstTerrain, 0) == null, "未确认的手动游戏选区必须先找到玩家箭头");
            var initial = Sample(game, firstHud, 400);
            var moved = Sample(game, shifted, 500);
            Check(initial?.PlayerPixel is { } anchor && Math.Abs(anchor.X - 126) < 2 && moved is { PlayerHeading: null }
                && Math.Abs(moved.Position.X - 171) < 2 && Math.Abs(moved.Position.Y - 173) < 2,
                "已确认手动游戏选区遮挡箭头时沿实际偏心锚点与当前地形更新位置");
            Check(Sample(guide, firstHud, 400) != null && Sample(guide, shifted, 500) == null,
                "相同手动攻略选区失去箭头时不能借用游戏的固定锚点");
            reset.Invoke(null, [game]);
            Check(Sample(game, shifted, 600) == null, "重搜后的手动游戏选区须重新确认箭头");
            Check(Sample(game, firstHud, 1000) != null, "重新确认箭头后建立新的绝对参考");
            using var fullFrame = new Cv.Mat(720, 1280, Cv.MatType.CV_8UC3, Cv.Scalar.Black);
            using (var inset = new Cv.Mat(fullFrame, new Cv.Rect(25, 19, 240, 240))) firstHud.CopyTo(inset);
            MapTrackingDiagnostics FullSearch(double expectedX)
            {
                var result = locate.Invoke(null, [game, Get<int>(game, "Revision"), fullFrame, locator, true, false, true, 3200L])!;
                Check(observation.GetValue(result) is MinimapObservation found && Math.Abs(found.Location.Position.X - expectedX) < 3,
                    "在新的完整画面中重新发现箭头及其当前坐标");
                return (MapTrackingDiagnostics)locate.ReturnType.GetProperty("Diagnostics")!.GetValue(result)!;
            }
            var resetSearch = windowType.GetMethod("ResetMapSearch", methods)!;
            resetSearch.Invoke(null, [game]);
            var nearby = FullSearch(162);
            Check(nearby.LocalMatchMs > 0 && nearby.GlobalMatchMs == 0 && nearby.ReferenceAgeMs == null,
                "同一来源扩区或退回全帧时保留邻域索引，重新匹配当帧几何");
            reset.Invoke(null, [game]);
            var cold = FullSearch(162);
            Check(cold.GlobalMatchMs > 0 && cold.LocalMatchMs == 0 && cold.ReferenceAgeMs == null,
                "实际切换来源仍清空邻域及图像参考，重新全图定位");
            // 新区域完全在上一次邻域之外，同一轮候选须继续查完整底图。
            using (var distantTerrain = new Cv.Mat(atlas, new Cv.Rect(744, 47, 240, 240)))
            using (var inset = new Cv.Mat(fullFrame, new Cv.Rect(25, 19, 240, 240)))
            {
                distantTerrain.CopyTo(inset);
                Cv.Cv2.FillPoly(inset, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                    new Cv.Scalar(255, 220, 20));
            }
            resetSearch.Invoke(null, [game]);
            var distantSearch = FullSearch(870);
            Check(distantSearch.LocalMatchMs > 0 && distantSearch.GlobalMatchMs > 0 && distantSearch.ReferenceAgeMs == null,
                "同一来源传送到原邻域以外时在同一帧回退全图并取得新位置");

            var sceneDirectory = Directory.CreateTempSubdirectory("GuideMate-scene-state-").FullName;
            try
            {
                using var underground = new Cv.Mat();
                Cv.Cv2.Flip(atlas, underground, Cv.FlipMode.Y);
                Cv.Cv2.ImWrite(Path.Combine(sceneDirectory, "surface.png"), atlas);
                Cv.Cv2.ImWrite(Path.Combine(sceneDirectory, "underground.png"), underground);
                const string floorId = "Teyvat/LayeredMap_3110101";
                var maps = MapAtlasSet.BuildAssets(sceneDirectory,
                    [new("Teyvat", "提瓦特地表", 0, 0, null, null, "surface.png"),
                     new(floorId, "荒海遗迹·地下一层", 0, 0, null, null, "underground.png")], default);
                using var atlasSet = new MapAtlasSet(sceneDirectory, maps);
                using var undergroundCrop = new Cv.Mat(underground, new Cv.Rect(36, 47, 240, 240));
                using var undergroundHud = undergroundCrop.Clone();
                Cv.Cv2.FillPoly(undergroundHud, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                    new Cv.Scalar(255, 220, 20));
                var locateScene = windowType.GetMethod("LocateMapScene", methods)!;
                var sceneState = locateScene.ReturnType.GetProperty("MatchState")!;
                var sceneConfirmed = locateScene.ReturnType.GetProperty("SceneConfirmed")!;
                (string State, string? Id) SceneSample(Cv.Mat frame, long time)
                {
                    var result = locateScene.Invoke(null, [guide, Get<int>(guide, "Revision"), frame, atlasSet, false, false, false, time])!;
                    var location = (observation.GetValue(result) as MinimapObservation)?.Location;
                    var state = (string)sceneState.GetValue(result)!;
                    if (state == "map_local_recovered")
                        Check(sceneConfirmed.GetValue(result) is true && location != null
                            && Math.Abs(location.Position.X - 171) < 2 && Math.Abs(location.Position.Y - 173) < 2,
                            "局部恢复帧通过显示确认并输出当前移动后的坐标");
                    return (state, location?.MapId);
                }
                reset.Invoke(null, [guide]);
                var seek = Environment.TickCount64;
                Check(SceneSample(firstHud, seek) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, seek + 80) == ("map_search_throttled", null)
                    && SceneSample(firstHud, seek + 100) == ("map_confirmed", "Teyvat"),
                    "第一次找到候选后允许100毫秒复核，确认前保持隐藏");
                reset.Invoke(null, [guide]);
                Check(SceneSample(firstHud, seek + 240) == ("map_confirmation_pending", null)
                    && SceneSample(undergroundHud, seek + 340) == ("map_confirmation_pending", null)
                    && SceneSample(undergroundHud, seek + 440) == ("map_search_throttled", null)
                    && SceneSample(undergroundHud, seek + 640) == ("map_confirmed", floorId),
                    "提前复核发现不同楼层后恢复300毫秒搜索间隔，仍须两次同层匹配");
                reset.Invoke(null, [guide]);
                Check(SceneSample(firstHud, seek + 800) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, seek + 900) == ("map_confirmed", "Teyvat"),
                    "暂停同一当前帧时仍可单独复核一次绝对匹配");
                using var blank = new Cv.Mat(firstHud.Size(), Cv.MatType.CV_8UC3, Cv.Scalar.Black);
                using var shiftedHud = shifted.Clone();
                Cv.Cv2.FillPoly(shiftedHud, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                    new Cv.Scalar(255, 220, 20));
                var gap = Math.Max(Environment.TickCount64, seek + 900) + 640;
                Check(SceneSample(blank, gap) == ("map_local_retry_pending", null)
                    && SceneSample(shiftedHud, gap + 80) == ("map_local_recovered", "Teyvat"),
                    "单次黑帧保持隐藏，下一有效帧就恢复同一楼层");

                Check(SceneSample(blank, gap + 160) == ("map_local_retry_pending", null)
                    && SceneSample(blank, gap + 240) == ("map_not_matched", null)
                    && SceneSample(firstHud, gap + 560) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, gap + 880) == ("map_confirmed", "Teyvat"),
                    "连续两帧失败恢复跨地图搜索和两次确认");
                Check(SceneSample(blank, gap + 960) == ("map_local_retry_pending", null)
                    && SceneSample(firstHud, gap + 1161) == ("map_search_throttled", null)
                    && SceneSample(firstHud, gap + 1200) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, gap + 1520) == ("map_confirmed", "Teyvat"),
                    "超过 200 毫秒的下一帧回到正常的跨地图搜索");

                var firstUnderground = gap + 1920;
                Check(SceneSample(undergroundHud, firstUnderground) == ("map_local_retry_pending", null)
                    && SceneSample(undergroundHud, firstUnderground + 80) == ("map_confirmation_pending", null)
                    && SceneSample(undergroundHud, firstUnderground + 160) == ("map_search_throttled", null)
                    && SceneSample(undergroundHud, firstUnderground + 400) == ("map_confirmed", floorId),
                    "同平面坐标换层，第二次绝对匹配前始终保持隐藏");

                reset.Invoke(null, [guide]);
                Check(SceneSample(firstHud, firstUnderground + 480) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, firstUnderground + 800) == ("map_confirmed", "Teyvat"),
                    "来源重置后首帧可搜索，仍由新来源的两次匹配重新确认");
                using var farHud = new Cv.Mat(fullFrame, new Cv.Rect(25, 19, 240, 240));
                Check(SceneSample(farHud, firstUnderground + 1120) == ("map_local_retry_pending", null)
                    && SceneSample(farHud, firstUnderground + 1200) == ("map_confirmation_pending", null)
                    && SceneSample(farHud, firstUnderground + 1520) == ("map_confirmed", "Teyvat"),
                    "同一底图远距离传送，旧参考不能确认新坐标");

                // 模拟旧截图在搜索结束时已有 1.3 秒。两个分支都从旧层提示开始，只交付新帧的坐标。
                var core = windowType.GetMethod("LocateMapSceneCore", methods)!;
                MapLocation? Recheck(Cv.Mat pixels, long timestamp, long age)
                {
                    Func<long> elapsed = () => age;
                    var result = core.Invoke(null, [game, Get<int>(game, "Revision"), pixels, atlasSet,
                        false, false, false, timestamp, elapsed]);
                    return (observation.GetValue(result) as MinimapObservation)?.Location;
                }
                Set(game, "LiveCapture", true);
                reset.Invoke(null, [game]);
                Check(Recheck(firstHud, 10000, 1300) == null && Get<MinimapObservation>(game, "PendingRegion") != null
                    && Recheck(undergroundHud, 11300, 45) == null
                    && Recheck(undergroundHud, 11600, 45)?.MapId == floorId,
                    "超龄旧层结果仅作提示，切层后的新帧须重新确认新楼层");
                reset.Invoke(null, [game]);
                var late = Recheck(firstHud, 12000, 1300);
                var current = Recheck(shiftedHud, 13300, 45);
                Check(late == null && current?.MapId == "Teyvat" && Math.Abs(current.Position.X - 171) < 2
                    && Math.Abs(current.Position.Y - 173) < 2, "超龄后同层移动从最新地形取得新坐标");
                var resultAtWorker = core.Invoke(null, [game, Get<int>(game, "Revision"), shiftedHud, atlasSet,
                    false, false, false, 13400L, (Func<long>)(() => 15)])!;
                var delivery = windowType.GetMethod("CheckMapDeliveryAge", methods)!;
                var resultAtUi = delivery.Invoke(null, [game, resultAtWorker, 501L, 500])!;
                Check(observation.GetValue(resultAtWorker) is MinimapObservation && observation.GetValue(resultAtUi) == null
                    && Get<MinimapObservation>(game, "PendingRegion").Location.MapId == "Teyvat"
                    && Recheck(undergroundHud, 13910, 30) == null
                    && Recheck(undergroundHud, 14220, 30)?.MapId == floorId,
                    "UI 收到结果时才过期也要降为提示，新画面已切层时隐藏直到新层确认");
                Set(game, "LiveCapture", false);

                var referenceExpiry = firstUnderground + 1520 + 2500;
                Check(SceneSample(blank, referenceExpiry - 40) == ("map_local_retry_pending", null)
                    && SceneSample(farHud, referenceExpiry + 40) == ("map_confirmation_pending", null),
                    "绝对参考在两帧之间过期时，恢复仍须重新绝对定位");

                var retryFullFrame = windowType.GetMethod("ResetMapSearchIfStalled", methods)!;
                bool ResetIfStalled(object lane, long timestamp, bool pending, bool automaticCrop) =>
                    (bool)retryFullFrame.Invoke(null, [lane, timestamp, pending, automaticCrop])!;

                reset.Invoke(null, [guide]);
                var alternatingStart = Math.Max(referenceExpiry + 500, Environment.TickCount64 + 4000);
                var currentCrop = new ArrowRegion(.1, .1, .4, .4);
                Set(guide, "CaptureRegion", currentCrop);
                var cropRevision = Get<int>(guide, "Revision");
                var stayedPending = true;
                for (var i = 0; i < 6; i++)
                {
                    var sampleTime = alternatingStart + i * 300;
                    stayedPending &= SceneSample(i % 2 == 0 ? firstHud : undergroundHud, sampleTime)
                        == ("map_confirmation_pending", null);
                    stayedPending &= !ResetIfStalled(guide, sampleTime, true, true);
                }
                Check(stayedPending && Get<ArrowRegion?>(guide, "CaptureRegion") == currentCrop
                    && !ResetIfStalled(guide, alternatingStart + 1799, true, true),
                    "交替出现的楼层候选在自动裁切宽限内保持隐藏，仍待两次相容匹配");
                Check(SceneSample(firstHud, alternatingStart + 1800) == ("map_confirmation_pending", null)
                    && ResetIfStalled(guide, alternatingStart + 1800, true, true)
                    && Get<ArrowRegion?>(guide, "CaptureRegion") == null && Get<int>(guide, "Revision") == cropRevision + 1,
                    "互不相容的候选不能无限续期，自动裁切在1800毫秒后返回完整画面");
                Check(SceneSample(firstHud, alternatingStart + 2100) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, alternatingStart + 2200) == ("map_confirmed", "Teyvat"),
                    "返回完整画面时废弃旧裁切候选，仍用两次定位确认");

                reset.Invoke(null, [game]);
                Check(!ResetIfStalled(game, 1000, true, false) && !ResetIfStalled(game, 2900, true, false)
                    && !ResetIfStalled(game, 3000, false, false),
                    "完整画面或手动选区的待确认状态不触发裁切回退，之后的未命中重新计时");
                reset.Invoke(null, [game]);
                Check(!ResetIfStalled(game, 1000, false, true) && !ResetIfStalled(game, 1899, false, true)
                    && ResetIfStalled(game, 1900, false, true),
                    "常规未命中仍在900毫秒后回退");
            }
            finally { Directory.Delete(sceneDirectory, recursive: true); }
            Console.WriteLine($"PASS {checks} synthetic map state checks; no desktop windows, live game or user profile used");
        }
        finally
        {
            Get<IDisposable>(guide, "Tracker").Dispose();
            Get<IDisposable>(game, "Tracker").Dispose();
            Get<IDisposable>(guide, "Evidence").Dispose();
            Get<IDisposable>(game, "Evidence").Dispose();
        }
    }
}
