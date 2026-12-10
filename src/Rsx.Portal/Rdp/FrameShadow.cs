namespace Rsx.Portal.Rdp;

/// <summary>
/// Kópia obrazu, ktorý má prehliadač (všetko, čo mu karta poslala). Slúži na rozpoznanie posunu obsahu:
/// keď sa zmenená oblasť zhoduje so starým obrazom posunutým o pár riadkov (posúvanie zoznamu alebo textu),
/// pošle sa prehliadaču príkaz „kopíruj“ a obrázok len pre nové riadky. Server (DWM) posun ako taký nehlási.
/// </summary>
public sealed class FrameShadow
{
    private byte[] _buf = Array.Empty<byte>();
    private int _w, _h, _stride;

    // posun hľadáme len vo väčších oblastiach – malé zmeny sa oplatí poslať rovno
    public const int MinWidth = 96, MinHeight = 64;
    private const int Samples = 12;

    public int Width => _w;
    public int Height => _h;

    /// <summary>Zmena veľkosti plochy.</summary>
    public void EnsureSize(int w, int h)
    {
        if (w == _w && h == _h) return;
        // prehliadač pri zmene veľkosti vrstvy ponechá doterajší obsah vľavo hore – rovnako aj my
        w = Math.Max(0, w); h = Math.Max(0, h);
        var nb = new byte[(long)w * 4 * h];
        int cw = Math.Min(w, _w) * 4, ch = Math.Min(h, _h);
        for (int row = 0; row < ch; row++) _buf.AsSpan(row * _stride, cw).CopyTo(nb.AsSpan(row * w * 4, cw));
        _buf = nb; _w = w; _h = h; _stride = w * 4;
    }

    /// <summary>Zapíše odoslaný obrázok (BGRX) na jeho miesto.</summary>
    public void Write(DirtyRect r, byte[] data, int stride)
    {
        int x = Math.Max(0, r.X), y = Math.Max(0, r.Y);
        int w = Math.Min(r.Right, _w) - x, h = Math.Min(r.Bottom, _h) - y;
        if (w <= 0 || h <= 0) return;
        for (int row = 0; row < h; row++)
            data.AsSpan((y - r.Y + row) * stride + (x - r.X) * 4, w * 4).CopyTo(_buf.AsSpan((y + row) * _stride + x * 4, w * 4));
    }

    /// <summary>Použije posun rovnako ako prehliadač (zdroj sa číta pred zápisom).</summary>
    public void Copy(CopyRect c)
    {
        var s = c.Src;
        if (s.X < 0 || s.Y < 0 || s.Right > _w || s.Bottom > _h || c.Dx < 0 || c.Dy < 0 || c.Dx + s.W > _w || c.Dy + s.H > _h) return;
        var tmp = new byte[s.W * 4 * s.H];
        for (int row = 0; row < s.H; row++)
            _buf.AsSpan((s.Y + row) * _stride + s.X * 4, s.W * 4).CopyTo(tmp.AsSpan(row * s.W * 4));
        for (int row = 0; row < s.H; row++)
            tmp.AsSpan(row * s.W * 4, s.W * 4).CopyTo(_buf.AsSpan((c.Dy + row) * _stride + c.Dx * 4));
    }

    /// <summary>
    /// Zistí, či nový obsah oblasti <paramref name="r"/> je starý obsah posunutý zvislo. Ak áno, vráti posun
    /// (v rámci oblasti) a zoznam pásov, ktoré treba poslať ako obrázky (nové a nezhodné riadky).
    /// </summary>
    public (CopyRect Copy, List<DirtyRect> Parts)? DetectScroll(DirtyRect r, byte[] data, int stride)
    {
        if (r.W < MinWidth || r.H < MinHeight || r.X < 0 || r.Y < 0 || r.Right > _w || r.Bottom > _h) return null;
        int rowBytes = r.W * 4;

        // hash starých riadkov oblasti; riadky, ktoré sa opakujú (prázdne plochy), sa na hľadanie nehodia
        var old = new Dictionary<ulong, int>(r.H);
        for (int y = 0; y < r.H; y++)
        {
            var hsh = Hash(_buf.AsSpan((r.Y + y) * _stride + r.X * 4, rowBytes));
            old[hsh] = old.ContainsKey(hsh) ? -1 : y;
        }

        // hlasovanie: vzorové nové riadky nájdeme medzi starými
        var votes = new Dictionary<int, int>();
        int step = Math.Max(1, r.H / (Samples + 1));
        for (int y = step / 2; y < r.H; y += step)
        {
            var hsh = Hash(data.AsSpan(y * stride, rowBytes));
            if (old.TryGetValue(hsh, out int oy) && oy >= 0 && oy != y)
                votes[oy - y] = votes.GetValueOrDefault(oy - y) + 1;
        }
        if (votes.Count == 0) return null;
        var best = votes.MaxBy(kv => kv.Value);
        int dy = best.Key; // nový riadok y = starý riadok y + dy
        if (best.Value < 2 || Math.Abs(dy) >= r.H - 8) return null;

        // cieľový blok: riadky, ktorých zdroj (y + dy) je v oblasti
        int y0 = Math.Max(0, -dy), y1 = r.H - Math.Max(0, dy);
        var match = new bool[r.H];
        int matched = 0;
        for (int y = y0; y < y1; y++)
        {
            if (data.AsSpan(y * stride, rowBytes).SequenceEqual(_buf.AsSpan((r.Y + y + dy) * _stride + r.X * 4, rowBytes)))
            { match[y] = true; matched++; }
        }
        // posun sa oplatí, len ak väčšina oblasti naozaj sedí
        if (matched * 10 < r.H * 6) return null;

        // kopírujeme súvislý blok od prvého po posledný zhodný riadok; nezhodné riadky sa pošlú obrázkom po kopírovaní
        int first = Array.IndexOf(match, true), last = Array.LastIndexOf(match, true);
        var copy = new CopyRect(new DirtyRect(r.X, r.Y + first + dy, r.W, last - first + 1), r.X, r.Y + first);
        var rest = new List<DirtyRect>();
        int runStart = -1;
        for (int y = 0; y <= r.H; y++)
        {
            bool need = y < r.H && !match[y];
            if (need && runStart < 0) runStart = y;
            else if (!need && runStart >= 0) { rest.Add(new DirtyRect(r.X, r.Y + runStart, r.W, y - runStart)); runStart = -1; }
        }
        // veľa drobných pásov zlúčime (menej obrázkov)
        while (rest.Count > 8)
        {
            int bi = 0, gap = int.MaxValue;
            for (int i = 0; i + 1 < rest.Count; i++)
            {
                int g = rest[i + 1].Y - rest[i].Bottom;
                if (g < gap) { gap = g; bi = i; }
            }
            rest[bi] = rest[bi].Union(rest[bi + 1]);
            rest.RemoveAt(bi + 1);
        }
        return (copy, rest);
    }

    /// <summary>Vyreže časť zachytenej oblasti ako samostatný obrázok.</summary>
    public static (byte[] Data, int Stride) Slice(DirtyRect whole, byte[] data, int stride, DirtyRect part)
    {
        int rowBytes = part.W * 4;
        var outp = new byte[rowBytes * part.H];
        for (int row = 0; row < part.H; row++)
            data.AsSpan((part.Y - whole.Y + row) * stride + (part.X - whole.X) * 4, rowBytes).CopyTo(outp.AsSpan(row * rowBytes));
        return (outp, rowBytes);
    }

    private static ulong Hash(ReadOnlySpan<byte> row)
    {
        ulong h = 14695981039346656037UL;
        var q = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(row);
        foreach (var v in q) h = (h ^ v) * 1099511628211UL;
        for (int i = q.Length * 8; i < row.Length; i++) h = (h ^ row[i]) * 1099511628211UL;
        return h;
    }
}
