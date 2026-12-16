using System.Buffers.Binary;
using System.Text;

namespace Rsx.PrintAgent.SmartCard;

/// <summary>
/// Binárny protokol volaní WinSCard medzi rsxscard.dll (RDP jadro portálu) a agentom.
/// Little-endian. Požiadavka: u8 verzia, u8 op, u16 0, polia. Odpoveď: u32 návratový kód, pri úspechu polia.
/// Typy: u32, u64, bytes = u32 dĺžka + dáta, str = bytes v UTF-8, list = u32 počet + str…
/// Musí zodpovedať native/rsxrdp/rsxscard.c.
/// </summary>
public static class ScardProtocol
{
    public const byte Version = 1;
    /// <summary>Najväčšia odpoveď, ktorú rsxscard.dll prijme (RESP_CAP).</summary>
    public const int MaxResponse = 160 * 1024;
}

public enum ScardOp : byte
{
    EstablishContext = 1,
    ReleaseContext = 2,
    IsValidContext = 3,
    ListReaders = 4,
    ListReaderGroups = 5,
    GetStatusChange = 6,
    Cancel = 7,
    Connect = 8,
    Reconnect = 9,
    Disconnect = 10,
    BeginTransaction = 11,
    EndTransaction = 12,
    Status = 13,
    Transmit = 14,
    Control = 15,
    GetAttrib = 16,
    SetAttrib = 17,
    GetDeviceTypeId = 18,
}

/// <summary>Návratové kódy WinSCard, ktoré agent vracia sám.</summary>
public static class ScardError
{
    public const int Success = 0;
    public const int InternalError = unchecked((int)0x80100001);
    public const int Cancelled = unchecked((int)0x80100002);
    public const int InvalidHandle = unchecked((int)0x80100003);
    public const int InvalidParameter = unchecked((int)0x80100004);
    public const int InsufficientBuffer = unchecked((int)0x80100008);
    public const int Timeout = unchecked((int)0x8010000A);
    public const int NoService = unchecked((int)0x8010001D);
    public const int UnsupportedFeature = unchecked((int)0x80100022);
    public const int NoReadersAvailable = unchecked((int)0x8010002E);
}

public sealed class ScardWriter
{
    private readonly MemoryStream _ms = new();

    public ScardWriter U8(byte v) { _ms.WriteByte(v); return this; }
    public ScardWriter U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); _ms.Write(b); return this; }
    public ScardWriter I32(int v) => U32(unchecked((uint)v));
    public ScardWriter U64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); _ms.Write(b); return this; }
    public ScardWriter Bytes(ReadOnlySpan<byte> d) { U32((uint)d.Length); _ms.Write(d); return this; }
    public ScardWriter Str(string? s) => Bytes(Encoding.UTF8.GetBytes(s ?? ""));
    public ScardWriter List(IReadOnlyCollection<string> items)
    {
        U32((uint)items.Count);
        foreach (var s in items) Str(s);
        return this;
    }
    public ScardWriter Head(ScardOp op) => U8(ScardProtocol.Version).U8((byte)op).U8(0).U8(0);
    public byte[] ToArray() => _ms.ToArray();
}

public sealed class ScardReader(byte[] data)
{
    private int _pos;
    public bool Failed { get; private set; }
    public int Remaining => data.Length - _pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (Failed || n < 0 || data.Length - _pos < n) { Failed = true; return ReadOnlySpan<byte>.Empty; }
        var s = data.AsSpan(_pos, n);
        _pos += n;
        return s;
    }

    public byte U8() { var s = Take(1); return Failed ? (byte)0 : s[0]; }
    public uint U32() { var s = Take(4); return Failed ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(s); }
    public int I32() => unchecked((int)U32());
    public ulong U64() { var s = Take(8); return Failed ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(s); }
    public byte[] Bytes(int max = int.MaxValue)
    {
        var n = U32();
        if (n > (uint)max) { Failed = true; return Array.Empty<byte>(); }
        return Take((int)n).ToArray();
    }
    public string Str() => Encoding.UTF8.GetString(Bytes(4096));
    public string[] List(int maxCount = 256)
    {
        var n = U32();
        if (n > maxCount) { Failed = true; return Array.Empty<string>(); }
        var r = new string[n];
        for (int i = 0; i < n && !Failed; i++) r[i] = Str();
        return r;
    }
}
