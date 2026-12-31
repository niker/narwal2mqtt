using static NarwalServer.Services.ProtoWire;

namespace NarwalServer.Services;

/// <summary>Decodes MQTT protobuf payloads (after StripFrame) into DTOs.</summary>
public static class StatusDecoder
{
    static ulong U(ReadOnlyMemory<byte> m) => AsVarint(m.Span);
    static float F(ReadOnlyMemory<byte> m) => AsFloat(m.Span);

    /// <summary>Decode RobotBaseStatus push/query-response body into a DeviceStateDto (merged over prev).</summary>
    public static void ApplyBaseStatus(DeviceStateDto s, ReadOnlyMemory<byte> body)
    {
        s.Paused = false; // recomputed per push: absent task status => not paused
        foreach (var (f, _, d) in Fields(body))
        {
            switch (f)
            {
                case 1: // ErrorCode[] {1 code,2 level,3 detail}
                    var err = new ErrorDto(0, 0, null);
                    foreach (var (ef, _, ed) in Fields(d))
                        switch (ef)
                        {
                            case 1: err = err with { Code = (int)U(ed) }; break;
                            case 2: err = err with { Level = (int)U(ed) }; break;
                            case 3: err = err with { Detail = AsString(ed.Span) }; break;
                        }
                    if (err.Code != 0 || err.Detail is not null) s.Errors.Add(err); // code 0 = "no error" placeholder
                    break;
                case 2: s.Battery = F(d); break;
                case 3: ApplyTask(s, d); break;
                case 11: s.StationContact = (StationContact)(int)U(d); break;
                case 12: s.DetergentState = (int)U(d); break;
                case 20: s.DustBoxState = (int)U(d); break;
                case 21: s.DustBagState = (int)U(d); break;
                case 23: s.CleanWaterTank = (int)U(d); break;
                case 24: s.SewageTank = (int)U(d); break;
                case 26: s.FanLevel = (FanLevel)(int)U(d); break;
                case 28: s.RobotWaterTank = (int)U(d); break;
                case 29: s.MopHumidity = (MopHumidity)(int)U(d); break;
                case 30: s.MapId = (uint)U(d); break;
                case 39: s.StationBagStatus = (int)U(d); break;
                case 41: s.HeavyDetergentRemainPercent = (int)U(d); break;
                case 44: s.HasStation = U(d) != 0; break;
                case 47: s.Charging = (ChargingStatus)(int)U(d); break;
            }
        }
        s.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    static void ApplyTask(DeviceStateDto s, ReadOnlyMemory<byte> d)
    {
        foreach (var (f, wt, ed) in Fields(d))
        {
            if (f == 1) s.Task = (TaskType)(int)U(ed);
            else if (f == 2) s.Paused = wt == 0 && U(ed) != 0;
        }
    }

    public static WorkingDto DecodeWorking(ReadOnlyMemory<byte> body)
    {
        var w = new WorkingDto();
        foreach (var (f, _, d) in Fields(body))
            switch (f)
            {
                case 1: w.Progress = F(d); break;
                case 2: w.CoveredAreaM2 = F(d); break;
                case 3: w.TimeConsumingS = U(d); break;
                case 4: w.RemainedTimeS = U(d); break;
                case 5:
                    int rid = 0, sw = 0, mop = 0, sync = 0, sec = 0;
                    foreach (var (rf, _, rd) in Fields(d))
                        switch (rf)
                        {
                            case 1: rid = (int)U(rd); break;
                            case 2: sw = (int)U(rd); break;
                            case 3: mop = (int)U(rd); break;
                            case 4: sync = (int)U(rd); break;
                            case 5: sec = (int)U(rd); break;
                        }
                    w.RoomTimes.Add(new RoomCleanedTimesDto(rid, sw, mop, sync, sec));
                    break;
                case 6: w.CleaningZoneId = (long)U(d); break;
            }
        w.UpdatedUtc = DateTimeOffset.UtcNow;
        return w;
    }

    /// <summary>DisplayMap push: {1 pose,2 trajectory,3 trajectoryFirstIndex,4 currentCleanZoneId,5 station}.</summary>
    public static (PoseDto? Pose, long ZoneId, List<PathPt> Path, int FirstIndex, PoseDto? Station) DecodeDisplayMap(ReadOnlyMemory<byte> body)
    {
        PoseDto? pose = null; long zone = -1; List<PathPt> path = []; int first = 0; PoseDto? station = null;
        foreach (var (f, _, d) in Fields(body))
        {
            if (f == 1) pose = DecodePose(d);
            else if (f == 2) path = DecodeTrajectory(d);
            else if (f == 3) first = (int)U(d);
            else if (f == 4) zone = (long)U(d);
            else if (f == 5) station = DecodePose(d);
        }
        return (pose, zone, path, first, station);
    }

    /// <summary>Trajectory blob (display_map f2 / full-map f13): protobuf {1: packed f32-LE x[], 2: packed f32-LE y[]},
    /// same world cell units as poses/border. Vendor native_trajectory.py semantics.</summary>
    public static List<PathPt> DecodeTrajectory(ReadOnlyMemory<byte> b)
    {
        if (b.Length is 0 || b.Length > 12000 * 8 + 32) return [];
        ReadOnlyMemory<byte> xs = default, ys = default;
        int nX = 0, nY = 0;
        foreach (var (f, wt, d) in Fields(b))
        {
            if (wt != 2) return [];
            if (f == 1) { if (nX++ > 0) return []; xs = d; }
            else if (f == 2) { if (nY++ > 0) return []; ys = d; }
        }
        if (nX != 1 || nY != 1 || xs.Length == 0 || xs.Length != ys.Length || xs.Length % 4 != 0 || xs.Length > 12000 * 4) return [];
        var pts = new List<PathPt>(xs.Length / 4);
        for (int i = 0; i + 3 < xs.Length; i += 4)
        {
            float x = BitConverter.ToSingle(xs.Span.Slice(i, 4)), y = BitConverter.ToSingle(ys.Span.Slice(i, 4));
            if (!float.IsFinite(x) || !float.IsFinite(y) || Math.Abs(x) > 100000f || Math.Abs(y) > 100000f) return [];
            pts.Add(new PathPt(x, y));
        }
        return pts;
    }

    public static PoseDto? DecodePose(ReadOnlyMemory<byte> d)
    {
        float x = 0, y = 0, theta = 0; bool hasPt = false;
        foreach (var (f, wt, ed) in Fields(d))
        {
            if (f == 1)
            {
                foreach (var (pf, _, pd) in Fields(ed))
                {
                    if (pf == 1) { x = F(pd); hasPt = true; }
                    else if (pf == 2) y = F(pd);
                }
            }
            else if (f == 2 && wt == 5) theta = F(ed);
        }
        return hasPt ? new PoseDto(x, y, theta) : null;
    }

    /// <summary>Generic *_Response: f1 ServiceResult enum (absent|1|21 = SUCCESS), f2 unifiedErrorCode.</summary>
    public static CommandResult DecodeServiceResult(ReadOnlyMemory<byte> body)
    {
        long result = 0; long errCode = 0; bool has = false;
        foreach (var (f, _, d) in Fields(body))
        {
            if (f == 1) { result = (long)U(d); has = true; }
            else if (f == 2) errCode = (long)U(d);
        }
        if (!has || result is 1 or 21) return new CommandResult(true);
        string msg = result switch
        {
            3 => "already executing",
            4 => "battery too low",
            6 => "robot is in station",
            9 => "dust box not installed",
            10 => "mop not installed",
            17 => "station not connected",
            20 => "recall forbidden (no map)",
            23 => "not on main map",
            _ => $"service result {result}",
        };
        if (errCode != 0) msg += $" (code {errCode})";
        return new CommandResult(false, msg);
    }
}
