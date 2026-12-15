using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GuideMate.App;
using GuideMate.Core;
using Brushes = System.Windows.Media.Brushes;

internal static class MapOverlaySpecs
{
    public static void Run()
    {
        var checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("FAILED: " + label);
            Console.WriteLine("PASS map window: " + label); checks++;
        }
        var type = typeof(MainWindow).Assembly.GetType("GuideMate.App.MapMarkerWindow")!;
        var background = new Window { Title = "随引隔离地图浮层测试", WindowStyle = WindowStyle.None,
            Left = 100, Top = 100, Width = 400, Height = 300, Background = Brushes.Magenta, Topmost = true };
        Window? marker = null;
        try
        {
            background.Show(); background.Activate(); Pump();
            var foreground = GetForegroundWindow();
            marker = (Window)Activator.CreateInstance(type)!;
            var bounds = new System.Drawing.Rectangle(150, 150, 200, 200);
            var update = type.GetMethod("Update")!;
            var location = new MapLocation(1, 0, 0, 0, 200, 200, 1);
            void Update(System.Drawing.Rectangle placement, MapPoint target) => update.Invoke(marker, [placement, location, target]);
            Update(bounds, new(100, 100));
            Pump();
            var canvas = (Canvas)marker.Content;
            Check(canvas.Children.Count == 1 && canvas.Children[0] is System.Windows.Shapes.Ellipse, "只显示一个小圆点，无文字标签");
            var dot = canvas.Children[0];
            var handle = new WindowInteropHelper(marker).Handle;
            var source = HwndSource.FromHwnd(handle)!;
            var nativePlacementChanges = 0;
            nint CountPlacement(nint window, int message, nint wParam, nint lParam, ref bool handled)
            {
                const int windowPositionChanging = 0x0046;
                if (message == windowPositionChanging) nativePlacementChanges++;
                return 0;
            }
            source.AddHook(CountPlacement);
            var previousX = Canvas.GetLeft(dot);
            try { Update(bounds, new(600, 600)); }
            finally { source.RemoveHook(CountPlacement); }
            Check(canvas.Children.Count == 1 && ReferenceEquals(dot, canvas.Children[0]), "越界仍复用圆点，不重建控件或显示箭头");
            Check(Canvas.GetLeft(dot) > previousX && nativePlacementChanges == 0, "小地图边界相同时更新标记位置，保持原生浮层位置");
            bool IsPlacedAt(System.Drawing.Rectangle placement) =>
                GetWindowRect(handle, out var rectangle) && rectangle.Left == placement.Left && rectangle.Top == placement.Top
                && rectangle.Right == placement.Right && rectangle.Bottom == placement.Bottom;
            Check(GetForegroundWindow() == foreground, "显示标记不抢走前台窗口");
            var style = GetWindowLongPtr(handle, -20).ToInt64();
            Check((style & 0x08000020) == 0x08000020, "设置鼠标穿透与禁止激活样式");
            Check(GetWindowDisplayAffinity(handle, out var affinity) && affinity == 0x11, "启用浮层截图排除");
            Check(IsPlacedAt(bounds), "使用物理屏幕坐标放置地图浮层");
            using var pixel = new System.Drawing.Bitmap(1, 1);
            using (var graphics = System.Drawing.Graphics.FromImage(pixel))
                graphics.CopyFromScreen(250, 250, 0, 0, new System.Drawing.Size(1, 1));
            var color = pixel.GetPixel(0, 0);
            Check(color.R > 240 && color.G < 20 && color.B > 240, "桌面截图获取底层画面，不包含青色攻略标记");
            var moved = new System.Drawing.Rectangle(185, 170, 180, 160);
            Update(moved, new(100, 100));
            Pump();
            Check(IsPlacedAt(moved), "小地图边界改变时重设浮层的物理位置和尺寸");
            marker.Hide(); Pump(); Check(!IsWindowVisible(handle), "停止后原生浮层隐藏");
            // 模拟隐藏期间窗口位置被系统调整，显示时应重新应用同一小地图边界。
            const uint noZOrderOrActivation = 0x0014;
            Check(SetWindowPos(handle, 0, bounds.Left, bounds.Top, bounds.Width, bounds.Height, noZOrderOrActivation)
                && IsPlacedAt(bounds), "隐藏时可移动测试浮层");
            Update(moved, new(100, 100));
            Pump();
            Check(IsWindowVisible(handle) && IsPlacedAt(moved) && GetForegroundWindow() == foreground, "重新显示时恢复地图边界且不抢焦点");
            var setHeading = type.GetMethod("SetHeading")!;
            setHeading.Invoke(marker, [42d, location]);
            Update(moved, new(100, 100));
            Check(canvas.Children[0] is System.Windows.Shapes.Polygon, "有可靠朝向时显示箭头");
            // 192 像素归一图比这张游戏截图大。投回物理像素时还要计入偏离裁切中心的箭心和 DPI。
            var view = new MapLocation(1.5, 0, .25, .25, 128, 128, 1) { PlayerPixel = new(61, 66) };
            var hud = new System.Drawing.Rectangle(200, 210, 128, 128);
            setHeading.Invoke(marker, [null, view]);
            update.Invoke(marker, [hud, view, new MapPoint(view.Position.X + 24, view.Position.Y - 15)]);
            Pump();
            var dpi = VisualTreeHelper.GetDpi(marker);
            Check(ReferenceEquals(canvas.Children[0], dot) && IsPlacedAt(hud)
                && Math.Abs((Canvas.GetLeft(dot) + 5) * dpi.DpiScaleX - 77) < .1
                && Math.Abs((Canvas.GetTop(dot) + 5) * dpi.DpiScaleY - 56) < .1,
                "相对定位清掉旧箭头，圆点按游戏截图实际像素和箭心落位");
            Console.WriteLine($"PASS {checks} isolated desktop map overlay checks; not a Genshin or physical-input test");
        }
        finally { marker?.Close(); background.Close(); }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; }; timer.Start(); Dispatcher.PushFrame(frame);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
}
