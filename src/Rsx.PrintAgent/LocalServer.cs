using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Rsx.PrintAgent.SmartCard;

namespace Rsx.PrintAgent;

/// <summary>
/// Minimalistický HTTP server len na 127.0.0.1 (bez http.sys a bez práv správcu).
/// GET /status, POST /print (telo = PDF). CORS len pre nakonfigurovaný portál.
/// </summary>
internal sealed class LocalServer : IDisposable
{
    private readonly AgentSettings _settings;
    private readonly Func<byte[], string, Task<(bool Ok, string Message)>> _onPrint;
    private readonly Func<IWinSCard> _smartCard;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private const int MaxBody = 50 * 1024 * 1024;

    public LocalServer(AgentSettings settings, Func<byte[], string, Task<(bool, string)>> onPrint, Func<IWinSCard>? smartCard = null)
    {
        _settings = settings;
        _onPrint = onPrint;
        _smartCard = smartCard ?? (() => new WinSCardNative());
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, _settings.Port);
        _listener.Start();
        _ = AcceptLoop();
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Handle(client));
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 30000;
                var stream = client.GetStream();
                var (method, path, headers, body) = await ReadRequest(stream);
                headers.TryGetValue("origin", out var origin);
                var allowed = IsAllowed(origin);
                var cors = new StringBuilder();
                if (origin != null && allowed)
                {
                    cors.Append($"Access-Control-Allow-Origin: {origin}\r\nVary: Origin\r\n");
                    cors.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\n");
                    cors.Append("Access-Control-Allow-Private-Network: true\r\nAccess-Control-Max-Age: 600\r\n");
                }

                if (origin != null && !allowed) { await Respond(stream, 403, "{\"error\":\"origin\"}", ""); return; }
                var route = path.Split('?')[0];
                if (method == "GET" && route == "/scard")
                {
                    await HandleSmartCard(stream, headers, origin);
                    return;
                }
                if (method == "OPTIONS") { await Respond(stream, 204, null, cors.ToString()); return; }
                if (method == "GET" && route == "/status")
                {
                    var printer = string.IsNullOrEmpty(_settings.Printer) ? new System.Drawing.Printing.PrinterSettings().PrinterName : _settings.Printer;
                    await Respond(stream, 200, $"{{\"version\":\"{typeof(LocalServer).Assembly.GetName().Version?.ToString(3)}\",\"printer\":{Json(printer)},\"smartcard\":{(SmartCardAllowed(origin) ? "true" : "false")}}}", cors.ToString());
                    return;
                }
                if (method == "POST" && route == "/print")
                {
                    if (body == null || body.Length < 5 || Encoding.ASCII.GetString(body, 0, 5) != "%PDF-")
                    { await Respond(stream, 400, "{\"error\":\"not a pdf\"}", cors.ToString()); return; }
                    var title = Uri.UnescapeDataString(QueryValue(path, "title") ?? "Dokument z portálu");
                    var (ok, msg) = await _onPrint(body, title);
                    await Respond(stream, ok ? 200 : 500, $"{{\"ok\":{(ok ? "true" : "false")},\"message\":{Json(msg)}}}", cors.ToString());
                    return;
                }
                await Respond(stream, 404, "{\"error\":\"not found\"}", cors.ToString());
            }
            catch { /* nekorektná požiadavka */ }
        }
    }

    /// <summary>
    /// Čítačka kariet: WebSocket ws://127.0.0.1:port/scard. Na rozdiel od tlače je prístup povolený len stránke
    /// nastaveného portálu (WebSocket nepozná CORS, inak by kartu mohla používať ľubovoľná stránka).
    /// Správa = u32 id + požiadavka protokolu; odpoveď = u32 id + odpoveď. Požiadavky sa vybavujú súbežne.
    /// </summary>
    private async Task HandleSmartCard(NetworkStream stream, Dictionary<string, string> headers, string? origin)
    {
        if (!SmartCardAllowed(origin)
            || !headers.TryGetValue("upgrade", out var upgrade) || !upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("sec-websocket-key", out var key) || string.IsNullOrWhiteSpace(key))
        {
            await Respond(stream, 403, "{\"error\":\"smartcard\"}", "");
            return;
        }
        var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(
            Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));

        using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(20) });
        using var bridge = new ScardBridge(_smartCard());
        var sendLock = new SemaphoreSlim(1, 1);
        var pending = new List<Task>();
        Interlocked.Increment(ref _smartCardSessions);
        SmartCardChanged?.Invoke(_smartCardSessions);
        try
        {
            var buffer = new byte[256 * 1024];
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                int len = 0;
                ValueWebSocketReceiveResult r;
                do
                {
                    if (len >= buffer.Length) throw new InvalidDataException("správa je príliš veľká");
                    r = await ws.ReceiveAsync(buffer.AsMemory(len), _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    len += r.Count;
                } while (!r.EndOfMessage);
                if (r.MessageType != WebSocketMessageType.Binary || len < 4) continue;
                var id = buffer.AsSpan(0, 4).ToArray();
                var request = buffer.AsSpan(4, len - 4).ToArray();
                Array.Clear(buffer, 0, len);
                pending.RemoveAll(t => t.IsCompleted);
                pending.Add(Task.Run(async () =>
                {
                    var response = bridge.Handle(request);
                    Array.Clear(request);
                    var msg = new byte[4 + response.Length];
                    id.CopyTo(msg, 0);
                    response.CopyTo(msg, 4);
                    await sendLock.WaitAsync();
                    try { if (ws.State == WebSocketState.Open) await ws.SendAsync(msg, WebSocketMessageType.Binary, true, CancellationToken.None); }
                    catch { }
                    finally { sendLock.Release(); Array.Clear(msg); }
                }));
            }
        }
        catch { /* prehliadač zavrel spojenie */ }
        finally
        {
            bridge.Dispose(); // zruší čakania a uvoľní kontexty, aby skončili aj rozbehnuté požiadavky
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            Interlocked.Decrement(ref _smartCardSessions);
            SmartCardChanged?.Invoke(_smartCardSessions);
        }
    }

    private bool SmartCardAllowed(string? origin) =>
        _settings.SmartCard && origin != null && _settings.AllowedOrigins.Count > 0
        && _settings.AllowedOrigins.Contains(AgentSettings.NormalizeOrigin(origin) ?? "", StringComparer.OrdinalIgnoreCase);

    private int _smartCardSessions;
    /// <summary>Počet spojení portálu s čítačkou kariet sa zmenil.</summary>
    public event Action<int>? SmartCardChanged;

    private bool IsAllowed(string? origin)
    {
        if (origin == null) return true; // nie z prehliadača (napr. test cez curl)
        if (_settings.AllowedOrigins.Count == 0) return true; // portál nie je nastavený – povoliť (test)
        return _settings.AllowedOrigins.Contains(AgentSettings.NormalizeOrigin(origin) ?? "", StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[]? Body)> ReadRequest(NetworkStream s)
    {
        var headerBytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(one);
            if (n == 0) throw new IOException("closed");
            headerBytes.Add(one[0]);
            int c = headerBytes.Count;
            if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n') break;
            if (c > 16384) throw new IOException("headers too large");
        }
        var lines = Encoding.ASCII.GetString(headerBytes.ToArray()).Split("\r\n");
        var first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Skip(1))
        {
            var i = l.IndexOf(':');
            if (i > 0) headers[l[..i].Trim().ToLowerInvariant()] = l[(i + 1)..].Trim();
        }
        byte[]? body = null;
        if (headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var len) && len > 0)
        {
            if (len > MaxBody) throw new IOException("too large");
            body = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = await s.ReadAsync(body.AsMemory(read, len - read));
                if (n == 0) throw new IOException("closed");
                read += n;
            }
        }
        return (first[0].ToUpperInvariant(), first.Length > 1 ? first[1] : "/", headers, body);
    }

    private static async Task Respond(NetworkStream s, int status, string? json, string extraHeaders)
    {
        var bodyBytes = json == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
        var reason = status switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\n{extraHeaders}" +
                   (json != null ? "Content-Type: application/json; charset=utf-8\r\n" : "") +
                   $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head));
        await s.WriteAsync(bodyBytes);
    }

    private static string? QueryValue(string path, string key)
    {
        var q = path.IndexOf('?');
        if (q < 0) return null;
        foreach (var part in path[(q + 1)..].Split('&'))
        {
            var kv = part.Split('=', 2);
            if (kv[0] == key) return kv.Length > 1 ? kv[1].Replace('+', ' ') : "";
        }
        return null;
    }

    private static string Json(string? s) => System.Text.Json.JsonSerializer.Serialize(s ?? "");

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
    }
}
