using System.Diagnostics;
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

    /// <summary>等待所有虚拟屏消失（停 ping 后驱动 watchdog 逐个移除：第 1 个约 1s，之后每个约 +3s）。</summary>
    public static bool WaitForNoVirtualDisplays(int timeoutMs, Log log, string reason = "")
    {
        var sw = Stopwatch.StartNew();
        var last = -1;
        var lastNodes = -1;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            // 只统计"活动"虚拟屏（在 OutputCatalog 里存在的）；EnumDisplayDevices 里会有历史 ghost 适配器节点
            // （比如 DISPLAY31..49 里只有 DISPLAY31 是活动的），不能把它们算进去，否则永远等不到 0。
            var snap = VirtualDisplaySnapshot();
            if (snap.Count != last || snap.Nodes != lastNodes)
            {
                last = snap.Count;
                lastNodes = snap.Nodes;
                log.Info($"wait virtual displays gone{(reason.Length > 0 ? " (" + reason + ")" : "")}: active={snap.Count} nodes={snap.Nodes} [{snap.Names}] t={sw.ElapsedMilliseconds}ms");
            }
            if (snap.Count == 0) return true;
            Thread.Sleep(250);
        }
        log.Warn($"WaitForNoVirtualDisplays timeout after {timeoutMs}ms, active={last} nodes={lastNodes}");
        return last == 0;
    }

    /// <summary>当前虚拟屏数量/名称（诊断用）。</summary>
    public static (int Count, string Names, int Nodes) VirtualDisplaySnapshot()
    {
        var virtualDevices = DisplayDevices.Enumerate().Where(d => d.IsVirtual).ToList();
        var virtualNames = virtualDevices.Select(d => d.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 活动虚拟屏 = 出现在当前桌面输出（OutputCatalog）里的虚拟设备
        var active = OutputCatalog.Enumerate()
            .Where(o => virtualNames.Contains(o.ShortName))
            .Select(o => o.ShortName)
            .ToArray();
        return (active.Length, string.Join(",", active), virtualDevices.Count);
    }

    /// <summary>启动时清理残留：停 ping 让驱动把所有旧虚拟屏清掉，再只添加一块。</summary>
    public static void ResetToSingleDisplay(Log log)
    {
        try
        {
            var virtualCount = VirtualDisplaySnapshot().Count;
            if (virtualCount <= 1) return;
            log.Info($"detected {virtualCount} virtual displays, resetting to one");
            _running = false;
            try { _ping?.Join(1000); } catch { }
            WaitForNoVirtualDisplays(15000, log, "reset");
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
    public static bool TryReplug(out string error, Log? log = null)
    {
        error = "";
        if (_vdd is null) { error = "parsec device not open"; return false; }
        try
        {
            _running = false;
            try { _ping?.Join(1500); } catch { }
            _index = -1;
            // 不再固定 sleep 4.5s：真正等到旧虚拟屏全部消失（多个残留时 watchdog 需要更久），
            // 否则旧的（可能是大分辨率的）虚拟屏会残留，显存/内存降不下来。
            var gone = WaitForNoVirtualDisplays(20000, log ?? new Log(Path.Combine(Path.GetTempPath(), "screenception-replug.log")), "replug");
            if (!gone)
            {
                error = "old virtual displays did not disappear";
                return false;
            }
            var index = -1;
            for (var attempt = 0; attempt < 3 && index < 0; attempt++)
            {
                index = _vdd.AddDisplay();
                if (index < 0) Thread.Sleep(600);
            }
            if (index < 0) { error = "AddDisplay failed"; return false; }
            _index = index;
            StartPing(_vdd);
            var snap = VirtualDisplaySnapshot();
            log?.Info($"replug done: active virtual displays={snap.Count} nodes={snap.Nodes} [{snap.Names}]");
            if (snap.Count > 1) log?.Warn($"replug left {snap.Count} active virtual displays!");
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








