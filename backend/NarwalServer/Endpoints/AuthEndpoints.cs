using System.Security.Claims;
using NarwalServer.Services;

namespace NarwalServer.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder app)
    {
        // OAuth2-style token endpoint (form-encoded, like HA / many OAuth clients expect)
        app.MapPost("/api/oauth/token", async (HttpRequest req, UserStore users, TokenService tokens) =>
        {
            var form = await req.ReadFormAsync();
            var grant = form["grant_type"].ToString();
            object? Body(IssuedToken t) => Results.Json(new
            {
                access_token = t.AccessToken,
                refresh_token = t.RefreshToken,
                expires_in = (int)t.ExpiresIn,
                token_type = "Bearer",
            });

            switch (grant)
            {
                case "password":
                {
                    var u = users.Authenticate(form["username"].ToString(), form["password"].ToString());
                    if (u is null) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                    return Body(tokens.IssueUser(u));
                }
                case "refresh_token":
                {
                    var subject = users.ConsumeRefresh(form["refresh_token"].ToString());
                    if (subject is null) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                    var u = users.GetUser(subject);
                    return Body(u is not null ? tokens.IssueUser(u) : tokens.IssueClient(subject));
                }
                case "client_credentials":
                {
                    var name = users.ValidateClientSecret(form["client_id"].ToString(), form["client_secret"].ToString());
                    if (name is null) return Results.Json(new { error = "invalid_client" }, statusCode: 401);
                    return Body(tokens.IssueClient(name));
                }
                default:
                    return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
            }
        }).AllowAnonymous();

        app.MapGet("/api/auth/me", (ClaimsPrincipal p) =>
        {
            var name = p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.Identity?.Name ?? "";
            return Results.Json(new
            {
                username = name,
                role = p.FindFirstValue(ClaimTypes.Role),
                client = p.HasClaim(c => c.Type == "client"),
            });
        }).RequireAuthorization();

        // ---- per-user UI preferences (e.g. last cleaning mode) ----
        app.MapGet("/api/auth/prefs", (ClaimsPrincipal p, UserStore s) =>
        {
            var name = p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.Identity?.Name ?? "";
            return Results.Json(s.GetPrefs(name));
        }).RequireAuthorization();

        app.MapPut("/api/auth/prefs", async (HttpRequest req, ClaimsPrincipal p, UserStore s) =>
        {
            var name = p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.Identity?.Name ?? "";
            var body = await req.ReadFromJsonAsync<Dictionary<string, string>>();
            if (body is null) return Results.BadRequest();
            foreach (var (k, v) in body.Take(32)) s.SetPref(name, k, v ?? "");
            return Results.Ok(new { ok = true });
        }).RequireAuthorization();

        // ---- admin: users ----
        var admin = app.MapGroup("/api/admin").RequireAuthorization(p => p.RequireRole("admin"));

        admin.MapGet("/users", (UserStore s) => Results.Json(s.ListUsers()));
        admin.MapPost("/users", (UserCreate req, UserStore s) =>
        {
            var (ok, err) = s.CreateUser(req.Username ?? "", req.Password ?? "", req.Role ?? "user");
            return ok ? Results.Ok(new { ok }) : Results.Json(new { error = err }, statusCode: 400);
        });
        admin.MapPut("/users/{id:int}", (int id, UserUpdate req, UserStore s) =>
            s.UpdateUser(id, req.Password, req.Role) ? Results.Ok(new { ok = true }) : Results.NotFound());
        admin.MapDelete("/users/{id:int}", (int id, UserStore s) =>
            s.DeleteUser(id) ? Results.Ok(new { ok = true }) : Results.Json(new { error = "cannot delete last user" }, statusCode: 400));

        // ---- admin: api tokens ----
        admin.MapGet("/tokens", (UserStore s) => Results.Json(s.ListTokens()));
        admin.MapPost("/tokens", (TokenCreate req, UserStore s) =>
        {
            var (t, secret) = s.CreateToken(req.Name ?? "token");
            return Results.Json(new { id = t.Id, name = t.Name, client_id = t.ClientId, client_secret = secret, created = t.Created });
        });
        admin.MapDelete("/tokens/{id:int}", (int id, UserStore s) =>
            s.DeleteToken(id) ? Results.Ok(new { ok = true }) : Results.NotFound());

        return app;
    }

    record UserCreate(string? Username, string? Password, string? Role);
    record UserUpdate(string? Password, string? Role);
    record TokenCreate(string? Name);
}
