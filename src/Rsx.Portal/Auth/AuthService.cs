using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Rsx.Portal.Data;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Auth;

public sealed record LoginRequest(string Username, string Password, string? Code, bool RememberDevice);
public sealed record EnrollRequest(string Code, bool RememberDevice);
public sealed record ChangePasswordRequest(string OldPassword, string NewPassword);

public sealed record LoginResponse(string Status, string? Message = null, string? OtpAuthUri = null, string? Secret = null, IReadOnlyList<string>? BackupCodes = null);

/// <summary>Prihlásenie: heslo (konektor IPasswordVerifier) + MFA konektor (žiadne / TOTP / RADIUS).</summary>
public sealed class AuthService(
    IPasswordVerifier verifier,
    PortalDb db,
    CredentialVault vault,
    RadiusClient radius,
    IDataProtectionProvider dp,
    IOptions<PortalOptions> options)
{
    public const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string PendingCookie = "rsx_pending";
    public const string DeviceCookie = "rsx_device";
    public const string SessionClaim = "rsx:sid";
    public const string GroupClaim = "rsx:grp";
    public const string AdminClaim = "rsx:admin";

    private static readonly ConcurrentDictionary<string, Pending> PendingLogins = new();
    private static readonly ConcurrentDictionary<string, long> LastTotpStep = new();
    private readonly IDataProtector _secretProtector = dp.CreateProtector("Rsx.Mfa.Secret.v1");
    private readonly IDataProtector _deviceProtector = dp.CreateProtector("Rsx.Mfa.Device.v1");

    private enum Stage { Mfa, Enroll, ChangePassword }

    private sealed class Pending
    {
        public required string LoginName { get; init; }
        public UserIdentity? User { get; init; }
        public required string Password { get; init; }
        public required Stage Stage { get; init; }
        public byte[]? EnrollSecret { get; init; }
        public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
    }

    public async Task<LoginResponse> LoginAsync(HttpContext http, LoginRequest req, CancellationToken ct)
    {
        CleanupPending();
        var ip = ClientIp(http);
        if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password))
            return new("error", "Zadajte meno a heslo.");

        var pr = await verifier.VerifyAsync(req.Username, req.Password, ct);
        switch (pr.Status)
        {
            case PasswordStatus.Ok: break;
            case PasswordStatus.Expired:
            case PasswordStatus.MustChange:
                db.Audit(req.Username, ip, "login.password_expired");
                SetPending(http, new Pending { LoginName = req.Username, Password = req.Password, Stage = Stage.ChangePassword });
                return new("password_expired", pr.Status == PasswordStatus.Expired ? "Platnosť hesla vypršala. Nastavte si nové heslo." : "Pri prvom prihlásení si musíte zmeniť heslo.");
            case PasswordStatus.Locked:
                db.Audit(req.Username, ip, "login.locked");
                return new("error", "Účet je zablokovaný. Kontaktujte správcu.");
            case PasswordStatus.Disabled:
                db.Audit(req.Username, ip, "login.disabled");
                return new("error", "Účet je zakázaný alebo mimo povolený čas prihlásenia.");
            case PasswordStatus.Invalid:
                db.Audit(req.Username, ip, "login.failed");
                return new("error", "Nesprávne meno alebo heslo.");
            default:
                db.Audit(req.Username, ip, "login.error", pr.Message);
                return new("error", "Prihlásenie momentálne nie je možné: " + (pr.Message ?? "chyba overenia"));
        }

        var user = pr.User!;
        var settings = db.GetSettings().Mfa;
        bool mfaNeeded = settings.Mode != MfaMode.None
            && !(settings.SkipForInternalNetworks && NetworkRules.IsInAny(http.Connection.RemoteIpAddress, settings.InternalNetworks))
            && !IsRememberedDevice(http, user.Username);

        if (!mfaNeeded)
        {
            await SignInAsync(http, user, req.Password, "password");
            return new("ok");
        }

        if (settings.Mode == MfaMode.Totp)
        {
            var rec = db.GetMfa(user.Username);
            if (rec?.LockedUntil > DateTimeOffset.UtcNow)
                return new("error", $"Príliš veľa nesprávnych kódov. Skúste to znova po {rec.LockedUntil.Value.ToLocalTime():HH:mm}.");

            if (rec?.SecretProtected == null)
            {
                if (!settings.Totp.RequireEnrollment)
                {
                    await SignInAsync(http, user, req.Password, "password(no-mfa-enrolled)");
                    return new("ok");
                }
                var secret = Totp.NewSecret();
                SetPending(http, new Pending { LoginName = req.Username, User = user, Password = req.Password, Stage = Stage.Enroll, EnrollSecret = secret });
                db.Audit(user.Username, ip, "mfa.enroll_started");
                return new("mfa_enroll", "Zaregistrujte si autentifikátor naskenovaním QR kódu a zadajte kód.",
                    Totp.OtpAuthUri(settings.Totp.Issuer, user.Username, secret), Totp.Base32Encode(secret));
            }

            if (string.IsNullOrWhiteSpace(req.Code))
                return new("mfa_required", "Zadajte kód z autentifikátora.");

            if (!VerifyTotpOrBackup(rec, req.Code, settings))
            {
                RegisterFailure(rec, settings, user.Username, ip);
                return new("error", "Nesprávny kód.");
            }
            rec.FailedCount = 0; rec.LockedUntil = null;
            db.SaveMfa(rec);
        }
        else if (settings.Mode == MfaMode.Radius)
        {
            var rec = db.GetMfa(user.Username) ?? new MfaRecord { Username = user.Username };
            if (rec.LockedUntil > DateTimeOffset.UtcNow)
                return new("error", $"Príliš veľa nesprávnych kódov. Skúste to znova po {rec.LockedUntil.Value.ToLocalTime():HH:mm}.");
            if (!settings.Radius.PushMode && string.IsNullOrWhiteSpace(req.Code))
                return new("mfa_required", "Zadajte kód.");

            var result = await RadiusAsync(settings.Radius, user.RdpUsername, settings.Radius.PushMode ? req.Password : req.Code!.Trim(), ct);
            if (result == RadiusResult.Timeout || result == RadiusResult.Error)
            {
                db.Audit(user.Username, ip, "mfa.radius_error", result.ToString());
                return new("error", "Overovací server (RADIUS) neodpovedá. Skúste to znova alebo kontaktujte správcu.");
            }
            if (result != RadiusResult.Accept)
            {
                RegisterFailure(rec, settings, user.Username, ip);
                return new("error", result == RadiusResult.Challenge ? "RADIUS vyžaduje ďalší krok, ktorý portál zatiaľ nepodporuje." : "Kód bol zamietnutý.");
            }
            if (rec.FailedCount > 0) { rec.FailedCount = 0; rec.LockedUntil = null; db.SaveMfa(rec); }
        }

        if (req.RememberDevice && settings.RememberDeviceDays > 0) SetRememberedDevice(http, user.Username, settings.RememberDeviceDays);
        await SignInAsync(http, user, req.Password, settings.Mode.ToString().ToLowerInvariant());
        return new("ok");
    }

    public async Task<LoginResponse> CompleteEnrollmentAsync(HttpContext http, EnrollRequest req)
    {
        var p = GetPending(http, Stage.Enroll);
        if (p == null) return new("error", "Platnosť registrácie vypršala. Prihláste sa znova.");
        var settings = db.GetSettings().Mfa;
        if (Totp.Verify(p.EnrollSecret!, req.Code, DateTimeOffset.UtcNow, settings.Totp.AllowedDriftSteps) == null)
            return new("error", "Nesprávny kód. Skontrolujte čas v telefóne a skúste znova.");

        var backup = Enumerable.Range(0, 8).Select(_ => RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8")).ToList();
        db.SaveMfa(new MfaRecord
        {
            Username = p.User!.Username,
            SecretProtected = _secretProtector.Protect(Convert.ToBase64String(p.EnrollSecret!)),
            BackupHashes = backup.Select(HashBackup).ToList(),
            EnrolledAt = DateTimeOffset.UtcNow
        });
        ClearPending(http);
        db.Audit(p.User.Username, ClientIp(http), "mfa.enrolled");
        if (req.RememberDevice && settings.RememberDeviceDays > 0) SetRememberedDevice(http, p.User.Username, settings.RememberDeviceDays);
        await SignInAsync(http, p.User, p.Password, "totp(enroll)");
        return new("ok", BackupCodes: backup.Select(c => c[..4] + "-" + c[4..]).ToList());
    }

    public async Task<LoginResponse> ChangeExpiredPasswordAsync(HttpContext http, ChangePasswordRequest req, CancellationToken ct)
    {
        var p = GetPending(http, Stage.ChangePassword);
        if (p == null) return new("error", "Platnosť požiadavky vypršala. Prihláste sa znova.");
        if (string.IsNullOrEmpty(req.NewPassword)) return new("error", "Zadajte nové heslo.");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(req.OldPassword ?? ""), Encoding.UTF8.GetBytes(p.Password)))
            return new("error", "Pôvodné heslo nie je správne.");
        var err = await verifier.ChangePasswordAsync(p.LoginName, req.OldPassword!, req.NewPassword, ct);
        if (err != null)
        {
            db.Audit(p.LoginName, ClientIp(http), "password.change_failed", err);
            return new("error", err);
        }
        ClearPending(http);
        db.Audit(p.LoginName, ClientIp(http), "password.changed");
        return new("password_changed", "Heslo bolo zmenené. Prihláste sa novým heslom.");
    }

    public async Task SignOutAsync(HttpContext http)
    {
        var sid = http.User.FindFirstValue(SessionClaim);
        if (sid != null) vault.Remove(sid);
        db.Audit(http.User.Identity?.Name, ClientIp(http), "logout");
        await http.SignOutAsync(Scheme);
    }

    private async Task SignInAsync(HttpContext http, UserIdentity user, string password, string method)
    {
        ClearPending(http);
        var sid = vault.Add(user, password);
        var adminGroups = options.Value.AdminGroups;
        bool isAdmin = user.Groups.Any(g => adminGroups.Contains(g, StringComparer.OrdinalIgnoreCase));
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.GivenName, user.DisplayName),
            new(SessionClaim, sid),
        };
        claims.AddRange(user.Groups.Select(g => new Claim(GroupClaim, g)));
        if (isAdmin) claims.Add(new Claim(AdminClaim, "true"));
        await http.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)));
        db.Audit(user.Username, ClientIp(http), "login.ok", method + (isAdmin ? " (admin)" : ""));
    }

    private bool VerifyTotpOrBackup(MfaRecord rec, string code, MfaSettings s)
    {
        var digits = new string(code.Where(char.IsDigit).ToArray());
        if (digits.Length == 8)
        {
            var h = HashBackup(digits);
            if (rec.BackupHashes.Remove(h)) { db.Audit(rec.Username, null, "mfa.backup_code_used", $"zostáva {rec.BackupHashes.Count}"); return true; }
            return false;
        }
        var secret = Convert.FromBase64String(_secretProtector.Unprotect(rec.SecretProtected!));
        var step = Totp.Verify(secret, digits, DateTimeOffset.UtcNow, s.Totp.AllowedDriftSteps);
        if (step == null) return false;
        // Ochrana pred opätovným použitím toho istého kódu.
        if (LastTotpStep.TryGetValue(rec.Username, out var last) && step <= last) return false;
        LastTotpStep[rec.Username] = step.Value;
        return true;
    }

    private void RegisterFailure(MfaRecord rec, MfaSettings s, string username, string? ip)
    {
        rec.FailedCount++;
        if (rec.FailedCount >= s.MaxFailedCodes)
        {
            rec.LockedUntil = DateTimeOffset.UtcNow.AddMinutes(s.LockoutMinutes);
            rec.FailedCount = 0;
            db.Audit(username, ip, "mfa.locked", $"{s.LockoutMinutes} min");
        }
        db.SaveMfa(rec);
        db.Audit(username, ip, "mfa.failed");
    }

    private async Task<RadiusResult> RadiusAsync(RadiusSettings r, string username, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Server) || r.SecretProtected == null) return RadiusResult.Error;
        var secret = _secretProtector.Unprotect(r.SecretProtected);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(r.TimeoutSeconds, 2, 120));
        var res = await radius.AuthenticateAsync(r.Server, r.Port, secret, username, password, r.NasIdentifier, timeout, ct);
        if ((res == RadiusResult.Timeout || res == RadiusResult.Error) && !string.IsNullOrWhiteSpace(r.BackupServer))
            res = await radius.AuthenticateAsync(r.BackupServer!, r.Port, secret, username, password, r.NasIdentifier, timeout, ct);
        return res;
    }

    public Task<RadiusResult> TestRadiusAsync(RadiusSettings r, string username, string password, CancellationToken ct) => RadiusAsync(r, username, password, ct);

    public string ProtectSecret(string plain) => _secretProtector.Protect(plain);

    /// <summary>Či prihlasovacia stránka má zobraziť políčko na kód (pre túto IP).</summary>
    public (bool ShowCode, bool Push) LoginPageHints(HttpContext http)
    {
        var s = db.GetSettings().Mfa;
        if (s.Mode == MfaMode.None) return (false, false);
        if (s.SkipForInternalNetworks && NetworkRules.IsInAny(http.Connection.RemoteIpAddress, s.InternalNetworks)) return (false, false);
        if (s.Mode == MfaMode.Radius && s.Radius.PushMode) return (false, true);
        return (true, false);
    }

    private static string HashBackup(string code) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code.Replace("-", ""))));

    // ---------- Zapamätané zariadenie ----------
    private bool IsRememberedDevice(HttpContext http, string username)
    {
        if (!http.Request.Cookies.TryGetValue(DeviceCookie, out var v)) return false;
        try
        {
            var parts = _deviceProtector.Unprotect(v).Split('|');
            return parts.Length == 2 && string.Equals(parts[0], username, StringComparison.OrdinalIgnoreCase)
                && DateTimeOffset.FromUnixTimeSeconds(long.Parse(parts[1])) > DateTimeOffset.UtcNow;
        }
        catch { return false; }
    }

    private void SetRememberedDevice(HttpContext http, string username, int days)
    {
        var exp = DateTimeOffset.UtcNow.AddDays(days);
        http.Response.Cookies.Append(DeviceCookie, _deviceProtector.Protect($"{username}|{exp.ToUnixTimeSeconds()}"),
            new CookieOptions { HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, Expires = exp, IsEssential = true });
    }

    // ---------- Rozpracované prihlásenie ----------
    private static void SetPending(HttpContext http, Pending p)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        PendingLogins[token] = p;
        http.Response.Cookies.Append(PendingCookie, token,
            new CookieOptions { HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, MaxAge = TimeSpan.FromMinutes(10), IsEssential = true });
    }

    private static Pending? GetPending(HttpContext http, Stage stage)
    {
        if (!http.Request.Cookies.TryGetValue(PendingCookie, out var token)) return null;
        if (!PendingLogins.TryGetValue(token, out var p)) return null;
        if (p.Stage != stage || DateTimeOffset.UtcNow - p.Created > TimeSpan.FromMinutes(10)) return null;
        return p;
    }

    private static void ClearPending(HttpContext http)
    {
        if (http.Request.Cookies.TryGetValue(PendingCookie, out var token)) PendingLogins.TryRemove(token, out _);
        http.Response.Cookies.Delete(PendingCookie);
    }

    private static void CleanupPending()
    {
        foreach (var kv in PendingLogins)
            if (DateTimeOffset.UtcNow - kv.Value.Created > TimeSpan.FromMinutes(10)) PendingLogins.TryRemove(kv.Key, out _);
    }

    public static string? ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();
}

public static class PrincipalExtensions
{
    public static bool IsPortalAdmin(this ClaimsPrincipal p) => p.HasClaim(AuthService.AdminClaim, "true");
    public static IReadOnlyList<string> PortalGroups(this ClaimsPrincipal p) => p.FindAll(AuthService.GroupClaim).Select(c => c.Value).ToList();

    /// <summary>
    /// Kto je prihlásený, pre rozhodovanie o prístupe k aplikáciám. SID používateľa a skupín sú len v pamäti portálu
    /// (nie v cookie); keď tam nie sú (napr. po reštarte služby), rozhoduje meno a skupiny z cookie.
    /// </summary>
    public static Apps.AccessSubject AccessSubject(this ClaimsPrincipal p, CredentialVault? vault = null)
    {
        var sid = p.FindFirst(AuthService.SessionClaim)?.Value;
        var user = sid == null || vault == null ? null : vault.GetUser(sid);
        return new Apps.AccessSubject(
            p.Identity?.Name ?? "",
            user?.RdpUsername,
            user?.UserSid,
            user?.Groups ?? p.PortalGroups(),
            (IReadOnlyCollection<string>?)user?.GroupSids ?? Array.Empty<string>(),
            p.IsPortalAdmin());
    }
}
