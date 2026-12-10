using System.Collections.Concurrent;
using System.Text;

namespace Rsx.Portal.Infrastructure;

/// <summary>Jednoduchý denný log do C:\ProgramData\RsxPortal\logs\portal-yyyyMMdd.log (uchováva 14 dní).</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private string? _currentFile;
    private StreamWriter? _writer;

    public FileLoggerProvider(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var f in Directory.GetFiles(dir, "portal-*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        }
        catch { }
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                var file = Path.Combine(_dir, $"portal-{DateTime.Now:yyyyMMdd}.log");
                if (file != _currentFile)
                {
                    _writer?.Dispose();
                    _writer = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                    _currentFile = file;
                }
                _writer!.WriteLine(line);
            }
            catch { /* log nesmie zhodiť portál */ }
        }
    }

    public void Dispose()
    {
        lock (_lock) { _writer?.Dispose(); _writer = null; }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= (category.StartsWith("Microsoft.", StringComparison.Ordinal) || category.StartsWith("System.", StringComparison.Ordinal)
                ? LogLevel.Warning : LogLevel.Information);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var cat = category[(category.LastIndexOf('.') + 1)..];
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {logLevel.ToString()[..4].ToUpperInvariant()} {cat}: {formatter(state, exception)}";
            if (exception != null) line += Environment.NewLine + "    " + exception.ToString().Replace(Environment.NewLine, Environment.NewLine + "    ");
            owner.Write(line);
        }
    }
}

/// <summary>Informácie o HTTPS certifikáte, s ktorým portál beží (pre stav v administrácii).</summary>
public static class HttpsCertificateInfo
{
    public static object? Current { get; set; }

    public static void Set(System.Security.Cryptography.X509Certificates.X509Certificate2? cert)
    {
        if (cert == null) { Current = new { configured = false }; return; }
        bool trusted;
        using (var chain = new System.Security.Cryptography.X509Certificates.X509Chain())
        {
            chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
            trusted = chain.Build(cert);
        }
        Current = new
        {
            configured = true,
            subject = cert.Subject,
            issuer = cert.Issuer,
            notAfter = cert.NotAfter,
            selfSigned = cert.Subject == cert.Issuer,
            trusted,
            thumbprint = cert.Thumbprint,
        };
    }
}
