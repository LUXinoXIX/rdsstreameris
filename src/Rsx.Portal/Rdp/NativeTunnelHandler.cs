using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Data;
using Rsx.Portal.Guac;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Rdp;

/// <summary>
/// Natívna RDP brána: WebSocket tunel kompatibilný s guacamole-common-js, ale RDP rieši priamo
/// knižnica FreeRDP v procese portálu (bez guacd, bez Linuxu/WSL). Obraz sa posiela ako PNG dlaždice.
/// </summary>
public sealed partial class NativeTunnelHandler(TunnelRegistry registry, DataPaths paths, RdpHub hub, CredentialVault vault, ILogger<NativeTunnelHandler> log)
{
    public const int StatusServerError = 0x0200;
    public const int StatusUpstreamError = 0x0203;
    public const int StatusUpstreamUnavailable = 0x0208;
    public const int StatusSessionClosed = 0x020B;
    public const int StatusClientUnauthorized = 0x0301;
    public const int StatusClientForbidden = 0x0303;
    public const int StatusSessionConflict = 0x0209;
    public const int StatusSessionTimeout = 0x020A;

    /// <summary>
    /// Rozlíši bežné ukončenie relácie (kód ERRINFO zo servera) od chyby, aby prehliadač neukazoval „Spojenie zlyhalo“,
    /// keď používateľ len zavrel aplikáciu. Vráti 0, ak ide o obyčajné odpojenie.
    /// </summary>
    internal static (int Code, string Message) ClassifyEnd(uint errInfo) => errInfo switch
    {
        0x00000002 or 0x0000000C => (StatusSessionClosed, "app-ended"),            // RPC_INITIATED_LOGOFF, LOGOFF_BY_USER
        0x00000005 => (StatusSessionConflict, "taken-over"),                          // DISCONNECTED_BY_OTHERCONNECTION
        0x00000003 or 0x00000004 => (StatusSessionTimeout, "idle"),                   // IDLE_TIMEOUT, LOGON_TIMEOUT
        _ => (0, ""),
    };

    /// <summary>Čas po pripojení, počas ktorého sa „bežné“ ukončenie zo servera berie ako zlyhané spustenie (skúsi sa znova).</summary>
    internal const long EarlyEndMs = 30_000;

    /// <summary>
    /// Ako oznámiť prehliadaču koniec už pripojeného spojenia. Ak server spojenie ukončí krátko po pripojení bez známeho
    /// dôvodu (napr. sa relácia práve odhlasovala po zatvorení poslednej aplikácie), je to chyba, ktorú prehliadač
    /// ticho skúsi znova; inak sa karta len odpojí.
    /// </summary>
    internal static (int Code, string Message) ClassifyEnd(uint errInfo, long msSinceConnected, string? serverMessage)
    {
        var (code, msg) = ClassifyEnd(errInfo);
        if (code != 0) return (code, msg);
        if (msSinceConnected < EarlyEndMs)
            return (StatusUpstreamUnavailable, $"Server ukončil spojenie hneď po pripojení ({DescribeEnd(errInfo, serverMessage)}).");
        return (0, DescribeEnd(errInfo, serverMessage));
    }

    internal static string DescribeEnd(uint errInfo, string? serverMessage) =>
        $"kód 0x{errInfo:X8}" + (string.IsNullOrWhiteSpace(serverMessage) ? "" : $": {serverMessage.Trim()}");

    private const int BlobChunk = 6144; // bajtov pred base64
    private const int MaxOutstandingSyncs = 2; // menej snímok vo fronte = kratšia odozva; zmeny sa medzitým zlúčia
    // Režim kreslenia pre „copy“: 14 = OVER. Režim 12 (SRC) je v prehliadači canvas „copy“, ktorý vymaže celé plátno
    // okrem skopírovaného pásu – okolie posúvanej oblasti by ostalo čierne. Obraz je nepriehľadný, OVER skopíruje to isté.
    private const string CopyMask = "14";

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();

    public string DriveRoot(string user) => Path.Combine(paths.DataDir, "drives", UnsafeChars().Replace(user.ToLowerInvariant(), "_"));

    public static RdpConnectOptions BuildOptions(AppDefinition app, SystemSettings sys, UserIdentity user, string password, ConnectionRequest req, string? drivePath)
    {
        return new RdpConnectOptions(
            sys.RdpHost, sys.RdpPort, user.RdpUsername, user.RdpDomain ?? sys.RdpDomain, password,
            Math.Clamp(req.Width, 200, 8192) & ~1, Math.Clamp(req.Height, 200, 8192),
            "||" + app.Alias, app.Arguments, app.WorkingDirectory, sys.RdpSecurity, sys.RdpIgnoreCertificate,
            "RSX-Portal", app.Drive ? sys.DriveName : null, app.Drive ? drivePath : null);
    }

    /// <param name="shareKey">Karty s rovnakým kľúčom (to isté prihlásenie do portálu) zdieľajú jedno RDP spojenie.</param>
    public async Task RunAsync(HttpContext http, AppDefinition app, SystemSettings sys, UserIdentity user, string password, ConnectionRequest req, PortalDb db, string shareKey)
    {
        // Kompresia WebSocketu (permessage-deflate): obrázky idú v base64, kompresia vráti jeho +33 % späť
        // a zmenší aj textové inštrukcie – na pomalšej sieti asi o štvrtinu menej dát. Kontext sa medzi správami
        // nezdieľa, aby sa obsah jednej správy nedal odhadnúť z veľkosti inej.
        using var ws = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            SubProtocol = "guacamole",
            DangerousEnableCompression = true,
            DisableServerContextTakeover = true,
        });
        var sendLock = new SemaphoreSlim(1, 1);
        var tunnel = new ActiveTunnel
        {
            Id = Guid.NewGuid().ToString("N"),
            Username = user.Username,
            AppId = app.Id,
            AppName = app.Name,
            ClientIp = http.Connection.RemoteIpAddress?.ToString(),
            SessionId = shareKey,
        };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(tunnel.Cts.Token, http.RequestAborted);
        var ct = linked.Token;

        async Task Send(string text)
        {
            await sendLock.WaitAsync(ct);
            try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct); }
            finally { sendLock.Release(); }
        }
        Task SendI(string opcode, params string[] args) => Send(new GuacInstruction(opcode, args).ToString());

        // Odhlásenie: karta dostane správu „boli ste odhlásený“ ešte pred zatvorením spojenia.
        async Task SendLoggedOut()
        {
            if (ws.State != WebSocketState.Open || !await sendLock.WaitAsync(1000)) return;
            try
            {
                foreach (var i in new[] { new GuacInstruction("rsx-logout"), new GuacInstruction("error", "Boli ste odhlásený z portálu.", StatusClientUnauthorized.ToString()) })
                    await ws.SendAsync(Encoding.UTF8.GetBytes(i.ToString()), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { }
            finally { sendLock.Release(); }
        }

        async Task Close(int status)
        {
            if (tunnel.LoggedOut) await SendLoggedOut();
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(status == 0 ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.InternalServerError,
                        status.ToString(), CancellationToken.None);
            }
            catch { }
        }

        string? drivePath = null;
        if (app.Drive)
        {
            drivePath = DriveRoot(user.RdpUsername);
            Directory.CreateDirectory(Path.Combine(drivePath, "Download"));
        }

        RdpViewer viewer;
        try
        {
            viewer = hub.Attach($"{shareKey}|{sys.RdpHost}:{sys.RdpPort}|{user.RdpDomain}\\{user.RdpUsername}", app, s =>
            {
                log.LogInformation("RDP {App}/{User}: pripájam na {Host}:{Port} ({Security}), RemoteApp {Alias}, {W}x{H}",
                    app.Id, user.RdpUsername, sys.RdpHost, sys.RdpPort, sys.RdpSecurity, app.Alias, req.Width, req.Height);
                s.Start(BuildOptions(app, sys, user, password, req, drivePath));
            });
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            log.LogError(ex, "Natívna knižnica rsxrdp/FreeRDP nie je dostupná");
            await Send(new GuacInstruction("", tunnel.Id).ToString());
            await SendI("error", "RDP knižnica (FreeRDP) nie je nainštalovaná.", StatusServerError.ToString());
            await Close(StatusServerError);
            return;
        }

        var session = viewer.Session;
        registry.Add(tunnel);
        var started = DateTimeOffset.UtcNow;
        db.Audit(user.Username, tunnel.ClientIp, "app.connect", app.Name);
        int outstandingSyncs = 0;
        // meranie výkonu obrazu (zapisuje sa do logu pri odpojení)
        long frames = 0, encodeTicks = 0, encodeMaxTicks = 0, rttCount = 0, rttTotal = 0, rttMax = 0, rttMin = long.MaxValue;
        long srvCount = 0, srvTotal = 0, srvMax = 0, portalTotal = 0; // vstup → prvé prekreslenie na serveri, prekreslenie → odoslanie
        long secAt = Environment.TickCount64, secPaints = session.Paints, secFrames = 0, maxPaintsPerSec = 0, maxFramesPerSec = 0;
        var frame = new StringBuilder(); // rozpracovaný snímok (posiela ho len odosielací cyklus)
        long copiesSent = 0, scrollsDetected = 0, lastVaultCheck = Environment.TickCount64;
        var shadow = new FrameShadow(); // čo má prehliadač na obrazovke (rozpoznanie posunu)
        double rttEma = -1;
        long lastInputAt = 0, inCount = 0, inTotal = 0, inMax = 0; // vstup (klik, kláves, koliesko) → odoslaný snímok
        // Diagnostika (len pri premennej RSX_FB_DUMP_DIR): každých 10 s uloží celý framebuffer ako PNG.
        var fbDumpDir = Environment.GetEnvironmentVariable("RSX_FB_DUMP_DIR");
        long lastDump = Environment.TickCount64;
        int dumpNo = 0;
        bool everConnected = false;
        long connectedAt = Environment.TickCount64;
        int streamCounter = 10;
        int NextStream() => Interlocked.Increment(ref streamCounter) % 1000 + 10;
        var keys = new KeyMapper();
        var encoder = new UpdateEncoder(req.ImageMimetypes.Contains("image/jpeg"));
        var uploads = new Dictionary<string, FileStream>();
        var clipStreams = new Dictionary<string, StringBuilder>();
        FileSystemWatcher? watcher = null;

        try
        {
            await Send(new GuacInstruction("", tunnel.Id).ToString());

            // ---------- Prehliadač → RDP ----------
            var upstream = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                var parser = new GuacParser();
                using var ms = new MemoryStream();
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buffer, ct);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, r.Count);
                        if (ms.Length > 8 * 1024 * 1024) throw new InvalidDataException("Správa je príliš veľká.");
                    } while (!r.EndOfMessage);

                    parser.Append(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                    foreach (var (i, raw) in parser.Drain())
                    {
                        var a = i.Args;
                        switch (i.Opcode)
                        {
                            case "":
                                if (a.Count > 0 && a[0] == "ping") await Send(raw);
                                break;
                            case "sync":
                                Interlocked.Exchange(ref outstandingSyncs, 0);
                                // čas od odoslania snímku po jeho vykreslenie v prehliadači
                                if (a.Count > 0 && long.TryParse(a[0], out var sentAt))
                                {
                                    long rtt = Environment.TickCount64 - sentAt;
                                    if (rtt >= 0 && rtt < 60_000)
                                    {
                                        rttCount++; rttTotal += rtt; if (rtt > rttMax) rttMax = rtt; if (rtt < rttMin) rttMin = rtt;
                                        // kĺzavý priemer potvrdenia snímky – pomalá sieť až nad 200 ms (do potvrdenia sa ráta aj
                                        // vykreslenie veľkého snímku v prehliadači, samotné by JPEG zapínať nemalo); späť pod 120 ms
                                        rttEma = rttEma < 0 ? rtt : rttEma * 0.8 + rtt * 0.2;
                                        encoder.Congested = rttCount >= 5 && rttEma > (encoder.Congested ? 120 : 200);
                                    }
                                }
                                viewer.Wake(); // ďalší snímok môže ísť hneď, nečakáme na časový limit
                                break;
                            case "mouse":
                                if (a.Count >= 3 && int.TryParse(a[0], out var mx) && int.TryParse(a[1], out var my) && int.TryParse(a[2], out var mb))
                                {
                                    vault.MarkActivity(shareKey);
                                    if (mb != 0) { viewer.Shared.SetPrimary(viewer); if (Interlocked.CompareExchange(ref lastInputAt, Environment.TickCount64, 0) == 0) session.MarkInput(); }
                                    session.Mouse(mx, my, mb);
                                }
                                break;
                            case "key":
                                if (a.Count >= 2 && int.TryParse(a[0], out var keysym))
                                {
                                    bool down = a[1] == "1";
                                    vault.MarkActivity(shareKey);
                                    viewer.Shared.SetPrimary(viewer);
                                    if (down && Interlocked.CompareExchange(ref lastInputAt, Environment.TickCount64, 0) == 0) session.MarkInput();
                                    var act = keys.Map(keysym, down);
                                    if (act != null) session.Key(act.Value, down);
                                }
                                break;
                            case "size":
                                if (a.Count >= 2 && int.TryParse(a[0], out var w) && int.TryParse(a[1], out var h))
                                    session.Resize(w, h);
                                break;
                            case "clipboard":
                                if (a.Count >= 2 && app.ClipboardPaste && a[1].StartsWith("text/")) clipStreams[a[0]] = new StringBuilder();
                                break;
                            case "put":
                                // put,object,stream,mimetype,name – nahratie súboru na disk „Môj počítač – prenos“
                                if (a.Count >= 4 && drivePath != null && app.Upload)
                                {
                                    var name = Path.GetFileName(a[3].Replace('\\', '/').TrimStart('/'));
                                    if (string.IsNullOrWhiteSpace(name)) { await SendI("ack", a[1], "Neplatný názov", "768"); break; }
                                    var target = Path.Combine(drivePath, name);
                                    uploads[a[1]] = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read);
                                    await SendI("ack", a[1], "OK", "0");
                                    db.Audit(user.Username, tunnel.ClientIp, "file.upload", name);
                                }
                                else if (a.Count >= 2) await SendI("ack", a[1], "Nahrávanie nie je povolené", "771");
                                break;
                            case "blob":
                                if (a.Count >= 2)
                                {
                                    if (uploads.TryGetValue(a[0], out var fs))
                                    {
                                        fs.Write(Convert.FromBase64String(a[1]));
                                        await SendI("ack", a[0], "OK", "0");
                                    }
                                    else if (clipStreams.TryGetValue(a[0], out var sb))
                                    {
                                        sb.Append(Encoding.UTF8.GetString(Convert.FromBase64String(a[1])));
                                    }
                                }
                                break;
                            case "end":
                                if (a.Count >= 1)
                                {
                                    if (uploads.Remove(a[0], out var fs)) await fs.DisposeAsync();
                                    else if (clipStreams.Remove(a[0], out var sb)) session.SetClipboard(sb.ToString());
                                }
                                break;
                            case "rsx-win":
                                // príkaz pre okno RemoteApp z lišty: rsx-win,príkaz,id
                                if (a.Count >= 2 && int.TryParse(a[0], out var wcmd) && uint.TryParse(a[1], out var wid) && wcmd is >= 1 and <= 5)
                                    session.WindowCommand(wid, wcmd);
                                break;
                            case "rsx-note":
                                // diagnostika z prehliadača (napr. prečo sa okno nemaximalizovalo)
                                if (a.Count >= 1) log.LogInformation("RDP {App}/{User}: prehliadač: {Note}", app.Id, user.RdpUsername, a[0].Length > 300 ? a[0][..300] : a[0]);
                                break;
                            case "rsx-locks":
                                // stav Caps/Num/Scroll Lock z prehliadača (tlačidlá Caps Lock a Num Lock sa samy neposielajú)
                                if (a.Count >= 1 && uint.TryParse(a[0], out var lockFlags)) session.SyncLocks(lockFlags);
                                break;
                            case "rsx-focus":
                                // karta dostala fokus: sťahovanie a tlač pôjdu do nej
                                viewer.Shared.SetPrimary(viewer);
                                break;
                            case "disconnect":
                                return;
                        }
                    }
                }
            }, ct);

            // ---------- RDP → prehliadač ----------
            var downstream = Task.Run(async () =>
            {
                var events = viewer.Events;
                while (!ct.IsCancellationRequested)
                {
                    // udalosti (bez čakania)
                    while (events.TryRead(out var ev))
                    {
                        switch (ev)
                        {
                            case RdpResized rz:
                                await SendI("size", "0", rz.Width.ToString(), rz.Height.ToString());
                                break;
                            case RdpClipboard cb when app.ClipboardCopy:
                                {
                                    var s = NextStream().ToString();
                                    await SendI("clipboard", s, "text/plain");
                                    await SendBlobs(s, Encoding.UTF8.GetBytes(cb.Text));
                                    await SendI("end", s);
                                    break;
                                }
                            case RdpPointer p:
                                await SendCursor(p);
                                break;
                            case RdpState st when st.State == 1:
                                everConnected = true;
                                connectedAt = Environment.TickCount64;
                                log.LogInformation("RDP {App}/{User}: pripojené", app.Id, user.RdpUsername);
                                if (drivePath != null && app.Upload) await SendI("filesystem", "0", sys.DriveName);
                                if (drivePath != null && app.Download) watcher = StartDownloadWatcher(drivePath);
                                break;
                            case RdpState st when st.State == 2 || st.State == 3:
                                log.LogInformation("RDP {App}/{User} ukončené: {Code:X8} {Msg} ({Sec} s po pripojení karty)", app.Id, user.Username, st.Code, st.Message,
                                    everConnected ? (Environment.TickCount64 - connectedAt) / 1000 : -1);
                                if (!everConnected || st.State == 3)
                                {
                                    int code = st.Message != null && (st.Message.Contains("AUTH", StringComparison.OrdinalIgnoreCase) || st.Message.Contains("LOGON", StringComparison.OrdinalIgnoreCase))
                                        ? StatusClientUnauthorized : StatusUpstreamUnavailable;
                                    await SendI("error", st.Message ?? "RDP spojenie zlyhalo", code.ToString());
                                }
                                else
                                {
                                    var (endCode, endMsg) = ClassifyEnd(st.Code, Environment.TickCount64 - connectedAt, st.Message);
                                    if (endCode != 0) await SendI("error", endMsg, endCode.ToString());
                                    else
                                    {
                                        // dôvod pre kartu (zobrazí ho pri „Spojenie je prerušené“), potom bežné odpojenie
                                        await SendI("rsx-end", endMsg);
                                        await SendI("disconnect");
                                    }
                                }
                                return;
                        }
                    }
                    if (events.Completion.IsCompleted) return;
                    // používanie aplikácie predlžuje prihlásenie; ak ho už niet (odhlásenie, reštart služby), spojenie končí
                    if (Environment.TickCount64 - lastVaultCheck >= 10_000)
                    {
                        lastVaultCheck = Environment.TickCount64;
                        if (!vault.Touch(shareKey)) { tunnel.LoggedOut = true; tunnel.Cts.Cancel(); return; }
                    }
                    if (Environment.TickCount64 - secAt >= 1000)
                    {
                        // najvyšší počet vykreslení zo servera a odoslaných snímok za sekundu
                        long p = session.Paints;
                        maxPaintsPerSec = Math.Max(maxPaintsPerSec, (p - secPaints) * 1000 / (Environment.TickCount64 - secAt));
                        maxFramesPerSec = Math.Max(maxFramesPerSec, (frames - secFrames) * 1000 / (Environment.TickCount64 - secAt));
                        secPaints = p; secFrames = frames; secAt = Environment.TickCount64;
                    }
                    var windowsJson = viewer.TakeWindowsJson();
                    if (windowsJson != null) await SendI("rsx-windows", windowsJson);

                    // obraz
                    if (Volatile.Read(ref outstandingSyncs) < MaxOutstandingSyncs)
                    {
                        if (fbDumpDir != null && Environment.TickCount64 - lastDump >= 10_000)
                        {
                            lastDump = Environment.TickCount64;
                            try
                            {
                                var full = session.Capture(new List<DirtyRect> { new(0, 0, 8192, 8192) }, out _, out _);
                                if (full.Count > 0)
                                {
                                    Directory.CreateDirectory(fbDumpDir);
                                    var (r, d, st) = full[0];
                                    File.WriteAllBytes(Path.Combine(fbDumpDir, $"fb-{app.Id}-{++dumpNo:D2}.png"), PngEncoder.Encode(d, r.W, r.H, st, alpha: false));
                                }
                            }
                            catch (Exception ex) { log.LogWarning(ex, "FB dump zlyhal"); }
                        }
                        var dirty = viewer.TakeUpdates(out var copies);
                        var refine = encoder.TakeRefinements();
                        // posuny obsahu (napr. posúvanie zoznamu): prehliadač skopíruje časť obrazu sám
                        foreach (var c in copies)
                        {
                            await FrameI("copy", "0", c.Src.X.ToString(), c.Src.Y.ToString(), c.Src.W.ToString(), c.Src.H.ToString(),
                                CopyMask, "0", c.Dx.ToString(), c.Dy.ToString());
                            encoder.NoteCopy(c);
                            shadow.Copy(c);
                            copiesSent++;
                        }
                        if (copies.Count > 0 && dirty.Count == 0 && refine.Count == 0)
                        {
                            frames++;
                            Interlocked.Increment(ref outstandingSyncs);
                            await FrameI("sync", Environment.TickCount64.ToString());
                            await FlushFrame();
                        }
                        if (dirty.Count > 0 || refine.Count > 0)
                        {
                            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            var captured = session.Capture(dirty, out int fbW, out int fbH);
                            shadow.EnsureSize(fbW, fbH);
                            int lossyFrom = captured.Count;
                            if (refine.Count > 0) captured.AddRange(session.Capture(refine, out _, out _));
                            for (int ci = 0; ci < captured.Count; ci++)
                            {
                                var (rect, data, stride) = captured[ci];
                                // posun obsahu (posúvanie zoznamu/textu): prehliadač skopíruje, čo už má, a dostane len nové riadky
                                var scroll = ci < lossyFrom ? shadow.DetectScroll(rect, data, stride) : null;
                                if (scroll is { } sc)
                                {
                                    await FrameI("copy", "0", sc.Copy.Src.X.ToString(), sc.Copy.Src.Y.ToString(), sc.Copy.Src.W.ToString(), sc.Copy.Src.H.ToString(),
                                        CopyMask, "0", sc.Copy.Dx.ToString(), sc.Copy.Dy.ToString());
                                    encoder.NoteCopy(sc.Copy);
                                    shadow.Copy(sc.Copy);
                                    scrollsDetected++;
                                    foreach (var part in sc.Parts)
                                    {
                                        var (pd, ps) = FrameShadow.Slice(rect, data, stride, part);
                                        await FrameImage(part, pd, ps, false);
                                    }
                                    continue;
                                }
                                await FrameImage(rect, data, stride, ci >= lossyFrom);
                            }
                            if (captured.Count > 0)
                            {
                                long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                                frames++; encodeTicks += dt; if (dt > encodeMaxTicks) encodeMaxTicks = dt;
                                long inAt = Interlocked.Exchange(ref lastInputAt, 0);
                                if (inAt > 0)
                                {
                                    // vstup bez viditeľnej zmeny (klik do prázdna) nemeriame – snímok prišiel kvôli niečomu inému
                                    long now = Environment.TickCount64, d = now - inAt, paintAt = session.TakeFirstPaintAfterInput();
                                    if (d < 2000) { inCount++; inTotal += d; if (d > inMax) inMax = d; }
                                    if (d < 2000 && paintAt >= inAt)
                                    {
                                        long srv = paintAt - inAt;
                                        srvCount++; srvTotal += srv; if (srv > srvMax) srvMax = srv; portalTotal += now - paintAt;
                                    }
                                }
                                Interlocked.Increment(ref outstandingSyncs);
                                await FrameI("sync", Environment.TickCount64.ToString());
                                await FlushFrame();
                            }
                        }
                    }
                    await FlushFrame(); // posuny bez obrázkov a pod.
                    if (await viewer.WaitForChangeAsync(TimeSpan.FromMilliseconds(40), ct))
                        await Task.Delay(8, ct); // krátke zlúčenie zmien do jedného snímku
                }
            }, ct);

            // Celý snímok (posuny, obrázky, sync) ide jednou správou – menej rámcov a TLS záznamov, menšie oneskorenie.
            async Task FrameI(string opcode, params string[] args)
            {
                frame.Append(new GuacInstruction(opcode, args).ToString());
                if (frame.Length > 1_000_000) await FlushFrame();
            }

            async Task FlushFrame()
            {
                if (frame.Length == 0) return;
                var text = frame.ToString();
                frame.Clear();
                await Send(text);
            }

            async Task FrameImage(DirtyRect rect, byte[] data, int stride, bool lossless)
            {
                var (mime, img) = encoder.Encode(rect, data, stride, forceLossless: lossless);
                var s = NextStream().ToString();
                await FrameI("img", s, "14", "0", mime, rect.X.ToString(), rect.Y.ToString());
                for (int off = 0; off < img.Length || off == 0; off += BlobChunk)
                {
                    int len = Math.Min(BlobChunk, img.Length - off);
                    await FrameI("blob", s, Convert.ToBase64String(img, off, Math.Max(len, 0)));
                    if (img.Length == 0) break;
                }
                await FrameI("end", s);
                shadow.Write(rect, data, stride);
            }

            async Task SendBlobs(string stream, byte[] data)
            {
                var sb = new StringBuilder();
                for (int off = 0; off < data.Length || off == 0; off += BlobChunk)
                {
                    int len = Math.Min(BlobChunk, data.Length - off);
                    sb.Append(new GuacInstruction("blob", stream, Convert.ToBase64String(data, off, Math.Max(len, 0))).ToString());
                    if (data.Length == 0) break;
                }
                await Send(sb.ToString());
            }

            async Task SendCursor(RdpPointer p)
            {
                if (p.Bgra == null)
                {
                    // skrytý alebo predvolený kurzor: prázdny 1×1 (prehliadač použije šípku pri predvolenom)
                    if (p.Default) { await SendDefaultArrow(); return; }
                    await SendI("size", "-1", "1", "1");
                    await SendI("cursor", "0", "0", "-1", "0", "0", "1", "1");
                    return;
                }
                var png = PngEncoder.Encode(p.Bgra, p.Width, p.Height, p.Width * 4, alpha: true);
                var s = NextStream().ToString();
                await SendI("size", "-1", p.Width.ToString(), p.Height.ToString());
                await SendI("img", s, "12", "-1", "image/png", "0", "0");
                await SendBlobs(s, png);
                await SendI("end", s);
                await SendI("cursor", p.HotX.ToString(), p.HotY.ToString(), "-1", "0", "0", p.Width.ToString(), p.Height.ToString());
            }

            async Task SendDefaultArrow()
            {
                var (w, h, bgra) = DefaultCursor.Arrow;
                await SendCursor(new RdpPointer(0, 0, w, h, bgra, false));
            }

            FileSystemWatcher StartDownloadWatcher(string root)
            {
                var dir = Path.Combine(root, "Download");
                var fw = new FileSystemWatcher(dir) { EnableRaisingEvents = true, IncludeSubdirectories = false };
                async void OnFile(object? _, FileSystemEventArgs e)
                {
                    // pri viacerých kartách súbor prevezme len tá, ktorú používateľ práve používa
                    if (viewer.Shared.Primary != viewer) return;
                    try
                    {
                        // počkať, kým aplikácia súbor dopíše
                        for (int i = 0; i < 60; i++)
                        {
                            try { using var test = new FileStream(e.FullPath, FileMode.Open, FileAccess.Read, FileShare.None); break; }
                            catch (IOException) { await Task.Delay(500, ct); }
                        }
                        var bytes = await File.ReadAllBytesAsync(e.FullPath, ct);
                        var s = NextStream().ToString();
                        await SendI("file", s, "application/octet-stream", Path.GetFileName(e.FullPath));
                        for (int off = 0; off < bytes.Length; off += BlobChunk * 8)
                        {
                            int len = Math.Min(BlobChunk * 8, bytes.Length - off);
                            await SendI("blob", s, Convert.ToBase64String(bytes, off, len));
                        }
                        await SendI("end", s);
                        File.Delete(e.FullPath);
                        db.Audit(user.Username, tunnel.ClientIp, "file.download", Path.GetFileName(e.FullPath));
                    }
                    catch (Exception ex) { log.LogWarning(ex, "Stiahnutie súboru zlyhalo"); }
                }
                fw.Created += OnFile;
                fw.Renamed += (s, e) => OnFile(s, e);
                return fw;
            }

            await Task.WhenAny(upstream, downstream);
            if (upstream.IsFaulted) log.LogDebug(upstream.Exception, "Upstream skončil s chybou");
            if (downstream.IsFaulted) log.LogDebug(downstream.Exception, "Downstream skončil s chybou");
            await Close(tunnel.Cts.IsCancellationRequested ? StatusClientForbidden : 0);
        }
        catch (OperationCanceledException)
        {
            await Close(tunnel.Cts.IsCancellationRequested ? StatusClientForbidden : 0);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Tunel ukončený s chybou");
            await Close(StatusServerError);
        }
        finally
        {
            linked.Cancel();
            watcher?.Dispose();
            foreach (var fs in uploads.Values) fs.Dispose();
            foreach (var a in keys.ReleaseAll()) session.Key(a, false);
            hub.Detach(viewer);
            registry.Remove(tunnel.Id);
            log.LogInformation("RDP {App}/{User}: odoslaný obraz PNG {PngCount}× {PngKb} kB, JPEG {JpegCount}× {JpegKb} kB",
                app.Id, user.RdpUsername, encoder.PngCount, encoder.PngBytes / 1024, encoder.JpegCount, encoder.JpegBytes / 1024);
            double ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            log.LogInformation("RDP {App}/{User}: výkon obrazu {Frames} snímok, kódovanie priemer {EncAvg:F1} ms / max {EncMax:F1} ms, vykreslenie v prehliadači priemer {RttAvg} ms / min {RttMin} ms / max {RttMax} ms, vstup → snímok priemer {InAvg} ms / max {InMax} ms ({InCount}×), z toho server {SrvAvg} ms (max {SrvMax}) a portál {PortalAvg} ms, najviac za sekundu: zo servera {PaintsPerSec}, odoslané {FramesPerSec}, posuny obsahu {Copies} + rozpoznané {Scrolls}, JPEG kvôli pomalej sieti {Congested}×",
                app.Id, user.RdpUsername, frames, frames > 0 ? ms(encodeTicks) / frames : 0, ms(encodeMaxTicks), rttCount > 0 ? rttTotal / rttCount : 0, rttCount > 0 ? rttMin : 0, rttMax,
                inCount > 0 ? inTotal / inCount : 0, inMax, inCount, srvCount > 0 ? srvTotal / srvCount : 0, srvMax, srvCount > 0 ? portalTotal / srvCount : 0, maxPaintsPerSec, maxFramesPerSec, copiesSent, scrollsDetected, encoder.CongestedFrames);
            db.Audit(user.Username, tunnel.ClientIp, "app.disconnect", $"{app.Name} ({(int)(DateTimeOffset.UtcNow - started).TotalMinutes} min)");
        }
    }
}

/// <summary>Štandardná šípka (keď server pošle „predvolený“ kurzor).</summary>
internal static class DefaultCursor
{
    public static readonly (int W, int H, byte[] Bgra) Arrow = Build();

    private static (int, int, byte[]) Build()
    {
        string[] rows =
        {
            "X..........", "XX.........", "XOX........", "XOOX.......", "XOOOX......", "XOOOOX.....", "XOOOOOX....",
            "XOOOOOOX...", "XOOOOOOOX..", "XOOOOOOOOX.", "XOOOOOXXXXX", "XOOXOOX....", "XOX.XOOX...", "XX..XOOX...",
            "X....XOOX..", ".....XOOX..", "......XX...",
        };
        int w = rows[0].Length, h = rows.Length;
        var data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = rows[y][x];
                int o = (y * w + x) * 4;
                if (c == 'X') { data[o + 3] = 255; }
                else if (c == 'O') { data[o] = data[o + 1] = data[o + 2] = 255; data[o + 3] = 255; }
            }
        return (w, h, data);
    }
}
