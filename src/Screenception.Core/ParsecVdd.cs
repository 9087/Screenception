using System.Runtime.InteropServices;

namespace Screenception.Core;

/// <summary>Parsec VDD 控制：Add/Remove/Update（ping）。每个显示器有独立 index。</summary>
public sealed class ParsecVdd : IDisposable
{
    private static readonly Guid AdapterGuid = new("00b41627-04c4-429e-a26e-0265cf50c8fa");
    private const uint IoctlAdd = 0x0022e004;
    private const uint IoctlRemove = 0x0022a008;
    private const uint IoctlUpdate = 0x0022a00c;
    private const uint IoctlVersion = 0x0022e010;

    private nint _handle;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData { public uint CbSize; public Guid InterfaceClassGuid; public uint Flags; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct SpDeviceInterfaceDetailDataA { public uint CbSize; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DevicePath; }

    [DllImport("setupapi.dll", CharSet = CharSet.Ansi)]
    private static extern nint SetupDiGetClassDevs(ref Guid classGuid, nint enumerator, nint hwndParent, uint flags);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiEnumDeviceInterfaces(nint devInfo, nint devInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Ansi)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(nint devInfo, ref SpDeviceInterfaceData deviceInterfaceData, ref SpDeviceInterfaceDetailDataA deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, nint deviceInfoData);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(nint devInfo);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint CreateFile(string fileName, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(nint handle, uint ioctl, byte[]? inBuffer, uint inSize, byte[]? outBuffer, uint outSize, out uint bytesReturned, nint overlapped);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    public bool IsOpen => _handle != 0 && _handle != -1;

    public static ParsecVdd? TryOpen()
    {
        var vdd = new ParsecVdd();
        return vdd.Open() ? vdd : null;
    }

    private bool Open()
    {
        var guid = AdapterGuid;
        var devInfo = SetupDiGetClassDevs(ref guid, 0, 0, 0x02 | 0x10); // PRESENT | DEVICEINTERFACE
        if (devInfo == 0 || devInfo == -1) return false;
        try
        {
            var iface = new SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
            if (!SetupDiEnumDeviceInterfaces(devInfo, 0, ref guid, 0, ref iface)) return false;
            var detail = new SpDeviceInterfaceDetailDataA { CbSize = (uint)(nint.Size == 8 ? 8 : 5), DevicePath = "" };
            if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref iface, ref detail, (uint)Marshal.SizeOf<SpDeviceInterfaceDetailDataA>() , out _, 0)) return false;
            _handle = CreateFile(detail.DevicePath, 0x80000000 | 0x40000000, 0x1 | 0x2, 0, 3, 0, 0);
            if (_handle == 0 || _handle == -1) return false;
            var version = new byte[4];
            DeviceIoControl(_handle, IoctlVersion, new byte[32], 32, version, 4, out _, 0); // 版本查询失败不影响使用
            return true;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    public int AddDisplay()
    {
        var output = new byte[4];
        if (!DeviceIoControl(_handle, IoctlAdd, new byte[32], 32, output, 4, out _, 0)) return -1;
        return BitConverter.ToInt32(output, 0);
    }

    public void RemoveDisplay(int index)
    {
        var input = new byte[32];
        BitConverter.GetBytes(index).CopyTo(input, 0);
        DeviceIoControl(_handle, IoctlRemove, input, 4, new byte[4], 4, out _, 0);
    }

    public void Update() => DeviceIoControl(_handle, IoctlUpdate, new byte[32], 32, new byte[4], 4, out _, 0);

    public void Dispose()
    {
        if (IsOpen) CloseHandle(_handle);
        _handle = 0;
    }
}





