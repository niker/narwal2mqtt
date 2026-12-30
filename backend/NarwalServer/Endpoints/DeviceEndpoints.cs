using System.Text.Json;
using System.Text.Json.Nodes;
using NarwalServer.Services;

namespace NarwalServer.Endpoints;

public static class DeviceEndpoints
{
    public static void MapDevices(this WebApplication app)
    {
        var g = app.MapGroup("/api/devices").RequireAuthorization();

        g.MapGet("", (DeviceManager dm) => Results.Json(dm.Devices));

        g.MapGet("/{id}/state", (string id, DeviceManager dm) =>
            dm.State(id) is { } s ? Results.Json(s) : NotFoundError(id));

        // ---- cleaning commands ----

        g.MapPost("/{id}/clean/start", async (string id, StartCleanRequestDto body, DeviceManager dm) =>
            Results.Json(await dm.StartClean(id, body)));

        g.MapPost("/{id}/quick-start", async (string id, QuickStartBody body, DeviceManager dm, CloudSchemeStore cs) =>
        {
            if (!string.IsNullOrEmpty(body.SchemeId))
            {
                var s = cs.FindById(id, body.SchemeId);
                return Results.Json(s is null
                    ? new CommandResult(false, "scheme profile not found — refresh the picker")
                    : await dm.StartScheme(id, s));
            }
            var byName = cs.Find(id, body.Profile ?? "");
            if (byName is not null) return Results.Json(await dm.StartScheme(id, byName));
            return Enum.TryParse<QuickProfile>(body.Profile, ignoreCase: true, out var p)
                ? Results.Json(await dm.QuickStart(id, p))
                : Results.Json(new CommandResult(false, $"unknown profile '{body.Profile}'"));
        });

        // quick-start picker: cloud-synced custom profiles first (shared with the vendor app),
        // then the standard presets (QuickClean/Smart omitted — these robots reject them with -2 UNSUPPORTED)
        g.MapGet("/{id}/quick-profiles", async (string id, DeviceManager dm, CloudSchemeStore cs) =>
        {
            var dev = dm.Device(id);
            if (dev is null) return NotFoundError(id);
            try { await cs.RefreshAsync(dev.DeviceId, dev.ProductId); } catch { /* keep last known list */ }
            int roomCount = dm.Rooms(id).Count;
            return Results.Json(
                cs.Get(id).Select(p =>
                {
                    var first = p.Items.FirstOrDefault();
                    var rooms = p.Items.Where(i => i.ZoneType == 1).Select(i => (int)i.ZoneId).ToList();
                    return (object)new
                    {
                        kind = "cloud", id = p.Id, name = p.Name, summary = p.Summary,
                        mode = first?.Mode.ToString() ?? "",
                        whole = roomCount > 0 && rooms.Count == roomCount,
                        rooms, fanLevel = first?.FanLevel.ToString() ?? "",
                        mopHumidity = first?.MopHumidity.ToString() ?? "",
                        times = p.Items.Select(i => Math.Max(i.SweepTime, Math.Max(i.MopTime, i.SyncTime)))
                                 .DefaultIfEmpty(1).Max(),
                    };
                })
                .Concat(StandardProfiles.Select(sp => (object)new { kind = "standard", profile = sp.Profile, name = sp.Label }))
                .ToList());
        });

        g.MapGet("/{id}/custom-profiles", (string id, DeviceManager dm, CloudSchemeStore cs) =>
            dm.Device(id) is null ? NotFoundError(id) : Results.Json(cs.Get(id)));

        // full-fidelity profile detail for the editor: ordered steps with per-step strategy + zone bounds
        g.MapGet("/{id}/custom-profiles/{pid}", (string id, string pid, DeviceManager dm, CloudSchemeStore cs) =>
        {
            if (dm.Device(id) is null) return NotFoundError(id);
            var p = cs.FindById(id, pid);
            if (p is null) return Results.Json(new { error = "profile not found" }, statusCode: 404);
            return Results.Json(new
            {
                name = p.Name,
                items = p.Items.OrderBy(i => i.Order).Select((it, i) => new
                {
                    zoneType = it.ZoneType,
                    zoneId = it.ZoneId.ToString(),
                    roomName = it.ZoneType == 1 ? dm.Rooms(id).FirstOrDefault(r => r.Id == it.ZoneId)?.Name : null,
                    mode = it.Mode.ToString(),
                    fanLevel = it.FanLevel.ToString(),
                    mopHumidity = it.MopHumidity.ToString(),
                    times = Math.Max(it.SweepTime, Math.Max(it.MopTime, it.SyncTime)),
                    smart = it.Smart,
                    order = i + 1,
                    selectionBounds = it.ZoneType == 2 && it.Selection.Count > 0
                        ? it.Selection.Select(pt => new { x = pt.X, y = pt.Y }).ToList() : null,
                }),
            });
        });

        g.MapPost("/{id}/custom-profiles", async (string id, CustomProfileDto body, DeviceManager dm, CloudSchemeStore cs) =>
        {
            if (dm.Device(id) is null) return NotFoundError(id);
            var (ok, error) = await cs.Create(id, body);
            return Results.Json(ok ? new { ok = true, profiles = cs.Get(id) } : new { ok = false, error });
        });

        g.MapPut("/{id}/custom-profiles/{pid}", async (string id, string pid, CustomProfileDto body, DeviceManager dm, CloudSchemeStore cs) =>
        {
            var (ok, error) = await cs.Update(id, pid, body);
            return Results.Json(ok ? new { ok = true } : new { ok = false, error });
        });

        g.MapDelete("/{id}/custom-profiles/{pid}", async (string id, string pid, DeviceManager dm, CloudSchemeStore cs) =>
        {
            var (ok, error) = await cs.Delete(id, pid);
            return Results.Json(ok ? new { ok = true } : new { ok = false, error });
        });

        g.MapPost("/{id}/easy-clean", (string id, DeviceManager dm) => Json(dm.EasyClean(id)));
        g.MapPost("/{id}/pause", (string id, DeviceManager dm) => Json(dm.Pause(id)));
        g.MapPost("/{id}/resume", (string id, DeviceManager dm) => Json(dm.Resume(id)));
        g.MapPost("/{id}/stop", (string id, DeviceManager dm) => Json(dm.Stop(id)));
        g.MapPost("/{id}/return-dock", (string id, DeviceManager dm) => Json(dm.ReturnDock(id)));
        g.MapPost("/{id}/wash-mop", (string id, DeviceManager dm) => Json(dm.WashMop(id)));
        g.MapPost("/{id}/dry-mop", (string id, DeviceManager dm) => Json(dm.DryMop(id)));
        g.MapPost("/{id}/wash-dry-mop", (string id, DeviceManager dm) => Json(dm.WashDryMop(id)));
        g.MapPost("/{id}/dust-gather", (string id, DeviceManager dm) => Json(dm.DustGather(id)));

        // Debug probe: send arbitrary MQTT cmd with raw body, get raw response hex back.
        g.MapPost("/{id}/raw-cmd", async (string id, RawCmdBody body, DeviceManager dm) =>
        {
            if (string.IsNullOrWhiteSpace(body.Cmd)) return Results.Json(new { ok = false, error = "cmd required" });
            byte[] payload;
            try { payload = string.IsNullOrEmpty(body.HexBody) ? [] : Convert.FromHexString(body.HexBody); }
            catch (Exception e) { return Results.Json(new { ok = false, error = "bad hexBody: " + e.Message }); }
            var t = TimeSpan.FromSeconds(Math.Clamp(body.TimeoutS <= 0 ? 10 : body.TimeoutS, 1, 60));
            var (ok, error, resp) = await dm.RawCmd(id, body.Cmd, payload, t);
            return Results.Json(new { ok, error, respHex = Convert.ToHexString(resp), respLen = resp.Length });
        });

        g.MapPut("/{id}/fan-level", async (string id, LevelBody body, DeviceManager dm) =>
            Enum.TryParse<FanLevel>(body.Level, ignoreCase: true, out var lv) && lv != FanLevel.Unspecified
                ? Results.Json(await dm.SetFanLevel(id, lv))
                : Results.Json(new CommandResult(false, "level must be Mute|Normal|Strong|Deep|Super")));

        g.MapPut("/{id}/mop-humidity", async (string id, LevelBody body, DeviceManager dm) =>
            Enum.TryParse<MopHumidity>(body.Level, ignoreCase: true, out var h) && h != MopHumidity.Unspecified
                ? Results.Json(await dm.SetMopHumidity(id, h))
                : Results.Json(new CommandResult(false, "level must be Dry|Normal|Wet")));

        // ---- map / rooms ----

        g.MapGet("/{id}/map", async (string id, HttpContext ctx, DeviceManager dm) =>
        {
            var force = ctx.Request.Query["force"] == "1";
            var raw = ctx.Request.Query["raw"] == "1";
            var m = await dm.GetMap(id, force);
            if (m is null) return NotFoundError(id);
            if (raw) return Results.Json(m);
            var node = JsonSerializer.SerializeToNode(m, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
            node.Remove("rawB64");
            return Results.Json(node);
        });

        // raw serialized map protobuf bytes (MapDto.RawB64 is [JsonIgnore], so fetch bytes here)
        g.MapGet("/{id}/map/raw", async (string id, DeviceManager dm) =>
        {
            var m = await dm.GetMap(id, force: false);
            return m is null || string.IsNullOrEmpty(m.RawB64)
                ? Results.Json(new { error = "no raw map — fetch /api/devices/{id}/map first" }, statusCode: 409)
                : Results.Bytes(Convert.FromBase64String(m.RawB64), "application/octet-stream");
        });

        g.MapGet("/{id}/rooms", (string id, DeviceManager dm) =>
            dm.Device(id) is null ? NotFoundError(id) : Results.Json(dm.Rooms(id)));

        g.MapGet("/{id}/map.png", async (string id, HttpContext ctx, DeviceManager dm) =>
        {
            if (dm.Device(id) is null) return NotFoundError(id);
            int scale = int.TryParse(ctx.Request.Query["scale"], out var sc) ? Math.Clamp(sc, 1, 4) : 1;
            var png = await dm.RenderMapPngAsync(id, scale);
            return png is null
                ? Results.Json(new { error = "no map grid available — fetch /map first" }, statusCode: 409)
                : Results.Bytes(png, "image/png");
        });

        // geometry for the frontend vector overlay (path + pose in world meters)
        g.MapGet("/{id}/map/meta", async (string id, DeviceManager dm) =>
        {
            if (dm.Device(id) is null) return NotFoundError(id);
            var m = await dm.GetMap(id, force: false);
            if (m is null || m.Width <= 0 || m.Height <= 0)
                return Results.Json(new { error = "no map — fetch /api/devices/{id}/map first" }, statusCode: 409);
            var pose = dm.Pose(id) ?? m.RobotPose;
            return Results.Json(new
            {
                width = m.Width,
                height = m.Height,
                resolutionMm = m.ResolutionMm,
                border = new { left = m.Border?.Left ?? 0, bottom = m.Border?.Bottom ?? 0, top = m.Border?.Top ?? 0, right = m.Border?.Right ?? 0 },
                rotateAngle = m.RotateAngle,
                origin = m.Origin is null ? null : new { x = m.Origin.X, y = m.Origin.Y, theta = m.Origin.Theta },
                station = m.Station is null ? null : new[] { m.Station.X, m.Station.Y },
                pose = pose is null ? null : new { x = pose.X, y = pose.Y, theta = pose.Theta },
                path = dm.Path(id).Select(p => float.IsNaN(p.X) || float.IsNaN(p.Y)
                    ? (double?[])null : new double?[] { p.X, p.Y }).ToList(), // null = path discontinuity
            });
        });

        // ---- cloud REST passthrough ----

        static async Task<IResult> Passthrough(Func<NarwalCloudClient, string, string, CancellationToken, Task<JsonNode>> call,
            string id, DeviceManager dm, CancellationToken ct)
        {
            var d = dm.Device(id);
            if (d is null) return NotFoundError(id);
            try { return Results.Json(await call(dm.Cloud, d.DeviceId, d.ProductId, ct)); }
            catch (Exception e) { return Results.Json(new { error = e.Message }); }
        }

        g.MapGet("/{id}/settings", (string id, DeviceManager dm, CancellationToken ct) =>
            Passthrough((c, did, pid, t) => c.GetShadowAsync(did, pid, t), id, dm, ct));

        g.MapGet("/{id}/schedules", async (string id, DeviceManager dm, CancellationToken ct) =>
        {
            var d = dm.Device(id);
            if (d is null) return NotFoundError(id);
            try
            {
                // GetShadowAsync already unwraps "result"; schedules live as a UUID-keyed map
                // under state.reported (metadata.reported holds timestamps only).
                var shadow = await dm.Cloud.GetShadowAsync(d.DeviceId, d.ProductId, ct);
                var map = shadow?["state"]?["reported"]?["scheduled_cleaning_tasks"] as JsonObject
                          ?? shadow?["state"]?["desired"]?["scheduled_cleaning_tasks"] as JsonObject;
                var list = new JsonArray();
                if (map is not null)
                    foreach (var (key, entry) in map)
                    {
                        if (entry is not JsonObject e) continue;
                        var task = e["task"] as JsonObject;
                        string? name = null;
                        try
                        {
                            var extra = JsonNode.Parse(task?["extra"]?.GetValue<string>() ?? "{}");
                            name = extra?["task"]?["sweeper_scheme_task"]?["taskName"]?.GetValue<string>();
                        }
                        catch { /* extra shape varies; name stays null */ }
                        var zones = new JsonArray();
                        foreach (var it in (task?["items"] as JsonArray) ?? new JsonArray())
                        {
                            var z = it?["zone"]; var p = it?["param"];
                            zones.Add(new JsonObject
                            {
                                ["zoneId"] = Cl(z?["zone_id"]), ["zoneType"] = z?["zone_type"]?.GetValue<string>(),
                                ["mode"] = p?["mode"]?.GetValue<string>(), ["fanLevel"] = p?["fan_level"]?.GetValue<string>(),
                                ["mopHumidity"] = p?["mop_humidity"]?.GetValue<string>(),
                                ["times"] = Cl(p?["sweep_mop_sync_time"] ?? p?["sweep_time"]),
                                ["smart"] = Cl(p?["enable_smart_mode"]),
                            });
                        }
                        list.Add(new JsonObject
                        {
                            ["id"] = key, ["cron"] = Cl(e["cron"]), ["enable"] = Cl(e["enable"]),
                            ["triggerType"] = Cl(e["trigger_type"]), ["disabledCron"] = Cl(e["disabled_cron"]),
                            ["enabledCron"] = Cl(e["enabled_cron"]), ["name"] = name,
                            ["excludedRoomIds"] = Cl(task?["excluded_room_ids"]), ["zones"] = zones,
                        });
                    }
                return Results.Json((JsonNode)list);
            }
            catch (Exception e) { return Results.Json(new { error = e.Message }); }
        });

        g.MapPost("/{id}/schedules/{uuid}/toggle", async (string id, string uuid, DeviceManager dm, CancellationToken ct) =>
        {
            var d = dm.Device(id);
            if (d is null) return NotFoundError(id);
            try
            {
                var shadow = await dm.Cloud.GetShadowAsync(d.DeviceId, d.ProductId, ct);
                if (SchedMap(shadow)?[uuid] is not JsonObject cur)
                    return Results.Json(new JsonObject { ["ok"] = false, ["error"] = "schedule not found" });
                var entry = (JsonObject)cur.DeepClone();
                bool now = true;
                try { now = entry["enable"]?.GetValue<bool>() ?? true; } catch { }
                bool next = !now;
                entry["enable"] = next;
                // Partial shadow-desired write — same call the vendor app uses for its toggle.
                await dm.Cloud.TimingTaskAdditionalAsync(new JsonObject
                {
                    ["deviceId"] = d.DeviceId, ["productId"] = d.ProductId,
                    ["scheduled_cleaning_tasks"] = new JsonObject { [uuid] = entry },
                }, ct);
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(1000, ct);
                    var sh2 = await dm.Cloud.GetShadowAsync(d.DeviceId, d.ProductId, ct);
                    bool got;
                    try { got = SchedMap(sh2)?[uuid]?["enable"]?.GetValue<bool>() ?? !next; } catch { got = !next; }
                    if (got == next) return Results.Json(new JsonObject { ["ok"] = true, ["enable"] = next });
                }
                return Results.Json(new JsonObject { ["ok"] = false, ["error"] = "device did not confirm the change" });
            }
            catch (Exception e) { return Results.Json(new JsonObject { ["ok"] = false, ["error"] = e.Message }); }
        });

        g.MapPost("/{id}/schedules/{uuid}/run-now", async (string id, string uuid, DeviceManager dm, CancellationToken ct) =>
        {
            var d = dm.Device(id);
            if (d is null) return NotFoundError(id);
            try
            {
                // Replay the schedule's task spec once: items[] carry per-room mode/fan/mop/passes,
                // identical in shape to a scheme/quick task — no saving, just start as a new job.
                var shadow = await dm.Cloud.GetShadowAsync(d.DeviceId, d.ProductId, ct);
                if (SchedMap(shadow)?[uuid] is not JsonObject e)
                    return Results.Json(new JsonObject { ["ok"] = false, ["error"] = "schedule not found" });
                var task = e["task"] as JsonObject;
                uint mapId = (uint)Sc(task?["map_id"]);
                var items = new List<DeviceManager.SchedItem>();
                foreach (var it in (task?["items"] as JsonArray) ?? new JsonArray())
                {
                    var z = it?["zone"]; var p = it?["param"];
                    if (z is null || p is null) continue;
                    var mode = ModeOf(SStr(p["mode"]));
                    int times = mode switch
                    {
                        CleanMode.Sweep => (int)Sc(p["sweep_time"]),
                        CleanMode.Mop => (int)Sc(p["mop_time"]),
                        CleanMode.Sync => (int)Sc(p["sweep_mop_sync_time"]),
                        CleanMode.SweepThenMop => (int)Sc(p["sweep_time"]),
                        _ => 1,
                    };
                    items.Add(new DeviceManager.SchedItem(
                        SStr(z["zone_type"]) == "ZONE_TYPE_ZONE" ? 2 : 1,
                        (int)Sc(z["zone_id"]), mode, FanOf(SStr(p["fan_level"])), HumOf(SStr(p["mop_humidity"])),
                        Math.Clamp(times < 1 ? 1 : times, 1, 3)));
                }
                var r = await dm.StartScheduleTask(id, mapId, items);
                return Results.Json(new JsonObject { ["ok"] = r.Ok, ["error"] = r.Error });
            }
            catch (Exception ex) { return Results.Json(new JsonObject { ["ok"] = false, ["error"] = ex.Message }); }
        });

        g.MapGet("/{id}/consumables", (string id, DeviceManager dm, CancellationToken ct) =>
            Passthrough((c, did, pid, t) => c.GetConsumablesAsync(did, pid, t), id, dm, ct));

        g.MapGet("/{id}/history", (string id, HttpContext ctx, DeviceManager dm, CancellationToken ct) =>
        {
            int page = int.TryParse(ctx.Request.Query["page"], out var p) ? p : 1;
            int size = int.TryParse(ctx.Request.Query["size"], out var s) ? Math.Clamp(s, 1, 100) : 20;
            return Passthrough((c, did, pid, t) => c.GetHistoryAsync(did, pid, page, size, t), id, dm, ct);
        });

        g.MapGet("/{id}/stats", (string id, DeviceManager dm, CancellationToken ct) =>
            Passthrough((c, did, pid, t) => c.GetStatsAsync(did, pid, t), id, dm, ct));
    }

    static IResult NotFoundError(string id) => Results.Json(new { error = $"unknown device {id}" }, statusCode: 404);

    /// <summary>Detach a node from its source JsonDocument (adding an already-parented node throws).</summary>
    static JsonNode? Cl(JsonNode? n) => n?.DeepClone();
    static IResult Json(Task<CommandResult> t) => Results.Json(t.Result);

    static JsonObject? SchedMap(JsonNode? shadow) =>
        shadow?["state"]?["reported"]?["scheduled_cleaning_tasks"] as JsonObject
        ?? shadow?["state"]?["desired"]?["scheduled_cleaning_tasks"] as JsonObject;

    static long Sc(JsonNode? n)
    {
        if (n is null) return 0;
        try { return n.GetValue<long>(); } catch { }
        try { return double.TryParse(n.GetValue<string>(), out var v) ? (long)v : 0; } catch { }
        try { return (long)n.GetValue<double>(); } catch { }
        return 0;
    }

    static string? SStr(JsonNode? n) { try { return n?.GetValue<string>(); } catch { return null; } }

    static CleanMode ModeOf(string? s) => s switch
    {
        "CLEAN_MODE_SMART" => CleanMode.Smart, "CLEAN_MODE_MOP" => CleanMode.Mop,
        "CLEAN_MODE_SWEEP_AND_MOP" or "CLEAN_MODE_SYNC" => CleanMode.Sync,
        "CLEAN_MODE_SWEEP_THEN_MOP" => CleanMode.SweepThenMop, _ => CleanMode.Sweep,
    };
    static FanLevel FanOf(string? s) => s switch
    {
        "FAN_LEVEL_MUTE" => FanLevel.Mute, "FAN_LEVEL_STRONG" => FanLevel.Strong,
        "FAN_LEVEL_DEEP" => FanLevel.Deep, "FAN_LEVEL_SUPER" => FanLevel.Super, _ => FanLevel.Normal,
    };
    static MopHumidity HumOf(string? s) => s switch
    {
        "MOP_HUMIDITY_DRY" => MopHumidity.Dry, "MOP_HUMIDITY_WET" => MopHumidity.Wet, _ => MopHumidity.Normal,
    };

    /// <summary>Standard quick presets — keep in sync with HaMqttBridge.QuickLabels.</summary>
    public static readonly (string Profile, string Label)[] StandardProfiles =
    [
        ("Vacuum", "Vacuum Only"), ("Mop", "Mop Only"), ("Sync", "Sweep & Mop"), ("SweepThenMop", "Sweep Then Mop"),
    ];

    public record QuickStartBody(string? Profile, string? SchemeId);
    public record LevelBody(string Level);
    public record RawCmdBody(string Cmd, string? HexBody, int TimeoutS);
}
