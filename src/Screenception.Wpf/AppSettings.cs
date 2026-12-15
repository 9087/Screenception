using System.Text.Json;

namespace Screenception.Desktop;

public sealed class AppSettings
{
    public int WindowX { get; set; } = 120;
    public int WindowY { get; set; } = 60;
    public int WindowWidth { get; set; } = 1000;
    public int WindowHeight { get; set; } = 700;
    /// <summary>WindowX/Y/Width/Height 是否为 Win32 物理像素矩形（PerMonitorV2 下跨 DPI 恢复更可靠）。</summary>
    public bool WindowRectInPixels { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = true;
    public bool PixelPerfect { get; set; } = true;
    /// <summary>全局双击 Ctrl 在窗口 client area 与虚拟屏之间跳转光标。</summary>
    public bool DoubleTapCtrlJump { get; set; } = true;
    /// <summary>双击 client area 最小化窗口。</summary>
    public bool DoubleClickMinimize { get; set; } = true;

    private static string PathFile => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Screenception", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (System.IO.File.Exists(PathFile))
            {
                return JsonSerializer.Deserialize<AppSettings>(System.IO.File.ReadAllText(PathFile)) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(PathFile)!;
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(PathFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}





