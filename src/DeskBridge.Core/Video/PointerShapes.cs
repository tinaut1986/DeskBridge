using System.Buffers.Binary;

namespace DeskBridge.Core.Video;

/// <summary>
/// A mouse pointer picture: straight-alpha BGRA, <see cref="Width"/> x <see cref="Height"/>, with its hot spot
/// (the pixel that points: the arrow's tip).
/// </summary>
/// <param name="Invert">
/// One byte per pixel, non-zero where the pointer inverts the screen under it (the text cursor, the "inverted"
/// pointer scheme), or null for none. Those pixels are black in <see cref="Bgra"/>, which is how a receiver that
/// cannot invert draws them.
/// </param>
public sealed record PointerImage(int Width, int Height, byte[] Bgra, int HotX = 0, int HotY = 0, byte[]? Invert = null)
{
    /// <summary>True when some pixel inverts the screen under it.</summary>
    public bool Inverts => Invert is { } mask && mask.Length == Width * Height && mask.AsSpan().ContainsAnyExcept((byte)0);

    /// <summary>
    /// Size, pixels and then the hot spot (older versions send no hot spot), then, only when some pixel inverts the
    /// screen, that mask: one bit per pixel, row after row, high bit first.
    /// </summary>
    public byte[] ToBody()
    {
        int maskBytes = Inverts ? (Width * Height + 7) / 8 : 0;
        var body = new byte[8 + Bgra.Length + 8 + maskBytes];
        BinaryPrimitives.WriteInt32LittleEndian(body, Width);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), Height);
        Bgra.CopyTo(body, 8);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8 + Bgra.Length), HotX);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(12 + Bgra.Length), HotY);
        if (maskBytes > 0)
        {
            int at = 16 + Bgra.Length;
            for (int i = 0; i < Invert!.Length; i++)
                if (Invert[i] != 0)
                    body[at + i / 8] |= (byte)(0x80 >> (i % 8));
        }
        return body;
    }

    public static PointerImage? FromBody(byte[] body)
    {
        if (body.Length < 8)
            return null;
        int w = BinaryPrimitives.ReadInt32LittleEndian(body), h = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        if (w <= 0 || h <= 0 || w > 512 || h > 512)
            return null;
        int pixels = w * h * 4, maskBytes = (w * h + 7) / 8;
        if (body.Length != 8 + pixels && body.Length != 16 + pixels && body.Length != 16 + pixels + maskBytes)
            return null;
        if (body.Length == 8 + pixels)
            return new PointerImage(w, h, body[8..]);
        int hx = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8 + pixels)), hy = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(12 + pixels));
        byte[]? invert = null;
        if (body.Length == 16 + pixels + maskBytes)
        {
            invert = new byte[w * h];
            for (int i = 0; i < invert.Length; i++)
                invert[i] = (body[16 + pixels + i / 8] & (0x80 >> (i % 8))) != 0 ? (byte)1 : (byte)0;
        }
        return new PointerImage(w, h, body[8..(8 + pixels)], Math.Clamp(hx, 0, w - 1), Math.Clamp(hy, 0, h - 1), invert);
    }
}

/// <summary>
/// Turns the pointer shapes Windows reports for a captured screen into plain BGRA pictures that can be drawn
/// over the video. Pixels that invert the screen under them (the text cursor, the "inverted" pointer scheme)
/// cannot be a picture: they are black in it and marked in <see cref="PointerImage.Invert"/>, so the receiver
/// inverts the video there (white over a dark window, black over a light one).
/// </summary>
public static class PointerShapes
{
    public const int Monochrome = 1, Color = 2, MaskedColor = 4;

    /// <param name="type">DXGI_OUTDUPL_POINTER_SHAPE_TYPE.</param>
    /// <param name="height">As reported: for monochrome shapes, twice the picture's height (AND mask, then XOR mask).</param>
    public static PointerImage? Convert(int type, int width, int height, int pitch, ReadOnlySpan<byte> data)
    {
        if (width <= 0 || height <= 0 || width > 512 || height > 1024)
            return null;
        switch (type)
        {
            case Color:
            {
                var bgra = new byte[width * height * 4];
                for (int y = 0; y < height; y++)
                    data.Slice(y * pitch, width * 4).CopyTo(bgra.AsSpan(y * width * 4));
                return new PointerImage(width, height, bgra);
            }

            case MaskedColor:
            {
                // Alpha 0: replace the screen with the colour. 0xFF: XOR it: not at all if black, inverted if white,
                // shown as the colour otherwise (a blend cannot XOR).
                var bgra = new byte[width * height * 4];
                var invert = new byte[width * height];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int s = y * pitch + x * 4, d = (y * width + x) * 4;
                        bool xor = data[s + 3] == 0xFF;
                        bool black = data[s] == 0 && data[s + 1] == 0 && data[s + 2] == 0;
                        bool white = data[s] >= 0xF0 && data[s + 1] >= 0xF0 && data[s + 2] >= 0xF0;
                        if (xor && white)
                        {
                            bgra[d + 3] = 0xFF; // black, for a receiver that cannot invert
                            invert[d / 4] = 1;
                            continue;
                        }
                        bgra[d] = data[s];
                        bgra[d + 1] = data[s + 1];
                        bgra[d + 2] = data[s + 2];
                        bgra[d + 3] = xor && black ? (byte)0 : (byte)0xFF;
                    }
                }
                return new PointerImage(width, height, bgra, Invert: AnyInverted(invert));
            }

            case Monochrome:
            {
                int h = height / 2;
                var bgra = new byte[width * h * 4];
                var invert = new byte[width * h];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int bit = 0x80 >> (x % 8);
                        bool and = (data[y * pitch + x / 8] & bit) != 0;
                        bool xor = (data[(y + h) * pitch + x / 8] & bit) != 0;
                        int d = (y * width + x) * 4;
                        // AND 0: black (XOR 0) or white (XOR 1). AND 1: screen kept (XOR 0) or inverted (XOR 1,
                        // black in the picture).
                        byte value = !and && xor ? (byte)0xFF : (byte)0;
                        bgra[d] = bgra[d + 1] = bgra[d + 2] = value;
                        bgra[d + 3] = and && !xor ? (byte)0 : (byte)0xFF;
                        if (and && xor)
                            invert[d / 4] = 1;
                    }
                }
                return new PointerImage(width, h, bgra, Invert: AnyInverted(invert));
            }

            default:
                return null;
        }
    }

    private static byte[]? AnyInverted(byte[] invert) => invert.AsSpan().ContainsAnyExcept((byte)0) ? invert : null;
}
