using System.Runtime.InteropServices;

namespace Screenception.Core;

public sealed record CursorSnapshot(bool Visible, int ScreenX, int ScreenY, int HotX, int HotY, int Width, int Height, byte[] Bgra);

/// <summary>读取系统当前鼠标指针位图（用于在 viewer 里自绘指针）。</summary>
public static class SystemCursor
{
    private const int DiNormal = 3;
    private const int CursorShowing = 0x00000001;
    private const int DibRgbColors = 0;
    private static readonly object Gate = new();
    private static CursorSnapshot? _cache;
    private static nint _cachedHandle;
    private static int _cachedWidth;
    private static int _cachedHeight;

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo { public int CbSize; public int Flags; public nint HCursor; public Point PtScreenPos; }
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo { public bool FIcon; public int XHotspot; public int YHotspot; public nint HbmMask; public nint HbmColor; }
    [StructLayout(LayoutKind.Sequential)] private struct Bitmap { public int Type, Width, Height, WidthBytes; public short Planes, BitsPixel; public nint Bits; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader
    {
        public int Size; public int Width; public int Height; public short Planes; public short BitCount;
        public int Compression; public int SizeImage; public int XPelsPerMeter; public int YPelsPerMeter;
        public int ClrUsed; public int ClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public BitmapInfoHeader Header; public int Colors; }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(nint hIcon, ref IconInfo piconinfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint hdc, int x, int y, nint hIcon, int cx, int cy, int istep, nint hbrFlickerFreeDraw, int diFlags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BitmapInfo bmi, int usage, out nint bits, nint hSection, int offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern int GetObject(nint h, int size, ref Bitmap bmp);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbm, int start, int lines, byte[] bits, ref BitmapInfo bmi, int usage);

    public static CursorSnapshot? Read()
    {
        lock (Gate)
        {
            var ci = new CursorInfo { CbSize = Marshal.SizeOf<CursorInfo>() };
            if (!GetCursorInfo(ref ci))
            {
                return null;
            }

            var visible = ci.HCursor != nint.Zero;
            if (!visible)
            {
                return new CursorSnapshot(false, ci.PtScreenPos.X, ci.PtScreenPos.Y, 0, 0, 0, 0, Array.Empty<byte>());
            }

            if (_cache is not null && ci.HCursor == _cachedHandle)
            {
                return _cache with { Visible = true, ScreenX = ci.PtScreenPos.X, ScreenY = ci.PtScreenPos.Y };
            }

            var snapshot = Extract(ci.HCursor, ci.PtScreenPos);
            if (snapshot is null)
            {
                return null;
            }

            _cache = snapshot;
            _cachedHandle = ci.HCursor;
            _cachedWidth = snapshot.Width;
            _cachedHeight = snapshot.Height;
            return snapshot;
        }
    }

    private static CursorSnapshot? Extract(nint hCursor, Point pos)
    {
        var ii = new IconInfo();
        if (!GetIconInfo(hCursor, ref ii))
        {
            return null;
        }

        try
        {
            var bmp = new Bitmap();
            var hasColor = ii.HbmColor != nint.Zero;
            GetObject(hasColor ? ii.HbmColor : ii.HbmMask, Marshal.SizeOf<Bitmap>(), ref bmp);
            var width = bmp.Width;
            var height = hasColor ? bmp.Height : bmp.Height / 2;
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            var bmi = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = width,
                    Height = -height, // top-down
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0,
                },
            };
            var hdc = CreateCompatibleDC(nint.Zero);
            try
            {
                var hDib = CreateDIBSection(hdc, ref bmi, DibRgbColors, out var bits, nint.Zero, 0);
                if (hDib == nint.Zero || bits == nint.Zero)
                {
                    return null;
                }

                try
                {
                    var old = SelectObject(hdc, hDib);
                    DrawIconEx(hdc, 0, 0, hCursor, width, height, 0, nint.Zero, DiNormal);
                    SelectObject(hdc, old);

                    // 用 AND mask 计算 alpha（mask=1 表示透明）
                    var maskBmi = new BitmapInfo
                    {
                        Header = new BitmapInfoHeader
                        {
                            Size = Marshal.SizeOf<BitmapInfoHeader>(),
                            Width = width,
                            Height = height,
                            Planes = 1,
                            BitCount = 1,
                            Compression = 0,
                        },
                    };
                    var stride = (width + 7) / 8;
                    stride = (stride + 3) & ~3;
                    var mask = new byte[stride * height];
                    var maskDc = CreateCompatibleDC(nint.Zero);
                    var maskOk = false;
                    try
                    {
                        maskOk = GetDIBits(maskDc, ii.HbmMask, 0, height, mask, ref maskBmi, DibRgbColors) != 0;
                    }
                    finally
                    {
                        DeleteDC(maskDc);
                    }

                    var pixels = new byte[width * height * 4];
                    Marshal.Copy(bits, pixels, 0, pixels.Length);
                    if (maskOk)
                    {
                        for (var y = 0; y < height; y++)
                        {
                            for (var x = 0; x < width; x++)
                            {
                                var bit = (mask[y * stride + x / 8] & (0x80 >> (x % 8))) != 0;
                                var di = (y * width + x) * 4;
                                pixels[di + 3] = bit ? (byte)0 : (byte)255;
                            }
                        }
                    }

                    return new CursorSnapshot(true, pos.X, pos.Y, ii.XHotspot, ii.YHotspot, width, height, pixels);
                }
                finally
                {
                    DeleteObject(hDib);
                }
            }
            finally
            {
                DeleteDC(hdc);
            }
        }
        finally
        {
            if (ii.HbmColor != nint.Zero) DeleteObject(ii.HbmColor);
            if (ii.HbmMask != nint.Zero) DeleteObject(ii.HbmMask);
        }
    }
}

