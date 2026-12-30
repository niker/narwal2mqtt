using System.Text.Json;
using System.Text.Json.Serialization;
using static NarwalServer.Services.ProtoWire;

namespace NarwalServer.Services;

/// <summary>Offline validation: decode captured raw MQTT payloads from research/samples/*.bin.</summary>
public static class Samples
{
    public static void Run(string dir)
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        opts.Converters.Add(new JsonStringEnumConverter());

        foreach (var file in Directory.GetFiles(dir, "*.bin").OrderBy(x => x))
        {
            var raw = File.ReadAllBytes(file);
            var body = StripFrame(raw);
            Console.WriteLine($"\n### {Path.GetFileName(file)} frame={raw.Length}B body={body.Length}B");

            foreach (var (f, wt, d) in Fields(body))
            {
                string hint = wt == 0 ? AsVarint(d.Span).ToString()
                    : wt == 5 && d.Length == 4 ? $"{AsFloat(d.Span):F3}f"
                    : wt == 2 && d.Length < 24 ? $"[{string.Join(",", d.Span.ToArray().Take(24))}]" : $"len={d.Length}";
                Console.WriteLine($"  f{f} wt{wt} {hint}");
            }

            try
            {
                if (file.Contains("robot_base_status"))
                {
                    var s = new DeviceStateDto();
                    StatusDecoder.ApplyBaseStatus(s, body);
                    Console.WriteLine("  => " + JsonSerializer.Serialize(s, opts));
                }
                else if (file.Contains("working_status"))
                    Console.WriteLine("  => " + JsonSerializer.Serialize(StatusDecoder.DecodeWorking(body), opts));
                else if (file.Contains("get_map_response"))
                {
                    var m = MapParser.ParseGetMapResponse(body);
                    m.RawB64 = $"({m.RawB64.Length} chars)";
                    Console.WriteLine("  => " + JsonSerializer.Serialize(m, opts));
                }
            }
            catch (Exception e) { Console.WriteLine("  !! decode error: " + e.Message); }
        }
    }

    /// <summary>Renders the first captured get_map_response to a PNG file (offline grid validation).</summary>
    public static void RenderSample(string dir, string outPath)
    {
        var file = Directory.GetFiles(dir, "*get_map_response*.bin").OrderBy(x => x).First();
        var body = StripFrame(File.ReadAllBytes(file));
        var m = MapParser.ParseGetMapResponse(body);
        Console.WriteLine($"{Path.GetFileName(file)}: {m.Width}x{m.Height} res={m.ResolutionMm}mm " +
            $"grid={(m.GridZlib?.Length ?? -1)}B fmt={m.GridFormat} rooms={m.Rooms.Count} mapId={m.MapId}");
        if (m.GridZlib is null || m.Width <= 0 || m.Height <= 0) { Console.WriteLine("no f17 grid"); return; }
        var cells = MapGridDecoder.Decode(m.GridZlib, m.Width, m.Height);
        Console.WriteLine($"cells={(cells?.Length.ToString() ?? "FAILED")} expected={m.Width * m.Height}");
        if (cells is null) return;
        var rgb = MapGridDecoder.Colorize(cells, m.Width, m.Height);
        if (m.Station is not null && MapGridDecoder.TryPoseToPixel(m.Station.X, m.Station.Y, m, out int sc, out int sr))
        {
            MapGridDecoder.DrawRect(rgb, m.Width, m.Height, sc, sr, 4, (70, 130, 180));
            MapGridDecoder.DrawRect(rgb, m.Width, m.Height, sc, sr, 2, (255, 255, 255));
        }
        if (m.RobotPose is not null && MapGridDecoder.TryPoseToPixel(m.RobotPose.X, m.RobotPose.Y, m, out int rc, out int rr))
        {
            MapGridDecoder.DrawDisc(rgb, m.Width, m.Height, rc, rr, 4, (255, 255, 255));
            MapGridDecoder.DrawDisc(rgb, m.Width, m.Height, rc, rr, 3, (35, 35, 35));
        }
        var png = PngEncoder.EncodeRgba(m.Width, m.Height, rgb);
        File.WriteAllBytes(outPath, png);
        Console.WriteLine($"wrote {outPath} ({png.Length}B)");
    }
}
