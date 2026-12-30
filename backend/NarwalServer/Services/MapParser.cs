using static NarwalServer.Services.ProtoWire;

namespace NarwalServer.Services;

/// <summary>Parses map/get_map GetMap_Response body into MapDto.</summary>
public static class MapParser
{
    public static MapDto ParseGetMapResponse(ReadOnlyMemory<byte> body)
    {
        var m = new MapDto { RawB64 = Convert.ToBase64String(body.ToArray()) };
        foreach (var (f, _, d) in Fields(body))
        {
            switch (f)
            {
                case 2: ParseStaticPayload(m, d); break;   // StaticMapPayload
                case 5: m.MapId = (uint)AsVarint(d.Span); break; // top-level mapId
            }
        }
        m.FetchedUtc = DateTimeOffset.UtcNow;
        return m;
    }

    static void ParseStaticPayload(MapDto m, ReadOnlyMemory<byte> d)
    {
        foreach (var (f, _, e) in Fields(d))
        {
            switch (f)
            {
                case 1: m.MapId = (uint)AsVarint(e.Span); break;
                case 3: m.ResolutionMm = (int)AsVarint(e.Span); break;
                case 4: m.Width = (int)AsVarint(e.Span); break;
                case 5: m.Height = (int)AsVarint(e.Span); break;
                case 6:
                    int b = 0, t = 0, l = 0, r = 0;
                    foreach (var (bf, _, bd) in Fields(e))
                        switch (bf)
                        {
                            case 1: b = (int)AsVarint(bd.Span); break;
                            case 2: t = (int)AsVarint(bd.Span); break;
                            case 3: l = (int)AsVarint(bd.Span); break;
                            case 4: r = (int)AsVarint(bd.Span); break;
                        }
                    m.Border = new BorderDto(b, t, l, r);
                    break;
                case 7: m.Origin = StatusDecoder.DecodePose(e); break;
                case 8: m.Station = StatusDecoder.DecodePose(e); break;
                case 12:
                    int id = 0, typeId = 0, subType = 0; uint color = 0; string name = "";
                    foreach (var (rf, _, rd) in Fields(e))
                        switch (rf)
                        {
                            case 1: id = (int)AsVarint(rd.Span); break;
                            case 2: subType = (int)AsVarint(rd.Span); break;
                            case 3: name = AsString(rd.Span); break;
                            case 8: typeId = (int)AsVarint(rd.Span); break;
                            case 9: color = (uint)AsVarint(rd.Span); break;
                        }
                    if (typeId == 0) typeId = subType; // some firmwares carry the room subtype in field 2
                    if (string.IsNullOrEmpty(name)) name = DefaultRoomName(typeId, id);
                    // vendor field-9 color is usually 0; the map grid is painted from our palette,
                    // so report the palette color to keep pills/selects identical to the rendered map.
                    _ = color;
                    m.Rooms.Add(new RoomDto(id, name, MapGridDecoder.RoomColorRgb(id), typeId));
                    break;
                case 13: m.Trajectory = StatusDecoder.DecodeTrajectory(e); break; // cleaned-path ring
                case 17: m.GridZlib = e.ToArray(); break;   // zlib-compressed grid blob
                case 18: m.GridFormat = (int)AsVarint(e.Span); break;
                case 24: m.RobotPose = StatusDecoder.DecodePose(e); break;
                case 25: m.RotateAngle = (int)AsVarint(e.Span); break;
                case 30: m.IsMainMap = AsVarint(e.Span) != 0; break;
            }
        }
    }

    static readonly string[] RoomSubTypeNames =
    [
        // Matches the app's roomTypei18nKey declaration order (map_engine_i18n_configer.dart):
        // 0 default, master_bedroom, second_bedroom, living, kitchen, bathroom, toilet,
        // balcony(7), dining(8), cloakroom(9), corridor/Hallway(10), study(11), children/Kid's(12),
        // recreation(13), utility(14), other(15). User-confirmed: t10=Hallway, t12=Kid's Room.
        "Room", "Master Bedroom", "Second Bedroom", "Living Room", "Kitchen", "Bathroom", "Toilet",
        "Balcony", "Dining Room", "Cloakroom", "Hallway", "Study", "Kid's Room",
        "Recreation Room", "Utility Room", "Other",
    ];

    static string DefaultRoomName(int typeId, int roomId) =>
        typeId > 0 && typeId < RoomSubTypeNames.Length ? RoomSubTypeNames[typeId] : $"Room {roomId}";
}
