using System.Diagnostics;
using Screenception.Core;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        try
        {
            if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
            {
                Usage();
                return 0;
            }

            if (args.Contains("--list") || args.Contains("--list-monitors"))
            {
                return ListOutputs();
            }

            if (args.Contains("--probe"))
            {
                var index = int.Parse(Arg(args, "--probe") ?? "0");
                var seconds = int.Parse(Arg(args, "--seconds") ?? "3");
                var frames = int.Parse(Arg(args, "--frames") ?? "3");
                return Probe(index, seconds, frames);
            }

            if (args.Contains("--check-dda"))
            {
                return CheckDdaAll();
            }

            Usage();
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int ListOutputs()
    {
        var outputs = OutputCatalog.Enumerate();
        Console.WriteLine($"DXGI outputs: {outputs.Count}");
        foreach (var o in outputs)
        {
            Console.WriteLine($"  {o}");
        }

        Console.WriteLine();
        Console.WriteLine("Windows screens:");
        foreach (var s in System.Windows.Forms.Screen.AllScreens)
        {
            Console.WriteLine($"  {s.DeviceName} primary={s.Primary} bounds={s.Bounds}");
        }

        return 0;
    }

    private static int Probe(int index, int seconds, int frames)
    {
        var outputs = OutputCatalog.Enumerate();
        var output = OutputCatalog.Find(outputs, index);
        if (output is null)
        {
            Console.Error.WriteLine($"[FAIL] 没有 index={index} 的输出，先运行 --list");
            return 1;
        }

        Console.WriteLine($"[probe] {output}");
        var sw = Stopwatch.StartNew();
        using var capture = new DdaCapture(output);
        Console.WriteLine($"[ok] DDA duplication 创建成功: featureLevel={capture.FeatureLevel}");

        var frameCount = 0;
        var timeouts = 0;
        var acquireMs = new List<double>();
        var ages = new List<double>();
        string? textureInfo = null;
        var lastPointerPresent = false;

        while (sw.Elapsed.TotalSeconds < seconds && frameCount < frames)
        {
            var t0 = Stopwatch.GetTimestamp();
            if (!capture.TryAcquire(500, out var texture, out var resource, out var info))
            {
                timeouts++;
                continue;
            }

            try
            {
                if (texture is not null && textureInfo is null)
                {
                    var d = texture.Description;
                    textureInfo = $"{d.Width}x{d.Height} {d.Format}";
                }

                if (info.LastPresentTime != 0)
                {
                    ages.Add((Stopwatch.GetTimestamp() - info.LastPresentTime) * 1000.0 / Stopwatch.Frequency);
                }

                lastPointerPresent = (bool)info.PointerPosition.Visible;
                frameCount++;
            }
            finally
            {
                texture?.Dispose();
                resource?.Dispose();
                capture.ReleaseFrame();
            }

            acquireMs.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
        }

        var elapsed = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[result] frames={frameCount} timeouts={timeouts} elapsed={elapsed:F2}s texture={textureInfo ?? "n/a"}");
        if (acquireMs.Count > 0)
        {
            Console.WriteLine($"[result] acquire avg={acquireMs.Average():F2}ms p95={P95(acquireMs):F2}ms max={acquireMs.Max():F2}ms");
        }

        if (ages.Count > 0)
        {
            Console.WriteLine($"[result] frameAge avg={ages.Average():F1}ms p95={P95(ages):F1}ms max={ages.Max():F1}ms (含静态桌面等待)");
        }

        Console.WriteLine($"[result] pointerVisible={lastPointerPresent}");
        if (frameCount == 0 && timeouts > 0)
        {
            Console.WriteLine("[info] 3 秒内桌面无变化 → 只有超时没有新帧，这是正常的静态桌面行为（DDA 只在画面变化时出帧）");
        }

        return frameCount > 0 || timeouts > 0 ? 0 : 3;
    }

    private static int CheckDdaAll()
    {
        var outputs = OutputCatalog.Enumerate();
        var failures = 0;
        foreach (var output in outputs)
        {
            try
            {
                using var capture = new DdaCapture(output);
                Console.WriteLine($"[DDA-OK] {output.ShortName} {output.Width}x{output.Height} -> duplication ok");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine($"[DDA-FAIL] {output.ShortName} {output.Width}x{output.Height} -> {ex.Message}");
            }
        }

        return failures == 0 ? 0 : 2;
    }

    private static double P95(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var idx = (int)Math.Ceiling(sorted.Count * 0.95) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void Usage()
    {
        Console.WriteLine("""
            Screenception.Probe - 显示输出与捕获探测工具

            用法:
              Screenception.Probe --list                  列出所有 DXGI 输出 / Windows 屏幕
              Screenception.Probe --check-dda             对每个输出尝试创建 DDA（验证虚拟屏是否可捕获）
              Screenception.Probe --probe <index>         对一个输出做捕获探测
                可选: --seconds <n>  默认 3
                      --frames <n>   默认 3
            """);
    }
}
