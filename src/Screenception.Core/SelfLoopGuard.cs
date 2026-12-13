using System.Runtime.InteropServices;

namespace Screenception.Core;

/// <summary>
/// 「套娃」守卫：判断 viewer 窗口是否落在它自己正在显示的那块显示器上（自捕获回环）。
/// 命中时必须立即停止捕获/呈现，否则会形成 Video Feedback 无限镜。
/// </summary>
public static class SelfLoopGuard
{
    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    public static bool IsWindowOnMonitor(nint windowHandle, nint monitorHandle)
    {
        if (windowHandle == nint.Zero || monitorHandle == nint.Zero)
        {
            return false;
        }

        return MonitorFromWindow(windowHandle, MonitorDefaultToNearest) == monitorHandle;
    }

    /// <summary>窗口矩形覆盖到被捕获显示器的面积比例（0~1），用于做分级告警。</summary>
    public static double OverlapRatio(DisplayOutput output, int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0 || output.Width <= 0 || output.Height <= 0)
        {
            return 0;
        }

        var x0 = Math.Max(left, output.DesktopBounds.Left);
        var y0 = Math.Max(top, output.DesktopBounds.Top);
        var x1 = Math.Min(left + width, output.DesktopBounds.Right);
        var y1 = Math.Min(top + height, output.DesktopBounds.Bottom);
        var iw = Math.Max(0, x1 - x0);
        var ih = Math.Max(0, y1 - y0);
        return (double)iw * ih / ((double)width * height);
    }
}
