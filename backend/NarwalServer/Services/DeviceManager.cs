using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using NarwalServer.Hubs;
using static NarwalServer.Services.ProtoWire;

namespace NarwalServer.Services;

/// <summary>Fleet owner: cloud login + device list, MQTT push handling, state cache, commands, SignalR fan-out.</summary>
public class DeviceManager : IHostedService
{
    readonly NarwalCloudClient cloud;
    readonly NarwalMqttBridge bridge;
    readonly IHubContext<NarwalHub> hub;
    readonly ILogger<DeviceManager> log;

    volatile List<DeviceDto> devices = [];
    readonly ConcurrentDictionary<string, DeviceStateDto> states = new();
    readonly ConcurrentDictionary<string, MapDto> maps = new();
    readonly ConcurrentDictionary<string, PoseDto> poses = new();
    readonly ConcurrentDictionary<string, PoseDto> liveStations = new();
    readonly ConcurrentDictionary<string, List<PathPt>> livePaths = new();
    readonly ConcurrentDictionary<string, DateTime> lastSend = new();
    CancellationTokenSource bgCts = new();

    public DeviceManager(NarwalCloudClient cloud, NarwalMqttBridge bridge,
        IHubContext<NarwalHub> hub, ILogger<DeviceManager> log)
    {
        this.cloud = cloud; this.bridge = bridge; this.hub = hub; this.log = log;
        bridge.DeviceBases = () => devices.Select(d => $"{d.ProductId}/{d.DeviceId}").ToList();
        bridge.OnPush += HandlePush;
    }

    public IReadOnlyList<DeviceDto> Devices => devices;

    /// <summary>Fires for every SignalR-bound event: (eventName, JsonElement payload). Used by the HA bridge.</summary>
    public event Action<string, object>? FleetEvent;
    public DeviceStateDto? State(string id) => states.TryGetValue(id, out var s) ? s : null;
    public MapDto? GetCachedMap(string id) => maps.GetValueOrDefault(id);
    public PoseDto? Pose(string id) => poses.GetValueOrDefault(id);
    /// <summary>Cleaned path: live stitched display_map trail if present, else the map's stored trajectory.</summary>
    public List<PathPt> Path(string id)
    {
        if (livePaths.TryGetValue(id, out var lp)) lock (lp) return lp.ToList();
        return GetCachedMap(id)?.Trajectory ?? [];
    }

    DeviceStateDto GetState(string id) =>
        states.GetOrAdd(id, k => new DeviceStateDto { DeviceId = k });

    // ---- lifecycle ----

    public Task StartAsync(CancellationToken ct)
    {
        bridge.Start();
        _ = Task.Run(() => InitLoop(bgCts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        bgCts.Cancel();
        await bridge.StopAsync();
    }

    async Task InitLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (string.IsNullOrEmpty(cloud.Token)) await cloud.LoginAsync(ct);
                var list = await cloud.GetDevicesAsync(ct);
                if (!list.SequenceEqual(devices))
                {
                    devices = list;
                    foreach (var d in list) GetState(d.DeviceId);
                    log.LogInformation("Narwal devices: {N}", string.Join(", ", list.Select(d => $"{d.Name} [{d.DeviceId}]")));
                    Send("devices", Snapshot(devices));
                }
                // refresh device list periodically
                await Task.Delay(TimeSpan.FromMinutes(15), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                log.LogWarning("device init: {E}", e.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { break; }
            }
        }
    }

    // ---- MQTT push handling ----

    void HandlePush(string topic, byte[] body)
    {
        var seg = topic.Trim('/').Split('/');
        if (seg.Length < 4) return;
        var did = seg[1];
        var path = string.Join('/', seg[2..]);
        var st = GetState(did);
        try
        {
            switch (path)
            {
                case "status/robot_base_status":
                    bool wasContact;
                    lock (st)
                    {
                        wasContact = st.StationContact >= StationContact.Contacted;
                        st.Errors = [];
                        StatusDecoder.ApplyBaseStatus(st, body);
                        EvalTanksAttention(did, st);
                        st.Online = true;
                    }
                    if (wasContact && st.StationContact < StationContact.Contacted) livePaths.TryRemove(did, out _); // left dock: new cleaning session
                    Send($"state:{did}", Snapshot(SnapshotState(st)));
                    break;
                case "status/working_status":
                    var w = StatusDecoder.DecodeWorking(body);
                    lock (st) { st.Working = w; st.Online = true; }
                    if (Throttle("w|" + did, 1.0)) Send($"working:{did}", Snapshot(w));
                    break;
                case "map/display_map":
                    var (pose, zone, livePath, firstIndex, station) = StatusDecoder.DecodeDisplayMap(body);
                    lock (st) { st.Online = true; }
                    if (station is not null) liveStations[did] = station;
                    if (livePath.Count > 0)
                    {
                        var trail = livePaths.GetOrAdd(did, _ => []);
                        try
                        {
                            lock (trail)
                            {
                                if (trail.Count == 0) // seed from cloud map history only when it contains the live window
                                {
                                    var seed = GetCachedMap(did)?.Trajectory;
                                    if (seed is { Count: > 0 } && Locate(seed, livePath) >= 0)
                                        trail.AddRange(seed.Skip(Math.Max(0, seed.Count - MaxTrail)));
                                }
                                StitchPath(trail, livePath);
                            }
                        }
                        catch (Exception e) { log.LogDebug("path stitch {D}: {E}", did[..8], e.Message); }
                    }
                    if (pose is not null)
                    {
                        poses[did] = pose;
                        if (Throttle("p|" + did, 0.5)) Send($"pose:{did}", Snapshot(pose));
                        if (Throttle("dmaplog|" + did, 30))
                            log.LogInformation("display_map {D}: pose=({X:F2},{Y:F2}) theta={T:F2} pts={N}", did[..8], pose.X, pose.Y, pose.Theta, livePath.Count);
                    }
                    break;
            }
        }
        catch (Exception e) { log.LogWarning("push {T}: {E}", topic, e.Message); }
    }

    bool Throttle(string key, double minSeconds)
    {
        var now = DateTime.UtcNow;
        var prev = lastSend.GetValueOrDefault(key, DateTime.MinValue);
        if ((now - prev).TotalSeconds < minSeconds) return false;
        lastSend[key] = now;
        return true;
    }

    // ---- vendor NativeTrail semantics: each display_map trajectory is a rolling window of ≤128 recent points ----

    const int MaxTrail = 12000;

    static void StitchPath(List<PathPt> points, List<PathPt> window)
    {
        if (window.Count == 0 || window.Count > 128) return;
        if (Locate(points, window) >= 0) return; // window already inside the trail
        int n = Overlap(points, window);
        if (n >= 2) points.AddRange(window.GetRange(n, window.Count - n));
        else { points.Add(new PathPt(float.NaN, float.NaN)); points.AddRange(window); } // discontinuity marker
        if (points.Count > MaxTrail) points.RemoveRange(0, points.Count - MaxTrail);
    }

    static int Locate(List<PathPt> path, List<PathPt> window) // index of latest exact match, -1 if none
    {
        if (window.Count is < 4 or > 128) return -1;
        for (int i = path.Count - window.Count; i >= 0; i--)
            if (path[i] == window[0] && SliceEquals(path, i, window, 0)) return i;
        return -1;
    }

    static int Overlap(List<PathPt> a, List<PathPt> b) // longest suffix(a)==prefix(b), max 128
    {
        for (int n = Math.Min(Math.Min(a.Count, b.Count), 128); n > 0; n--)
            if (SliceEquals(a, a.Count - n, b, 0, n)) return n;
        return 0;
    }

    static bool SliceEquals(List<PathPt> a, int offA, List<PathPt> b, int offB, int? len = null)
    {
        int n = Math.Min(len ?? b.Count - offB, a.Count - offA);
        for (int i = 0; i < n; i++) if (a[offA + i] != b[offB + i]) return false;
        return true;
    }

    void Send(string evt, object payload)
    {
        try { FleetEvent?.Invoke(evt, payload); } catch (Exception e) { log.LogDebug("fleet event {E}: {M}", evt, e.Message); }
        _ = hub.Clients.All.SendAsync(evt, payload).ContinueWith(t =>
        {
            if (t.IsFaulted) log.LogDebug("hub send {E}: {M}", evt, t.Exception?.InnerException?.Message);
        }, TaskContinuationOptions.OnlyOnFaulted);
    }

    static object Snapshot(object o) => JsonSerializer.SerializeToElement(o, JsonOpts);

    static readonly JsonSerializerOptions JsonOpts = MakeOpts();
    static JsonSerializerOptions MakeOpts()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        o.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return o;
    }

    // ---- "TanksAttention" latch: ON while a water issue triggers; stays ON until 20 s continuously clear
    //      (must exceed the robot's ~8-10 s water test so a still-empty tank re-triggers without flicker) ----
    readonly ConcurrentDictionary<string, DateTime?> tanksClearSince = new(); // null = currently triggering
    static readonly TimeSpan TanksHoldOff = TimeSpan.FromSeconds(20);

    void EvalTanksAttention(string did, DeviceStateDto st) // call inside lock(st), after ApplyBaseStatus
    {
        bool trig = st.Paused || st.CleanWaterTank == 2 ||
                    st.Errors.Any(e => e.Code == 0x01010015); // dock clean-water empty
        if (trig) tanksClearSince[did] = null;
        else if (tanksClearSince.TryGetValue(did, out var v) && v is null)
            tanksClearSince[did] = DateTime.UtcNow;
        st.TanksAttention = TanksAttention(did);
    }

    public bool TanksAttention(string did) // latched value with lazy expiry for readers
    {
        if (!tanksClearSince.TryGetValue(did, out var v)) return false;
        if (v is not null && DateTime.UtcNow - v.Value >= TanksHoldOff)
        {
            tanksClearSince.TryRemove(did, out _);
            return false;
        }
        return true;
    }

    // snapshot copy so hub serialization never races with MQTT updates
    DeviceStateDto SnapshotState(DeviceStateDto s) => new()
    {
        DeviceId = s.DeviceId, Battery = s.Battery, Task = s.Task, Paused = s.Paused,
        StationContact = s.StationContact, Charging = s.Charging, FanLevel = s.FanLevel,
        MopHumidity = s.MopHumidity, MapId = s.MapId, DustBoxState = s.DustBoxState,
        DustBagState = s.DustBagState, CleanWaterTank = s.CleanWaterTank, SewageTank = s.SewageTank,
        DetergentState = s.DetergentState, StationBagStatus = s.StationBagStatus,
        RobotWaterTank = s.RobotWaterTank, HeavyDetergentRemainPercent = s.HeavyDetergentRemainPercent,
        HasStation = s.HasStation, Errors = s.Errors.ToList(), Working = s.Working,
        UpdatedUtc = s.UpdatedUtc, Online = s.Online,
        TanksAttention = TanksAttention(s.DeviceId),
    };

    // ---- commands ----

    async Task<CommandResult> Cmd(string id, string cmd, byte[] body, TimeSpan? timeout = null)
    {
        var d = devices.FirstOrDefault(x => x.DeviceId == id);
        if (d is null) return new(false, "unknown device");
        try
        {
            var resp = await bridge.RequestAsync($"{d.ProductId}/{d.DeviceId}", cmd, body, timeout ?? TimeSpan.FromSeconds(10));
            var r = StatusDecoder.DecodeServiceResult(resp);
            log.LogInformation("cmd {D} {C} -> {R}", d.Name, cmd, r.Ok ? "ok" : r.Error);
            return r;
        }
        catch (TimeoutException) { return new(false, $"{cmd}: device did not respond"); }
        catch (Exception e) { return new(false, $"{cmd}: {e.Message}"); }
    }

    public Task<CommandResult> Pause(string id) => Cmd(id, "task/pause", []);
    public Task<CommandResult> Resume(string id) => Cmd(id, "task/resume", []);
    public Task<CommandResult> Stop(string id) => Cmd(id, "task/force_end", []);
    public Task<CommandResult> ReturnDock(string id) => Cmd(id, "supply/recall", []);
    public Task<CommandResult> WashMop(string id) => Cmd(id, "supply/wash_mop", []);
    public Task<CommandResult> DryMop(string id) => Cmd(id, "supply/dry_mop", []);
    public Task<CommandResult> WashDryMop(string id) => Cmd(id, "supply/wash_and_dry_mop", []);
    public Task<CommandResult> DustGather(string id) => Cmd(id, "supply/dust_gathering", []);
    public Task<CommandResult> EasyClean(string id) => Cmd(id, "clean/easy_clean/start", []);

    public Task<CommandResult> SetFanLevel(string id, FanLevel level) =>
        Cmd(id, "clean/set_fan_level", Cat(VarintField(1, (ulong)level), VarintField(3, 3)));

    public Task<CommandResult> SetMopHumidity(string id, MopHumidity hum) =>
        Cmd(id, "clean/set_mop_humidity", Cat(VarintField(1, (ulong)hum), VarintField(3, 3)));

    // ---- start clean ----

    public async Task<CommandResult> StartClean(string id, StartCleanRequestDto req)
    {
        var st = State(id);
        uint mapId = st?.MapId ?? 0;
        if (mapId == 0) mapId = GetCachedMap(id)?.MapId ?? 0;
        if (mapId == 0)
        {
            var m = await GetMap(id, force: false);
            mapId = m?.MapId ?? 0;
        }
        if (mapId == 0) return new(false, "map id unknown — fetch the map first");

        // zone_type=3 (WHOLE_MAP) is accepted by the cloud but the robot aborts with 0x2110001 —
        // the vendor app instead expands "whole floor" to every room as explicit zone_type=1 items.
        var allRooms = Rooms(id);
        var zones = req.Rooms.Count > 0
            ? req.Rooms.Select(r => Cat(VarintField(1, 1), VarintField(2, (ulong)r))).ToList() // ZONE_TYPE_ROOM
            : allRooms.Count > 0
                ? allRooms.Select(r => Cat(VarintField(1, 1), VarintField(2, (ulong)r.Id))).ToList()
                : [VarintField(1, 3)]; // fallback when no room list yet

        int times = Math.Clamp(req.Times, 1, 3);
        var p = new List<byte>();
        p.AddRange(VarintField(1, (ulong)req.Mode));       // CleanParam.mode
        p.AddRange(VarintField(2, (ulong)req.FanLevel));   // fanLevel
        p.AddRange(VarintField(4, (ulong)req.MopHumidity));// mopHumidity
        switch (req.Mode)
        {
            case CleanMode.Sweep: p.AddRange(VarintField(5, (ulong)times)); break;          // sweepTime
            case CleanMode.Mop: p.AddRange(VarintField(6, (ulong)times)); break;            // mopTime
            case CleanMode.Sync: p.AddRange(VarintField(7, (ulong)times)); break;           // sweepMopSyncTime
            case CleanMode.SweepThenMop:
                p.AddRange(VarintField(5, (ulong)times)); p.AddRange(VarintField(6, (ulong)times)); break;
        }
        var param = p.ToArray();

        // CleanTask{1 mapId, 2 items[], 5 taskType}
        var task = new List<byte>();
        task.AddRange(VarintField(1, mapId));
        int order = 1;
        foreach (var z in zones)
            task.AddRange(FieldBytes(2, Cat(FieldBytes(1, z), FieldBytes(2, param), VarintField(3, (ulong)order++))));
        uint taskType = req.Mode switch
        {
            CleanMode.Sweep => 1,           // TASK_TYPE_GENERAL_SWEEP
            CleanMode.Mop => 2,             // TASK_TYPE_GENERAL_MOP
            CleanMode.SweepThenMop => 3,    // TASK_TYPE_GENERAL_SWEEP_THEN_MOP
            CleanMode.Sync => 4,            // TASK_TYPE_GENERAL_SWEEP_MOP_SYNC
            CleanMode.Smart => 6,           // TASK_TYPE_SHORTCUT (smart quick-clean)
            _ => 1,
        };
        task.AddRange(VarintField(5, taskType));

        var r = await Cmd(id, "clean/start_clean", FieldBytes(1, task.ToArray()), TimeSpan.FromSeconds(15));
        if (r.Ok) livePaths.TryRemove(id, out _);
        return r;
    }

    /// <summary>One per-room step of a scheduled task (schedule JSON items[] fidelity).</summary>
    public sealed record SchedItem(int ZoneType, int ZoneId, CleanMode Mode, FanLevel Fan, MopHumidity Hum, int Times);

    /// <summary>Start a multi-item clean task verbatim (per-room modes/params), e.g. replaying a schedule once.</summary>
    public async Task<CommandResult> StartScheduleTask(string id, uint mapIdHint, IReadOnlyList<SchedItem> items)
    {
        if (items is null || items.Count == 0) return new(false, "schedule has no task items");
        uint mapId = mapIdHint;
        if (mapId == 0) mapId = State(id)?.MapId ?? 0;
        if (mapId == 0) mapId = GetCachedMap(id)?.MapId ?? 0;
        if (mapId == 0)
        {
            var m = await GetMap(id, force: false);
            mapId = m?.MapId ?? 0;
        }
        if (mapId == 0) return new(false, "map id unknown — fetch the map first");

        // CleanTask{1 mapId, 2 items[{1 zone{1 type,2 id}, 2 param, 3 order}], 5 taskType}
        var task = new List<byte>();
        task.AddRange(VarintField(1, mapId));
        int order = 1;
        foreach (var it in items)
        {
            int times = Math.Clamp(it.Times, 1, 3);
            var p = new List<byte>();
            p.AddRange(VarintField(1, (ulong)it.Mode));
            p.AddRange(VarintField(2, (ulong)it.Fan));
            p.AddRange(VarintField(4, (ulong)it.Hum));
            switch (it.Mode)
            {
                case CleanMode.Sweep: p.AddRange(VarintField(5, (ulong)times)); break;          // sweepTime
                case CleanMode.Mop: p.AddRange(VarintField(6, (ulong)times)); break;            // mopTime
                case CleanMode.Sync: p.AddRange(VarintField(7, (ulong)times)); break;           // sweepMopSyncTime
                case CleanMode.SweepThenMop:
                    p.AddRange(VarintField(5, (ulong)times)); p.AddRange(VarintField(6, (ulong)times)); break;
            }
            var zone = Cat(VarintField(1, (ulong)it.ZoneType), VarintField(2, (ulong)it.ZoneId));
            task.AddRange(FieldBytes(2, Cat(FieldBytes(1, zone), FieldBytes(2, p.ToArray()), VarintField(3, (ulong)order++))));
        }
        uint taskType = items[0].Mode switch
        {
            CleanMode.Sweep => 1,           // TASK_TYPE_GENERAL_SWEEP
            CleanMode.Mop => 2,             // TASK_TYPE_GENERAL_MOP
            CleanMode.SweepThenMop => 3,    // TASK_TYPE_GENERAL_SWEEP_THEN_MOP
            CleanMode.Sync => 4,            // TASK_TYPE_GENERAL_SWEEP_MOP_SYNC
            CleanMode.Smart => 6,           // TASK_TYPE_SHORTCUT
            _ => 1,
        };
        task.AddRange(VarintField(5, taskType));

        var r = await Cmd(id, "clean/start_clean", FieldBytes(1, task.ToArray()), TimeSpan.FromSeconds(15));
        if (r.Ok) livePaths.TryRemove(id, out _);
        return r;
    }

    public async Task<CommandResult> QuickStart(string id, QuickProfile profile)
    {
        var r = await (profile switch
        {
            QuickProfile.QuickClean => EasyClean(id),
            QuickProfile.Vacuum => StartClean(id, new() { Mode = CleanMode.Sweep, Whole = true, FanLevel = FanLevel.Normal, MopHumidity = MopHumidity.Normal }),
            QuickProfile.Mop => StartClean(id, new() { Mode = CleanMode.Mop, Whole = true, FanLevel = FanLevel.Normal, MopHumidity = MopHumidity.Dry }),
            QuickProfile.Sync => StartClean(id, new() { Mode = CleanMode.Sync, Whole = true, FanLevel = FanLevel.Strong, MopHumidity = MopHumidity.Dry }),
            QuickProfile.SweepThenMop => StartClean(id, new() { Mode = CleanMode.SweepThenMop, Whole = true, FanLevel = FanLevel.Strong, MopHumidity = MopHumidity.Dry }),
            _ => Task.FromResult(new CommandResult(false, "unknown profile")),
        });
        if (r.Ok) livePaths.TryRemove(id, out _);
        return r;
    }

    /// <summary>Run a cloud scheme task (the app's custom quick-start profiles): zones and
    /// per-zone params come straight from the task synced by CloudSchemeStore.</summary>
    static byte[] GridPoint(ZonePt p) => Cat(VarintField(1, (ulong)(long)p.X), VarintField(2, (ulong)(long)p.Y));

    public async Task<CommandResult> StartScheme(string id, SchemeProfile p)
    {
        if (p.Items.Count == 0) return new(false, "profile has no zones");
        uint mapId = State(id)?.MapId ?? GetCachedMap(id)?.MapId ?? 0;
        if (mapId == 0) mapId = (await GetMap(id, force: false))?.MapId ?? 0;
        if (mapId == 0) return new(false, "map id unknown — fetch the map first");

        var ordered = p.Items.OrderBy(i => i.Order).ToList();
        var task = new List<byte>();
        task.AddRange(VarintField(1, mapId));
        foreach (var it in ordered)
        {
            var zl = new List<byte>();
            zl.AddRange(Cat(VarintField(1, (ulong)it.ZoneType), VarintField(2, (ulong)it.ZoneId)));
            if (it.ZoneType == 2 && it.Selection.Count > 0)   // custom zone: carry its bounds so the robot can run it
            {
                foreach (var pt in it.Selection) zl.AddRange(FieldBytes(3, GridPoint(pt)));      // selectionBounds
                var clean = it.Cleaning.Count > 0 ? it.Cleaning : CloudSchemeStore.CellsRect(it.Selection);
                foreach (var pt in clean) zl.AddRange(FieldBytes(4, GridPoint(pt)));             // cleaningBounds
            }
            var zone = zl.ToArray();
            var prm = new List<byte>();
            if (it.Mode != CleanMode.Unspecified) prm.AddRange(VarintField(1, (ulong)it.Mode));
            if (it.FanLevel != FanLevel.Unspecified) prm.AddRange(VarintField(2, (ulong)it.FanLevel));
            if (it.MopHumidity != MopHumidity.Unspecified) prm.AddRange(VarintField(4, (ulong)it.MopHumidity));
            if (it.SweepTime > 0) prm.AddRange(VarintField(5, (ulong)it.SweepTime));   // sweepTime
            if (it.MopTime > 0) prm.AddRange(VarintField(6, (ulong)it.MopTime));       // mopTime
            if (it.SyncTime > 0) prm.AddRange(VarintField(7, (ulong)it.SyncTime));     // sweepMopSyncTime
            task.AddRange(FieldBytes(2, Cat(FieldBytes(1, zone), FieldBytes(2, prm.ToArray()),
                VarintField(3, (ulong)Math.Max(1, it.Order)))));
        }
        var first = ordered[0];
        uint taskType = first.Smart ? 6u : first.Mode switch
        {
            CleanMode.Sweep => 1u,
            CleanMode.Mop => 2u,
            CleanMode.SweepThenMop => 3u,
            CleanMode.Sync => 4u,
            _ => 1u,
        };
        task.AddRange(VarintField(5, taskType));

        var r = await Cmd(id, "clean/start_clean", FieldBytes(1, task.ToArray()), TimeSpan.FromSeconds(15));
        if (r.Ok) livePaths.TryRemove(id, out _);
        return r;
    }

    /// <summary>Ask the robot to drop a stored plan/scheme by id (best effort, short timeout).</summary>
    public Task<CommandResult> DeletePlan(string id, long planId) =>
        Cmd(id, "clean/plan/delete", VarintField(1, (ulong)planId), TimeSpan.FromSeconds(5));

    /// <summary>Send an arbitrary MQTT command and return the raw response bytes (debug/probe).</summary>
    public async Task<(bool Ok, string Error, byte[] Resp)> RawCmd(string id, string cmd, byte[] body, TimeSpan timeout)
    {
        var d = devices.FirstOrDefault(x => x.DeviceId == id);
        if (d is null) return (false, "unknown device", []);
        try
        {
            var resp = await bridge.RequestAsync($"{d.ProductId}/{d.DeviceId}", cmd, body, timeout);
            log.LogInformation("rawcmd {D} {C} <- {N}B", d.Name, cmd, resp.Length);
            return (true, "", resp);
        }
        catch (TimeoutException) { return (false, $"{cmd}: no response", []); }
        catch (Exception e) { return (false, $"{cmd}: {e.Message}", []); }
    }

    // ---- map ----

    public async Task<MapDto?> GetMap(string id, bool force)
    {
        if (!force && maps.TryGetValue(id, out var cached)) return cached;
        var d = devices.FirstOrDefault(x => x.DeviceId == id);
        if (d is null) return null;
        try
        {
            var body = await bridge.RequestAsync($"{d.ProductId}/{d.DeviceId}", "map/get_map", [], TimeSpan.FromSeconds(20));
            var m = MapParser.ParseGetMapResponse(body);
            maps[id] = m;
            lock (State(id)) { if (m.MapId != 0) State(id).MapId = m.MapId; }
            Send($"map:{id}", Snapshot(m));
            log.LogInformation("map {D}: {W}x{H} res={R}mm rooms={N}", d.Name, m.Width, m.Height, m.ResolutionMm, m.Rooms.Count);
            return m;
        }
        catch (TimeoutException) { log.LogWarning("get_map {D} timeout", d.Name); return maps.GetValueOrDefault(id); }
        catch (Exception e) { log.LogWarning("get_map {D}: {E}", d.Name, e.Message); return maps.GetValueOrDefault(id); }
    }

    public List<RoomDto> Rooms(string id) => GetCachedMap(id)?.Rooms ?? [];

    /// <summary>True while a cleaning job is running (drives the adaptive HA image rate).</summary>
    public static bool IsCleaning(DeviceStateDto? s) => s is not null && s.Task is
        TaskType.Sweep or TaskType.Mop or TaskType.SweepThenMop or TaskType.SweepAndMop
        or TaskType.SmartClean or TaskType.CompositeClean;

    // per-device render cache: re-encode only when pose/path/station/map actually moved
    readonly Dictionary<string, (string sig, byte[] png)> renderCache = [];

    /// <summary>Renders the cached map grid + robot/station markers as PNG bytes (null if no grid yet).
    /// scale>1 nearest-neighbour upscales the whole image (markers included).</summary>
    public async Task<byte[]?> RenderMapPngAsync(string id, int scale = 1)
    {
        var m = GetCachedMap(id) ?? await GetMap(id, force: false);
        if (m?.GridZlib is null || m.Width <= 0 || m.Height <= 0) return null;
        var station = liveStations.GetValueOrDefault(id) ?? m.Station;
        var pose = Pose(id) ?? m.RobotPose;
        var path = Path(id);
        scale = Math.Clamp(scale, 1, 4);
        var sig = $"{pose?.X.ToString("F3")},{pose?.Y.ToString("F3")},{pose?.Theta.ToString("F3")}|" +
                  $"{station?.X.ToString("F3")},{station?.Y.ToString("F3")}|{path.Count}|{m.FetchedUtc.Ticks}|{scale}";
        var ckey = id + "|" + scale;
        if (renderCache.TryGetValue(ckey, out var hit) && hit.sig == sig) return hit.png;

        var cells = MapGridDecoder.Decode(m.GridZlib, m.Width, m.Height);
        if (cells is null) return null;
        var rgb = MapGridDecoder.Colorize(cells, m.Width, m.Height);
        if (station is not null &&
            MapGridDecoder.TryPoseToPixel(station.X, station.Y, m, out int sc, out int sr))
        {
            MapGridDecoder.DrawRect(rgb, m.Width, m.Height, sc, sr, 4, (70, 130, 180));
            MapGridDecoder.DrawRect(rgb, m.Width, m.Height, sc, sr, 2, (255, 255, 255));
        }
        // cleaned-path polyline; skip segments >40px (teleport artifacts)
        int pc = -1, pr = -1;
        foreach (var pt in path)
        {
            if (!MapGridDecoder.TryPoseToPixel(pt.X, pt.Y, m, out int c, out int r)) continue;
            if (pc >= 0 && Math.Abs(c - pc) + Math.Abs(r - pr) <= 40)
                MapGridDecoder.DrawLine(rgb, m.Width, m.Height, pc, pr, c, r, (0, 110, 255));
            pc = c; pr = r;
        }
        var pose2 = pose;
        if (pose2 is not null &&
            MapGridDecoder.TryPoseToPixel(pose2.X, pose2.Y, m, out int rc, out int rr))
        {
            MapGridDecoder.DrawDisc(rgb, m.Width, m.Height, rc, rr, 4, (255, 255, 255));
            MapGridDecoder.DrawDisc(rgb, m.Width, m.Height, rc, rr, 3, (35, 35, 35));
            // heading in cell frame: map dir (cos t, sin t) -> screen (cos t, -sin t)
            int ex = (int)Math.Round(rc + 6 * Math.Cos(pose2.Theta)), ey = (int)Math.Round(rr - 6 * Math.Sin(pose2.Theta));
            MapGridDecoder.DrawLine(rgb, m.Width, m.Height, rc, rr, ex, ey, (255, 255, 255), width: 3);
            MapGridDecoder.DrawLine(rgb, m.Width, m.Height, rc, rr, ex, ey, (35, 35, 35));
        }
        if (scale > 1) rgb = Upscale(rgb, m.Width, m.Height, scale);
        var png = PngEncoder.EncodeRgba(m.Width * scale, m.Height * scale, rgb);
        renderCache[ckey] = (sig, png);
        return png;
    }

    static byte[] Upscale(byte[] src, int w, int h, int s)
    {
        var w2 = w * s;
        var dst = new byte[w2 * h * s * 4];
        var drow = new byte[w2 * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
                for (int k = 0; k < s; k++)
                    for (int c = 0; c < 4; c++)
                        drow[(x * s + k) * 4 + c] = src[(y * w + x) * 4 + c];
            for (int r = 0; r < s; r++)
                Buffer.BlockCopy(drow, 0, dst, (y * s + r) * w2 * 4, w2 * 4);
        }
        return dst;
    }

    // ---- REST passthrough helpers ----

    public DeviceDto? Device(string id) => devices.FirstOrDefault(d => d.DeviceId == id);
    public NarwalCloudClient Cloud => cloud;
}
