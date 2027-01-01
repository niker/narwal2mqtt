using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace NarwalServer.Services;

/// <summary>Home Assistant MQTT discovery bridge: publishes configs/states for each Narwal device
/// and routes HA commands back through the DeviceManager (cloud MQTT).</summary>
public class HaMqttBridge : IHostedService
{
    const string AvailabilityTopic = "narwal/availability";
    static readonly string[] FanSpeeds = ["Mute", "Normal", "Strong", "Deep", "Super"];
    static readonly string[] QuickLabels = ["Vacuum Only", "Mop Only", "Sweep & Mop", "Sweep Then Mop"];
    static readonly string[] CleanModeLabels = ["Vacuum", "Mop", "Vacuum & Mop", "Vacuum then Mop"];
    static readonly (string Key, string Name)[] Buttons =
    [
        ("wash_mop", "Wash Mop"), ("dry_mop", "Dry Mop"),
        ("wash_and_dry_mop", "Wash & Dry Mop"), ("dust_gathering", "Dust Gathering"),
    ];

    static readonly Dictionary<int, string> WaterTankText = new() { [1] = "Normal", [2] = "Empty", [3] = "Not installed", [4] = "Abnormal" };
    static readonly Dictionary<int, string> DirtyTankText = new() { [1] = "Normal", [2] = "Full or missing", [3] = "Abnormal" };
    static readonly Dictionary<int, string> DetergentText = new() { [1] = "Installed", [2] = "Not installed", [3] = "Empty", [4] = "Running low", [5] = "Not in use" };
    static readonly Dictionary<int, string> DustBoxText = new() { [1] = "Normal", [2] = "Not installed", [3] = "Abnormal", [4] = "Suggest cleaning" };
    static readonly Dictionary<int, string> DustBagText = new() { [1] = "Normal", [2] = "Not installed", [3] = "Abnormal", [4] = "Suggest replacing" };

    static readonly Dictionary<TaskType, string> TaskText = new()
    {
        [TaskType.Idle] = "Idle", [TaskType.Sweep] = "Vacuuming", [TaskType.Mop] = "Mopping",
        [TaskType.SweepThenMop] = "Vacuum then Mop", [TaskType.SweepAndMop] = "Vacuum and Mop",
        [TaskType.SmartClean] = "Smart Cleaning", [TaskType.BuildMap] = "Mapping",
        [TaskType.Parking] = "Docking", [TaskType.Departure] = "Leaving dock",
        [TaskType.Recall] = "Returning to dock", [TaskType.NetConfig] = "Network setup",
        [TaskType.Upgrade] = "Updating", [TaskType.Relocalization] = "Relocalizing",
        [TaskType.WashAndDryMop] = "Washing & drying mop", [TaskType.Pairing] = "Pairing",
        [TaskType.UpdateMap] = "Updating map", [TaskType.CompositeClean] = "Composite cleaning",
        [TaskType.DustGathering] = "Emptying dustbin", [TaskType.DryStationBag] = "Drying dust bag",
        [TaskType.Telecontrol] = "Remote control", [TaskType.MaintainFloor] = "Maintaining floor",
        [TaskType.WaitingCommand] = "Waiting for command",
    };

    readonly DeviceManager dm;
    readonly CloudSchemeStore cs;
    readonly IConfiguration cfg;
    readonly ILogger<HaMqttBridge> log;
    readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    readonly ConcurrentDictionary<string, string> lastStr = new();
    readonly ConcurrentDictionary<string, CleanMode> cleanModes = new(); // per-device default mode for start / room cleans
    readonly ConcurrentDictionary<string, byte[]> lastPng = new();
    readonly ConcurrentDictionary<string, string> roomOptions = new();
    TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationTokenSource cts = new();
    volatile bool ready;

    static readonly JsonSerializerOptions CfgJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public HaMqttBridge(DeviceManager dm, CloudSchemeStore cs, IConfiguration cfg, ILogger<HaMqttBridge> log)
    {
        this.dm = dm; this.cs = cs; this.cfg = cfg; this.log = log;
        dm.FleetEvent += OnFleetEvent;
        cs.Changed += () => { if (ready && client.IsConnected) PublishAllDeviceConfigs(); };

        client.ConnectedAsync += e =>
        {
            log.LogInformation("HA MQTT connected to {H}:{P}", Host, Port);
            _ = OnConnectedAsync();
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += e =>
        {
            ready = false;
            log.LogWarning("HA MQTT disconnected: {R}", e.ReasonString ?? e.Reason.ToString());
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += OnCommandAsync;
    }

    string Host => cfg["Narwal:HaMqtt:Host"] ?? "127.0.0.1";
    int Port => int.TryParse(cfg["Narwal:HaMqtt:Port"], out var p) ? p : 1883;
    string Prefix => cfg["Narwal:HaMqtt:Prefix"] ?? "homeassistant";

    // ---- lifecycle ----

    public Task StartAsync(CancellationToken ct)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => RunLoop(cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        cts.Cancel();
        try
        {
            if (client.IsConnected)
            {
                await PubAsync(AvailabilityTopic, "offline", true);
                await client.DisconnectAsync();
            }
        }
        catch { }
    }

    async Task RunLoop(CancellationToken ct)
    {
        int backoff = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var options = new MqttClientOptionsBuilder()
                    .WithProtocolVersion(MqttProtocolVersion.V311)
                    .WithTcpServer(Host, Port)
                    .WithClientId($"narwal-web-{Guid.NewGuid():N}")
                    .WithCredentials(cfg["Narwal:HaMqtt:User"], cfg["Narwal:HaMqtt:Password"])
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
                    .WithCleanSession(true)
                    .WithWillTopic(AvailabilityTopic)
                    .WithWillPayload("offline")
                    .WithWillRetain(true)
                    .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build();

                await client.ConnectAsync(options, ct);
                log.LogInformation("HA MQTT broker up, starting image loop");
                backoff = 1;
                var img = ImageLoopAsync(ct);
                await disconnected.Task.WaitAsync(ct);
                await img;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                log.LogWarning("HA MQTT connect loop: {E}", e.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); } catch { break; }
                backoff = Math.Min(backoff * 2, 30);
            }
        }
    }

    async Task OnConnectedAsync()
    {
        try
        {
            await Task.Delay(300); // let the connect pump settle (same trick as cloud bridge)
            await PubAsync(AvailabilityTopic, "online", true);
            await client.SubscribeAsync("narwal/#", MqttQualityOfServiceLevel.AtLeastOnce);
            lastStr.Clear();
            ready = true;
            // device list may still be loading at connect time — wait for it so the
            // full config set is published even if the "devices" FleetEvent already fired.
            for (int i = 0; i < 100 && dm.Devices.Count == 0; i++) await Task.Delay(300, cts.Token);
            PublishAllDeviceConfigs();
            log.LogInformation("HA MQTT discovery configs published for {N} device(s)", dm.Devices.Count);
        }
        catch (Exception e) { log.LogWarning("HA MQTT connect setup failed: {E}", e.Message); }
    }

    // ---- map image loop (1s while cleaning / 5s idle, publish only on change) ----

    async Task ImageLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && client.IsConnected)
        {
            try
            {
                foreach (var d in dm.Devices)
                {
                    var png = await dm.RenderMapPngAsync(d.DeviceId, 2);
                    if (png is null || png.Length == 0) continue;
                    var topic = $"narwal/{d.DeviceId}/map/image";
                    var prev = lastPng.GetValueOrDefault(topic);
                    if (prev is not null && prev.Length == png.Length && prev.AsSpan().SequenceEqual(png)) continue;
                    lastPng[topic] = png;
                    await PubBytesAsync(topic, png, retain: true, qos: MqttQualityOfServiceLevel.AtMostOnce);
                }
            }
            catch (Exception e) { log.LogDebug("HA image loop: {E}", e.Message); }
            var cleaning = dm.Devices.Any(x => DeviceManager.IsCleaning(dm.State(x.DeviceId)));
            try { await Task.Delay(TimeSpan.FromSeconds(cleaning ? 1 : 5), ct); } catch { break; }
        }
    }

    // ---- discovery configs ----

    void PublishAllDeviceConfigs()
    {
        foreach (var d in dm.Devices)
            try { PublishDeviceConfigs(d); }
            catch (Exception e) { log.LogWarning("HA config {D}: {E}", d.Name, e.Message); }
    }

    object DeviceBlock(DeviceDto d) => new Dictionary<string, object>
    {
        ["identifiers"] = new[] { "narwal-" + d.DeviceId },
        ["name"] = d.Name,
        ["model"] = d.ProductModel ?? "Narwal robot vacuum",
        ["manufacturer"] = "Narwal",
        ["sw_version"] = d.FirmwareVersion!,
    };

    string Short(DeviceDto d) => d.DeviceId[..8];

    void Cfg(string platform, string objId, Dictionary<string, object> body)
    {
        var topic = $"{Prefix}/{platform}/narwal_{objId}/config";
        var payload = JsonSerializer.Serialize(body, CfgJson);
        _ = PubAsync(topic, payload, retain: true);
    }

    void PublishDeviceConfigs(DeviceDto d)
    {
        var s = Short(d);
        var b = $"narwal/{d.DeviceId}";

        Dictionary<string, object> Base(string unique, string name) => new()
        {
            ["unique_id"] = $"narwal_{d.DeviceId}_{unique}",
            ["name"] = name,
            ["availability_topic"] = AvailabilityTopic,
            ["device"] = DeviceBlock(d),
        };

        // vacuum
        var vac = Base(s, "vacuum");
        // Unlike other platforms, the MQTT vacuum integration falls back to the
        // hard-coded name "MQTT State Vacuum" when discovery omits `name`, which
        // bakes into the entity id (vacuum.<dev>_mqtt_state_vacuum, sticky).
        // An explicit short name yields vacuum.<dev>_vacuum. Verified on HA 2026.12.
        vac["name"] = "Vacuum";
        vac["state_topic"] = $"{b}/vacuum/state";
        vac["command_topic"] = $"{b}/vacuum/set";
        vac["value_template"] = "{{ value_json.state }}";
        vac["fan_speed_template"] = "{{ value_json.fan_speed }}";
        vac["battery_level_template"] = "{{ value_json.battery_level }}";
        vac["supported_features"] = new[] { "start", "pause", "stop", "return_home", "fan_speed", "send_command" };
        vac["fan_speed_list"] = FanSpeeds;
        Cfg("vacuum", s, vac);

        // selects: quick profile / rooms / mop humidity
        var q = Base($"{s}_quick_profile", "Quick profile");
        q["state_topic"] = $"{b}/select/quick/state";
        q["command_topic"] = $"{b}/select/quick/set";
        q["options"] = new[] { "\u2014" }
            .Concat(cs.Get(d.DeviceId).Select(p => p.Name))
            .Concat(QuickLabels).ToArray();
        Cfg("select", $"{s}_quick_profile", q);
        PubChanged($"{b}/select/quick/state", "\u2014");

        PublishRoomSelect(d, b);

        var mh = Base($"{s}_mop_humidity", "Mop humidity");
        mh["state_topic"] = $"{b}/select/mop/state";
        mh["command_topic"] = $"{b}/select/mop/set";
        mh["options"] = new[] { "Dry", "Normal", "Wet" };
        Cfg("select", $"{s}_mop_humidity", mh);

        // default cleaning mode used by vacuum turn_on/start and room cleans
        var cm = Base($"{s}_clean_mode", "Clean mode");
        cm["state_topic"] = $"{b}/select/clean/state";
        cm["command_topic"] = $"{b}/select/clean/set";
        cm["options"] = CleanModeLabels;
        Cfg("select", $"{s}_clean_mode", cm);
        PubChanged($"{b}/select/clean/state", CleanModeLabel(DefaultMode(d.DeviceId)));

        // buttons
        foreach (var (key, name) in Buttons)
        {
            var btn = Base($"{s}_{key}", name);
            btn["command_topic"] = $"{b}/button/{key}/set";
            btn["payload_press"] = "PRESS";
            Cfg("button", $"{s}_{key}", btn);
        }

        // sensors — rarely-changing (enabled by default)
        Sensor(d, "battery", "Battery", "%", "battery", true, null);
        Sensor(d, "status", "Status", null, null, true, null);
        Sensor(d, "error", "Error", null, null, true, null);
        Sensor(d, "clean_water_tank", "Clean water tank", null, null, true, null);
        Sensor(d, "dirty_water_tank", "Dirty water tank", null, null, true, null);
        Sensor(d, "detergent", "Detergent", null, null, true, null);
        Sensor(d, "dust_box", "Dust box", null, null, true, null);
        Sensor(d, "dust_bag", "Dust bag", null, null, true, null);
        // sensors — ~1 Hz chatty (disabled by default per requirement)
        Sensor(d, "cleaning_progress", "Cleaning progress", "%", null, false, "measurement");
        Sensor(d, "cleaned_area", "Cleaned area", "m²", "area", false, "measurement");
        Sensor(d, "elapsed_s", "Cleaning elapsed", "s", "duration", false, "measurement");
        Sensor(d, "remaining_min", "Cleaning remaining", "min", "duration", false, null);

        // unified water/tank attention latch (ON = problem present)
        var tanks = new Dictionary<string, object>
        {
            ["unique_id"] = $"narwal_{d.DeviceId}_tanks_attention",
            ["name"] = "Tanks attention",
            ["state_topic"] = $"narwal/{d.DeviceId}/binary_sensor/tanks_attention/state",
            ["availability_topic"] = AvailabilityTopic,
            ["device_class"] = "problem",
            ["payload_on"] = "ON",
            ["payload_off"] = "OFF",
            ["device"] = DeviceBlock(d),
        };
        Cfg("binary_sensor", $"{s}_tanks_attention", tanks);

        // map image entity
        var img = Base($"{s}_map", "Map");
        img["image_topic"] = $"{b}/map/image";
        img["image_encoding"] = "raw";
        img["content_type"] = "image/png";
        Cfg("image", $"{s}_map", img);
    }

    void PublishRoomSelect(DeviceDto d, string b)
    {
        var s = Short(d);
        var rooms = dm.Rooms(d.DeviceId);
        var names = rooms.Select(r => r.Name).ToList();
        var sig = string.Join("|", names);
        var prevSig = roomOptions.GetValueOrDefault(d.DeviceId);
        if (prevSig == sig && names.Count > 0) return; // unchanged
        if (names.Count == 0) return;                   // nothing to publish yet
        roomOptions[d.DeviceId] = sig;

        var sel = new Dictionary<string, object>
        {
            ["unique_id"] = $"narwal_{d.DeviceId}_rooms",
            ["name"] = "Rooms",
            ["availability_topic"] = AvailabilityTopic,
            ["device"] = DeviceBlock(d),
            ["state_topic"] = $"{b}/select/room/state",
            ["command_topic"] = $"{b}/select/room/set",
            ["options"] = names.Prepend("\u2014").ToList(),
        };
        Cfg("select", $"{s}_rooms", sel);
        PubChanged($"{b}/select/room/state", "\u2014");
        log.LogInformation("HA MQTT room select {D}: {N} room(s)", d.Name, names.Count);
    }

    void Sensor(DeviceDto d, string key, string name, string? unit, string? deviceClass, bool enabled, string? stateClass)
    {
        var s = Short(d);
        var cfgd = new Dictionary<string, object>
        {
            ["unique_id"] = $"narwal_{d.DeviceId}_{key}",
            ["name"] = name,
            ["state_topic"] = $"narwal/{d.DeviceId}/sensor/{key}/state",
            ["availability_topic"] = AvailabilityTopic,
            ["device"] = DeviceBlock(d),
        };
        if (unit is not null) cfgd["unit_of_measurement"] = unit;
        if (deviceClass is not null) cfgd["device_class"] = deviceClass;
        if (stateClass is not null) cfgd["state_class"] = stateClass;
        if (!enabled) cfgd["enabled_by_default"] = false;
        Cfg("sensor", $"{s}_{key}", cfgd);
    }

    // ---- state publishing ----

    void OnFleetEvent(string evt, object payload)
    {
        try
        {
            var idx = evt.LastIndexOf(':');
            if (idx <= 0) return;
            var name = evt[..idx];
            var id = evt[(idx + 1)..];
            switch (name)
            {
                case "state" or "working" or "pose":
                    if (ready) PublishDeviceState(id);
                    break;
                case "map":
                    if (ready)
                    {
                        var d = dm.Device(id);
                        if (d is not null) PublishRoomSelect(d, $"narwal/{id}");
                    }
                    break;
                case "devices":
                    if (ready) Task.Run(PublishAllDeviceConfigs);
                    break;
            }
        }
        catch (Exception e) { log.LogDebug("HA fleet event {E}: {M}", evt, e.Message); }
    }

    void PublishDeviceState(string id)
    {
        var st = dm.State(id);
        if (st is null) return;
        var b = $"narwal/{id}";
        lock (st)
        {
            var vac = new Dictionary<string, object>
            {
                ["state"] = HaVacuumState(st),
                ["fan_speed"] = st.FanLevel is null ? "" : st.FanLevel.ToString()!,
                ["battery_level"] = (int)Math.Round(st.Battery),
            };
            PubChanged($"{b}/vacuum/state", JsonSerializer.Serialize(vac));

            var status = TaskText.GetValueOrDefault(st.Task, st.Task.ToString());
            if (st.Paused) status += " (paused)";
            PubChanged($"{b}/sensor/status/state", status);
            PubChanged($"{b}/sensor/battery/state", ((int)Math.Round(st.Battery)).ToString());
            PubChanged($"{b}/sensor/error/state",
                st.Errors.Count == 0 ? "None" : string.Join(", ", st.Errors.Select(e => e.Detail is null ? e.Code.ToString() : $"{e.Code}: {e.Detail}")));
            PubChanged($"{b}/sensor/clean_water_tank/state", WaterTankText.GetValueOrDefault(st.CleanWaterTank, "Unknown"));
            PubChanged($"{b}/sensor/dirty_water_tank/state", DirtyTankText.GetValueOrDefault(st.SewageTank, "Unknown"));
            PubChanged($"{b}/sensor/detergent/state", DetergentText.GetValueOrDefault(st.DetergentState, "Unknown"));
            PubChanged($"{b}/sensor/dust_box/state", DustBoxText.GetValueOrDefault(st.DustBoxState, "Unknown"));
            PubChanged($"{b}/sensor/dust_bag/state", DustBagText.GetValueOrDefault(st.DustBagState, "Unknown"));
            PubChanged($"{b}/binary_sensor/tanks_attention/state", dm.TanksAttention(id) ? "ON" : "OFF");

            if (st.Working is { } w)
            {
                PubChanged($"{b}/sensor/cleaning_progress/state", Math.Round(w.Progress).ToString());
                PubChanged($"{b}/sensor/cleaned_area/state", w.CoveredAreaM2.ToString("0.0"));
                PubChanged($"{b}/sensor/elapsed_s/state", w.TimeConsumingS.ToString());
                PubChanged($"{b}/sensor/remaining_min/state", Math.Round(w.RemainedTimeS / 60.0).ToString());
            }

            if (st.MopHumidity is { } hum and not MopHumidity.Unspecified)
                PubChanged($"{b}/select/mop/state", hum.ToString());
        }
    }

    static string HaVacuumState(DeviceStateDto st)
    {
        if (!st.Online) return "unknown";
        if (st.Paused) return "paused";
        var docked = st.StationContact is StationContact.Contacted or StationContact.Charging;
        return st.Task switch
        {
            TaskType.Sweep or TaskType.SmartClean or TaskType.SweepThenMop or TaskType.SweepAndMop
                or TaskType.CompositeClean or TaskType.Relocalization or TaskType.Telecontrol
                or TaskType.Departure => "cleaning",
            TaskType.Mop => "mopping",
            TaskType.BuildMap or TaskType.UpdateMap => "mapping",
            TaskType.Recall => "returning",
            TaskType.Parking => "docking",
            TaskType.WashAndDryMop or TaskType.DustGathering or TaskType.DryStationBag
                or TaskType.MaintainFloor => "docked",
            TaskType.Idle => docked ? "docked" : "idle",
            _ when st.Charging == ChargingStatus.Charging && docked => "docking",
            _ => "unknown",
        };
    }

    // ---- command routing (narwal/# subscriptions) ----

    async Task OnCommandAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        var topic = e.ApplicationMessage.Topic;
        if (!topic.StartsWith("narwal/") || topic.EndsWith("/state") || topic == AvailabilityTopic) return;
        var payload = e.ApplicationMessage.Payload.Length == 0 ? "" : System.Text.Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray()).Trim();
        var seg = topic.Split('/'); // narwal/<did>/<...>/set
        if (seg.Length < 4) return;
        var did = seg[1];
        var rest = string.Join('/', seg[2..]);
        log.LogInformation("HA cmd {T} = {P}", topic, payload.Length > 60 ? payload[..60] : payload);
        _ = Task.Run(async () =>
        {
            try { await HandleCommandAsync(did, rest, payload); }
            catch (Exception ex) { log.LogWarning("HA cmd {T}: {E}", topic, ex.Message); }
        });
    }

    async Task HandleCommandAsync(string did, string rest, string payload)
    {
        switch (rest)
        {
            case "vacuum/set":
                await HandleVacuumSet(did, payload);
                break;
            case "select/quick/set":
            {
                if (payload == "\u2014") return;
                var scheme = cs.Find(did, payload);
                if (scheme is not null)
                {
                    var cr = await dm.StartScheme(did, scheme);
                    if (cr.Ok) PubChanged($"narwal/{did}/select/quick/state", "\u2014");
                    else log.LogWarning("HA custom quick {D}: {E}", did[..8], cr.Error);
                    return;
                }
                var profile = payload switch
                {
                    "Vacuum Only" => QuickProfile.Vacuum,
                    "Mop Only" => QuickProfile.Mop,
                    "Sweep & Mop" => QuickProfile.Sync,
                    "Sweep Then Mop" => QuickProfile.SweepThenMop,
                    _ => (QuickProfile?)null,
                };
                if (profile is null) return;
                var r = await dm.QuickStart(did, profile.Value);
                if (r.Ok) PubChanged($"narwal/{did}/select/quick/state", "\u2014");
                else log.LogWarning("HA quick {D}: {E}", did[..8], r.Error);
                break;
            }
            case "select/clean/set":
            {
                var mode = ParseCleanMode(payload);
                if (mode is null) { log.LogWarning("HA clean mode {D}: unknown label {N}", did[..8], payload); return; }
                cleanModes[did] = mode.Value;
                PubChanged($"narwal/{did}/select/clean/state", payload);
                break;
            }
            case "select/room/set":
            {
                if (payload == "\u2014") return;
                var room = dm.Rooms(did).FirstOrDefault(r => r.Name == payload);
                if (room is null) { log.LogWarning("HA room {D}: unknown room {N}", did[..8], payload); return; }
                var r = await dm.StartClean(did, new StartCleanRequestDto
                {
                    Mode = DefaultMode(did),
                    Whole = false,
                    Rooms = [room.Id],
                    FanLevel = FanLevel.Normal,
                    MopHumidity = MopHumidity.Normal,
                });
                if (r.Ok) PubChanged($"narwal/{did}/select/room/state", "\u2014");
                else log.LogWarning("HA room clean {D}: {E}", did[..8], r.Error);
                break;
            }
            case "select/mop/set":
            {
                if (!Enum.TryParse<MopHumidity>(payload, out var hum)) return;
                var r = await dm.SetMopHumidity(did, hum);
                if (r.Ok) PubChanged($"narwal/{did}/select/mop/state", payload);
                break;
            }
            case "button/wash_mop/set": await Guarded(await dm.WashMop(did), "wash_mop", did); break;
            case "button/dry_mop/set": await Guarded(await dm.DryMop(did), "dry_mop", did); break;
            case "button/wash_and_dry_mop/set": await Guarded(await dm.WashDryMop(did), "wash_and_dry_mop", did); break;
            case "button/dust_gathering/set": await Guarded(await dm.DustGather(did), "dust_gathering", did); break;
        }
    }

    Task Guarded(CommandResult r, string what, string did)
    {
        if (!r.Ok) log.LogWarning("HA {W} {D}: {E}", what, did[..8], r.Error);
        return Task.CompletedTask;
    }

    CleanMode DefaultMode(string did) => cleanModes.GetValueOrDefault(did, CleanMode.Sync);

    static CleanMode? ParseCleanMode(string label) => label switch
    {
        "Vacuum" => CleanMode.Sweep,
        "Mop" => CleanMode.Mop,
        "Vacuum & Mop" => CleanMode.Sync,
        "Vacuum then Mop" => CleanMode.SweepThenMop,
        _ => null,
    };

    static string CleanModeLabel(CleanMode m) => m switch
    {
        CleanMode.Sweep => "Vacuum",
        CleanMode.Mop => "Mop",
        CleanMode.SweepThenMop => "Vacuum then Mop",
        _ => "Vacuum & Mop",
    };

    async Task HandleVacuumSet(string did, string payload)
    {
        CommandResult r;
        if (payload.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(payload);
            var cmd = doc.RootElement.TryGetProperty("command", out var c) ? c.GetString() : null;
            r = cmd switch
            {
                "wash_mop" => await dm.WashMop(did),
                "dry_mop" => await dm.DryMop(did),
                "wash_and_dry_mop" => await dm.WashDryMop(did),
                "dust_gathering" => await dm.DustGather(did),
                "easy_clean" => await dm.EasyClean(did),
                _ when cmd is not null && cmd.StartsWith("quickstart:") &&
                       Enum.TryParse<QuickProfile>(cmd["quickstart:".Length..], out var qp) => await dm.QuickStart(did, qp),
                _ => new CommandResult(false, $"unknown command {cmd}"),
            };
        }
        else switch (payload)
        {
            case "turn_on" or "start":
                r = await dm.StartClean(did, new StartCleanRequestDto
                {
                    Mode = DefaultMode(did),
                    Whole = true,
                    FanLevel = FanLevel.Normal,
                    MopHumidity = MopHumidity.Normal,
                });
                break;
            case "pause": r = await dm.Pause(did); break;
            case "return_home" or "return_to_base": r = await dm.ReturnDock(did); break;
            case "stop" or "turn_off": r = await dm.Stop(did); break;
            case "Mute": r = await dm.SetFanLevel(did, FanLevel.Mute); break;
            case "Normal": r = await dm.SetFanLevel(did, FanLevel.Normal); break;
            case "Strong": r = await dm.SetFanLevel(did, FanLevel.Strong); break;
            case "Deep": r = await dm.SetFanLevel(did, FanLevel.Deep); break;
            case "Super": r = await dm.SetFanLevel(did, FanLevel.Super); break;
            default: log.LogWarning("HA vacuum/set {D}: unhandled payload {P}", did[..8], payload); return;
        }
        if (!r.Ok) log.LogWarning("HA vacuum set {D} ({P}): {E}", did[..8], payload, r.Error);
    }

    // ---- publish helpers ----

    void PubChanged(string topic, string payload)
    {
        if (!ready) return;
        if (lastStr.TryGetValue(topic, out var prev) && prev == payload) return;
        lastStr[topic] = payload;
        _ = PubAsync(topic, payload, retain: true);
    }

    async Task PubAsync(string topic, string payload, bool retain,
        MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce)
    {
        if (!client.IsConnected) return;
        try
        {
            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload)
                .WithRetainFlag(retain).WithQualityOfServiceLevel(qos).Build();
            await client.PublishAsync(msg);
        }
        catch (Exception e) { log.LogDebug("HA pub {T}: {E}", topic, e.Message); }
    }

    async Task PubBytesAsync(string topic, byte[] payload, bool retain, MqttQualityOfServiceLevel qos)
    {
        if (!client.IsConnected) return;
        try
        {
            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(topic).WithPayload(payload)
                .WithRetainFlag(retain).WithQualityOfServiceLevel(qos).Build();
            await client.PublishAsync(msg);
        }
        catch (Exception e) { log.LogDebug("HA pub {T}: {E}", topic, e.Message); }
    }
}
