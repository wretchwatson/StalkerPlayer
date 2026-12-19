using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace StalkerPlayer.Player;

/// <summary>
/// libmpv-2.dll için minimum P/Invoke bağlaması.
/// Wrapper kütüphanesi yerine sadece bu spike'ın ihtiyacı olan fonksiyonlar.
/// </summary>
internal static partial class MpvNative
{
    private const string Dll = "libmpv-2.dll";

    // mpv_format (client.h'dan doğrulandı: DOUBLE=5, FLAG=3)
    public const int FormatNone = 0;
    public const int FormatString = 1;
    public const int FormatInt64 = 4;
    public const int FormatDouble = 5;
    public const int FormatFlag = 3;

    // mpv_event_id (client.h)
    public const int EventNone = 0;
    public const int EventShutdown = 1;
    public const int EventLogMessage = 2;
    public const int EventStartFile = 6;
    public const int EventEndFile = 7;
    public const int EventFileLoaded = 8;
    public const int EventPropertyChange = 22;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserData;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty
    {
        public IntPtr Name; // UTF-8 char*
        public int Format;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventLogMessage
    {
        public IntPtr Prefix;
        public IntPtr Level;
        public IntPtr Text;
        public int LogLevel;
    }

    [LibraryImport(Dll, EntryPoint = "mpv_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr Create();

    [LibraryImport(Dll, EntryPoint = "mpv_initialize")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Initialize(IntPtr handle);

    [LibraryImport(Dll, EntryPoint = "mpv_terminate_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void TerminateDestroy(IntPtr handle);

    [LibraryImport(Dll, EntryPoint = "mpv_set_option_string", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetOptionString(IntPtr handle, string name, string value);

    [LibraryImport(Dll, EntryPoint = "mpv_set_property_string", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SetPropertyString(IntPtr handle, string name, string value);

    [LibraryImport(Dll, EntryPoint = "mpv_get_property_string", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr GetPropertyString(IntPtr handle, string name);

    [LibraryImport(Dll, EntryPoint = "mpv_observe_property", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int ObserveProperty(IntPtr handle, ulong replyUserData, string name, int format);

    [LibraryImport(Dll, EntryPoint = "mpv_wait_event")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial IntPtr WaitEvent(IntPtr handle, double timeoutSeconds);

    [LibraryImport(Dll, EntryPoint = "mpv_wakeup")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void WakeUp(IntPtr handle);

    [DllImport(Dll, EntryPoint = "mpv_command_async", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CommandAsyncRaw(IntPtr handle, ulong replyUserData, IntPtr[] args);

    [DllImport(Dll, EntryPoint = "mpv_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeRaw(IntPtr ptr);

    /// <summary>UTF-8 dizeyi kopyalayıp okur; boşlukta null döner. Bellek çağırana ait değildir.</summary>
    public static string? PtrToUtf8(IntPtr ptr) =>
        ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);

    public static void Free(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            FreeRaw(ptr);
    }

    /// <summary>mpv_command_async için null-sonlandırmalı UTF-8 argüman dizisi kurup komutu gönderir.</summary>
    public static int CommandAsync(IntPtr handle, params string[] args)
    {
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            pointers[^1] = IntPtr.Zero;
            return CommandAsyncRaw(handle, 0, pointers);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
                Marshal.FreeCoTaskMem(pointers[i]);
        }
    }

    public static string ErrorString(int error) => error == 0 ? "ok" : $"mpv error {error}";
}
