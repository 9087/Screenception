using System.Runtime.InteropServices;
using System.Text;
using static Native;

var sb = new StringBuilder();
void L(string s) => sb.AppendLine(s);
var adapterGuid = new Guid("00b41627-04c4-429e-a26e-0265cf50c8fa");
var displayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");

L($"=== enumerate interfaces of adapter GUID {adapterGuid} ===");
var info = SetupDiGetClassDevs(ref adapterGuid, 0, 0, 0x12); // PRESENT|DEVICEINTERFACE
L($"devInfo=0x{info:X} err={Marshal.GetLastWin32Error()}");
for (uint i = 0; i < 8; i++)
{
    var ifc = new SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
    if (!SetupDiEnumDeviceInterfaces(info, 0, ref adapterGuid, i, ref ifc))
    {
        L($"enum stop at {i} err={Marshal.GetLastWin32Error()}");
        break;
    }
    var detail = new SpDeviceInterfaceDetailData { CbSize = (uint)(IntPtr.Size == 8 ? 8 : 5) };
    var detailBuf = Marshal.AllocHGlobal(1024);
    try
    {
        Marshal.WriteInt32(detailBuf, (int)detail.CbSize);
        var ok = SetupDiGetDeviceInterfaceDetail(info, ref ifc, detailBuf, 1024, out var req, 0);
        var path = ok ? Marshal.PtrToStringAnsi(detailBuf + 4) : "";
        L($"iface[{i}] ok={ok} path='{path}' req={req} err={Marshal.GetLastWin32Error()}");
        if (ok && !string.IsNullOrEmpty(path))
        {
            var h = CreateFile(path, 0xC0000000, 3, 0, 3, 0, 0);
            L($"   CreateFile handle=0x{h:X} err={Marshal.GetLastWin32Error()}");
            if (h != -1 && h != 0)
            {
                void Test(string name, uint code, uint inSize, int outSize)
                {
                    var outBuf = new byte[Math.Max(4, outSize)];
                    var ok = DeviceIoControl(h, code, new byte[32], inSize, outBuf, (uint)outBuf.Length, out var br, 0);
                    L($"   TEST {name} in={inSize} out={outBuf.Length} ok={ok} err={Marshal.GetLastWin32Error()} br={br} val={(ok && outBuf.Length >= 4 ? BitConverter.ToInt32(outBuf, 0) : -1)}");
                }
                Test("VERSION0", 0x0022e010, 0, 4);
                Test("VERSION32", 0x0022e010, 32, 4);
                Test("UPDATE0", 0x0022a00c, 0, 4);
                Test("UPDATE32", 0x0022a00c, 32, 4);
                Test("ADD0", 0x0022e004, 0, 4);
                Test("ADD32", 0x0022e004, 32, 4);
                Test("ADD32o8", 0x0022e004, 32, 8);
            }
            {
                var buf = new byte[4];
                var iok = DeviceIoControl(h, 0x0022e010, null, 0, buf, 4, out var br, 0);
                L($"   VERSION ioctl ok={iok} bytes={br} ver={BitConverter.ToInt32(buf, 0)} err={Marshal.GetLastWin32Error()}");
                CloseHandle(h);
            }
        }
    }
    finally { Marshal.FreeHGlobal(detailBuf); }
}
L("=== display class devices ===");
var cls = SetupDiGetClassDevs(ref displayClass, 0, 0, 0x02);
for (uint i = 0; i < 16; i++)
{
    var data = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
    if (!SetupDiEnumDeviceInfo(cls, i, ref data)) break;
    var id = new StringBuilder(256);
    SetupDiGetDeviceInstanceId(cls, ref data, id, 256, out _);
    L($"dev[{i}] {id}");
    var ifc = new SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
    if (SetupDiEnumDeviceInterfaces(cls, ref data, ref adapterGuid, 0, ref ifc))
    {
        var detailBuf = Marshal.AllocHGlobal(1024);
        Marshal.WriteInt32(detailBuf, (IntPtr.Size == 8 ? 8 : 5));
        if (SetupDiGetDeviceInterfaceDetail(cls, ref ifc, detailBuf, 1024, out _, 0))
            L($"   iface path='{Marshal.PtrToStringAnsi(detailBuf + 4)}'");
        Marshal.FreeHGlobal(detailBuf);
    }
}
var logPath = Path.Combine(Path.GetTempPath(), "parsec-probe.log");
File.WriteAllText(logPath, sb.ToString());
Console.WriteLine(sb.ToString());

public static class Native
{
[StructLayout(LayoutKind.Sequential)]
public struct SpDeviceInterfaceData { public uint CbSize; public Guid InterfaceClassGuid; public uint Flags; public IntPtr Reserved; }
[StructLayout(LayoutKind.Sequential)]
public struct SpDeviceInterfaceDetailData { public uint CbSize; }
[StructLayout(LayoutKind.Sequential)]
public struct SpDevInfoData { public uint CbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
[DllImport("setupapi.dll", CharSet = CharSet.Ansi)] public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);
[DllImport("setupapi.dll")] public static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, IntPtr devInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);
[DllImport("setupapi.dll")] public static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, ref SpDevInfoData devInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);
[DllImport("setupapi.dll", CharSet = CharSet.Ansi)] public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr devInfo, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint size, out uint requiredSize, IntPtr deviceInfoData);
[DllImport("setupapi.dll")] public static extern bool SetupDiEnumDeviceInfo(IntPtr devInfo, uint memberIndex, ref SpDevInfoData deviceInfoData);
[DllImport("setupapi.dll", CharSet = CharSet.Unicode)] public static extern bool SetupDiGetDeviceInstanceId(IntPtr devInfo, ref SpDevInfoData deviceInfoData, StringBuilder deviceInstanceId, uint size, out uint requiredSize);
[DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] public static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint creation, uint flags, IntPtr template);
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool DeviceIoControl(IntPtr h, uint code, byte[]? inBuf, uint inSize, byte[]? outBuf, uint outSize, out uint returned, IntPtr overlapped);
[DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
}




