using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace NarwalServer.Services;

public record IssuedToken(string AccessToken, string RefreshToken, double ExpiresIn);

/// <summary>Issues/validates HS256 JWTs for the web app + OAuth-style token endpoint logic.</summary>
public class TokenService
{
    readonly SymmetricSecurityKey _key;
    readonly UserStore _users;
    readonly TimeSpan _accessLifetime;

    public TokenService(IConfiguration cfg, UserStore users, IHostEnvironment env)
    {
        _users = users;
        var secret = cfg["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            // stable per-install secret stored next to the db
            var path = Path.Combine(env.ContentRootPath, "data", "jwt.key");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, UserStore.RandomSecret(32));
            secret = File.ReadAllText(path).Trim();
        }
        _key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var hours = cfg.GetValue<double?>("Jwt:AccessHours") ?? 12;
        _accessLifetime = TimeSpan.FromHours(hours);
    }

    public IssuedToken IssueUser(User user)
    {
        var (jwt, expiresIn) = CreateJwt(new Claim[]
        {
            new(JwtRegisteredClaimNames.Sub, user.Username),
            new("uid", user.Id.ToString()),
            new(ClaimTypes.Role, user.Role),
        }, _accessLifetime);
        return new IssuedToken(jwt, _users.IssueRefresh(user.Username, "user", 30), expiresIn);
    }

    public IssuedToken IssueClient(string name)
    {
        var (jwt, expiresIn) = CreateJwt(new Claim[]
        {
            new(JwtRegisteredClaimNames.Sub, name),
            new(ClaimTypes.Role, "api"),
            new("client", "1"),
        }, TimeSpan.FromHours(1));
        return new IssuedToken(jwt, _users.IssueRefresh(name, "client", 30), expiresIn);
    }

    (string, double) CreateJwt(IEnumerable<Claim> claims, TimeSpan lifetime)
    {
        var now = DateTime.UtcNow;
        var exp = now + lifetime;
        var creds = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(
            issuer: "narwal-web", audience: "narwal-web",
            claims: claims, notBefore: now, expires: exp, signingCredentials: creds);
        return (new JwtSecurityTokenHandler().WriteToken(jwt), lifetime.TotalSeconds);
    }

    public TokenValidationParameters ValidationParameters => new()
    {
        ValidateIssuer = true, ValidIssuer = "narwal-web",
        ValidateAudience = true, ValidAudience = "narwal-web",
        ValidateIssuerSigningKey = true, IssuerSigningKey = _key,
        ValidateLifetime = true, ClockSkew = TimeSpan.FromMinutes(1),
        RoleClaimType = ClaimTypes.Role, NameClaimType = JwtRegisteredClaimNames.Sub,
    };
}
