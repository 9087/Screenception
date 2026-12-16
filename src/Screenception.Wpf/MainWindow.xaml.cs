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
    // 高刷光标 overlay：由 Raw Input（鼠标轮询率）直接驱动，不再只靠 16ms 的 WPF 定时器
    private readonly System.Diagnostics.Stopwatch _cursorClock = System.Diagnostics.Stopwatch.StartNew();
    private long _lastCursorFastMs;
    private long _cursorFastUpdates;
    private bool _cursorOverlayVisible;
    private int _lastCursorOverlayX, _lastCursorOverlayY;
    private int _cursorShapeVersion;
    private int _lastCursorShapeDrawn;
    private bool _cursorMapValid;
    private double _cursorMapBaseX, _cursorMapBaseY, _cursorMapScaleX, _cursorMapScaleY;
    private const int CursorFastMinIntervalMs = 4; // 最快约 250Hz，避免 1000Hz 鼠标把 UI 线程刷爆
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
        _autoPortalEnabled = _settings.AutoPortal;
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
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) HideToTray(); };
        DpiChanged += (_, e) =>
        {
            _log.Info($"dpi changed: {e.OldDpi.DpiScaleX:F2} -> {e.NewDpi.DpiScaleX:F2} window={ActualWidth:F0}x{ActualHeight:F0} monitor={CurrentMonitorDevice()}");
        };
        PreviewMouseRightButtonUp += (_, e) =>
        {
            // 只保留标题栏右键菜单；画面区右键交给虚拟屏上的目标窗口（原生行为）
            var src = e.OriginalSource as DependencyObject;
            var inTitleBar = src is not null && (ReferenceEquals(src, AppTitleBar) || AppTitleBar.IsAncestorOf(src));
            if (!inTitleBar)
            {
                var pos = e.GetPosition(this);
                inTitleBar = pos.Y >= 0 && pos.Y <= AppTitleBar.ActualHeight;
            }
            if (inTitleBar)
            {
                ContextMenuRequested?.Invoke();
                e.Handled = true;
            }
        };
        _cursorTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
        _cursorTimer.Tick += (_, _) => UpdateCursor();
        if (_fallbackCursor is not null) _cursor.SetShape(_fallbackCursor, VirtualCursor.Width, VirtualCursor.Height, 0, 0);
        _currentMode = null;
        _outputBounds = new DisplayRect(0, 0, 1, 1);
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => { LogEnvironment(); WidenResizeBorders(); ApplyStartupPlacement(); StartScreenProbe(); };
        AttachSessionHooks();
        SetThreadExecutionState(0x80000003); // CONTINUOUS | SYSTEM_REQUIRED | DISPLAY_REQUIRED
        _cursorTimer.Start();
        _titleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _titleTimer.Tick += (_, _) => { UpdateTitle(); LogStateIfChanged(); };
        _titleTimer.Start();
        Title = "Screenception";
        Host.SetPlaceholder("Preparing virtual display…");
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
            sb.AppendLine($"taskbar: {TaskbarSettingsText()}");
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
            sb.AppendLine($"renderProbe: probed={Host.ProbedFrameCount} whiteFrames={Host.WhiteFrameCount} blackFrames={Host.BlackFrameCount} last='{Host.LastFrameProbe}'");
            sb.AppendLine($"screenProbe: probed={Interlocked.Read(ref _screenProbed)} whiteFrames={Interlocked.Read(ref _screenWhite)} last='{_lastScreenProbe}'");
            sb.AppendLine($"portal: enabled={_autoPortalEnabled} inside={_portalInside} guard={_portalGuard}({_portalGuardEdge}) warpPending={_portalWarpPending}(kind={_portalWarpKind}) entries={Interlocked.Read(ref _portalEntries)} adopts={Interlocked.Read(ref _portalAdopts)} exits={Interlocked.Read(ref _portalExits)} edgeExits={Interlocked.Read(ref _portalEdgeExits)} guardHits={Interlocked.Read(ref _portalGuardCount)} buttonsDown={_rawButtonsDown} lastInside=({_portalLastInsideX},{_portalLastInsideY}) valid={_portalLastInsideValid} last='{_portalLastLog}'");
            sb.AppendLine($"cursor: fastUpdates={Interlocked.Read(ref _cursorFastUpdates)} ticks={_cursorTicks} shapeVer={_cursorShapeVersion} intervalMs={CursorFastMinIntervalMs} overlayVisible={_cursorOverlayVisible} mapValid={_cursorMapValid}");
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
                    int lines = 0, renderErr = 0, replugFail = 0, recoverFail = 0, settingsChanged = 0, fitBegin = 0, placeholderFail = 0, waitTimeout = 0, sessionSwitch = 0, screenWhite = 0, portalEvents = 0;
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
                            if (line.Contains("screen probe: WHITE")) screenWhite++;
                            if (line.Contains("portal:")) portalEvents++;
                            if (line.Contains("[WARN]") || line.Contains("[ERROR]"))
                            {
                                if (warnLines.Count >= 15) warnLines.Dequeue();
                                warnLines.Enqueue(line);
                            }
                        }
                    }
                    sizeKb = new FileInfo(wlog).Length / 1024;
                    sb.AppendLine($"logStats: sizeKB={sizeKb} lines={lines} fitBegins={fitBegin} renderErrors={renderErr} settingsChanged={settingsChanged} replugFailed={replugFail} recoverFailed={recoverFail} placeholderInitFailed={placeholderFail} waitTimeouts={waitTimeout} sessionSwitches={sessionSwitch} screenProbeWhites={screenWhite} portalEvents={portalEvents}");
                    if (warnLines.Count > 0)
                    {
                        sb.AppendLine("---- last warnings ----");
                        foreach (var w in warnLines) sb.AppendLine(w);
                    }
                }
            }
            catch { }
            try
            {
                var rlog = Path.Combine(Path.GetTempPath(), "screenception-render.log");
                if (File.Exists(rlog))
                {
                    int rLines = 0, rWhite = 0, rBlack = 0, rErr = 0;
                    using var fs = new FileStream(rlog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    while (sr.ReadLine() is { } line)
                    {
                        rLines++;
                        if (line.Contains("frame probe: WHITE")) rWhite++;
                        if (line.Contains("frame probe: black")) rBlack++;
                        if (line.Contains("render error")) rErr++;
                    }
                    sb.AppendLine($"renderLogStats: lines={rLines} frameProbeWhites={rWhite} frameProbeBlacks={rBlack} renderErrors={rErr}");
                }
            }
            catch { }
            sb.AppendLine("---- wpf log tail ----");
            sb.AppendLine(Tail(Path.Combine(Path.GetTempPath(), "screenception-wpf.log"), 120));
            sb.AppendLine("---- render log tail ----");
            sb.AppendLine(Tail(Path.Combine(Path.GetTempPath(), "screenception-render.log"), 80));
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
            _log.Info($"taskbar settings: {TaskbarSettingsText()}");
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
    private string _taskbarMonitor = "";
    private string _dragStartMonitor = "";
    private bool _taskbarRefreshInProgress;
    // 屏幕像素探针：直接在屏幕合成结果上采样，判断“白闪”是否真的显示到了屏幕上
    // （与 RenderHost 的捕获帧探针对照：捕获帧白 vs 屏幕白，就能定位是内容/DDA 还是显示层）。
    private Thread? _screenProbeThread;
    private volatile bool _screenProbeRunning;
    private long _screenProbed, _screenWhite;
    private long _lastScreenWhiteLogTick;
    private volatile string _lastScreenProbe = "";
    // Auto Portal：光标进入画面区 → 自动移到虚拟屏对应位置；从虚拟屏边缘移出 → 自动回到窗口。
    private bool _autoPortalEnabled;
    private bool _portalInside;
    private bool _portalGuard;
    private int _portalGuardEdge; // bit: 1 left, 2 right, 4 top, 8 bottom
    private bool _portalWarpPending;
    private int _portalWarpKind; // 1 = 进入虚拟屏, 2 = 退出回窗口
    private int _portalWarpTargetX, _portalWarpTargetY;
    private int _portalEnterSrcX, _portalEnterSrcY;
    private int _portalWarpAttempts;
    private int _portalWarpStable;
    private int _portalWarpEdges;
    private bool _portalWarpEdgePush;
    private int _portalWarpVx, _portalWarpVy;
    private int _portalWarpDbgLastX, _portalWarpDbgLastY, _portalWarpDbgCurX, _portalWarpDbgCurY, _portalWarpDbgRawDx, _portalWarpDbgRawDy;
    private DispatcherTimer? _portalWarpTimer;
    private int _portalLastX, _portalLastY;
    private int _portalLastInsideX, _portalLastInsideY;
    private bool _portalLastInsideValid;
    private int _portalEntryX, _portalEntryY;
    private long _portalEntries, _portalAdopts, _portalExits, _portalEdgeExits, _portalGuardCount;
    private uint _rawButtonsDown;
    private bool _rawAbsLogged;
    private nint _rawInputBuf;
    private const int RawInputBufferSize = 256;
    private volatile string _portalLastLog = "";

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

    public bool AutoPortalEnabled => _autoPortalEnabled;

    public void ToggleAutoPortal()
    {
        _autoPortalEnabled = !_autoPortalEnabled;
        _settings.AutoPortal = _autoPortalEnabled;
        _settings.Save();
        if (!_autoPortalEnabled) ResetPortal(true);
        _log.Info($"setting: auto portal = {_autoPortalEnabled}");
    }

    // Raw Input：物理鼠标的相对位移（即使光标被屏幕/虚拟屏边缘夹住，lLastX/lLastY 仍持续变化），
    // 用于判断“光标已经到边缘、还在继续往外推 → 想移出去/想进入”。
    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice { public ushort UsagePage, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader { public uint Type, Size; public nint Device, WParam; }
    [StructLayout(LayoutKind.Explicit)]
    private struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public ushort ButtonData;
        [FieldOffset(8)] public uint RawButtons;
        [FieldOffset(12)] public int LastX;
        [FieldOffset(16)] public int LastY;
        [FieldOffset(20)] public uint ExtraInformation;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint numDevices, uint size);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(nint hRawInput, uint uiCommand, nint pData, ref uint pcbSize, uint cbSizeHeader);
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RidEvInputSink = 0x00000100;
    private const ushort RiTypeMouse = 0;
    private const ushort RiMouseMoveAbsolute = 0x0001;
    private const ushort RiMouseLeftDown = 0x0001, RiMouseLeftUp = 0x0002, RiMouseRightDown = 0x0004, RiMouseRightUp = 0x0008;
    private const ushort RiMouseMiddleDown = 0x0010, RiMouseMiddleUp = 0x0020, RiMouseX1Down = 0x0040, RiMouseX1Up = 0x0080;
    private const ushort RiMouseX2Down = 0x0100, RiMouseX2Up = 0x0200;
    private const int PortalEdgeLeft = 1, PortalEdgeRight = 2, PortalEdgeTop = 4, PortalEdgeBottom = 8;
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
            MaintainPortalState();
            var mon = CurrentMonitorDevice();
            TrackTaskbarMonitor(mon);
            var sig = $"state={WindowState} mon={mon} dpi={GetPhysicalScale():F2} winDpi={winDpi} winV2={winV2} rect=({r.Left},{r.Top},{r.Right},{r.Bottom}) wpf={ActualWidth:F0}x{ActualHeight:F0}";
            if (sig != _lastStateSig)
            {
                _lastStateSig = sig;
                _log.Info("window: " + sig);
            }
        }
        catch { }
    }

    /// <summary>
    /// Windows 11 在窗口被拖到另一台显示器后，有时不会把任务栏按钮搬到新显示器
    /// （“在窗口所在显示器的任务栏上显示应用按钮”模式下尤其跨 DPI 时）；双击托盘重新显示能纠正。
    /// 这里在检测到窗口所在显示器变化后，短暂重新注册任务栏按钮，让 Shell 按当前显示器放置它。
    /// </summary>
    private void TrackTaskbarMonitor(string mon)
    {
        try
        {
            if (string.IsNullOrEmpty(mon)) return;
            if (string.IsNullOrEmpty(_taskbarMonitor)) { _taskbarMonitor = mon; return; }
            if (_dragging || _applyingResolution || _exiting) return;
            if (mon == _taskbarMonitor) return;
            if (!IsVisible || WindowState != WindowState.Normal)
            {
                _taskbarMonitor = mon;
                return;
            }
            RefreshTaskbarButton(mon, "monitor-change");
        }
        catch { }
    }

    private async Task RefreshTaskbarIfMonitorChangedAsync(string reason)
    {
        try
        {
            await Task.Delay(200);
            if (_exiting || _applyingResolution || _dragging || !IsVisible || WindowState != WindowState.Normal) return;
            var mon = CurrentMonitorDevice();
            if (string.IsNullOrEmpty(mon) || mon == _taskbarMonitor) return;
            RefreshTaskbarButton(mon, reason);
        }
        catch (Exception ex)
        {
            _log.Warn($"taskbar refresh check failed: {ex.Message}");
        }
    }

    private void RefreshTaskbarButton(string mon, string reason)
    {
        if (_taskbarRefreshInProgress) return;
        if (_applyingResolution || _exiting || !IsVisible || WindowState != WindowState.Normal) return;
        _taskbarRefreshInProgress = true;
        var prev = _taskbarMonitor;
        _taskbarMonitor = mon;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0) return;
            _log.Info($"taskbar: monitor {prev} -> {mon} ({reason}); refreshing taskbar button [{TaskbarSettingsText()}]");
            // Windows 11 有时不会在跨屏拖动后把任务栏按钮搬到新显示器；
            // WPF 切换 ShowInTaskbar 会“隐藏→改扩展样式→显示”，等于让 Shell 重新登记任务栏按钮，
            // 重新登记时 Shell 会按窗口当前所在显示器放置它（窗口可能会极短促地闪一下）。
            ShowInTaskbar = false;
            ShowInTaskbar = true;
            if (IsVisible && WindowState == WindowState.Normal) SetForegroundWindow(hwnd);
            _log.Info("taskbar: button refreshed");
        }
        catch (Exception ex)
        {
            _log.Warn($"taskbar refresh failed: {ex.Message}");
            try { ShowInTaskbar = true; } catch { }
        }
        finally
        {
            _taskbarRefreshInProgress = false;
        }
    }

    private static string TaskbarSettingsText()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            var en = k?.GetValue("MMTaskbarEnabled");
            var mode = k?.GetValue("MMTaskbarMode");
            return $"MMTaskbarEnabled={en ?? "(default)"} MMTaskbarMode={mode ?? "(default)"}";
        }
        catch (Exception ex) { return "err:" + ex.Message; }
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
            var hwnd = new WindowInteropHelper(this).Handle;
            _source = HwndSource.FromHwnd(hwnd);
            _source?.AddHook(WndProc);
            var devices = new[]
            {
                new RawInputDevice { UsagePage = 0x01, Usage = 0x02, Flags = RidEvInputSink, Target = hwnd },
            };
            if (RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
            {
                _log.Info("raw input (mouse) registered for auto portal");
            }
            else
            {
                _log.Warn($"raw input registration failed: err={Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"source init / raw input failed: {ex.Message}");
        }
    }
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmInput)
        {
            try { HandleRawInput(lParam); } catch { }
            handled = true; // 仍需调用 DefWindowProc 让系统清理 Raw Input
            return DefWindowProc(hwnd, (uint)msg, wParam, lParam);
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
            _dragStartMonitor = CurrentMonitorDevice();
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            _dragStartW = (int)(Host.ActualWidth * dpi);
            _dragStartH = (int)(Host.ActualHeight * dpi);
            _log.Info($"WM_ENTERSIZEMOVE size={_dragStartW}x{_dragStartH} monitor={_dragStartMonitor}");
        }
        else if (msg == WmExitSizeMove)
        {
            _dragging = false;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var cw = (int)(Host.ActualWidth * dpi);
            var ch = (int)(Host.ActualHeight * dpi);
            var exitMonitor = CurrentMonitorDevice();
            _log.Info($"WM_EXITSIZEMOVE size={cw}x{ch} changed={_dragSizeChanged} applying={_applyingResolution} monitor={exitMonitor} startMon={_dragStartMonitor}");
            if (!_applyingResolution && exitMonitor != _taskbarMonitor)
            {
                _ = RefreshTaskbarIfMonitorChangedAsync("exitsizemove");
            }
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
            _cursorOverlayVisible = false;
            _log.Info($"custom resolution: begin {w}x{h}@{hz} mem={MemoryText()}");

            if (!ParsecDependency.WriteCustomResolution(w, h, hz, _log))
            {
                _log.Warn("custom resolution: registry failed");
                await SnapStandardModeAsync();
                return;
            }

            // 重插会触发系统重新布局显示器（窗口可能被系统挪动）→ 期间隐藏窗口，结束后原位显示
            ResetPortal(true);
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
        ResetPortal(true);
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
            if (_applyingResolution || _exiting || _dragging) return;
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
        if (WindowState == WindowState.Minimized)
        {
            ResetPortal(true);
            return;
        }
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
            ResetPortal(true);
            Hide();
            return;
        }

        ResetPortal(true);
        if (_rawInputBuf != 0)
        {
            try { Marshal.FreeHGlobal(_rawInputBuf); } catch { }
            _rawInputBuf = 0;
        }
        DetachSessionHooks();
        SetThreadExecutionState(0x80000000);
        _screenProbeRunning = false;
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
            ResetPortal(true);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeBmiHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref ProbeBmiHeader bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);

    private void StartScreenProbe()
    {
        if (_screenProbeThread is not null) return;
        _screenProbeRunning = true;
        _screenProbeThread = new Thread(ScreenProbeLoop) { IsBackground = true, Name = "screen-probe" };
        _screenProbeThread.Start();
    }

    private void ScreenProbeLoop()
    {
        const int size = 32;
        nint screenDc = 0, memDc = 0, dib = 0, oldObj = 0;
        var bmi = new ProbeBmiHeader
        {
            Size = (uint)Marshal.SizeOf<ProbeBmiHeader>(),
            Width = size,
            Height = -size,
            Planes = 1,
            BitCount = 32,
            Compression = 0,
        };
        var buf = new byte[size * size * 4];
        var failLogged = false;
        var firstLogged = false;
        try
        {
            screenDc = GetDC(0);
            memDc = CreateCompatibleDC(screenDc);
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, 0, 0);
            if (screenDc == 0 || memDc == 0 || dib == 0)
            {
                _log.Warn($"screen probe: GDI init failed (screenDc={screenDc} memDc={memDc} dib={dib})");
                return;
            }
            oldObj = SelectObject(memDc, dib);
            while (_screenProbeRunning)
            {
                try
                {
                    var child = Host.ChildHandle;
                    if (child != 0 && IsWindowVisible(child) &&
                        Host.TryGetChildScreenOrigin(out var ox, out var oy) &&
                        Host.TryGetChildSize(out var cw, out var ch) &&
                        cw >= size && ch >= size && ox > -1000 && oy > -1000)
                    {
                        var sx = ox + cw / 2 - size / 2;
                        var sy = oy + ch / 2 - size / 2;
                        if (BitBlt(memDc, 0, 0, size, size, screenDc, sx, sy, 0x00CC0020))
                        {
                            if (!firstLogged) { firstLogged = true; _log.Info($"screen probe: first sample at ({sx},{sy})"); }
                            Marshal.Copy(bits, buf, 0, buf.Length);
                            var white = 0;
                            long sum = 0;
                            var pixels = size * size;
                            for (var i = 0; i < buf.Length; i += 4)
                            {
                                var b = buf[i];
                                var g = buf[i + 1];
                                var r = buf[i + 2];
                                sum += (r + g + b) / 3;
                                if (r >= 232 && g >= 232 && b >= 232) white++;
                            }
                            var n = Interlocked.Increment(ref _screenProbed);
                            var wr = (double)white / pixels;
                            var mean = (double)sum / pixels;
                            _lastScreenProbe = $"frames={n} mean={mean:F0} white={wr:P0}";
                            if (wr >= 0.90)
                            {
                                var c = Interlocked.Increment(ref _screenWhite);
                                var now = Environment.TickCount64;
                                var prev = Interlocked.Read(ref _lastScreenWhiteLogTick);
                                if (now - prev > 250 && Interlocked.CompareExchange(ref _lastScreenWhiteLogTick, now, prev) == prev)
                                {
                                    _log.Warn($"screen probe: WHITE frame #{c} white={wr:P0} mean={mean:F0} at ({sx},{sy})");
                                }
                            }
                        }
                        else if (!failLogged)
                        {
                            failLogged = true;
                            _log.Warn($"screen probe: BitBlt failed at ({sx},{sy}) err={Marshal.GetLastWin32Error()}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!failLogged) { failLogged = true; _log.Warn($"screen probe error: {ex.Message}"); }
                }
                Thread.Sleep(6);
            }
        }
        catch { }
        finally
        {
            if (memDc != 0 && oldObj != 0) { try { SelectObject(memDc, oldObj); } catch { } }
            if (dib != 0) { try { DeleteObject(dib); } catch { } }
            if (memDc != 0) { try { DeleteDC(memDc); } catch { } }
            if (screenDc != 0) { try { ReleaseDC(0, screenDc); } catch { } }
        }
    }

    // ---------- Auto Portal：画面区 ↔ 虚拟屏 坐标映射与状态机 ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct PortalImageRect { public int Left, Top, Right, Bottom; }

    /// <summary>窗口里实际显示虚拟屏的画面区（不含黑边）在屏幕上的物理像素矩形 [Left,Right)×[Top,Bottom)。</summary>
    private bool TryGetImageRect(out PortalImageRect rect)
    {
        rect = default;
        try
        {
            if (!Host.TryGetSourceSize(out var srcW, out var srcH) || srcW <= 0 || srcH <= 0) return false;
            if (!Host.TryGetChildSize(out var childW, out var childH) || childW <= 0 || childH <= 0) return false;
            if (!Host.TryGetChildScreenOrigin(out var originX, out var originY)) return false;
            var (scaleX, scaleY) = ScreenRenderer.ComputeScale(srcW, srcH, childW, childH);
            var imgW = Math.Max(1, (int)Math.Round(childW * scaleX));
            var imgH = Math.Max(1, (int)Math.Round(childH * scaleY));
            var ox = (childW - imgW) / 2;
            var oy = (childH - imgH) / 2;
            rect = new PortalImageRect { Left = originX + ox, Top = originY + oy, Right = originX + ox + imgW, Bottom = originY + oy + imgH };
            return rect.Right > rect.Left && rect.Bottom > rect.Top;
        }
        catch { return false; }
    }

    private static bool InsideRect(PortalImageRect r, int x, int y) =>
        x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;

    private bool TryGetVirtualBounds(out int left, out int top, out int right, out int bottom)
    {
        left = _outputBounds.Left; top = _outputBounds.Top; right = _outputBounds.Right; bottom = _outputBounds.Bottom;
        return right > left && bottom > top;
    }

    private bool IsPointInVirtual(int x, int y)
    {
        return TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)
            && x >= vl && x < vr && y >= vt && y < vb;
    }

    [DllImport("user32.dll")] private static extern nint WindowFromPoint(WinPoint pt);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);

    private bool IsCursorOverOwnWindow(int x, int y)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0) return false;
            var w = WindowFromPoint(new WinPoint { X = x, Y = y });
            if (w == 0) return false;
            return GetAncestor(w, 2) == hwnd; // GA_ROOT
        }
        catch { return false; }
    }

    private bool TryMapImagePointToVirtual(int sx, int sy, out int vx, out int vy)
    {
        vx = vy = 0;
        if (!TryGetImageRect(out var rect) || !InsideRect(rect, sx, sy)) return false;
        if (!Host.TryGetSourceSize(out var srcW, out var srcH) || srcW <= 0 || srcH <= 0) return false;
        if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) return false;
        var imgW = rect.Right - rect.Left;
        var imgH = rect.Bottom - rect.Top;
        var x = vl + (long)(sx - rect.Left) * srcW / imgW;
        var y = vt + (long)(sy - rect.Top) * srcH / imgH;
        vx = (int)Math.Clamp(x, vl, vr - 1);
        vy = (int)Math.Clamp(y, vt, vb - 1);
        return true;
    }

    private bool TryMapVirtualPointToWindowScreen(PointI cp, out int tx, out int ty)
    {
        tx = ty = 0;
        if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) return false;
        if (cp.X < vl || cp.X >= vr || cp.Y < vt || cp.Y >= vb) return false;
        if (!TryGetImageRect(out var rect) || !Host.TryGetSourceSize(out var srcW, out var srcH) || srcW <= 0 || srcH <= 0) return false;
        var imgW = rect.Right - rect.Left;
        var imgH = rect.Bottom - rect.Top;
        tx = rect.Left + (int)Math.Round((double)(cp.X - vl) * imgW / srcW);
        ty = rect.Top + (int)Math.Round((double)(cp.Y - vt) * imgH / srcH);
        tx = Math.Clamp(tx, rect.Left, Math.Max(rect.Left, rect.Right - 1));
        ty = Math.Clamp(ty, rect.Top, Math.Max(rect.Top, rect.Bottom - 1));
        return true;
    }

    private bool IsRawPushingBeyondDesktop(PointI cp, int dx, int dy)
    {
        try
        {
            var vx = GetSystemMetrics(76); var vy = GetSystemMetrics(77);
            var vw = GetSystemMetrics(78); var vh = GetSystemMetrics(79);
            if (vw <= 0 || vh <= 0) return false;
            if (cp.X <= vx && dx < 0) return true;
            if (cp.X >= vx + vw - 1 && dx > 0) return true;
            if (cp.Y <= vy && dy < 0) return true;
            if (cp.Y >= vy + vh - 1 && dy > 0) return true;
            return false;
        }
        catch { return false; }
    }

    private bool IsRawInwardForGuard(int dx, int dy)
    {
        if ((_portalGuardEdge & PortalEdgeLeft) != 0 && dx <= 0) return false;
        if ((_portalGuardEdge & PortalEdgeRight) != 0 && dx >= 0) return false;
        if ((_portalGuardEdge & PortalEdgeTop) != 0 && dy <= 0) return false;
        if ((_portalGuardEdge & PortalEdgeBottom) != 0 && dy >= 0) return false;
        return true;
    }

    private void ClearPortalGuard(string reason)
    {
        if (!_portalGuard) return;
        _portalGuard = false;
        _portalGuardEdge = 0;
        _log.Info($"portal: guard cleared ({reason})");
    }

    private void ResetPortal(bool warpToWindow)
    {
        try
        {
            if (_portalInside && warpToWindow && GetCursorPos(out var cp))
            {
                if (TryMapVirtualPointToWindowScreen(cp, out var tx, out var ty)) SetCursorPos(tx, ty);
                else if (_portalEntryX != 0 || _portalEntryY != 0) SetCursorPos(_portalEntryX, _portalEntryY);
            }
            else if (_portalWarpPending && warpToWindow && _portalWarpKind == 2)
            {
                SetCursorPos(_portalWarpTargetX, _portalWarpTargetY);
            }
        }
        catch { }
        _portalInside = false;
        _portalGuard = false;
        _portalGuardEdge = 0;
        _portalWarpPending = false;
        _portalWarpTimer?.Stop();
        _portalLastInsideValid = false;
        UpdateCursorFast(true);
    }

    /// <summary>兜底：窗口隐藏/最小化/关闭传送，或光标因外部原因离开虚拟屏时复位。</summary>
    private void MaintainPortalState()
    {
        if (_portalWarpPending) return;
        if (!_portalInside) return;
        if (!_autoPortalEnabled || !IsVisible || WindowState == WindowState.Minimized || _applyingResolution || _exiting)
        {
            ResetPortal(true);
            return;
        }
        if (_rawButtonsDown == 0) ExitPortalFromActualCursor();
    }

    private void UpdatePortalLastFromCursor()
    {
        if (GetCursorPos(out var cp))
        {
            _portalLastX = cp.X;
            _portalLastY = cp.Y;
            if (_portalInside && IsPointInVirtual(cp.X, cp.Y))
            {
                _portalLastInsideX = cp.X;
                _portalLastInsideY = cp.Y;
                _portalLastInsideValid = true;
            }
        }
    }

    private void HandleRawInput(nint lParam)
    {
        try
        {
            var headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
            if (_rawInputBuf == 0) _rawInputBuf = Marshal.AllocHGlobal(RawInputBufferSize);
            uint size = RawInputBufferSize;
            var got = GetRawInputData(lParam, RidInput, _rawInputBuf, ref size, headerSize);
            if (got == 0) return;
            var hdr = Marshal.PtrToStructure<RawInputHeader>(_rawInputBuf);
            if (hdr.Type != RiTypeMouse) return;
            var rm = Marshal.PtrToStructure<RawMouse>(nint.Add(_rawInputBuf, Marshal.SizeOf<RawInputHeader>()));
            ProcessRawMouse(rm);
        }
        catch { }
    }

    /// <summary>Raw Input 鼠标事件：维护按键状态；相对位移用于进入/离开虚拟屏判断。</summary>
    private void ProcessRawMouse(RawMouse rm)
    {
        var bf = rm.ButtonFlags;
        if (bf != 0)
        {
            if ((bf & RiMouseLeftDown) != 0) _rawButtonsDown |= 1u << 0;
            if ((bf & RiMouseLeftUp) != 0) _rawButtonsDown &= ~(1u << 0);
            if ((bf & RiMouseRightDown) != 0) _rawButtonsDown |= 1u << 1;
            if ((bf & RiMouseRightUp) != 0) _rawButtonsDown &= ~(1u << 1);
            if ((bf & RiMouseMiddleDown) != 0) _rawButtonsDown |= 1u << 2;
            if ((bf & RiMouseMiddleUp) != 0) _rawButtonsDown &= ~(1u << 2);
            if ((bf & RiMouseX1Down) != 0) _rawButtonsDown |= 1u << 3;
            if ((bf & RiMouseX1Up) != 0) _rawButtonsDown &= ~(1u << 3);
            if ((bf & RiMouseX2Down) != 0) _rawButtonsDown |= 1u << 4;
            if ((bf & RiMouseX2Up) != 0) _rawButtonsDown &= ~(1u << 4);
        }
        // 进入/退出落位正在等系统把当前这批鼠标移动处理完再落位：期间忽略鼠标位移，避免把光标又拉回虚拟屏
        if (_portalWarpPending) { UpdateCursorFast(); return; }
        var dx = rm.LastX;
        var dy = rm.LastY;
        var moved = dx != 0 || dy != 0;
        if ((rm.Flags & RiMouseMoveAbsolute) != 0)
        {
            if (!_rawAbsLogged)
            {
                _rawAbsLogged = true;
                _log.Warn("portal: raw mouse reports absolute coordinates; edge-push detection disabled for that device");
            }
            // 绝对坐标设备没有相对位移：退化为用实际光标位置变化判断进入/越界离开（边缘“继续推”无法判断）
            if (GetCursorPos(out var acp))
            {
                dx = acp.X - _portalLastX;
                dy = acp.Y - _portalLastY;
            }
            else
            {
                dx = 0; dy = 0;
            }
            moved = dx != 0 || dy != 0;
        }
        if (moved)
        {
            if (_portalInside) TryPortalExit(dx, dy);
            else TryPortalEnter(dx, dy);
        }
        else
        {
            // 松开按键后光标已在虚拟屏外（例如把目标窗口拖出虚拟屏后松手）：补一次退出
            if (_portalInside && _rawButtonsDown == 0)
            {
                ExitPortalFromActualCursor();
            }
            else if (!_portalInside && _portalGuard && GetCursorPos(out var gp) && TryGetImageRect(out var gr) && !InsideRect(gr, gp.X, gp.Y))
            {
                ClearPortalGuard("cursor left image");
            }
        }
        if (_portalWarpPending) { UpdateCursorFast(); return; }
        UpdatePortalLastFromCursor();
        AdoptVirtualCursorIfNeeded();
        UpdateCursorFast();
    }

    /// <summary>
    /// 不管鼠标是怎么到虚拟屏上的（经过窗口传送，还是直接从相邻显示器的边缘移进虚拟屏），
    /// 只要它现在在虚拟屏范围内，就视为“在虚拟屏内”；之后离开虚拟屏（越界或顶到边缘继续推）
    /// 都统一回到窗口对应边缘。避免“直接从屏幕边缘进去”时离开虚拟屏不回窗口的问题。
    /// </summary>
    private void AdoptVirtualCursorIfNeeded()
    {
        if (_portalInside || _portalGuard || !_autoPortalEnabled || !_outputReady || _applyingResolution || !IsVisible || WindowState == WindowState.Minimized || _exiting) return;
        if (!GetCursorPos(out var cp)) return;
        if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) return;
        if (cp.X < vl || cp.X >= vr || cp.Y < vt || cp.Y >= vb) return;
        _portalInside = true;
        _portalEntryX = cp.X;
        _portalEntryY = cp.Y;
        _portalLastX = cp.X;
        _portalLastY = cp.Y;
        _portalLastInsideX = cp.X;
        _portalLastInsideY = cp.Y;
        _portalLastInsideValid = true;
        Interlocked.Increment(ref _portalAdopts);
        _portalLastLog = $"adopt virtual ({cp.X},{cp.Y})";
        _log.Info($"portal: {_portalLastLog}");
        UpdateCursorFast(true);
    }

    private void TryPortalEnter(int dx, int dy)
    {
        if (_portalWarpPending) return;
        if (_portalInside || !_autoPortalEnabled || !_outputReady || !IsVisible || WindowState != WindowState.Normal || _applyingResolution || _dragging || _exiting) return;
        if (_rawButtonsDown != 0) return;
        if (!GetCursorPos(out var cp)) return;
        if (!TryGetImageRect(out var rect)) return;
        if (!InsideRect(rect, cp.X, cp.Y))
        {
            if (_portalGuard) ClearPortalGuard("cursor outside image");
            return;
        }
        if (!IsCursorOverOwnWindow(cp.X, cp.Y)) return;
        if (IsRawPushingBeyondDesktop(cp, dx, dy)) return; // 窗口贴着屏幕边：继续朝外推时不进入
        if (_portalGuard && !IsRawInwardForGuard(dx, dy)) return; // 出口保护：必须朝画面内移动才重新进入
        if (!TryMapImagePointToVirtual(cp.X, cp.Y, out var vx, out var vy)) return;
        // 进入同样不能在 WM_INPUT 处理里直接 SetCursorPos：系统对同一批鼠标移动的落点可能稍后才生效，
        // 把我们的落位覆盖回窗口（之前会出现“portal 以为在虚拟屏、光标其实在窗口里”，下一次移出就被映射到窗口左下角）。
        // 统一走延迟落位 + 核对，确认光标真的稳定落在虚拟屏后才算进入。
        _portalEnterSrcX = cp.X;
        _portalEnterSrcY = cp.Y;
        _portalGuard = false;
        _portalGuardEdge = 0;
        _portalWarpKind = 1;
        _portalWarpTargetX = vx;
        _portalWarpTargetY = vy;
        _portalWarpAttempts = 0;
        _portalWarpStable = 0;
        _portalWarpEdges = 0;
        _portalWarpEdgePush = false;
        _portalWarpPending = true;
        QueuePortalWarpAttempt();
    }

    private void TryPortalExit(int dx, int dy)
    {
        if (!_portalInside) return;
        if (_portalWarpPending) return;
        if (_rawButtonsDown != 0) return; // 拖拽/按键中不退出，松手后再判断
        if (!GetCursorPos(out var cp)) return;
        if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) return;
        if (cp.X < vl || cp.X >= vr || cp.Y < vt || cp.Y >= vb)
        {
            if (TryGetImageRect(out var irect) && InsideRect(irect, cp.X, cp.Y))
            {
                // 光标在窗口画面区里、portal 却认为还在虚拟屏内（正常退出落点在画面区外）：
                // 说明状态被系统覆盖过，直接复位，绝不能再按虚拟屏坐标去映射（否则会落到窗口角落）。
                _portalLastLog = $"stale inside reset (cursor in window image ({cp.X},{cp.Y}))";
                _log.Warn($"portal: {_portalLastLog}");
                ResetPortal(false);
                return;
            }
            // 防御：portal 状态和真实光标不一致（例如系统覆盖了一次落位，光标其实回到了窗口里）。
            // 这时不要用“窗口坐标 → 虚拟屏”的路径去推断退出边，否则会落到窗口左下/右下角；直接复位状态即可。
            var startInside = _portalLastInsideValid || IsPointInVirtual(_portalLastX, _portalLastY);
            if (!startInside)
            {
                _portalLastLog = $"stale inside reset (last=({_portalLastX},{_portalLastY}) cur=({cp.X},{cp.Y}))";
                _log.Warn($"portal: {_portalLastLog}");
                ResetPortal(false);
                return;
            }
            // 快速移动时光标可能一下跳到虚拟屏外很远处（甚至同时越过两条边）；
            // 按“从上一个位置到当前位置”的路径，取最先穿出的那条边，避免斜着甩鼠标时被拉到窗口角落。
            var sx = _portalLastInsideValid ? _portalLastInsideX : _portalLastX;
            var sy = _portalLastInsideValid ? _portalLastInsideY : _portalLastY;
            if (TryGetPathExit(sx, sy, cp.X, cp.Y, out var pathEdges, out var ex, out var ey) && pathEdges != 0)
                DoPortalExit(ex, ey, pathEdges, false, dx, dy, cp.X, cp.Y);
            else
                ResetPortal(false);
            return;
        }
        if (!_portalLastInsideValid && !IsPointInVirtual(_portalLastX, _portalLastY))
        {
            // 上一次位置不在虚拟屏（落位曾被覆盖），当前光标已在虚拟屏内：只同步位置，不根据旧位置判边
            _portalLastInsideX = cp.X;
            _portalLastInsideY = cp.Y;
            _portalLastInsideValid = true;
            return;
        }
        var edges = 0;
        // 光标被夹在虚拟屏边缘：用“上一位置 + 本次 Raw 位移”的意图位置判断是否继续往外推。
        // 慢速到达边缘时意图还在屏内 → 不退出；停在边缘再推 / 快速甩到边缘 → 退出。
        var ix = _portalLastX + dx;
        var iy = _portalLastY + dy;
        if (cp.X <= vl && ix < vl) edges |= PortalEdgeLeft;
        if (cp.X >= vr - 1 && ix >= vr) edges |= PortalEdgeRight;
        if (cp.Y <= vt && iy < vt) edges |= PortalEdgeTop;
        if (cp.Y >= vb - 1 && iy >= vb) edges |= PortalEdgeBottom;
        if (edges != 0) DoPortalExit(cp.X, cp.Y, edges, true, dx, dy, cp.X, cp.Y);
    }

    /// <summary>
    /// 虚拟屏内一点 (x0,y0) 移到 (x1,y1) 时，求路径最先穿出的虚拟屏边以及穿出点（虚拟屏坐标）。
    /// 起点已在虚拟屏外时退化为按越界距离最大的轴判断（除非 X/Y 越界距离相同，才判为角）。
    /// </summary>
    private bool TryGetPathExit(int x0, int y0, int x1, int y1, out int edges, out int ex, out int ey)
    {
        edges = 0;
        ex = x1;
        ey = y1;
        if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) return false;
        var startInside = x0 >= vl && x0 < vr && y0 >= vt && y0 < vb;
        if (!startInside)
        {
            // 起点已经不在虚拟屏内（例如拖拽过程中光标已经出界）：按越界距离最大的那条边返回，不轻易判角
            var overL = Math.Max(0, vl - x1);
            var overR = Math.Max(0, x1 - (vr - 1));
            var overT = Math.Max(0, vt - y1);
            var overB = Math.Max(0, y1 - (vb - 1));
            var maxX = Math.Max(overL, overR);
            var maxY = Math.Max(overT, overB);
            if (maxX == 0 && maxY == 0) return false;
            if (maxX >= maxY) edges |= overL >= overR ? PortalEdgeLeft : PortalEdgeRight;
            if (maxY >= maxX) edges |= overT >= overB ? PortalEdgeTop : PortalEdgeBottom;
            ex = Math.Clamp(x1, vl, Math.Max(vl, vr - 1));
            ey = Math.Clamp(y1, vt, Math.Max(vt, vb - 1));
            return edges != 0;
        }
        if (x1 >= vl && x1 < vr && y1 >= vt && y1 < vb) return false;
        var dx = x1 - x0;
        var dy = y1 - y0;
        var bestT = double.MaxValue;
        var bestEdges = 0;
        var bestX = 0;
        var bestY = 0;
        void Consider(double t, int edgeBit, double cx, double cy)
        {
            if (t < -1e-6 || t > 1 + 1e-6) return;
            if ((edgeBit & (PortalEdgeLeft | PortalEdgeRight)) != 0)
            {
                if (cy < vt - 1e-6 || cy > vb + 1e-6) return;
            }
            else
            {
                if (cx < vl - 1e-6 || cx > vr + 1e-6) return;
            }
            if (t < bestT - 1e-9)
            {
                bestT = t;
                bestEdges = edgeBit;
                bestX = (int)Math.Round(cx);
                bestY = (int)Math.Round(cy);
            }
            else if (Math.Abs(t - bestT) <= 1e-6)
            {
                bestEdges |= edgeBit;
            }
        }
        if (dx < 0) { var t = (vl - x0) / (double)dx; Consider(t, PortalEdgeLeft, vl, y0 + t * dy); }
        if (dx > 0) { var t = (vr - x0) / (double)dx; Consider(t, PortalEdgeRight, vr, y0 + t * dy); }
        if (dy < 0) { var t = (vt - y0) / (double)dy; Consider(t, PortalEdgeTop, x0 + t * dx, vt); }
        if (dy > 0) { var t = (vb - y0) / (double)dy; Consider(t, PortalEdgeBottom, x0 + t * dx, vb); }
        if (bestEdges == 0)
        {
            if (x1 < vl) bestEdges |= PortalEdgeLeft; else if (x1 >= vr) bestEdges |= PortalEdgeRight;
            if (y1 < vt) bestEdges |= PortalEdgeTop; else if (y1 >= vb) bestEdges |= PortalEdgeBottom;
            bestX = Math.Clamp(x1, vl, Math.Max(vl, vr - 1));
            bestY = Math.Clamp(y1, vt, Math.Max(vt, vb - 1));
            if (bestEdges == 0) return false;
        }
        edges = bestEdges;
        ex = Math.Clamp(bestX, vl, Math.Max(vl, vr - 1));
        ey = Math.Clamp(bestY, vt, Math.Max(vt, vb - 1));
        return true;
    }

    /// <summary>光标已实际离开虚拟屏（或从拖拽中松开）时，按路径/越界方向回窗口。</summary>
    private void ExitPortalFromActualCursor()
    {
        if (!_portalInside) return;
        if (_portalWarpPending) return;
        if (!GetCursorPos(out var cp)) return;
        if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) { ResetPortal(false); return; }
        if (cp.X >= vl && cp.X < vr && cp.Y >= vt && cp.Y < vb) return;
        if (TryGetImageRect(out var irect) && InsideRect(irect, cp.X, cp.Y))
        {
            _portalLastLog = $"stale inside reset (cursor in window image ({cp.X},{cp.Y}))";
            _log.Warn($"portal: {_portalLastLog}");
            ResetPortal(false);
            return;
        }
        if (!_portalLastInsideValid && !IsPointInVirtual(_portalLastX, _portalLastY))
        {
            _portalLastLog = $"stale inside reset (last=({_portalLastX},{_portalLastY}) cur=({cp.X},{cp.Y}))";
            _log.Warn($"portal: {_portalLastLog}");
            ResetPortal(false);
            return;
        }
        var sx = _portalLastInsideValid ? _portalLastInsideX : _portalLastX;
        var sy = _portalLastInsideValid ? _portalLastInsideY : _portalLastY;
        if (TryGetPathExit(sx, sy, cp.X, cp.Y, out var edges, out var ex, out var ey) && edges != 0)
            DoPortalExit(ex, ey, edges, false, 0, 0, cp.X, cp.Y);
        else
            ResetPortal(false);
    }

    private void DoPortalExit(int vx, int vy, int edges, bool edgePush, int rawDx, int rawDy, int curX, int curY)
    {
        try
        {
            if (!TryGetVirtualBounds(out var vl, out var vt, out var vr, out var vb)) { ResetPortal(false); return; }
            if (!TryGetImageRect(out var rect) || !Host.TryGetSourceSize(out var srcW, out var srcH) || srcW <= 0 || srcH <= 0) { ResetPortal(false); return; }
            var imgW = rect.Right - rect.Left;
            var imgH = rect.Bottom - rect.Top;
            int tx, ty;
            if ((edges & PortalEdgeLeft) != 0) tx = rect.Left - 1;       // 画面区外（半开区间）
            else if ((edges & PortalEdgeRight) != 0) tx = rect.Right;
            else
            {
                var cx = Math.Clamp(vx, vl, vr - 1);
                tx = rect.Left + (int)Math.Round((double)(cx - vl) * imgW / srcW);
                tx = Math.Clamp(tx, rect.Left, Math.Max(rect.Left, rect.Right - 1));
            }
            if ((edges & PortalEdgeTop) != 0) ty = rect.Top - 1;
            else if ((edges & PortalEdgeBottom) != 0) ty = rect.Bottom;
            else
            {
                var cy = Math.Clamp(vy, vt, vb - 1);
                ty = rect.Top + (int)Math.Round((double)(cy - vt) * imgH / srcH);
                ty = Math.Clamp(ty, rect.Top, Math.Max(rect.Top, rect.Bottom - 1));
            }
            _portalInside = false;
            _portalGuard = false;
            _portalGuardEdge = 0;
            _portalWarpTargetX = tx;
            _portalWarpTargetY = ty;
            _portalWarpAttempts = 0;
            _portalWarpStable = 0;
            _portalWarpEdges = edges;
            _portalWarpEdgePush = edgePush;
            _portalWarpVx = vx;
            _portalWarpVy = vy;
            _portalWarpDbgLastX = _portalLastX;
            _portalWarpDbgLastY = _portalLastY;
            _portalWarpDbgCurX = curX;
            _portalWarpDbgCurY = curY;
            _portalWarpDbgRawDx = rawDx;
            _portalWarpDbgRawDy = rawDy;
            _portalWarpKind = 2;
            _portalWarpPending = true;
            _portalLastInsideValid = false;
            _portalLastX = tx;
            _portalLastY = ty;
            // 关键：不能在 WM_INPUT 处理里直接 SetCursorPos——系统对同一批鼠标移动的坐标更新会把我们这次的
            // SetCursorPos 覆盖掉（日志里表现为 exit 后光标仍在虚拟屏边缘/又被 adopt 回去）。
            // 交给 5ms 定时器，在系统处理完当前输入后再落位，并核对实际位置、必要时重试。
            QueuePortalWarpAttempt();
        }
        catch (Exception ex)
        {
            _log.Warn($"portal exit failed: {ex.Message}");
            ResetPortal(false);
        }
    }

    private void QueuePortalWarpAttempt()
    {
        if (_portalWarpTimer is null)
        {
            _portalWarpTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(5) };
            _portalWarpTimer.Tick += (_, _) => AttemptPendingPortalWarp();
        }
        _portalWarpTimer.Stop();
        _portalWarpTimer.Start();
    }

    private void AttemptPendingPortalWarp()
    {
        if (!_portalWarpPending)
        {
            _portalWarpTimer?.Stop();
            return;
        }
        _portalWarpAttempts++;
        var setOk = SetCursorPos(_portalWarpTargetX, _portalWarpTargetY);
        var got = GetCursorPos(out var actual);
        var near = got && Math.Abs(actual.X - _portalWarpTargetX) <= 2 && Math.Abs(actual.Y - _portalWarpTargetY) <= 2;
        if (_portalWarpKind == 1 && near && !IsPointInVirtual(actual.X, actual.Y)) near = false;
        if (near) _portalWarpStable++; else _portalWarpStable = 0;
        if ((!near || _portalWarpStable < 2) && _portalWarpAttempts < 12) return; // 下一个 tick 再核对/重试
        _portalWarpTimer?.Stop();
        _portalWarpPending = false;
        _portalLastX = got ? actual.X : _portalWarpTargetX;
        _portalLastY = got ? actual.Y : _portalWarpTargetY;
        if (_portalWarpKind == 1)
        {
            if (near)
            {
                _portalInside = true;
                _portalGuard = false;
                _portalGuardEdge = 0;
                _portalEntryX = _portalEnterSrcX;
                _portalEntryY = _portalEnterSrcY;
                _portalLastInsideX = _portalLastX;
                _portalLastInsideY = _portalLastY;
                _portalLastInsideValid = true;
                Interlocked.Increment(ref _portalEntries);
                _portalLastLog = $"enter ({_portalEnterSrcX},{_portalEnterSrcY}) -> virtual ({_portalLastX},{_portalLastY}) target=({_portalWarpTargetX},{_portalWarpTargetY}) attempts={_portalWarpAttempts} near={near} setOk={setOk}";
                _log.Info($"portal: {_portalLastLog}");
            }
            else
            {
                _portalLastLog = $"enter NOT landed ({_portalEnterSrcX},{_portalEnterSrcY}) target=({_portalWarpTargetX},{_portalWarpTargetY}) actual=({_portalLastX},{_portalLastY}) attempts={_portalWarpAttempts} setOk={setOk}";
                _log.Warn($"portal: {_portalLastLog}");
            }
            UpdateCursorFast(true);
            return;
        }
        var guard = false;
        if (TryGetImageRect(out var rect) && InsideRect(rect, _portalLastX, _portalLastY))
        {
            // 窗口贴着屏幕边，退出落点被夹回画面区内：进入方向保护，必须朝画面内移动才重新传送
            _portalGuard = true;
            _portalGuardEdge = _portalWarpEdges;
            Interlocked.Increment(ref _portalGuardCount);
            guard = true;
        }
        if (_portalWarpEdgePush) Interlocked.Increment(ref _portalEdgeExits);
        Interlocked.Increment(ref _portalExits);
        var kind = _portalWarpEdgePush ? "edge-push" : "out";
        _portalLastLog = $"exit {kind} virtual ({_portalWarpVx},{_portalWarpVy}) -> window ({_portalLastX},{_portalLastY}) target=({_portalWarpTargetX},{_portalWarpTargetY}) attempts={_portalWarpAttempts} near={near} setOk={setOk} guard={(guard ? _portalWarpEdges : 0)} last=({_portalWarpDbgLastX},{_portalWarpDbgLastY}) cur=({_portalWarpDbgCurX},{_portalWarpDbgCurY}) raw=({_portalWarpDbgRawDx},{_portalWarpDbgRawDy})";
        _log.Info($"portal: {_portalLastLog}");
        UpdateCursorFast(true);
    }
    private void UpdateCursor() => UpdateCursorCore(false, false);

    /// <summary>
    /// Raw Input 驱动的高频光标更新：鼠标事件（最高 1000Hz）到来时立即更新 overlay，
    /// 节流到约 250Hz，避免光标在窗口里看起来只有 30–60Hz 的卡顿。
    /// </summary>
    private void UpdateCursorFast(bool force = false) => UpdateCursorCore(true, force);

    private void UpdateCursorCore(bool fast, bool force)
    {
        try
        {
            if (fast && !force)
            {
                var nowMs = _cursorClock.ElapsedMilliseconds;
                if (nowMs - _lastCursorFastMs < CursorFastMinIntervalMs) return;
                _lastCursorFastMs = nowMs;
            }
            if (_cursorDbg < 3 && !fast) { _cursorDbg++; _log.Info($"cursor tick loaded={IsLoaded} shape={Host.TryGetCursorShape(out _, out _, out _, out _, out _)}"); }
            if (!IsLoaded || !IsVisible || !_outputReady)
            {
                if (_cursorOverlayVisible) { _cursor.Update(0, 0, false); _cursorOverlayVisible = false; }
                return;
            }
            if (!fast && ++_boundsRefreshTicks % 30 == 0) { RefreshOutputBounds(); UpdateTitle(); }
            var hasShape = Host.TryGetCursorShape(out var bgra, out var w, out var h, out var hx, out var hy) && bgra is not null;
            var shapeChanged = false;
            if (hasShape && !ReferenceEquals(bgra, _lastCursorBgra))
            {
                _cursor.SetShape(bgra!, w, h, hx, hy);
                _lastCursorBgra = bgra;
                _cursorShapeVersion++;
                shapeChanged = true;
            }
            else if (!hasShape && _fallbackCursor is null)
            {
                if (_cursorOverlayVisible) { _cursor.Update(0, 0, false); _cursorOverlayVisible = false; }
                return;
            }

            if (!GetCursorPos(out var p)) return;
            var screen = _outputBounds;
            if (p.X < screen.Left || p.X >= screen.Right || p.Y < screen.Top || p.Y >= screen.Bottom)
            {
                if (_cursorDbg < 8 && !fast) { _cursorDbg++; _log.Info($"cursor out of output: ({p.X},{p.Y})"); }
                if (_cursorOverlayVisible) { _cursor.Update(0, 0, false); _cursorOverlayVisible = false; }
                return;
            }

            if (!_cursorMapValid || !fast) RefreshCursorMap();
            if (!_cursorMapValid) return;
            if (_cursorDbg < 8 && !fast) { _cursorDbg++; _log.Info($"cursor pos=({p.X},{p.Y}) out=({screen.Left},{screen.Top},{screen.Right},{screen.Bottom}) host={Host.ActualWidth:F0}x{Host.ActualHeight:F0}"); }
            // 光标映射统一用物理像素：Host 尺寸(DIP) × DPI 缩放，和子窗口屏幕原点/帧尺寸一致
            var screenX = (int)Math.Round(_cursorMapBaseX + (p.X - screen.Left) * _cursorMapScaleX);
            var screenY = (int)Math.Round(_cursorMapBaseY + (p.Y - screen.Top) * _cursorMapScaleY);
            if (fast && !shapeChanged && _cursorOverlayVisible
                && screenX == _lastCursorOverlayX && screenY == _lastCursorOverlayY
                && _lastCursorShapeDrawn == _cursorShapeVersion) return;
            _cursor.Update(screenX, screenY, true);
            _cursorOverlayVisible = true;
            _lastCursorOverlayX = screenX;
            _lastCursorOverlayY = screenY;
            _lastCursorShapeDrawn = _cursorShapeVersion;
            _cursorTicks++;
            if (fast) Interlocked.Increment(ref _cursorFastUpdates);
            if (_cursorTicks == 1) _log.Info($"cursor overlay first update at ({screenX},{screenY}) dda={hasShape} fast={fast}");
        }
        catch (Exception ex)
        {
            if (_cursorDbg < 5) { _cursorDbg++; _log.Error($"cursor update error: {ex}"); }
        }
    }

    /// <summary>缓存 虚拟屏坐标 → 窗口内容物理像素 的映射，高频光标更新时不必每次都查 WPF 布局/窗口矩形。</summary>
    private void RefreshCursorMap()
    {
        try
        {
            if (!Host.TryGetSourceSize(out var srcW, out var srcH) || srcW <= 0 || srcH <= 0) { _cursorMapValid = false; return; }
            if (!Host.TryGetChildScreenOrigin(out var originX, out var originY)) { _cursorMapValid = false; return; }
            var hostDpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var hostW = Host.ActualWidth * hostDpi;
            var hostH = Host.ActualHeight * hostDpi;
            if (hostW <= 0 || hostH <= 0) { _cursorMapValid = false; return; }
            var (scaleX, scaleY) = ScreenRenderer.ComputeScale(srcW, srcH, (int)hostW, (int)hostH);
            var imgW = hostW * scaleX;
            var imgH = hostH * scaleY;
            var ox = (hostW - imgW) / 2;
            var oy = (hostH - imgH) / 2;
            _cursorMapBaseX = originX + ox;
            _cursorMapBaseY = originY + oy;
            _cursorMapScaleX = imgW / srcW;
            _cursorMapScaleY = imgH / srcH;
            _cursorMapValid = true;
        }
        catch { _cursorMapValid = false; }
    }
}















