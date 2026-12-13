using System.IO;
using Screenception.Core;

namespace Screenception.Desktop;

public static class ParsecHost
{
    private static ParsecVdd? _vdd;
    private static int _index = -1;
    private static Thread? _ping;
    private static volatile bool _running;

    public static void Ensure(Log log)
    {
        ParsecVdd? vdd = null;
        for (var attempt = 0; attempt < 5 && vdd is null; attempt++)
        {
            vdd = ParsecVdd.TryOpen();
            if (vdd is null) Thread.Sleep(400);
        }
        if (vdd is null)
        {
            log.Warn("Parsec VDD unavailable (open failed after retries)");
            return;
        }

        // 已有虚拟屏（上次崩溃残留 / 别的进程创建）→ 直接复用并开始 ping
        var existing = VirtualOutput.Find(OutputCatalog.Enumerate());
        if (existing is not null)
        {
            log.Info($"virtual display already present: {existing.ShortName}, adopting");
            _vdd = vdd;
            _index = -1;
            StartPing(vdd);
            return;
        }

        var index = -1;
        for (var attempt = 0; attempt < 3 && index < 0; attempt++)
        {
            index = vdd.AddDisplay();
            if (index < 0) Thread.Sleep(600);
        }
        if (index < 0)
        {
            vdd.Dispose();
            log.Warn("AddDisplay failed after retries");
            return;
        }

        _vdd = vdd;
        _index = index;
        StartPing(vdd);
        log.Info($"Parsec display added index={index}");
    }

    /// <summary>启动时清理残留：停 ping 让驱动把所有旧虚拟屏清掉，再只添加一块。</summary>
    public static void ResetToSingleDisplay(Log log)
    {
        try
        {
            var virtualCount = DisplayDevices.Enumerate().Count(d => d.IsVirtual);
            if (virtualCount <= 1) return;
            log.Info($"detected {virtualCount} virtual displays, resetting to one");
            _running = false;
            try { _ping?.Join(1000); } catch { }
            Thread.Sleep(4500); // 让驱动 watchdog 移除全部残留显示器
            _vdd?.Dispose();
            _vdd = null;
            _index = -1;
            Ensure(log);
        }
        catch (Exception ex)
        {
            log.Warn($"reset failed: {ex.Message}");
        }
    }

    private static void StartPing(ParsecVdd vdd)
    {
        _running = true;
        _ping = new Thread(() =>
        {
            while (_running)
            {
                try { vdd.Update(); } catch { }
                Thread.Sleep(300);
            }
        }) { IsBackground = true, Name = "parsec-ping" };
        _ping.Start();
    }

    /// <summary>完整重插：停 ping 让驱动清掉所有旧显示器（约 4.5s），再只添加一块。</summary>
    public static bool TryReplug(out string error)
    {
        error = "";
        if (_vdd is null) { error = "parsec device not open"; return false; }
        try
        {
            _running = false;
            try { _ping?.Join(1500); } catch { }
            _index = -1;
            Thread.Sleep(4500);
            var index = -1;
            for (var attempt = 0; attempt < 3 && index < 0; attempt++)
            {
                index = _vdd.AddDisplay();
                if (index < 0) Thread.Sleep(600);
            }
            if (index < 0) { error = "AddDisplay failed"; return false; }
            _index = index;
            StartPing(_vdd);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void Release()
    {
        if (_vdd is null) return;
        _running = false;
        try { _ping?.Join(1500); } catch { }
        try { if (_index >= 0) _vdd.RemoveDisplay(_index); } catch { }
        _vdd.Dispose();
        _vdd = null;
        _index = -1;
    }
}

public static class VirtualOutput
{
    public static DisplayOutput? Find(IReadOnlyList<DisplayOutput> outputs)
    {
        var names = DisplayDevices.Enumerate()
            .Where(d => d.IsVirtual && d.DeviceName.StartsWith(@"\\.\"))
            .Select(d => d.DeviceName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return outputs.FirstOrDefault(o => names.Contains(o.ShortName));
    }
}





