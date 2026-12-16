using System.Collections.Concurrent;

namespace Rsx.Portal.Guac;

public sealed record ConnectionRequest(int Width, int Height, int Dpi, string[] AudioMimetypes, string[] ImageMimetypes, string? Timezone);

public sealed class ActiveTunnel
{
    public required string Id { get; init; }
    public required string Username { get; init; }
    public required string AppId { get; init; }
    public required string AppName { get; init; }
    public string? ClientIp { get; init; }
    /// <summary>Prihlásenie do portálu, z ktorého spojenie vzniklo.</summary>
    public string? SessionId { get; init; }
    private volatile bool _loggedOut;
    /// <summary>Spojenie sa končí, lebo sa používateľ odhlásil (alebo prihlásenie vypršalo).</summary>
    public bool LoggedOut { get => _loggedOut; set => _loggedOut = value; }
    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
    public CancellationTokenSource Cts { get; } = new();
}

/// <summary>Zoznam aktívnych spojení (pre admina: prehľad a odpojenie).</summary>
public sealed class TunnelRegistry
{
    private readonly ConcurrentDictionary<string, ActiveTunnel> _tunnels = new();
    public void Add(ActiveTunnel t) => _tunnels[t.Id] = t;
    public void Remove(string id) => _tunnels.TryRemove(id, out _);
    public IReadOnlyList<ActiveTunnel> List() => _tunnels.Values.OrderBy(t => t.Started).ToList();
    /// <summary>Odpojí všetky spojenia jedného prihlásenia (odhlásenie z portálu). Vráti ich počet.</summary>
    public int KillSession(string sessionId)
    {
        int n = 0;
        foreach (var t in _tunnels.Values.Where(t => t.SessionId == sessionId))
        {
            t.LoggedOut = true;
            t.Cts.Cancel();
            n++;
        }
        return n;
    }

    public bool Kill(string id)
    {
        if (!_tunnels.TryGetValue(id, out var t)) return false;
        t.Cts.Cancel();
        return true;
    }
}

