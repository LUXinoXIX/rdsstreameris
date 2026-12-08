using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Infrastructure;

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

/// <summary>
/// WebSocket tunel kompatibilný s Guacamole.WebSocketTunnel (guacamole-common-js).
/// Portál sa sám pripojí na guacd, urobí handshake s RDP parametrami a potom len preposiela inštrukcie.
/// Guacamole web (Tomcat) ani databáza preto nie sú potrebné.
/// </summary>
public sealed partial class GuacTunnelHandler(TunnelRegistry registry, ILogger<GuacTunnelHandler> log)
{
    // Guacamole stavové kódy (posielajú sa ako dôvod zatvorenia WebSocketu).
    public const int StatusServerError = 0x0200;
    public const int StatusUpstreamTimeout = 0x0202;
    public const int StatusUpstreamError = 0x0203;
    public const int StatusUpstreamNotFound = 0x0207;
    public const int StatusClientForbidden = 0x0303;

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafePathChars();

    public static Dictionary<string, string> BuildRdpParameters(AppDefinition app, SystemSettings sys, UserIdentity user, string password, ConnectionRequest req)
    {
        var p = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["hostname"] = sys.RdpHost,
            ["port"] = sys.RdpPort.ToString(),
            ["username"] = user.RdpUsername,
            ["password"] = password,
            ["domain"] = user.RdpDomain ?? sys.RdpDomain ?? "",
            ["security"] = sys.RdpSecurity,
            ["ignore-cert"] = sys.RdpIgnoreCertificate ? "true" : "false",
            ["remote-app"] = "||" + app.Alias,
            ["remote-app-dir"] = app.WorkingDirectory ?? "",
            ["remote-app-args"] = app.Arguments ?? "",
            ["client-name"] = "RSX-Portal",
            ["resize-method"] = "display-update",
            ["enable-font-smoothing"] = "true",
            ["enable-wallpaper"] = "false",
            ["enable-theming"] = "true",
            ["disable-copy"] = app.ClipboardCopy ? "false" : "true",
            ["disable-paste"] = app.ClipboardPaste ? "false" : "true",
            ["disable-audio"] = app.Audio ? "false" : "true",
            ["enable-printing"] = app.Printing == PrintMode.Disabled ? "false" : "true",
            ["printer-name"] = "Tlačiareň portálu",
            ["enable-drive"] = app.Drive ? "true" : "false",
            ["drive-name"] = sys.DriveName,
            ["drive-path"] = sys.DrivePathRoot.TrimEnd('/') + "/" + UnsafePathChars().Replace(user.RdpUsername.ToLowerInvariant(), "_"),
            ["create-drive-path"] = "true",
            ["disable-download"] = app.Download ? "false" : "true",
            ["disable-upload"] = app.Upload ? "false" : "true",
            ["timezone"] = req.Timezone ?? sys.Timezone ?? "",
        };
        if (!string.IsNullOrWhiteSpace(sys.KeyboardLayout)) p["server-layout"] = sys.KeyboardLayout!;
        return p;
    }

    public async Task RunAsync(HttpContext http, AppDefinition app, SystemSettings sys, UserIdentity user, string password, ConnectionRequest req, Data.PortalDb db)
    {
        using var ws = await http.WebSockets.AcceptWebSocketAsync("guacamole");
        var sendLock = new SemaphoreSlim(1, 1);

        async Task SendText(string text, CancellationToken ct)
        {
            await sendLock.WaitAsync(ct);
            try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct); }
            finally { sendLock.Release(); }
        }

        async Task Close(int status, string? logMessage = null)
        {
            if (logMessage != null) log.LogWarning("Tunel {App}/{User}: {Message}", app.Id, user.Username, logMessage);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(status == 0 ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.InternalServerError,
                        status.ToString(), CancellationToken.None);
            }
            catch { /* klient už odišiel */ }
        }

        using var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(sys.GuacdHost, sys.GuacdPort, cts.Token);
        }
        catch (Exception ex)
        {
            await Close(StatusUpstreamNotFound, $"guacd {sys.GuacdHost}:{sys.GuacdPort} nedostupný: {ex.Message}");
            return;
        }

        var stream = tcp.GetStream();
        var decoder = Encoding.UTF8.GetDecoder();
        var parser = new GuacParser();
        var readBuf = new byte[64 * 1024];
        var charBuf = new char[Encoding.UTF8.GetMaxCharCount(readBuf.Length)];

        async Task<GuacInstruction> ReadInstruction(CancellationToken ct)
        {
            while (true)
            {
                var drained = parser.Drain().FirstOrDefault();
                if (drained.Instruction != null) return drained.Instruction;
                int n = await stream.ReadAsync(readBuf, ct);
                if (n == 0) throw new IOException("guacd ukončil spojenie počas handshake.");
                int chars = decoder.GetChars(readBuf, 0, n, charBuf, 0);
                parser.Append(new string(charBuf, 0, chars));
            }
        }

        Task Write(GuacInstruction i, CancellationToken ct) => stream.WriteAsync(Encoding.UTF8.GetBytes(i.ToString()), ct).AsTask();

        string? connectionId;
        try
        {
            using var hs = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Write(new GuacInstruction("select", "rdp"), hs.Token);
            var args = await ReadInstruction(hs.Token);
            if (args.Opcode != "args") throw new IOException($"Očakávané 'args', prišlo '{args.Opcode}'.");

            await Write(new GuacInstruction("size", req.Width.ToString(), req.Height.ToString(), req.Dpi.ToString()), hs.Token);
            await Write(new GuacInstruction("audio", req.AudioMimetypes), hs.Token);
            await Write(new GuacInstruction("video"), hs.Token);
            await Write(new GuacInstruction("image", req.ImageMimetypes), hs.Token);
            if (!string.IsNullOrEmpty(req.Timezone ?? sys.Timezone)) await Write(new GuacInstruction("timezone", req.Timezone ?? sys.Timezone!), hs.Token);
            await Write(new GuacInstruction("name", user.Username), hs.Token);

            var p = BuildRdpParameters(app, sys, user, password, req);
            var values = args.Args.Select(name => name.StartsWith("VERSION_", StringComparison.Ordinal) ? name : p.GetValueOrDefault(name, "")).ToArray();
            await Write(new GuacInstruction("connect", values), hs.Token);

            var ready = await ReadInstruction(hs.Token);
            if (ready.Opcode == "error")
            {
                int code = ready.Args.Count > 1 && int.TryParse(ready.Args[1], out var c) ? c : StatusUpstreamError;
                await Close(code, "guacd error: " + string.Join(" ", ready.Args));
                return;
            }
            if (ready.Opcode != "ready") throw new IOException($"Očakávané 'ready', prišlo '{ready.Opcode}'.");
            connectionId = ready.Args.FirstOrDefault();
        }
        catch (Exception ex)
        {
            await Close(StatusUpstreamError, "handshake zlyhal: " + ex.Message);
            return;
        }

        var tunnel = new ActiveTunnel
        {
            Id = connectionId ?? Guid.NewGuid().ToString(),
            Username = user.Username,
            AppId = app.Id,
            AppName = app.Name,
            ClientIp = http.Connection.RemoteIpAddress?.ToString()
        };
        registry.Add(tunnel);
        db.Audit(user.Username, tunnel.ClientIp, "app.connect", app.Name);
        var started = DateTimeOffset.UtcNow;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(tunnel.Cts.Token, http.RequestAborted);
        var ct2 = linked.Token;
        try
        {
            // Interný UUID tunela – Guacamole.WebSocketTunnel ho očakáva ako prvú inštrukciu.
            await SendText(new GuacInstruction("", Guid.NewGuid().ToString()).ToString(), ct2);

            // Zvyšok, čo už prišiel spolu s 'ready'.
            var pending = parser.DrainRaw();
            if (pending != null) await SendText(pending, ct2);

            var downstream = Task.Run(async () =>
            {
                while (!ct2.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(readBuf, ct2);
                    if (n == 0) break;
                    int chars = decoder.GetChars(readBuf, 0, n, charBuf, 0);
                    parser.Append(new string(charBuf, 0, chars));
                    var raw = parser.DrainRaw();
                    if (raw != null) await SendText(raw, ct2);
                }
            }, ct2);

            var upstream = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                var upParser = new GuacParser();
                using var ms = new MemoryStream();
                while (!ct2.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buffer, ct2);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, r.Count);
                        if (ms.Length > 4 * 1024 * 1024) throw new InvalidDataException("Správa od klienta je príliš veľká.");
                    } while (!r.EndOfMessage);

                    upParser.Append(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                    var sb = new StringBuilder();
                    foreach (var (instr, raw) in upParser.Drain())
                    {
                        if (instr.Opcode.Length == 0)
                        {
                            // Interné inštrukcie tunela: na ping odpovieme rovnakou inštrukciou, ostatné zahodíme.
                            if (instr.Args.Count > 0 && instr.Args[0] == "ping") await SendText(raw, ct2);
                            continue;
                        }
                        sb.Append(raw);
                    }
                    if (sb.Length > 0) await stream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct2);
                }
            }, ct2);

            await Task.WhenAny(downstream, upstream);
            linked.Cancel();
            await Close(tunnel.Cts.IsCancellationRequested ? StatusClientForbidden : 0);
        }
        catch (OperationCanceledException)
        {
            await Close(tunnel.Cts.IsCancellationRequested ? StatusClientForbidden : 0);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Tunel ukončený s chybou");
            await Close(StatusServerError);
        }
        finally
        {
            registry.Remove(tunnel.Id);
            db.Audit(user.Username, tunnel.ClientIp, "app.disconnect", $"{app.Name} ({(int)(DateTimeOffset.UtcNow - started).TotalMinutes} min)");
        }
    }
}
