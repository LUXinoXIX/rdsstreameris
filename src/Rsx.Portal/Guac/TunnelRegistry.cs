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
    public bool Kill(string id)
    {
        if (!_tunnels.TryGetValue(id, out var t)) return false;
        t.Cts.Cancel();
        return true;
    }
}

