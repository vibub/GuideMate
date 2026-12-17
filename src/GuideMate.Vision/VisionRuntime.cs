using OpenCvSharp;

namespace GuideMate.Vision;

public static class VisionRuntime
{
    // OpenCV 的线程数是进程级设置。只在主进程入口配置一次，不能在两路识别中动态切换。
    // 画面和候选地图已经并发，避免每次提取地标时再次用满整机核心。
    public static void ConfigureWorkers() => Cv2.SetNumThreads(Environment.ProcessorCount >= 6 ? 2 : 1);
}
