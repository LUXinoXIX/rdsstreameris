using System.Runtime.InteropServices;

namespace Rsx.Portal.Rdp;

/// <summary>P/Invoke do natívnej knižnice rsxrdp (C vrstva nad FreeRDP 3).</summary>
internal static unsafe partial class RsxRdpNative
{
    private const string Lib = "rsxrdp";

    [StructLayout(LayoutKind.Sequential)]
    public struct Callbacks
    {
        public delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, void> OnPaint;
        public delegate* unmanaged[Cdecl]<IntPtr, int, int, void> OnResize;
        public delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> OnClipboard;
        public delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, IntPtr, void> OnPointer;
        public delegate* unmanaged[Cdecl]<IntPtr, int, uint, IntPtr, void> OnState;
        public delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint, uint, uint, int, int, int, int, int, IntPtr, void> OnWindow;
        public delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, int, int, void> OnCopy;
        /// <summary>Volanie čipovej karty: (user, req, reqLen, resp, respCap, respLen*, timeoutMs) → 0 = odpoveď v resp.</summary>
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, uint, byte*, uint, uint*, uint, int> OnScard;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Params
    {
        public IntPtr Host;
        public int Port;
        public IntPtr Username;
        public IntPtr Domain;
        public IntPtr Password;
        public int Width;
        public int Height;
        public IntPtr RemoteApp;
        public IntPtr RemoteAppArgs;
        public IntPtr RemoteAppDir;
        public IntPtr Security;
        public int IgnoreCert;
        public IntPtr ClientName;
        public IntPtr DriveName;
        public IntPtr DrivePath;
        public int Audio;
        /// <summary>1 = presmerovať čítačku kariet cez OnScard (rsxscard.dll).</summary>
        public int SmartCard;
    }

    [LibraryImport(Lib, EntryPoint = "rsx_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial IntPtr Create(Callbacks* cb, IntPtr user);

    [LibraryImport(Lib, EntryPoint = "rsx_run")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial int Run(IntPtr h, Params* p);

    [LibraryImport(Lib, EntryPoint = "rsx_stop")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void Stop(IntPtr h);

    [LibraryImport(Lib, EntryPoint = "rsx_free")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void Free(IntPtr h);

    [LibraryImport(Lib, EntryPoint = "rsx_fb_lock")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial byte* FbLock(IntPtr h, out int width, out int height, out int stride);

    [LibraryImport(Lib, EntryPoint = "rsx_fb_unlock")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void FbUnlock(IntPtr h);

    [LibraryImport(Lib, EntryPoint = "rsx_mouse")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void Mouse(IntPtr h, int x, int y, int buttons);

    [LibraryImport(Lib, EntryPoint = "rsx_key_scancode")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void KeyScancode(IntPtr h, uint scancode, int extended, int down);

    [LibraryImport(Lib, EntryPoint = "rsx_key_unicode")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void KeyUnicode(IntPtr h, uint codepoint, int down);

    [LibraryImport(Lib, EntryPoint = "rsx_key_sync")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void KeySync(IntPtr h, uint flags);

    [LibraryImport(Lib, EntryPoint = "rsx_resize")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void Resize(IntPtr h, int width, int height);

    [LibraryImport(Lib, EntryPoint = "rsx_set_clipboard", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void SetClipboard(IntPtr h, string? utf8);

    [LibraryImport(Lib, EntryPoint = "rsx_exec", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial int Exec(IntPtr h, string program, string? args, string? dir);

    [LibraryImport(Lib, EntryPoint = "rsx_window_command")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial void WindowCommand(IntPtr h, uint id, int cmd);

    [LibraryImport(Lib, EntryPoint = "rsx_version")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    public static partial IntPtr Version();

    public static string? TryVersion()
    {
        try { return Marshal.PtrToStringUTF8(Version()); }
        catch (Exception) { return null; }
    }
}
