using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Rsx.Portal.Data;

namespace Rsx.Portal.Auth;

/// <summary>
/// Drží heslo prihláseného používateľa len v pamäti (šifrované), aby ho portál mohol odovzdať RDP (pass-through).
/// Nikdy sa nezapisuje na disk; pri odhlásení, nečinnosti alebo reštarte služby sa zahodí.
/// </summary>
public sealed class CredentialVault
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly IDataProtector _protector;
    private readonly PortalDb _db;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromHours(10);

    private sealed class Entry
    {
        public required UserIdentity User { get; init; }
        public required byte[] Password { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public DateTimeOffset Created { get; init; }
        /// <summary>Posledný vstup používateľa (myš, klávesnica) – na automatické odhlásenie po nečinnosti.</summary>
        public DateTimeOffset LastInput { get; set; }
    }

    /// <summary>Koľko ostáva do automatického odhlásenia (null = daný limit je vypnutý).</summary>
    public readonly record struct Remaining(TimeSpan? Idle, TimeSpan? Max);

    public CredentialVault(IDataProtectionProvider dp, PortalDb db)
    {
        _protector = dp.CreateProtector("Rsx.CredentialVault.v1");
        _db = db;
    }

    private Remaining RemainingFor(Entry e, DateTimeOffset now)
    {
        var m = _db.GetSettings().Mfa;
        return new Remaining(
            m.IdleLogoutMinutes > 0 ? e.LastInput + TimeSpan.FromMinutes(m.IdleLogoutMinutes) - now : null,
            m.MaxSessionHours > 0 ? e.Created + TimeSpan.FromHours(m.MaxSessionHours) - now : null);
    }

    private bool Expired(Entry e, DateTimeOffset now)
    {
        if (now - e.LastSeen > IdleTimeout) return true;
        var r = RemainingFor(e, now);
        return r.Idle <= TimeSpan.Zero || r.Max <= TimeSpan.Zero;
    }

    /// <summary>Používateľ niečo robí (myš, klávesnica v portáli alebo v aplikácii).</summary>
    public void MarkActivity(string id)
    {
        if (_entries.TryGetValue(id, out var e)) e.LastInput = DateTimeOffset.UtcNow;
    }

    public Remaining? GetRemaining(string id)
    {
        if (!_entries.TryGetValue(id, out var e)) return null;
        return RemainingFor(e, DateTimeOffset.UtcNow);
    }

    public string Add(UserIdentity user, string password)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _entries[id] = new Entry { User = user, Password = _protector.Protect(Encoding.UTF8.GetBytes(password)), LastSeen = DateTimeOffset.UtcNow, Created = DateTimeOffset.UtcNow, LastInput = DateTimeOffset.UtcNow };
        return id;
    }

    public bool Touch(string id)
    {
        if (!_entries.TryGetValue(id, out var e)) return false;
        if (Expired(e, DateTimeOffset.UtcNow)) { _entries.TryRemove(id, out _); return false; }
        e.LastSeen = DateTimeOffset.UtcNow;
        return true;
    }

    public (UserIdentity User, string Password)? Get(string id)
    {
        if (!_entries.TryGetValue(id, out var e)) return null;
        return (e.User, Encoding.UTF8.GetString(_protector.Unprotect(e.Password)));
    }

    /// <summary>Údaje o používateľovi bez dešifrovania hesla (na rozhodovanie o prístupe).</summary>
    public UserIdentity? GetUser(string id) => _entries.TryGetValue(id, out var e) ? e.User : null;

    public void Remove(string id) => _entries.TryRemove(id, out _);

    public void Cleanup()
    {
        foreach (var kv in _entries)
            if (Expired(kv.Value, DateTimeOffset.UtcNow)) _entries.TryRemove(kv.Key, out _);
    }

    public int Count => _entries.Count;
}
