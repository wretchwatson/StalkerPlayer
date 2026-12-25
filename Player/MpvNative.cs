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

    // mpv_format (client.h'dan doğrulandı: STRING=1, FLAG=3, INT64=4, DOUBLE=5, NODE=6, NODE_ARRAY=7)
    public const int FormatNone = 0;
    public const int FormatString = 1;
    public const int FormatFlag = 3;
    public const int FormatInt64 = 4;
    public const int FormatDouble = 5;
    public const int FormatNode = 6;
    public const int FormatNodeArray = 7;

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

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvNode
    {
        public IntPtr Value; // union: char* / mpv_node_list*
        public int Format;
        private int _padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvNodeList
    {
        public int Num;
        private int _padding;
        public IntPtr Values; // mpv_node*
        public IntPtr Keys;   // char** (NODE_ARRAY için null)
    }

    [DllImport(Dll, EntryPoint = "mpv_command_async", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CommandAsyncRaw(IntPtr handle, ulong replyUserData, IntPtr[] args);

    [DllImport(Dll, EntryPoint = "mpv_command", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CommandRaw(IntPtr handle, IntPtr[] args);

    [LibraryImport(Dll, EntryPoint = "mpv_set_option", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetOptionRaw(IntPtr handle, string name, int format, ref MpvNode data);

    [LibraryImport(Dll, EntryPoint = "mpv_set_property", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetPropertyRaw(IntPtr handle, string name, int format, ref MpvNode data);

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

    private static IntPtr[] BuildArgv(string[] args)
    {
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            pointers[^1] = IntPtr.Zero;
            return pointers;
        }
        catch
        {
            FreeArgv(pointers, args.Length);
            throw;
        }
    }

    private static void FreeArgv(IntPtr[] pointers, int argCount)
    {
        for (var i = 0; i < argCount; i++)
        {
            if (pointers[i] != IntPtr.Zero)
                Marshal.FreeCoTaskMem(pointers[i]);
        }
    }

    /// <summary>mpv_command_async için null-sonlandırmalı UTF-8 argüman dizisi kurup komutu gönderir.</summary>
    public static int CommandAsync(IntPtr handle, params string[] args)
    {
        var pointers = BuildArgv(args);
        try
        {
            return CommandAsyncRaw(handle, 0, pointers);
        }
        finally
        {
            FreeArgv(pointers, args.Length);
        }
    }

    /// <summary>
    /// Senkron mpv_command. Argüman ayrıştırma hataları anında dönüş koduyla bildirilir;
    /// per-load seçenekli loadfile düzen denemesi (bkz. MpvController.Load) bunu kullanır.
    /// UI thread'inden yükleme başlatmak için güvenlidir (yüklemenin kendisi asenkron sürer).
    /// </summary>
    public static int Command(IntPtr handle, params string[] args)
    {
        var pointers = BuildArgv(args);
        try
        {
            return CommandRaw(handle, pointers);
        }
        finally
        {
            FreeArgv(pointers, args.Length);
        }
    }

    /// <summary>
    /// String list option/property'lerini (örn. http-header-fields) MPV_FORMAT_NODE_ARRAY ile
    /// gönderir; değer içindeki virgüller (örn. MAG250 User-Agent) bölünmeden korunur.
    /// </summary>
    public static int SetOptionStringList(IntPtr handle, string name, IReadOnlyList<string> items) =>
        SetStringList(handle, name, items, isProperty: false);

    public static int SetPropertyStringList(IntPtr handle, string name, IReadOnlyList<string> items) =>
        SetStringList(handle, name, items, isProperty: true);

    private static int SetStringList(IntPtr handle, string name, IReadOnlyList<string> items, bool isProperty)
    {
        var count = items.Count;
        var stringPtrs = new IntPtr[count];
        var nodeSize = Marshal.SizeOf<MpvNode>();
        var nodesPtr = count > 0 ? Marshal.AllocCoTaskMem(nodeSize * count) : IntPtr.Zero;
        var listPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<MpvNodeList>());
        try
        {
            for (var i = 0; i < count; i++)
            {
                stringPtrs[i] = Marshal.StringToCoTaskMemUTF8(items[i]);
                var itemNode = new MpvNode { Value = stringPtrs[i], Format = FormatString };
                Marshal.StructureToPtr(itemNode, IntPtr.Add(nodesPtr, i * nodeSize), false);
            }

            var nodeList = new MpvNodeList { Num = count, Values = nodesPtr, Keys = IntPtr.Zero };
            Marshal.StructureToPtr(nodeList, listPtr, false);

            var rootNode = new MpvNode { Value = listPtr, Format = FormatNodeArray };
            return isProperty
                ? SetPropertyRaw(handle, name, FormatNode, ref rootNode)
                : SetOptionRaw(handle, name, FormatNode, ref rootNode);
        }
        finally
        {
            for (var i = 0; i < count; i++)
            {
                if (stringPtrs[i] != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(stringPtrs[i]);
            }
            if (nodesPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(nodesPtr);
            Marshal.FreeCoTaskMem(listPtr);
        }
    }

    public static string ErrorString(int error) => error == 0 ? "ok" : $"mpv error {error}";
}
