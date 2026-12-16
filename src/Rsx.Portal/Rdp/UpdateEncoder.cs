using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rsx.Portal.Rdp;

/// <summary>
/// Volí formát pre zmenenú oblasť obrazu: PNG (bezstratovo, ostrý text) alebo JPEG pre veľké oblasti, ktoré sa
/// rýchlo menia (posúvanie, video). Oblasť poslaná ako JPEG sa po upokojení pošle znova ako PNG.
/// </summary>
public sealed class UpdateEncoder(bool jpegAllowed)
{
    private const long LargeArea = 256 * 256;      // menšie oblasti vždy PNG
    private const long HotWindowMs = 500;           // opakovaná zmena v tomto čase = „živá“ oblasť
    private const long RefineAfterMs = 700;         // po tomto čase bez zmeny pošleme oblasť bezstratovo
    private const int JpegQuality = 80;
    private const double ComplexBitsPerPixel = 2.0; // PNG nad 2 bity/pixel = obrazový obsah
    private const long CongestedArea = 256 * 256;   // na pomalej sieti JPEG len pre veľké plochy (napr. celý zoznam)
    private const int CongestedPngBytes = 96 * 1024; // … ak by PNG malo aspoň toľko (menšie zmeny ostanú ostré)

    private readonly bool _jpeg = jpegAllowed && OperatingSystem.IsWindows();
    private readonly List<(DirtyRect Rect, long At)> _recent = new();
    private readonly List<DirtyRect> _lossy = new();
    private long _lastLossyAt;

    /// <summary>
    /// Pomalá sieť (prehliadač potvrdzuje snímky neskoro): väčšie zmeny pôjdu hneď ako JPEG a doostria sa,
    /// keď sa obraz upokojí. Text je chvíľu mierne rozmazaný, ale obraz reaguje rýchlejšie.
    /// </summary>
    public bool Congested { get; set; }
    public long CongestedFrames { get; private set; }

    public long PngBytes { get; private set; }
    public long JpegBytes { get; private set; }
    public long PngCount { get; private set; }
    public long JpegCount { get; private set; }

    public (string Mime, byte[] Data) Encode(DirtyRect r, byte[] bgrx, int stride, bool forceLossless = false)
    {
        long now = Environment.TickCount64;
        bool hot = false;
        if (r.Area >= LargeArea)
        {
            _recent.RemoveAll(e => now - e.At > HotWindowMs * 2);
            hot = _recent.Any(e => now - e.At <= HotWindowMs && Overlap(e.Rect, r) * 2 >= r.Area);
            _recent.Add((r, now));
        }
        var png = PngEncoder.Encode(bgrx, r.W, r.H, stride, alpha: false);
        // JPEG len pre „živé“ a obrazovo zložité oblasti (fotky, video); text a plochy farieb sú v PNG menšie a ostré.
        // Na pomalej sieti aj pre každú väčšiu zmenu, ktorej PNG je veľké (napr. prekreslený zoznam).
        bool slowNet = Congested && r.Area >= CongestedArea && png.Length >= CongestedPngBytes;
        if (_jpeg && !forceLossless && (slowNet || (hot && png.Length * 8.0 / r.Area > ComplexBitsPerPixel))
            && OperatingSystem.IsWindowsVersionAtLeast(6, 1))
        {
            try
            {
                var jpg = EncodeJpeg(bgrx, r.W, r.H, stride);
                if (jpg.Length * 10 < png.Length * 7)
                {
                    if (slowNet) CongestedFrames++;
                    _lossy.Add(r);
                    _lastLossyAt = now;
                    JpegBytes += jpg.Length; JpegCount++;
                    return ("image/jpeg", jpg);
                }
            }
            catch (Exception) { /* bez GDI+ ostaneme pri PNG */ }
        }
        PngBytes += png.Length; PngCount++;
        return ("image/png", png);
    }

    /// <summary>Posun obsahu prenesie aj stratovo poslané pixely – aj cieľ treba neskôr doostriť.</summary>
    public void NoteCopy(CopyRect c)
    {
        int n = _lossy.Count;
        for (int i = 0; i < n; i++)
            if (_lossy[i].Intersects(c.Src)) { _lossy.Add(c.Dst); _lastLossyAt = Environment.TickCount64; break; }
    }

    /// <summary>Oblasti poslané stratovo, ktoré sa už upokojili – treba ich poslať znova ako PNG.</summary>
    public List<DirtyRect> TakeRefinements()
    {
        if (_lossy.Count == 0 || Environment.TickCount64 - _lastLossyAt < RefineAfterMs) return new();
        var list = new List<DirtyRect>();
        foreach (var r in _lossy)
        {
            int i = list.FindIndex(x => x.Near(r, 0));
            if (i >= 0) list[i] = list[i].Union(r); else list.Add(r);
        }
        _lossy.Clear();
        return list;
    }

    private static long Overlap(DirtyRect a, DirtyRect b)
    {
        long w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
        long h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        return w > 0 && h > 0 ? w * h : 0;
    }

    private static object? _jpegCodec;

    [SupportedOSPlatform("windows6.1")]
    private static byte[] EncodeJpeg(byte[] bgrx, int w, int h, int stride)
    {
        var codec = (ImageCodecInfo?)(_jpegCodec ??= ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid))
            ?? throw new NotSupportedException("JPEG enkóder nie je dostupný");
        var handle = GCHandle.Alloc(bgrx, GCHandleType.Pinned);
        try
        {
            using var bmp = new Bitmap(w, h, stride, PixelFormat.Format32bppRgb, handle.AddrOfPinnedObject());
            using var ms = new MemoryStream(w * h / 4 + 1024);
            using var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)JpegQuality);
            bmp.Save(ms, codec, p);
            return ms.ToArray();
        }
        finally { handle.Free(); }
    }
}
