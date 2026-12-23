using System.Text.Json;
using System.Threading.Channels;
using Rsx.Portal.Apps;

namespace Rsx.Portal.Rdp;

/// <summary>
/// Zdieľané RDP spojenia: karty prehliadača z toho istého prihlásenia používajú jedno RDP spojenie
/// (ako mstsc pri viacerých RemoteApp). Ďalšia aplikácia sa spustí v existujúcom spojení a každá karta
/// zobrazuje len okná svojej aplikácie – inak by druhé spojenie prevzalo reláciu a prvá karta by spadla.
/// </summary>
public sealed class RdpHub(ILogger<RdpHub> log)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SharedRdp> _shared = new();

    /// <summary>
    /// Pripojí kartu k existujúcemu spojeniu alebo vytvorí nové. Pri novom spojení zavolá <paramref name="start"/>
    /// (spustí RDP s aplikáciou karty). Vyhodí výnimku, ak natívna knižnica nie je dostupná.
    /// </summary>
    public RdpViewer Attach(string key, AppDefinition app, Action<RdpSession> start)
    {
        lock (_gate)
        {
            if (_shared.TryGetValue(key, out var existing))
            {
                var reason = SharedRdp.JoinBlocker(existing.Finished, existing.Ended, existing.Session.Running, existing.Connected,
                    Environment.TickCount64 - existing.CreatedAt);
                if (reason == null)
                {
                    log.LogInformation("Aplikácia {App} sa pripája do existujúceho RDP spojenia (karty: {Count}, pripojené {Age} s)",
                        app.Id, existing.ViewerCount + 1, (Environment.TickCount64 - existing.CreatedAt) / 1000);
                    return existing.AddViewer(app, launch: true);
                }
                // Mŕtve alebo zaseknuté spojenie: nová karta by sa pripojila do ničoho. Necháme ho dobehnúť pre jeho karty
                // a pre túto kartu otvoríme nové spojenie.
                if (!existing.Finished)
                    log.LogWarning("Existujúce RDP spojenie sa pre {App} nepoužije ({Reason}, karty: {Count}), otváram nové",
                        app.Id, reason, existing.ViewerCount);
                _shared.Remove(key);
            }
            var shared = new SharedRdp(key, new RdpSession(), log, OnFinished);
            _shared[key] = shared;
            var viewer = shared.AddViewer(app, launch: false);
            try { start(shared.Session); }
            catch { _shared.Remove(key); throw; }
            shared.StartPump();
            return viewer;
        }
    }

    public void Detach(RdpViewer viewer)
    {
        bool dispose;
        lock (_gate)
        {
            dispose = viewer.Shared.RemoveViewer(viewer);
            if (dispose && _shared.TryGetValue(viewer.Shared.Key, out var s) && s == viewer.Shared) _shared.Remove(viewer.Shared.Key);
        }
        if (dispose)
        {
            log.LogInformation("RDP spojenie už nepoužíva žiadna karta, ukončujem ho");
            _ = Task.Run(viewer.Shared.Dispose);
        }
    }

    private void OnFinished(SharedRdp shared)
    {
        lock (_gate)
        {
            if (_shared.TryGetValue(shared.Key, out var s) && s == shared) _shared.Remove(shared.Key);
        }
    }
}

/// <summary>Jedno RDP spojenie a karty, ktoré ho používajú.</summary>
public sealed class SharedRdp
{
    private readonly object _gate = new();
    private readonly List<RdpViewer> _viewers = new();
    private readonly Dictionary<uint, RdpWindow> _windows = new();
    private readonly Dictionary<uint, string> _windowApp = new();     // id okna → id aplikácie portálu ("" = cudzia aplikácia)
    private readonly Dictionary<string, AppDefinition> _apps = new(); // aplikácie spustené v tomto spojení
    private readonly List<(string AppId, long At)> _launches = new();  // nedávne spustenia (dočasné priradenie okien)
    private readonly Dictionary<uint, string> _windowLaunch = new();  // id okna → aplikácia spustená tesne pred ním (len na zakrytie)
    private readonly List<AppDefinition> _pendingExec = new();         // spustiť po pripojení
    private uint[] _zOrder = Array.Empty<uint>();
    private uint _active; // aktívne okno RemoteApp (má fokus) – zvýrazní sa v lište okien
    private RdpPointer? _pointer;
    private RdpResized? _size;
    private readonly ILogger _log;
    private readonly Action<SharedRdp> _onFinished;
    // Záložná kontrola celého obrazu (zmeny mimo invalid regiónu FreeRDP); hlavná cesta sú hlásenia z EndPaint.
    private const int ScanIntervalMs = 1000;
    private const long LaunchWindowMs = 20_000;
    // Okno programu, ktorý nevieme priradiť podľa .exe (napr. spúšťač), patrí na zakrytie aplikácii spustenej pred ním.
    private const long LaunchAttributionMs = 180_000;

    public string Key { get; }
    public RdpSession Session { get; }
    public bool Connected { get; private set; }
    public bool Finished { get; private set; }
    /// <summary>Server spojenie ukončil (RDP stav 2/3); vlákno ešte môže dobiehať.</summary>
    public bool Ended { get; private set; }
    public long CreatedAt { get; } = Environment.TickCount64;
    /// <summary>Najdlhší čas, počas ktorého sa nová karta môže pridať k ešte nepripojenému spojeniu.</summary>
    internal const long ConnectGraceMs = 90_000;
    public RdpViewer? Primary { get; private set; }
    public int ViewerCount { get { lock (_gate) return _viewers.Count; } }

    internal SharedRdp(string key, RdpSession session, ILogger log, Action<SharedRdp> onFinished)
    {
        Key = key;
        Session = session;
        _log = log;
        _onFinished = onFinished;
    }

    internal RdpViewer AddViewer(AppDefinition app, bool launch)
    {
        var v = new RdpViewer(this, app);
        lock (_gate)
        {
            _viewers.Add(v);
            _apps[app.Id] = app;
            Primary = v;
            _launches.Add((app.Id, Environment.TickCount64));
            if (Connected)
            {
                v.Post(new RdpState(1, 0, null));
                if (_size != null) v.Post(_size);
                if (_pointer != null) v.Post(_pointer);
                v.AddDirty(new DirtyRect(0, 0, _size?.Width ?? 8192, _size?.Height ?? 8192));
                v.MarkWindowsChanged();
            }
            if (launch)
            {
                // aplikácia už v relácii beží (napr. po zatvorení jej karty) – len ju ukážeme, nespúšťame druhý raz
                // (skryté okná sa nerátajú – zostávajú po aplikácii, ktorá sa práve ukončuje, a nedajú sa ukázať)
                if (_windowApp.Any(kv => kv.Value == app.Id && _windows.TryGetValue(kv.Key, out var w) && w.Owner == 0 && w.Show != 0))
                {
                    _log.LogInformation("Aplikácia {App} už v RDP spojení beží, len ju zobrazujem", app.Id);
                    foreach (var w in _windows.Values.Where(w => AppOfLocked(w.Id) == app.Id && w.Owner == 0 && w.Show == 2))
                        Session.WindowCommand(w.Id, 4);
                }
                else if (Connected) Exec(app);
                else _pendingExec.Add(app);
            }
        }
        return v;
    }

    /// <summary>Prečo sa nová karta nesmie pridať k existujúcemu spojeniu, alebo null, ak smie.</summary>
    internal static string? JoinBlocker(bool finished, bool ended, bool running, bool connected, long ageMs) =>
        finished ? "spojenie skončilo"
        : ended ? "server spojenie ukončil"
        : !running ? "vlákno spojenia nebeží"
        : !connected && ageMs > ConnectGraceMs ? "spojenie sa nepripojilo"
        : null;

    /// <summary>Odpojí kartu; vráti true, ak spojenie už nikto nepoužíva (treba ho ukončiť).</summary>
    internal bool RemoveViewer(RdpViewer v)
    {
        lock (_gate)
        {
            _viewers.Remove(v);
            if (Primary == v) Primary = _viewers.LastOrDefault();
            return _viewers.Count == 0;
        }
    }

    /// <summary>Karta dostala fokus alebo vstup – sťahovanie súborov a tlač pôjde do nej.</summary>
    public void SetPrimary(RdpViewer v) { lock (_gate) if (_viewers.Contains(v)) Primary = v; }

    private void Exec(AppDefinition app)
    {
        var ok = Session.Exec("||" + app.Alias, app.Arguments, app.WorkingDirectory);
        _log.LogInformation("Spúšťam {App} v existujúcom RDP spojení: {Result}", app.Id, ok ? "odoslané" : "zlyhalo");
    }

    internal void StartPump() => _ = Task.Run(PumpAsync);

    private async Task PumpAsync()
    {
        long lastScan = 0;
        var events = Session.Events;
        try
        {
            while (true)
            {
                while (events.TryRead(out var ev)) Handle(ev);
                if (events.Completion.IsCompleted) break;
                if (Environment.TickCount64 - lastScan >= ScanIntervalMs)
                {
                    lastScan = Environment.TickCount64;
                    Session.ScanForChanges();
                }
                var dirty = Session.TakeUpdates(out var copies);
                if (dirty.Count > 0 || copies.Count > 0)
                    lock (_gate)
                    {
                        // karta dostane len zmeny, ktoré zasahujú do okien jej aplikácie (alebo neznámych okien)
                        bool shared = _viewers.Count > 1 || _windowApp.Values.Any(a => a == "");
                        foreach (var v in _viewers)
                        {
                            var visible = shared ? VisibleRectsLocked(v) : null;
                            // posuny obsahu najprv (server ich urobil pred zmenami, ktoré prišli s nimi)
                            foreach (var c in copies)
                            {
                                bool inside = visible == null || visible.Any(w => w.Contains(c.Src) && w.Contains(c.Dst));
                                if (inside) v.AddCopy(c);
                                else if (visible!.Any(w => w.Near(c.Dst, 0))) v.AddDirty(c.Dst);
                            }
                            foreach (var r in dirty)
                                if (visible == null || visible.Any(w => w.Near(r, 0))) v.AddDirty(r);
                        }
                    }
                await Session.WaitForChangeAsync(TimeSpan.FromMilliseconds(40), CancellationToken.None);
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "Zdieľané RDP spojenie: chyba pri spracovaní udalostí"); }
        finally
        {
            Finished = true;
            lock (_gate) foreach (var v in _viewers) v.Complete();
            _onFinished(this);
        }
    }

    private void Handle(RdpEvent ev)
    {
        lock (_gate)
        {
            switch (ev)
            {
                case RdpWindow w:
                    if (w.Deleted) { _windows.Remove(w.Id); _windowApp.Remove(w.Id); _windowLaunch.Remove(w.Id); }
                    else
                    {
                        // Server môže okno nakresliť skôr, než pošle jeho polohu – také kreslenie by filter kariet
                        // zahodil (prázdne okno). Po každej zmene okna preto pošleme jeho oblasť z framebuffra znova.
                        if (w.Show != 0 && w.Show != 2 && w.W > 0 && w.H > 0
                            && (!_windows.TryGetValue(w.Id, out var old) || old.X != w.X || old.Y != w.Y || old.W != w.W || old.H != w.H || old.Show != w.Show))
                            foreach (var v in _viewers) v.AddDirty(new DirtyRect(Math.Max(0, w.X), Math.Max(0, w.Y), w.W, w.H));
                        bool isNew = !_windows.ContainsKey(w.Id);
                        _windows[w.Id] = w;
                        // dočasné priradenie novému oknu podľa práve spustenej aplikácie (kým server nepošle AppId)
                        if (isNew && w.Owner == 0 && LaunchFor() is { } launched) _windowLaunch[w.Id] = launched;
                        if (isNew && w.Owner == 0 && !_windowApp.ContainsKey(w.Id))
                        {
                            var recent = _launches.LastOrDefault(l => Environment.TickCount64 - l.At < LaunchWindowMs);
                            if (recent.AppId != null && _viewers.Count > 1) _windowApp[w.Id] = recent.AppId;
                        }
                    }
                    MarkWindowsChanged();
                    return;
                case RdpWindowApp a:
                    {
                        // Okno priradíme aplikácii portálu podľa .exe; systémové okná Windows sú „cudzie“ (zakryjú sa).
                        // Neznámy program (napr. aplikácia spustená cez spúšťač s iným .exe) ostane neznámy a zobrazí sa.
                        var match = MatchApp(a);
                        if (match != null) _windowApp[a.Id] = match;
                        else if (IsSystemWindow(a)) _windowApp[a.Id] = "";
                        else if (_windowApp.TryGetValue(a.Id, out var prev) && prev == "") _windowApp.Remove(a.Id);
                        if (_windows.TryGetValue(a.Id, out var aw) && aw.W > 0 && aw.H > 0)
                            foreach (var v in _viewers) v.AddDirty(new DirtyRect(Math.Max(0, aw.X), Math.Max(0, aw.Y), aw.W, aw.H));
                        _log.LogInformation("Okno {Id:X8}: aplikácia {AppId} ({Image}) → {Portal}", a.Id, a.AppId, a.ProcessImage, match ?? "iná");
                        MarkWindowsChanged();
                        return;
                    }
                case RdpZOrder z:
                    if (z.Order != null) _zOrder = z.Order;
                    if (z.Active is uint act) _active = act;
                    if (z.Order != null || z.Active != null) MarkWindowsChanged();
                    return;
                case RdpState st when st.State is 2 or 3:
                    Ended = true;
                    Connected = false;
                    break;
                case RdpState st when st.State == 1:
                    Connected = true;
                    foreach (var app in _pendingExec) Exec(app);
                    _pendingExec.Clear();
                    break;
                case RdpPointer p:
                    _pointer = p;
                    break;
                case RdpResized r:
                    _size = r;
                    break;
            }
            foreach (var v in _viewers) v.Post(ev);
        }
    }

    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "rdpinit.exe", "rdpshell.exe", "rdpclip.exe", "ctfmon.exe", "TextInputHost.exe", "SearchHost.exe",
        "StartMenuExperienceHost.exe", "ShellExperienceHost.exe", "ApplicationFrameHost.exe", "dwm.exe", "csrss.exe",
        "sihost.exe", "taskhostw.exe", "RuntimeBroker.exe", "SystemSettings.exe", "LogonUI.exe",
    };

    /// <summary>Okno patrí shellu alebo službám Windows v relácii (nie žiadnej aplikácii portálu).</summary>
    private static bool IsSystemWindow(RdpWindowApp a)
    {
        static string Exe(string p) => p.Trim().Trim('"').Replace('/', '\\').Split('\\').Last();
        if (a.AppId.StartsWith("Microsoft.Windows.", StringComparison.OrdinalIgnoreCase)) return true;
        return SystemProcesses.Contains(Exe(a.ProcessImage)) || SystemProcesses.Contains(Exe(a.AppId));
    }

    /// <summary>Priradí okno k aplikácii portálu podľa názvu .exe (AppId alebo názov procesu zo servera).</summary>
    private string? MatchApp(RdpWindowApp a)
    {
        static string Exe(string? p) => string.IsNullOrWhiteSpace(p) ? "" : Path.GetFileName(p.Trim().Trim('"').Replace('/', '\\').Split('\\').Last());
        var image = Exe(a.ProcessImage);
        foreach (var app in _apps.Values)
        {
            var exe = Exe(app.ExePath);
            if (exe.Length == 0) continue;
            if (string.Equals(exe, image, StringComparison.OrdinalIgnoreCase)) return app.Id;
            if (a.AppId.Contains(exe, StringComparison.OrdinalIgnoreCase)) return app.Id;
            if (a.AppId.EndsWith(Path.GetFileNameWithoutExtension(exe), StringComparison.OrdinalIgnoreCase)) return app.Id;
        }
        return null;
    }

    private void MarkWindowsChanged()
    {
        foreach (var v in _viewers) v.MarkWindowsChanged();
    }

    /// <summary>Obdĺžniky okien, ktoré karta zobrazuje (jej aplikácia a neznáme okná).</summary>
    private List<DirtyRect> VisibleRectsLocked(RdpViewer v)
    {
        var list = new List<DirtyRect>();
        foreach (var w in _windows.Values)
        {
            if (w.Show == 0 || w.Show == 2 || w.W <= 0 || w.H <= 0) continue;
            var a = MaskAppOfLocked(w.Id);
            if (a == null || a == v.App.Id) list.Add(new DirtyRect(w.X, w.Y, w.W, w.H));
        }
        return list;
    }

    /// <summary>
    /// Aplikácia, ktorej nové okno pravdepodobne patrí: posledná nedávno spustená, ktorá ešte nemá vlastné okno
    /// (inak jednoducho posledná spustená).
    /// </summary>
    private string? LaunchFor()
    {
        var now = Environment.TickCount64;
        string? latest = null;
        for (int i = _launches.Count - 1; i >= 0; i--)
        {
            var l = _launches[i];
            if (now - l.At > LaunchAttributionMs) break;
            latest ??= l.AppId;
            bool hasWindow = _windows.Values.Any(w => w.Owner == 0 && w.Show != 0 && MaskAppOfLocked(w.Id) == l.AppId);
            if (!hasWindow) return l.AppId;
        }
        return latest;
    }

    /// <summary>Aplikácia okna na účely zakrytia: podľa .exe, inak podľa spustenia, po ktorom sa okno objavilo.</summary>
    private string? MaskAppOfLocked(uint id)
    {
        var a = AppOfLocked(id);
        if (a != null) return a;
        for (int guard = 0; guard < 16 && _windows.TryGetValue(id, out var w); guard++)
        {
            if (w.Owner == 0) break;
            id = w.Owner;
        }
        return _windowLaunch.TryGetValue(id, out var l) ? l : null;
    }

    /// <summary>Aplikácia okna: vlastnené okná (dialógy, menu) patria aplikácii vlastníka. null = neznáma.</summary>
    private string? AppOfLocked(uint id)
    {
        for (int guard = 0; guard < 16 && _windows.TryGetValue(id, out var w); guard++)
        {
            if (_windowApp.TryGetValue(id, out var app)) return app;
            if (w.Owner == 0) return null;
            id = w.Owner;
        }
        return _windowApp.TryGetValue(id, out var last) ? last : null;
    }

    /// <summary>
    /// Okná pre kartu: zoznam jej okien (pre lištu) a vrstvy na zakrytie okien iných aplikácií (zdola nahor).
    /// Okná neznámej aplikácie sa ukazujú všade.
    /// </summary>
    internal string WindowsJsonFor(RdpViewer viewer)
    {
        lock (_gate)
        {
            bool Mine(RdpWindow w) { var a = MaskAppOfLocked(w.Id); return a == null || a == viewer.App.Id; }
            var all = _windows.Values.ToList();
            var mine = all.Where(Mine)
                .Where(w => w.Show == 2 || (w.Show != 0 && w.W > 0 && w.H > 0))
                .Select(w => new { id = w.Id, owner = w.Owner, title = w.Title, show = w.Show, x = w.X, y = w.Y, w = w.W, h = w.H, style = w.Style, ex = w.ExStyle, known = AppOfLocked(w.Id) == viewer.App.Id });
            // poradie: server posiela zoznam od vrchného okna; okná mimo zoznamu dáme naspodok
            var rank = new Dictionary<uint, int>();
            for (int i = 0; i < _zOrder.Length; i++) rank[_zOrder[i]] = i;
            bool anyForeign = all.Any(w => !Mine(w));
            var layers = !anyForeign ? null : all
                .Where(w => w.Show != 0 && w.Show != 2 && w.W > 0 && w.H > 0)
                .OrderByDescending(w => rank.TryGetValue(w.Id, out var r) ? r : int.MaxValue)
                .Select(w => new[] { w.X, w.Y, w.W, w.H, Mine(w) ? 1 : 0 });
            return JsonSerializer.Serialize(new { wins = mine, layers, active = _active });
        }
    }

    internal void Dispose()
    {
        try
        {
            if (!Session.Shutdown())
                _log.LogWarning("RDP spojenie sa do 10 s neukončilo (natívne vlákno visí pri odpájaní); nové karty ho už nepoužijú");
        }
        catch (Exception ex) { _log.LogDebug(ex, "Ukončenie RDP spojenia"); }
    }
}

/// <summary>Jedna karta prehliadača pripojená k zdieľanému RDP spojeniu.</summary>
public sealed class RdpViewer
{
    private readonly Channel<RdpEvent> _events = Channel.CreateUnbounded<RdpEvent>();
    private readonly object _dirtyLock = new();
    private readonly List<DirtyRect> _dirty = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private int _windowsChanged;

    public SharedRdp Shared { get; }
    public AppDefinition App { get; }
    public RdpSession Session => Shared.Session;
    public ChannelReader<RdpEvent> Events => _events.Reader;

    internal RdpViewer(SharedRdp shared, AppDefinition app) { Shared = shared; App = app; }

    internal void Post(RdpEvent ev) { _events.Writer.TryWrite(ev); _signal.Release(); }
    internal void Complete() { _events.Writer.TryComplete(); _signal.Release(); }
    internal void MarkWindowsChanged() { Interlocked.Exchange(ref _windowsChanged, 1); _signal.Release(); }
    /// <summary>Prebudí odosielanie obrazu (napr. prehliadač potvrdil snímok).</summary>
    public void Wake() { if (_signal.CurrentCount == 0) _signal.Release(); }

    /// <summary>Vráti JSON so zoznamom okien, ak sa od posledného volania zmenili; inak null.</summary>
    public string? TakeWindowsJson() => Interlocked.Exchange(ref _windowsChanged, 0) == 1 ? Shared.WindowsJsonFor(this) : null;

    internal void AddDirty(DirtyRect r)
    {
        lock (_dirtyLock)
        {
            for (int i = 0; i < _dirty.Count; i++)
            {
                if (_dirty[i].Near(r, 16))
                {
                    r = _dirty[i].Union(r);
                    _dirty.RemoveAt(i);
                    i = -1;
                }
            }
            _dirty.Add(r);
        }
        _signal.Release();
    }

    private readonly List<CopyRect> _copies = new();

    /// <summary>Posun obsahu: ak zdroj čaká na neodoslanú zmenu, prehliadač ho nemá aktuálny – pošle sa cieľ ako zmena.</summary>
    internal void AddCopy(CopyRect c)
    {
        bool asDirty;
        lock (_dirtyLock)
        {
            asDirty = _dirty.Any(d => d.Intersects(c.Src)) || _copies.Count >= 64;
            if (!asDirty) _copies.Add(c);
        }
        if (asDirty) AddDirty(c.Dst);
        else _signal.Release();
    }

    public List<DirtyRect> TakeDirty() => TakeUpdates(out _);

    /// <summary>Vyberie posuny (poslať prvé) a zmenené oblasti.</summary>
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

    public Task<bool> WaitForChangeAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
