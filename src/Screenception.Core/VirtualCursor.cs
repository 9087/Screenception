namespace Screenception.Core;

/// <summary>生成虚拟光标位图：白色箭头 + 黑色描边 + 青色外圈（保证深浅背景都可见）。</summary>
public static class VirtualCursor
{
    public const int Width = 32;
    public const int Height = 32;

    private static readonly (int X, int Y)[] Outline =
    {
        (0,0),(0,26),(6,20),(10,30),(14,28),(10,18),(18,18),
    };

    public static byte[] CreateBgra()
    {
        // 1x 画布上填充箭头（多边形扫描线），然后做描边/外圈
        var solid = new bool[Width, Height];
        var n = Outline.Length;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var inside = false;
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    var (xi, yi) = Outline[i];
                    var (xj, yj) = Outline[j];
                    if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (double)(yj - yi) + xi)
                    {
                        inside = !inside;
                    }
                }

                solid[x, y] = inside;
            }
        }

        var border = new bool[Width, Height];
        var halo = new bool[Width, Height];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (!solid[x, y]) continue;
                border[x, y] = true;
            }
        }

        // 外圈：solid 外扩 2px
        for (var y = 1; y < Height - 1; y++)
        {
            for (var x = 1; x < Width - 1; x++)
            {
                if (solid[x, y]) continue;
                var near = false;
                for (var dy = -2; dy <= 2 && !near; dy++)
                for (var dx = -2; dx <= 2 && !near; dx++)
                {
                    var nx = x + dx; var ny = y + dy;
                    if (nx >= 0 && ny >= 0 && nx < Width && ny < Height && solid[nx, ny]) near = true;
                }
                halo[x, y] = near;
            }
        }

        var pixels = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var i = (y * Width + x) * 4;
                // 默认透明
                pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 0; pixels[i + 3] = 0;
                if (halo[x, y])
                {
                    pixels[i] = 220; pixels[i + 1] = 160; pixels[i + 2] = 20; pixels[i + 3] = 200; // BGR: 青色
                }
                if (border[x, y])
                {
                    // 描边：solid 边缘 1px 用黑
                    var edge = x == 0 || y == 0 || x == Width - 1 || y == Height - 1 ||
                               !solid[x - 1, y] || !solid[x + 1, y] || !solid[x, y - 1] || !solid[x, y + 1];
                    pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 0; pixels[i + 3] = 255;
                    if (!edge)
                    {
                        pixels[i] = 255; pixels[i + 1] = 255; pixels[i + 2] = 255; pixels[i + 3] = 255; // 白
                    }
                }
            }
        }

        return pixels;
    }
}
