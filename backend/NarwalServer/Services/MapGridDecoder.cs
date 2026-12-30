using System.IO.Compression;
using static NarwalServer.Services.ProtoWire;

namespace NarwalServer.Services;

/// <summary>Decodes StaticMapPayload f17 grid blob (zlib -> pb{f1:bytes} -> varint per cell) and colorizes to RGBA.
/// Cell value: rid = v>>8 (0 none), v&16 = obstacle; specials 0 background, 32 unassigned floor, 40 wall.</summary>
public static class MapGridDecoder
{
    // Modern muted palette, semi-transparent so the dashboard/card background shows through.
    // Tuned to harmonize with the dark slate UI (accent #2fbf8f) and HA light+dark cards alike.
    // Ordered so the first 8 entries are maximally distinct (room rid maps to (rid-1) % Length);
    // also exposed via RoomColorRgb so room list / HA / web pills match the rendered map exactly.
    static readonly (int r, int g, int b, int a)[] Palette =
    [
        (96, 155, 250, 175), (245, 158, 11, 175), (52, 211, 153, 175), (244, 114, 182, 175),
        (251, 146, 60, 175), (45, 212, 191, 175), (167, 139, 250, 175), (248, 113, 113, 175),
        (163, 230, 53, 175), (99, 102, 241, 175), (232, 121, 249, 175), (250, 204, 21, 175),
    ];

    /// <summary>0xRRGGBB of the palette color used to render room <paramref name="rid"/> on the map.</summary>
    public static uint RoomColorRgb(int rid)
    {
        var c = Palette[((rid > 0 ? rid : 1) - 1) % Palette.Length];
        return ((uint)c.r << 16) | ((uint)c.g << 8) | (uint)c.b;
    }

    /// <summary>Returns W*H cells row-major with y=0 at the BOTTOM, or null on any failure.</summary>
    public static int[]? Decode(byte[] gridZlib, int w, int h)
    {
        try
        {
            byte[] inflated;
            using (var zs = new ZLibStream(new MemoryStream(gridZlib), CompressionMode.Decompress))
            using (var ms = new MemoryStream()) { zs.CopyTo(ms); inflated = ms.ToArray(); }

            // protobuf wrapper: { field 1: bytes packed }
            ReadOnlyMemory<byte> packed = default;
            foreach (var (f, _, d) in Fields(inflated))
                if (f == 1) { packed = d; break; }
            if (packed.Length == 0) return null;

            var cells = new int[w * h];
            int n = 0;
            var span = packed.Span;
            for (int i = 0; i < span.Length && n < cells.Length;)
            {
                ulong v = 0; int shift = 0;
                while (i < span.Length)
                {
                    byte cur = span[i++];
                    v |= (ulong)(cur & 0x7F) << shift;
                    if ((cur & 0x80) == 0) break;
                    shift += 7;
                    if (shift > 63) break;
                }
                cells[n++] = (int)v;
            }
            return n == cells.Length ? cells : null;
        }
        catch { return null; }
    }

    /// <summary>RGBA top-row-first (image row 0 = map y=H-1); background cells are fully transparent.</summary>
    public static byte[] Colorize(int[] cells, int w, int h, IReadOnlySet<int>? blockedRooms = null)
    {
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int imgRow = h - 1 - y;
            for (int x = 0; x < w; x++)
            {
                var c = CellColor(cells[y * w + x], blockedRooms);
                int o = (imgRow * w + x) * 4;
                rgba[o] = (byte)c.r; rgba[o + 1] = (byte)c.g; rgba[o + 2] = (byte)c.b; rgba[o + 3] = (byte)c.a;
            }
        }
        return rgba;
    }

    static (int r, int g, int b, int a) CellColor(int v, IReadOnlySet<int>? blocked)
    {
        if (v == 0) return (0, 0, 0, 0);            // outside the floor plan: transparent
        if (v == 32) return (148, 163, 184, 70);    // unassigned floor: faint slate tint
        if (v == 40) return (150, 162, 174, 255);   // walls: mid slate-gray, readable on light and dark
        int rid = v >> 8;
        var c = rid > 0 ? Palette[(rid - 1) % Palette.Length] : (r: 148, g: 163, b: 184, a: 90);
        if (rid > 0 && blocked?.Contains(rid) == true) c = (255, 107, 107, 170);
        if ((v & 16) != 0)
            c = (Math.Max(0, c.r - 55), Math.Max(0, c.g - 55), Math.Max(0, c.b - 55), c.a);
        return c;
    }

    // ---- overlay drawing (image pixel coords: col=x, row=H-1-y for map cell x,y y-up) ----
    // Markers are opaque (alpha 255) and two-tone so they stay visible on any dashboard theme.

    /// <summary>Map pose (x,y in grid-cell units, y-up) -> image pixel (col,row); false if outside grid.
    /// Vendor renderer mapping: col = x - border.left, row_from_bottom = y - border.bottom.</summary>
    public static bool TryPoseToPixel(double ux, double uy, MapDto map, out int col, out int row)
    {
        double left = map.Border?.Left ?? 0, bottom = map.Border?.Bottom ?? 0;
        double cx = ux - left;
        double cy = uy - bottom; // row counted from the bottom
        col = (int)Math.Round(cx); row = map.Height - 1 - (int)Math.Round(cy);
        return col >= 0 && col < map.Width && cy >= 0 && cy < map.Height;
    }

    public static void DrawDisc(byte[] rgba, int w, int h, int col, int row, int radius, (int r, int g, int b) color)
    {
        for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (dx * dx + dy * dy > radius * radius) continue;
                SetPx(rgba, w, h, col + dx, row + dy, color);
            }
    }

    public static void DrawRect(byte[] rgba, int w, int h, int col, int row, int half, (int r, int g, int b) color, bool outlineOnly = false)
    {
        for (int dy = -half; dy <= half; dy++)
            for (int dx = -half; dx <= half; dx++)
            {
                if (outlineOnly && Math.Abs(dx) != half && Math.Abs(dy) != half) continue;
                SetPx(rgba, w, h, col + dx, row + dy, color);
            }
    }

    /// <summary>Bresenham line in image pixel coords (clipped by bounds check); width 1..n pixels.</summary>
    public static void DrawLine(byte[] rgba, int w, int h, int c0, int r0, int c1, int r1, (int r, int g, int b) color, int width = 1)
    {
        int rad = Math.Max(0, (width - 1) / 2);
        int dx = Math.Abs(c1 - c0), dy = -Math.Abs(r1 - r0);
        int sx = c0 < c1 ? 1 : -1, sy = r0 < r1 ? 1 : -1, err = dx + dy;
        for (int guard = 0; guard < 200000; guard++)
        {
            if (rad == 0) SetPx(rgba, w, h, c0, r0, color);
            else for (int oy = -rad; oy <= rad; oy++)
                    for (int ox = -rad; ox <= rad; ox++)
                        if (ox * ox + oy * oy <= rad * rad) SetPx(rgba, w, h, c0 + ox, r0 + oy, color);
            if (c0 == c1 && r0 == r1) break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; c0 += sx; }
            if (e2 <= dx) { err += dx; r0 += sy; }
        }
    }

    static void SetPx(byte[] rgba, int w, int h, int col, int row, (int r, int g, int b) color)
    {
        if (col < 0 || col >= w || row < 0 || row >= h) return;
        int o = (row * w + col) * 4;
        rgba[o] = (byte)color.r; rgba[o + 1] = (byte)color.g; rgba[o + 2] = (byte)color.b; rgba[o + 3] = 255;
    }
}
