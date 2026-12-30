using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NarwalServer.Services;

/// <summary>Narwal cloud REST client: login, devices, shadow, consumables, history. Re-login on token errors.</summary>
public class NarwalCloudClient
{
    static readonly int[] TokenErrorCodes = [130105, 130109];

    readonly HttpClient http;
    readonly IConfiguration cfg;
    readonly ILogger<NarwalCloudClient> log;
    string? token;
    string? refreshToken;

    public NarwalCloudClient(HttpClient http, IConfiguration cfg, ILogger<NarwalCloudClient> log)
    {
        this.http = http; this.cfg = cfg; this.log = log;
    }

    public string Base => $"https://{cfg["Narwal:Region"] ?? "eu"}-app.narwaltech.com";
    public string? Uuid { get; private set; }
    public string? Token => token;
    public event Action? OnRelogin;

    public async Task LoginAsync(CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new
        {
            email = cfg["Narwal:Email"],
            password = cfg["Narwal:Password"],
        });
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"{Base}/user-authentication-server/v2/login/loginByEmail");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req, ct);
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))
                   ?? throw new InvalidOperationException("login: empty response");
        var code = json["code"]?.GetValue<int>() ?? -1;
        if (code != 0)
            throw new InvalidOperationException($"login failed code={code} msg={json["message"]?.GetValue<string>()}");
        var result = json["result"]!.AsObject();
        token = result["token"]?.GetValue<string>();
        refreshToken = result["refresh_token"]?.GetValue<string>();
        Uuid = result["uuid"]?.GetValue<string>();
        log.LogInformation("Narwal cloud login ok, uuid={Uuid}", Uuid);
    }

    async Task<JsonNode> ApiAsync(HttpMethod method, string path, object? jsonBody, CancellationToken ct)
    {
        if (token is null) await LoginAsync(ct);
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, Base + path);
            req.Headers.TryAddWithoutValidation("Auth-Token", token);
            if (jsonBody is not null)
                req.Content = new StringContent(JsonSerializer.Serialize(jsonBody), Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            if ((int)res.StatusCode == 401 && attempt == 0) { await ReloginAsync(ct); continue; }
            res.EnsureSuccessStatusCode();
            var text = await res.Content.ReadAsStringAsync(ct);
            var node = string.IsNullOrWhiteSpace(text) ? JsonNode.Parse("{}")! : JsonNode.Parse(text)!;
            int code;
            try { code = node["code"]?.GetValue<int>() ?? 0; }
            catch { code = 0; }
            if (TokenErrorCodes.Contains(code) && attempt == 0) { await ReloginAsync(ct); continue; }
            if (code != 0)
                throw new InvalidOperationException($"api {path} code={code} msg={node["message"]?.GetValue<string>()}");
            return node["result"] ?? JsonNode.Parse("{}")!;
        }
    }

    async Task ReloginAsync(CancellationToken ct)
    {
        try
        {
            if (refreshToken is not null)
            {
                var node = await ApiRawRefreshAsync(ct);
                if (node is not null) { token = node; log.LogInformation("Narwal token refreshed"); return; }
            }
        }
        catch (Exception e) { log.LogWarning("refresh failed, full re-login: {E}", e.Message); }
        await LoginAsync(ct);
        OnRelogin?.Invoke();
    }

    async Task<string?> ApiRawRefreshAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"{Base}/user-authentication-server/v1/token/refresh");
        req.Content = new StringContent(JsonSerializer.Serialize(new { refreshToken }), Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null;
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        var code = json?["code"]?.GetValue<int>() ?? -1;
        if (code != 0) return null;
        var t = json!["result"]?["token"]?.GetValue<string>();
        var r = json["result"]?["refresh_token"]?.GetValue<string>();
        if (r is not null) refreshToken = r;
        return t;
    }

    public async Task<List<DeviceDto>> GetDevicesAsync(CancellationToken ct = default)
    {
        var result = await ApiAsync(HttpMethod.Get,
            "/user-device-platform-server/device-info/getDeviceInfoList", null, ct);
        var list = new List<DeviceDto>();
        foreach (var d in result["deviceInfoList"]?.AsArray() ?? [])
        {
            var o = d!.AsObject();
            string? model = null;
            foreach (var p in o["productInfoList"]?.AsArray() ?? [])
                model ??= p?["productModel"]?.GetValue<string>();
            list.Add(new DeviceDto(
                o["deviceId"]!.GetValue<string>(),
                o["robotName"]?.GetValue<string>() ?? "Narwal",
                o["productId"]?.GetValue<string>() ?? "",
                model,
                o["firmwareVersion"]?.GetValue<string>(),
                o["snNumber"]?.GetValue<string>()));
        }
        return list;
    }

    public Task<JsonNode> GetShadowAsync(string deviceId, string productId, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Get,
            $"/iot-platform/device-shadow-server/v1/get?deviceId={deviceId}&productId={productId}", null, ct);

    public Task<JsonNode> GetConsumablesAsync(string deviceId, string productId, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Post, "/consumables-management-app-server/v3/consumables/list",
            new { deviceId, productId }, ct);

    public Task<JsonNode> GetHistoryAsync(string deviceId, string productId, int page, int size, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Get,
            $"/sweeper-map-scheme-app-server/v2/work_record/all?deviceId={deviceId}&productId={productId}&pageNum={page}&pageSize={size}", null, ct);

    public Task<JsonNode> GetStatsAsync(string deviceId, string productId, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Get,
            $"/clean-record-statistics-server/v2/robot-journey/getAllData?deviceId={deviceId}&productId={productId}", null, ct);

    // ---- scheme tasks: custom quick-start profiles shared with the vendor app ----

    public Task<JsonNode> GetSchemeTasksAsync(string deviceId, string productId, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Get,
            $"/sweeper-map-scheme-app-server/v2/map/getTaskList?device_id={deviceId}&product_id={productId}", null, ct);

    public Task<JsonNode> SetSchemeTaskAsync(object body, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Post, "/sweeper-map-scheme-app-server/v2/map/setTask", body, ct);

    public Task<JsonNode> UpdateSchemeTaskAsync(object body, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Post, "/sweeper-map-scheme-app-server/v1/map/updateTask", body, ct);

    public Task<JsonNode> DeleteSchemeTaskAsync(object body, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Delete, "/sweeper-map-scheme-app-server/v1/map/deleteTask", body, ct);

    /// <summary>Partial shadow-desired write for scheduled tasks; body {deviceId, productId, scheduled_cleaning_tasks:{uuid:entry}}.</summary>
    public Task<JsonNode> TimingTaskAdditionalAsync(object body, CancellationToken ct = default)
        => ApiAsync(HttpMethod.Post, "/device-task/scheduled-task/sweeper/additional", body, ct);
}
