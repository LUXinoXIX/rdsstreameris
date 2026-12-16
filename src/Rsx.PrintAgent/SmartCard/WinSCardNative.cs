using System.Runtime.InteropServices;

namespace Rsx.PrintAgent.SmartCard;

/// <summary>Skutočné volania winscard.dll na klientskom PC (čítačka s kartou).</summary>
public sealed class WinSCardNative : IWinSCard
{
    private const string Lib = "winscard.dll";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReaderStateW
    {
        public IntPtr Reader;
        public IntPtr UserData;
        public uint CurrentState;
        public uint EventState;
        public uint AtrLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 36)] public byte[] Atr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoRequest
    {
        public uint Protocol;
        public uint PciLength;
    }

    [DllImport(Lib)] private static extern int SCardEstablishContext(uint scope, IntPtr r1, IntPtr r2, out IntPtr context);
    [DllImport(Lib)] private static extern int SCardReleaseContext(IntPtr context);
    [DllImport(Lib)] private static extern int SCardIsValidContext(IntPtr context);
    [DllImport(Lib, CharSet = CharSet.Unicode)] private static extern int SCardListReadersW(IntPtr context, string? groups, char[]? readers, ref uint length);
    [DllImport(Lib, CharSet = CharSet.Unicode)] private static extern int SCardListReaderGroupsW(IntPtr context, char[]? groups, ref uint length);
    [DllImport(Lib, CharSet = CharSet.Unicode)] private static extern int SCardGetStatusChangeW(IntPtr context, uint timeout, [In, Out] ReaderStateW[] states, uint count);
    [DllImport(Lib)] private static extern int SCardCancel(IntPtr context);
    [DllImport(Lib, CharSet = CharSet.Unicode)] private static extern int SCardConnectW(IntPtr context, string reader, uint share, uint preferred, out IntPtr card, out uint active);
    [DllImport(Lib)] private static extern int SCardReconnect(IntPtr card, uint share, uint preferred, uint init, out uint active);
    [DllImport(Lib)] private static extern int SCardDisconnect(IntPtr card, uint disposition);
    [DllImport(Lib)] private static extern int SCardBeginTransaction(IntPtr card);
    [DllImport(Lib)] private static extern int SCardEndTransaction(IntPtr card, uint disposition);
    [DllImport(Lib, CharSet = CharSet.Unicode)] private static extern int SCardStatusW(IntPtr card, char[]? names, ref uint namesLength, out uint state, out uint protocol, byte[]? atr, ref uint atrLength);
    [DllImport(Lib)] private static extern int SCardTransmit(IntPtr card, ref IoRequest sendPci, byte[] send, uint sendLength, IntPtr recvPci, byte[] recv, ref uint recvLength);
    [DllImport(Lib)] private static extern int SCardControl(IntPtr card, uint code, byte[] input, uint inputLength, byte[] output, uint outputLength, out uint returned);
    [DllImport(Lib)] private static extern int SCardGetAttrib(IntPtr card, uint attribute, byte[]? value, ref uint length);
    [DllImport(Lib)] private static extern int SCardSetAttrib(IntPtr card, uint attribute, byte[] value, uint length);
    [DllImport(Lib, CharSet = CharSet.Unicode)] private static extern int SCardGetDeviceTypeIdW(IntPtr context, string reader, out uint type);

    private static IntPtr H(ulong v) => unchecked((IntPtr)(long)v);
    private static ulong U(IntPtr p) => unchecked((ulong)(long)p);

    public static string[] SplitMulti(char[] buffer, uint length)
    {
        var n = (int)Math.Min(length, (uint)buffer.Length);
        return new string(buffer, 0, n).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public int EstablishContext(uint scope, out ulong context)
    {
        int rc = SCardEstablishContext(scope, IntPtr.Zero, IntPtr.Zero, out var c);
        context = U(c);
        return rc;
    }

    public int ReleaseContext(ulong context) => SCardReleaseContext(H(context));
    public int IsValidContext(ulong context) => SCardIsValidContext(H(context));

    public int ListReaders(ulong context, string[]? groups, out string[] readers)
    {
        readers = Array.Empty<string>();
        string? g = groups == null ? null : string.Join('\0', groups) + "\0\0";
        uint len = 0;
        int rc = SCardListReadersW(H(context), g, null, ref len);
        if (rc != 0) return rc;
        var buf = new char[len];
        rc = SCardListReadersW(H(context), g, buf, ref len);
        if (rc == 0) readers = SplitMulti(buf, len);
        return rc;
    }

    public int ListReaderGroups(ulong context, out string[] groups)
    {
        groups = Array.Empty<string>();
        uint len = 0;
        int rc = SCardListReaderGroupsW(H(context), null, ref len);
        if (rc != 0) return rc;
        var buf = new char[len];
        rc = SCardListReaderGroupsW(H(context), buf, ref len);
        if (rc == 0) groups = SplitMulti(buf, len);
        return rc;
    }

    public int GetStatusChange(ulong context, uint timeoutMs, ScardReaderState[] states)
    {
        var native = new ReaderStateW[states.Length];
        try
        {
            for (int i = 0; i < states.Length; i++)
            {
                var atr = new byte[36];
                states[i].Atr.AsSpan(0, Math.Min(36, states[i].Atr.Length)).CopyTo(atr);
                native[i] = new ReaderStateW
                {
                    Reader = Marshal.StringToHGlobalUni(states[i].Reader),
                    CurrentState = states[i].CurrentState,
                    AtrLength = (uint)Math.Min(36, states[i].Atr.Length),
                    Atr = atr,
                };
            }
            int rc = SCardGetStatusChangeW(H(context), timeoutMs, native, (uint)native.Length);
            if (rc == 0)
                for (int i = 0; i < states.Length; i++)
                {
                    states[i].EventState = native[i].EventState;
                    states[i].Atr = native[i].Atr.AsSpan(0, (int)Math.Min(36u, native[i].AtrLength)).ToArray();
                }
            return rc;
        }
        finally
        {
            foreach (var n in native)
                if (n.Reader != IntPtr.Zero) Marshal.FreeHGlobal(n.Reader);
        }
    }

    public int Cancel(ulong context) => SCardCancel(H(context));

    public int Connect(ulong context, string reader, uint shareMode, uint preferredProtocols, out ulong card, out uint activeProtocol)
    {
        int rc = SCardConnectW(H(context), reader, shareMode, preferredProtocols, out var h, out activeProtocol);
        card = U(h);
        return rc;
    }

    public int Reconnect(ulong card, uint shareMode, uint preferredProtocols, uint initialization, out uint activeProtocol)
        => SCardReconnect(H(card), shareMode, preferredProtocols, initialization, out activeProtocol);

    public int Disconnect(ulong card, uint disposition) => SCardDisconnect(H(card), disposition);
    public int BeginTransaction(ulong card) => SCardBeginTransaction(H(card));
    public int EndTransaction(ulong card, uint disposition) => SCardEndTransaction(H(card), disposition);

    public int Status(ulong card, out string[] readers, out uint state, out uint protocol, out byte[] atr)
    {
        readers = Array.Empty<string>();
        atr = Array.Empty<byte>();
        uint len = 0, atrLen = 36;
        var atrBuf = new byte[36];
        int rc = SCardStatusW(H(card), null, ref len, out state, out protocol, atrBuf, ref atrLen);
        if (rc != 0) return rc;
        var buf = new char[len];
        atrLen = 36;
        rc = SCardStatusW(H(card), buf, ref len, out state, out protocol, atrBuf, ref atrLen);
        if (rc == 0)
        {
            readers = SplitMulti(buf, len);
            atr = atrBuf.AsSpan(0, (int)Math.Min(36u, atrLen)).ToArray();
        }
        return rc;
    }

    public int Transmit(ulong card, uint protocol, byte[] send, int receiveMax, out uint receiveProtocol, out byte[] receive)
    {
        receive = Array.Empty<byte>();
        receiveProtocol = protocol;
        var pci = new IoRequest { Protocol = protocol, PciLength = 8 };
        var buf = new byte[Math.Max(receiveMax, 2)];
        uint len = (uint)buf.Length;
        int rc = SCardTransmit(H(card), ref pci, send, (uint)send.Length, IntPtr.Zero, buf, ref len);
        if (rc == 0) receive = buf.AsSpan(0, (int)Math.Min(len, (uint)buf.Length)).ToArray();
        Array.Clear(buf);
        return rc;
    }

    public int Control(ulong card, uint code, byte[] input, int outputMax, out byte[] output)
    {
        output = Array.Empty<byte>();
        var buf = new byte[Math.Max(outputMax, 1)];
        int rc = SCardControl(H(card), code, input, (uint)input.Length, buf, (uint)outputMax, out var returned);
        if (rc == 0) output = buf.AsSpan(0, (int)Math.Min(returned, (uint)buf.Length)).ToArray();
        return rc;
    }

    public int GetAttrib(ulong card, uint attribute, out byte[] value)
    {
        value = Array.Empty<byte>();
        uint len = 0;
        int rc = SCardGetAttrib(H(card), attribute, null, ref len);
        if (rc != 0) return rc;
        var buf = new byte[len];
        rc = SCardGetAttrib(H(card), attribute, buf, ref len);
        if (rc == 0) value = buf.AsSpan(0, (int)Math.Min(len, (uint)buf.Length)).ToArray();
        return rc;
    }

    public int SetAttrib(ulong card, uint attribute, byte[] value) => SCardSetAttrib(H(card), attribute, value, (uint)value.Length);

    public int GetDeviceTypeId(ulong context, string reader, out uint type) => SCardGetDeviceTypeIdW(H(context), reader, out type);
}
