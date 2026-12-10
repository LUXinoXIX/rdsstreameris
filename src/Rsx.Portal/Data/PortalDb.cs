using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rsx.Portal.Apps;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Data;

/// <summary>
/// Malá SQLite databáza portálu (aplikácie, nastavenia, branding, MFA, obľúbené, audit).
/// Guacamole web ani PostgreSQL nepoužívame – RDP rieši natívna brána (FreeRDP) priamo v portáli.
/// </summary>
public sealed class PortalDb
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly object _settingsLock = new();
    private PortalSettings? _settingsCache;

    public string FilePath { get; }

    public PortalDb(DataPaths paths)
    {
        FilePath = Path.Combine(paths.DataDir, "portal.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = FilePath, Cache = SqliteCacheMode.Shared }.ToString();
        Migrate();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private void Migrate()
    {
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS apps (id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS assets (kind TEXT PRIMARY KEY, mime TEXT NOT NULL, data BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS mfa (username TEXT PRIMARY KEY, secret TEXT, backup TEXT, failed INTEGER NOT NULL DEFAULT 0, locked_until TEXT, enrolled_at TEXT);
            CREATE TABLE IF NOT EXISTS favorites (username TEXT NOT NULL, app_id TEXT NOT NULL, PRIMARY KEY (username, app_id));
            CREATE TABLE IF NOT EXISTS audit (id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, username TEXT, ip TEXT, action TEXT NOT NULL, detail TEXT);
            CREATE INDEX IF NOT EXISTS audit_ts ON audit(ts);
            """);
        // Jednorazový prevod aplikácií zo starého formátu (AllowedGroups) na priradenia.
        foreach (var a in GetApps()) SaveApp(a);
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // ---------- Aplikácie ----------
    public List<AppDefinition> GetApps()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM apps";
        using var r = cmd.ExecuteReader();
        var list = new List<AppDefinition>();
        while (r.Read()) list.Add(UpgradeLegacy(JsonSerializer.Deserialize<AppDefinition>(r.GetString(0), Json)!));
        return list.OrderBy(a => a.SortOrder).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Starý formát AllowedGroups (názvy skupín) → priradenia skupín bez SID.</summary>
    internal static AppDefinition UpgradeLegacy(AppDefinition a)
    {
        if (a.AllowedGroups == null) return a;
        foreach (var g in a.AllowedGroups.Select(g => g.Trim()).Where(g => g.Length > 0))
            if (!a.Assignments.Any(x => x.Kind == AssignmentKind.Group && string.Equals(x.Name, g, StringComparison.OrdinalIgnoreCase)))
                a.Assignments.Add(new AppAssignment { Kind = AssignmentKind.Group, Name = g });
        a.AllowedGroups = null;
        return a;
    }

    public AppDefinition? GetApp(string id) => GetApps().FirstOrDefault(a => a.Id == id);

    public void SaveApp(AppDefinition app)
    {
        using var c = Open();
        Exec(c, "INSERT INTO apps(id, json) VALUES ($id, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json",
            ("$id", app.Id), ("$json", JsonSerializer.Serialize(app, Json)));
    }

    public void DeleteApp(string id)
    {
        using var c = Open();
        Exec(c, "DELETE FROM apps WHERE id = $id", ("$id", id));
        Exec(c, "DELETE FROM favorites WHERE app_id = $id", ("$id", id));
    }

    // ---------- Nastavenia ----------
    public PortalSettings GetSettings()
    {
        lock (_settingsLock)
        {
            if (_settingsCache != null) return Clone(_settingsCache);
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT json FROM settings WHERE key = 'portal'";
            var json = cmd.ExecuteScalar() as string;
            _settingsCache = json == null ? null : JsonSerializer.Deserialize<PortalSettings>(json, Json);
            return _settingsCache == null ? new PortalSettings() : Clone(_settingsCache);
        }
    }

    public bool HasSettings()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM settings WHERE key = 'portal'";
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    public void SaveSettings(PortalSettings s)
    {
        lock (_settingsLock)
        {
            using var c = Open();
            Exec(c, "INSERT INTO settings(key, json) VALUES ('portal', $json) ON CONFLICT(key) DO UPDATE SET json = excluded.json",
                ("$json", JsonSerializer.Serialize(s, Json)));
            _settingsCache = Clone(s);
        }
    }

    private static PortalSettings Clone(PortalSettings s) =>
        JsonSerializer.Deserialize<PortalSettings>(JsonSerializer.Serialize(s, Json), Json)!;

    // ---------- Branding súbory ----------
    public (string Mime, byte[] Data)? GetAsset(string kind)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT mime, data FROM assets WHERE kind = $k";
        cmd.Parameters.AddWithValue("$k", kind);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetString(0), (byte[])r["data"]);
    }

    public void SaveAsset(string kind, string mime, byte[] data)
    {
        using var c = Open();
        Exec(c, "INSERT INTO assets(kind, mime, data) VALUES ($k, $m, $d) ON CONFLICT(kind) DO UPDATE SET mime = excluded.mime, data = excluded.data",
            ("$k", kind), ("$m", mime), ("$d", data));
    }

    public void DeleteAsset(string kind)
    {
        using var c = Open();
        Exec(c, "DELETE FROM assets WHERE kind = $k", ("$k", kind));
    }

    // ---------- MFA ----------
    public MfaRecord? GetMfa(string username)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT secret, backup, failed, locked_until, enrolled_at FROM mfa WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username.ToLowerInvariant());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new MfaRecord
        {
            Username = username.ToLowerInvariant(),
            SecretProtected = r.IsDBNull(0) ? null : r.GetString(0),
            BackupHashes = r.IsDBNull(1) ? new() : JsonSerializer.Deserialize<List<string>>(r.GetString(1), Json) ?? new(),
            FailedCount = r.GetInt32(2),
            LockedUntil = r.IsDBNull(3) ? null : DateTimeOffset.Parse(r.GetString(3)),
            EnrolledAt = r.IsDBNull(4) ? null : DateTimeOffset.Parse(r.GetString(4)),
        };
    }

    public void SaveMfa(MfaRecord m)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO mfa(username, secret, backup, failed, locked_until, enrolled_at) VALUES ($u, $s, $b, $f, $l, $e)
            ON CONFLICT(username) DO UPDATE SET secret = excluded.secret, backup = excluded.backup, failed = excluded.failed,
              locked_until = excluded.locked_until, enrolled_at = excluded.enrolled_at
            """,
            ("$u", m.Username.ToLowerInvariant()), ("$s", m.SecretProtected), ("$b", JsonSerializer.Serialize(m.BackupHashes, Json)),
            ("$f", m.FailedCount), ("$l", m.LockedUntil?.ToString("O")), ("$e", m.EnrolledAt?.ToString("O")));
    }

    public void DeleteMfa(string username)
    {
        using var c = Open();
        Exec(c, "DELETE FROM mfa WHERE username = $u", ("$u", username.ToLowerInvariant()));
    }

    public List<(string Username, DateTimeOffset? EnrolledAt, DateTimeOffset? LockedUntil)> ListMfa()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT username, enrolled_at, locked_until FROM mfa ORDER BY username";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, DateTimeOffset?, DateTimeOffset?)>();
        while (r.Read())
            list.Add((r.GetString(0), r.IsDBNull(1) ? null : DateTimeOffset.Parse(r.GetString(1)), r.IsDBNull(2) ? null : DateTimeOffset.Parse(r.GetString(2))));
        return list;
    }

    // ---------- Obľúbené ----------
    public HashSet<string> GetFavorites(string username)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT app_id FROM favorites WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username.ToLowerInvariant());
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    public void SetFavorite(string username, string appId, bool favorite)
    {
        using var c = Open();
        if (favorite)
            Exec(c, "INSERT OR IGNORE INTO favorites(username, app_id) VALUES ($u, $a)", ("$u", username.ToLowerInvariant()), ("$a", appId));
        else
            Exec(c, "DELETE FROM favorites WHERE username = $u AND app_id = $a", ("$u", username.ToLowerInvariant()), ("$a", appId));
    }

    // ---------- Audit ----------
    public void Audit(string? username, string? ip, string action, string? detail = null)
    {
        using var c = Open();
        Exec(c, "INSERT INTO audit(ts, username, ip, action, detail) VALUES ($t, $u, $i, $a, $d)",
            ("$t", DateTimeOffset.UtcNow.ToString("O")), ("$u", username), ("$i", ip), ("$a", action), ("$d", detail));
    }

    public List<AuditEntry> GetAudit(int limit, string? search)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ts, username, ip, action, detail FROM audit " +
            (string.IsNullOrWhiteSpace(search) ? "" : "WHERE username LIKE $s OR action LIKE $s OR detail LIKE $s ") +
            "ORDER BY id DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$l", limit);
        if (!string.IsNullOrWhiteSpace(search)) cmd.Parameters.AddWithValue("$s", "%" + search + "%");
        using var r = cmd.ExecuteReader();
        var list = new List<AuditEntry>();
        while (r.Read())
            list.Add(new AuditEntry(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    /// <summary>Záloha databázy (pred aktualizáciou alebo na požiadanie z adminu).</summary>
    public string Backup(string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, $"portal-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        using var src = Open();
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target }.ToString());
        dst.Open();
        src.BackupDatabase(dst);
        return target;
    }
}

public sealed class MfaRecord
{
    public string Username { get; set; } = "";
    public string? SecretProtected { get; set; }
    public List<string> BackupHashes { get; set; } = new();
    public int FailedCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset? EnrolledAt { get; set; }
}

public sealed record AuditEntry(string Ts, string? Username, string? Ip, string Action, string? Detail);
