using Vortice.DXGI;
using Vortice.Mathematics;

namespace Screenception.Core;

/// <summary>把 DDA 的指针形状（COLOR / MASKED_COLOR / MONOCHROME）转成 BGRA32 位图。</summary>
public static class PointerShapeConverter
{
    public static byte[]? ToBgra32(byte[] data, OutduplPointerShapeInfo info, out int width, out int height, out int hotX, out int hotY)
    {
        width = (int)info.Width;
        height = (int)info.Height;
        hotX = info.HotSpot.X;
        hotY = info.HotSpot.Y;
        if (width <= 0 || height <= 0 || info.Pitch == 0)
        {
            return null;
        }

        var pitch = (int)info.Pitch;
        var output = new byte[width * height * 4];

        var shapeType = (PointerShapeType)info.Type;
        switch (shapeType)
        {
            case PointerShapeType.Color:
            case PointerShapeType.MaskedColor:
                for (var y = 0; y < height; y++)
                {
                    var srcRow = y * pitch;
                    if (srcRow + width * 4 > data.Length)
                    {
                        return null;
                    }

                    for (var x = 0; x < width; x++)
                    {
                        var si = srcRow + x * 4;
                        var di = (y * width + x) * 4;
                        var b = data[si];
                        var g = data[si + 1];
                        var r = data[si + 2];
                        var a = data[si + 3];
                        if (shapeType == PointerShapeType.MaskedColor && a == 0)
                        {
                            // MASKED_COLOR 的 XOR 像素：近似为不透明反色，否则箭头主体会全透明
                            output[di] = (byte)(255 - b);
                            output[di + 1] = (byte)(255 - g);
                            output[di + 2] = (byte)(255 - r);
                            output[di + 3] = 255;
                            continue;
                        }

                        output[di] = b;
                        output[di + 1] = g;
                        output[di + 2] = r;
                        output[di + 3] = a;
                    }
                }

                return output;

            case PointerShapeType.Monochrome:
            {
                // 1bpp：前半 AND mask，后半 XOR mask
                var maskBytes = pitch * height;
                if (data.Length < maskBytes * 2)
                {
                    return null;
                }

                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var byteIndex = x / 8;
                        var bit = 0x80 >> (x % 8);
                        var andSet = (data[y * pitch + byteIndex] & bit) != 0;
                        var xorSet = (data[maskBytes + y * pitch + byteIndex] & bit) != 0;
                        var di = (y * width + x) * 4;
                        byte r, g, b, a;
                        if (andSet && !xorSet)
                        {
                            r = g = b = a = 0; // 透明
                        }
                        else if (andSet && xorSet)
                        {
                            r = g = b = 0;
                            a = 255; // 反色，近似黑
                        }
                        else if (!andSet && xorSet)
                        {
                            r = g = b = 255;
                            a = 255; // 白
                        }
                        else
                        {
                            r = g = b = 0;
                            a = 255; // 黑
                        }

                        output[di] = b;
                        output[di + 1] = g;
                        output[di + 2] = r;
                        output[di + 3] = a;
                    }
                }

                return output;
            }

            default:
                return null;
        }
    }
}



