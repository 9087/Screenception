using System.Threading;
using Microsoft.Win32;
using Screenception.Core;

var log = new List<string>();
void L(string s) { log.Add($"{DateTime.Now:HH:mm:ss.fff} {s}"); Console.WriteLine(s); }

const int W = 1234, H = 567, Hz = 60;
var target = new DisplayMode(W, H, Hz);

try
{
    L($"=== PoC custom resolution {W}x{H}@{Hz} ===");

    // 记录原值
    int? oldW = null, oldH = null, oldHz = null;
    using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Parsec\vdd\0"))
    {
        if (key is not null)
        {
            oldW = key.GetValue("width") as int?;
            oldH = key.GetValue("height") as int?;
            oldHz = key.GetValue("hz") as int?;
        }
    }
    L($"old slot0 = {oldW}x{oldH}@{oldHz}");

    using (var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Parsec\vdd\0", true))
    {
        key.SetValue("width", W, RegistryValueKind.DWord);
        key.SetValue("height", H, RegistryValueKind.DWord);
        key.SetValue("hz", Hz, RegistryValueKind.DWord);
    }
    L("slot0 written");

    // 停掉外部可能占用的虚拟屏：先加我们的
    using var vdd = ParsecVdd.TryOpen();
    if (vdd is null) { L("Parsec VDD 打不开"); File.WriteAllLines(Path.Combine(Path.GetTempPath(), "resolution-poc.log"), log); return; }
    L("device opened");

    var index = vdd.AddDisplay();
    L($"AddDisplay index={index}");
    if (index < 0) { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "resolution-poc.log"), log); return; }

    var alive = true;
    var ping = new Thread(() => { while (alive) { try { vdd.Update(); } catch { } Thread.Sleep(200); } }) { IsBackground = true };
    ping.Start();

    // 等显示出现
    DisplayOutput? output = null;
    for (var i = 0; i < 30 && output is null; i++)
    {
        Thread.Sleep(500);
        var outputs = OutputCatalog.Enumerate();
        output = outputs.FirstOrDefault(o => DisplayDevices.Enumerate().Any(d => d.IsVirtual &&
            string.Equals(d.DeviceName.TrimEnd('\0'), o.ShortName, StringComparison.OrdinalIgnoreCase)));
        if (output is not null) L($"display appeared: {output.ShortName} {output.Width}x{output.Height}");
    }
    if (output is null) { L("display did not appear"); alive = false; File.WriteAllLines(Path.Combine(Path.GetTempPath(), "resolution-poc.log"), log); return; }

    // 等模式列表出现 1234x567
    DisplayMode? found = null;
    for (var i = 0; i < 20 && found is null; i++)
    {
        Thread.Sleep(500);
        var modes = DisplayModes.GetModes(output.ShortName);
        found = modes.FirstOrDefault(m => m.Width == W && m.Height == H);
        if (i == 0) L($"mode count={modes.Count}");
    }
    if (found is null)
    {
        L("custom mode NOT found in mode list");
        var modes = DisplayModes.GetModes(output.ShortName);
        L("available: " + string.Join(", ", modes.Select(m => $"{m.Width}x{m.Height}").Distinct().Take(30)));
    }
    else
    {
        L($"custom mode found: {found}");
        var ok = DisplayModes.TrySet(output.ShortName, new DisplayMode(W, H, Hz));
        L($"TrySet result={ok}");
        Thread.Sleep(500);
        var current = DisplayModes.GetCurrent(output.ShortName);
        L($"current mode = {current}");
    }

    // 清理：移除显示器 + 恢复注册表
    alive = false;
    Thread.Sleep(300);
    vdd.RemoveDisplay(index);
    L("display removed");
    using (var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Parsec\vdd\0", true))
    {
        key.SetValue("width", oldW ?? 0, RegistryValueKind.DWord);
        key.SetValue("height", oldH ?? 0, RegistryValueKind.DWord);
        key.SetValue("hz", oldHz ?? 0, RegistryValueKind.DWord);
    }
    L("registry restored");
}
catch (Exception ex)
{
    L("EXCEPTION: " + ex);
}

File.WriteAllLines(Path.Combine(Path.GetTempPath(), "resolution-poc.log"), log);
