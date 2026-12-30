using Microsoft.AspNetCore.Authentication.JwtBearer;
using NarwalServer.Endpoints;
using NarwalServer.Services;

if (args.Length > 0 && args[0] == "parse-samples")
{
    Samples.Run(args.Length > 1 ? args[1] : "../../research/samples");
    return;
}

if (args.Length > 0 && args[0] == "render-sample")
{
    Samples.RenderSample(args.Length > 1 ? args[1] : "../../research/samples",
        args.Length > 2 ? args[2] : "/tmp/narwal_map.png");
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Optional machine-local overrides (gitignored): credentials live here in dev,
// while Docker deployments pass them via environment variables (NARWAL__EMAIL, ...).
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<CloudSchemeStore>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudSchemeStore>());
builder.Services.AddSingleton<TokenService>();

// Narwal cloud integration
builder.Services.AddHttpClient<NarwalCloudClient>();
builder.Services.AddSingleton<NarwalMqttBridge>();
builder.Services.AddSingleton<DeviceManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceManager>());

// Home Assistant MQTT discovery bridge (opt-in via Narwal:HaMqtt:Enabled + a broker Host)
if (bool.TryParse(builder.Configuration["Narwal:HaMqtt:Enabled"], out var haOn) && haOn
    && !string.IsNullOrWhiteSpace(builder.Configuration["Narwal:HaMqtt:Host"]))
    builder.Services.AddHostedService<HaMqttBridge>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

// wire JwtBearer with the real key + query-string token support (TokenService is a singleton)
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<TokenService>((options, tokens) =>
    {
        options.TokenValidationParameters = tokens.ValidationParameters;
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                // allow ?access_token= for SignalR and HA iframe embeds
                var token = ctx.Request.Query["access_token"].FirstOrDefault()
                            ?? ctx.Request.Query["token"].FirstOrDefault();
                if (!string.IsNullOrEmpty(token) && string.IsNullOrEmpty(ctx.Request.Headers.Authorization.FirstOrDefault()))
                    ctx.Token = token;
                return Task.CompletedTask;
            },
        };
    });
builder.Services.AddAuthorization();
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.SetIsOriginAllowed(_ => true).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("WWW-Authenticate")));
builder.Services.AddSignalR().AddJsonProtocol(o =>
    o.PayloadSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

var app = builder.Build();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapAuth();
app.MapDevices();
app.MapHub<NarwalServer.Hubs.NarwalHub>("/hubs/narwal").RequireAuthorization();

app.MapGet("/api/health", () => Results.Json(new { ok = true, name = "narwal-web" })).AllowAnonymous();

// SPA fallback for the Vue app (served from wwwroot once built)
app.MapFallbackToFile("index.html");

app.Run();
