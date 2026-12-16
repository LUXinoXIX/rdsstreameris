using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Rsx.PrintAgent.SmartCard;

namespace Rsx.Portal.Tests;

/// <summary>Náhradná čítačka s jednou kartou: APDU vráti obrátené a pridá 90 00.</summary>
internal sealed class FakeCard : IWinSCard
{
    public const string ReaderName = "Fiktívna čítačka 0";
    public static readonly byte[] CardAtr = { 0x3B, 0x7F, 0x96, 0x00, 0x00, 0x80, 0x31 };
    public const uint Present = 0x20; // SCARD_STATE_PRESENT
    public const uint Changed = 0x02; // SCARD_STATE_CHANGED
    private long _next = 0x1000;
    public readonly HashSet<ulong> Contexts = new();
    public readonly HashSet<ulong> Cards = new();
    public int Cancels;
    public int Transactions;
    public int StatusChangeCalls;

    public int EstablishContext(uint scope, out ulong context) { context = (ulong)Interlocked.Increment(ref _next); lock (Contexts) Contexts.Add(context); return 0; }
    public int ReleaseContext(ulong context) { lock (Contexts) return Contexts.Remove(context) ? 0 : ScardError.InvalidHandle; }
    public int IsValidContext(ulong context) { lock (Contexts) return Contexts.Contains(context) ? 0 : ScardError.InvalidHandle; }
    public int ListReaders(ulong context, string[]? groups, out string[] readers) { readers = new[] { ReaderName }; return 0; }
    public int ListReaderGroups(ulong context, out string[] groups) { groups = new[] { "SCard$DefaultReaders" }; return 0; }

    public int GetStatusChange(ulong context, uint timeoutMs, ScardReaderState[] states)
    {
        Interlocked.Increment(ref StatusChangeCalls);
        foreach (var s in states)
        {
            if (s.Reader == ReaderName && (s.CurrentState & Present) == 0)
            {
                s.EventState = Present | Changed;
                s.Atr = CardAtr;
                return 0;
            }
        }
        Thread.Sleep((int)Math.Min(timeoutMs, 50));
        return ScardError.Timeout;
    }

    public int Cancel(ulong context) { Interlocked.Increment(ref Cancels); return 0; }

    public int Connect(ulong context, string reader, uint shareMode, uint preferredProtocols, out ulong card, out uint activeProtocol)
    {
        card = 0; activeProtocol = 0;
        if (reader != ReaderName) return unchecked((int)0x80100009); // SCARD_E_UNKNOWN_READER
        card = (ulong)Interlocked.Increment(ref _next);
        lock (Cards) Cards.Add(card);
        activeProtocol = 2; // T=1
        return 0;
    }

    public int Reconnect(ulong card, uint shareMode, uint preferredProtocols, uint initialization, out uint activeProtocol) { activeProtocol = 2; return 0; }
    public int Disconnect(ulong card, uint disposition) { lock (Cards) return Cards.Remove(card) ? 0 : ScardError.InvalidHandle; }
    public int BeginTransaction(ulong card) { Interlocked.Increment(ref Transactions); return 0; }
    public int EndTransaction(ulong card, uint disposition) { Interlocked.Decrement(ref Transactions); return 0; }

    public int Status(ulong card, out string[] readers, out uint state, out uint protocol, out byte[] atr)
    {
        readers = new[] { ReaderName }; state = 6; protocol = 2; atr = CardAtr; return 0;
    }

    public int Transmit(ulong card, uint protocol, byte[] send, int receiveMax, out uint receiveProtocol, out byte[] receive)
    {
        receiveProtocol = protocol;
        receive = send.Reverse().Concat(new byte[] { 0x90, 0x00 }).ToArray();
        return 0;
    }

    public int Control(ulong card, uint code, byte[] input, int outputMax, out byte[] output) { output = BitConverter.GetBytes(code); return 0; }
    public int GetAttrib(ulong card, uint attribute, out byte[] value) { value = Encoding.ASCII.GetBytes("Fake"); return 0; }
    public int SetAttrib(ulong card, uint attribute, byte[] value) => 0;
    public int GetDeviceTypeId(ulong context, string reader, out uint type) { type = 0x20; return 0; }
}

public class SmartCardBridgeTests
{
    private static ScardReader Ok(byte[] resp)
    {
        var r = new ScardReader(resp);
        Assert.Equal(0, r.I32());
        return r;
    }

    [Fact]
    public void Full_session_from_context_to_apdu_and_back()
    {
        var card = new FakeCard();
        using var bridge = new ScardBridge(card);

        var ctx = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.EstablishContext).U32(2).ToArray())).U64();
        Assert.Contains(ctx, card.Contexts);

        var readers = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.ListReaders).U64(ctx).List(Array.Empty<string>()).ToArray())).List();
        Assert.Equal(new[] { FakeCard.ReaderName }, readers);

        var st = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.GetStatusChange).U64(ctx).U32(1000).U32(1)
            .Str(FakeCard.ReaderName).U32(0).Bytes(Array.Empty<byte>()).ToArray()));
        Assert.Equal(FakeCard.Present | FakeCard.Changed, st.U32());
        Assert.Equal(FakeCard.CardAtr, st.Bytes());

        var conn = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.Connect).U64(ctx).Str(FakeCard.ReaderName).U32(2).U32(3).ToArray()));
        var h = conn.U64();
        Assert.Equal(2u, conn.U32());

        Ok(bridge.Handle(new ScardWriter().Head(ScardOp.BeginTransaction).U64(h).ToArray()));
        var tx = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.Transmit).U64(h).U32(2).Bytes(new byte[] { 0x00, 0xA4, 0x04 }).U32(258).ToArray()));
        Assert.Equal(2u, tx.U32());
        Assert.Equal(new byte[] { 0x04, 0xA4, 0x00, 0x90, 0x00 }, tx.Bytes());
        Ok(bridge.Handle(new ScardWriter().Head(ScardOp.EndTransaction).U64(h).U32(0).ToArray()));
        Assert.Equal(0, card.Transactions);

        var status = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.Status).U64(h).ToArray()));
        Assert.Equal(new[] { FakeCard.ReaderName }, status.List());
        Assert.Equal(6u, status.U32());
        Assert.Equal(2u, status.U32());
        Assert.Equal(FakeCard.CardAtr, status.Bytes());

        Assert.Equal("Fake", Encoding.ASCII.GetString(Ok(bridge.Handle(new ScardWriter().Head(ScardOp.GetAttrib).U64(h).U32(0x10100).ToArray())).Bytes()));
        Ok(bridge.Handle(new ScardWriter().Head(ScardOp.Disconnect).U64(h).U32(0).ToArray()));
        Assert.Empty(card.Cards);
        Ok(bridge.Handle(new ScardWriter().Head(ScardOp.ReleaseContext).U64(ctx).ToArray()));
        Assert.Empty(card.Contexts);
    }

    [Fact]
    public void Handles_the_bridge_did_not_open_are_refused()
    {
        var card = new FakeCard();
        using var bridge = new ScardBridge(card);
        card.EstablishContext(2, out var foreign); // napr. kontext inej aplikácie na klientovi
        var r = new ScardReader(bridge.Handle(new ScardWriter().Head(ScardOp.ListReaders).U64(foreign).List(Array.Empty<string>()).ToArray()));
        Assert.Equal(ScardError.InvalidHandle, r.I32());
        r = new ScardReader(bridge.Handle(new ScardWriter().Head(ScardOp.Transmit).U64(12345).U32(2).Bytes(new byte[] { 1 }).U32(10).ToArray()));
        Assert.Equal(ScardError.InvalidHandle, r.I32());
    }

    [Fact]
    public void Closing_the_connection_cancels_disconnects_and_releases()
    {
        var card = new FakeCard();
        var bridge = new ScardBridge(card);
        var ctx = Ok(bridge.Handle(new ScardWriter().Head(ScardOp.EstablishContext).U32(2).ToArray())).U64();
        Ok(bridge.Handle(new ScardWriter().Head(ScardOp.Connect).U64(ctx).Str(FakeCard.ReaderName).U32(2).U32(3).ToArray()));
        bridge.Dispose();
        Assert.Empty(card.Contexts);
        Assert.Empty(card.Cards);
        Assert.Equal(1, card.Cancels);
        var r = new ScardReader(bridge.Handle(new ScardWriter().Head(ScardOp.EstablishContext).U32(2).ToArray()));
        Assert.Equal(ScardError.NoService, r.I32());
    }

    [Fact]
    public void Malformed_requests_are_rejected()
    {
        using var bridge = new ScardBridge(new FakeCard());
        Assert.Equal(ScardError.InvalidParameter, new ScardReader(bridge.Handle(new byte[] { 9, 1, 0, 0 })).I32());
        Assert.Equal(ScardError.InvalidParameter, new ScardReader(bridge.Handle(new byte[] { 1, 1, 0 })).I32());
        // dĺžka bajtov väčšia než zvyšok správy
        var bad = new ScardWriter().Head(ScardOp.Transmit).U64(1).U32(2).U32(1000).ToArray();
        Assert.Equal(ScardError.InvalidParameter, new ScardReader(bridge.Handle(bad)).I32());
    }
}

/// <summary>
/// Celá cesta cez skutočnú rsxscard.dll (len Windows; CI nastaví RSX_SCARD_DLL po zostavení natívnych knižníc):
/// volania WinSCard → protokol → ScardBridge s náhradnou čítačkou → späť do volajúceho.
/// </summary>
public unsafe class SmartCardShimTests
{
    private static ScardBridge? _bridge;
    private static int _transportCalls;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Transport(IntPtr user, byte* req, uint reqLen, byte* resp, uint cap, uint* respLen, uint timeoutMs)
    {
        Interlocked.Increment(ref _transportCalls);
        var bridge = _bridge;
        if (bridge == null) return -1;
        var answer = bridge.Handle(new ReadOnlySpan<byte>(req, (int)reqLen).ToArray());
        if (answer.Length > cap) return -2;
        answer.CopyTo(new Span<byte>(resp, (int)cap));
        *respLen = (uint)answer.Length;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReaderStateW
    {
        public IntPtr Reader;
        public IntPtr UserData;
        public uint CurrentState;
        public uint EventState;
        public uint AtrLength;
        public fixed byte Atr[36];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoRequest { public uint Protocol; public uint PciLength; }

    [Fact]
    public void Winscard_calls_through_the_native_shim_reach_the_agent_bridge()
    {
        var path = Environment.GetEnvironmentVariable("RSX_SCARD_DLL");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path)) return; // mimo Windows CI
        Assert.True(File.Exists(path), $"rsxscard.dll nenájdená: {path}");

        var lib = NativeLibrary.Load(Path.GetFullPath(path));
        var card = new FakeCard();
        _bridge = new ScardBridge(card);
        try
        {
            var bind = (delegate* unmanaged[Cdecl]<void*, IntPtr, void>)NativeLibrary.GetExport(lib, "rsxscard_bind");
            bind((delegate* unmanaged[Cdecl]<IntPtr, byte*, uint, byte*, uint, uint*, uint, int>)&Transport, IntPtr.Zero);

            var establish = (delegate* unmanaged[Stdcall]<uint, IntPtr, IntPtr, ulong*, int>)NativeLibrary.GetExport(lib, "SCardEstablishContext");
            var listReaders = (delegate* unmanaged[Stdcall]<ulong, char*, char**, uint*, int>)NativeLibrary.GetExport(lib, "SCardListReadersW");
            var freeMemory = (delegate* unmanaged[Stdcall]<ulong, void*, int>)NativeLibrary.GetExport(lib, "SCardFreeMemory");
            var statusChange = (delegate* unmanaged[Stdcall]<ulong, uint, ReaderStateW*, uint, int>)NativeLibrary.GetExport(lib, "SCardGetStatusChangeW");
            var connect = (delegate* unmanaged[Stdcall]<ulong, char*, uint, uint, ulong*, uint*, int>)NativeLibrary.GetExport(lib, "SCardConnectW");
            var transmit = (delegate* unmanaged[Stdcall]<ulong, IoRequest*, byte*, uint, IoRequest*, byte*, uint*, int>)NativeLibrary.GetExport(lib, "SCardTransmit");
            var status = (delegate* unmanaged[Stdcall]<ulong, char*, uint*, uint*, uint*, byte*, uint*, int>)NativeLibrary.GetExport(lib, "SCardStatusW");
            var disconnect = (delegate* unmanaged[Stdcall]<ulong, uint, int>)NativeLibrary.GetExport(lib, "SCardDisconnect");
            var release = (delegate* unmanaged[Stdcall]<ulong, int>)NativeLibrary.GetExport(lib, "SCardReleaseContext");

            ulong ctx;
            Assert.Equal(0, establish(2, IntPtr.Zero, IntPtr.Zero, &ctx));

            // SCARD_AUTOALLOCATE ako vo FreeRDP
            char* readers = null;
            uint cch = uint.MaxValue;
            Assert.Equal(0, listReaders(ctx, null, &readers, &cch));
            Assert.Equal(FakeCard.ReaderName + "\0\0", new string(readers, 0, (int)cch));
            Assert.Equal(0, freeMemory(ctx, readers));

            // čakanie na kartu
            var name = Marshal.StringToHGlobalUni(FakeCard.ReaderName);
            try
            {
                var rs = new ReaderStateW { Reader = name, CurrentState = 0 };
                Assert.Equal(0, statusChange(ctx, 1000, &rs, 1));
                Assert.Equal(FakeCard.Present | FakeCard.Changed, rs.EventState);
                Assert.Equal((uint)FakeCard.CardAtr.Length, rs.AtrLength);

                // bez zmeny: krátky časový limit vyprší (0x8010000A)
                rs.CurrentState = FakeCard.Present;
                Assert.Equal(ScardError.Timeout, statusChange(ctx, 120, &rs, 1));
            }
            finally { Marshal.FreeHGlobal(name); }

            ulong h;
            uint proto;
            fixed (char* r = FakeCard.ReaderName)
                Assert.Equal(0, connect(ctx, r, 2, 3, &h, &proto));
            Assert.Equal(2u, proto);

            var pci = new IoRequest { Protocol = 2, PciLength = 8 };
            var apdu = new byte[] { 0x00, 0xB0, 0x00, 0x00, 0x10 };
            var recv = new byte[258];
            uint recvLen = (uint)recv.Length;
            fixed (byte* s = apdu)
            fixed (byte* d = recv)
                Assert.Equal(0, transmit(h, &pci, s, (uint)apdu.Length, null, d, &recvLen));
            Assert.Equal(new byte[] { 0x10, 0x00, 0x00, 0xB0, 0x00, 0x90, 0x00 }, recv.AsSpan(0, (int)recvLen).ToArray());

            // malý buffer → SCARD_E_INSUFFICIENT_BUFFER a potrebná dĺžka
            var small = new byte[2];
            uint smallLen = 2;
            fixed (byte* s = apdu)
            fixed (byte* d = small)
                Assert.Equal(ScardError.InsufficientBuffer, transmit(h, &pci, s, (uint)apdu.Length, null, d, &smallLen));
            Assert.Equal(7u, smallLen);

            char* names = null;
            uint namesLen = uint.MaxValue, state, protocol, atrLen = 36;
            var atr = new byte[36];
            fixed (byte* a = atr)
                Assert.Equal(0, status(h, (char*)&names, &namesLen, &state, &protocol, a, &atrLen));
            Assert.Equal(FakeCard.ReaderName + "\0\0", new string(names, 0, (int)namesLen));
            Assert.Equal(FakeCard.CardAtr, atr.AsSpan(0, (int)atrLen).ToArray());
            freeMemory(ctx, names);

            Assert.Equal(0, disconnect(h, 0));
            Assert.Equal(0, release(ctx));
            Assert.Empty(card.Contexts);
            Assert.Empty(card.Cards);

            // bez naviazania (spojenie skončilo) → SCARD_E_NO_SERVICE, nič nespadne
            bind(null, IntPtr.Zero);
            Assert.Equal(ScardError.NoService, establish(2, IntPtr.Zero, IntPtr.Zero, &ctx));
        }
        finally
        {
            _bridge.Dispose();
            _bridge = null;
            NativeLibrary.Free(lib);
        }
    }
}

public class SmartCardRelayTests
{
    [Fact]
    public void Answer_from_the_browser_reaches_the_waiting_native_call()
    {
        var relay = new Rsx.Portal.Rdp.SmartCardRelay();
        var target = new object();
        var answer = relay.Call(new byte[] { 1, 2 }, TimeSpan.FromSeconds(5), r =>
        {
            Assert.Equal(new byte[] { 1, 2 }, r.Request);
            Task.Run(() => relay.Complete(r.Id, new byte[] { 0, 0, 0, 0, 7 }));
            return target;
        });
        Assert.Equal(new byte[] { 0, 0, 0, 0, 7 }, answer);
        Assert.Equal(1, relay.Calls);
        Assert.Equal(0, relay.Failures);
    }

    [Fact]
    public void No_browser_tab_or_closed_tab_fails_fast()
    {
        var relay = new Rsx.Portal.Rdp.SmartCardRelay();
        Assert.Null(relay.Call(new byte[] { 1 }, TimeSpan.FromSeconds(30), _ => null));

        var tab = new object();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var answer = relay.Call(new byte[] { 1 }, TimeSpan.FromSeconds(30), r =>
        {
            Task.Run(async () => { await Task.Delay(50); relay.FailFor(tab); });
            return tab;
        });
        Assert.Null(answer);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(2, relay.Failures);
    }

    [Fact]
    public void Missing_answer_times_out()
    {
        var relay = new Rsx.Portal.Rdp.SmartCardRelay();
        Assert.Null(relay.Call(new byte[] { 1 }, TimeSpan.FromMilliseconds(100), _ => new object()));
    }
}
