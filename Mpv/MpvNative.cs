using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using MediaPlayerRegie.Helpers;

namespace MediaPlayerRegie.Mpv;

/// <summary>Rohe P/Invoke-Schicht auf libmpv (client.h). Nur x64.</summary>
internal static class MpvNative
{
    private const string Lib = "libmpv";

    private static readonly string[] Candidates =
    {
        "libmpv-2.dll", "mpv-2.dll", "libmpv.dll", "mpv-1.dll", "mpv.dll"
    };

    static MpvNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;

        foreach (var c in Candidates)
        {
            var full = Path.Combine(AppContext.BaseDirectory, c);
            if (File.Exists(full) && NativeLibrary.TryLoad(full, out var h)) return h;
        }
        foreach (var c in Candidates)
        {
            if (NativeLibrary.TryLoad(c, asm, path, out var h)) return h;
        }
        return IntPtr.Zero;
    }

    /// <summary>Prüft, ob libmpv geladen werden kann.</summary>
    public static bool IsAvailable(out string message)
    {
        try
        {
            uint v = mpv_client_api_version();
            message = Loc.T($"libmpv loaded (client API {(v >> 16)}.{(v & 0xFFFF)})", $"libmpv geladen (Client-API {(v >> 16)}.{(v & 0xFFFF)})");
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            message = Loc.T("libmpv was not found.\n\nPlace 'libmpv-2.dll' (64-bit) next to MediaPlayerRegie.exe " +
                            "(or in the project folder 'libmpv' before building).\n\n",
                            "libmpv wurde nicht gefunden.\n\nBitte 'libmpv-2.dll' (64 Bit) in den Programmordner neben MediaPlayerRegie.exe legen " +
                            "(oder vor dem Build in den Projektordner 'libmpv').\n\n") + ex.Message;
            return false;
        }
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint mpv_client_api_version();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_create();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_option_string(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_string(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_get_property_string(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free(IntPtr data);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_async(IntPtr ctx, ulong replyUserData, IntPtr[] args);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_error_string(int error);
}
