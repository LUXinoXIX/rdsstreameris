using System.Buffers.Binary;
using System.IO.Compression;

namespace Rsx.Portal.Rdp;

/// <summary>Jednoduchý a rýchly PNG enkóder (RGB alebo RGBA, filter Sub) bez externých knižníc.</summary>
public static class PngEncoder
{
    private static readonly uint[] CrcTable = BuildCrc();
    private static readonly ZLibCompressionOptions ZlibOptions = new() { CompressionLevel = 3 };

    /// <summary>Zakóduje oblasť z BGRX/BGRA buffera.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> bgra, int width, int height, int stride, bool alpha)
    {
        int bpp = alpha ? 4 : 3;
        int rowLen = width * bpp + 1;
        var raw = new byte[rowLen * height];
        for (int y = 0; y < height; y++)
        {
            var src = bgra.Slice(y * stride, width * 4);
            int o = y * rowLen;
            raw[o++] = 1; // filter Sub
            int prevR = 0, prevG = 0, prevB = 0, prevA = 0;
            for (int x = 0; x < width; x++)
            {
                int b = src[x * 4], g = src[x * 4 + 1], r = src[x * 4 + 2];
                raw[o++] = (byte)(r - prevR);
                raw[o++] = (byte)(g - prevG);
                raw[o++] = (byte)(b - prevB);
                prevR = r; prevG = g; prevB = b;
                if (alpha)
                {
                    int a = src[x * 4 + 3];
                    raw[o++] = (byte)(a - prevA);
                    prevA = a;
                }
            }
        }

        using var ms = new MemoryStream(raw.Length / 4 + 256);
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;                    // bit depth
        ihdr[9] = (byte)(alpha ? 6 : 2); // color type
        ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(ms, "IHDR"u8, ihdr);

        using (var z = new MemoryStream())
        {
            // úroveň 3: o ~10 % menšie PNG než najrýchlejšia úroveň pri takmer rovnakom čase (text, okná)
            using (var zs = new ZLibStream(z, ZlibOptions, leaveOpen: true)) zs.Write(raw);
            WriteChunk(ms, "IDAT"u8, z.GetBuffer().AsSpan(0, (int)z.Length));
        }
        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        s.Write(type);
        s.Write(data);
        uint crc = 0xFFFFFFFF;
        crc = Update(crc, type);
        crc = Update(crc, data);
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(c, crc ^ 0xFFFFFFFF);
        s.Write(c);
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
