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
