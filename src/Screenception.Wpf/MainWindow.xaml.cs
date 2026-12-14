using Screenception;
using System.Windows.Interop;
using Microsoft.Win32;
using System.Windows.Media;
using System.Windows;
using System.Windows.Threading;
using System.Runtime.InteropServices;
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
        Host.Setup(null);
        Topmost = _settings.AlwaysOnTop;
        Left = _settings.WindowX; Top = _settings.WindowY;
        Width = _settings.WindowWidth; Height = _settings.WindowHeight;
        Closing += OnClosing;
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Hide(); };
        PreviewMouseMove += OnPreviewMouseMoveResize;
        PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDownResize;
        PreviewMouseLeftButtonUp += (_, _) => EndManualResize();
        LostMouseCapture += (_, _) => EndManualResize();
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
        Loaded += (_, _) => { RehookWndProc(); InstallHitTestSubclass(); };
        AttachSessionHooks();
        SetThreadExecutionState(0x80000003); // CONTINUOUS | SYSTEM_REQUIRED | DISPLAY_REQUIRED
        _cursorTimer.Start();
        _titleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _titleTimer.Tick += (_, _) => UpdateTitle();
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
    public (int Width, int Height) GetFitResolution()
    {
        var (cw, ch) = GetClientPixelSize();
        var sp = GetPhysicalScale();
        var sv = GetVirtualScale();
        var ratio = sp > 0.01 ? sv / sp : 1.0;
        var w = (int)Math.Round(cw * ratio);
        var h = (int)Math.Round(ch * ratio);
        _log.Info($"fit target: client={cw}x{ch} physScale={sp:F2} virtScale={sv:F2} -> {w}x{h}");
        return (w, h);
    }

    public (int Width, int Height) GetClientPixelSize()
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return ((int)(Host.ActualWidth * dpi), (int)(Host.ActualHeight * dpi));
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPosNative(out NativePoint p);

    private int _manualResizeEdge;
    private NativePoint _manualResizeStart;
    private NativeRect _manualResizeRect;
    private bool _resizeCursorActive;

    private int HoverResizeEdge(System.Windows.Point p)
    {
        if (WindowState != WindowState.Normal) return 0;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var edge = 8 * scale;
        if (p.Y > edge || p.Y < 0) return 0;
        if (p.X < edge) return 13;                        // top-left
        if (p.X > ActualWidth - edge) return 14;          // top-right
        return 12;                                        // top
    }

    private void OnPreviewMouseMoveResize(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_manualResizeEdge != 0)
        {
            ResizeByMouse();
            e.Handled = true;
            return;
        }
        var hit = HoverResizeEdge(e.GetPosition(this));
        if (hit != 0)
        {
            System.Windows.Input.Mouse.OverrideCursor = hit switch
            {
                13 => System.Windows.Input.Cursors.SizeNWSE, // 左上：对角
                14 => System.Windows.Input.Cursors.SizeNESW, // 右上
                _ => System.Windows.Input.Cursors.SizeNS,
            };
            _resizeCursorActive = true;
        }
        else if (_resizeCursorActive)
        {
            System.Windows.Input.Mouse.OverrideCursor = null;
            _resizeCursorActive = false;
        }
    }

    private void OnPreviewMouseLeftButtonDownResize(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var hit = HoverResizeEdge(e.GetPosition(this));
        if (hit == 0) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !GetWindowRect(hwnd, out _manualResizeRect)) return;
        GetCursorPosNative(out _manualResizeStart);
        _manualResizeEdge = hit;
        CaptureMouse();
        e.Handled = true;
        _log.Info($"manual resize start edge={hit} rect=({_manualResizeRect.Left},{_manualResizeRect.Top},{_manualResizeRect.Right},{_manualResizeRect.Bottom})");
    }

    private void ResizeByMouse()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || _manualResizeEdge == 0) return;
        GetCursorPosNative(out var cur);
        var dx = cur.X - _manualResizeStart.X;
        var dy = cur.Y - _manualResizeStart.Y;
        var left = _manualResizeRect.Left;
        var top = _manualResizeRect.Top;
        var right = _manualResizeRect.Right;
        var bottom = _manualResizeRect.Bottom;
        if (_manualResizeEdge == 12)        // top
        {
            top += dy;
        }
        else if (_manualResizeEdge == 13)   // top-left
        {
            top += dy; left += dx;
        }
        else if (_manualResizeEdge == 14)   // top-right
        {
            top += dy; right += dx;
        }
        const int minW = 480, minH = 320;
        if (bottom - top < minH) top = bottom - minH;
        if (right - left < minW)
        {
            if (_manualResizeEdge == 13) left = right - minW; else right = left + minW;
        }
        SetWindowPos(hwnd, 0, left, top, right - left, bottom - top, 0x0004 | 0x0010);
    }

    private void EndManualResize()
    {
        if (_manualResizeEdge == 0) return;
        _manualResizeEdge = 0;
        try { ReleaseMouseCapture(); } catch { }
        System.Windows.Input.Mouse.OverrideCursor = null;
        _resizeCursorActive = false;
        _log.Info("manual resize end");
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
    private nint _origWndProc;
    private nint _subclassProcPtr;
    private bool _hitLogged;
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);
    private SubclassProc? _subclassProc;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CallWindowProcW(nint prev, nint hwnd, uint msg, nint wParam, nint lParam);

    /// <summary>子类化窗口过程：在 WPF/WindowChrome 之前拦截 WM_NCHITTEST，保证顶部/上角可缩放。</summary>
    private void InstallHitTestSubclass()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0 || _origWndProc != 0) return;
            _subclassProc = HitTestSubclassProc;
            _subclassProcPtr = Marshal.GetFunctionPointerForDelegate(_subclassProc);
            _origWndProc = SetWindowLongPtr(hwnd, -4, _subclassProcPtr);
            _log.Info($"hit-test subclass installed orig=0x{_origWndProc:X}");
        }
        catch (Exception ex)
        {
            _log.Warn($"subclass failed: {ex.Message}");
        }
    }

    private nint HitTestSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        const uint WmNcHitTest = 0x0084;
        if (msg == WmNcHitTest && WindowState == WindowState.Normal && GetWindowRect(hwnd, out var wr))
        {
            var lp = lParam.ToInt64();
            var sx = (short)(lp & 0xFFFF);
            var sy = (short)((lp >> 16) & 0xFFFF);
            var x = sx - wr.Left;
            var y = sy - wr.Top;
            var w = wr.Right - wr.Left;
            var h = wr.Bottom - wr.Top;
            const int edge = 8;
            if (y < edge)
            {
                if (!_hitLogged) { _hitLogged = true; _log.Info($"subclass NCHITTEST top-edge hit ({x},{y}) size={w}x{h}"); }
                if (x < edge) return new nint(13);
                if (x > w - edge) return new nint(14);
                return new nint(12);
            }
            if (x < edge) return new nint(10);
            if (x > w - edge) return new nint(11);
        }
        return CallWindowProcW(_origWndProc, hwnd, msg, wParam, lParam);
    }
    private bool _resizeHitLogged;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.AddHook(WndProc);
        }
        catch (Exception ex)
        {
            _log.Warn($"hook failed: {ex.Message}");
        }
    }

    /// <summary>Loaded 后重新挂一次钩子，确保我们的 WM_NCHITTEST 处理排在 WindowChrome 之前。</summary>
    private void RehookWndProc()
    {
        try
        {
            _source ??= HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _source?.RemoveHook(WndProc);
            _source?.AddHook(WndProc);
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmParentNotify = 0x0210;
        if (msg == WmParentNotify && ((long)wParam & 0xFFFF) == 0x0204) // WM_RBUTTONDOWN from child (render host)
        {
            Dispatcher.BeginInvoke(new Action(() => ContextMenuRequested?.Invoke()));
            return IntPtr.Zero;
        }

        const int WmNcHitTest = 0x0084;
        if (msg == WmNcHitTest && WindowState == WindowState.Normal && GetWindowRect(hwnd, out var wr))
        {
            var lp = lParam.ToInt64();
            var sx = (short)(lp & 0xFFFF);
            var sy = (short)((lp >> 16) & 0xFFFF);
            var x = sx - wr.Left;
            var y = sy - wr.Top;
            var w = wr.Right - wr.Left;
            var h = wr.Bottom - wr.Top;
            const int edge = 8;
            IntPtr hit = IntPtr.Zero;
            if (y < edge)
            {
                if (x < edge) hit = new IntPtr(13);          // HTTOPLEFT
                else if (x > w - edge) hit = new IntPtr(14); // HTTOPRIGHT
                else hit = new IntPtr(12);                   // HTTOP
            }
            else if (x < edge) hit = new IntPtr(10);         // HTLEFT
            else if (x > w - edge) hit = new IntPtr(11);     // HTRIGHT
            if (hit != IntPtr.Zero)
            {
                if (!_resizeHitLogged)
                {
                    _resizeHitLogged = true;
                    _log.Info($"WM_NCHITTEST handled: hit={hit} at ({x},{y}) size={w}x{h}");
                }
                handled = true;
                return hit;
            }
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
            ShowOverlay($"Applying {w} × {h} @ 60 Hz");
            _cursor.Update(0, 0, false);
            var hz = GetWindowMonitorRefresh();
            _log.Info($"custom resolution: begin {w}x{h}@{hz}");

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.CreateSubKey(@"SOFTWARE\Parsec\vdd\0", true);
                if (key is null) throw new InvalidOperationException("registry key open failed");
                key.SetValue("width", w, RegistryValueKind.DWord);
                key.SetValue("height", h, RegistryValueKind.DWord);
                key.SetValue("hz", hz, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                _log.Warn($"custom resolution: registry failed: {ex.Message}");
                await SnapStandardModeAsync();
                return;
            }

            // 重插会触发系统重新布局显示器（窗口可能被系统挪动）→ 期间隐藏窗口，结束后原位显示
            _hiddenForApply = true;
            Hide();
            string replugError = "";
            var replugOk = await Task.Run(() =>
            {
                var ok = ParsecHost.TryReplug(out var err);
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
            _log.Info($"custom resolution: applied {w}x{h} ok={ok} as {output.ShortName}");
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
                if (w < 320 || h < 200) return;
                if (_currentMode is { } m && m.Width == w && m.Height == h)
                {
                    _log.Info($"startup fit: already {w}x{h}");
                    return;
                }
                _log.Info($"startup fit: request {w}x{h}");
                SyncResolutionToWindow();
            }
            catch (Exception ex)
            {
                _log.Warn($"startup fit failed: {ex.Message}");
            }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    public async void SyncResolutionToWindow()
    {
        if (!_outputReady || _applyingResolution) return;
        try
        {
            var (w, h) = GetFitResolution();
            if (w < 320 || h < 200) return;
            if (_currentMode is { } m && m.Width == w && m.Height == h)
            {
                _log.Info($"sync resolution: already {w}x{h}");
                return;
            }
            _log.Info($"sync resolution: request {w}x{h} hz={GetWindowMonitorRefresh()}");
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

        DetachSessionHooks();
        SetThreadExecutionState(0x80000000);
        _cursorTimer.Stop();
        _titleTimer.Stop();
        _cursor.Dispose();
        _settings.WindowX = (int)Left;
        _settings.WindowY = (int)Top;
        _settings.WindowWidth = (int)Width;
        _settings.WindowHeight = (int)Height;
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

    public void ToggleTopMost()
    {
        Topmost = !Topmost;
        _settings.AlwaysOnTop = Topmost;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointI p);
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
            var hostW = Host.ActualWidth;
            var hostH = Host.ActualHeight;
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




















































