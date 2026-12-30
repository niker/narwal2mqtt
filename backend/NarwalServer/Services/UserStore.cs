using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace NarwalServer.Services;

public record User(int Id, string Username, string Role);
public record ApiToken(int Id, string Name, string ClientId, string Created);

/// <summary>SQLite-backed local users + API tokens (client_credentials) + refresh tokens.</summary>
public class UserStore
{
    readonly string _cs;
    readonly ILogger<UserStore> _log;

    public UserStore(IConfiguration cfg, IHostEnvironment env, ILogger<UserStore> log)
    {
        _log = log;
        var dir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(dir);
        var db = cfg["Db:Path"] ?? Path.Combine(dir, "narwal.db");
        _cs = $"Data Source={db}";
        Init();
    }

    SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        return c;
    }

    void Init()
    {
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS users(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              username TEXT UNIQUE NOT NULL,
              pw_hash TEXT NOT NULL,
              role TEXT NOT NULL DEFAULT 'user',
              created TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS api_tokens(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              name TEXT NOT NULL,
              client_id TEXT UNIQUE NOT NULL,
              secret_hash TEXT NOT NULL,
              created TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS refresh_tokens(
              token TEXT PRIMARY KEY,
              subject TEXT NOT NULL,
              kind TEXT NOT NULL,
              expires TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS user_prefs(
              username TEXT NOT NULL,
              key TEXT NOT NULL,
              value TEXT NOT NULL,
              PRIMARY KEY(username, key));
            """);
        using var q = c.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM users";
        if (Convert.ToInt64(q.ExecuteScalar()) == 0)
        {
            CreateUser("admin", "admin", "admin");
            _log.LogInformation("Seeded default user admin/admin");
        }
    }

    static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---- password hashing (PBKDF2-SHA256) ----
    public static string HashPassword(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        try
        {
            var parts = stored.Split('$');
            if (parts.Length != 3) return false;
            int iters = int.Parse(parts[0]);
            byte[] salt = Convert.FromBase64String(parts[1]);
            byte[] hash = Convert.FromBase64String(parts[2]);
            byte[] test = Rfc2898DeriveBytes.Pbkdf2(password, salt, iters, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(hash, test);
        }
        catch { return false; }
    }

    public static string RandomSecret(int bytes = 24) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    // ---- users ----
    public User? Authenticate(string username, string password)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id,username,pw_hash,role FROM users WHERE username=$u";
        q.Parameters.AddWithValue("$u", username);
        using var r = q.ExecuteReader();
        if (!r.Read()) { VerifyPassword(password, "1000$AAA$AAA"); return null; } // equalize timing
        var u = new User((int)r.GetInt64(0), r.GetString(1), r.GetString(3));
        return VerifyPassword(password, r.GetString(2)) ? u : null;
    }

    public User? GetUser(string username)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id,username,role FROM users WHERE username=$u";
        q.Parameters.AddWithValue("$u", username);
        using var r = q.ExecuteReader();
        return r.Read() ? new User((int)r.GetInt64(0), r.GetString(1), r.GetString(2)) : null;
    }

    public List<User> ListUsers()
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id,username,role FROM users ORDER BY id";
        using var r = q.ExecuteReader();
        var list = new List<User>();
        while (r.Read()) list.Add(new User((int)r.GetInt64(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    public (bool ok, string error) CreateUser(string username, string password, string role = "user")
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return (false, "username and password required");
        try
        {
            using var c = Open();
            using var q = c.CreateCommand();
            q.CommandText = "INSERT INTO users(username,pw_hash,role,created) VALUES($u,$p,$r,$t)";
            q.Parameters.AddWithValue("$u", username);
            q.Parameters.AddWithValue("$p", HashPassword(password));
            q.Parameters.AddWithValue("$r", role == "admin" ? "admin" : "user");
            q.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
            q.ExecuteNonQuery();
            return (true, "");
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { return (false, "username exists"); }
    }

    public bool UpdateUser(int id, string? password, string? role)
    {
        using var c = Open();
        if (password is not null)
        {
            using var q = c.CreateCommand();
            q.CommandText = "UPDATE users SET pw_hash=$p WHERE id=$i";
            q.Parameters.AddWithValue("$p", HashPassword(password));
            q.Parameters.AddWithValue("$i", id);
            q.ExecuteNonQuery();
        }
        if (role is not null)
        {
            using var q = c.CreateCommand();
            q.CommandText = "UPDATE users SET role=$r WHERE id=$i";
            q.Parameters.AddWithValue("$r", role == "admin" ? "admin" : "user");
            q.Parameters.AddWithValue("$i", id);
            q.ExecuteNonQuery();
        }
        return true;
    }

    public bool DeleteUser(int id)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "DELETE FROM users WHERE id=$i AND (SELECT COUNT(*) FROM users) > 1";
        q.Parameters.AddWithValue("$i", id);
        return q.ExecuteNonQuery() > 0;
    }

    // ---- per-user UI preferences ----
    public Dictionary<string, string> GetPrefs(string username)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT key,value FROM user_prefs WHERE username=$u";
        q.Parameters.AddWithValue("$u", username);
        var dict = new Dictionary<string, string>();
        using var r = q.ExecuteReader();
        while (r.Read()) dict[r.GetString(0)] = r.GetString(1);
        return dict;
    }

    public void SetPref(string username, string key, string value)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO user_prefs(username,key,value) VALUES($u,$k,$v) ON CONFLICT(username,key) DO UPDATE SET value=$v";
        q.Parameters.AddWithValue("$u", username);
        q.Parameters.AddWithValue("$k", key);
        q.Parameters.AddWithValue("$v", value);
        q.ExecuteNonQuery();
    }

    // ---- api tokens (client_credentials) ----
    public List<ApiToken> ListTokens()
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id,name,client_id,created FROM api_tokens ORDER BY id";
        using var r = q.ExecuteReader();
        var list = new List<ApiToken>();
        while (r.Read()) list.Add(new ApiToken((int)r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        return list;
    }

    public (ApiToken token, string secret) CreateToken(string name)
    {
        var clientId = "narwal_" + RandomSecret(8);
        var secret = RandomSecret(24);
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO api_tokens(name,client_id,secret_hash,created) VALUES($n,$c,$s,$t)";
        q.Parameters.AddWithValue("$n", name);
        q.Parameters.AddWithValue("$c", clientId);
        q.Parameters.AddWithValue("$s", HashPassword(secret));
        q.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
        q.ExecuteNonQuery();
        using var idq = c.CreateCommand();
        idq.CommandText = "SELECT last_insert_rowid()";
        return (new ApiToken(Convert.ToInt32(idq.ExecuteScalar()), name, clientId, DateTime.UtcNow.ToString("O")), secret);
    }

    public string? ValidateClientSecret(string clientId, string secret)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT id,name,secret_hash FROM api_tokens WHERE client_id=$c";
        q.Parameters.AddWithValue("$c", clientId);
        using var r = q.ExecuteReader();
        if (!r.Read()) return null;
        return VerifyPassword(secret, r.GetString(2)) ? r.GetString(1) : null;
    }

    public bool DeleteToken(int id)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "DELETE FROM api_tokens WHERE id=$i";
        q.Parameters.AddWithValue("$i", id);
        return q.ExecuteNonQuery() > 0;
    }

    // ---- refresh tokens ----
    public string IssueRefresh(string subject, string kind, double days)
    {
        var tok = RandomSecret(32);
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO refresh_tokens(token,subject,kind,expires) VALUES($t,$s,$k,$e)";
        q.Parameters.AddWithValue("$t", tok);
        q.Parameters.AddWithValue("$s", subject);
        q.Parameters.AddWithValue("$k", kind);
        q.Parameters.AddWithValue("$e", DateTime.UtcNow.AddDays(days).ToString("O"));
        q.ExecuteNonQuery();
        return tok;
    }

    public string? ConsumeRefresh(string token)
    {
        using var c = Open();
        string? subject = null;
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT subject,expires FROM refresh_tokens WHERE token=$t";
            q.Parameters.AddWithValue("$t", token);
            using var r = q.ExecuteReader();
            if (!r.Read()) return null;
            subject = r.GetString(0);
            var expires = DateTime.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind);
            if (expires < DateTime.UtcNow) return null;
        }
        using (var d = c.CreateCommand())
        {
            d.CommandText = "DELETE FROM refresh_tokens WHERE token=$t"; // rotate
            d.Parameters.AddWithValue("$t", token);
            d.ExecuteNonQuery();
        }
        return subject;
    }

    public void PruneRefresh()
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "DELETE FROM refresh_tokens WHERE expires < $n";
        q.Parameters.AddWithValue("$n", DateTime.UtcNow.ToString("O"));
        q.ExecuteNonQuery();
    }
}
