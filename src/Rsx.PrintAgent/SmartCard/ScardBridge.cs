namespace Rsx.PrintAgent.SmartCard;

/// <summary>Stav jednej čítačky pre SCardGetStatusChange.</summary>
public sealed class ScardReaderState
{
    public string Reader { get; set; } = "";
    public uint CurrentState { get; set; }
    public uint EventState { get; set; }
    public byte[] Atr { get; set; } = Array.Empty<byte>();
}

/// <summary>Volania WinSCard (na Windows winscard.dll, v testoch náhrada).</summary>
public interface IWinSCard
{
    int EstablishContext(uint scope, out ulong context);
    int ReleaseContext(ulong context);
    int IsValidContext(ulong context);
    int ListReaders(ulong context, string[]? groups, out string[] readers);
    int ListReaderGroups(ulong context, out string[] groups);
    int GetStatusChange(ulong context, uint timeoutMs, ScardReaderState[] states);
    int Cancel(ulong context);
    int Connect(ulong context, string reader, uint shareMode, uint preferredProtocols, out ulong card, out uint activeProtocol);
    int Reconnect(ulong card, uint shareMode, uint preferredProtocols, uint initialization, out uint activeProtocol);
    int Disconnect(ulong card, uint disposition);
    int BeginTransaction(ulong card);
    int EndTransaction(ulong card, uint disposition);
    int Status(ulong card, out string[] readers, out uint state, out uint protocol, out byte[] atr);
    int Transmit(ulong card, uint protocol, byte[] send, int receiveMax, out uint receiveProtocol, out byte[] receive);
    int Control(ulong card, uint code, byte[] input, int outputMax, out byte[] output);
    int GetAttrib(ulong card, uint attribute, out byte[] value);
    int SetAttrib(ulong card, uint attribute, byte[] value);
    int GetDeviceTypeId(ulong context, string reader, out uint type);
}

/// <summary>
/// Vykonáva požiadavky protokolu pre jedno spojenie s portálom. Pozná len kontexty a karty, ktoré sám otvoril
/// (cudzí handle odmietne) a pri ukončení spojenia všetko zavrie. Obsah APDU nikam nezapisuje.
/// </summary>
public sealed class ScardBridge(IWinSCard api) : IDisposable
{
    private const uint LeaveCard = 0; // SCARD_LEAVE_CARD
    private const uint MaxWaitMs = 30_000; // jedno čakanie na zmenu stavu (rsxscard ho delí na 5 s)
    private const int MaxReceive = 128 * 1024;

    private readonly object _gate = new();
    private readonly HashSet<ulong> _contexts = new();
    private readonly Dictionary<ulong, ulong> _cards = new(); // karta → kontext
    private bool _disposed;

    public long Calls { get; private set; }

    public byte[] Handle(byte[] request)
    {
        var r = new ScardReader(request);
        var version = r.U8();
        var op = (ScardOp)r.U8();
        r.U8(); r.U8();
        if (r.Failed || version != ScardProtocol.Version) return Error(ScardError.InvalidParameter);
        lock (_gate) { if (_disposed) return Error(ScardError.NoService); Calls++; }
        try
        {
            var w = new ScardWriter();
            int rc = Execute(op, r, w);
            if (r.Failed) return Error(ScardError.InvalidParameter);
            if (rc != ScardError.Success) return Error(rc);
            var body = w.ToArray();
            var resp = new byte[4 + body.Length];
            body.CopyTo(resp, 4);
            return resp; // prvé 4 bajty = 0 (úspech)
        }
        catch (Exception)
        {
            return Error(ScardError.InternalError);
        }
    }

    private static byte[] Error(int rc) => new ScardWriter().I32(rc).ToArray();

    private bool OwnsContext(ulong c) { lock (_gate) return _contexts.Contains(c); }
    private bool OwnsCard(ulong h) { lock (_gate) return _cards.ContainsKey(h); }

    private int Execute(ScardOp op, ScardReader r, ScardWriter w)
    {
        switch (op)
        {
            case ScardOp.EstablishContext:
            {
                var scope = r.U32();
                if (r.Failed) return ScardError.InvalidParameter;
                int rc = api.EstablishContext(scope, out var ctx);
                if (rc == ScardError.Success)
                {
                    lock (_gate) _contexts.Add(ctx);
                    w.U64(ctx);
                }
                return rc;
            }
            case ScardOp.ReleaseContext:
            {
                var ctx = r.U64();
                if (!OwnsContext(ctx)) return ScardError.InvalidHandle;
                lock (_gate)
                {
                    _contexts.Remove(ctx);
                    foreach (var card in _cards.Where(kv => kv.Value == ctx).Select(kv => kv.Key).ToList()) _cards.Remove(card);
                }
                return api.ReleaseContext(ctx);
            }
            case ScardOp.IsValidContext:
            {
                var ctx = r.U64();
                return OwnsContext(ctx) ? api.IsValidContext(ctx) : ScardError.InvalidHandle;
            }
            case ScardOp.ListReaders:
            {
                var ctx = r.U64();
                var groups = r.List();
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsContext(ctx)) return ScardError.InvalidHandle;
                int rc = api.ListReaders(ctx, groups.Length == 0 ? null : groups, out var readers);
                if (rc == ScardError.Success) w.List(readers);
                return rc;
            }
            case ScardOp.ListReaderGroups:
            {
                var ctx = r.U64();
                if (!OwnsContext(ctx)) return ScardError.InvalidHandle;
                int rc = api.ListReaderGroups(ctx, out var groups);
                if (rc == ScardError.Success) w.List(groups);
                return rc;
            }
            case ScardOp.GetStatusChange:
            {
                var ctx = r.U64();
                var timeout = Math.Min(r.U32(), MaxWaitMs);
                var n = r.U32();
                if (r.Failed || n > 32) return ScardError.InvalidParameter;
                var states = new ScardReaderState[n];
                for (int i = 0; i < n; i++)
                    states[i] = new ScardReaderState { Reader = r.Str(), CurrentState = r.U32(), Atr = r.Bytes(36) };
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsContext(ctx)) return ScardError.InvalidHandle;
                int rc = api.GetStatusChange(ctx, timeout, states);
                if (rc == ScardError.Success)
                    foreach (var s in states) w.U32(s.EventState).Bytes(s.Atr.Length > 36 ? s.Atr.AsSpan(0, 36) : s.Atr);
                return rc;
            }
            case ScardOp.Cancel:
            {
                var ctx = r.U64();
                return OwnsContext(ctx) ? api.Cancel(ctx) : ScardError.InvalidHandle;
            }
            case ScardOp.Connect:
            {
                var ctx = r.U64();
                var reader = r.Str();
                var share = r.U32();
                var pref = r.U32();
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsContext(ctx)) return ScardError.InvalidHandle;
                int rc = api.Connect(ctx, reader, share, pref, out var card, out var proto);
                if (rc == ScardError.Success)
                {
                    lock (_gate) _cards[card] = ctx;
                    w.U64(card).U32(proto);
                }
                return rc;
            }
            case ScardOp.Reconnect:
            {
                var card = r.U64();
                var share = r.U32();
                var pref = r.U32();
                var init = r.U32();
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsCard(card)) return ScardError.InvalidHandle;
                int rc = api.Reconnect(card, share, pref, init, out var proto);
                if (rc == ScardError.Success) w.U32(proto);
                return rc;
            }
            case ScardOp.Disconnect:
            {
                var card = r.U64();
                var disp = r.U32();
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsCard(card)) return ScardError.InvalidHandle;
                lock (_gate) _cards.Remove(card);
                return api.Disconnect(card, disp);
            }
            case ScardOp.BeginTransaction:
            {
                var card = r.U64();
                return OwnsCard(card) ? api.BeginTransaction(card) : ScardError.InvalidHandle;
            }
            case ScardOp.EndTransaction:
            {
                var card = r.U64();
                var disp = r.U32();
                if (r.Failed) return ScardError.InvalidParameter;
                return OwnsCard(card) ? api.EndTransaction(card, disp) : ScardError.InvalidHandle;
            }
            case ScardOp.Status:
            {
                var card = r.U64();
                if (!OwnsCard(card)) return ScardError.InvalidHandle;
                int rc = api.Status(card, out var readers, out var state, out var proto, out var atr);
                if (rc == ScardError.Success) w.List(readers).U32(state).U32(proto).Bytes(atr);
                return rc;
            }
            case ScardOp.Transmit:
            {
                var card = r.U64();
                var proto = r.U32();
                var send = r.Bytes(64 * 1024 + 16);
                var max = (int)Math.Min(r.U32(), MaxReceive);
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsCard(card)) return ScardError.InvalidHandle;
                int rc = api.Transmit(card, proto, send, max, out var recvProto, out var recv);
                Array.Clear(send); // môže obsahovať PIN
                if (rc == ScardError.Success) w.U32(recvProto).Bytes(recv);
                return rc;
            }
            case ScardOp.Control:
            {
                var card = r.U64();
                var code = r.U32();
                var input = r.Bytes(64 * 1024);
                var max = (int)Math.Min(r.U32(), MaxReceive);
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsCard(card)) return ScardError.InvalidHandle;
                int rc = api.Control(card, code, input, max, out var output);
                Array.Clear(input); // napr. PIN pri čítačkách s klávesnicou
                if (rc == ScardError.Success) w.Bytes(output);
                return rc;
            }
            case ScardOp.GetAttrib:
            {
                var card = r.U64();
                var attr = r.U32();
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsCard(card)) return ScardError.InvalidHandle;
                int rc = api.GetAttrib(card, attr, out var value);
                if (rc == ScardError.Success) w.Bytes(value);
                return rc;
            }
            case ScardOp.SetAttrib:
            {
                var card = r.U64();
                var attr = r.U32();
                var value = r.Bytes(64 * 1024);
                if (r.Failed) return ScardError.InvalidParameter;
                return OwnsCard(card) ? api.SetAttrib(card, attr, value) : ScardError.InvalidHandle;
            }
            case ScardOp.GetDeviceTypeId:
            {
                var ctx = r.U64();
                var reader = r.Str();
                if (r.Failed) return ScardError.InvalidParameter;
                if (!OwnsContext(ctx)) return ScardError.InvalidHandle;
                int rc = api.GetDeviceTypeId(ctx, reader, out var type);
                if (rc == ScardError.Success) w.U32(type);
                return rc;
            }
            default:
                return ScardError.UnsupportedFeature;
        }
    }

    /// <summary>Spojenie s portálom skončilo: zruší čakania, odpojí karty a zavrie kontexty.</summary>
    public void Dispose()
    {
        List<ulong> contexts, cards;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            contexts = _contexts.ToList();
            cards = _cards.Keys.ToList();
            _contexts.Clear();
            _cards.Clear();
        }
        foreach (var c in contexts) { try { api.Cancel(c); } catch { } }
        foreach (var h in cards) { try { api.Disconnect(h, LeaveCard); } catch { } }
        foreach (var c in contexts) { try { api.ReleaseContext(c); } catch { } }
    }
}
