using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Screenception.Desktop;

/// <summary>Per-pixel alpha layered cursor window (pure Win32).</summary>
public sealed class CursorOverlay : IDisposable
{
    private nint _hwnd;
    private nint _screenDc;
    private nint _memDc;
    private nint _dib;
    private nint _dibBits;
    private nint _oldBitmap;
    private int _width, _height, _hotX, _hotY;

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int SwShowNoActivate = 4;

    [StructLayout(LayoutKind.Sequential)] private struct PointI { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SizeI { public int Cx, Cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter; public uint ClrUsed, ClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public BitmapInfoHeader Header; public uint Colors; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint hwnd, nint dstDc, ref PointI dst, ref SizeI size, nint srcDc, ref PointI src, int key, ref BlendFunction blend, int flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo bmi, uint usage, out nint bits, nint section, uint offset);

    public CursorOverlay()
    {
        _screenDc = GetDC(0);
        _hwnd = CreateWindowEx(
            WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate,
            "static", "", WsPopup, -32000, -32000, 1, 1, 0, 0, 0, 0);
        ShowWindow(_hwnd, SwShowNoActivate);
    }

    public void SetShape(byte[] bgra, int width, int height, int hotX, int hotY)
    {
        if (width <= 0 || height <= 0) return;
        if (_memDc != 0)
        {
            if (_oldBitmap != 0) { SelectObject(_memDc, _oldBitmap); _oldBitmap = 0; }
            DeleteDC(_memDc);
            _memDc = 0;
        }
        if (_dib != 0) { DeleteObject(_dib); _dib = 0; }

        var screenDc = GetDC(0);
        try { _memDc = CreateCompatibleDC(screenDc); }
        finally { ReleaseDC(0, screenDc); }
        var bmi = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width, Height = -height, Planes = 1, BitCount = 32, Compression = 0,
            },
        };
        _dib = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, 0, 0);
        _oldBitmap = SelectObject(_memDc, _dib);

        var premul = new byte[width * height * 4];
        for (var i = 0; i < premul.Length; i += 4)
        {
            var a = bgra[i + 3];
            premul[i] = (byte)(bgra[i] * a / 255);
            premul[i + 1] = (byte)(bgra[i + 1] * a / 255);
            premul[i + 2] = (byte)(bgra[i + 2] * a / 255);
            premul[i + 3] = a;
        }
        Marshal.Copy(premul, 0, _dibBits, premul.Length);
        _width = width; _height = height; _hotX = hotX; _hotY = hotY;
    }

    public void Update(int screenX, int screenY, bool visible)
    {
        if (_hwnd == 0 || _dibBits == 0) return;
        var dst = visible ? new PointI { X = screenX - _hotX, Y = screenY - _hotY } : new PointI { X = -32000, Y = -32000 };
        var size = new SizeI { Cx = _width, Cy = _height };
        var src = new PointI();
        var blend = new BlendFunction { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        var dc = _screenDc;
        if (dc == 0) dc = GetDC(0);
        try
        {
            var ok = UpdateLayeredWindow(_hwnd, dc, ref dst, ref size, _memDc, ref src, 0, ref blend, 2);
            if (!ok && dc == _screenDc)
            {
                // 显示器/会话变化后缓存的屏幕 DC 可能失效：重新取一次再试
                ReleaseDC(0, _screenDc);
                _screenDc = GetDC(0);
                dc = _screenDc;
                if (dc != 0) ok = UpdateLayeredWindow(_hwnd, dc, ref dst, ref size, _memDc, ref src, 0, ref blend, 2);
            }
            if (ok)
            {
                // 强制保持在 TopMost 带最上层，否则会被 TopMost 的 WPF 主窗口盖住
                SetWindowPos(_hwnd, new nint(-1), 0, 0, 0, 0, 0x0002 | 0x0001 | 0x0010); // NOMOVE|NOSIZE|NOACTIVATE
            }
        }
        finally { if (dc != _screenDc) ReleaseDC(0, dc); }
    }

    public void Dispose()
    {
        if (_screenDc != 0) { ReleaseDC(0, _screenDc); _screenDc = 0; }
        if (_hwnd != 0) { DestroyWindow(_hwnd); _hwnd = 0; }
        if (_memDc != 0)
        {
            if (_oldBitmap != 0) { SelectObject(_memDc, _oldBitmap); _oldBitmap = 0; }
            DeleteDC(_memDc);
            _memDc = 0;
        }
        if (_dib != 0) { DeleteObject(_dib); _dib = 0; }
    }
}

