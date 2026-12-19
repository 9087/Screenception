using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Screenception.Core;
using Screenception;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.DXGI.DXGI;

namespace Screenception.Desktop;

/// <summary>WPF 中的子窗口宿主：DDA 捕获 → D3D11 渲染 → swapchain 呈现。</summary>
public sealed class RenderHost : HwndHost
{
    private readonly Log _log;
    private DisplayOutput? _output;
    private nint _hwnd;

    private Thread? _thread;
    private volatile bool _running;
    private volatile int _width, _height;
    private int _childW, _childH;

    // 仅渲染线程访问
    private DdaCapture? _capture;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _backBuffer;
    private ID3D11RenderTargetView? _rtv;
    private ScreenRenderer? _renderer;
    private int _swapWidth, _swapHeight;
    private int _sourceW, _sourceH;
    public int CurrentFps { get; private set; }
    private volatile bool _needsCachedPresent;
    private int _errorStreak;
    private long _lastPresentTick;
    private int _fpsFrames;
    private System.Diagnostics.Stopwatch _fpsWatch = System.Diagnostics.Stopwatch.StartNew();
    private volatile DisplayOutput? _restartOutput;
    private volatile bool _placeholderActive;
    private volatile bool _placeholderDirty;
    private string _placeholderText = "";
    private int _placeholderW, _placeholderH;
    private bool _placeholderDeviceOnly;
    private byte[]? _cursorBgra;
    private bool _cursorShapeLogged;
    private int _cursorW, _cursorH, _cursorHotX, _cursorHotY;

    // 捕获帧探针：定位“画面一闪全白/全黑”究竟是捕获到的内容本身，还是显示链路的问题。
    // 每帧把捕获纹理中心 64x64 拷到 staging 并读回，统计全白/全黑像素比例（异步一拍，基本不阻塞）。
    private ID3D11Texture2D? _probeStaging;
    private int _probeW, _probeH, _probeSrcW, _probeSrcH;
    private bool _probePending;
    private bool _probeUnsupportedLogged;
    private int _probeLogErrors;
    private long _probeFrames, _whiteFrames, _blackFrames;
    private long _lastWhiteLogTick, _lastBlackLogTick;
    private volatile string _lastFrameProbe = "";
    public long ProbedFrameCount => Interlocked.Read(ref _probeFrames);
    public long WhiteFrameCount => Interlocked.Read(ref _whiteFrames);
    public long BlackFrameCount => Interlocked.Read(ref _blackFrames);
    public string LastFrameProbe => _lastFrameProbe;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    [StructLayout(LayoutKind.Sequential)] public struct WinRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out WinRect rect);

    public nint ChildHandle => _hwnd;


    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out WinRect rect);

    public bool TryGetChildSize(out int width, out int height)
    {
        width = 0; height = 0;
        if (_hwnd == 0) return false;
        if (!GetClientRect(_hwnd, out var r)) return false;
        width = r.Right - r.Left;
        height = r.Bottom - r.Top;
        return width > 0 && height > 0;
    }

    public bool TryGetChildScreenOrigin(out int x, out int y)
    {
        x = 0; y = 0;
        if (_hwnd == 0) return false;
        if (!GetWindowRect(_hwnd, out var r)) return false;
        x = r.Left; y = r.Top;
        return true;
    }

    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    public RenderHost()
    {
        _log = new Log(Path.Combine(Path.GetTempPath(), "screenception-render.log"));
        IsVisibleChanged += (_, _) => { };
    }

    public void Setup(DisplayOutput? output)
    {
        _output = output;
    }

    public void Restart(DisplayOutput output) => _restartOutput = output;

    /// <summary>在渲染宿主内部显示占位（不新开窗口）。null/空 表示恢复正常画面。</summary>
    public void SetPlaceholder(string? text)
    {
        lock (_placeholderLock)
        {
            SetPlaceholderCore(text);
        }
    }

    private void SetPlaceholderCore(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _placeholderActive = false;
            _placeholderDirty = true;
            _needsCachedPresent = true;
            if (_placeholderOverlayHwnd != 0) ShowWindow(_placeholderOverlayHwnd, 0);
            if (_placeholderDeviceOnly) { _placeholderDeviceOnly = false; DisposeAll(); }
            return;
        }
        _placeholderText = text;
        _placeholderActive = true;
        _placeholderDirty = true;
        ShowPlaceholderOverlay();
    }

    private byte[] BuildPlaceholderBitmap(int w, int h)
    {
        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.FromArgb(255, 12, 12, 14));
            using var titleFont = new System.Drawing.Font("Segoe UI", Math.Max(14, h / 45f), System.Drawing.FontStyle.Regular);
            using var subFont = new System.Drawing.Font("Segoe UI", Math.Max(9, h / 90f), System.Drawing.FontStyle.Regular);
            using var titleBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(240, 240, 245));
            using var subBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(160, 160, 168));
            var title = _placeholderText;
            const string sub = "Reconfiguring virtual display…";
            var ts = g.MeasureString(title, titleFont);
            var ss = g.MeasureString(sub, subFont);
            var cy = h / 2f;
            g.DrawString(title, titleFont, titleBrush, (w - ts.Width) / 2f, cy - ts.Height - 6);
            g.DrawString(sub, subFont, subBrush, (w - ss.Width) / 2f, cy + 6);
        }

        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * h];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            var bgra = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                Buffer.BlockCopy(bytes, y * data.Stride, bgra, y * w * 4, w * 4);
            }
            return bgra;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var w = Math.Max(1, (int)ActualWidth);
        var h = Math.Max(1, (int)ActualHeight);
        EnsureRenderChildClass();
        _hwnd = CreateWindowEx(0, "ScreenceptionRenderChild", "", WsChild | WsVisible | WsClipChildren,
            0, 0, w, h, hwndParent.Handle, 0, 0, 0);
        _width = w;
        _height = h;
        _running = true;
        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "dda-render" };
        _thread.Start();
        if (_placeholderActive) ShowPlaceholderOverlay();
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_placeholderOverlayHwnd != 0) { DestroyWindow(_placeholderOverlayHwnd); _placeholderOverlayHwnd = 0; }
        _running = false;
        try { _thread?.Join(TimeSpan.FromSeconds(2)); } catch { }
        DisposeAll();
        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }
    }

    protected override void OnWindowPositionChanged(System.Windows.Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (_hwnd == 0) return;
        var w = Math.Max(1, (int)rcBoundingBox.Width);
        var h = Math.Max(1, (int)rcBoundingBox.Height);
        if (w == _childW && h == _childH) return;
        _childW = w;
        _childH = h;
        _width = w;
        _height = h;
        SetWindowPos(_hwnd, 0, 0, 0, w, h, SwpNoZOrder | SwpNoActivate);
        if (_placeholderOverlayHwnd != 0) SetWindowPos(_placeholderOverlayHwnd, 0, 0, 0, w, h, SwpNoZOrder | SwpNoActivate);
    }

    private void RenderLoop()
    {
        while (_running)
        {
            try
            {
                if (_restartOutput is { } ro)
                {
                    _restartOutput = null;
                    _cursorBgra = null; _cursorW = _cursorH = _cursorHotX = _cursorHotY = 0;
                    DisposeAll();
                    _output = ro;
                    _log.Info($"render host switch to {ro.ShortName}");
                }
                if (_output is null)
                {
                    Thread.Sleep(30);
                    continue;
                }
                if (!IsOutputPresent(_output))
                {
                    // 输出当前不在活动显示器里（例如 Fit 重插期间）：不要反复尝试创建 DDA/占位设备，
                    // 否则失败重试风暴会泄漏设备并刷日志；等新输出出现后由 Restart 重新初始化。
                    Thread.Sleep(120);
                    continue;
                }
                if (_capture is null) Initialize();
                _errorStreak = 0;
                var w = _width;
                var h = _height;
                if (w <= 0 || h <= 0)
                {
                    Thread.Sleep(50);
                    continue;
                }

                if (w != _swapWidth || h != _swapHeight) ResizeSwapChain(w, h);

                if (_placeholderActive)
                {
                    if (_renderer is null || _rtv is null || _swapChain is null)
                    {
                        try
                        {
                            if (_capture is null) InitializePlaceholderDevice();
                            else Initialize();
                        }
                        catch (Exception ex)
                        {
                            _log.Warn($"placeholder device init failed: {ex.Message}");
                            Thread.Sleep(50);
                            continue;
                        }
                    }
                    if (_placeholderDirty || _placeholderW != _swapWidth || _placeholderH != _swapHeight)
                    {
                        _placeholderDirty = false;
                        _placeholderW = _swapWidth;
                        _placeholderH = _swapHeight;
                        var bgra = BuildPlaceholderBitmap(_swapWidth, _swapHeight);
                        _renderer.RenderBitmap(bgra, _swapWidth, _swapHeight, _rtv, _swapWidth, _swapHeight);
                        _swapChain.Present(0, PresentFlags.AllowTearing);
                    }
                    else
                    {
                        _swapChain.Present(0, PresentFlags.AllowTearing);
                    }
                    Thread.Sleep(30);
                    continue;
                }

                ID3D11Texture2D? texture = null;
                IDXGIResource? resource = null;
                var acquired = _capture!.TryAcquire(8, out var tex, out var res, out var frameInfo);
                if (acquired)
                {
                    texture = tex;
                    resource = res;
                    ProbeFrame(texture!);
                    CaptureCursorShape(frameInfo);
                }
                else
                {
                    DrainProbe();
                }

                try
                {
                    // 空闲（无新帧）时不要每个循环都重绘/ Present：DDA 超时返回 8ms，静止桌面约 125 圈/秒，
                    // 之前每圈都 Present 缓存帧会把 GPU/DWM 队列和显存顶起来。仅在改尺寸/重建后或每秒保底重绘一次。
                    var idle = !acquired;
                    if (!idle || _needsCachedPresent || Environment.TickCount64 - _lastPresentTick >= 1000)
                    {
                        _needsCachedPresent = false;
                        RenderFrame(texture);
                    }
                }
                finally
                {
                    texture?.Dispose();
                    resource?.Dispose();
                    if (texture is not null) _capture.ReleaseFrame();
                }
            }
            catch (Exception ex)
            {
                _errorStreak++;
                if (_errorStreak <= 3 || _errorStreak % 20 == 0) _log.Warn($"render error #{_errorStreak}: {ex.Message}");
                DisposeAll();
                Thread.Sleep(_errorStreak >= 3 ? 600 : 300);
            }
        }
    }

    private void ProbeFrame(ID3D11Texture2D texture)
    {
        DrainProbe();
        if (_device is null || _context is null) return;
        var desc = texture.Description;
        if (desc.Format != Format.B8G8R8A8_UNorm && desc.Format != Format.R8G8B8A8_UNorm)
        {
            if (!_probeUnsupportedLogged)
            {
                _probeUnsupportedLogged = true;
                _log.Info($"frame probe: unsupported format {desc.Format}");
            }
            return;
        }
        var srcW = (int)desc.Width;
        var srcH = (int)desc.Height;
        if (srcW < 4 || srcH < 4) return;
        const int box = 64;
        var w = Math.Min(box, srcW);
        var h = Math.Min(box, srcH);
        try
        {
            if (_probeStaging is null || _probeW != w || _probeH != h)
            {
                _probeStaging?.Dispose();
                _probeStaging = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = desc.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    MiscFlags = ResourceOptionFlags.None,
                });
                _probeW = w;
                _probeH = h;
            }
            var sx = Math.Max(0, srcW / 2 - w / 2);
            var sy = Math.Max(0, srcH / 2 - h / 2);
            _probeSrcW = srcW;
            _probeSrcH = srcH;
            _context.CopySubresourceRegion(_probeStaging, 0, 0, 0, 0, texture, 0,
                new Vortice.Mathematics.Box(sx, sy, 0, sx + w, sy + h, 1));
            _probePending = true;
        }
        catch (Exception ex)
        {
            _probePending = false;
            if (_probeLogErrors++ < 2) _log.Warn($"frame probe copy failed: {ex.Message}");
        }
    }

    private void DrainProbe()
    {
        if (!_probePending || _probeStaging is null || _context is null) return;
        _probePending = false;
        var mapped = false;
        try
        {
            _context.Map(_probeStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var map);
            mapped = true;
            var pixels = _probeW * _probeH;
            if (pixels <= 0) return;
            long sum = 0;
            var white = 0;
            var black = 0;
            var rowPitch = (int)map.RowPitch;
            var data = map.DataPointer;
            for (var y = 0; y < _probeH; y++)
            {
                var row = data + y * rowPitch;
                for (var x = 0; x < _probeW; x++)
                {
                    var off = x * 4;
                    var b = Marshal.ReadByte(row, off);
                    var g = Marshal.ReadByte(row, off + 1);
                    var r = Marshal.ReadByte(row, off + 2);
                    sum += (r + g + b) / 3;
                    if (r >= 232 && g >= 232 && b >= 232) white++;
                    else if (r <= 10 && g <= 10 && b <= 10) black++;
                }
            }
            var frames = Interlocked.Increment(ref _probeFrames);
            var mean = (double)sum / pixels;
            var wr = (double)white / pixels;
            var br = (double)black / pixels;
            _lastFrameProbe = $"frames={frames} mean={mean:F0} white={wr:P0} black={br:P0} src={_probeSrcW}x{_probeSrcH}";
            if (wr >= 0.90)
            {
                var c = Interlocked.Increment(ref _whiteFrames);
                var now = Environment.TickCount64;
                var prev = Interlocked.Read(ref _lastWhiteLogTick);
                if (now - prev > 250 && Interlocked.CompareExchange(ref _lastWhiteLogTick, now, prev) == prev)
                {
                    _log.Warn($"frame probe: WHITE frame #{c} white={wr:P0} mean={mean:F0} src={_probeSrcW}x{_probeSrcH}");
                }
            }
            else if (br >= 0.98)
            {
                var c = Interlocked.Increment(ref _blackFrames);
                var now = Environment.TickCount64;
                var prev = Interlocked.Read(ref _lastBlackLogTick);
                if (now - prev > 1500 && Interlocked.CompareExchange(ref _lastBlackLogTick, now, prev) == prev)
                {
                    _log.Info($"frame probe: black frame #{c} black={br:P0} mean={mean:F0} src={_probeSrcW}x{_probeSrcH}");
                }
            }
        }
        catch (Exception ex)
        {
            if (_probeLogErrors++ < 2) _log.Warn($"frame probe read failed: {ex.Message}");
        }
        finally
        {
            if (mapped) { try { _context.Unmap(_probeStaging, 0); } catch { } }
        }
    }

    private void CaptureCursorShape(OutduplFrameInfo frameInfo)
    {
        if (_capture is null || frameInfo.PointerShapeBufferSize == 0) return;
        try
        {
            var data = _capture.TryReadPointerShape(out var info);
            if (data is null) return;
            var bgra = PointerShapeConverter.ToBgra32(data, info, out var w, out var h, out var hx, out var hy);
            if (bgra is null || w <= 0 || h <= 0) return;
            _cursorBgra = bgra;
            if (!_cursorShapeLogged) { _cursorShapeLogged = true; _log.Info($"DDA cursor shape {w}x{h} hot=({hx},{hy}) type={info.Type}"); }
            _cursorW = w; _cursorH = h; _cursorHotX = hx; _cursorHotY = hy;
        }
        catch (Exception ex) { _log.Warn($"cursor shape error: {ex.Message}"); }
    }

    public bool TryGetCursorShape(out byte[]? bgra, out int w, out int h, out int hotX, out int hotY)
    {
        bgra = _cursorBgra; w = _cursorW; h = _cursorH; hotX = _cursorHotX; hotY = _cursorHotY;
        return bgra is not null;
    }

    private void InitializePlaceholderDevice()
    {
        if (_placeholderDeviceOnly) return;
        _placeholderDeviceOnly = true;
        var result = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
            null, Vortice.Direct3D.DriverType.Hardware, Vortice.Direct3D11.DeviceCreationFlags.BgraSupport,
            new[] { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0 },
            out var device, out var featureLevel, out var context);
        if (result.Failure || device is null || context is null) throw new InvalidOperationException($"D3D11CreateDevice failed 0x{result.Code:X8}");
        _device = device;
        _context = context;
        using var factory = CreateDXGIFactory1<IDXGIFactory2>();
        var desc = new SwapChainDescription1(
            (uint)Math.Max(1, _width), (uint)Math.Max(1, _height),
            Format.B8G8R8A8_UNorm, false, Usage.RenderTargetOutput, 2,
            Scaling.Stretch, SwapEffect.FlipDiscard, AlphaMode.Ignore, SwapChainFlags.AllowTearing);
        _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, desc, null, null);
        _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(_backBuffer, null);
        _swapWidth = Math.Max(1, _width);
        _swapHeight = Math.Max(1, _height);
        _renderer = new ScreenRenderer(_device, _context);
        _needsCachedPresent = true;
        _log.Info("placeholder renderer ready (device-only)");
    }

    private static bool IsOutputPresent(DisplayOutput output)
    {
        try
        {
            return OutputCatalog.Enumerate().Any(o => string.Equals(o.ShortName, output.ShortName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return true;
        }
    }

    private void Initialize()
    {
        _placeholderDeviceOnly = false;
        if (_output is null) throw new InvalidOperationException("output not set");
        try
        {
            _capture = new DdaCapture(_output);
            _device = _capture.Device;
            _context = _capture.Context;
            using var factory = CreateDXGIFactory1<IDXGIFactory2>();
            var desc = new SwapChainDescription1(
                (uint)Math.Max(1, _width), (uint)Math.Max(1, _height),
                Format.B8G8R8A8_UNorm, false, Usage.RenderTargetOutput, 2,
                Scaling.Stretch, SwapEffect.FlipDiscard, AlphaMode.Ignore, SwapChainFlags.AllowTearing);
            _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, desc, null, null);
            _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _rtv = _device.CreateRenderTargetView(_backBuffer, null);
            _swapWidth = Math.Max(1, _width);
            _swapHeight = Math.Max(1, _height);
            _renderer = new ScreenRenderer(_device, _context);
            _needsCachedPresent = true;
            _log.Info($"render host ready {_output.ShortName}");
        }
        catch
        {
            DisposeAll();
            throw;
        }
    }

    public bool TryGetSourceSize(out int width, out int height)
    {
        width = _sourceW; height = _sourceH;
        return width > 0 && height > 0;
    }

    private void RenderFrame(ID3D11Texture2D? texture)
    {
        if (_renderer is null || _rtv is null || _swapChain is null) return;
        if (texture is not null)
        {
            var desc = texture.Description;
            _sourceW = (int)desc.Width;
            _sourceH = (int)desc.Height;
        }
        if (texture is not null)
        {
            _renderer.Render(texture, _rtv, _swapWidth, _swapHeight, default);
            _fpsFrames++; // 只统计真实新帧（DDA 新画面）
        }
        else
        {
            _renderer.RenderCached(_rtv, _swapWidth, _swapHeight, default);
        }
        _swapChain.Present(0, PresentFlags.AllowTearing);
        _lastPresentTick = Environment.TickCount64;
        if (_fpsWatch.ElapsedMilliseconds >= 2000)
        {
            CurrentFps = (int)Math.Round(_fpsFrames * 1000.0 / _fpsWatch.ElapsedMilliseconds);
            _log.Info($"fps≈{CurrentFps}");
            _fpsFrames = 0;
            _fpsWatch.Restart();
        }
    }

    private void ResizeSwapChain(int w, int h)
    {
        if (_swapChain is null || _device is null) return;
        _rtv?.Dispose(); _rtv = null;
        _backBuffer?.Dispose(); _backBuffer = null;
        _swapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.AllowTearing);
        _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(_backBuffer, null);
        _swapWidth = w;
        _swapHeight = h;
        _needsCachedPresent = true;
    }

    private void DisposeAll()
    {
        try
        {
            _renderer?.Dispose(); _renderer = null;
            _rtv?.Dispose(); _rtv = null;
            _backBuffer?.Dispose(); _backBuffer = null;
            _swapChain?.Dispose(); _swapChain = null;
            _capture?.Dispose(); _capture = null;
            _probeStaging?.Dispose(); _probeStaging = null;
            _probePending = false;
            _device = null;
            _context = null;
            _placeholderDeviceOnly = false;
            _needsCachedPresent = true;
        }
        catch { }
    }
    // ---------------- GDI placeholder overlay (child window, independent of D3D) ----------------
    private readonly object _placeholderLock = new();
    private nint _placeholderOverlayHwnd;
    private static bool _overlayClassRegistered;
    private static readonly object OverlayClassLock = new();
    private static RenderHost? _overlayOwner;
    private static nint _overlayBrush;
    private static readonly WndProcDelegate OverlayProcDelegate = OverlayWndProc;
    private static nint _overlayProcPtr;
    // 主渲染子窗口用自定义窗口类：不要系统 "static" 的浅色背景，也不做 GDI 擦除，
    // 避免子窗口被 invalidate/暴露时闪一帧白色（内容区连同上下黑边一起白）。
    private static bool _renderChildClassRegistered;
    private static readonly object RenderChildClassLock = new();
    private static nint _renderChildBrush;
    private static readonly WndProcDelegate RenderChildProcDelegate = RenderChildWndProc;
    private static nint _renderChildProcPtr;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassW
    {
        public uint Style; public nint LpfnWndProc; public int CbClsExtra; public int CbWndExtra;
        public nint HInstance; public nint HIcon; public nint HCursor; public nint HbrBackground;
        public nint LpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string LpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public nint Hdc; public int fErase; public int Left, Top, Right, Bottom; public int fRestore; public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Reserved;
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wparam, nint lparam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WndClassW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint wparam, nint lparam);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hwnd, out PaintStruct ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint hwnd, ref PaintStruct ps);
    [DllImport("user32.dll")] private static extern int FillRect(nint hdc, ref WinRect rect, nint brush);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool SetTextColor(nint hdc, uint color);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string faceName);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint hdc, string text, int length, ref WinRect rect, uint format);

    private const uint WmPaint = 0x000F;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmNcHitTest = 0x0084;
    private const nint HtTransparent = -1; // 鼠标命中穿透到父窗口：WindowChrome 才能在画面区边缘处理四边/四角缩放

    private void EnsureOverlayClass()
    {
        if (_overlayClassRegistered) return;
        lock (OverlayClassLock)
        {
            if (_overlayClassRegistered) return;
            _overlayOwner = this;
            _overlayBrush = CreateSolidBrush(0x000C0C0E); // 深色背景
            var wc = new WndClassW
            {
                Style = 0x0003, // CS_HREDRAW | CS_VREDRAW
                LpfnWndProc = _overlayProcPtr != 0 ? _overlayProcPtr : (_overlayProcPtr = Marshal.GetFunctionPointerForDelegate(OverlayProcDelegate)),
                HbrBackground = _overlayBrush,
                LpszClassName = "ScreenceptionOverlay",
            };
            RegisterClassW(ref wc);
            _overlayClassRegistered = true;
        }
    }

    private static nint OverlayWndProc(nint hwnd, uint msg, nint wparam, nint lparam)
    {
        if (msg == WmNcHitTest) return HtTransparent;
        if (msg == WmEraseBkgnd) return 1;
        if (msg == WmPaint)
        {
            _overlayOwner?.PaintPlaceholder(hwnd);
            return 0;
        }
        return DefWindowProc(hwnd, msg, wparam, lparam);
    }

    private void EnsureRenderChildClass()
    {
        if (_renderChildClassRegistered) return;
        lock (RenderChildClassLock)
        {
            if (_renderChildClassRegistered) return;
            _renderChildBrush = CreateSolidBrush(0x000000); // 黑底
            var wc = new WndClassW
            {
                Style = 0x0003, // CS_HREDRAW | CS_VREDRAW
                LpfnWndProc = _renderChildProcPtr != 0 ? _renderChildProcPtr : (_renderChildProcPtr = Marshal.GetFunctionPointerForDelegate(RenderChildProcDelegate)),
                HbrBackground = _renderChildBrush,
                LpszClassName = "ScreenceptionRenderChild",
            };
            RegisterClassW(ref wc);
            _renderChildClassRegistered = true;
        }
    }

    private static nint RenderChildWndProc(nint hwnd, uint msg, nint wparam, nint lparam)
    {
        // 恢复原来系统 "static" 子窗口的鼠标穿透行为；否则子窗口返回 HTCLIENT，
        // 覆盖区域（左/右/下边框）的 WM_NCHITTEST 到不了主窗口，WindowChrome 无法缩放。
        if (msg == WmNcHitTest) return HtTransparent;
        // 不给 GDI 机会刷背景（系统 "static" 默认是浅色）；画面完全由 D3D swapchain 提供。
        if (msg == WmEraseBkgnd) return 1;
        if (msg == WmPaint)
        {
            BeginPaint(hwnd, out var ps);
            EndPaint(hwnd, ref ps);
            return 0;
        }
        return DefWindowProc(hwnd, msg, wparam, lparam);
    }

    private void PaintPlaceholder(nint hwnd)
    {
        var ps = BeginPaint(hwnd, out var paint);
        try
        {
            GetClientRect(hwnd, out var rc);
            FillRect(paint.Hdc, ref rc, _overlayBrush);
            SetBkMode(paint.Hdc, 1); // TRANSPARENT

            var height = Math.Max(1, rc.Bottom - rc.Top);
            var titleFont = CreateFontW(Math.Max(16, height / 22), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            var subFont = CreateFontW(Math.Max(11, height / 46), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            try
            {
                SelectObject(paint.Hdc, titleFont);
                SetTextColor(paint.Hdc, 0x00F0F0F5);
                var titleRect = rc;
                titleRect.Top = (rc.Top + rc.Bottom) / 2 - height / 12 - 8;
                titleRect.Bottom = titleRect.Top + height / 8;
                DrawTextW(paint.Hdc, _placeholderText, -1, ref titleRect, 0x00000001 | 0x00000010); // CENTER | VCENTER

                SelectObject(paint.Hdc, subFont);
                SetTextColor(paint.Hdc, 0x00A0A0A8);
                var subRect = rc;
                subRect.Top = titleRect.Bottom + 4;
                subRect.Bottom = subRect.Top + height / 12;
                DrawTextW(paint.Hdc, "Reconfiguring virtual display…", -1, ref subRect, 0x00000001 | 0x00000010);
            }
            finally
            {
                DeleteObject(titleFont);
                DeleteObject(subFont);
            }
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

    private void ShowPlaceholderOverlay()
    {
        lock (_placeholderLock)
        {
            ShowPlaceholderOverlayCore();
        }
    }

    private void ShowPlaceholderOverlayCore()
    {
        if (_hwnd == 0) return;
        EnsureOverlayClass();
        if (_placeholderOverlayHwnd == 0)
        {
            var w = Math.Max(1, _width);
            var h = Math.Max(1, _height);
            _placeholderOverlayHwnd = CreateWindowExW(0, "ScreenceptionOverlay", "", 0x40000000 | 0x04000000,
                0, 0, w, h, _hwnd, 0, 0, 0); // WS_CHILD | WS_CLIPSIBLINGS
        }
        if (_placeholderOverlayHwnd == 0) return;
        SetWindowPos(_placeholderOverlayHwnd, 0, 0, 0, Math.Max(1, _width), Math.Max(1, _height), SwpNoZOrder | SwpNoActivate);
        ShowWindow(_placeholderOverlayHwnd, 8); // SW_SHOWNA
        InvalidateRect(_placeholderOverlayHwnd, 0, true);
        UpdateWindow(_placeholderOverlayHwnd);
        if (!_placeholderActive) ShowWindow(_placeholderOverlayHwnd, 0); // 防竞态：已清除则立刻隐藏
    }
}














