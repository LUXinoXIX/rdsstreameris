using Rsx.Portal.Rdp;

namespace Rsx.Portal.Tests;

public class RemoteAppWindowTests
{
    [Fact]
    public void Parses_z_order_and_active_window()
    {
        var z = RdpSession.ParseZOrder("65944;65944,393402,131404");
        Assert.Equal(65944u, z.Active);
        Assert.Equal(new uint[] { 65944, 393402, 131404 }, z.Order);

        var noActive = RdpSession.ParseZOrder("-0;10,20");
        Assert.Null(noActive.Active);
        Assert.Equal(new uint[] { 10, 20 }, noActive.Order);

        var noOrder = RdpSession.ParseZOrder("7;-");
        Assert.Equal(7u, noOrder.Active);
        Assert.Null(noOrder.Order);
    }

    [Fact]
    public void Parses_app_id_with_process_image()
    {
        var a = RdpSession.ParseAppId(5, @"Microsoft.Windows.Notepad|C:\Windows\System32\notepad.exe");
        Assert.Equal("Microsoft.Windows.Notepad", a.AppId);
        Assert.Equal(@"C:\Windows\System32\notepad.exe", a.ProcessImage);
        Assert.Equal("", RdpSession.ParseAppId(5, "only-id").ProcessImage);
    }

    [Fact]
    public void Classifies_session_end_reasons()
    {
        Assert.Equal(NativeTunnelHandler.StatusSessionClosed, NativeTunnelHandler.ClassifyEnd(0x0C).Code);
        Assert.Equal(NativeTunnelHandler.StatusSessionConflict, NativeTunnelHandler.ClassifyEnd(0x05).Code);
        Assert.Equal(0, NativeTunnelHandler.ClassifyEnd(0x1234).Code);
    }

    [Fact]
    public void Early_unknown_end_is_a_retryable_error()
    {
        // server ukončí spojenie hneď po pripojení (relácia sa ešte odhlasovala) → chyba, prehliadač skúsi znova
        var early = NativeTunnelHandler.ClassifyEnd(0x01, 2_000, "disconnected by server");
        Assert.Equal(NativeTunnelHandler.StatusUpstreamUnavailable, early.Code);
        Assert.Contains("0x00000001", early.Message);
        Assert.Contains("disconnected by server", early.Message);
        // neskôr je to bežné odpojenie, len s dôvodom pre kartu
        var late = NativeTunnelHandler.ClassifyEnd(0x01, NativeTunnelHandler.EarlyEndMs + 1, null);
        Assert.Equal(0, late.Code);
        Assert.Equal("kód 0x00000001", late.Message);
        // známe dôvody sa nemenia ani hneď po pripojení
        Assert.Equal(NativeTunnelHandler.StatusSessionClosed, NativeTunnelHandler.ClassifyEnd(0x0C, 100, null).Code);
    }

    [Fact]
    public void New_tab_does_not_join_a_dead_connection()
    {
        Assert.Null(SharedRdp.JoinBlocker(finished: false, ended: false, running: true, connected: true, ageMs: 600_000));
        Assert.Null(SharedRdp.JoinBlocker(false, false, true, connected: false, ageMs: 5_000)); // ešte sa pripája
        Assert.NotNull(SharedRdp.JoinBlocker(finished: true, false, true, true, 1_000));
        Assert.NotNull(SharedRdp.JoinBlocker(false, ended: true, true, true, 1_000));
        Assert.NotNull(SharedRdp.JoinBlocker(false, false, running: false, true, 1_000));
        Assert.NotNull(SharedRdp.JoinBlocker(false, false, true, connected: false, ageMs: SharedRdp.ConnectGraceMs + 1));
    }

    [Fact]
    public void Small_or_one_off_updates_stay_lossless()
    {
        var enc = new UpdateEncoder(jpegAllowed: true);
        var small = new DirtyRect(0, 0, 64, 64);
        var data = new byte[64 * 64 * 4];
        Assert.Equal("image/png", enc.Encode(small, data, 64 * 4).Mime);
        Assert.Equal("image/png", enc.Encode(small, data, 64 * 4).Mime);

        // veľká oblasť zmenená len raz: PNG
        var big = new DirtyRect(0, 0, 300, 300);
        var bigData = new byte[300 * 300 * 4];
        Assert.Equal("image/png", enc.Encode(big, bigData, 300 * 4).Mime);
        Assert.Empty(enc.TakeRefinements());
    }
}
