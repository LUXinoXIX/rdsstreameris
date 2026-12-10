using Rsx.Portal.Rdp;

namespace Rsx.Portal.Tests;

public class FrameShadowTests
{
    private const int W = 320, H = 240;

    private static byte[] RandomFrame(int seed)
    {
        var rnd = new Random(seed);
        var b = new byte[W * H * 4];
        rnd.NextBytes(b);
        return b;
    }

    private static (DirtyRect Rect, byte[] Data, int Stride) Region(byte[] frame, DirtyRect r)
        => (r, FrameShadow.Slice(new DirtyRect(0, 0, W, H), frame, W * 4, r).Data, r.W * 4);

    private static void Apply(FrameShadow shadow, (CopyRect Copy, List<DirtyRect> Parts) sc, DirtyRect r, byte[] data, int stride)
    {
        shadow.Copy(sc.Copy);
        foreach (var p in sc.Parts)
        {
            var (pd, ps) = FrameShadow.Slice(r, data, stride, p);
            shadow.Write(p, pd, ps);
        }
    }

    [Theory]
    [InlineData(24)]   // obsah sa posunul nahor (posúvanie dole)
    [InlineData(-37)]  // obsah sa posunul nadol
    public void Detects_vertical_scroll_and_sends_only_new_rows(int dy)
    {
        var old = RandomFrame(1);
        var shadow = new FrameShadow();
        shadow.EnsureSize(W, H);
        shadow.Write(new DirtyRect(0, 0, W, H), old, W * 4);

        // nový obraz: oblasť 200×180 na (40,30) posunutá o dy, odkryté riadky sú nové
        var r = new DirtyRect(40, 30, 200, 180);
        var fresh = RandomFrame(2);
        var next = (byte[])old.Clone();
        for (int y = 0; y < r.H; y++)
        {
            int src = y + dy;
            var row = src >= 0 && src < r.H
                ? old.AsSpan(((r.Y + src) * W + r.X) * 4, r.W * 4)
                : fresh.AsSpan(((r.Y + y) * W + r.X) * 4, r.W * 4);
            row.CopyTo(next.AsSpan(((r.Y + y) * W + r.X) * 4));
        }
        var (rect, data, stride) = Region(next, r);

        var sc = shadow.DetectScroll(rect, data, stride);
        Assert.NotNull(sc);
        Assert.Equal(r.H - Math.Abs(dy), sc.Value.Copy.Src.H);
        Assert.Equal(dy, sc.Value.Copy.Src.Y - sc.Value.Copy.Dy);
        Assert.Equal(Math.Abs(dy), sc.Value.Parts.Sum(p => p.H));

        // po kopírovaní a dokreslení má prehliadač presne nový obraz
        Apply(shadow, sc.Value, rect, data, stride);
        var check = new FrameShadow();
        check.EnsureSize(W, H);
        check.Write(new DirtyRect(0, 0, W, H), next, W * 4);
        Assert.Null(shadow.DetectScroll(rect, data, stride)); // nič nové sa neposunulo
        Assert.True(Same(shadow, check));
    }

    [Fact]
    public void Unrelated_change_is_not_a_scroll()
    {
        var shadow = new FrameShadow();
        shadow.EnsureSize(W, H);
        shadow.Write(new DirtyRect(0, 0, W, H), RandomFrame(1), W * 4);
        var (rect, data, stride) = Region(RandomFrame(3), new DirtyRect(0, 0, 200, 200));
        Assert.Null(shadow.DetectScroll(rect, data, stride));
    }

    [Fact]
    public void Small_regions_are_sent_directly()
    {
        var shadow = new FrameShadow();
        shadow.EnsureSize(W, H);
        var (rect, data, stride) = Region(RandomFrame(1), new DirtyRect(0, 0, 50, 30));
        Assert.Null(shadow.DetectScroll(rect, data, stride));
    }

    private static bool Same(FrameShadow a, FrameShadow b)
    {
        var full = new DirtyRect(0, 0, W, H);
        var fa = typeof(FrameShadow).GetField("_buf", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((byte[])fa.GetValue(a)!).AsSpan().SequenceEqual((byte[])fa.GetValue(b)!) && full.W == W;
    }
}
