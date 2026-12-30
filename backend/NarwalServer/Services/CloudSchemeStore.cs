using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace NarwalServer.Services;

/// <summary>One zone entry inside a cloud scheme task (room or custom zone).</summary>
public class SchemeItem
{
    public int ZoneType { get; set; } = 1;      // 1 = ZONE_TYPE_ROOM, 2 = ZONE_TYPE_ZONE
    public long ZoneId { get; set; }
    public int Order { get; set; } = 1;
    public CleanMode Mode { get; set; } = CleanMode.Sync;
    public FanLevel FanLevel { get; set; } = FanLevel.Normal;
    public MopHumidity MopHumidity { get; set; } = MopHumidity.Normal;
    public int SweepTime { get; set; } = 1;
    public int MopTime { get; set; } = 1;
    public int SyncTime { get; set; } = 1;
    public bool Smart { get; set; }
    public string Overlap { get; set; } = "OVERLAP_LEVEL_NORMAL";
    public List<ZonePt> Selection { get; set; } = [];   // custom-zone selectionBounds (map cells)
    public List<ZonePt> Cleaning { get; set; } = [];    // custom-zone cleaningBounds (map cells)
}

/// <summary>A map-cell coordinate inside a custom zone's bounds.</summary>
public record ZonePt(int X, int Y);

/// <summary>A user-defined quick-access profile ("scheme task") synced from the Narwal cloud,
/// so edits made in the vendor app appear here (and vice versa) within a minute.</summary>
public class SchemeProfile
{
    public string Id { get; set; } = "";        // cloud task id (long rendered as string)
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public uint MapId { get; set; } = 1;
    public List<SchemeItem> Items { get; set; } = [];
    public string RawJson { get; set; } = "";   // full task envelope, reused for updateTask

    public string Summary
    {
        get
        {
            int rooms = Items.Count(i => i.ZoneType == 1), zones = Items.Count - rooms;
            var parts = new List<string>();
            if (rooms > 0) parts.Add(rooms == 1 ? "1 room" : $"{rooms} rooms");
            if (zones > 0) parts.Add(zones == 1 ? "1 zone" : $"{zones} zones");
            return parts.Count > 0 ? string.Join(", ", parts) : "map";
        }
    }
}

/// <summary>Create/edit payload for a scheme profile (shape kept from the local-profile era).</summary>
public class CustomProfileDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public CleanMode Mode { get; set; } = CleanMode.Sync;
    public bool Whole { get; set; }
    public List<int> Rooms { get; set; } = [];
    public FanLevel FanLevel { get; set; } = FanLevel.Strong;
    public MopHumidity MopHumidity { get; set; } = MopHumidity.Normal;
    public int Times { get; set; } = 1;
    /// <summary>Full-fidelity ordered steps (rooms + drawn zones, per-step strategy). When
    /// non-empty they take precedence over Mode/Whole/Rooms/FanLevel/MopHumidity/Times.</summary>
    public List<ProfileItemDto> Items { get; set; } = [];
}

/// <summary>One ordered cleaning step: a room or a drawn zone with its own strategy.</summary>
public class ProfileItemDto
{
    public int ZoneType { get; set; } = 1;   // 1 = room, 2 = custom zone
    public long ZoneId { get; set; }
    public CleanMode Mode { get; set; } = CleanMode.Sync;
    public FanLevel FanLevel { get; set; } = FanLevel.Normal;
    public MopHumidity MopHumidity { get; set; } = MopHumidity.Normal;
    public int Times { get; set; } = 1;
    public bool Smart { get; set; }
    public List<ZonePt>? SelectionBounds { get; set; }   // required for new zones (map cells)
}

/// <summary>Polls the vendor cloud "scheme task" list per device and keeps an in-memory copy.
/// The Narwal app stores its custom quick-start profiles there, so both the web UI and the
/// HA bridge see the same set and pick up app-side edits on the next poll.</summary>
public class CloudSchemeStore(DeviceManager dm, NarwalCloudClient cloud, ILogger<CloudSchemeStore> log) : IHostedService
{
    static readonly JsonSerializerOptions WebOpts = new(JsonSerializerDefaults.Web);

    readonly Dictionary<string, List<SchemeProfile>> byDevice = [];
    readonly Dictionary<string, string> hashes = [];
    readonly Lock gate = new();
    CancellationTokenSource? cts;
    Task? loop;

    public event Action? Changed;

    public List<SchemeProfile> Get(string deviceId) { lock (gate) return byDevice.GetValueOrDefault(deviceId) ?? []; }

    public SchemeProfile? Find(string deviceId, string nameOrId) =>
        Get(deviceId).FirstOrDefault(p => p.Id == nameOrId ||
            string.Equals(p.Name, nameOrId, StringComparison.OrdinalIgnoreCase));

    public SchemeProfile? FindById(string deviceId, string id) =>
        Get(deviceId).FirstOrDefault(p => p.Id == id);

    public async Task StartAsync(CancellationToken ct)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        loop = Task.Run(() => PollLoopAsync(cts.Token), CancellationToken.None);
        await Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        cts?.Cancel();
        if (loop is not null) try { await loop; } catch { /* shutdown */ }
    }

    async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var d in dm.Devices)
                try { await RefreshAsync(d.DeviceId, d.ProductId, ct); }
                catch (Exception e) { log.LogWarning("scheme tasks {D}: {E}", d.DeviceId[..8], e.Message); }
            // devices load asynchronously at startup — poll fast until they show up
            int secs = dm.Devices.Count > 0 ? 60 : 5;
            try { await Task.Delay(TimeSpan.FromSeconds(secs), ct); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task RefreshAsync(string deviceId, string productId, CancellationToken ct = default)
    {
        var result = await cloud.GetSchemeTasksAsync(deviceId, productId, ct);
        var list = new List<SchemeProfile>();
        var hashParts = new List<string>();
        foreach (var t in result?.AsArray() ?? [])
        {
            if (t is not JsonObject o) continue;
            var p = ParseTask(o);
            if (p is null) continue;
            list.Add(p);
            hashParts.Add($"{p.Id}:{LongOf(o, "last_modified_time")}");
        }
        list.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
        var hash = string.Join(",", hashParts);

        bool changed;
        lock (gate)
        {
            changed = hashes.GetValueOrDefault(deviceId) != hash ||
                      !byDevice.TryGetValue(deviceId, out var cur) || cur.Count != list.Count;
            if (changed) { byDevice[deviceId] = list; hashes[deviceId] = hash; }
        }
        if (changed)
        {
            log.LogInformation("scheme tasks {D}: {N} profile(s): {Names}", deviceId[..8], list.Count,
                string.Join(", ", list.Select(p => p.Name)));
            Changed?.Invoke();
        }
    }

    // ---- CRUD against the cloud ----

    public async Task<(bool ok, string? error)> Create(string deviceId, CustomProfileDto dto)
    {
        var d = dm.Device(deviceId);
        if (d is null) return (false, "unknown device");
        if (string.IsNullOrWhiteSpace(dto.Name)) return (false, "name required");
        JsonArray items;
        if (dto.Items.Count > 0) items = BuildItems(dto);
        else
        {
            var rooms = dto.Whole || dto.Rooms.Count == 0 ? dm.Rooms(deviceId).Select(r => (long)r.Id).ToList() : dto.Rooms.Select(r => (long)r).ToList();
            if (rooms.Count == 0) return (false, "pick at least one room or whole map");
            int times = Math.Clamp(dto.Times, 1, 3);
            items = new JsonArray(rooms.Select((rid, i) => (JsonNode)new JsonObject
            {
                ["zone"] = new JsonObject { ["zoneType"] = "ZONE_TYPE_ROOM", ["zoneId"] = rid },
                ["param"] = ParamJson(dto.Mode, dto.FanLevel, dto.MopHumidity, times),
                ["order"] = i + 1,
            }).ToArray());
        }

        int maxSort = Get(deviceId).Select(p => p.SortOrder).DefaultIfEmpty(0).Max();
        var body = new JsonObject
        {
            ["device_id"] = d.DeviceId,
            ["product_id"] = d.ProductId,
            ["map_id"] = 1,
            ["sort_order"] = maxSort + 1,
            ["is_has_station"] = 1,
            ["map_generate_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["sweeper_scheme_task"] = new JsonObject
            {
                ["taskName"] = dto.Name.Trim(),
                ["cleanTask"] = new JsonObject
                {
                    ["mapId"] = 1,
                    ["option"] = new JsonObject { ["enableSmartMode"] = false },
                    ["items"] = items,
                },
            },
        };
        try { await cloud.SetSchemeTaskAsync(body); }
        catch (Exception e) { return (false, $"cloud create failed: {e.Message}"); }
        await RefreshSafe(deviceId, d.ProductId);
        return (true, null);
    }

    public async Task<(bool ok, string? error)> Update(string deviceId, string id, CustomProfileDto dto)
    {
        var d = dm.Device(deviceId);
        if (d is null) return (false, "unknown device");
        var existing = FindById(deviceId, id);
        if (existing is null)
        {
            await RefreshSafe(deviceId, d.ProductId); // picker may not have polled yet
            existing = FindById(deviceId, id);
        }
        if (existing is null) return (false, "profile not found");
        if (string.IsNullOrWhiteSpace(dto.Name)) return (false, "name required");

        JsonArray items;
        if (dto.Items.Count > 0) items = BuildItems(dto);
        else
        {
            var rooms = dto.Whole || dto.Rooms.Count == 0 ? dm.Rooms(deviceId).Select(r => (long)r.Id).ToList() : dto.Rooms.Select(r => (long)r).ToList();
            if (rooms.Count == 0) return (false, "pick at least one room or whole map");
            int times = Math.Clamp(dto.Times, 1, 3);
            items = new JsonArray(rooms.Select((rid, i) => (JsonNode)new JsonObject
            {
                ["zone"] = new JsonObject { ["zoneType"] = "ZONE_TYPE_ROOM", ["zoneId"] = rid },
                ["param"] = ParamJson(dto.Mode, dto.FanLevel, dto.MopHumidity, times),
                ["order"] = i + 1,
            }).ToArray());
        }

        JsonNode? task;
        try { task = JsonNode.Parse(existing.RawJson)?["sweeper_scheme_task"]?.DeepClone(); }
        catch { task = null; }
        if (task is not JsonObject t) return (false, "profile has no raw cloud payload — recreate it");

        t["taskName"] = dto.Name.Trim();
        var ct0 = t["cleanTask"]?.AsObject() ?? new JsonObject { ["mapId"] = 1 };
        t["cleanTask"] = ct0;
        ct0["mapId"] = ct0["mapId"]?.DeepClone() ?? 1;
        if (ct0["option"] is not JsonObject) ct0["option"] = new JsonObject { ["enableSmartMode"] = false };
        ct0["items"] = items;

        var body = new JsonObject
        {
            ["device_id"] = d.DeviceId,
            ["product_id"] = d.ProductId,
            ["id"] = long.Parse(existing.Id),
            ["sweeper_scheme_task"] = t,
        };
        try { await cloud.UpdateSchemeTaskAsync(body); }
        catch (Exception e) { return (false, $"cloud update failed: {e.Message}"); }
        await RefreshSafe(deviceId, d.ProductId);
        return (true, null);
    }

    public async Task<(bool ok, string? error)> Delete(string deviceId, string id)
    {
        var d = dm.Device(deviceId);
        if (d is null) return (false, "unknown device");
        if (FindById(deviceId, id) is null)
        {
            await RefreshSafe(deviceId, d.ProductId);
            if (FindById(deviceId, id) is null) return (false, "profile not found");
        }
        if (!long.TryParse(id, out long tid)) return (false, "bad profile id");

        // Proven on EU cloud: REST deleteTask works ONLY as HTTP DELETE with this JSON body
        // (GET/POST/PUT all return code=500). The devices hold no local plans (clean/plan/get
        // replies bare ack), so the MQTT path is pointless as primary — keep it best-effort.
        string? restErr = null;
        try
        {
            await cloud.DeleteSchemeTaskAsync(new JsonObject
            {
                ["device_id"] = d.DeviceId, ["product_id"] = d.ProductId,
                ["id"] = tid, ["is_delete_schedule_task"] = false,
            });
        }
        catch (Exception e) { restErr = e.Message; log.LogWarning("scheme deleteTask {D}: {E}", deviceId[..8], e.Message); }

        await RefreshSafe(deviceId, d.ProductId);
        if (FindById(deviceId, id) is null)
        {
            try { _ = Task.Run(async () => { try { await dm.DeletePlan(deviceId, tid); } catch { } }); }
            catch { }
            return (true, null);
        }
        return (false, restErr ?? "cloud kept the profile");
    }

    async Task RefreshSafe(string deviceId, string productId)
    {
        try { await RefreshAsync(deviceId, productId); }
        catch (Exception e) { log.LogWarning("scheme refresh {D}: {E}", deviceId[..8], e.Message); }
    }

    /// <summary>Builds the cloud cleanTask.items array from full-fidelity DTO steps.</summary>
    static JsonArray BuildItems(CustomProfileDto dto) => new(dto.Items.Select((it, i) =>
    {
        var zone = new JsonObject
        {
            ["zoneType"] = it.ZoneType == 2 ? "ZONE_TYPE_ZONE" : "ZONE_TYPE_ROOM",
            ["zoneId"] = it.ZoneId,
        };
        if (it.ZoneType == 2 && it.SelectionBounds is { Count: > 0 } sel)
        {
            zone["selectionBounds"] = new JsonArray(sel.Select(p => (JsonNode)new JsonObject { ["x"] = p.X, ["y"] = p.Y }).ToArray());
            var cells = CellsRect(sel);
            zone["cleaningBounds"] = new JsonArray(cells.Select(p => (JsonNode)new JsonObject { ["x"] = p.X, ["y"] = p.Y }).ToArray());
        }
        return (JsonNode)new JsonObject
        {
            ["zone"] = zone,
            ["param"] = ParamJson(it.Mode, it.FanLevel, it.MopHumidity, Math.Clamp(it.Times, 1, 3), it.Smart),
            ["order"] = i + 1,
        };
    }).ToArray());

    /// <summary>Full cell list covered by the rectangle spanned by the given points.</summary>
    public static List<ZonePt> CellsRect(List<ZonePt> pts)
    {
        if (pts.Count == 0) return [];
        int x0 = pts.Min(p => p.X), x1 = pts.Max(p => p.X), y0 = pts.Min(p => p.Y), y1 = pts.Max(p => p.Y);
        var cells = new List<ZonePt>(Math.Max(1, (x1 - x0 + 1)) * Math.Max(1, (y1 - y0 + 1)));
        for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) cells.Add(new ZonePt(x, y));
        return cells;
    }

    static List<ZonePt> ParseBounds(JsonNode? n) =>
        n is JsonArray a ? [.. a.OfType<JsonObject>().Select(o => new ZonePt((int)LongOf(o, "x"), (int)LongOf(o, "y")))] : [];

    static JsonObject ParamJson(CleanMode mode, FanLevel fan, MopHumidity hum, int times, bool smart = false) => new()
    {
        ["mode"] = ModeName(mode),
        ["fanLevel"] = $"FAN_LEVEL_{fan.ToString().ToUpperInvariant()}",
        ["mopStrengthLevel"] = "MOP_STRENGTH_LEVEL_NORMAL",
        ["mopHumidity"] = $"MOP_HUMIDITY_{hum.ToString().ToUpperInvariant()}",
        ["sweepTime"] = mode is CleanMode.Sweep or CleanMode.SweepThenMop ? times : 0,
        ["mopTime"] = mode is CleanMode.Mop or CleanMode.SweepThenMop ? times : 0,
        ["sweepMopSyncTime"] = mode == CleanMode.Sync ? times : 0,
        ["overlapLevel"] = "OVERLAP_LEVEL_NORMAL",
        ["enableSmartMode"] = smart,
    };

    static string ModeName(CleanMode m) => m switch
    {
        CleanMode.Sweep => "CLEAN_MODE_SWEEP",
        CleanMode.Mop => "CLEAN_MODE_MOP",
        CleanMode.Sync => "CLEAN_MODE_SWEEP_MOP_SYNC",
        CleanMode.SweepThenMop => "CLEAN_MODE_SWEEP_THEN_MOP",
        _ => "CLEAN_MODE_SWEEP_MOP_SYNC",
    };

    // ---- parsing ----

    static SchemeProfile? ParseTask(JsonObject o)
    {
        var task = o["sweeper_scheme_task"] as JsonObject;
        if (task is null) return null;
        var id = LongOf(o, "id");
        if (id == 0) return null;

        var p = new SchemeProfile
        {
            Id = id.ToString(),
            Name = task["taskName"]?.GetValue<string>() ?? "profile",
            SortOrder = (int)LongOf(o, "sort_order"),
            MapId = (uint)Math.Max(1, LongOf(o, "map_id")),
            RawJson = o.ToJsonString(WebOpts),
        };
        int order = 1;
        foreach (var it in task["cleanTask"]?["items"]?.AsArray() ?? [])
        {
            if (it is not JsonObject io) continue;
            var zone = io["zone"] as JsonObject;
            if (zone is null) continue;
            var prm = io["param"] as JsonObject ?? new JsonObject();
            p.Items.Add(new SchemeItem
            {
                ZoneType = StrOf(zone, "zoneType") == "ZONE_TYPE_ZONE" ? 2 : 1,
                ZoneId = LongOf(zone, "zoneId"),
                Order = io["order"] is JsonNode on ? (int)LongOf(io, "order") : order,
                Mode = ParseMode(StrOf(prm, "mode")),
                FanLevel = ParseEnum<FanLevel>(StrOf(prm, "fanLevel"), "FAN_LEVEL_"),
                MopHumidity = ParseEnum<MopHumidity>(StrOf(prm, "mopHumidity"), "MOP_HUMIDITY_"),
                SweepTime = (int)LongOf(prm, "sweepTime"),
                MopTime = (int)LongOf(prm, "mopTime"),
                SyncTime = (int)LongOf(prm, "sweepMopSyncTime"),
                Smart = prm?["enableSmartMode"]?.GetValue<bool>() ?? false,
                Overlap = StrOf(prm, "overlapLevel") is { Length: > 0 } ov ? ov : "OVERLAP_LEVEL_NORMAL",
                Selection = ParseBounds(zone["selectionBounds"]),
                Cleaning = ParseBounds(zone["cleaningBounds"]),
            });
            order++;
        }
        return p;
    }

    static CleanMode ParseMode(string s) => s switch
    {
        "CLEAN_MODE_SWEEP" => CleanMode.Sweep,
        "CLEAN_MODE_MOP" => CleanMode.Mop,
        "CLEAN_MODE_SWEEP_MOP_SYNC" => CleanMode.Sync,
        "CLEAN_MODE_SWEEP_THEN_MOP" => CleanMode.SweepThenMop,
        _ => CleanMode.Unspecified,
    };

    static T ParseEnum<T>(string s, string prefix) where T : struct =>
        Enum.TryParse<T>(s.StartsWith(prefix) ? s[prefix.Length..] : s, ignoreCase: true, out var v) ? v : default;

    static string StrOf(JsonObject? o, string key) =>
        o is not null && o[key] is JsonNode n ? n.ToString() : "";

    static long LongOf(JsonObject o, string key)
    {
        if (o[key] is not JsonNode n) return 0;
        try { return n.GetValue<long>(); }
        catch { return long.TryParse(n.ToString(), out var v) ? v : 0; }
    }
}
