using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace Rsx.Portal.Auth;

/// <summary>
/// Drží heslo prihláseného používateľa len v pamäti (šifrované), aby ho portál mohol odovzdať RDP (pass-through).
/// Nikdy sa nezapisuje na disk; pri odhlásení, nečinnosti alebo reštarte služby sa zahodí.
/// </summary>
public sealed class CredentialVault
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly IDataProtector _protector;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromHours(10);

    private sealed class Entry
    {
        public required UserIdentity User { get; init; }
        public required byte[] Password { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public DateTimeOffset Created { get; init; }
    }

    public CredentialVault(IDataProtectionProvider dp)
    {
        _protector = dp.CreateProtector("Rsx.CredentialVault.v1");
    }

    public string Add(UserIdentity user, string password)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _entries[id] = new Entry { User = user, Password = _protector.Protect(Encoding.UTF8.GetBytes(password)), LastSeen = DateTimeOffset.UtcNow, Created = DateTimeOffset.UtcNow };
        return id;
    }

    public bool Touch(string id)
    {
        if (!_entries.TryGetValue(id, out var e)) return false;
        if (DateTimeOffset.UtcNow - e.LastSeen > IdleTimeout) { _entries.TryRemove(id, out _); return false; }
        e.LastSeen = DateTimeOffset.UtcNow;
        return true;
    }

    public (UserIdentity User, string Password)? Get(string id)
    {
        if (!_entries.TryGetValue(id, out var e)) return null;
        return (e.User, Encoding.UTF8.GetString(_protector.Unprotect(e.Password)));
    }

    public UserIdentity? GetUser(string id) => _entries.TryGetValue(id, out var e) ? e.User : null;

    public void Remove(string id) => _entries.TryRemove(id, out _);

    public void Cleanup()
    {
        foreach (var kv in _entries)
            if (DateTimeOffset.UtcNow - kv.Value.LastSeen > IdleTimeout) _entries.TryRemove(kv.Key, out _);
    }

    public int Count => _entries.Count;
}
