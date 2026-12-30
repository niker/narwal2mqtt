using System.Buffers;
using System.Collections.Concurrent;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace NarwalServer.Services;

/// <summary>Cloud MQTT bridge (MQTTv5, TLS) to {region}-01.mqtt.narwaltech.com:8883.
/// Auth: username=account uuid, password=cloud JWT. Keeps one connection per cloud account.</summary>
public class NarwalMqttBridge : IAsyncDisposable
{
    static readonly int[] WakeTimeoutsS = [1, 1, 2, 2, 4, 4, 8, 8, 16, 30];

    readonly NarwalCloudClient cloud;
    readonly IConfiguration cfg;
    readonly ILogger<NarwalMqttBridge> log;
    readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    readonly ConcurrentDictionary<string, TaskCompletionSource<byte[]>> pending = new();
    readonly ConcurrentDictionary<string, byte> subscribed = new();

    /// <summary>Broker silently ignores wildcard subscriptions — must subscribe exact topics.</summary>
    static readonly string[] PushTopics = ["status/robot_base_status", "status/working_status", "map/display_map"];
    TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationTokenSource loopCts = new();

    /// <summary>Fired for every non-response message: (topic, stripped body).</summary>
    public event Action<string, byte[]>? OnPush;
    /// <summary>Supplies device base topics ("{productId}/{deviceId}") at connect time.</summary>
    public Func<IReadOnlyList<string>>? DeviceBases { get; set; }
    public bool IsConnected => client.IsConnected;

    public NarwalMqttBridge(NarwalCloudClient cloud, IConfiguration cfg, ILogger<NarwalMqttBridge> log)
    {
        this.cloud = cloud; this.cfg = cfg; this.log = log;
        cloud.OnRelogin += () => { if (client.IsConnected) _ = client.DisconnectAsync(); };

        client.ConnectedAsync += e =>
        {
            log.LogInformation("MQTT connected to {Host}", BrokerHost);
            _ = OnConnectedAsync();
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += e =>
        {
            log.LogWarning("MQTT disconnected: {R}", e.ReasonString ?? e.Reason.ToString());
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += OnMessageAsync;
    }

    string BrokerHost => $"{cfg["Narwal:Region"] ?? "eu"}-01.mqtt.narwaltech.com";

    public void Start() => _ = Task.Run(() => RunLoop(loopCts.Token));

    async Task RunLoop(CancellationToken ct)
    {
        int backoff = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (cloud.Token is null) await cloud.LoginAsync(ct);
                disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var options = new MqttClientOptionsBuilder()
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .WithTcpServer(BrokerHost, 8883)
                    .WithClientId($"app_{cloud.Uuid}_{Guid.NewGuid()}")
                    .WithCredentials(cloud.Uuid, cloud.Token)
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
                    .WithCleanSession(true)
                    .WithTlsOptions(t => t.UseTls())
                    .Build();

                await client.ConnectAsync(options, ct);
                backoff = 1;
                await disconnected.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                log.LogWarning("MQTT connect loop: {E}", e.Message);
                try { if (!client.IsConnected) await cloud.LoginAsync(ct); } catch { }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); }
            catch (OperationCanceledException) { break; }
            backoff = Math.Min(backoff * 2, 30);
        }
    }

    async Task OnConnectedAsync()
    {
        try
        {
            // MQTTnet 5.x cancels publishes issued immediately from the connect event pump; let it settle.
            await Task.Delay(750);
            subscribed.Clear();
            foreach (var b in DeviceBases?.Invoke() ?? [])
                foreach (var t in PushTopics)
                    await EnsureSubscribedAsync($"/{b}/{t}");
            _ = WakeDevices();
            _ = RegistrationLoop();
        }
        catch (Exception e) { log.LogWarning("subscribe failed: {E}", e.Message); }
    }

    /// <summary>ActiveRobotPublish body: durations 2000ms, publishDuration 60000ms.</summary>
    static byte[] ActiveRegBody => ProtoWire.Cat(
        ProtoWire.FieldBytes(1,
            ProtoWire.Cat(ProtoWire.VarintField(1, 2000), ProtoWire.VarintField(2, 2000), ProtoWire.VarintField(3, 2000))),
        ProtoWire.VarintField(2, 60000));

    /// <summary>The robot's push window lasts publishDuration (60 s); re-register every 50 s while connected.</summary>
    async Task RegistrationLoop()
    {
        var ct = loopCts.Token;
        var disc = disconnected; // this connection's completion signal
        try
        {
            while (!ct.IsCancellationRequested && !disc.Task.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromSeconds(50), ct);
                if (!client.IsConnected || disc.Task.IsCompleted) continue;
                foreach (var b in DeviceBases?.Invoke() ?? [])
                {
                    try { await RequestAsync(b, "common/active_robot_publish", ActiveRegBody, TimeSpan.FromSeconds(8)); }
                    catch (Exception e) { log.LogDebug("re-register {B}: {E}", b, e.Message); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>App-wake handshake so the robot starts pushing status.</summary>
    async Task WakeDevices()
    {
        foreach (var b in DeviceBases?.Invoke() ?? [])
        {
            try
            {
                await PublishRawAsync($"/{b}/common/notify_app_event", ProtoWire.VarintField(1, 2));
                var body = ActiveRegBody;
                foreach (var to in WakeTimeoutsS)
                {
                    try
                    {
                        await RequestAsync(b, "common/active_robot_publish", body, TimeSpan.FromSeconds(to));
                        log.LogInformation("wake ok {B} after {T}s", b, to);
                        break;
                    }
                    catch (TimeoutException) { log.LogInformation("wake retry {B} timeout {T}s", b, to); }
                }
            }
            catch (Exception e) { log.LogWarning("wake {B} failed: {T}: {E} @ {S}", b, e.GetType().Name, e.Message, e.StackTrace?[..Math.Min(300, e.StackTrace?.Length ?? 0)]); }
        }
    }

    Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        var topic = e.ApplicationMessage.Topic;
        var raw = e.ApplicationMessage.Payload.ToArray();
        try
        {
            if (topic.EndsWith("/response"))
            {
                var corr = e.ApplicationMessage.CorrelationData is { Length: > 0 } cd
                    ? Convert.ToBase64String(cd) : null;
                log.LogDebug("resp {T} corr={C} pending={N}", topic, corr ?? "-", pending.Count);
                var body = ProtoWire.StripFrame(raw);
                // match by correlation id, fallback: waiter registered for that topic
                TaskCompletionSource<byte[]>? tcs = null;
                if (corr is not null) pending.TryRemove(corr, out tcs);
                if (tcs is null)
                {
                    var fkey = pending.Keys.FirstOrDefault(k => k.StartsWith("topic|") && topic.EndsWith(k["topic|".Length..]));
                    if (fkey is not null) pending.TryRemove(fkey, out tcs);
                }
                tcs?.TrySetResult(body);
            }
            else
            {
                log.LogDebug("push {T} {L}B", topic, raw.Length);
                OnPush?.Invoke(topic, ProtoWire.StripFrame(raw));
            }
        }
        catch (Exception ex) { log.LogWarning("msg parse {T}: {E}", topic, ex.Message); }
        return Task.CompletedTask;
    }

    public async Task<byte[]> RequestAsync(string deviceBase, string cmd, byte[] body, TimeSpan timeout)
    {
        var topic = $"/{deviceBase}/{cmd}";
        await EnsureSubscribedAsync(topic + "/response");
        var corrId = Guid.NewGuid().ToString();
        var corrBytes = ProtoWire.Cat(ProtoWire.String(1, corrId), ProtoWire.VarintField(3, 0),
            ProtoWire.VarintField(4, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = Convert.ToBase64String(corrBytes);
        pending[key] = tcs;
        pending[$"topic|{topic}"] = tcs; // fallback key (overwritten by concurrent same-topic request)
        try
        {
            await PublishRawAsync(topic, body, topic + "/response", corrBytes);
            using var cts = new CancellationTokenSource(timeout);
            await tcs.Task.WaitAsync(cts.Token);
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            if (tcs.Task.IsCompleted) return tcs.Task.Result;
            throw new TimeoutException($"{cmd} timeout");
        }
        finally { pending.TryRemove(key, out _); pending.TryRemove($"topic|{topic}", out _); }
    }

    async Task EnsureSubscribedAsync(string topic)
    {
        if (!subscribed.TryAdd(topic, 0)) return;
        try
        {
            var sr = await client.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce);
            var rc = string.Join(",", sr.Items.Select(i => i.ResultCode.ToString()));
            if (!rc.Contains("Granted")) log.LogWarning("sub {T} NOT granted: {R}", topic, rc);
        }
        catch (Exception e)
        {
            subscribed.TryRemove(topic, out _);
            log.LogWarning("sub {T} failed: {E}", topic, e.Message);
        }
    }

    /// <summary>Publish with the app envelope: 0x01 + varint(len(uuidHdr)) + uuidHdr + body.</summary>
    public Task PublishRawAsync(string topic, byte[] body, string? respTopic = null, byte[]? corrData = null)
    {
        var uuidHdr = ProtoWire.Cat(ProtoWire.String(1, cloud.Uuid ?? ""), ProtoWire.String(2, cloud.Uuid ?? ""));
        var payload = ProtoWire.Cat(ProtoWire.Frame(uuidHdr), body);
        log.LogDebug("PUB {T} pl={H}", topic, Convert.ToHexString(payload)[..Math.Min(96, payload.Length * 2)]);
        var mb = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce);
        if (respTopic is not null) mb.WithResponseTopic(respTopic);
        if (corrData is not null) mb.WithCorrelationData(corrData);
        return PublishGuarded(topic, mb.Build());
    }

    async Task PublishGuarded(string topic, MqttApplicationMessage msg)
    {
        try
        {
            var res = await client.PublishAsync(msg);
            if (res.ReasonCode is not (MqttClientPublishReasonCode.Success or 0))
                log.LogWarning("publish {T} reason {R}", topic, res.ReasonCode);
        }
        catch (Exception e)
        {
            log.LogWarning("publish {T} error: {E}", topic, e.Message);
            throw;
        }
    }

    public async Task StopAsync()
    {
        loopCts.Cancel();
        try { if (client.IsConnected) await client.DisconnectAsync(); } catch { }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
