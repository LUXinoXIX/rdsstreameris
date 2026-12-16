using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Data;
using Rsx.Portal.Guac;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Api;

public sealed record SettingsUpdate(PortalSettings Settings, string? RadiusSecret);
public sealed record RadiusTest(string Username, string Code);
public sealed record AccessRow(string Id, string Name, string? Icon, bool Enabled, bool Visible, string? Via);

public static partial class AdminApi
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex IdRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorRegex();

    public static void MapAdminApi(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization("admin");

        // ---------- Aplikácie ----------
        admin.MapGet("/apps", (PortalDb db) => Results.Ok(db.GetApps()));

        admin.MapPut("/apps/{id}", async (string id, AppDefinition input, PortalDb db, RemoteAppPublisher publisher, IOptions<PortalOptions> o,
            IDirectory directory, CredentialVault vault, ClaimsPrincipal u, HttpContext http, ILogger<PortalDb> log, CancellationToken ct) =>
        {
            input.Id = id.ToLowerInvariant();
            if (!IdRegex().IsMatch(input.Id)) return Results.BadRequest(new { message = "ID smie obsahovať len malé písmená, čísla a pomlčku." });
            if (string.IsNullOrWhiteSpace(input.Name)) return Results.BadRequest(new { message = "Zadajte názov aplikácie." });
            if (string.IsNullOrWhiteSpace(input.ExePath)) return Results.BadRequest(new { message = "Zadajte cestu k programu (.exe) na serveri." });
            input.Alias = AliasRules.Normalize(string.IsNullOrWhiteSpace(input.Alias) ? Regex.Replace(input.Name, "[^A-Za-z0-9]", "") : input.Alias, o.Value.AliasPrefix);
            if (!AliasRules.IsValid(input.Alias, o.Value.AliasPrefix)) return Results.BadRequest(new { message = $"Alias smie obsahovať len písmená, čísla a _ a musí začínať {o.Value.AliasPrefix}." });
            if (input.Icon is { Length: > 350_000 }) return Results.BadRequest(new { message = "Ikona je príliš veľká (max. 256 kB)." });
            if (input.Icon != null && !input.Icon.StartsWith("data:image/", StringComparison.Ordinal)) input.Icon = null;
            if (db.GetApps().Any(a => a.Id != input.Id && string.Equals(a.Alias, input.Alias, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { message = "Tento alias už používa iná aplikácia." });

            // Priradenia platia tak, ako ich poslal admin; starý zoznam skupín sa z nich len odvodí.
            AppAccess.Normalize(input, convertLegacy: false);
            // Ručne zadaným menám skúsi dohľadať SID v AD; keď AD nie je dostupné, priradenie platí podľa názvu.
            IReadOnlyList<string> unresolved = Array.Empty<string>();
            var cred = AdminCredential(u, vault);
            if (cred != null && input.Assignments.Any(a => a.Sid == null))
            {
                try { unresolved = await directory.ResolveAsync(input.Assignments, cred, ct); }
                catch (DirectoryException ex) { log.LogInformation("SID k priradeniam sa nedohľadali: {Message}", ex.Message); }
                AppAccess.Normalize(input, convertLegacy: false);
            }

            var old = db.GetApp(input.Id);
            db.SaveApp(input);
            if (old != null && !string.Equals(old.Alias, input.Alias, StringComparison.OrdinalIgnoreCase)) publisher.Unpublish(old.Alias);
            var warning = publisher.Publish(input);
            if (unresolved.Count > 0)
                warning = (warning == null ? "" : warning + " ") + $"V AD sa nenašli: {string.Join(", ", unresolved)}. Priradenie platí podľa názvu.";
            if (old == null || !AppAccess.SameAssignments(old, input))
                db.Audit(u.Identity!.Name, AuthService.ClientIp(http), "admin.app_access_changed",
                    $"{input.Name}: {(input.Assignments.Count == 0 ? "len admini" : string.Join(", ", input.Assignments.Select(AppAccess.Describe)))}");
            db.Audit(u.Identity!.Name, AuthService.ClientIp(http), old == null ? "admin.app_created" : "admin.app_updated", input.Name);
            return Results.Ok(new { app = input, warning, published = publisher.Enabled && unresolved.Count == 0 && warning == null });
        });

        admin.MapDelete("/apps/{id}", (string id, PortalDb db, RemoteAppPublisher publisher, ClaimsPrincipal u, HttpContext http) =>
        {
            var a = db.GetApp(id);
            if (a == null) return Results.NotFound();
            db.DeleteApp(id);
            publisher.Unpublish(a.Alias);
            db.Audit(u.Identity!.Name, AuthService.ClientIp(http), "admin.app_deleted", a.Name);
            return Results.Ok();
        });

        // ---------- Active Directory: výber používateľov a skupín, prehľad prístupov ----------
        admin.MapGet("/directory/search", async (string? q, IDirectory directory, CredentialVault vault, ClaimsPrincipal u, CancellationToken ct) =>
        {
            q = q?.Trim() ?? "";
            if (q.Length < 2) return Results.Ok(Array.Empty<DirectoryEntry>());
            var cred = AdminCredential(u, vault);
            if (cred == null) return Results.Unauthorized();
            try { return Results.Ok(await directory.SearchAsync(q, cred, ct)); }
            catch (DirectoryException ex) { return Results.BadRequest(new { message = ex.Message }); }
        });

        admin.MapGet("/access", async (string? user, PortalDb db, IDirectory directory, CredentialVault vault, ClaimsPrincipal u, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(user)) return Results.BadRequest(new { message = "Zadajte používateľa." });
            var cred = AdminCredential(u, vault);
            if (cred == null) return Results.Unauthorized();
            DirectoryUser? found;
            try { found = await directory.LookupUserAsync(user, cred, ct); }
            catch (DirectoryException ex) { return Results.BadRequest(new { message = ex.Message }); }
            if (found == null) return Results.NotFound(new { message = $"Používateľ {user.Trim()} sa v AD nenašiel." });
            var s = found.Subject;
            var apps = db.GetApps().Select(a =>
            {
                var match = AppAccess.FindMatch(a, s);
                return new AccessRow(a.Id, a.Name, a.Icon, a.Enabled, AppAccess.CanUse(a, s),
                    match != null ? AppAccess.Describe(match) : s.IsAdmin ? "administrátor portálu" : null);
            }).ToList();
            return Results.Ok(new { user = found.Entry, isAdmin = s.IsAdmin, groups = found.Groups, apps });
        });

        // ---------- Nastavenia (prihlásenie a MFA, systém, vzhľad) ----------
        admin.MapGet("/settings", (PortalDb db) =>
        {
            var s = db.GetSettings();
            var hasSecret = s.Mfa.Radius.SecretProtected != null;
            s.Mfa.Radius.SecretProtected = null; // tajomstvo sa nikdy nevracia
            return Results.Ok(new { settings = s, radiusSecretSet = hasSecret });
        });

        admin.MapPut("/settings", (SettingsUpdate upd, PortalDb db, AuthService auth, ClaimsPrincipal u, HttpContext http) =>
        {
            var current = db.GetSettings();
            var s = upd.Settings;
            if (!ColorRegex().IsMatch(s.Branding.AccentColor)) return Results.BadRequest(new { message = "Farba musí byť v tvare #RRGGBB." });
            if (string.IsNullOrWhiteSpace(s.Branding.PortalName)) return Results.BadRequest(new { message = "Zadajte názov portálu." });
            s.Branding.PortalName = s.Branding.PortalName.Trim();
            if (s.Branding.PortalName.Length > 80) return Results.BadRequest(new { message = "Názov portálu môže mať najviac 80 znakov." });
            if (!Enum.IsDefined(s.Branding.Theme) || !Enum.IsDefined(s.Branding.Density) || !Enum.IsDefined(s.Branding.LoginBackground))
                return Results.BadRequest(new { message = "Neplatná téma, hustota alebo pozadie prihlásenia." });
            s.Branding.CornerRadius = Math.Clamp(s.Branding.CornerRadius, 0, 24);
            s.Branding.LoginImageDim = Math.Clamp(s.Branding.LoginImageDim, 0, 70);
            s.Branding.LogoLetter = string.IsNullOrWhiteSpace(s.Branding.LogoLetter) ? null : new string(s.Branding.LogoLetter.Trim().Take(2).ToArray());
            foreach (var n in s.Mfa.InternalNetworks.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                var cidr = n.Contains('/') ? n.Trim() : n.Trim() + "/32";
                if (!IPNetwork.TryParse(cidr, out _)) return Results.BadRequest(new { message = $"Neplatný rozsah siete: {n}" });
            }
            s.Mfa.InternalNetworks = s.Mfa.InternalNetworks.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
            if (string.IsNullOrWhiteSpace(s.System.RdpHost)) return Results.BadRequest(new { message = "Zadajte RDP server." });
            if (s.Mfa.Mode == MfaMode.Radius && string.IsNullOrWhiteSpace(s.Mfa.Radius.Server)) return Results.BadRequest(new { message = "Zadajte RADIUS server." });

            s.Mfa.Radius.SecretProtected = string.IsNullOrEmpty(upd.RadiusSecret) ? current.Mfa.Radius.SecretProtected : auth.ProtectSecret(upd.RadiusSecret);
            if (s.Mfa.Mode == MfaMode.Radius && s.Mfa.Radius.SecretProtected == null) return Results.BadRequest(new { message = "Zadajte zdieľané tajomstvo RADIUS." });
            s.Branding.AssetVersion = current.Branding.AssetVersion;
            s.Mfa.IdleLogoutMinutes = Math.Clamp(s.Mfa.IdleLogoutMinutes, 0, 1440);
            s.Mfa.MaxSessionHours = Math.Clamp(s.Mfa.MaxSessionHours, 0, 240);
            db.SaveSettings(s);
            if (current.Mfa.Mode != s.Mfa.Mode)
                db.Audit(u.Identity!.Name, AuthService.ClientIp(http), "admin.mfa_mode_changed", $"{current.Mfa.Mode} → {s.Mfa.Mode}");
            db.Audit(u.Identity!.Name, AuthService.ClientIp(http), "admin.settings_saved");
            return Results.Ok();
        });

        // ---------- HTTPS certifikát (.pfx / .p12) ----------
        admin.MapPost("/certificate", async (HttpRequest req, DataPaths paths, PortalDb db, ClaimsPrincipal u) =>
        {
            var form = await req.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Results.BadRequest(new { message = "Vyberte súbor .pfx alebo .p12." });
            if (file.Length > 256 * 1024) return Results.BadRequest(new { message = "Súbor je príliš veľký (max. 256 kB)." });
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var r = HttpsCertificate.Import(ms.ToArray(), form["password"].ToString(), req.Host.Host, paths);
            if (!r.Ok) return Results.BadRequest(new { message = r.Message });
            db.Audit(u.Identity!.Name, null, "admin.certificate_imported", r.Message);
            return Results.Ok(new { message = r.Message, warnings = r.Warnings });
        }).DisableAntiforgery();

        // ---------- Branding ----------
        admin.MapPost("/branding/{kind}", async (string kind, HttpRequest req, PortalDb db, ClaimsPrincipal u) =>
        {
            if (!PortalApi.AssetKinds.Contains(kind)) return Results.NotFound();
            var form = await req.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file == null || file.Length == 0) return Results.BadRequest(new { message = "Vyberte súbor." });
            bool background = kind == "login-bg";
            long max = background ? 2 * 1024 * 1024 : 1024 * 1024;
            if (file.Length > max) return Results.BadRequest(new { message = background ? "Obrázok je väčší ako 2 MB." : "Súbor je väčší ako 1 MB." });
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var data = ms.ToArray();
            var mime = DetectImage(data);
            if (mime == null) return Results.BadRequest(new { message = "Podporované sú PNG, JPG, SVG, ICO a WebP." });
            if (background && mime is not ("image/png" or "image/jpeg" or "image/webp"))
                return Results.BadRequest(new { message = "Pozadie prihlásenia môže byť JPG, PNG alebo WebP." });
            db.SaveAsset(kind, mime, data);
            BumpAssetVersion(db);
            db.Audit(u.Identity!.Name, null, "admin.branding_uploaded", kind);
            return Results.Ok();
        }).DisableAntiforgery();

        admin.MapDelete("/branding/{kind}", (string kind, PortalDb db, ClaimsPrincipal u) =>
        {
            if (!PortalApi.AssetKinds.Contains(kind)) return Results.NotFound();
            db.DeleteAsset(kind);
            BumpAssetVersion(db);
            db.Audit(u.Identity!.Name, null, "admin.branding_deleted", kind);
            return Results.Ok();
        });

        // ---------- Relácie, audit, MFA ----------
        admin.MapGet("/sessions", (TunnelRegistry reg) => Results.Ok(reg.List().Select(t => new { t.Id, t.Username, t.AppName, t.ClientIp, t.Started })));
        admin.MapDelete("/sessions/{id}", (string id, TunnelRegistry reg, PortalDb db, ClaimsPrincipal u) =>
        {
            var ok = reg.Kill(id);
            if (ok) db.Audit(u.Identity!.Name, null, "admin.session_disconnected", id);
            return ok ? Results.Ok() : Results.NotFound();
        });

        admin.MapGet("/audit", (PortalDb db, string? search, int? limit) => Results.Ok(db.GetAudit(Math.Clamp(limit ?? 300, 1, 2000), search)));

        admin.MapGet("/mfa", (PortalDb db) => Results.Ok(db.ListMfa().Select(m => new { m.Username, m.EnrolledAt, m.LockedUntil })));
        admin.MapDelete("/mfa/{username}", (string username, PortalDb db, ClaimsPrincipal u) =>
        {
            db.DeleteMfa(username);
            db.Audit(u.Identity!.Name, null, "admin.mfa_reset", username);
            return Results.Ok();
        });

        // ---------- Stav a testy ----------
        admin.MapGet("/status", async (PortalDb db, CredentialVault vault, TunnelRegistry reg, RemoteAppPublisher pub, DataPaths paths, IOptions<PortalOptions> o, CancellationToken ct) =>
        {
            var sys = db.GetSettings().System;
            return Results.Ok(new
            {
                version = typeof(AdminApi).Assembly.GetName().Version?.ToString(3),
                rdpLibrary = Rsx.Portal.Rdp.RsxRdpNative.TryVersion(),
                rdp = await MaintenanceService.ProbeAsync(sys.RdpHost, sys.RdpPort, ct),
                rdpEndpoint = $"{sys.RdpHost}:{sys.RdpPort}",
                loggedInUsers = vault.Count,
                activeConnections = reg.List().Count,
                remoteAppPublishing = pub.Enabled,
                publishedAliases = pub.ListOwn(),
                authProvider = o.Value.AuthProvider,
                adminGroups = o.Value.AdminGroups,
                dataDir = paths.DataDir,
                os = Environment.OSVersion.VersionString,
                certificate = HttpsCertificateInfo.Current,
                logDir = paths.LogDir,
            });
        });

        admin.MapPost("/test/radius", async (RadiusTest t, PortalDb db, AuthService auth, CancellationToken ct) =>
        {
            var r = await auth.TestRadiusAsync(db.GetSettings().Mfa.Radius, t.Username, t.Code, ct);
            return Results.Ok(new { result = r.ToString() });
        });

        admin.MapPost("/backup", (PortalDb db, DataPaths paths, ClaimsPrincipal u) =>
        {
            var file = db.Backup(paths.BackupDir);
            db.Audit(u.Identity!.Name, null, "admin.backup", file);
            return Results.Ok(new { file });
        });
    }

    /// <summary>Údaje prihláseného admina z pamäte portálu, ktorými sa portál pýta AD.</summary>
    private static DirectoryCredential? AdminCredential(ClaimsPrincipal u, CredentialVault vault)
    {
        var sid = u.FindFirstValue(AuthService.SessionClaim);
        var c = sid == null ? null : vault.Get(sid);
        return c == null ? null : new DirectoryCredential(c.Value.User.RdpUsername, c.Value.User.RdpDomain, c.Value.Password, c.Value.User.BindName);
    }

    private static void BumpAssetVersion(PortalDb db)
    {
        var s = db.GetSettings();
        s.Branding.AssetVersion = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.SaveSettings(s);
    }

    internal static string? DetectImage(byte[] d)
    {
        if (d.Length > 8 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) return "image/png";
        if (d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return "image/jpeg";
        if (d.Length > 4 && d[0] == 0 && d[1] == 0 && d[2] == 1 && d[3] == 0) return "image/x-icon";
        if (d.Length > 12 && d[0] == 'R' && d[1] == 'I' && d[2] == 'F' && d[3] == 'F' && d[8] == 'W' && d[9] == 'E' && d[10] == 'B' && d[11] == 'P') return "image/webp";
        var head = System.Text.Encoding.UTF8.GetString(d, 0, Math.Min(d.Length, 512)).TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) || (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
            return "image/svg+xml";
        return null;
    }
}
