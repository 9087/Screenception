using Screenception;
using System.Windows.Interop;
using Microsoft.Win32;
using System.Windows.Media;
using System.Windows;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.IO;
using System.Text;
using Screenception.Core;

namespace Screenception.Desktop;

public partial class MainWindow : global::Wpf.Ui.Controls.FluentWindow
{
    private DisplayOutput _output;
    private readonly Log _log;

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly CursorOverlay _cursor = new();
    private readonly DispatcherTimer _cursorTimer;
    private readonly DispatcherTimer _titleTimer;
    private bool _exiting;
    private byte[]? _lastCursorBgra;
    private int _cursorTicks;
    private readonly byte[]? _fallbackCursor = VirtualCursor.CreateBgra();

    private static readonly DisplayOutput DummyOutput = new(-1, -1, -1, "", "\\\\.\\DISPLAY?", 0, new DisplayRect(0, 0, 1, 1), false, false);
    private bool _outputReady;

    /// <summary>由 TrayHost 注入：在窗口内右键时弹出与托盘相同的菜单。</summary>
    public Action? ContextMenuRequested;

    public MainWindow(Log log)
    {
        InitializeComponent();
        _output = DummyOutput;
        _log = log;
        _doubleTapCtrlEnabled = _settings.DoubleTapCtrlJump;
        _doubleClickMinimize = _settings.DoubleClickMinimize;
        Host.Setup(null);
        Topmost = _settings.AlwaysOnTop;
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (_settings.WindowRectInPixels)
        {
            // 用保存的物理矩形 + 目标显示器缩放换算成 DIP，让窗口从创建起就位于正确显示器（正确 DPI），
            // 避免 CenterScreen 先落在鼠标所在屏、再被 SetWindowPos 搬走导致的 DPI/任务栏归属错乱。
            var sx0 = _settings.WindowX; var sy0 = _settings.WindowY;
            var sw0 = _settings.WindowWidth; var sh0 = _settings.WindowHeight;
            if (sw0 >= 480 && sh0 >= 320)
            {
                var mon = MonitorFromPoint(new WinPoint { X = sx0 + sw0 / 2, Y = sy0 + sh0 / 2 }, 2);
                var mdpi = 96u;
                try { GetDpiForMonitor(mon, 0, out mdpi, out _); } catch { }
                var sc = mdpi > 0 ? mdpi / 96.0 : 1.0;
                Left = sx0 / sc; Top = sy0 / sc; Width = sw0 / sc; Height = sh0 / sc;
                _log.Info($"startup pre-placement: px=({sx0},{sy0},{sx0 + sw0},{sy0 + sh0}) targetScale={sc:F2} dip=({Left:F0},{Top:F0}) {Width:F0}x{Height:F0}");
            }
        }
        else
        {
            Left = _settings.WindowX; Top = _settings.WindowY;
            Width = _settings.WindowWidth; Height = _settings.WindowHeight;
        }
        Closing += OnClosing;
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Hide(); };
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDownClient;
        DpiChanged += (_, e) =>
        {
            _log.Info($"dpi changed: {e.OldDpi.DpiScaleX:F2} -> {e.NewDpi.DpiScaleX:F2} window={ActualWidth:F0}x{ActualHeight:F0} monitor={CurrentMonitorDevice()}");
        };
        PreviewMouseRightButtonUp += (_, e) =>
        {
            ContextMenuRequested?.Invoke();
            e.Handled = true;
        };
        _cursorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _cursorTimer.Tick += (_, _) => UpdateCursor();
        if (_fallbackCursor is not null) _cursor.SetShape(_fallbackCursor, VirtualCursor.Width, VirtualCursor.Height, 0, 0);
        _currentMode = null;
        _outputBounds = new DisplayRect(0, 0, 1, 1);
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => { LogEnvironment(); WidenResizeBorders(); ApplyStartupPlacement(); };
        AttachSessionHooks();
        SetThreadExecutionState(0x80000003); // CONTINUOUS | SYSTEM_REQUIRED | DISPLAY_REQUIRED
        _cursorTimer.Start();
        _titleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _titleTimer.Tick += (_, _) => { UpdateTitle(); LogStateIfChanged(); };
        _titleTimer.Start();
        Title = "Screenception";
        Host.SetPlaceholder("Preparing virtual display…");
    }

    /// <summary>WPF 内容区（非标题栏）双击 = 最小化。</summary>
    private void OnPreviewMouseLeftButtonDownClient(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || !_doubleClickMinimize) return;
        if (e.OriginalSource is DependencyObject src && AppTitleBar.IsAncestorOf(src)) return; // 标题栏自身行为（最大/还原）不变
        e.Handled = true;
        MinimizeToTaskbar("client double-click (wpf)");
    }

    /// <summary>双击视频区（原生渲染子窗口）时由 WM_PARENTNOTIFY 检测调用。</summary>
    private void OnChildClientDoubleClick()
    {
        if (!_doubleClickMinimize) return;
        MinimizeToTaskbar("client double-click (render child)");
    }

    private void MinimizeToTaskbar(string reason)
    {
        try
        {
            if (WindowState == WindowState.Minimized) return;
            WindowState = WindowState.Minimized;
            _log.Info($"minimize: {reason}");
        }
        catch (Exception ex) { _log.Warn($"minimize failed: {ex.Message}"); }
    }

    /// <summary>启动准备阶段更新同窗口内的占位文字。</summary>
    private void UpdateTitle()
    {
        try
        {
            if (!_outputReady)
            {
                Title = "Screenception";
                AppTitleBar.Title = "Screenception";
                return;
            }
            var mode = _currentMode;
            var text = mode is { } m
                ? $"Screenception · {Host.CurrentFps}Hz · {m.Width}x{m.Height}@{m.Refresh}"
                : $"Screenception · {Host.CurrentFps}Hz · {_output.DesktopBounds.Width}x{_output.DesktopBounds.Height}";
            Title = text;
            AppTitleBar.Title = text; // WPF-UI 标题栏有自己的 Title，需同步
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect2 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int CbSize;
        public NativeRect2 Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(WinPoint pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);

    private int _fpsTitleTicks;

    /// <summary>窗口所在物理屏幕的当前刷新率（用于虚拟屏刷新率）。</summary>
    public int GetWindowMonitorRefresh()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor != 0)
            {
                var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>(), Device = "" };
                if (GetMonitorInfo(monitor, ref info))
                {
                    if (DisplayModes.GetCurrent(info.Device) is { } mode && mode.Refresh > 0)
                    {
                        return Math.Clamp(mode.Refresh, 60, 240);
                    }
                }
            }
        }
        catch { }
        return 60;
    }

    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public double GetPhysicalScale()
    {
        try { return VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { return 1.0; }
    }

    public double GetVirtualScale()
    {
        try
        {
            if (GetDpiForMonitor((nint)_output.MonitorHandle, 0, out var dx, out _) == 0 && dx > 0)
            {
                return dx / 96.0;
            }
        }
        catch { }
        return 1.0;
    }

    /// <summary>
    /// Fit 目标分辨率：若虚拟屏缩放与窗口所在物理屏不一致，按 DPI 比例补偿，
    /// 使虚拟屏上的 Windows UI 在窗口里看起来与物理屏同样大小（避免高 DPI 屏上内容偏小）。
    /// </summary>
    /// <summary>
    /// Fit 目标分辨率：窗口客户区物理像素（DIP × 窗口所在屏幕的 Windows 缩放）。
    /// 不再掺入虚拟屏自身缩放——虚拟屏 UI 大小由它的缩放决定，若与物理屏不一致，改由
    /// 窗口所在显示器设备名（用于刷新率与 Fit 日志）。
    /// </summary>
    private string CurrentMonitorDevice()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var monitor = MonitorFromWindow(hwnd, 2);
            if (monitor != 0)
            {
                var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>(), Device = "" };
                if (GetMonitorInfo(monitor, ref info)) return info.Device ?? "";
            }
        }
        catch { }
        return "";
    }

    public static readonly (string Label, double Factor)[] FitFactors =
    {
        ("×1", 1.0),
        ("×0.5", 0.5),
        ("×2", 2.0),
        ("×4", 4.0),
        ("×8", 8.0),
    };

    // 基准 Normal 仍保证 ≥320×200；×0.5 允许到 160×100（Windows/IDD 实际可接受更小的自定义模式）
    public const int FitMinWidth = 160;
    public const int FitMinHeight = 100;
    public const int FitMaxWidth = 8192;   // 参考 Parsec 宿主默认上限 8192×4320
    public const int FitMaxHeight = 4320;

    public static bool IsResolutionSupported(int w, int h) =>
        w >= FitMinWidth && h >= FitMinHeight && w <= FitMaxWidth && h <= FitMaxHeight;

    public sealed record FitChoice(string Label, double Factor, int Width, int Height, bool Supported);

    /// <summary>
    /// Fit 基准分辨率（Normal）：按 虚拟屏缩放/物理屏缩放 补偿，使虚拟屏上的 UI 与物理屏同大。
    /// </summary>
    public (int Width, int Height) GetFitResolution()
    {
        var (cw, ch) = GetClientPixelSize();
        var sp = GetPhysicalScale();
        var sv = GetVirtualScale();
        var ratio = sp > 0.01 && sv > 0.01 ? sv / sp : 1.0;
        var w = Math.Max(320, (int)Math.Round(cw * ratio));
        var h = Math.Max(200, (int)Math.Round(ch * ratio));
        _log.Info($"fit base: client={cw}x{ch} monitor={CurrentMonitorDevice()} physScale={sp:F2} virtScale={sv:F2} -> {w}x{h}");
        return (w, h);
    }

    /// <summary>各缩放档位（Normal/×0.5/×2/×4/×8）的目标分辨率与支持情况；菜单据此隐藏不支持的项。</summary>
    public FitChoice[] GetFitChoices()
    {
        var (bw, bh) = GetFitResolution();
        var list = new List<FitChoice>(FitFactors.Length);
        foreach (var (label, factor) in FitFactors)
        {
            var w = (int)Math.Round(bw * factor);
            var h = (int)Math.Round(bh * factor);
            list.Add(new FitChoice(label, factor, w, h, IsResolutionSupported(w, h)));
        }
        return list.ToArray();
    }
    public (int Width, int Height) GetClientPixelSize()
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return ((int)(Host.ActualWidth * dpi), (int)(Host.ActualHeight * dpi));
    }

    [DllImport("shcore.dll")] private static extern int GetProcessDpiAwareness(nint hProcess, out int awareness);
    [DllImport("user32.dll")] private static extern nint GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(nint a, nint b);
    [DllImport("user32.dll")] private static extern nint GetWindowDpiAwarenessContext(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, EnumMonitorProc callback, nint data);
    private delegate bool EnumMonitorProc(nint hmon, nint hdc, ref NativeRect rect, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    public static string MemoryText()
    {
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            return $"ws={p.WorkingSet64 / 1048576}MB private={p.PrivateMemorySize64 / 1048576}MB gc={GC.GetTotalMemory(false) / 1048576}MB";
        }
        catch { return "?"; }
    }

    private static string DpiAwarenessText(int a) => a switch
    {
        0 => "Unaware",
        1 => "System",
        2 => "PerMonitor",
        _ => $"Other({a})",
    };

    private string DescribeMonitors()
    {
        var sb = new StringBuilder();
        try
        {
            EnumDisplayMonitors(0, 0, (nint hmon, nint hdc, ref NativeRect r, nint data) =>
            {
                var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>(), Device = "" };
                var ok = GetMonitorInfo(hmon, ref info);
                var dpi = 0u;
                try { GetDpiForMonitor(hmon, 0, out dpi, out _); } catch { }
                var mode = ok ? DisplayModes.GetCurrent(info.Device) : null;
                sb.AppendLine($"  monitor={info.Device} primary={((info.Flags & 1) != 0)} bounds=({r.Left},{r.Top},{r.Right},{r.Bottom}) dpi={dpi} scale={(dpi > 0 ? dpi / 96.0 : 0):F2} mode={mode}");
                return true;
            }, 0);
        }
        catch (Exception ex) { sb.AppendLine($"  <monitor enum failed: {ex.Message}>"); }
        return sb.ToString();
    }

    private static string Tail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return $"<missing: {path}>";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var all = new List<string>();
            while (sr.ReadLine() is { } line) all.Add(line);
            return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Count - lines)));
        }
        catch (Exception ex) { return $"<read failed: {ex.Message}>"; }
    }

    /// <summary>收集诊断信息：复制到剪贴板并写到 %TEMP%\screenception-diag.txt，便于反馈问题。</summary>
    public void CopyDiagnostics()
    {
        try
        {
            var sb = new StringBuilder();
            var exe = Environment.ProcessPath ?? "";
            var stamp = "";
            try { if (exe.Length > 0) stamp = File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm:ss"); } catch { }
            sb.AppendLine("==== Screenception diagnostics ====");
            sb.AppendLine($"time={DateTime.Now:yyyy-MM-dd HH:mm:ss} exe={exe} exeTime={stamp}");
            sb.AppendLine($"os={Environment.OSVersion} 64bit={Environment.Is64BitProcess} user={Environment.UserName}");
            try
            {
                using var curProc = System.Diagnostics.Process.GetCurrentProcess();
                GetProcessDpiAwareness(curProc.Handle, out var procAware);
                var threadCtx = GetThreadDpiAwarenessContext();
                var threadAware = GetAwarenessFromDpiAwarenessContext(threadCtx);
                var isV2 = AreDpiAwarenessContextsEqual(threadCtx, (nint)(-4));
                sb.AppendLine($"dpiAwareness: process={DpiAwarenessText(procAware)}({procAware}) thread={DpiAwarenessText(threadAware)}({threadAware}) PerMonitorV2={isV2}");
            }
            catch (Exception ex) { sb.AppendLine($"dpiAwareness: <failed {ex.Message}>"); }
            var hwnd = new WindowInteropHelper(this).Handle;
            sb.AppendLine($"window: state={WindowState} dpiScale={GetPhysicalScale():F2} wpf={ActualWidth:F0}x{ActualHeight:F0} left={Left:F0} top={Top:F0} winDpi={(hwnd != 0 ? GetDpiForWindow(hwnd) : 0)} winV2={(hwnd != 0 && AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(hwnd), (nint)(-4)))}");
            if (hwnd != 0 && GetWindowRect(hwnd, out var wr)) sb.AppendLine($"window rect(px): ({wr.Left},{wr.Top})-({wr.Right},{wr.Bottom}) size={wr.Right - wr.Left}x{wr.Bottom - wr.Top}");
            sb.AppendLine($"monitor(current)={CurrentMonitorDevice()} refresh={GetWindowMonitorRefresh()} virtualScale={GetVirtualScale():F2}");
            sb.AppendLine($"output={_output.ShortName} bounds=({_output.DesktopBounds.Left},{_output.DesktopBounds.Top},{_output.DesktopBounds.Right},{_output.DesktopBounds.Bottom}) mode={_currentMode} ready={_outputReady} title='{Title}'");
            try
            {
                foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                {
                    using var k = hive.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers");
                    if (k is null) continue;
                    foreach (var name in k.GetValueNames())
                    {
                        if (name.Contains("Screenception", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine($"appcompat({(hive == Microsoft.Win32.Registry.CurrentUser ? "HKCU" : "HKLM")}): {name} = {k.GetValue(name)}");
                        }
                    }
                }
            }
            catch { }
            sb.AppendLine($"memory: {MemoryText()}");
            var vsnap = ParsecHost.VirtualDisplaySnapshot();
            sb.AppendLine($"virtualDisplays: active={vsnap.Count} nodes={vsnap.Nodes} [{vsnap.Names}]");
            try
            {
                using var vddBase = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
                for (var slot = 0; slot <= 4; slot++)
                {
                    using var sk = vddBase.OpenSubKey($@"SOFTWARE\Parsec\vdd\{slot}");
                    if (sk is null) continue;
                    sb.AppendLine($"parsec slot{slot}: width={sk.GetValue("width")} height={sk.GetValue("height")} hz={sk.GetValue("hz")}");
                }
            }
            catch { }
            sb.AppendLine("monitors:");
            sb.Append(DescribeMonitors());
            try
            {
                var wlog = Path.Combine(Path.GetTempPath(), "screenception-wpf.log");
                if (File.Exists(wlog))
                {
                    int lines = 0, renderErr = 0, replugFail = 0, recoverFail = 0, settingsChanged = 0, fitBegin = 0, placeholderFail = 0, waitTimeout = 0, sessionSwitch = 0;
                    var warnLines = new Queue<string>();
                    long sizeKb;
                    using (var fs = new FileStream(wlog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        while (sr.ReadLine() is { } line)
                        {
                            lines++;
                            if (line.Contains("render error")) renderErr++;
                            if (line.Contains("replug failed")) replugFail++;
                            if (line.Contains("recover failed")) recoverFail++;
                            if (line.Contains("display settings changed")) settingsChanged++;
                            if (line.Contains("custom resolution: begin")) fitBegin++;
                            if (line.Contains("placeholder device init failed")) placeholderFail++;
                            if (line.Contains("WaitForNoVirtualDisplays timeout")) waitTimeout++;
                            if (line.Contains("session switch")) sessionSwitch++;
                            if (line.Contains("[WARN]") || line.Contains("[ERROR]"))
                            {
                                if (warnLines.Count >= 15) warnLines.Dequeue();
                                warnLines.Enqueue(line);
                            }
                        }
                    }
                    sizeKb = new FileInfo(wlog).Length / 1024;
                    sb.AppendLine($"logStats: sizeKB={sizeKb} lines={lines} fitBegins={fitBegin} renderErrors={renderErr} settingsChanged={settingsChanged} replugFailed={replugFail} recoverFailed={recoverFail} placeholderInitFailed={placeholderFail} waitTimeouts={waitTimeout} sessionSwitches={sessionSwitch}");
                    if (warnLines.Count > 0)
                    {
                        sb.AppendLine("---- last warnings ----");
                        foreach (var w in warnLines) sb.AppendLine(w);
                    }
                }
            }
            catch { }            sb.AppendLine("---- wpf log tail ----");
            sb.AppendLine(Tail(Path.Combine(Path.GetTempPath(), "screenception-wpf.log"), 80));
            sb.AppendLine("---- render log tail ----");
            sb.AppendLine(Tail(Path.Combine(Path.GetTempPath(), "screenception-render.log"), 25));
            var text = sb.ToString();
            var path = Path.Combine(Path.GetTempPath(), "screenception-diag.txt");
            File.WriteAllText(path, text, Encoding.UTF8);
            var copied = false;
            try { System.Windows.Clipboard.SetText(text); copied = true; } catch { }
            _log.Info($"diagnostics saved: {path} copied={copied}");
            System.Windows.MessageBox.Show(
                (copied ? "Diagnostics copied to clipboard.\n\n" : "Diagnostics saved.\n\n") + path,
                "Screenception diagnostics", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _log.Warn($"diagnostics failed: {ex.Message}");
            System.Windows.MessageBox.Show("Failed to collect diagnostics:\n" + ex.Message, "Screenception");
        }
    }

    /// <summary>启动时记录环境（版本/DPI 感知/显示器布局），便于对比不同电脑。</summary>
    private void LogEnvironment()
    {
        try
        {
            var exe = Environment.ProcessPath ?? "";
            var stamp = "";
            try { if (exe.Length > 0) stamp = File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm:ss"); } catch { }
            var procAware = -1; var threadAware = -1; var isV2 = false;
            try
            {
                using var curProc = System.Diagnostics.Process.GetCurrentProcess();
                GetProcessDpiAwareness(curProc.Handle, out procAware);
                var ctx = GetThreadDpiAwarenessContext();
                threadAware = GetAwarenessFromDpiAwarenessContext(ctx);
                isV2 = AreDpiAwarenessContextsEqual(ctx, (nint)(-4));
            }
            catch { }
            _log.Info($"env: exe={exe} exeTime={stamp} os={Environment.OSVersion} dpiAwareness(proc={procAware},thread={threadAware},v2={isV2})");
            _log.Info("monitors:\n" + DescribeMonitors());
        }
        catch { }
    }
    public void SetPreparingStatus(string text) => Dispatcher.Invoke(() => Host.SetPlaceholder(text));

    /// <summary>依赖就绪后把虚拟输出接到同一个窗口上。</summary>
    public void AttachOutput(DisplayOutput output)
    {
        _output = output;
        _outputReady = true;
        _currentMode = DisplayModes.GetCurrent(output.ShortName);
        _outputBounds = output.DesktopBounds;
        StatusText.Text = $"Virtual display: {output.ShortName} {output.DesktopBounds.Width}x{output.DesktopBounds.Height}";
        SubText.Text = output.AdapterName;
        UpdateTitle();
        Host.Restart(output);
        Host.SetPlaceholder(null);
    }
    private void RefreshOutputBounds()
    {
        try
        {
            var fresh = OutputCatalog.Enumerate().FirstOrDefault(o => string.Equals(o.ShortName, _output.ShortName, StringComparison.OrdinalIgnoreCase));
            if (fresh is not null) _outputBounds = fresh.DesktopBounds;
        }
        catch { }
    }

    private void OnWindowSizeChangedDuringDrag(object? sender, SizeChangedEventArgs e)
    {
        if (!_dragging || _applyingResolution) return;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var w = (int)(Host.ActualWidth * dpi);
        var h = (int)(Host.ActualHeight * dpi);
        if (w <= 0 || h <= 0) return;
        var differs = _currentMode is not { } m || m.Width != w || m.Height != h;
        _dragSizeChanged = differs;
        if (differs) Host.SetPlaceholder($"Resizing {w} × {h}");
    }
    private async void OnLoadedStartupPixelCheck(object? sender, EventArgs e)
    {
        Host.SetPlaceholder("Configuring virtual display…");
        if (!_settings.PixelPerfect) { HideOverlay(); return; }
        await Task.Delay(700);
        if (_applyingResolution) return;
        if (!Host.TryGetChildSize(out var w, out var h)) return;
        if (_currentMode is { } cur && cur.Width == w && cur.Height == h) return;
        await ApplyFromWindowSizeAsync("startup");
    }

    private HwndSource? _source;
    private string _lastStateSig = "";
    private long _lastDpiHealTick;
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const long CtrlDoubleTapMs = 350;

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);
    private LowLevelKeyboardProc? _llKeyboardProc;
    private nint _llKeyboardHook;
    public void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            _log.Info($"open url: {url}");
        }
        catch (Exception ex)
        {
            _log.Warn($"open url failed: {ex.Message}");
        }
    }

    public bool DoubleTapCtrlJumpEnabled => _doubleTapCtrlEnabled;

    public bool DoubleClickMinimizeEnabled => _doubleClickMinimize;

    public void ToggleDoubleTapCtrlJump()
    {
        _doubleTapCtrlEnabled = !_doubleTapCtrlEnabled;
        _settings.DoubleTapCtrlJump = _doubleTapCtrlEnabled;
        _settings.Save();
        if (_doubleTapCtrlEnabled) InstallCtrlDoubleTapHook(); else UninstallCtrlDoubleTapHook();
        _log.Info($"setting: double-tap Ctrl jump = {_doubleTapCtrlEnabled}");
    }

    public void ToggleDoubleClickMinimize()
    {
        _doubleClickMinimize = !_doubleClickMinimize;
        _settings.DoubleClickMinimize = _doubleClickMinimize;
        _settings.Save();
        _log.Info($"setting: double-click minimize = {_doubleClickMinimize}");
    }

    private bool _doubleTapCtrlEnabled;
    private bool _doubleClickMinimize;
    private bool _ctrlDoubleTapHookInstalled;
    private bool _ctrlDown;
    private bool _ctrlChordUsed;
    private long _lastCtrlTapTick;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
    private long _lastChildClickTick;
    private int _lastChildClickX;
    private int _lastChildClickY;
    private string _lastDpiHealSig = "";

    /// <summary>
    /// 兜底：Windows 偶尔不把 WM_DPICHANGED 送到 WPF（例如跨屏后 WPF DPI 仍停在旧值），
    /// 这里检测 OS 窗口 DPI 与 WPF DPI 不一致时，自己发一条 WM_DPICHANGED，
    /// 让 WPF 更新 DPI/布局（建议矩形用当前物理矩形，Windows 在 PMv2 下已自动调整过窗口大小）。
    /// </summary>
    private void SyncWpfDpiIfNeeded(nint hwnd, int osDpi)
    {
        try
        {
            if (WindowState != WindowState.Normal || _applyingResolution) return;
            var wpfDpi = (int)Math.Round(GetPhysicalScale() * 96.0);
            if (osDpi <= 0 || Math.Abs(osDpi - wpfDpi) < 8) return;
            GetWindowRect(hwnd, out var r);
            var sig = $"{osDpi}|{r.Left},{r.Top},{r.Right},{r.Bottom}|wpf{wpfDpi}";
            var now = Environment.TickCount64;
            if (sig == _lastDpiHealSig && now - _lastDpiHealTick < 1500) return;
            _lastDpiHealSig = sig;
            _lastDpiHealTick = now;
            var rect = new NativeRect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
            var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeRect>());
            try
            {
                Marshal.StructureToPtr(rect, ptr, false);
                var wp = ((nint)osDpi << 16) | (nint)(osDpi & 0xFFFF);
                _log.Info($"dpi self-heal: os={osDpi} wpf={wpfDpi} rect=({r.Left},{r.Top},{r.Right},{r.Bottom}) -> WM_DPICHANGED");
                SendMessage(hwnd, 0x02E0, wp, ptr);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            _log.Info($"dpi self-heal done: wpfDpi={GetPhysicalScale() * 96:F0} wpf={ActualWidth:F0}x{ActualHeight:F0}");
        }
        catch (Exception ex)
        {
            _log.Warn($"dpi self-heal failed: {ex.Message}");
        }
    }

    private void LogStateIfChanged()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0) return;
            GetWindowRect(hwnd, out var r);
            var winDpi = (int)GetDpiForWindow(hwnd);
            var winV2 = AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(hwnd), (nint)(-4));
            SyncWpfDpiIfNeeded(hwnd, winDpi);
            var sig = $"state={WindowState} mon={CurrentMonitorDevice()} dpi={GetPhysicalScale():F2} winDpi={winDpi} winV2={winV2} rect=({r.Left},{r.Top},{r.Right},{r.Bottom}) wpf={ActualWidth:F0}x{ActualHeight:F0}";
            if (sig != _lastStateSig)
            {
                _lastStateSig = sig;
                _log.Info("window: " + sig);
            }
        }
        catch { }
    }
    /// <summary>把 WindowChrome 的缩放带从 WPF-UI 默认 4 DIP 扩到 8 DIP，便于抓取边缘/四角。</summary>
    private void WidenResizeBorders()
    {
        try
        {
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            if (chrome is null) return;
            chrome.ResizeBorderThickness = new Thickness(8);
            _log.Info($"resize border widened to 8 DIP (chrome={chrome.ResizeBorderThickness})");
        }
        catch (Exception ex)
        {
            _log.Warn($"widen resize border failed: {ex.Message}");
        }
    }

    /// <summary>安装全局低级键盘钩子，检测"单独连按两下 Ctrl"（不拦截/不修改任何按键）。</summary>
    private void InstallCtrlDoubleTapHook()
    {
        try
        {
            if (_ctrlDoubleTapHookInstalled) return;
            _llKeyboardProc = CtrlHookProc;
            _llKeyboardHook = SetWindowsHookExW(WhKeyboardLl, _llKeyboardProc, GetModuleHandleW(null), 0);
            _ctrlDoubleTapHookInstalled = _llKeyboardHook != 0;
            if (_ctrlDoubleTapHookInstalled) _log.Info("global Ctrl double-tap hook installed");
            else _log.Warn($"global Ctrl double-tap hook failed: err={Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            _log.Warn($"global Ctrl double-tap hook failed: {ex.Message}");
        }
    }

    private void UninstallCtrlDoubleTapHook()
    {
        try
        {
            if (_ctrlDoubleTapHookInstalled && _llKeyboardHook != 0)
            {
                UnhookWindowsHookEx(_llKeyboardHook);
                _llKeyboardHook = 0;
                _log.Info("global Ctrl double-tap hook uninstalled");
            }
            _ctrlDoubleTapHookInstalled = false;
            _ctrlDown = false;
            _ctrlChordUsed = false;
            _lastCtrlTapTick = 0;
        }
        catch { }
    }

    /// <summary>全局键盘钩子：两次"干净的 Ctrl 轻按"（之间没按其它键）在 350ms 内 → 触发跳转。</summary>
    private nint CtrlHookProc(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                var vk = info.VkCode;
                var msg = (int)wParam;
                var isDown = msg == WmKeyDown || msg == WmSysKeyDown;
                var isUp = msg == WmKeyUp || msg == WmSysKeyUp;
                var isCtrl = vk == VkLControl || vk == VkRControl;
                if (isCtrl)
                {
                    if (isDown)
                    {
                        if (!_ctrlDown) { _ctrlDown = true; _ctrlChordUsed = false; }
                    }
                    else if (isUp && _ctrlDown)
                    {
                        _ctrlDown = false;
                        if (_ctrlChordUsed)
                        {
                            _ctrlChordUsed = false;
                            _lastCtrlTapTick = 0;
                        }
                        else
                        {
                            var now = Environment.TickCount64;
                            if (_lastCtrlTapTick != 0 && now - _lastCtrlTapTick <= CtrlDoubleTapMs)
                            {
                                _lastCtrlTapTick = 0;
                                Dispatcher.BeginInvoke(new Action(JumpCursorBetweenWindowAndVirtual));
                            }
                            else
                            {
                                _lastCtrlTapTick = now;
                            }
                        }
                    }
                }
                else if (isDown)
                {
                    if (_ctrlDown) _ctrlChordUsed = true;
                    _lastCtrlTapTick = 0;
                }
            }
        }
        catch { }
        return CallNextHookEx(_llKeyboardHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 光标在窗口 client area 且能映射到虚拟屏位置 -> 把鼠标移到虚拟屏对应位置；
    /// 光标在虚拟屏区域内 -> 把鼠标移回窗口 client area 对应位置。全局快捷键触发。
    /// </summary>
    public void JumpCursorBetweenWindowAndVirtual()
    {
        if (!_outputReady || _applyingResolution || !IsVisible || WindowState == WindowState.Minimized) return;
        try
        {
            if (!GetCursorPos(out var cp)) return;
            if (!Host.TryGetSourceSize(out var srcW, out var srcH)) return;
            if (!Host.TryGetChildSize(out var childW, out var childH) || childW <= 0 || childH <= 0) return;
            if (!Host.TryGetChildScreenOrigin(out var originX, out var originY)) return;
            RefreshOutputBounds();
            var screen = _outputBounds;
            var (scaleX, scaleY) = ScreenRenderer.ComputeScale(srcW, srcH, childW, childH);
            var imgW = childW * scaleX;
            var imgH = childH * scaleY;
            var ox = (childW - imgW) / 2;
            var oy = (childH - imgH) / 2;

            // 1) 光标在虚拟屏区域 -> 移回窗口 client 对应位置
            if (cp.X >= screen.Left && cp.X < screen.Right && cp.Y >= screen.Top && cp.Y < screen.Bottom)
            {
                var lx = cp.X - screen.Left;
                var ly = cp.Y - screen.Top;
                var cx = ox + lx * (imgW / srcW);
                var cy = oy + ly * (imgH / srcH);
                var tx = originX + (int)Math.Round(cx);
                var ty = originY + (int)Math.Round(cy);
                SetCursorPos(tx, ty);
                _log.Info($"jump: virtual ({cp.X},{cp.Y}) -> window client ({tx},{ty})");
                return;
            }

            // 2) 光标在窗口 client area（且在图像区域内）-> 移到虚拟屏对应位置
            var clx = cp.X - originX;
            var cly = cp.Y - originY;
            if (clx < 0 || cly < 0 || clx >= childW || cly >= childH)
            {
                _log.Info($"jump ignored: cursor ({cp.X},{cp.Y}) not in client area");
                return;
            }
            if (clx < ox || cly < oy || clx >= ox + imgW || cly >= oy + imgH)
            {
                _log.Info("jump ignored: cursor in letterbox area");
                return;
            }
            var vx = (int)Math.Round((clx - ox) * (srcW / imgW));
            var vy = (int)Math.Round((cly - oy) * (srcH / imgH));
            vx = Math.Clamp(vx, 0, srcW - 1);
            vy = Math.Clamp(vy, 0, srcH - 1);
            var vtx = screen.Left + vx;
            var vty = screen.Top + vy;
            SetCursorPos(vtx, vty);
            _log.Info($"jump: window client ({cp.X},{cp.Y}) -> virtual ({vtx},{vty})");
        }
        catch (Exception ex)
        {
            _log.Warn($"jump cursor failed: {ex.Message}");
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(WndProc);
            if (_doubleTapCtrlEnabled) InstallCtrlDoubleTapHook();
        }
        catch (Exception ex)
        {
            _log.Warn($"hook failed: {ex.Message}");
        }
    }
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmParentNotify = 0x0210;
        if (msg == WmParentNotify)
        {
            var childEvent = (int)((long)wParam & 0xFFFF);
            if (childEvent == 0x0204) // WM_RBUTTONDOWN from child (render host)
            {
                Dispatcher.BeginInvoke(new Action(() => ContextMenuRequested?.Invoke()));
                return IntPtr.Zero;
            }
            if (childEvent == 0x0201) // WM_LBUTTONDOWN from child -> 自行判定双击
            {
                var lp = lParam.ToInt64();
                var sx = (short)(lp & 0xFFFF);
                var sy = (short)((lp >> 16) & 0xFFFF);
                var now = Environment.TickCount64;
                var dt = (long)GetDoubleClickTime();
                var cx = Math.Max(2, GetSystemMetrics(36)); // SM_CXDOUBLECLK
                var cy = Math.Max(2, GetSystemMetrics(37)); // SM_CYDOUBLECLK
                var isDouble = _lastChildClickTick != 0
                    && now - _lastChildClickTick <= dt
                    && Math.Abs(sx - _lastChildClickX) <= cx
                    && Math.Abs(sy - _lastChildClickY) <= cy;
                if (isDouble)
                {
                    _lastChildClickTick = 0;
                    Dispatcher.BeginInvoke(new Action(OnChildClientDoubleClick));
                }
                else
                {
                    _lastChildClickTick = now;
                    _lastChildClickX = sx;
                    _lastChildClickY = sy;
                }
            }
        }

        const int WmDpiChanged = 0x02E0;
        if (msg == WmDpiChanged)
        {
            try
            {
                var newDpi = (long)wParam & 0xFFFF;
                var rect = Marshal.PtrToStructure<NativeRect>(lParam);
                _log.Info($"WM_DPICHANGED (hook) dpi={newDpi} suggested=({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");
            }
            catch { }
        }

        const int WmEnterSizeMove = 0x0231;
        const int WmExitSizeMove = 0x0232;
        if (msg == WmEnterSizeMove)
        {
            _dragging = true;
            _dragSizeChanged = false;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            _dragStartW = (int)(Host.ActualWidth * dpi);
            _dragStartH = (int)(Host.ActualHeight * dpi);
            _log.Info($"WM_ENTERSIZEMOVE size={_dragStartW}x{_dragStartH}");
        }
        else if (msg == WmExitSizeMove)
        {
            _dragging = false;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var cw = (int)(Host.ActualWidth * dpi);
            var ch = (int)(Host.ActualHeight * dpi);
            _log.Info($"WM_EXITSIZEMOVE size={cw}x{ch} changed={_dragSizeChanged} applying={_applyingResolution}");
            if (!_dragSizeChanged || _applyingResolution)
            {
                HideOverlay();
                if (_currentMode is { } m0 && (m0.Width != cw || m0.Height != ch)) Host.Restart(_output);
                return IntPtr.Zero;
            }
            if (_currentMode is { } m1 && m1.Width == cw && m1.Height == ch)
            {
                HideOverlay();
                return IntPtr.Zero;
            }
            _ = ApplyFromWindowSizeAsync("exitsizemove");
        }
        return IntPtr.Zero;
    }
    private async Task ApplyFromWindowSizeAsync(string trigger)
    {
        if (!_outputReady || !_settings.PixelPerfect || _applyingResolution) return;
        if (!Host.TryGetChildSize(out var w, out var h)) return;
        _log.Info($"match size trigger={trigger} child={w}x{h} current={_currentMode}");
        if (w < 320 || h < 200) return;
        if (_currentMode is { } cur && cur.Width == w && cur.Height == h)
        {
            HideOverlay();
            return;
        }
        await ApplyCustomResolutionAsync(w, h);
    }

    private async Task ApplyCustomResolutionAsync(int w, int h)
    {
        if (!_outputReady || _applyingResolution) return;
        _applyingResolution = true;
        try
        {
            SaveWindowPlacement();
            var hz = GetWindowMonitorRefresh();
            ShowOverlay($"Applying {w} × {h} @ {hz} Hz");
            _cursor.Update(0, 0, false);
            _log.Info($"custom resolution: begin {w}x{h}@{hz} mem={MemoryText()}");

            if (!ParsecDependency.WriteCustomResolution(w, h, hz, _log))
            {
                _log.Warn("custom resolution: registry failed");
                await SnapStandardModeAsync();
                return;
            }

            // 重插会触发系统重新布局显示器（窗口可能被系统挪动）→ 期间隐藏窗口，结束后原位显示
            _hiddenForApply = true;
            Hide();
            string replugError = "";
            var replugOk = await Task.Run(() =>
            {
                var ok = ParsecHost.TryReplug(out var err, _log);
                replugError = err;
                return ok;
            });
            if (!replugOk)
            {
                _log.Warn($"custom resolution: replug failed: {replugError}");
                await SnapStandardModeAsync();
                return;
            }

            DisplayOutput? output = null;
            for (var i = 0; i < 25 && output is null; i++)
            {
                await Task.Delay(400);
                output = VirtualOutput.Find(OutputCatalog.Enumerate());
            }
            if (output is null)
            {
                _log.Warn("custom resolution: display did not reappear");
                await SnapStandardModeAsync();
                return;
            }

            _output = output;
            Host.Restart(output);
            await Task.Delay(600);

            var target = new DisplayMode(w, h, hz);
            // 等模式列表出现自定义分辨率
            var modeReady = false;
            for (var i = 0; i < 20 && !modeReady; i++)
            {
                await Task.Delay(300);
                modeReady = DisplayModes.GetModes(output.ShortName).Any(m => m.Width == w && m.Height == h);
            }
            _log.Info($"custom mode present={modeReady} for {w}x{h}");
            var ok = false;
            for (var i = 0; i < 10 && !ok; i++)
            {
                ok = DisplayModes.TrySet(output.ShortName, target);
                if (!ok) await Task.Delay(300);
            }
            if (!ok)
            {
                target = new DisplayMode(w, h, 60);
                for (var i = 0; i < 6 && !ok; i++)
                {
                    ok = DisplayModes.TrySet(output.ShortName, target);
                    if (!ok) await Task.Delay(300);
                }
            }

            _currentMode = target;
            UpdateTitle();
            RefreshOutputBounds();
            ReleaseCapture();
            await Task.Delay(300);
            if (Host.TryGetChildSize(out var actualW, out var actualH) && (actualW != w || actualH != h))
            {
                var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                var chromeW = Width - Host.ActualWidth;
                var chromeH = Height - Host.ActualHeight;
                _log.Info($"post-apply size mismatch actual={actualW}x{actualH} target={w}x{h}, adjusting window once");
                Width = w / scale + chromeW;
                Height = h / scale + chromeH;
            }
                var snapAfter = ParsecHost.VirtualDisplaySnapshot();
            _log.Info($"custom resolution: applied {w}x{h} ok={ok} as {output.ShortName} virtualDisplays active={snapAfter.Count} nodes={snapAfter.Nodes} [{snapAfter.Names}] mem={MemoryText()}");
            if (!ok) await SnapStandardModeAsync();
        }
        catch (Exception ex)
        {
            _log.Warn($"custom resolution failed: {ex}");
            await SnapStandardModeAsync();
        }
        finally
        {
            HideOverlay();
            System.Windows.Input.Mouse.OverrideCursor = null;
            ReleaseCapture();
            RestoreWindowPlacement();
            if (_hiddenForApply && !_exiting)
            {
                _hiddenForApply = false;
                Show();
                RestoreWindowPlacement();
            }
            _applyingResolution = false;
        }
    }

    /// <summary>回退：选最近的标准模式并让窗口吸附到该尺寸。</summary>
    private async Task SnapStandardModeAsync()
    {
        try
        {
            if (!Host.TryGetChildSize(out var w, out var h)) return;
            var modes = DisplayModes.GetModes(_output.ShortName);
            if (modes.Count == 0) return;
            var targetAspect = (double)w / h;
            DisplayMode? best = null;
            var bestScore = double.MaxValue;
            foreach (var mode in modes.GroupBy(m => (m.Width, m.Height)).Select(g => g.OrderByDescending(m => m.Refresh).First()))
            {
                var aspectDiff = Math.Abs(mode.Aspect - targetAspect) / targetAspect;
                var pixelRatio = Math.Abs((double)(mode.Width * mode.Height) / (w * h) - 1.0);
                var score = aspectDiff * 2 + pixelRatio;
                if (score < bestScore) { bestScore = score; best = mode; }
            }
            if (best is null) return;
            var target = new DisplayMode(best.Value.Width, best.Value.Height, 60);
            if (DisplayModes.TrySet(_output.ShortName, target))
            {
                _currentMode = target;
                UpdateTitle();
                _log.Info($"fallback: resolution only {target} (window untouched)");
            }
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _log.Warn($"fallback snap failed: {ex.Message}");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ReleaseCapture();

    /// <summary>托盘菜单"Fit Resolution to Window"：把虚拟屏分辨率同步为当前窗口客户区尺寸。</summary>
    /// <summary>启动完成后自动执行一次 Fit Resolution to Window。</summary>
    public void AutoFitAfterStartup()
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await Task.Delay(700);
                if (!_outputReady) return;
                var (w, h) = GetFitResolution();
                if (!IsResolutionSupported(w, h)) return;
                if (_currentMode is { } m && m.Width == w && m.Height == h)
                {
                    _log.Info($"startup fit: already {w}x{h}");
                    return;
                }
                _log.Info($"startup fit: request {w}x{h}");
                SyncResolutionToWindow(1.0);
            }
            catch (Exception ex)
            {
                _log.Warn($"startup fit failed: {ex.Message}");
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>按 Normal 基准的倍率执行 Fit（1.0=Normal，0.5=减半，2/4/8=放大）。</summary>
    public async void SyncResolutionToWindow(double scaleFactor = 1.0)
    {
        if (!_outputReady || _applyingResolution) return;
        try
        {
            var (bw, bh) = GetFitResolution();
            var w = Math.Max(1, (int)Math.Round(bw * scaleFactor));
            var h = Math.Max(1, (int)Math.Round(bh * scaleFactor));
            if (!IsResolutionSupported(w, h))
            {
                _log.Warn($"sync resolution: factor={scaleFactor} target={w}x{h} unsupported -> ignored");
                return;
            }
            if (_currentMode is { } m && m.Width == w && m.Height == h)
            {
                _log.Info($"sync resolution: already {w}x{h} factor={scaleFactor}");
                return;
            }
            _log.Info($"sync resolution: request {w}x{h} hz={GetWindowMonitorRefresh()} factor={scaleFactor}");
            await ApplyCustomResolutionAsync(w, h);
        }
        catch (Exception ex)
        {
            _log.Warn($"sync resolution failed: {ex.Message}");
        }
    }

    private void AttachSessionHooks()
    {
        if (_sessionHooksAttached) return;
        _sessionHooksAttached = true;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }
        catch (Exception ex)
        {
            _log.Warn($"session hooks failed: {ex.Message}");
        }
    }

    private void DetachSessionHooks()
    {
        if (!_sessionHooksAttached) return;
        _sessionHooksAttached = false;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        }
        catch { }
    }

    private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason != Microsoft.Win32.SessionSwitchReason.SessionUnlock &&
            e.Reason != Microsoft.Win32.SessionSwitchReason.ConsoleConnect)
        {
            return;
        }

        _log.Info($"session switch: {e.Reason} -> restarting capture");
        Dispatcher.BeginInvoke(new Action(RecoverAfterUnlock), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _log.Info("display settings changed -> restarting capture");
        Dispatcher.BeginInvoke(new Action(RecoverAfterUnlock), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void RecoverAfterUnlock()
    {
        if (!_outputReady || _applyingResolution) return;
        try
        {
            var output = VirtualOutput.Find(OutputCatalog.Enumerate());
            if (output is null)
            {
                _log.Warn("virtual display missing after session change, trying to recreate");
                ParsecHost.Ensure(_log);
                ParsecHost.ResetToSingleDisplay(_log);
                for (var i = 0; i < 10 && output is null; i++)
                {
                    Thread.Sleep(400);
                    output = VirtualOutput.Find(OutputCatalog.Enumerate());
                }
            }

            if (output is null)
            {
                _log.Warn("still no virtual display after reconnect attempts");
                return;
            }

            _output = output;
            RefreshOutputBounds();
            Host.Restart(output);
            _log.Info($"capture restarted on {output.ShortName}");
        }
        catch (Exception ex)
        {
            _log.Warn($"recover failed: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hWnd, nint after, int x, int y, int cx, int cy, uint flags);

    private NativeRect _savedPlacementRect;
    private WindowState _savedPlacementState = WindowState.Normal;

    [StructLayout(LayoutKind.Sequential)] private struct WinPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct WinRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public WinPoint MinPosition;
        public WinPoint MaxPosition;
        public WinRect NormalPosition;
    }
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    /// <summary>启动时按物理像素恢复窗口位置/大小（PerMonitorV2 下跨 DPI/多屏不会错位）。</summary>
    private void ApplyStartupPlacement()
    {
        try
        {
            if (!_settings.WindowRectInPixels) return;
            var w = _settings.WindowWidth;
            var h = _settings.WindowHeight;
            var x = _settings.WindowX;
            var y = _settings.WindowY;
            if (w < 480 || h < 320) return;
            var vx = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
            var vy = GetSystemMetrics(77);
            var vw = GetSystemMetrics(78);
            var vh = GetSystemMetrics(79);
            if (vw > 0 && vh > 0)
            {
                if (x > vx + vw - 120) x = vx + vw - 120;
                if (y > vy + vh - 80) y = vy + vh - 80;
                if (x + w < vx + 120) x = vx;
                if (y + h < vy + 80) y = vy;
            }
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                SetWindowPos(hwnd, 0, x, y, w, h, 0x0004 | 0x0010);
                _log.Info($"startup placement (px): {x},{y} {w}x{h}");
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"startup placement failed: {ex.Message}");
        }
    }
    private void SaveWindowPlacement()
    {
        try
        {
            _savedPlacementState = WindowState;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (WindowState == WindowState.Maximized)
            {
                var rb = RestoreBounds;
                _savedPlacementRect = new NativeRect
                {
                    Left = (int)rb.Left, Top = (int)rb.Top,
                    Right = (int)(rb.Left + rb.Width), Bottom = (int)(rb.Top + rb.Height),
                };
            }
            else if (hwnd != 0 && GetWindowRect(hwnd, out var r))
            {
                _savedPlacementRect = r;
            }
            _haveSavedPlacement = true;
        }
        catch { }
    }

    private void RestoreWindowPlacement()
    {
        if (!_haveSavedPlacement) return;
        _haveSavedPlacement = false;
        ApplySavedPlacement();
        _ = RetryApplySavedPlacementAsync();
    }

    private void ApplySavedPlacement()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0) return;
            _suppressStateChange = true;
            var w = Math.Max(100, _savedPlacementRect.Right - _savedPlacementRect.Left);
            var h = Math.Max(100, _savedPlacementRect.Bottom - _savedPlacementRect.Top);
            if (_savedPlacementState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                SetWindowPos(hwnd, 0, _savedPlacementRect.Left, _savedPlacementRect.Top, w, h, 0x0004 | 0x0010);
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = WindowState.Normal;
                SetWindowPos(hwnd, 0, _savedPlacementRect.Left, _savedPlacementRect.Top, w, h, 0x0004 | 0x0010);
            }
        }
        catch { }
        finally
        {
            _suppressStateChange = false;
        }
    }

    private async Task RetryApplySavedPlacementAsync()
    {
        // 分辨率切换后显示器配置可能延迟生效并再次挪动窗口：随后几秒内校正几次
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(400);
            if (_applyingResolution || _exiting) return;
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == 0) return;
                if (_savedPlacementState == WindowState.Maximized)
                {
                    if (WindowState != WindowState.Maximized)
                    {
                        ApplySavedPlacement();
                    }
                    else
                    {
                        var rb = RestoreBounds;
                        var moved = Math.Abs(rb.Left - _savedPlacementRect.Left) > 4 || Math.Abs(rb.Top - _savedPlacementRect.Top) > 4;
                        if (moved) ApplySavedPlacement();
                    }
                }
                else if (GetWindowRect(hwnd, out var r))
                {
                    var moved = Math.Abs(r.Left - _savedPlacementRect.Left) > 4 || Math.Abs(r.Top - _savedPlacementRect.Top) > 4;
                    if (moved) ApplySavedPlacement();
                }
            }
            catch { }
        }
    }
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_suppressStateChange || _applyingResolution || !_settings.PixelPerfect) return;
        if (WindowState == WindowState.Minimized) return;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (_applyingResolution || WindowState == WindowState.Minimized) return;
                var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                var w = (int)(Host.ActualWidth * dpi);
                var h = (int)(Host.ActualHeight * dpi);
                if (w < 320 || h < 200) return;
                if (_currentMode is { } m && m.Width == w && m.Height == h) return;
                _log.Info($"state change -> {WindowState} size={w}x{h}");
                await ApplyCustomResolutionAsync(w, h);
            }
            catch (Exception ex)
            {
                _log.Warn($"state change apply failed: {ex.Message}");
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ShowOverlay(string text) => Host.SetPlaceholder(text);

    private void HideOverlay() => Host.SetPlaceholder(null);
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        UninstallCtrlDoubleTapHook();
        DetachSessionHooks();
        SetThreadExecutionState(0x80000000);
        _cursorTimer.Stop();
        _titleTimer.Stop();
        _cursor.Dispose();
        var closeHwnd = new WindowInteropHelper(this).Handle;
        var wp = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (closeHwnd != 0 && GetWindowPlacement(closeHwnd, ref wp))
        {
            _settings.WindowX = wp.NormalPosition.Left;
            _settings.WindowY = wp.NormalPosition.Top;
            _settings.WindowWidth = wp.NormalPosition.Right - wp.NormalPosition.Left;
            _settings.WindowHeight = wp.NormalPosition.Bottom - wp.NormalPosition.Top;
            _settings.WindowRectInPixels = true;
        }
        else
        {
            _settings.WindowX = (int)Left;
            _settings.WindowY = (int)Top;
            _settings.WindowWidth = (int)Width;
            _settings.WindowHeight = (int)Height;
        }
        _settings.AlwaysOnTop = Topmost;
        _settings.Save();
    }

    public void ExitApplication()
    {
        _exiting = true;
        try { Close(); } catch { }
        // ShutdownMode=OnExplicitShutdown，关闭窗口后必须显式退出应用（否则托盘 Exit 无效）
        System.Windows.Application.Current?.Shutdown();
    }

    /// <summary>从托盘打开隐藏的窗口。</summary>
    public void ShowFromTray()
    {
        try
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0) SetForegroundWindow(hwnd);
            _log.Info("tray: show window");
        }
        catch (Exception ex) { _log.Warn($"show from tray failed: {ex.Message}"); }
    }

    /// <summary>从最小化恢复并激活（双击托盘时窗口处于最小化）。</summary>
    public void RestoreFromTray()
    {
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0) SetForegroundWindow(hwnd);
            _log.Info("tray: restore from minimized");
        }
        catch (Exception ex) { _log.Warn($"restore from tray failed: {ex.Message}"); }
    }

    /// <summary>关闭到托盘（等价于点 X）。</summary>
    public void HideToTray()
    {
        try
        {
            Hide();
            _log.Info("tray: hide to tray");
        }
        catch { }
    }

    public void ToggleTopMost()
    {
        Topmost = !Topmost;
        _settings.AlwaysOnTop = Topmost;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointI p);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)] private struct PointI { public int X, Y; }

    private int _cursorDbg;
    private DispatcherTimer? _pixelDebounce;
    private bool _applyingPixel;
    private bool _applyingResolution;
    private bool _sessionHooksAttached;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
    private bool _suppressStateChange;
    private bool _haveSavedPlacement;
    private bool _hiddenForApply;
    private WindowState _savedState = WindowState.Normal;
    private double _savedLeft, _savedTop, _savedWidth, _savedHeight;
    private bool _dragging;
    private bool _dragSizeChanged;
    private int _dragStartW, _dragStartH;
    private DisplayMode? _currentMode;
    private DisplayRect _outputBounds;
    private int _boundsRefreshTicks;

    private void UpdateCursor()
    {
        try
        {
            if (_cursorDbg < 3) { _cursorDbg++; _log.Info($"cursor tick loaded={IsLoaded} shape={Host.TryGetCursorShape(out _, out _, out _, out _, out _)}"); }
            if (!IsLoaded || !IsVisible || !_outputReady) { _cursor.Update(0, 0, false); return; }
            if (++_boundsRefreshTicks % 30 == 0) { RefreshOutputBounds(); UpdateTitle(); }
            var hasShape = Host.TryGetCursorShape(out var bgra, out var w, out var h, out var hx, out var hy) && bgra is not null;
            if (hasShape && !ReferenceEquals(bgra, _lastCursorBgra))
            {
                _cursor.SetShape(bgra!, w, h, hx, hy);
                _lastCursorBgra = bgra;
            }
            else if (!hasShape && _fallbackCursor is null)
            {
                return;
            }

            if (!GetCursorPos(out var p)) return;
            var screen = _outputBounds;
            if (p.X < screen.Left || p.X >= screen.Right || p.Y < screen.Top || p.Y >= screen.Bottom)
            {
                if (_cursorDbg < 8) { _cursorDbg++; _log.Info($"cursor out of output: ({p.X},{p.Y})"); }
                _cursor.Update(0, 0, false);
                return;
            }

            if (_cursorDbg < 8) { _cursorDbg++; _log.Info($"cursor pos=({p.X},{p.Y}) out=({screen.Left},{screen.Top},{screen.Right},{screen.Bottom}) host={Host.ActualWidth:F0}x{Host.ActualHeight:F0}"); }
            var localX = p.X - screen.Left;
            var localY = p.Y - screen.Top;
            // 光标映射统一用物理像素：Host 尺寸(DIP) × DPI 缩放，和子窗口屏幕原点/帧尺寸一致
            var hostDpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var hostW = Host.ActualWidth * hostDpi;
            var hostH = Host.ActualHeight * hostDpi;
            if (hostW <= 0 || hostH <= 0) return;
            if (!Host.TryGetSourceSize(out var srcW, out var srcH)) return;
            var (scaleX, scaleY) = ScreenRenderer.ComputeScale(srcW, srcH, (int)hostW, (int)hostH);
            var imgW = hostW * scaleX;
            var imgH = hostH * scaleY;
            var ox = (hostW - imgW) / 2;
            var oy = (hostH - imgH) / 2;
            var clientX = ox + localX * (imgW / srcW);
            var clientY = oy + localY * (imgH / srcH);
            if (!Host.TryGetChildScreenOrigin(out var originX, out var originY)) return;
            var screenX = originX + (int)clientX;
            var screenY = originY + (int)clientY;
            _cursor.Update(screenX, screenY, true);
            _cursorTicks++;
            if (_cursorTicks == 1) _log.Info($"cursor overlay first update at ({screenX},{screenY}) origin=({originX},{originY}) dda={hasShape}");
        }
        catch (Exception ex)
        {
            if (_cursorDbg < 5) { _cursorDbg++; _log.Error($"cursor update error: {ex}"); }
        }
    }
}

























































































