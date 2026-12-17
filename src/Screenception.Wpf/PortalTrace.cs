using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace Screenception.Desktop;

public partial class MainWindow
{
    private readonly PortalTrace _trace = new();

    private sealed record PendingWarp(string Source, LandingWindow Window, Func<PointI, int, bool> Confirm);
    private PendingWarp? _pendingWarp;

    private void TraceWarp(int x, int y, string source, Func<PointI, int, bool>? confirm = null)
    {
        _pendingWarp = null;
        if (_trace.Active)
        {
            var known = GetCursorPos(out var before);
            _trace.Begin(source, x, y, before.X, before.Y, known);
        }
        var error = PortalInput.Move(x, y, GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        var read = GetCursorPos(out var actual);
        if (error != 0)
        {
            if (_trace.Active) _trace.End(actual.X, actual.Y, false, read);
            _log.Warn($"portal: SendInput failed {source} error={error}");
            CancelPortalCandidate();
            return;
        }
        if (_trace.Active) _trace.End(actual.X, actual.Y, true, read);
        // A successful immediate read is only a sample, never the end of a portal warp.
        if (confirm != null) _pendingWarp = new(source, new LandingWindow(x, y), confirm);
    }

    private void CheckLanding(PointI position)
    {
        if (_pendingWarp is not { } pending) return;
        var w = pending.Window;
        var elapsed = w.ElapsedMs;
        if (IsAnyMouseButtonDown())
        {
            _trace.Sample("button-cancel", position.X, position.Y, elapsed, 0);
            ResetPortal(false);
            return;
        }
        if (elapsed < 8) return;
        if (pending.Confirm(position, w.Tolerance))
        {
            _pendingWarp = null;
            _trace.Sample("stable", position.X, position.Y, elapsed, w.Retries);
            return;
        }
        if (w.TryCorrect(position.X, position.Y, elapsed))
        {
            _trace.Correction(position.X, position.Y, w.X, w.Y);
            var error = PortalInput.Move(w.X, w.Y, GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
            _log.Info($"portal: A4 correct {pending.Source} ({position.X},{position.Y}) -> ({w.X},{w.Y}) after {elapsed}ms error={error}");
            if (error == 0) return;
        }
        else if (elapsed < 60) return;
        _trace.Sample("abandon", position.X, position.Y, elapsed, w.Retries);
        _log.Warn($"portal: A4 abandon {pending.Source} after {elapsed}ms at ({position.X},{position.Y}) retries={w.Retries}");
        ResetPortal(false);
    }
}

// A4: require both a discontinuous raw-time sample and a later polling sample.
// Counts are not pixels: use a generous motion envelope, not a displacement conversion.
internal sealed class LandingWindow(int x, int y)
{
    internal int X => x;
    internal int Y => y;
    private long _start = Stopwatch.GetTimestamp();
    private long _motion;
    private bool _jump, _absolute;
    internal int Retries { get; private set; }
    internal int ElapsedMs => (int)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
    internal int Tolerance => (int)Math.Min(256, 8 + 4 * _motion);
    private long Distance(int px, int py) => Math.Max(Math.Abs((long)px - x), Math.Abs((long)py - y));

    internal void Observe(int px, int py, int dx, int dy, bool absolute)
    {
        _absolute |= absolute;
        if (absolute || (dx == 0 && dy == 0)) return;
        _motion += Math.Abs((long)dx) + Math.Abs((long)dy);
        if (ElapsedMs <= 24 && Distance(px, py) > 128 + 4 * _motion) _jump = true;
    }

    internal bool TryCorrect(int px, int py, int elapsed)
    {
        if (Retries != 0 || !_jump || _absolute || elapsed < 8 || elapsed > 48 ||
            Distance(px, py) <= 128 + 4 * _motion) return false;
        Retries++;
        _start = Stopwatch.GetTimestamp();
        _motion = 0;
        _jump = false;
        return true;
    }
}

internal static class PortalInput
{
    internal const uint Tag = 0x53435033; // SCP3; RAWMOUSE only carries the low 32 bits.
    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input { public uint Type; public MouseInput Mouse; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);

    // Select the centre of a pixel's 16-bit bin, including desktops with negative origins.
    internal static int Normalize(int pixel, int origin, int size) =>
        (int)((2 * Math.Clamp((long)pixel - origin, 0, size - 1) + 1) * 32768 / size);

    internal static int Move(int x, int y, int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0) return 87;
        var input = new Input { Type = 0, Mouse = new MouseInput {
            X = Normalize(x, left, width), Y = Normalize(y, top, height),
            Flags = 0x0001 | 0x2000 | 0x4000 | 0x8000, // MOVE | NOCOALESCE | VIRTUALDESK | ABSOLUTE
            ExtraInfo = Tag
        }};
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) == 1) return 0;
        var error = Marshal.GetLastWin32Error();
        return error == 0 ? -1 : error;
    }
}

// The optional hook only appends move events, never changes input.
internal sealed class PortalTrace : IDisposable
{
    private readonly record struct Row(long Time, string Kind, int X, int Y, int A, int B);
    private readonly record struct Window(long Start, DateTime Clock, string Source, string Reason);
    private readonly record struct Snapshot(Window Window, Row[] Rows, bool Truncated);
    private static readonly long Pre = Stopwatch.Frequency / 20, Post = Stopwatch.Frequency * 150 / 1000;
    private readonly Row[] _ring = new Row[8192];
    private readonly object _gate = new();
    private long _count;
    private Window _recent, _suspect;
    private Snapshot? _saved, _fallback;
    private bool _watch;
    private int _lastX, _lastY, _toX, _toY, _beforeX, _beforeY;
    private bool _known;
    private int _warps, _alerts, _corrections;
    internal void Correction(int x, int y, int tx, int ty)
    {
        _corrections++;
        Add("correct", x, y, tx, ty);
        if (_watch) Flag("correction");
    }
    internal volatile bool Active;

    private void Add(string kind, int x, int y, int a = 0, int b = 0)
    {
        lock (_gate) _ring[_count++ % _ring.Length] = new(Stopwatch.GetTimestamp(), kind, x, y, a, b);
    }

    internal void Begin(string source, int x, int y, int bx, int by, bool known)
    {
        _warps++;
        _watch = false;
        _recent = new(Stopwatch.GetTimestamp(), DateTime.Now, source, "latest");
        (_toX, _toY, _beforeX, _beforeY, _known) = (x, y, bx, by, known);
        Add(known ? "before" : "before?", bx, by);
        Add(source, x, y);
    }

    internal void End(int x, int y, bool ok, bool read)
    {
        Add("actual", x, y, ok ? 1 : 0, read ? 1 : 0);
        (_lastX, _lastY) = (x, y);
        _watch = ok && read;
        if (!_watch || Distance(x, y, _toX, _toY) > 8) Flag("landing");
    }

    private static long Distance(int x, int y, int u, int v) => Math.Max(Math.Abs((long)x - u), Math.Abs((long)y - v));

    internal void Sample(string kind, int x, int y, int a, int b)
    {
        if (!Active) return;
        Add(kind, x, y, a, b);
        if (!_watch || Stopwatch.GetTimestamp() - _recent.Start > Post) return;
        if (kind == "adopt") Flag("re-adopt");
        else if (Distance(x, y, _lastX, _lastY) >= 256) Flag("step>=256");
        else if (_known && Distance(x, y, _toX, _toY) >= 128 &&
                 Distance(x, y, _beforeX, _beforeY) * 2 < Distance(x, y, _toX, _toY)) Flag("near-origin");
        (_lastX, _lastY) = (x, y);
    }

    private void Flag(string reason)
    {
        _watch = false;
        _alerts++;
        _suspect = _recent with { Reason = reason };
        Add(reason, 0, 0);
    }

    internal void Pump(bool active)
    {
        Active = active;
        var now = Stopwatch.GetTimestamp();
        if (_suspect.Start != 0 && now - _suspect.Start >= Post)
        {
            _saved = Capture(_suspect);
            _suspect = default;
        }
        if (_recent.Start != 0 && now - _recent.Start >= Post)
        {
            _watch = false;
            _fallback = _saved is { } last && last.Window.Start == _recent.Start ? last : Capture(_recent);
            _recent = default;
        }
    }

    private Snapshot Capture(Window window)
    {
        lock (_gate)
        {
            var first = Math.Max(0, _count - _ring.Length);
            var truncated = first > 0 && _ring[first % _ring.Length].Time > window.Start - Pre;
            var end = _count;
            while (end > first && _ring[(end - 1) % _ring.Length].Time > window.Start + Post) end--;
            var start = end;
            while (start > first && _ring[(start - 1) % _ring.Length].Time >= window.Start - Pre) start--;
            var rows = new Row[end - start];
            for (int i = 0; i < rows.Length; i++) rows[i] = _ring[(start + i) % _ring.Length];
            return new(window, rows, truncated);
        }
    }

    internal void AppendTo(StringBuilder sb)
    {
        Pump(Active);
        sb.AppendLine($"---- Auto Portal A4 | hook={_status} moves={Interlocked.Read(ref _moves)} own={Interlocked.Read(ref _own)} warps={_warps} corrections={_corrections} suspects={_alerts} ----");
        Snapshot? selected = _suspect.Start != 0 ? Capture(_suspect) : _saved;
        selected ??= _recent.Start != 0 ? Capture(_recent) : _fallback;
        if (selected is not { } snap) { sb.AppendLine("No traced warp yet."); return; }
        var w = snap.Window;
        sb.AppendLine($"{w.Clock:HH:mm:ss.fff} {w.Source} reason={w.Reason} range=-50..150ms pending={Stopwatch.GetTimestamp()-w.Start<Post} truncated={snap.Truncated}");
        sb.AppendLine("ms kind x y a b | raw=cursor+delta, abs=cursor+deviceXY, tick/adopt=cursor+sum, LL/self=event+flags+OSms, queued=cursor+target, actual=cursor+sent/readOK");
        foreach (var r in snap.Rows)
            sb.AppendLine(FormattableString.Invariant($"{(r.Time-w.Start)*1000.0/Stopwatch.Frequency:F3} {r.Kind} {r.X} {r.Y} {r.A} {r.B}"));
        sb.AppendLine("---- end A4 ----");
    }

    private delegate nint MouseProc(int code, nint message, nint data);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int type, MouseProc callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    private volatile Dispatcher? _dispatcher;
    private volatile bool _stopping;
    private volatile string _status = "starting";
    private long _moves, _own;

    internal void Start()
    {
        if (!Environment.GetCommandLineArgs().Contains("--portal-hook")) { _status = "off"; return; }
        new Thread(RunHook) { IsBackground = true, Name = "A4 mouse diagnostics" }.Start();
    }

    private void RunHook()
    {
        MouseProc callback = Observe;
        nint hook = 0;
        try
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            if (_stopping) return;
            hook = SetWindowsHookExW(14, callback, GetModuleHandle(null), 0);
            if (hook == 0) { _status = $"error:{Marshal.GetLastWin32Error()}"; return; }
            _status = "installed";
            Dispatcher.Run();
        }
        catch (Exception ex) { _status = ex.GetType().Name; }
        finally
        {
            if (hook != 0) UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
            _dispatcher = null;
        }
    }

    private nint Observe(int code, nint message, nint data)
    {
        if (code == 0 && message == 0x0200 && Active)
        {
            // dwExtraInfo follows time with pointer-sized alignment.
            Interlocked.Increment(ref _moves);
            var own = Marshal.ReadIntPtr(data, IntPtr.Size == 8 ? 24 : 20) == (nint)PortalInput.Tag;
            if (own) Interlocked.Increment(ref _own);
            Add(own ? "self" : "LL", Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4), Marshal.ReadInt32(data, 12), Marshal.ReadInt32(data, 16));
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        Active = false;
        _stopping = true;
        _dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
    }
}
