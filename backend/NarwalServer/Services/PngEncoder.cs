using System.IO.Compression;

namespace NarwalServer.Services;

/// <summary>Minimal PNG encoder: RGBA8 scanlines (filter 0) -> valid PNG bytes. Row 0 = top of image.</summary>
public static class PngEncoder
{
    static readonly uint[] CrcTable = BuildCrcTable();

    static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[(int)n] = c;
        }
        return t;
    }

    static uint Crc32(byte[] typeAndData)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in typeAndData) c = CrcTable[(int)((c ^ b) & 0xFF)] ^ (c >> 8);
        return c ^ 0xFFFFFFFF;
    }

    /// <summary>rgba must be w*h*4 bytes (RGBA8), row-major, top row first.</summary>
    public static byte[] EncodeRgba(int w, int h, byte[] rgba)
    {
        using var ms = new MemoryStream();
        ms.Write(stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        Be(ihdr, 0, (uint)w); Be(ihdr, 4, (uint)h);
        ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA (truecolor + alpha)
        WriteChunk(ms, "IHDR"u8.ToArray(), ihdr);

        var raw = new byte[h * (w * 4 + 1)];
        for (int y = 0; y < h; y++)
        {
            int ro = y * (w * 4 + 1); // raw[y*(w*4+1)] stays 0 = filter None
            Buffer.BlockCopy(rgba, y * w * 4, raw, ro + 1, w * 4);
        }
        byte[] idat;
        using (var zs = new MemoryStream())
        {
            using (var z = new ZLibStream(zs, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            idat = zs.ToArray();
        }
        WriteChunk(ms, "IDAT"u8.ToArray(), idat);
        WriteChunk(ms, "IEND"u8.ToArray(), []);
        return ms.ToArray();
    }

    static void Be(byte[] b, int pos, uint v)
    {
        b[pos] = (byte)(v >> 24); b[pos + 1] = (byte)(v >> 16);
        b[pos + 2] = (byte)(v >> 8); b[pos + 3] = (byte)v;
    }

    static void WriteChunk(Stream s, byte[] type, byte[] data)
    {
        var len = new byte[4]; Be(len, 0, (uint)data.Length);
        s.Write(len);
        var body = new byte[type.Length + data.Length];
        Buffer.BlockCopy(type, 0, body, 0, type.Length);
        Buffer.BlockCopy(data, 0, body, type.Length, data.Length);
        s.Write(body);
        var crc = new byte[4]; Be(crc, 0, Crc32(body));
        s.Write(crc);
    }
}
