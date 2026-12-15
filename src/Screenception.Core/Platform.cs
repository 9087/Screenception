using System.Runtime.InteropServices;

namespace Screenception.Core;

/// <summary>Windows 显示设备枚举（用于识别虚拟屏 + 找它的设备名）。</summary>
public sealed record DisplayDeviceInfo(string DeviceName, string AdapterString, string MonitorString, int AdapterStateFlags = 0, int MonitorStateFlags = 0)
{
    public bool IsVirtual => IsVirtualMonitor(MonitorString) || IsVirtualMonitor(AdapterString);
    /// <summary>适配器与显示器都标记为 active（DISPLAY_DEVICE_ACTIVE 0x1）才算真正在用的显示器；历史 ghost 节点不算。</summary>
    public bool IsActive => (AdapterStateFlags & 0x1) != 0 && (MonitorStateFlags & 0x1) != 0;

    public static bool IsVirtualMonitor(string? s) =>
        !string.IsNullOrEmpty(s) &&
        (s.Contains("VDD", StringComparison.OrdinalIgnoreCase) ||
         s.Contains("MTT", StringComparison.OrdinalIgnoreCase) ||
         s.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase) ||
         s.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
         s.Contains("PSCC", StringComparison.OrdinalIgnoreCase) ||
         s.Contains("虚拟显示", StringComparison.OrdinalIgnoreCase));
}

public static class DisplayDevices
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    public static IReadOnlyList<DisplayDeviceInfo> Enumerate()
    {
        var list = new List<DisplayDeviceInfo>();
        for (uint i = 0; ; i++)
        {
            var dd = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>(), DeviceName = "", DeviceString = "", DeviceId = "", DeviceKey = "" };
            if (!EnumDisplayDevices(null, i, ref dd, 0))
            {
                break;
            }

            var adapterName = dd.DeviceName;
            var adapterString = dd.DeviceString ?? "";
            var monitor = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>(), DeviceName = "", DeviceString = "", DeviceId = "", DeviceKey = "" };
            var monitorString = "";
            if (!string.IsNullOrEmpty(adapterName) && EnumDisplayDevices(adapterName, 0, ref monitor, 0))
            {
                monitorString = monitor.DeviceString ?? "";
            }

            list.Add(new DisplayDeviceInfo(adapterName, adapterString, monitorString, dd.StateFlags, monitor.StateFlags));
        }

        return list;
    }

    public static DisplayDeviceInfo? FindVirtual() =>
        Enumerate().FirstOrDefault(d => d.IsVirtual && d.DeviceName.StartsWith(@"\\.\", StringComparison.Ordinal));
}

/// <summary>枚举 / 切换某个显示器的分辨率（虚拟屏分辨率联动用）。</summary>
public static class DisplayModes
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion;
        public short DriverVersion;
        public short Size;
        public short DriverExtra;
        public int Fields;
        public int PositionX;
        public int PositionY;
        public int DisplayOrientation;
        public int DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel;
        public int PelsWidth;
        public int PelsHeight;
        public int DisplayFlags;
        public int DisplayFrequency;
        public int IcmMethod;
        public int IcmIntent;
        public int MediaType;
        public int DitherType;
        public int Reserved1;
        public int Reserved2;
        public int PanningWidth;
        public int PanningHeight;
    }

    private const int EnumCurrentSettings = -1;
    private const int DmPelsWidth = 0x00080000;
    private const int DmPelsHeight = 0x00100000;
    private const int DmDisplayFrequency = 0x00400000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DevMode devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? deviceName, ref DevMode devMode, IntPtr hwnd, uint flags, IntPtr param);

    public static IReadOnlyList<DisplayMode> GetModes(string deviceName)
    {
        var modes = new List<DisplayMode>();
        var seen = new HashSet<(int, int, int)>();
        for (var i = 0; i < 400; i++)
        {
            var dm = CreateDevMode();
            if (!EnumDisplaySettings(deviceName, i, ref dm))
            {
                break;
            }

            if (dm.PelsWidth <= 0 || dm.PelsHeight <= 0 || dm.DisplayFrequency <= 0)
            {
                continue;
            }

            var key = (dm.PelsWidth, dm.PelsHeight, dm.DisplayFrequency);
            if (seen.Add(key))
            {
                modes.Add(new DisplayMode(dm.PelsWidth, dm.PelsHeight, dm.DisplayFrequency));
            }
        }

        return modes;
    }

    public static DisplayMode? GetCurrent(string deviceName)
    {
        var dm = CreateDevMode();
        if (!EnumDisplaySettings(deviceName, EnumCurrentSettings, ref dm))
        {
            return null;
        }

        return new DisplayMode(dm.PelsWidth, dm.PelsHeight, dm.DisplayFrequency);
    }

    public static bool TrySet(string deviceName, DisplayMode mode)
    {
        var dm = CreateDevMode();
        dm.PelsWidth = mode.Width;
        dm.PelsHeight = mode.Height;
        dm.DisplayFrequency = mode.Refresh;
        dm.Fields = DmPelsWidth | DmPelsHeight | DmDisplayFrequency;
        var result = ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
        return result == 0;
    }

    private static DevMode CreateDevMode() => new()
    {
        DeviceName = "",
        FormName = "",
        Size = (short)Marshal.SizeOf<DevMode>(),
    };
}

public readonly record struct DisplayMode(int Width, int Height, int Refresh)
{
    public double Aspect => (double)Width / Height;

    public override string ToString() => $"{Width}x{Height}@{Refresh}";
}


