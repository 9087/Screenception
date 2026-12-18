using System.Runtime.InteropServices;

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
        // Never immobilize a pointer already on the virtual screen (e.g. after unlock).
        if (CanSwitch && !_returnPoint.HasValue && TryGetVirtualBounds(out var l, out var t, out var r, out var b)
            && GetCursorPos(out var p) && !IsPointInVirtual(p.X, p.Y))
            _boundary.SetBoundary(l, t, r, b);
        else _boundary.SetBoundary();
    }

    // Only maintain safety leases here. Mouse movement cannot trigger a transfer.
    private void CheckCapture()
    {
        if (!CanSwitch)
        {
            _gesture.Reset();
            _boundary.SetBoundary();
            if (_returnPoint.HasValue) ReleasePointer(!_emergencyOff);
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
