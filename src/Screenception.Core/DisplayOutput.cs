namespace Screenception.Core;

/// <summary>虚拟桌面坐标系的矩形（物理像素）。</summary>
public readonly record struct DisplayRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>一个可捕获的显示输出（DXGI output + 对应 HMONITOR）。</summary>
public sealed record DisplayOutput(
    int Index,
    int AdapterIndex,
    int OutputIndex,
    string AdapterName,
    string DeviceName,
    nint MonitorHandle,
    DisplayRect DesktopBounds,
    bool AttachedToDesktop,
    bool IsPrimary)
{
    public int Width => DesktopBounds.Width;
    public int Height => DesktopBounds.Height;
    public string ShortName => DeviceName.TrimEnd('\0');

    public override string ToString() =>
        $"[{Index}] {ShortName} {Width}x{Height} @({DesktopBounds.Left},{DesktopBounds.Top})" +
        $"{(IsPrimary ? " PRIMARY" : "")} | monitor=0x{MonitorHandle.ToInt64():X} | {AdapterName}";
}
