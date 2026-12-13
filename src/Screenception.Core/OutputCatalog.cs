using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.DXGI;

namespace Screenception.Core;

/// <summary>枚举所有 DXGI 显示输出（含虚拟显示器），并解析 HMONITOR 的桌面坐标/设备名。</summary>
public static class OutputCatalog
{
    public static IReadOnlyList<DisplayOutput> Enumerate()
    {
        var list = new List<DisplayOutput>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        var index = 0;

        for (uint a = 0; ; a++)
        {
            Result ar;
            IDXGIAdapter1? adapter;
            try
            {
                ar = factory.EnumAdapters1(a, out adapter);
            }
            catch (Exception)
            {
                break;
            }

            if (ar.Failure || adapter is null)
            {
                break;
            }

            try
            {
                string adapterName;
                try
                {
                    adapterName = adapter.Description1.Description?.TrimEnd('\0') ?? "?";
                }
                catch
                {
                    adapterName = "?";
                }

                for (uint o = 0; ; o++)
                {
                    Result or;
                    IDXGIOutput? output;
                    try
                    {
                        or = adapter.EnumOutputs(o, out output);
                    }
                    catch
                    {
                        break;
                    }

                    if (or.Failure || output is null)
                    {
                        break;
                    }

                    try
                    {
                        var od = output.Description;
                        var monitor = od.Monitor;
                        var mi = TryGetMonitorInfo(monitor, out var info)
                            ? info
                            : new SimpleMonitorInfo(0, 0, 0, 0, (od.DeviceName ?? "?").TrimEnd('\0'));

                        var rect = new DisplayRect(mi.Left, mi.Top, mi.Right, mi.Bottom);
                        var primary = rect.Contains(0, 0) || (rect.Left == 0 && rect.Top == 0);

                        list.Add(new DisplayOutput(
                            index++,
                            (int)a,
                            (int)o,
                            adapterName,
                            mi.Device,
                            monitor,
                            rect,
                            (bool)od.AttachedToDesktop,
                            primary));
                    }
                    finally
                    {
                        output.Dispose();
                    }
                }
            }
            finally
            {
                adapter.Dispose();
            }
        }

        return list;
    }

    public static DisplayOutput? Find(IReadOnlyList<DisplayOutput> outputs, int index) =>
        outputs.FirstOrDefault(o => o.Index == index);

    public static DisplayOutput? FindByDeviceName(IReadOnlyList<DisplayOutput> outputs, string deviceName) =>
        outputs.FirstOrDefault(o =>
            string.Equals(o.DeviceName.TrimEnd('\0'), deviceName.TrimEnd('\0'), StringComparison.OrdinalIgnoreCase));

    // ---------------------------------------------------------------- Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfoEx lpmi);

    private readonly record struct SimpleMonitorInfo(int Left, int Top, int Right, int Bottom, string Device);

    private static bool TryGetMonitorInfo(nint monitor, out SimpleMonitorInfo info)
    {
        info = default;
        if (monitor == nint.Zero)
        {
            return false;
        }

        var mi = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>(), Device = string.Empty };
        if (!GetMonitorInfo(monitor, ref mi))
        {
            return false;
        }

        info = new SimpleMonitorInfo(
            mi.Monitor.Left,
            mi.Monitor.Top,
            mi.Monitor.Right,
            mi.Monitor.Bottom,
            mi.Device ?? string.Empty);
        return true;
    }
}
