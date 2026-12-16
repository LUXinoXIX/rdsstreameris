using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;
using Rsx.Portal.Api;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Data;
using Rsx.Portal.Guac;
using Rsx.Portal.Infrastructure;

var dataDir = Environment.GetEnvironmentVariable("RSX_DATA_DIR") ?? DataPaths.DefaultDataDir();
var paths = new DataPaths(dataDir);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // Služba beží s pracovným priečinkom system32 – obsah (wwwroot) hľadáme pri .exe; pri vývoji v priečinku projektu.
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) || !Directory.Exists("wwwroot")
        ? AppContext.BaseDirectory : Directory.GetCurrentDirectory(),
});
builder.Configuration.AddJsonFile(Path.Combine(paths.DataDir, "config.json"), optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables("RSX_");
builder.Host.UseWindowsService(o => o.ServiceName = "RsxPortal");
builder.Logging.AddProvider(new FileLoggerProvider(paths.LogDir));

// OpenSSL legacy provider (RC4/MD4) pribalený vedľa portálu – FreeRDP ho potrebuje na RDS licencovanie a NTLM.
var osslModules = Path.Combine(AppContext.BaseDirectory, "ossl-modules");
if (Directory.Exists(osslModules) && Environment.GetEnvironmentVariable("OPENSSL_MODULES") == null)
    Environment.SetEnvironmentVariable("OPENSSL_MODULES", osslModules);

// Log natívneho RDP jadra (FreeRDP/WinPR) do súboru – WinPR číta tieto premenné pri prvom použití knižnice.
// Úroveň sa dá zmeniť v config.json: "Portal": { "RdpLogLevel": "DEBUG" }.
if (Environment.GetEnvironmentVariable("WLOG_APPENDER") == null)
{
    Environment.SetEnvironmentVariable("WLOG_APPENDER", "FILE");
    Environment.SetEnvironmentVariable("WLOG_LEVEL", builder.Configuration["Portal:RdpLogLevel"] ?? "INFO");
    Environment.SetEnvironmentVariable("WLOG_FILEAPPENDER_OUTPUT_FILE_PATH", paths.LogDir);
    Environment.SetEnvironmentVariable("WLOG_FILEAPPENDER_OUTPUT_FILE_NAME", "freerdp.log");
    // Diagnostika RemoteApp: schopnosti spojenia a okenné príkazy servera (dá sa vypnúť v config.json "Portal:RdpLogFilter": "").
    var filter = builder.Configuration["Portal:RdpLogFilter"]
        ?? "com.freerdp.core.capabilities:TRACE,com.freerdp.core.window:TRACE,com.freerdp.core.update:DEBUG,com.freerdp.core.orders:DEBUG";
    if (!string.IsNullOrWhiteSpace(filter)) Environment.SetEnvironmentVariable("WLOG_FILTER", filter);
}

builder.Services.Configure<PortalOptions>(builder.Configuration.GetSection(PortalOptions.Section));
builder.Services.PostConfigure<PortalOptions>(o =>
{
    o.AdminGroups = o.AdminGroups.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    if (o.AdminGroups.Count == 0) o.AdminGroups.Add("RSX-Admins");
});
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<PortalDb>();
builder.Services.AddSingleton<CredentialVault>();
builder.Services.AddSingleton<TunnelRegistry>();
builder.Services.AddSingleton<Rsx.Portal.Rdp.RdpHub>();
builder.Services.AddSingleton<Rsx.Portal.Rdp.NativeTunnelHandler>();
builder.Services.AddSingleton<RadiusClient>();
builder.Services.AddSingleton<RemoteAppPublisher>();
builder.Services.AddSingleton<RdpFileBuilder>();
builder.Services.AddSingleton<IDirectory>(sp =>
    string.Equals(sp.GetRequiredService<IOptions<PortalOptions>>().Value.AuthProvider, "Demo", StringComparison.OrdinalIgnoreCase)
        ? new DemoDirectory(sp.GetRequiredService<IOptions<PortalOptions>>())
        : new AdDirectory(sp.GetRequiredService<IOptions<PortalOptions>>(), sp.GetRequiredService<ILogger<AdDirectory>>()));
builder.Services.AddScoped<AuthService>();
builder.Services.AddHostedService<MaintenanceService>();

// Konektor overenia hesla (Windows / LDAP / Demo) podľa konfigurácie.
builder.Services.AddSingleton<IPasswordVerifier>(sp =>
{
    var o = sp.GetRequiredService<IOptions<PortalOptions>>();
    var provider = o.Value.AuthProvider;
    if (string.Equals(provider, "Demo", StringComparison.OrdinalIgnoreCase)) return new DemoPasswordVerifier(o);
    if (string.Equals(provider, "Ldap", StringComparison.OrdinalIgnoreCase))
        return new LdapPasswordVerifier(o, sp.GetRequiredService<ILogger<LdapPasswordVerifier>>());
    if (OperatingSystem.IsWindows())
        return new WindowsPasswordVerifier(o, sp.GetRequiredService<ILogger<WindowsPasswordVerifier>>());
    throw new InvalidOperationException("AuthProvider 'Windows' funguje len na Windows. Na test použite 'Demo' alebo 'Ldap'.");
});

var dpBuilder = builder.Services.AddDataProtection()
    .SetApplicationName("RsxPortal")
    .PersistKeysToFileSystem(new DirectoryInfo(paths.KeysDir));
if (OperatingSystem.IsWindows()) dpBuilder.ProtectKeysWithDpapi(protectToLocalMachine: true);

builder.Services.AddAuthentication(AuthService.Scheme).AddCookie(AuthService.Scheme, o =>
{
    o.Cookie.Name = "rsx_session";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan = CredentialVault.IdleTimeout;
    o.SlidingExpiration = true;
    o.Events = new CookieAuthenticationEvents
    {
        OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; },
        OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; },
        // Ak sa služba reštartovala, heslo pre RDP v pamäti nie je – používateľ sa musí prihlásiť znova.
        OnValidatePrincipal = ctx =>
        {
            var sid = ctx.Principal?.FindFirst(AuthService.SessionClaim)?.Value;
            var vault = ctx.HttpContext.RequestServices.GetRequiredService<CredentialVault>();
            if (sid == null || !vault.Touch(sid)) ctx.RejectPrincipal();
            return Task.CompletedTask;
        }
    };
});
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("admin", p => p.RequireClaim(AuthService.AdminClaim, "true"));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "?",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

// HTTPS certifikát zo Windows úložiska (odtlačok) alebo PFX súboru.
builder.WebHost.ConfigureKestrel((ctx, k) =>
{
    var o = ctx.Configuration.GetSection(PortalOptions.Section).Get<PortalOptions>() ?? new PortalOptions();
    X509Certificate2? cert = null;
    if (!string.IsNullOrWhiteSpace(o.CertificateThumbprint) && OperatingSystem.IsWindows())
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        cert = store.Certificates.Find(X509FindType.FindByThumbprint, o.CertificateThumbprint.Replace(" ", ""), validOnly: false)
            .OfType<X509Certificate2>().FirstOrDefault();
    }
    else if (!string.IsNullOrWhiteSpace(o.CertificatePfx) && File.Exists(o.CertificatePfx))
    {
        cert = X509CertificateLoader.LoadPkcs12FromFile(o.CertificatePfx, o.CertificatePfxPassword);
    }
    HttpsCertificate.Set(cert);
    // Len HTTP/1.1: WebSocket cez HTTP/2 (RFC 8441) robí problémy s niektorými prehliadačmi, proxy a antivírusmi.
    k.ConfigureEndpointDefaults(l => l.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1);
    if (cert != null)
        k.ConfigureHttpsDefaults(h => { h.ServerCertificateSelector = (_, _) => HttpsCertificate.Current; h.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13; });
    k.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
});

var app = builder.Build();

// Prvé spustenie: počiatočné nastavenia a ukážková aplikácia.
Seed.Run(app.Services);

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "same-origin";
    h["X-Frame-Options"] = "DENY";
    h["Permissions-Policy"] = "camera=(), microphone=(self), geolocation=(), clipboard-read=(self), clipboard-write=(self), keyboard-map=(self)";
    if (ctx.Request.IsHttps) h["Strict-Transport-Security"] = "max-age=31536000";
    if (!ctx.Request.Path.StartsWithSegments("/api"))
        h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; " +
            "connect-src 'self' ws: wss: http://127.0.0.1:* http://localhost:*; media-src 'self' blob:; worker-src 'self' blob:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    // Ochrana pred CSRF: zmeny cez API len s vlastnou hlavičkou (prehliadač ju cross-site bez CORS nepošle).
    if (ctx.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
        && !ctx.WebSockets.IsWebSocketRequest && ctx.Request.Headers["X-RSX"] != "1")
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsync("Missing X-RSX header");
        return;
    }
    await next();
});
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseDefaultFiles();
// index.html sa nesmie držať v cache prehliadača – inak po aktualizácii portálu ukazuje staré rozhranie
// (odkazuje na staré súbory assets). Súbory v assets majú v názve hash, tie sa cachovať môžu.
var noCacheHtml = new StaticFileOptions
{
    OnPrepareResponse = c =>
    {
        if (c.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || c.File.Name == "sw.js")
            c.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    },
};
app.UseStaticFiles(noCacheHtml);

app.MapPortalApi();
app.MapAdminApi();
app.MapFallbackToFile("index.html", noCacheHtml);

app.Logger.LogInformation("RSX Portál štartuje, dáta: {DataDir}", paths.DataDir);
app.Run();

public partial class Program { }
