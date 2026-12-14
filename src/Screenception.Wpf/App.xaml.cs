using System.IO;
using System.Threading;
using System.Windows;
using Screenception.Core;

namespace Screenception.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private TrayHost? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _mutex = new Mutex(true, @"Global\Screenception.SingleInstance", out var created);
        if (!created)
        {
            MessageBox.Show("Screenception is already running (see the tray icon).", "Screenception");
            Shutdown();
            return;
        }

        var log = new Log(Path.Combine(Path.GetTempPath(), "screenception-wpf.log"));
        log.Info("==== Screenception starting ====");

        // 启动即显示主窗口（准备阶段在同一个窗口内显示占位，不另开窗口）
        var window = new MainWindow(log);
        MainWindow = window;
        window.Show();
        _tray = new TrayHost(window, log);
        window.SetPreparingStatus("Checking virtual display driver…");

        _ = PrepareAsync(window, log);
    }

    private async Task PrepareAsync(MainWindow window, Log log)
    {
        try
        {
            // 1) 依赖：Parsec VDD（未安装时尝试随包安装器静默安装）
            var driverReady = await Task.Run(() => ParsecDependency.Ensure(log, text =>
                window.Dispatcher.Invoke(() => window.SetPreparingStatus(text))));
            if (!driverReady)
            {
                Fail(window,
                    "Parsec Virtual Display Driver is not installed.\n\n" +
                    "Install it manually:\n" +
                    "  tools\\vdd\\parsec\\parsec-vdd-0.45.0.0.exe\n\n" +
                    "Then start Screenception again.");
                return;
            }

            window.Dispatcher.Invoke(() => window.SetPreparingStatus("Preparing virtual display…"));

            // 1) 旧实例残留的虚拟屏：本进程还没开始 ping，驱动 watchdog 会在 ~1s 内自动移除，等它们消失
            for (var i = 0; i < 20 && DisplayDevices.Enumerate().Any(d => d.IsVirtual); i++)
            {
                await Task.Delay(300);
            }

            // 2) 启动就先把窗口客户区尺寸写入自定义分辨率槽 0，这样新插的显示器直接带上目标模式
            var size = window.Dispatcher.Invoke(() => window.GetFitResolution());
            var hz = window.Dispatcher.Invoke(() => window.GetWindowMonitorRefresh());
            var hasTarget = size.Width >= 320 && size.Height >= 200;
            if (hasTarget)
            {
                ParsecDependency.WriteCustomResolution(size.Width, size.Height, hz, log);
            }

            // 3) 只 AddDisplay 一次（不再 Ensure+Reset+Fit 多次插拔）
            await Task.Run(() => ParsecHost.Ensure(log));

            DisplayOutput? output = null;
            for (var i = 0; i < 40 && output is null; i++)
            {
                output = VirtualOutput.Find(OutputCatalog.Enumerate());
                if (output is null)
                {
                    var attempt = i + 1;
                    window.Dispatcher.Invoke(() => window.SetPreparingStatus($"Waiting for the virtual display… ({attempt})"));
                    await Task.Delay(500);
                }
            }

            if (output is null)
            {
                Fail(window, "Failed to create the virtual display.\n\nMake sure the Parsec VDD driver is installed and enabled in Device Manager.");
                return;
            }

            // 4) 直接切到目标分辨率（新显示器已带自定义模式，不需要再重插）
            if (hasTarget)
            {
                var target = new DisplayMode(size.Width, size.Height, hz);
                var modeSet = false;
                for (var i = 0; i < 10 && !modeSet; i++)
                {
                    try { modeSet = DisplayModes.TrySet(output.ShortName, target); } catch { }
                    if (!modeSet) await Task.Delay(250);
                }
                if (!modeSet)
                {
                    target = new DisplayMode(size.Width, size.Height, 60);
                    for (var i = 0; i < 6 && !modeSet; i++)
                    {
                        try { modeSet = DisplayModes.TrySet(output.ShortName, target); } catch { }
                        if (!modeSet) await Task.Delay(250);
                    }
                }
            }
            window.Dispatcher.Invoke(() => window.AttachOutput(output));
            log.Info($"window opened on {output.ShortName}");
            window.AutoFitAfterStartup();
        }
        catch (Exception ex)
        {
            log.Error($"startup failed: {ex}");
            Fail(window, "Startup failed.\n\n" + ex.Message);
        }
    }

    private void Fail(MainWindow window, string message)
    {
        try { window.Hide(); } catch { }
        MessageBox.Show(message, "Screenception", MessageBoxButton.OK, MessageBoxImage.Warning);
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        ParsecHost.Release();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}





