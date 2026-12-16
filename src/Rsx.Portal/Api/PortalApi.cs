using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Data;
using Rsx.Portal.Guac;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Api;

public sealed record AppTile(string Id, string Name, string? Description, string? Category, string? Icon, bool Favorite, bool Native);

public static class PortalApi
{
    public static readonly string[] AssetKinds = { "logo-light", "logo-dark", "favicon", "login-bg" };

    public static bool CanUse(ClaimsPrincipal user, CredentialVault vault, AppDefinition app) =>
        AppAccess.CanUse(app, user.AccessSubject(vault));

    public static void MapPortalApi(this WebApplication app)
    {
        // ---------- Verejné ----------
        app.MapGet("/api/public/config", (HttpContext http, PortalDb db, AuthService auth, IOptions<PortalOptions> o) =>
        {
            var s = db.GetSettings();
            var (showCode, push) = auth.LoginPageHints(http);
            return Results.Ok(new
            {
                s.Branding.PortalName,
                s.Branding.AccentColor,
                s.Branding.LoginMessage,
                s.Branding.AssetVersion,
                s.Branding.Theme,
                s.Branding.CornerRadius,
                s.Branding.Density,
                s.Branding.LogoLetter,
                s.Branding.LoginBackground,
                s.Branding.LoginImageDim,
                s.Branding.AllowUserTheme,
                assets = AssetKinds.Where(k => db.GetAsset(k) != null).ToArray(),
                mfaMode = s.Mfa.Mode,
                showCode,
                push,
                rememberDeviceDays = s.Mfa.RememberDeviceDays,
                demo = string.Equals(o.Value.AuthProvider, "Demo", StringComparison.OrdinalIgnoreCase),
                printAgentPort = s.System.PrintAgentPort,
            });
        });

        app.MapGet("/branding/{kind}", (string kind, PortalDb db, HttpContext http) =>
        {
            if (!AssetKinds.Contains(kind)) return Results.NotFound();
            var a = db.GetAsset(kind);
            if (a == null) return Results.NotFound();
            http.Response.Headers["Cache-Control"] = "public, max-age=300";
            // SVG môže obsahovať skripty – izolujeme ho.
            http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            return Results.File(a.Value.Data, a.Value.Mime);
        });

        app.MapGet("/manifest.webmanifest", (PortalDb db) =>
        {
            var s = db.GetSettings();
            bool hasFav = db.GetAsset("favicon") != null;
            var manifest = new
            {
                name = s.Branding.PortalName,
                short_name = s.Branding.PortalName,
                start_url = "/",
                scope = "/",
                display = "standalone",
                display_override = new[] { "window-controls-overlay", "standalone" },
                background_color = "#ffffff",
                theme_color = s.Branding.AccentColor,
                icons = hasFav
                    ? new object[] { new { src = $"/branding/favicon?v={s.Branding.AssetVersion}", sizes = "any", purpose = "any" } }
                    : new object[] { new { src = "/icons/app.svg", sizes = "any", type = "image/svg+xml" } },
            };
            return Results.Text(JsonSerializer.Serialize(manifest), "application/manifest+json");
        });

        // ---------- Prihlásenie ----------
        app.MapPost("/api/auth/login", async (HttpContext http, AuthService auth, LoginRequest req, CancellationToken ct) =>
            Results.Ok(await auth.LoginAsync(http, req, ct))).RequireRateLimiting("login");
        app.MapPost("/api/auth/mfa/enroll", async (HttpContext http, AuthService auth, EnrollRequest req) =>
            Results.Ok(await auth.CompleteEnrollmentAsync(http, req))).RequireRateLimiting("login");
        app.MapPost("/api/auth/change-password", async (HttpContext http, AuthService auth, ChangePasswordRequest req, CancellationToken ct) =>
            Results.Ok(await auth.ChangeExpiredPasswordAsync(http, req, ct))).RequireRateLimiting("login");
        app.MapPost("/api/auth/logout", async (HttpContext http, AuthService auth, TunnelRegistry tunnels) =>
        {
            // aplikácie otvorené v iných kartách sa odpoja (na serveri bežia ďalej ako odpojená relácia)
            var sid = http.User.FindFirstValue(AuthService.SessionClaim);
            if (sid != null) tunnels.KillSession(sid);
            await auth.SignOutAsync(http);
            return Results.Ok();
        });

        // ---------- Automatické odhlásenie (nečinnosť, najdlhšie prihlásenie) ----------
        // GET len zistí stav (nepočíta sa ako aktivita), POST zaznamená aktivitu používateľa.
        static object SessionStatus(CredentialVault vault, string sid)
        {
            var r = vault.GetRemaining(sid);
            return new
            {
                idleSeconds = r?.Idle is TimeSpan i ? (int?)Math.Max(0, (int)i.TotalSeconds) : null,
                maxSeconds = r?.Max is TimeSpan m ? (int?)Math.Max(0, (int)m.TotalSeconds) : null,
            };
        }
        app.MapGet("/api/auth/session-status", (ClaimsPrincipal u, CredentialVault vault) =>
            Results.Ok(SessionStatus(vault, u.FindFirstValue(AuthService.SessionClaim)!))).RequireAuthorization();
        app.MapPost("/api/auth/activity", (ClaimsPrincipal u, CredentialVault vault) =>
        {
            var sid = u.FindFirstValue(AuthService.SessionClaim)!;
            vault.MarkActivity(sid);
            return Results.Ok(SessionStatus(vault, sid));
        }).RequireAuthorization();

        // ---------- Prihlásený používateľ ----------
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/me", (ClaimsPrincipal u) => Results.Ok(new
        {
            username = u.Identity!.Name,
            displayName = u.FindFirstValue(ClaimTypes.GivenName),
            isAdmin = u.IsPortalAdmin(),
            groups = u.PortalGroups(),
        }));

        api.MapGet("/apps", (ClaimsPrincipal u, PortalDb db, CredentialVault vault) =>
        {
            var fav = db.GetFavorites(u.Identity!.Name!);
            var subject = u.AccessSubject(vault);
            return Results.Ok(db.GetApps().Where(a => AppAccess.CanUse(a, subject))
                .Select(a => new AppTile(a.Id, a.Name, a.Description, a.Category, a.Icon, fav.Contains(a.Id), a.RequiresSmartCard)));
        });

        api.MapGet("/apps/{id}", (string id, ClaimsPrincipal u, PortalDb db, CredentialVault vault) =>
        {
            var a = db.GetApp(id);
            if (a == null || !CanUse(u, vault, a)) return Results.NotFound();
            return Results.Ok(new { a.Id, a.Name, a.Icon, a.Printing, a.ClipboardCopy, a.ClipboardPaste, a.Upload, a.Download, a.Drive, a.StartMaximized, native = a.RequiresSmartCard });
        });

        api.MapPost("/apps/{id}/favorite", (string id, ClaimsPrincipal u, PortalDb db, CredentialVault vault, FavoriteRequest req) =>
        {
            var a = db.GetApp(id);
            if (a == null || !CanUse(u, vault, a)) return Results.NotFound();
            db.SetFavorite(u.Identity!.Name!, id, req.Favorite);
            return Results.Ok();
        });

        // .rdp pre natívny RDP klient (aplikácie s čítačkou kariet).
        api.MapGet("/apps/{id}/rdp", (string id, ClaimsPrincipal u, PortalDb db, CredentialVault vault, RdpFileBuilder rdp, HttpContext http) =>
        {
            var a = db.GetApp(id);
            if (a == null || !CanUse(u, vault, a)) return Results.NotFound();
            var cred = vault.Get(u.FindFirstValue(AuthService.SessionClaim)!);
            if (cred == null) return Results.Unauthorized();
            var sys = db.GetSettings().System;
            var content = rdp.SignIfConfigured(RdpFileBuilder.Build(a, sys, cred.Value.User.RdpUsername, cred.Value.User.RdpDomain ?? sys.RdpDomain));
            db.Audit(u.Identity!.Name, AuthService.ClientIp(http), "app.rdp_download", a.Name);
            var safe = new string(a.Name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
            return Results.File(Encoding.UTF8.GetBytes(content), "application/x-rdp", safe + ".rdp");
        });

        // Upozornenie: relácia otvorená v inom klientovi bude prevzatá.
        api.MapGet("/session-status", (ClaimsPrincipal u, CredentialVault vault) =>
        {
            var cred = vault.Get(u.FindFirstValue(AuthService.SessionClaim)!);
            if (cred == null) return Results.Unauthorized();
            var sessions = WtsSessions.ForUser(cred.Value.User.RdpUsername, cred.Value.User.RdpDomain);
            var other = sessions.FirstOrDefault(s => s.State == "Active" && !string.Equals(s.ClientName, "RSX-Portal", StringComparison.OrdinalIgnoreCase));
            return Results.Ok(new { hasSession = sessions.Count > 0, activeElsewhere = other != null, clientName = other?.ClientName });
        });

        // WebSocket tunel – natívna RDP brána (FreeRDP) v procese portálu.
        app.Map("/api/tunnel", async (HttpContext http, PortalDb db, CredentialVault vault, Rsx.Portal.Rdp.NativeTunnelHandler handler, ILoggerFactory lf) =>
        {
            var tlog = lf.CreateLogger("Tunnel");
            tlog.LogInformation("Žiadosť o spojenie {App} od {User} ({Ip}), WebSocket={Ws}, protokol {Proto}",
                http.Request.Query["app"].ToString(), http.User.Identity?.Name, http.Connection.RemoteIpAddress, http.WebSockets.IsWebSocketRequest, http.Request.Protocol);
            if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = 400; return; }
            if (http.User.Identity?.IsAuthenticated != true) { http.Response.StatusCode = 401; return; }
            var origin = http.Request.Headers.Origin.ToString();
            if (!string.IsNullOrEmpty(origin) && !string.Equals(new Uri(origin).Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
            { tlog.LogWarning("Spojenie odmietnuté: Origin {Origin} nesedí s adresou {Host}", origin, http.Request.Host.Value); http.Response.StatusCode = 403; return; }

            var q = http.Request.Query;
            var a = db.GetApp(q["app"].ToString());
            if (a == null || !CanUse(http.User, vault, a)) { tlog.LogWarning("Spojenie odmietnuté: aplikácia neexistuje alebo na ňu používateľ nemá právo"); http.Response.StatusCode = 404; return; }
            var cred = vault.Get(http.User.FindFirstValue(AuthService.SessionClaim)!);
            if (cred == null) { tlog.LogWarning("Spojenie odmietnuté: heslo pre RDP nie je v pamäti (treba sa prihlásiť znova)"); http.Response.StatusCode = 401; return; }

            int Int(string k, int def, int min, int max) => int.TryParse(q[k], out var v) ? Math.Clamp(v, min, max) : def;
            var req = new ConnectionRequest(
                Int("width", 1280, 200, 8192), Int("height", 720, 200, 8192), Int("dpi", 96, 48, 384),
                q["audio"].Where(s => s != null).Select(s => s!).ToArray(),
                q["image"].Where(s => s != null).Select(s => s!).DefaultIfEmpty("image/png").ToArray()!,
                q["timezone"].FirstOrDefault());
            await handler.RunAsync(http, a, db.GetSettings().System, cred.Value.User, cred.Value.Password, req, db,
                http.User.FindFirstValue(AuthService.SessionClaim)!);
        }).RequireAuthorization();
    }
}

public sealed record FavoriteRequest(bool Favorite);
