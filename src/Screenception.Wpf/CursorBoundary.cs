using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Screenception.Desktop;

// No cursor repositioning in the hook. Only reject moves into the isolated display.
internal sealed class CursorBoundary : IDisposable
{
    internal string Status => _status;
    internal long Blocked => Interlocked.Read(ref _blocked);
    private delegate nint MouseProc(int code, nint message, nint data);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int type, MouseProc callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    private volatile Dispatcher? _dispatcher;
    private volatile bool _stopping;
    private volatile string _status = "starting";
    private long _blocked;
    private volatile Boundary? _boundary;
    private long _heartbeat;
    private int _lastX, _lastY, _hasLast;

    internal sealed record Boundary(int Left, int Top, int Right, int Bottom)
    {
        internal bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    }

    internal void SetBoundary(int left = 0, int top = 0, int right = 0, int bottom = 0)
    {
        if (right <= left || bottom <= top)
        {
            if (_boundary != null)
            {
                _boundary = null;
                Interlocked.Exchange(ref _hasLast, 0);
            }
            return;
        }
        var old = _boundary;
        if (old == null || old.Left != left || old.Top != top || old.Right != right || old.Bottom != bottom)
        {
            _boundary = new(left, top, right, bottom);
            Interlocked.Exchange(ref _hasLast, 0);
        }
        Interlocked.Exchange(ref _heartbeat, Environment.TickCount64);
    }

    // 光标被程序挪动后调用：清掉“上一次位置”，让下一次移动按当前真实位置重新判断方向。
    internal void ResetTracking() => Interlocked.Exchange(ref _hasLast, 0);

    internal bool Blocks(int x, int y, long now) => !_stopping &&
        _boundary is { } area && area.Contains(x, y) && now - Interlocked.Read(ref _heartbeat) < 250;

    internal void Start()
    {
        new Thread(RunHook) { IsBackground = true, Name = "Mouse capture boundary" }.Start();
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
        if (code == 0 && message == 0x0200)
        {
            var x = Marshal.ReadInt32(data);
            var y = Marshal.ReadInt32(data, 4);
            var now = Environment.TickCount64;
            if (_boundary is { } area && Blocks(x, y, now))
            {
                // 只拦“从外进内”；已经在区域内的移动全部放行，保证光标能移出去，不会被冻在虚拟屏里。
                var hadLast = Volatile.Read(ref _hasLast) != 0;
                var lastInside = hadLast && area.Contains(Volatile.Read(ref _lastX), Volatile.Read(ref _lastY));
                if (!lastInside)
                {
                    Interlocked.Increment(ref _blocked);
                    return 1;
                }
            }
            Volatile.Write(ref _lastX, x);
            Volatile.Write(ref _lastY, y);
            Volatile.Write(ref _hasLast, 1);
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        SetBoundary();
        _stopping = true;
        _dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
    }
}
