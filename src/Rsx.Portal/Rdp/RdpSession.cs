using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace Rsx.Portal.Rdp;

public sealed record RdpConnectOptions(
    string Host, int Port, string Username, string? Domain, string Password, int Width, int Height,
    string? RemoteApp, string? RemoteAppArgs, string? RemoteAppDir, string Security, bool IgnoreCert,
    string ClientName, string? DriveName, string? DrivePath, bool SmartCard = false);

public abstract record RdpEvent;
public sealed record RdpResized(int Width, int Height) : RdpEvent;
public sealed record RdpClipboard(string Text) : RdpEvent;
public sealed record RdpPointer(int HotX, int HotY, int Width, int Height, byte[]? Bgra, bool Default) : RdpEvent;
public sealed record RdpState(int State, uint Code, string? Message) : RdpEvent;
/// <summary>Okno RemoteApp (Deleted = zrušené). Show: 0 skryté, 2 minimalizované, 3 maximalizované, 5 zobrazené.</summary>
public sealed record RdpWindow(bool Deleted, uint Id, uint Owner, uint Style, uint ExStyle, int Show, int X, int Y, int W, int H, string Title) : RdpEvent;
/// <summary>Identifikácia aplikácie okna (AppId z RemoteApp servera, prípadne názov procesu).</summary>
public sealed record RdpWindowApp(uint Id, string AppId, string ProcessImage) : RdpEvent;
/// <summary>Aktívne okno a poradie okien (prvé navrchu); null = server túto časť neposlal.</summary>
public sealed record RdpZOrder(uint? Active, uint[]? Order) : RdpEvent;

public sealed record DirtyRect(int X, int Y, int W, int H)
{
    public int Right => X + W;
    public int Bottom => Y + H;
    public long Area => (long)W * H;
    public DirtyRect Union(DirtyRect o)
    {
        int x = Math.Min(X, o.X), y = Math.Min(Y, o.Y);
        return new DirtyRect(x, y, Math.Max(Right, o.Right) - x, Math.Max(Bottom, o.Bottom) - y);
    }
    public bool Near(DirtyRect o, int margin) =>
        X - margin <= o.Right && o.X - margin <= Right && Y - margin <= o.Bottom && o.Y - margin <= Bottom;
    public bool Intersects(DirtyRect o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
    public bool Contains(DirtyRect o) => X <= o.X && Y <= o.Y && o.Right <= Right && o.Bottom <= Bottom;
}

/// <summary>Posun obsahu obrazovky: oblasť Src sa skopírovala na (Dx, Dy).</summary>
public sealed record CopyRect(DirtyRect Src, int Dx, int Dy)
{
    public DirtyRect Dst => new(Dx, Dy, Src.W, Src.H);
}

/// <summary>
/// Jedno RDP spojenie cez natívnu knižnicu rsxrdp (FreeRDP 3). Beží vo vlastnom vlákne;
/// zmeny obrazu sa zbierajú ako „špinavé“ obdĺžniky a odosielateľ si ich vyberá.
/// </summary>
public sealed unsafe class RdpSession : IDisposable
{
    private IntPtr _handle;
    private GCHandle _self;
    private Thread? _thread;
    private readonly object _dirtyLock = new();
    private readonly List<DirtyRect> _dirty = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly Channel<RdpEvent> _events = Channel.CreateUnbounded<RdpEvent>();
    private bool _disposed;

    public ChannelReader<RdpEvent> Events => _events.Reader;
    public bool Connected { get; private set; }

    public RdpSession()
    {
        _self = GCHandle.Alloc(this);
        var cb = new RsxRdpNative.Callbacks
        {
            OnPaint = &OnPaint,
            OnResize = &OnResize,
            OnClipboard = &OnClipboard,
            OnPointer = &OnPointer,
            OnState = &OnState,
            OnWindow = &OnWindow,
            OnCopy = Environment.GetEnvironmentVariable("RSX_NO_SCRBLT_COPY") == null ? &OnCopy : null,
            OnScard = &OnScard,
        };
        _handle = RsxRdpNative.Create(&cb, GCHandle.ToIntPtr(_self));
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("FreeRDP kontext sa nepodarilo vytvoriť.");
    }

    public void Start(RdpConnectOptions o)
    {
        _thread = new Thread(() => RunNative(o)) { IsBackground = true, Name = "rsxrdp" };
        _thread.Start();
    }

    private void RunNative(RdpConnectOptions o)
    {
        var allocs = new List<IntPtr>();
        IntPtr S(string? s)
        {
            if (s == null) return IntPtr.Zero;
            var p = Marshal.StringToCoTaskMemUTF8(s);
            allocs.Add(p);
            return p;
        }
        try
        {
            var p = new RsxRdpNative.Params
            {
                Host = S(o.Host), Port = o.Port, Username = S(o.Username), Domain = S(o.Domain), Password = S(o.Password),
                Width = o.Width, Height = o.Height, RemoteApp = S(o.RemoteApp), RemoteAppArgs = S(o.RemoteAppArgs),
                RemoteAppDir = S(o.RemoteAppDir), Security = S(o.Security), IgnoreCert = o.IgnoreCert ? 1 : 0,
                ClientName = S(o.ClientName), DriveName = S(o.DriveName), DrivePath = S(o.DrivePath),
                SmartCard = o.SmartCard ? 1 : 0,
            };
            RsxRdpNative.Run(_handle, &p);
        }
        catch (Exception ex)
        {
            _events.Writer.TryWrite(new RdpState(2, 0xFFFFFFFF, ex.Message));
        }
        finally
        {
            foreach (var a in allocs)
            {
                // heslo prepíšeme nulami pred uvoľnením
                int len = 0;
                while (Marshal.ReadByte(a, len) != 0) len++;
                for (int i = 0; i < len; i++) Marshal.WriteByte(a, i, 0);
                Marshal.FreeCoTaskMem(a);
            }
            Connected = false;
            _events.Writer.TryComplete();
            _signal.Release();
        }
    }

    // ---------- Vstup ----------
    public void Mouse(int x, int y, int buttons) { if (Connected) RsxRdpNative.Mouse(_handle, x, y, buttons); }
    public void Key(KeyMapper.KeyAction a, bool down)
    {
        if (!Connected) return;
        if (a.Unicode) RsxRdpNative.KeyUnicode(_handle, a.Code, down ? 1 : 0);
        else RsxRdpNative.KeyScancode(_handle, a.Code, a.Extended ? 1 : 0, down ? 1 : 0);
    }
    /// <summary>Stav prepínačov klávesnice z prehliadača (1 Scroll, 2 Num, 4 Caps Lock).</summary>
    public void SyncLocks(uint flags) { if (Connected) RsxRdpNative.KeySync(_handle, flags & 7); }
    public void Resize(int w, int h) { if (Connected) RsxRdpNative.Resize(_handle, w, h); }
    public void SetClipboard(string text) => RsxRdpNative.SetClipboard(_handle, text);
    /// <summary>Spustí ďalšiu RemoteApp v tomto spojení.</summary>
    public bool Exec(string program, string? args, string? dir) => Connected && RsxRdpNative.Exec(_handle, program, args, dir) == 0;
    /// <summary>1 aktivovať, 2 minimalizovať, 3 maximalizovať, 4 obnoviť, 5 zavrieť.</summary>
    public void WindowCommand(uint id, int cmd) { if (Connected) RsxRdpNative.WindowCommand(_handle, id, cmd); }
    public void Stop() { if (_handle != IntPtr.Zero) RsxRdpNative.Stop(_handle); }

    // ---------- Obraz ----------
    public Task<bool> WaitForChangeAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    public List<DirtyRect> TakeDirty() => TakeUpdates(out _);

    /// <summary>Vyberie zmenené oblasti a posuny obsahu (posuny treba v prehliadači použiť pred zmenami).</summary>
    public List<DirtyRect> TakeUpdates(out List<CopyRect> copies)
    {
        lock (_dirtyLock)
        {
            var list = _dirty.ToList();
            _dirty.Clear();
            copies = _copies.ToList();
            _copies.Clear();
            return list;
        }
    }

    private readonly List<CopyRect> _copies = new();

    /// <summary>
    /// Posun obsahu zo servera. Prehliadač ho môže skopírovať sám, len ak má zdrojovú oblasť aktuálnu
    /// (nečaká na ňu žiadna neodoslaná zmena); inak sa cieľ pošle ako bežná zmena.
    /// </summary>
    private void AddCopy(CopyRect c)
    {
        bool asDirty;
        lock (_dirtyLock)
        {
            asDirty = _dirty.Any(d => d.Intersects(c.Src)) || _copies.Count >= 64;
            if (!asDirty) _copies.Add(c);
        }
        Interlocked.Increment(ref _copyCount);
        if (asDirty) AddDirty(c.Dst);
        else
        {
            MarkTilesReported(c.Dst);
            if (_signal.CurrentCount == 0) _signal.Release();
        }
    }

    private long _copyCount;
    /// <summary>Počet posunov obsahu zo servera (meranie výkonu).</summary>
    public long Copies => Interlocked.Read(ref _copyCount);

    /// <summary>Dlaždice celé pokryté nahlásenou zmenou pri najbližšej kontrole obrazu preskočíme (už sa posielajú).</summary>
    private void MarkTilesReported(DirtyRect r)
    {
        var hashes = _tileHashes;
        int cols = _tileCols, rows = _tileRows, fw = _tileFbW, fh = _tileFbH;
        if (hashes == null || hashes.Length < cols * rows) return;
        int tx0 = (r.X + Tile - 1) / Tile, ty0 = (r.Y + Tile - 1) / Tile;
        for (int ty = Math.Max(0, ty0); ty < rows; ty++)
        {
            int bottom = Math.Min((ty + 1) * Tile, fh);
            if (bottom > r.Bottom) break;
            for (int tx = Math.Max(0, tx0); tx < cols; tx++)
            {
                int right = Math.Min((tx + 1) * Tile, fw);
                if (right > r.Right) break;
                hashes[ty * cols + tx] = TileReported;
            }
        }
    }
    private const ulong TileReported = 2; // párne číslo – skutočný hash je vždy nepárny

    /// <summary>Skopíruje oblasti z framebufferu (pod zámkom FreeRDP) a vráti (obdĺžnik, BGRX dáta, stride).</summary>
    public List<(DirtyRect Rect, byte[] Data, int Stride)> Capture(List<DirtyRect> rects, out int fbWidth, out int fbHeight)
    {
        var result = new List<(DirtyRect, byte[], int)>();
        byte* fb = RsxRdpNative.FbLock(_handle, out fbWidth, out fbHeight, out int stride);
        try
        {
            if (fb == null) return result;
            foreach (var r0 in rects)
            {
                int x = Math.Clamp(r0.X, 0, fbWidth), y = Math.Clamp(r0.Y, 0, fbHeight);
                int w = Math.Min(r0.Right, fbWidth) - x, h = Math.Min(r0.Bottom, fbHeight) - y;
                if (w <= 0 || h <= 0) continue;
                var data = new byte[w * 4 * h];
                for (int row = 0; row < h; row++)
                    new ReadOnlySpan<byte>(fb + (long)(y + row) * stride + x * 4, w * 4).CopyTo(data.AsSpan(row * w * 4));
                result.Add((new DirtyRect(x, y, w, h), data, w * 4));
            }
        }
        finally { RsxRdpNative.FbUnlock(_handle); }
        return result;
    }

    // ---------- Kontrola zmien celého obrazu ----------
    // Niektoré kreslenie (najmä RemoteApp okná) neprejde cez EndPaint/invalid región, takže by sa do prehliadača
    // nedostalo. Preto pravidelne porovnávame framebuffer po dlaždiciach a zmenené dlaždice pridáme medzi zmeny.
    private const int Tile = 64;
    private ulong[]? _tileHashes;
    private int _tileCols, _tileRows, _tileFbW, _tileFbH;

    /// <summary>Porovná framebuffer s posledným stavom a vráti počet zmenených dlaždíc (tie pridá do zmien).</summary>
    public int ScanForChanges()
    {
        if (!Connected) return 0;
        var changed = new List<DirtyRect>();
        byte* fb = RsxRdpNative.FbLock(_handle, out int w, out int h, out int stride);
        try
        {
            if (fb == null || w <= 0 || h <= 0) return 0;
            if (_tileHashes == null || w != _tileFbW || h != _tileFbH)
            {
                _tileFbW = w; _tileFbH = h;
                _tileCols = (w + Tile - 1) / Tile; _tileRows = (h + Tile - 1) / Tile;
                _tileHashes = new ulong[_tileCols * _tileRows];
            }
            for (int ty = 0; ty < _tileRows; ty++)
            {
                int y0 = ty * Tile, th = Math.Min(Tile, h - y0);
                for (int tx = 0; tx < _tileCols; tx++)
                {
                    int x0 = tx * Tile, tw = Math.Min(Tile, w - x0);
                    ulong hash = 14695981039346656037UL;
                    for (int row = 0; row < th; row++)
                    {
                        ulong* p = (ulong*)(fb + (long)(y0 + row) * stride + x0 * 4);
                        int n = tw / 2; // 2 pixely (BGRX) = 8 bajtov
                        for (int i = 0; i < n; i++) hash = (hash ^ p[i]) * 1099511628211UL;
                        if ((tw & 1) != 0) hash = (hash ^ *(uint*)(p + n)) * 1099511628211UL;
                    }
                    hash |= 1; // 0 = ešte nikdy neodoslané
                    ref ulong slot = ref _tileHashes[ty * _tileCols + tx];
                    if (slot == TileReported) slot = hash; // zmena už išla cez hlásenie zo servera
                    else if (slot != hash) { slot = hash; changed.Add(new DirtyRect(x0, y0, tw, th)); }
                }
            }
        }
        finally { RsxRdpNative.FbUnlock(_handle); }
        foreach (var r in changed) AddDirty(r);
        return changed.Count;
    }

    private void AddDirty(DirtyRect r)
    {
        lock (_dirtyLock)
        {
            for (int i = 0; i < _dirty.Count; i++)
            {
                if (_dirty[i].Near(r, 16))
                {
                    r = _dirty[i].Union(r);
                    _dirty.RemoveAt(i);
                    i = -1; // znova prejsť, zlúčený obdĺžnik môže zasiahnuť ďalšie
                }
            }
            _dirty.Add(r);
            if (_dirty.Count > 12)
            {
                var all = _dirty.Aggregate((a, b) => a.Union(b));
                _dirty.Clear();
                _dirty.Add(all);
            }
        }
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    // ---------- Callbacky z natívneho vlákna ----------
    private static RdpSession? From(IntPtr user) => GCHandle.FromIntPtr(user).Target as RdpSession;

    /// <summary>Vybaví volanie čipovej karty zo servera (požiadavka, časový limit) → odpoveď alebo null pri chybe prenosu.</summary>
    public Func<byte[], TimeSpan, byte[]?>? SmartCardHandler { get; set; }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnScard(IntPtr user, byte* req, uint reqLen, byte* resp, uint cap, uint* respLen, uint timeoutMs)
    {
        try
        {
            var handler = From(user)?.SmartCardHandler;
            if (handler == null || reqLen > 1024 * 1024) return -1;
            var request = new ReadOnlySpan<byte>(req, (int)reqLen).ToArray();
            var answer = handler(request, TimeSpan.FromMilliseconds(Math.Min(timeoutMs, 120_000u)));
            Array.Clear(request);
            if (answer == null) return -1;
            if (answer.Length > cap) { Array.Clear(answer); return -2; }
            answer.CopyTo(new Span<byte>(resp, (int)cap));
            *respLen = (uint)answer.Length;
            Array.Clear(answer);
            return 0;
        }
        catch (Exception)
        {
            return -1; // výnimka nesmie prejsť do natívneho kódu
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnPaint(IntPtr user, int x, int y, int w, int h)
    {
        var s = From(user);
        if (s == null) return;
        Interlocked.Increment(ref s._paints);
        if (Interlocked.Read(ref s._inputMark) > 0) Interlocked.CompareExchange(ref s._firstPaintAfterInput, Environment.TickCount64, 0);
        var r = new DirtyRect(x, y, w, h);
        s.AddDirty(r);
        s.MarkTilesReported(r);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnCopy(IntPtr user, int sx, int sy, int w, int h, int dx, int dy)
        => From(user)?.AddCopy(new CopyRect(new DirtyRect(sx, sy, w, h), dx, dy));

    private long _paints, _inputMark, _firstPaintAfterInput;
    /// <summary>Používateľ niečo stlačil – zmeriame, kedy server prvýkrát prekreslí obraz.</summary>
    public void MarkInput()
    {
        Interlocked.Exchange(ref _firstPaintAfterInput, 0);
        Interlocked.Exchange(ref _inputMark, Environment.TickCount64);
    }
    /// <summary>Čas prvého prekreslenia po poslednom vstupe (0 = ešte nebolo).</summary>
    public long TakeFirstPaintAfterInput()
    {
        long p = Interlocked.Read(ref _firstPaintAfterInput);
        if (p > 0) Interlocked.Exchange(ref _inputMark, 0);
        return p;
    }
    /// <summary>Počet vykreslení zo servera (meranie výkonu).</summary>
    public long Paints => Interlocked.Read(ref _paints);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnResize(IntPtr user, int w, int h)
    {
        var s = From(user);
        if (s == null) return;
        s._events.Writer.TryWrite(new RdpResized(w, h));
        s.AddDirty(new DirtyRect(0, 0, w, h));
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnClipboard(IntPtr user, IntPtr utf8)
    {
        var text = Marshal.PtrToStringUTF8(utf8);
        if (text != null) From(user)?._events.Writer.TryWrite(new RdpClipboard(text.TrimEnd('\0')));
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnPointer(IntPtr user, int hotX, int hotY, int w, int h, IntPtr bgra)
    {
        var s = From(user);
        if (s == null) return;
        byte[]? data = null;
        if (bgra != IntPtr.Zero && w > 0 && h > 0)
        {
            data = new byte[w * h * 4];
            Marshal.Copy(bgra, data, 0, data.Length);
        }
        s._events.Writer.TryWrite(new RdpPointer(hotX, hotY, w, h, data, hotX < 0));
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnState(IntPtr user, int state, uint code, IntPtr message)
    {
        var s = From(user);
        if (s == null) return;
        if (state == 1) s.Connected = true;
        if (state == 2) s.Connected = false;
        s._events.Writer.TryWrite(new RdpState(state, code, Marshal.PtrToStringUTF8(message)));
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnWindow(IntPtr user, int op, uint id, uint owner, uint style, uint exStyle, int show, int x, int y, int w, int h, IntPtr title)
    {
        var s = From(user);
        if (s == null) return;
        var text = Marshal.PtrToStringUTF8(title) ?? "";
        RdpEvent ev = op switch
        {
            2 => ParseAppId(id, text),
            3 => ParseZOrder(text),
            _ => new RdpWindow(op == 1, id, owner, style, exStyle, show, x, y, w, h, text),
        };
        s._events.Writer.TryWrite(ev);
    }

    internal static RdpWindowApp ParseAppId(uint id, string text)
    {
        int bar = text.IndexOf('|');
        return bar < 0 ? new RdpWindowApp(id, text, "") : new RdpWindowApp(id, text[..bar], text[(bar + 1)..]);
    }

    internal static RdpZOrder ParseZOrder(string text)
    {
        var parts = text.Split(';', 2);
        uint? active = parts[0].StartsWith('-') || !uint.TryParse(parts[0], out var a) ? null : a;
        uint[]? order = parts.Length < 2 || parts[1] == "-" ? null
            : parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => uint.TryParse(v, out var n) ? n : 0).Where(n => n != 0).ToArray();
        return new RdpZOrder(active, order);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _thread?.Join(TimeSpan.FromSeconds(10));
        if (_thread == null || !_thread.IsAlive)
        {
            RsxRdpNative.Free(_handle);
            _handle = IntPtr.Zero;
            _self.Free();
        }
    }
}
