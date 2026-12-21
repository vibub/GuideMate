using System.IO;
using System.Reflection;
using System.Windows;
using GuideMate.App;
using GuideMate.Core;
using GuideMate.Vision;
using Cv = OpenCvSharp;
using Controls = System.Windows.Controls;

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
            // 用本地色块覆盖与截屏相同的 GDI+ 缓冲，不读取桌面，不要求游戏在前台。
            var drawPixels = windowType.Assembly.GetType("GuideMate.App.GameMapCapture")!
                .GetMethod("DrawPixels", methods)!;
            foreach (var width in new[] { 128, 129, 130, 131 })
            {
                Action<System.Drawing.Graphics> paint = g =>
                {
                    g.Clear(System.Drawing.Color.Lime);
                    g.FillRectangle(System.Drawing.Brushes.Red, width - 1, 0, 1, 1);
                    g.FillRectangle(System.Drawing.Brushes.Blue, 0, 62, 1, 1);
                };
                using var image = (Cv.Mat)drawPixels.Invoke(null, [new System.Drawing.Size(width, 63), paint])!;
                Check(image.Width == width && image.Height == 63 && image.Type() == Cv.MatType.CV_8UC3
                    && image.At<Cv.Vec3b>(0, width - 1) == new Cv.Vec3b(0, 0, 255)
                    && image.At<Cv.Vec3b>(62, 0) == new Cv.Vec3b(255, 0, 0)
                    && image.At<Cv.Vec3b>(31, width / 2) == new Cv.Vec3b(0, 255, 0),
                    $"游戏截图共享缓冲在 {width} 像素宽时保持裁切、行序和颜色");
            }
            // 任务排队不计入截图图龄；本测试不创建窗口、用户资料或真实游戏进程。
            const long scheduledAt = 100, capturedAt = 300, completedAt = 650;
            var nextSample = windowType.GetMethod("MapSampleDelayMs", methods)!;
            int Delay(int interval, long cost) => (int)nextSample.Invoke(null, [interval, cost])!;
            Check(Delay(80, 30) == 50 && Delay(400, 20) == 380,
                "游戏和暂停攻略按已用时间扣除下一次采样等待");
            Check(Delay(80, 81) == 1 && Delay(80, 190) == 1,
                "识别超出采样间隔时直接采最新帧，不等完整下一拍");

            var searchDelay = windowType.GetMethod("RemainingSearchDelay", methods)!;
            var idle = Activator.CreateInstance(laneType, true)!;
            int WaitAt(long now) => (int)searchDelay.Invoke(null, [idle, now])!;
            Set(idle, "LastMapSearch", 1000L);
            Set(idle, "WorkerRevision", 0);
            Check(WaitAt(1040) == 0, "单图模式不套用多图检索间隔");
            Set(idle, "LiveCapture", true);
            Check(WaitAt(1040) == 260 && WaitAt(1299) == 1 && WaitAt(1300) == 0 && WaitAt(999) == 0,
                "既无位置也无地形时，采集前仅等待剩余的搜索间隔");
            foreach (var flag in new[] { "WorkerHasCurrentMap", "WorkerCanVerifyPendingMap", "WorkerCanRetryTerrain" })
            {
                Set(idle, flag, true);
                Check(WaitAt(1040) == 0, $"存在 {flag} 时保留提前采集");
                Set(idle, flag, false);
            }
            Set(idle, "PendingMapLocation", location);
            Check(WaitAt(1040) == 0, "下一张新图仍可尽快复核落点");
            Set(idle, "PendingMapLocation", null);
            Set(idle, "Revision", 1);
            Check(WaitAt(1040) == 0, "新选区不受上次截图的等待时间影响");

            var decodeCanvas = windowType.GetMethod("DecodeMapCanvas", methods)!;
            using (var source = new Cv.Mat(71, 87, Cv.MatType.CV_8UC3, new Cv.Scalar(18, 105, 211)))
            {
                Cv.Cv2.ImEncode(".png", source, out var bytes);
                var url = "data:image/png;base64," + Convert.ToBase64String(bytes);
                using var decoded = (Cv.Mat)decodeCanvas.Invoke(null, [url])!;
                using var next = (Cv.Mat)decodeCanvas.Invoke(null, [url])!;
                Check(decoded.Size() == source.Size() && decoded.At<Cv.Vec3b>(70, 86) == new Cv.Vec3b(18, 105, 211),
                    "攻略画面解码归还临时缓冲后像素仍然有效");
            }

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
            var discard = windowType.GetMethod("DiscardThrottledPrefetch", methods)!;
            var pixelType = windowType.Assembly.GetType("GuideMate.App.GameMapCapture+PixelFrame")!;
            Set(idle, "WorkerRevision", 1);
            void Prefetch(long stamp, bool verifying, bool shouldDrop)
            {
                using var buffer = new Cv.Mat(32, 32, Cv.MatType.CV_8UC3);
                var pixels = Activator.CreateInstance(pixelType, [buffer, System.Drawing.Rectangle.Empty, nint.Zero, stamp]);
                var canvas = Activator.CreateInstance(frameType, [80, 60, 0d, "episode-one", "canvas", null, false, stamp]);
                Set(idle, "WorkerCanVerifyPendingMap", verifying);
                foreach (var (field, pending) in new[] { ("NextGame", pixels), ("NextGuide", canvas) })
                {
                    var pair = Nullable.GetUnderlyingType(Field(field).FieldType)!;
                    Set(idle, field, Activator.CreateInstance(pair, [pending, null, 1320L]));
                }
                discard.Invoke(null, [idle]);
                Check((Field("NextGuide").GetValue(idle) == null) == shouldDrop
                    && (Field("NextGame").GetValue(idle) == null) == shouldDrop && buffer.IsDisposed == shouldDrop,
                    $"两路预取按实际截图时间 {stamp} 而非交付时间取舍，待确认={verifying}，释放={shouldDrop}");
                Set(idle, "NextGuide", null);
                Set(idle, "NextGame", null);
            }
            Prefetch(1299, false, true);
            Prefetch(1300, false, false);
            Prefetch(1100, true, false);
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
                var locateScene = windowType.GetMethod("LocateMapSceneAt", methods)!;
                // 这里检查调度门槛。实际工作线程耗时由双路回放单独测量，不能改变测试用例的送帧间隔。
                Func<long> freshAge = () => 0L;
                var sceneState = locateScene.ReturnType.GetProperty("MatchState")!;
                var sceneConfirmed = locateScene.ReturnType.GetProperty("SceneConfirmed")!;
                (string State, string? Id) SceneSample(Cv.Mat frame, long time)
                {
                    var result = locateScene.Invoke(null, [guide, Get<int>(guide, "Revision"), frame, atlasSet, false, false, false, time, null, freshAge])!;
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
                    && SceneSample(undergroundHud, seek + 420) == ("map_search_throttled", null)
                    && SceneSample(undergroundHud, seek + 440) == ("map_confirmed", floorId),
                    "提前复核正逢跨层传送时，新楼层在100毫秒后独立确认");
                reset.Invoke(null, [guide]);
                Check(SceneSample(firstHud, seek) == ("map_confirmation_pending", null)
                    && SceneSample(undergroundHud, seek + 100) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, seek + 200) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, seek + 300) == ("map_search_throttled", null)
                    && SceneSample(firstHud, seek + 500) == ("map_confirmed", "Teyvat"),
                    "反复跳层仍恢复300毫秒间隔，不无限提前复核");
                reset.Invoke(null, [guide]);
                Check(SceneSample(firstHud, seek) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, seek + 3000) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, seek + 3100) == ("map_confirmed", "Teyvat"),
                    "长载入前未确认的位置不能与新帧拼成确认");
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
                Check(Recheck(firstHud, 8000, 12) == null && Recheck(firstHud, 8079, 12) == null
                    && Recheck(firstHud, 8080, 12)?.MapId == "Teyvat",
                    "游戏已有候选时允许下一拍复核，未到 80 毫秒不能提前确认");
                reset.Invoke(null, [game]);
                Check(Recheck(firstHud, 8500, 12) == null && Recheck(undergroundHud, 8580, 12) == null
                    && Get<MinimapObservation?>(game, "PendingRegion")?.Location.MapId == floorId
                    && Recheck(undergroundHud, 8660, 12)?.MapId == floorId,
                    "游戏第二张图恰逢传送，旧候选不能为新层凑够两帧");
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
                var hasPending = windowType.GetMethod("HasPendingMapSample", methods)!;
                var resultAtUi = delivery.Invoke(null, [game, resultAtWorker, 501L, 500])!;
                Check(observation.GetValue(resultAtWorker) is MinimapObservation && observation.GetValue(resultAtUi) == null
                    && Get<long?>(game, "WorkerLocationTime") == null
                    && Get<MinimapObservation>(game, "PendingRegion").Location.MapId == "Teyvat"
                    && Recheck(undergroundHud, 13910, 30) == null
                    && Recheck(undergroundHud, 14220, 30)?.MapId == floorId,
                    "UI 收到结果时才过期也要降为提示，新画面已切层时隐藏直到新层确认");
                reset.Invoke(null, [game]);
                var queued = core.Invoke(null, [game, Get<int>(game, "Revision"), firstHud, atlasSet,
                    false, false, false, 15000L, freshAge])!;
                bool PendingAtDelivery(long age)
                {
                    var result = delivery.Invoke(null, [game, queued, age, 500])!;
                    return (bool)hasPending.Invoke(null, [game, result, 15000L, 15000L + age])!;
                }
                Check(PendingAtDelivery(1799) && !PendingAtDelivery(1800),
                    "界面排队也计入绝对候选的1.8秒时限，到期不能保留传送前的裁切");
                Check(Recheck(firstHud, 16800, 30) == null && Recheck(firstHud, 16900, 30)?.MapId == "Teyvat",
                    "新截图与待确认位置恰隔1.8秒，即使地形相同也从第一帧重新确认");
                reset.Invoke(null, [game]);
                Check(Recheck(firstHud, 17000, 1300) == null && Recheck(firstHud, 18799, 30)?.MapId == "Teyvat",
                    "短于1.8秒的慢搜索提示仍可由新截图复核");
                Set(game, "LiveCapture", false);

                var referenceExpiry = firstUnderground + 1520 + 2500;
                Check(SceneSample(blank, referenceExpiry - 40) == ("map_local_retry_pending", null)
                    && SceneSample(farHud, referenceExpiry + 40) == ("map_confirmation_pending", null),
                    "绝对参考在两帧之间过期时，恢复仍须重新绝对定位");

                var jump = referenceExpiry + 500;
                reset.Invoke(null, [guide]);
                Check(SceneSample(undergroundHud, jump) == ("map_confirmation_pending", null)
                    && Get<long?>(guide, "WorkerLocationTime") == null
                    && SceneSample(undergroundHud, jump + 100) == ("map_confirmed", floorId)
                    && Get<long?>(guide, "WorkerLocationTime") == jump + 100,
                    "只有本路两帧确认的位置才能成为历史，切换来源清除原历史");
                Check(SceneSample(blank, jump + 500) == ("map_local_retry_pending", null)
                    && SceneSample(farHud, jump + 580) == ("map_confirmation_pending", null)
                    && Get<long?>(guide, "WorkerLocationTime") == null
                    && SceneSample(farHud, jump + 680) == ("map_confirmed", "Teyvat")
                    && Math.Abs(Get<MapLocation>(guide, "WorkerLocation").Position.X - 870) < 3,
                    "地下传送到远处地表，载入帧隐藏，新位置清除旧提示并独立确认");
                Check(SceneSample(undergroundHud, jump + 3300) == ("map_confirmation_pending", null)
                    && SceneSample(undergroundHud, jump + 3400) == ("map_confirmed", floorId),
                    "超出历史有效期传送到另一层时直接全局搜索，不等待旧参考局部重试");
                Check(SceneSample(firstHud, jump + 3600) == ("map_confirmation_pending", null)
                    && SceneSample(firstHud, jump + 3700) == ("map_confirmed", "Teyvat"),
                    "刚锁定地下层后地形突变且玩家可见，当帧搜索落点，复核前不显示");

                // 位置和建筑线条都不变，只有楼层明暗不同。零位移不能确认原楼层。
                const string lowerId = "Teyvat/LayeredMap_3110102";
                using var dim = new Cv.Mat();
                underground.ConvertTo(dim, Cv.MatType.CV_8UC3, .42, 5);
                Cv.Cv2.ImWrite(Path.Combine(sceneDirectory, "dim.png"), dim);
                var darker = MapAtlasSet.BuildAssets(sceneDirectory,
                    [new(lowerId, "同轮廓下层", 0, 0, null, null, "dim.png")], default).Single();
                using var shared = new MapAtlasSet(sceneDirectory, [maps[1], darker]);
                using var dimTerrain = new Cv.Mat(dim, new Cv.Rect(36, 47, 240, 240));
                using var dimHud = dimTerrain.Clone();
                Cv.Cv2.FillPoly(dimHud, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                    new Cv.Scalar(255, 220, 20));
                string? SwitchLevel(Cv.Mat frame, long clock)
                {
                    var result = core.Invoke(null, [guide, Get<int>(guide, "Revision"), frame, shared,
                        false, false, false, clock, (Func<long>)(() => 25)]);
                    return (observation.GetValue(result) as MinimapObservation)?.Location.MapId;
                }
                reset.Invoke(null, [guide]);
                Check(SwitchLevel(undergroundHud, 0) == null && SwitchLevel(undergroundHud, 100) == floorId
                    && SwitchLevel(dimHud, 200) == null && SwitchLevel(dimHud, 300) == lowerId
                    && SwitchLevel(undergroundHud, 400) == null && SwitchLevel(undergroundHud, 500) == floorId,
                    "同一位置无黑帧往返切层，亮暗两种地形都要先隐藏再确认新层");

                reset.Invoke(null, [game]);
                using var featureless = new Cv.Mat(240, 240, Cv.MatType.CV_8UC3, new Cv.Scalar(55, 55, 55));
                Cv.Cv2.FillPoly(featureless, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                    new Cv.Scalar(255, 220, 20));
                Set(game, "LiveCapture", true);
                Check(Recheck(featureless, 20000, 12) == null && Recheck(undergroundHud, 20080, 12) == null
                    && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Recheck(undergroundHud, 20100, 12) == null && Recheck(undergroundHud, 20180, 12)?.MapId == floorId,
                    "游戏地形搜索失败仍等待 100 毫秒，有候选后才能按下一拍复核");
                reset.Invoke(null, [game]);
                Check(Recheck(undergroundHud, 21000, 25) == null && Recheck(undergroundHud, 21100, 25)?.MapId == floorId
                    && Recheck(featureless, 21600, 220) == null && Get<bool>(game, "WorkerCanRetryTerrain")
                    && Recheck(firstHud, 21840, 25) == null && Get<MinimapObservation?>(game, "PendingRegion")?.Location.MapId == "Teyvat"
                    && Recheck(firstHud, 21940, 25)?.MapId == "Teyvat",
                    "已锁定层的地形明显变化，过渡帧耗时超过局部重试窗口仍可提前搜索，落地要再确认");
                reset.Invoke(null, [game]);
                Check(Recheck(undergroundHud, 22000, 25) == null && Recheck(undergroundHud, 22100, 25)?.MapId == floorId
                    && Recheck(featureless, 22600, 501) == null && !Get<bool>(game, "WorkerCanRetryTerrain"),
                    "已过期的游戏过渡帧不能启用提前重试");
                reset.Invoke(null, [game]);
                Check(Recheck(featureless, 23000, 220) == null && !Get<bool>(game, "WorkerCanRetryTerrain"),
                    "没有已锁定楼层时，慢搜索失败保持常规间隔");
                // 原来的地图已确认，过渡时还有两张同纹理的候选，历史不能替它们解开平局。
                using var fading = new MapAtlasSet(sceneDirectory, [maps[1], maps[0], maps[0] with { Id = lowerId }]);
                (string State, string? Map) DuringFade(Cv.Mat image, long stamp, long age = 20)
                {
                    var result = core.Invoke(null, [game, Get<int>(game, "Revision"), image, fading,
                        true, true, false, stamp, (Func<long>)(() => age)])!;
                    return ((string)sceneState.GetValue(result)!,
                        (observation.GetValue(result) as MinimapObservation)?.Location.MapId);
                }
                void BeforeFade(long start)
                {
                    reset.Invoke(null, [game]);
                    Check(Recheck(undergroundHud, start, 20) == null && Recheck(undergroundHud, start + 80, 20)?.MapId == floorId
                        && DuringFade(featureless, start + 500).Map == null,
                        "换层前已锁定游戏选区，过渡画面隐藏旧标记");
                }
                var retryFullFrame = windowType.GetMethod("ResetMapSearchIfStalled", methods)!;
                bool ResetIfStalled(object lane, long timestamp, bool pending, bool automaticCrop) =>
                    (bool)retryFullFrame.Invoke(null, [lane, timestamp, pending, automaticCrop])!;
                // 落点第一张已有新层，第二张仍有箭头和纹理，却没有可用的地形。
                // 与跨层候选的快速复核共用一次重试机会，不能保留第一张凑够确认次数。
                using var obstructed = new Cv.Mat();
                Cv.Cv2.Flip(undergroundCrop, obstructed, Cv.FlipMode.X);
                Cv.Cv2.FillPoly(obstructed, [new Cv.Point[] { new(126, 108), new(135, 131), new(126, 125), new(117, 131) }],
                    new Cv.Scalar(255, 220, 20));
                (string State, string? Map) Landing(Cv.Mat frame, long stamp, long age = 12)
                {
                    var result = core.Invoke(null, [game, Get<int>(game, "Revision"), frame, atlasSet,
                        true, true, false, stamp, (Func<long>)(() => age)])!;
                    return ((string)sceneState.GetValue(result)!,
                        (observation.GetValue(result) as MinimapObservation)?.Location.MapId);
                }
                BeforeFade(45000);
                Check(Landing(firstHud, 45800) == ("map_confirmation_pending", null)
                    && Landing(obstructed, 45920) == ("map_not_matched", null)
                    && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Get<bool>(game, "WorkerCanRetryTerrain")
                    && Landing(firstHud, 46019) == ("map_search_throttled", null)
                    && Landing(firstHud, 46020) == ("map_confirmation_pending", null)
                    && Landing(firstHud, 46100) == ("map_confirmed", "Teyvat"),
                    "跨图落点复核遇到遮挡，100 毫秒后可重搜，仍须两张新帧确认");
                BeforeFade(47000);
                Check(Landing(firstHud, 47800) == ("map_confirmation_pending", null)
                    && Landing(obstructed, 47920) == ("map_not_matched", null)
                    && Landing(firstHud, 48020) == ("map_confirmation_pending", null)
                    && Landing(obstructed, 48100) == ("map_not_matched", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain")
                    && Landing(firstHud, 48399) == ("map_search_throttled", null),
                    "反复落点遮挡不能连续提前重搜");
                BeforeFade(49000);
                Check(Landing(firstHud, 49800) == ("map_confirmation_pending", null)
                    && Landing(obstructed, 49920, 501) == ("map_not_matched", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain"), "过期的落点复核不能触发提前搜索");
                BeforeFade(30000);
                Check(DuringFade(firstHud, 30800) == ("map_search_ambiguous", null)
                    && Get<MinimapObservation?>(game, "PendingRegion") == null && Get<bool>(game, "WorkerCanRetryTerrain")
                    && DuringFade(undergroundHud, 30879) == ("map_search_throttled", null)
                    && DuringFade(undergroundHud, 30880) == ("map_confirmation_pending", null)
                    && DuringFade(undergroundHud, 30960) == ("map_confirmed", floorId),
                    "已锁定游戏的邻层冲突只提前搜索，79 毫秒仍等待，80 毫秒起需要两张新图");
                BeforeFade(32000);
                Check(DuringFade(firstHud, 32800) == ("map_search_ambiguous", null)
                    && DuringFade(firstHud, 32880) == ("map_search_ambiguous", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain")
                    && DuringFade(undergroundHud, 32960) == ("map_search_throttled", null),
                    "连续楼层冲突后恢复完整冷却，不重复抢占游戏时间");
                BeforeFade(34000);
                Check(DuringFade(firstHud, 34800, 501) == ("map_search_ambiguous", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain"), "超龄冲突画面不能提前重试");
                BeforeFade(36000);
                Check(DuringFade(firstHud, 36799) == ("map_search_ambiguous", null)
                    && Get<bool>(game, "WorkerCanRetryTerrain")
                    && DuringFade(firstHud, 36879) == ("map_search_ambiguous", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain")
                    && DuringFade(firstHud, 37179) == ("map_search_ambiguous", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain"),
                    "淡入时首次冲突落在第 299 毫秒也能提前重查，同一历史位置不能反复提前");
                BeforeFade(38000);
                Set(game, "FailureSince", 38200L);
                Check(DuringFade(firstHud, 39100) == ("map_search_ambiguous", null)
                    && ResetIfStalled(game, 39100, false, true)
                    && Recheck(firstHud, 39179, 10) == null && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Recheck(firstHud, 39180, 10) == null && Get<MinimapObservation?>(game, "PendingRegion")?.Location.MapId == "Teyvat"
                    && Recheck(firstHud, 39260, 10)?.MapId == "Teyvat",
                    "首个冲突恰逢自动裁切超时，整窗在 80 毫秒后可搜索，换层仍需两张新图");
                BeforeFade(40000);
                Set(game, "FailureSince", 40200L);
                Check(DuringFade(firstHud, 41100) == ("map_search_ambiguous", null)
                    && ResetIfStalled(game, 41100, false, true)
                    && DuringFade(firstHud, 41180) == ("map_search_ambiguous", null)
                    && !Get<bool>(game, "WorkerCanRetryTerrain")
                    && DuringFade(undergroundHud, 41479) == ("map_search_throttled", null)
                    && DuringFade(undergroundHud, 41480) == ("map_confirmation_pending", null),
                    "丢弃旧裁切不重置同一位置的冲突次数，再次冲突后仍要等待 300 毫秒");
                BeforeFade(42000);
                Set(game, "FailureSince", 42200L);
                Check(DuringFade(firstHud, 43100, 501) == ("map_search_ambiguous", null)
                    && ResetIfStalled(game, 43100, false, true)
                    && DuringFade(undergroundHud, 43180) == ("map_search_throttled", null),
                    "过期冲突与裁切超时同时出现也不能提前搜索");
                Set(game, "LiveCapture", false);
                reset.Invoke(null, [game]);
                Check(Recheck(featureless, 24000, 12) == null && Get<bool>(game, "WorkerCanRetryTerrain")
                    && Recheck(undergroundHud, 24080, 12) == null && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Recheck(undergroundHud, 24100, 25) == null && Recheck(undergroundHud, 24200, 25)?.MapId == floorId,
                    "快速地形失败可在 100 毫秒后重试，仍需两帧独立匹配");
                reset.Invoke(null, [game]);
                Check(Recheck(featureless, 25000, 12) == null && Recheck(featureless, 25100, 12) == null
                    && !Get<bool>(game, "WorkerCanRetryTerrain") && Recheck(firstHud, 25200, 10) == null
                    && Get<MinimapObservation?>(game, "PendingRegion") == null,
                    "连续失败不连发快速搜索");
                Check(Recheck(undergroundHud, 25300, 10) == null
                    && Get<MinimapObservation?>(game, "PendingRegion")?.Location.MapId == floorId
                    && Recheck(undergroundHud, 25400, 10)?.MapId == floorId,
                    "过渡画面提前重试失败不推迟原定搜索，落地仍要两帧确认");
                reset.Invoke(null, [game]);
                Check(Recheck(featureless, 26000, 12) == null && Recheck(featureless, 26275, 12) == null
                    && Recheck(firstHud, 26300, 10) == null && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Recheck(firstHud, 26375, 10) == null && Recheck(firstHud, 26475, 10)?.MapId == "Teyvat",
                    "临近原定搜索时才重试失败，下一次搜索仍至少间隔100毫秒");

                reset.Invoke(null, [guide]);
                reset.Invoke(null, [game]);
                // 经过实际的多地图工作线程入口，验证相对样本不会绕过楼层和来源检查。
                Set(guide, "LiveCapture", true);
                var overlapProperty = locateScene.ReturnType.GetProperty("Overlap")!;
                var terrain = MinimapOverlap.Read(firstHud, new(0, 0, firstHud.Width, firstHud.Height))!;
                (string State, MinimapOverlap? View) LiveSample(MapAtlasSet set, Cv.Mat frame, long clock, bool paired = false)
                {
                    var result = locateScene.Invoke(null, [guide, Get<int>(guide, "Revision"), frame, set,
                        false, false, false, clock, paired ? terrain : null, freshAge])!;
                    return ((string)sceneState.GetValue(result)!, (MinimapOverlap?)overlapProperty.GetValue(result));
                }
                var start = Environment.TickCount64;
                var missing = LiveSample(shared, firstHud, start);
                var nextView = LiveSample(shared, shiftedHud, start + 80);
                Check(missing is ("map_not_matched", not null) && nextView is ("map_search_throttled", not null)
                    && missing.View.ProjectTo(nextView.View) is { } point
                    && point.X < nextView.View.View.Position.X - 4 && Get<long?>(guide, "WorkerLocationTime") == null,
                    "未收录地形和节流帧分别提取新地形，能复原相对移动且不写绝对历史");
                Check(LiveSample(shared, blank, start + 90).View == null
                    && Get<object?>(guide, "WorkerOverlap") == null,
                    "节流中遇到载入画面，立即丢弃相对投影的裁切");
                reset.Invoke(null, [guide]);
                var follow = start + 1200;
                Check(LiveSample(shared, firstHud, follow) is ("map_not_matched", not null)
                    && LiveSample(shared, shiftedHud, follow + 320, true) is ("map_overlap_tracked", not null)
                    && LiveSample(shared, firstHud, follow + 880, true) is ("map_overlap_tracked", not null)
                    && Get<long?>(guide, "LastMapSearch") == follow && Get<long?>(guide, "WorkerLocationTime") == null
                    && LiveSample(shared, shiftedHud, follow + 900, true) is ("map_not_matched", not null)
                    && Get<long?>(guide, "LastMapSearch") == follow + 900,
                    "两路对齐后短时复查本帧地形，900毫秒到期强制重查底图，未写绝对位置");
                Check(LiveSample(shared, undergroundHud, follow + 1250, true) == ("map_confirmation_pending", null)
                    && Get<object?>(guide, "WorkerOverlap") == null
                    && LiveSample(shared, undergroundHud, follow + 1350, true) == ("map_confirmed", null),
                    "相对跟随中传送到有底图的楼层，当帧退出相对模式，两次独立匹配后才恢复绝对位置");
                reset.Invoke(null, [guide]);
                Check(LiveSample(shared, firstHud, follow + 1600).View != null
                    && LiveSample(shared, blank, follow + 1680, true).View == null
                    && Get<object?>(guide, "WorkerOverlap") == null,
                    "相对跟随期间黑屏不沿用上一张截图");
                reset.Invoke(null, [guide]);
                Check(LiveSample(shared, firstHud, follow + 1800).View != null
                    && LiveSample(shared, shiftedHud, follow + 2120) is ("map_not_matched", not null),
                    "只有一侧失去底图时不能推迟正常全图搜索");
                reset.Invoke(null, [guide]);
                Check(LiveSample(shared, shiftedHud, follow + 2200, true) is ("map_not_matched", not null),
                    "画面来源改变即使地形相同也要先重搜底图");
                reset.Invoke(null, [guide]);
                var slow = locateScene.Invoke(null, [guide, Get<int>(guide, "Revision"), firstHud, shared,
                    false, false, false, follow + 2500, null, freshAge])!;
                Check(overlapProperty.GetValue(slow) != null
                    && overlapProperty.GetValue(delivery.Invoke(null, [guide, slow, 510L, 500])) == null
                    && LiveSample(shared, shiftedHud, follow + 3020) is ("map_overlap_tracked", not null)
                    && LiveSample(shared, firstHud, follow + 3110) is ("map_overlap_tracked", not null)
                    && LiveSample(shared, firstHud, follow + 3310) is ("map_not_matched", not null),
                    "过期的相对样本不显示，慢搜索完成后只用300毫秒复查新画面，未配对时继续正常搜索");
                reset.Invoke(null, [guide]);
                var slowStamp = follow + 3500;
                var stale = locateScene.Invoke(null, [guide, Get<int>(guide, "Revision"), firstHud, shared,
                    false, false, false, slowStamp, null, (Func<long>)(() => 1300L)])!;
                bool Handoff(long stamp, long age) => (bool)hasPending.Invoke(null, [guide, stale, stamp, stamp + age])!;
                Check(overlapProperty.GetValue(stale) == null && Handoff(slowStamp, 1300)
                    && !Handoff(slowStamp + 1, 1300) && !Handoff(slowStamp, 1800)
                    && LiveSample(shared, shiftedHud, slowStamp + 1300) is ("map_overlap_tracked", not null)
                    && LiveSample(shared, firstHud, slowStamp + 1800, true) is ("map_not_matched", not null)
                    && Get<long?>(guide, "WorkerLocationTime") == null,
                    "完整慢搜索只给新图留下短时地形，原图不显示，换帧不续期，达到1.8秒重查底图");
                reset.Invoke(null, [guide]);
                start = Math.Max(follow + 3400, Environment.TickCount64);
                var waitingForLayer = LiveSample(shared, undergroundHud, start + 300);
                var coolingDown = LiveSample(shared, firstHud, start + 380);
                var absoluteLayer = LiveSample(shared, undergroundHud, start + 400);
                var justLost = LiveSample(shared, firstHud, start + 800);
                Check(waitingForLayer == ("map_confirmation_pending", null) && coolingDown.View == null
                    && absoluteLayer == ("map_confirmed", null) && justLost.View == null,
                    $"待确认、已确认或刚刚丢失绝对位置时都不给相对样本（{waitingForLayer.State}、{coolingDown.State}、{absoluteLayer.State}、{justLost.State}）");
                reset.Invoke(null, [guide]);
                using var duplicate = new MapAtlasSet(sceneDirectory, [maps[1], maps[1] with { Id = lowerId }]);
                Check(LiveSample(duplicate, undergroundHud, start + 900) == ("map_search_ambiguous", null)
                    && LiveSample(duplicate, undergroundHud, start + 980).View == null,
                    "相同楼层纹理产生冲突后，当前帧和节流帧都不能相对投影");
                reset.Invoke(null, [guide]);
                Set(guide, "LiveCapture", false);
                var overlapType = windowType.GetNestedType("OverlapFrame", BindingFlags.NonPublic)!;
                var confirmRelative = windowType.GetMethod("ConfirmOverlap", methods)!;
                var overlapAllowed = windowType.GetMethod("CanUseOverlap", methods)!;
                object Frame(object lane, long stamp) => Activator.CreateInstance(overlapType,
                    [terrain, Get<int>(lane, "Revision"), stamp, 12d, System.Drawing.Rectangle.Empty])!;
                object? Overlap(object? previous, long g, long p, double? dx = 0) =>
                    confirmRelative.Invoke(null, [previous, Frame(guide, g), Frame(game, p),
                        dx is { } step ? new MapPoint(terrain.View.Position.X + step, terrain.View.Position.Y) : null]);
                static bool Confirmed(object? fix) => fix?.GetType().GetProperty("Confirmed")?.GetValue(fix) is true;
                var waiting = Overlap(null, 100, 100);
                var oneSide = Overlap(waiting, 100, 180);
                var ready = Overlap(oneSide, 200, 180);
                Check(!Confirmed(waiting) && !Confirmed(oneSide) && Confirmed(ready),
                    "相对投影要求两侧各自取得第二张画面，单侧重复采集不能确认");
                Check(Overlap(ready, 300, 300, null) == null && !Confirmed(Overlap(ready, 300, 300, 35))
                    && !Confirmed(Overlap(ready, 900, 901)),
                    "地形分离、相对位置跳变或旧帧超时都不能沿用上次相对投影");
                bool CanOverlap(long now, double time) =>
                    (bool)overlapAllowed.Invoke(null, [guide, game, now, time, 1d])!;
                Set(guide, "Overlap", Frame(guide, 1000));
                Set(game, "Overlap", Frame(game, 1200));
                Check(CanOverlap(1600, 12) && !CanOverlap(1701, 12) && !CanOverlap(1600, 14),
                    "相对位置也检查游戏图龄与攻略视频时间");
                Set(guide, "Position", location);
                Check(!CanOverlap(1600, 12), "已有可用底图坐标时不能用相对位置绕过楼层检查");
                reset.Invoke(null, [guide]);
                Check(!CanOverlap(1600, 12) && !Confirmed(Overlap(ready, 300, 300)),
                    "切换来源清除相对位置和跨画面确认");
                reset.Invoke(null, [game]);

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

                var deferCrop = windowType.GetMethod("DeferGuideCrop", methods)!;
                bool WaitForCrop(object lane, int width, long time) =>
                    (bool)deferCrop.Invoke(null, [lane, new Cv.Size(1280, 720), new Cv.Rect(40, 16, width, width), time])!;
                Check(WaitForCrop(guide, 142, 1000) && WaitForCrop(guide, 142, 1799)
                    && !WaitForCrop(guide, 142, 1800) && !WaitForCrop(game, 142, 1000),
                    "只有原尺寸攻略短暂保留完整画面，重复复核不推迟 800 毫秒的截止时间");
                var widen = locateScene.ReturnType.GetProperty("WidenSearch")!;
                bool LostArrow(object lane, long time, bool automatic)
                {
                    var result = locateScene.Invoke(null, [lane, Get<int>(lane, "Revision"), blank, atlasSet,
                        automatic, automatic, false, time, null, freshAge])!;
                    return observation.GetValue(result) == null && (bool)widen.GetValue(result)!;
                }
                Check(!LostArrow(guide, alternatingStart + 2600, true)
                    && LostArrow(guide, alternatingStart + 2700, true),
                    "攻略已锁定的裁切丢失箭头时先重试，连续丢失才请求完整画面");
                resetSearch.Invoke(null, [guide]);
                Check(!WaitForCrop(guide, 376, 2000) && WaitForCrop(guide, 142, 2000)
                    && SceneSample(undergroundHud, alternatingStart + 2800) == ("map_confirmation_pending", null)
                    && SceneSample(undergroundHud, alternatingStart + 2900) == ("map_confirmed", floorId),
                    "放大的攻略可直接锁区，切镜头后新图层仍须两次确认");
                Check(!LostArrow(guide, alternatingStart + 3300, false)
                    && !LostArrow(guide, alternatingStart + 3400, false),
                    "手动攻略选区丢失箭头时不要求改回完整画面");

                reset.Invoke(null, [game]);
                Set(game, "LiveCapture", true);
                const long cropStart = 50000;
                Check(Recheck(firstHud, cropStart, 10) == null && Recheck(firstHud, cropStart + 80, 10)?.MapId == "Teyvat"
                    && !LostArrow(game, cropStart + 500, true) && LostArrow(game, cropStart + 600, true)
                    && Get<long?>(game, "LastMapSearch") == cropStart + 80,
                    "自动游戏选区连续丢失箭头时请求整窗，不把找不到箭头的一帧算作底图搜索");
                resetSearch.Invoke(null, [game]);
                Check(Recheck(undergroundHud, cropStart + 680, 10) == null
                    && Recheck(undergroundHud, cropStart + 760, 10)?.MapId == floorId
                    && !LostArrow(game, cropStart + 1200, false) && !LostArrow(game, cropStart + 1300, false),
                    "退回整窗后旧坐标不能替新层确认，手动游戏选区失锁不要求扩区");
                reset.Invoke(null, [game]);
                using var narrow = new Cv.Mat(blank, new Cv.Rect(0, 0, 96, 96));
                var lost = locateScene.Invoke(null, [game, Get<int>(game, "Revision"), narrow, atlasSet,
                    true, true, false, cropStart + 1500, null, freshAge])!;
                Check(observation.GetValue(lost) == null && (bool)widen.GetValue(lost)!
                    && (string)sceneState.GetValue(lost)! == "map_recheck_region" && Get<long?>(game, "LastMapSearch") == null,
                    "极小的自动裁切失锁时直接重新测圆，不在截断的地形上判断传送落点");
                // 旧框中的地形复核未通过后，下一张极小裁切要求退回整窗。
                // 扩区会改变修订号并清掉待确认位置，但保留最近的搜索时刻。
                bool DropTinyCrop(long at, long age, long lastSearch)
                {
                    reset.Invoke(null, [game]);
                    if (Recheck(firstHud, at - 400, 10) != null || Recheck(firstHud, at - 320, 10)?.MapId != "Teyvat")
                        return false;
                    Set(game, "WorkerHasCurrentMap", false);
                    Set(game, "LastMapSearch", lastSearch);
                    var result = core.Invoke(null, [game, Get<int>(game, "Revision"), narrow, atlasSet,
                        true, true, false, at, (Func<long>)(() => age)])!;
                    return observation.GetValue(result) == null && (bool)widen.GetValue(result)!
                        && (string)sceneState.GetValue(result)! == "map_recheck_region";
                }
                Check(DropTinyCrop(53000, 15, 52900) && Get<MinimapObservation?>(game, "PendingRegion") == null,
                    "复核失败的小窗退回整窗，旧框地形不能作为落点");
                resetSearch.Invoke(null, [game]);
                Check(Recheck(undergroundHud, 53079, 10) == null && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Recheck(undergroundHud, 53080, 10) == null && Get<MinimapObservation?>(game, "PendingRegion") != null
                    && Recheck(undergroundHud, 53160, 10)?.MapId == floorId,
                    "退回整窗后下一拍即可搜索，仍需两张独立新图确认目标层");
                Check(DropTinyCrop(54000, 501, 53900) && Get<long?>(game, "LastMapSearch") == 53900
                    && DropTinyCrop(55000, 10, 54750) && Get<long?>(game, "LastMapSearch") == 54750,
                    "过期裁切不能提前搜索，原本更早可搜的整窗也不会被推迟");
                // 水平镜像保留箭身与地形细节，但两张底图都不能解出它的位置。
                using var normalCrop = new Cv.Mat(firstHud, new Cv.Rect(56, 50, 140, 140));
                using var changedCrop = new Cv.Mat();
                Cv.Cv2.Flip(normalCrop, changedCrop, Cv.FlipMode.X);
                bool RecheckCrop(bool automatic, long stamp)
                {
                    var result = core.Invoke(null, [game, Get<int>(game, "Revision"), changedCrop, atlasSet,
                        automatic, automatic, false, stamp, (Func<long>)(() => 10L)])!;
                    return (bool)widen.GetValue(result)!;
                }
                reset.Invoke(null, [game]);
                Check(Recheck(normalCrop, 52000, 12) == null && Recheck(normalCrop, 52080, 12)?.MapId == "Teyvat"
                    && !RecheckCrop(true, 52600) && RecheckCrop(true, 52680)
                    && Get<MinimapObservation?>(game, "PendingRegion") == null,
                    "旧游戏选区仍有箭头但连续失锁且放大搜索失败时要求重新测圆，不产生候选");
                resetSearch.Invoke(null, [game]);
                Check(Recheck(undergroundHud, 52759, 10) == null && Get<MinimapObservation?>(game, "PendingRegion") == null
                    && Recheck(undergroundHud, 52760, 10) == null && Recheck(undergroundHud, 52840, 10)?.MapId == floorId,
                    "重新测圆至少间隔一拍，新落点仍要两张新图才能替换原楼层");
                reset.Invoke(null, [game]);
                Check(Recheck(normalCrop, 53000, 12) == null && Recheck(normalCrop, 53080, 12)?.MapId == "Teyvat"
                    && !RecheckCrop(false, 53600) && !RecheckCrop(false, 53680),
                    "手动选区失去地形时不自动改为整窗采集");
                Set(game, "LiveCapture", false);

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
            CheckStatusPanels(Check);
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

    private static void CheckStatusPanels(Action<bool, string> check)
    {
        // 加载正式控件资源，但不显示窗口、注册热键或初始化浏览器。
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("OnStartup", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(object), typeof(StartupEventArgs)], null)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var profile = Directory.CreateTempSubdirectory("GuideMate-map-status-");
        MainWindow? window = null;
        try
        {
            window = new MainWindow(profile.FullName, isolated: true);
            var tabs = Program.Field<Controls.TabControl>(window, "_sidebar");
            var follow = (Controls.StackPanel)((Controls.ScrollViewer)((Controls.TabItem)tabs.Items[0]).Content).Content;
            var button = Program.Field<List<Controls.Button>>(window, "_mapTrackingButtons").Single(b => b.Parent == follow);
            var status = (Controls.TextBlock)follow.Children[follow.Children.IndexOf(button) + 1];
            var visual = Program.Field<Controls.TextBlock>(window, "_mapStatus");
            check(status.Text == "地图跟随未启动" && status.TextWrapping == TextWrapping.Wrap,
                "跟随页在启动按钮下显示可换行的初始地图状态");
            visual.Text = "正在建立底图特征…";
            check(status.Text == visual.Text, "未打开视觉页时同步显示建库进度");
            tabs.SelectedIndex = 1;
            visual.Text = "提瓦特地表\n攻略 (123, 456) · 玩家 (789, 101)";
            tabs.SelectedIndex = 0;
            check(status.Text == visual.Text, "切换页面后跟随页保留完整的多行定位结果");
            Program.Invoke(window, "StopMapTracking");
            check(status.Text == "地图跟随已停止。", "停止后同步清除上次定位结果");
        }
        finally
        {
            window?.Close();
            app.Shutdown();
            profile.Delete(recursive: true);
        }
    }
}
