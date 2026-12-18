using System.Runtime.InteropServices;

namespace Screenception.Desktop;

public partial class MainWindow
{
    private bool _rawRegistered;
    private readonly object _clipGate = new();
    private System.Threading.Timer? _clipWatch;
    private ClipRect? _heldClip;
    private long _clipPulse;
    private long _dragReleaseUntil;
    private int _dragRelocks;
    private volatile bool _emergencyOff;
    private volatile string _clipStatus = "idle";

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ClipRect(int Left, int Top, int Right, int Bottom);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClipCursor(out ClipRect rect);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(in ClipRect rect);
    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    private static extern bool ClearClip(nint nullRect);

    private void BeginClip()
    {
        if (!_rawRegistered || !TryGetVirtualBounds(out var l, out var t, out var r, out var b))
        { _clipStatus = "fallback:no-raw-or-bounds"; return; }
        var h = MonitorFromPoint(new WinPoint { X = l, Y = t }, 0);
        var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>(), Device = "" };
        if (h == 0 || !GetMonitorInfo(h, ref info) || info.Monitor.Left != l || info.Monitor.Top != t ||
            info.Monitor.Right != r || info.Monitor.Bottom != b ||
            !string.Equals(info.Device, _output.ShortName, StringComparison.OrdinalIgnoreCase))
        { _clipStatus = "fallback:layout"; return; }

        var desktop = DesktopRect();
        var target = new ClipRect(l, t, r, b);
        lock (_clipGate)
        {
            if (_emergencyOff || _heldClip != null) return;
            if (!GetClipCursor(out var current) || current != desktop || target == desktop)
            { _clipStatus = "fallback:busy"; return; }
            _clipWatch ??= new System.Threading.Timer(WatchClip, null, -1, -1);
            _clipPulse = Environment.TickCount64;
            if (!ClipCursor(in target)) { _clipStatus = $"fallback:{Marshal.GetLastWin32Error()}"; return; }
            _heldClip = target;
            _dragReleaseUntil = GetAsyncKeyState(1) < 0 ? _clipPulse + 250 : 0;
            _clipStatus = "held";
            _clipWatch.Change(40, 40);
        }
    }

    // ClipCursor is shared. Never clear a different rectangle or fight another app.
    private void EndClip(string reason)
    {
        lock (_clipGate)
        {
            if (_heldClip is not { } held) return;
            if (!GetClipCursor(out var current) || (current == held && !ClearClip(0)))
            {
                _clipStatus = "release-pending";
                _clipPulse = 0; // retry on the independent timer, even during shutdown
                return;
            }
            _heldClip = null;
            _clipWatch?.Change(-1, -1);
            _clipStatus = current == held ? reason : "fallback:replaced";
        }
    }

    private static ClipRect DesktopRect()
    {
        var x = GetSystemMetrics(76); var y = GetSystemMetrics(77);
        return new ClipRect(x, y, x + GetSystemMetrics(78), y + GetSystemMetrics(79));
    }

    private void WatchClip(object? state)
    {
        lock (_clipGate)
        {
            if (_heldClip is not { } held) return;
            if ((GetAsyncKeyState(0x11) & GetAsyncKeyState(0x12) & GetAsyncKeyState(0x7B) & 0x8000) != 0)
            {
                _emergencyOff = true;
                _boundary.SetBoundary();
                EndClip("emergency");
            }
            else if (_clipPulse == 0 || Environment.TickCount64 - _clipPulse > 500) EndClip("watchdog");
            else if (GetClipCursor(out var current))
            {
                var now = Environment.TickCount64;
                var dragging = GetAsyncKeyState(1) < 0;
                if (dragging) _dragReleaseUntil = now + 250;
                if (current == held) return;
                // A native move loop may restore the full desktop on button-up.
                // Only repair that transition, once per drag, never another app's rectangle.
                if (now <= _dragReleaseUntil && current == DesktopRect() && CursorLockEnabled)
                {
                    if (dragging) return;
                    _dragReleaseUntil = 0;
                    if (ClipCursor(in held))
                    {
                        Interlocked.Increment(ref _dragRelocks);
                        _clipStatus = "held-after-drag";
                        return;
                    }
                }
                _heldClip = null;
                _clipWatch?.Change(-1, -1);
                _clipStatus = "fallback:replaced";
            }
        }
    }
}
