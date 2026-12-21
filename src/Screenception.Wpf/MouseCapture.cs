using System.Runtime.InteropServices;
using Screenception.Core;

namespace Screenception.Desktop;

public partial class MainWindow
{
    private readonly DoubleCtrl _gesture = new();
    private readonly CursorBoundary _boundary = new();
    private bool _switchEnabled;
    private PointI? _returnPoint;
    public bool MouseCaptureEnabled => _switchEnabled && !_emergencyOff;
    public bool CursorLockEnabled => _settings.LockCursorToVirtualDisplay;
    private bool CanSwitch => MouseCaptureEnabled && _rawRegistered && _outputReady && IsVisible &&
        WindowState != System.Windows.WindowState.Minimized && !_applyingResolution && !_dragging && !_exiting;
    // 边界保护：只要 Mouse Capture 开着、虚拟屏就绪且没有处于捕获中，就阻止光标进入虚拟屏。
    // 不要求窗口可见/非最小化：关闭到托盘、最小化时虚拟屏不可见，更不能让光标跑进去。
    private bool BoundaryWanted => MouseCaptureEnabled && _outputReady && !_applyingResolution && !_exiting && !_returnPoint.HasValue;

    [DllImport("user32.dll")] private static extern uint GetMessageTime();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(WinPoint point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);

    private bool OverViewer(PointI p)
    {
        // A window being dragged can cover the viewer. The image bounds still apply.
        if (GetAsyncKeyState(1) < 0) return true;
        var hit = WindowFromPoint(new WinPoint { X = p.X, Y = p.Y });
        return hit != 0 && GetAncestor(hit, 2) == _source?.Handle;
    }
    private static bool OtherModifierDown() => GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x12) < 0 ||
        GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0;

    public void ToggleMouseCapture()
    {
        _switchEnabled = !MouseCaptureEnabled;
        _emergencyOff = false;
        ReleasePointer(true);
        _settings.AutoPortal = _switchEnabled;
        _settings.Save();
        CheckCapture();
    }

    public void SetCursorLock(bool enabled)
    {
        if (enabled == CursorLockEnabled) return;
        _settings.LockCursorToVirtualDisplay = enabled;
        if (!enabled) EndClip("unlocked");
        else if (_returnPoint.HasValue && CanSwitch && GetCursorPos(out var p) && IsPointInVirtual(p.X, p.Y))
            BeginClip();
        _settings.Save();
        CheckCapture();
    }

    // Map pixel centres both ways, excluding the title bar and letterbox margins.
    private static int MapAxis(int value, int from, int end, int to, int limit) =>
        to + (int)((2L * (value - from) + 1) * (limit - to) / (2L * (end - from)));

    private void ToggleCapture()
    {
        RefreshOutputBounds();
        if (!CanSwitch || !GetCursorPos(out var p) || !TryGetVirtualBounds(out var l, out var t, out var r, out var b)) return;
        if (IsPointInVirtual(p.X, p.Y))
        {
            // Read the current virtual position BEFORE releasing the clip. This also
            // handles a drag that lost confinement and no longer has a return point.
            ReleasePointer(false);
            PointI? target = null;
            if (TryGetImageRect(out var image))
            {
                var mapped = new PointI {
                    X = MapAxis(p.X, l, r, image.Left, image.Right),
                    Y = MapAxis(p.Y, t, b, image.Top, image.Bottom)
                };
                if (!IsPointInVirtual(mapped.X, mapped.Y) && MonitorFromPoint(new WinPoint { X = mapped.X, Y = mapped.Y }, 0) != 0)
                    target = mapped;
            }
            if (target is not { } dest || _emergencyOff) return;
            var ok = SetCursorPos(dest.X, dest.Y);
            _log.Info($"capture: virtual ({p.X},{p.Y}) -> viewer ({dest.X},{dest.Y}) ok={ok} clip={_clipStatus}");
            ArmBoundary();
            UpdateCursorFast(true);
            return;
        }
        if (!TryGetImageRect(out var rect) || !InsideRect(rect, p.X, p.Y) || !OverViewer(p)) return;
        if (_returnPoint.HasValue) ReleasePointer(false);
        int x = MapAxis(p.X, rect.Left, rect.Right, l, r);
        int y = MapAxis(p.Y, rect.Top, rect.Bottom, t, b);

        _boundary.SetBoundary();
        if (CursorLockEnabled)
        {
            BeginClip();
            lock (_clipGate)
            {
                if (_heldClip == null) { _log.Warn($"capture skipped: {_clipStatus}"); ArmBoundary(); return; }
            }
        }
        else _clipStatus = "unlocked";
        _returnPoint = p;
        if (!SetCursorPos(x, y)) { ReleasePointer(true); return; }
        _log.Info($"capture: desktop ({p.X},{p.Y}) -> virtual ({x},{y}) clip={_clipStatus}");
        UpdateCursorFast(true);
    }

    private void ReleasePointer(bool restore)
    {
        _gesture.Reset();
        _boundary.SetBoundary();
        var origin = _returnPoint;
        _returnPoint = null;
        EndClip("released");
        if (restore && origin is { } p && !_emergencyOff && (_clipStatus == "released" ||
            (!CursorLockEnabled && GetCursorPos(out var current) && IsPointInVirtual(current.X, current.Y))))
        {
            var ok = SetCursorPos(p.X, p.Y);
            _log.Info($"capture: return ({p.X},{p.Y}) ok={ok}");
            UpdateCursorFast(true);
        }
        ArmBoundary();
    }

    private void ArmBoundary()
    {
        if (!BoundaryWanted || !TryGetVirtualBounds(out var l, out var t, out var r, out var b))
        {
            _boundary.SetBoundary();
            return;
        }
        // 未捕获时若光标意外在虚拟屏内：先强行挪回物理屏；边界是单向的，就算没挪成功也允许移出、不允许再进。
        if (GetCursorPos(out var p) && IsPointInVirtual(p.X, p.Y)) EjectCursorFromVirtual("arm-boundary");
        _boundary.SetBoundary(l, t, r, b);
    }

    private bool EjectCursorFromVirtual(string reason)
    {
        if (!GetCursorPos(out var p) || !TryGetVirtualBounds(out _, out _, out _, out _))
            return false;
        if (!IsPointInVirtual(p.X, p.Y)) return false;
        PointI? dest = _returnPoint is { } rp && !IsPointInVirtual(rp.X, rp.Y) ? rp : FindNearestPhysicalPoint(p);
        if (dest is not { } d) return false;
        var ok = SetCursorPos(d.X, d.Y);
        if (ok)
        {
            _boundary.ResetTracking();
            UpdateCursorFast(true);
        }
        _log.Info($"capture: eject virtual ({p.X},{p.Y}) -> ({d.X},{d.Y}) reason={reason} ok={ok}");
        return ok;
    }

    // 虚拟屏内当前点最近的物理显示器像素：把误入虚拟屏的光标挪到用户看得见的地方。
    private PointI? FindNearestPhysicalPoint(PointI p)
    {
        try
        {
            PointI? best = null;
            long bestDist = long.MaxValue;
            foreach (var o in OutputCatalog.Enumerate())
            {
                if (string.Equals(o.ShortName, _output.ShortName, StringComparison.OrdinalIgnoreCase)) continue;
                var b = o.DesktopBounds;
                if (b.Right <= b.Left || b.Bottom <= b.Top) continue;
                var x = Math.Clamp(p.X, b.Left, b.Right - 1);
                var y = Math.Clamp(p.Y, b.Top, b.Bottom - 1);
                if (IsPointInVirtual(x, y)) continue; // 物理屏与虚拟屏重叠的异常布局
                long dx = x - p.X, dy = y - p.Y;
                var dist = dx * dx + dy * dy;
                if (dist < bestDist) { bestDist = dist; best = new PointI { X = x, Y = y }; }
            }
            if (best is not null) return best;
            var sw = GetSystemMetrics(0);
            var sh = GetSystemMetrics(1);
            if (sw > 0 && sh > 0)
            {
                var fb = new PointI { X = sw / 2, Y = sh / 2 };
                if (!IsPointInVirtual(fb.X, fb.Y)) return fb;
            }
            return null;
        }
        catch { return null; }
    }

    // Only maintain safety leases here. Mouse movement cannot trigger a transfer.
    private void CheckCapture()
    {
        if (!CanSwitch)
        {
            _gesture.Reset();
            if (_returnPoint.HasValue) ReleasePointer(!_emergencyOff);
            if (BoundaryWanted)
            {
                if (GetCursorPos(out var p) && IsPointInVirtual(p.X, p.Y)) EjectCursorFromVirtual("watchdog");
                ArmBoundary();
            }
            else _boundary.SetBoundary();
            return;
        }
        if (!_returnPoint.HasValue) { ArmBoundary(); return; }
        if (!CursorLockEnabled)
        {
            if (GetCursorPos(out var p) && !IsPointInVirtual(p.X, p.Y)) ReleasePointer(false);
            return;
        }
        lock (_clipGate)
        {
            if (_heldClip is { } held && _clipPulse != 0 && TryGetVirtualBounds(out var l, out var t, out var r, out var b)
                && held == new ClipRect(l, t, r, b))
            {
                _clipPulse = Environment.TickCount64;
                return;
            }
        }
        _log.Warn($"capture: confinement lost clip={_clipStatus}");
        ReleasePointer(false);
    }
}
