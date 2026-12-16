using System.Collections.Concurrent;

namespace Rsx.Portal.Rdp;

/// <summary>Volanie čipovej karty zo servera, ktoré má prehliadač odovzdať lokálnemu agentovi.</summary>
public sealed record RdpScardRequest(int Id, byte[] Request) : RdpEvent;

/// <summary>
/// Prepája volania WinSCard z RDP jadra (rsxscard.dll, vlákno FreeRDP) s prehliadačom: požiadavku pošle
/// aktívnej karte prehliadača a čaká na odpoveď od agenta. Obsah (APDU, PIN) sa nikde nezapisuje do logu.
/// </summary>
public sealed class SmartCardRelay
{
    private readonly ConcurrentDictionary<int, (object Target, TaskCompletionSource<byte[]?> Done)> _pending = new();
    private int _next;
    private long _calls, _failures;

    public long Calls => Interlocked.Read(ref _calls);
    public long Failures => Interlocked.Read(ref _failures);

    /// <summary>
    /// Pošle požiadavku cez <paramref name="post"/> (vráti cieľ, napr. kartu prehliadača, alebo null, ak nie je komu)
    /// a čaká na odpoveď. Vráti null pri chybe prenosu alebo vypršaní času. Volá sa z natívneho vlákna – blokuje.
    /// </summary>
    public byte[]? Call(byte[] request, TimeSpan timeout, Func<RdpScardRequest, object?> post)
    {
        Interlocked.Increment(ref _calls);
        var id = Interlocked.Increment(ref _next) & int.MaxValue;
        var done = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var placeholder = new object();
        _pending[id] = (placeholder, done);
        try
        {
            var target = post(new RdpScardRequest(id, request));
            if (target == null) { Interlocked.Increment(ref _failures); return null; }
            _pending[id] = (target, done);
            if (done.Task.Wait(timeout) && done.Task.Result is { } answer) return answer;
            Interlocked.Increment(ref _failures);
            return null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Odpoveď z prehliadača (null = agent nie je dostupný).</summary>
    public void Complete(int id, byte[]? response)
    {
        if (_pending.TryGetValue(id, out var p)) p.Done.TrySetResult(response);
    }

    /// <summary>Karta prehliadača sa odpojila: jej rozbehnuté volania skončia chybou hneď, nie po vypršaní času.</summary>
    public void FailFor(object target)
    {
        foreach (var kv in _pending)
            if (ReferenceEquals(kv.Value.Target, target)) kv.Value.Done.TrySetResult(null);
    }

    public void FailAll()
    {
        foreach (var kv in _pending) kv.Value.Done.TrySetResult(null);
    }
}
