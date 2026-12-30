namespace NarwalServer.Services;

/// <summary>Minimal protobuf wire-format reader/writer (no schema needed).</summary>
public static class ProtoWire
{
    public static byte[] Varint(ulong v)
    {
        var outBytes = new List<byte>();
        do { byte b = (byte)(v & 0x7F); v >>= 7; if (v != 0) b |= 0x80; outBytes.Add(b); } while (v != 0);
        return outBytes.ToArray();
    }

    public static byte[] Tag(int field, int wireType) => Varint(((ulong)field << 3) | (ulong)wireType);

    public static byte[] String(int field, string s) => FieldBytes(field, System.Text.Encoding.UTF8.GetBytes(s));

    public static byte[] FieldBytes(int field, byte[] payload)
        => Tag(field, 2).Concat(Varint((ulong)payload.Length)).Concat(payload).ToArray();

    public static byte[] VarintField(int field, ulong v) => Tag(field, 0).Concat(Varint(v)).ToArray();

    public static byte[] FloatField(int field, float f)
        => Tag(field, 5).Concat(BitConverter.GetBytes(f)).ToArray(); // little-endian fixed32

    /// <summary>Concatenate byte arrays.</summary>
    public static byte[] Cat(params byte[][] parts)
    {
        var r = new byte[parts.Sum(p => p.Length)];
        int o = 0;
        foreach (var p in parts) { p.CopyTo(r, o); o += p.Length; }
        return r;
    }

    public static byte[] Frame(byte[] inner)
        => new byte[] { 0x01 }.Concat(Varint((ulong)inner.Length)).Concat(inner).ToArray();

    /// <summary>Strip the 0x01+varint(len)+auth-header envelope; returns body after it.</summary>
    public static byte[] StripFrame(byte[] raw)
    {
        if (raw.Length < 2 || raw[0] != 0x01) return raw;
        var (len, np) = ReadVarint(raw, 1);
        int start = Math.Min(np + (int)len, raw.Length);
        return raw[start..];
    }

    public static (ulong value, int newPos) ReadVarint(byte[] b, int pos)
    {
        ulong v = 0; int shift = 0;
        while (pos < b.Length)
        {
            byte cur = b[pos++];
            v |= (ulong)(cur & 0x7F) << shift;
            if ((cur & 0x80) == 0) break;
            shift += 7;
            if (shift > 63) break;
        }
        return (v, pos);
    }

    public static float ReadFloat32(byte[] b, int pos) => BitConverter.ToSingle(b, pos);
    public static double ReadDouble(byte[] b, int pos) => BitConverter.ToDouble(b, pos);

    /// <summary>Iterate top-level fields of a protobuf message. Yields (field, wireType, data).</summary>
    public static IEnumerable<(int field, int wt, ReadOnlyMemory<byte> data)> Fields(ReadOnlyMemory<byte> msg)
    {
        var b = msg;
        int pos = 0;
        while (pos < b.Length)
        {
            var (t, tp) = ReadVarint(b.Span.ToArray(), pos); pos = tp;
            int field = (int)(t >> 3), wt = (int)(t & 7);
            switch (wt)
            {
                case 0:
                {
                    int start = pos; (_, pos) = ReadVarint(b.Span.ToArray(), pos);
                    yield return (field, wt, b.Slice(start, pos - start));
                    break;
                }
                case 1: yield return (field, wt, b.Slice(pos, 8)); pos += 8; break;
                case 2:
                {
                    var (len, lp) = ReadVarint(b.Span.ToArray(), pos); pos = lp;
                    int n = (int)Math.Min((long)len, b.Length - pos);
                    yield return (field, wt, b.Slice(pos, n)); pos += n;
                    break;
                }
                case 5: yield return (field, wt, b.Slice(pos, 4)); pos += 4; break;
                default: yield break; // varint-group etc. unsupported → stop
            }
        }
    }

    public static ulong AsVarint(ReadOnlySpan<byte> data) => ReadVarint(data.ToArray(), 0).Item1;
    public static float AsFloat(ReadOnlySpan<byte> data) => data.Length >= 4 ? ReadFloat32(data.ToArray(), 0) : 0f;
    public static string AsString(ReadOnlySpan<byte> data) => System.Text.Encoding.UTF8.GetString(data);
}
