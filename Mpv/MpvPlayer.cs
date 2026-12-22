using System;
using System.Globalization;
using System.Runtime.InteropServices;
using MediaPlayerRegie.Helpers;

namespace MediaPlayerRegie.Mpv;

/// <summary>Dünner, typisierter Wrapper um ein mpv-Handle.</summary>
internal sealed class MpvPlayer : IDisposable
{
    public const int EvShutdown = 1;
    public const int EvEndFile = 7;
    public const int EvFileLoaded = 8;
    public const int EvPlaybackRestart = 21;

    private IntPtr _h;

    /// <summary>END_FILE: (reason, error). reason 4 = Fehler, 2 = Stop, 0 = EOF.</summary>
    public event Action<int, int>? FileEnded;
    public event Action? FileLoaded;
    /// <summary>Nach dem Laden oder einem Seek steht das erste Bild bereit.</summary>
    public event Action? PlaybackRestarted;

    public MpvPlayer()
    {
        _h = MpvNative.mpv_create();
        if (_h == IntPtr.Zero)
            throw new InvalidOperationException(Loc.T("mpv_create() failed.", "mpv_create() ist fehlgeschlagen."));
    }

    public static string Num(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);

    public static string ErrorString(int code)
    {
        var p = MpvNative.mpv_error_string(code);
        return p == IntPtr.Zero ? Loc.T($"Error {code}", $"Fehler {code}") : (Marshal.PtrToStringUTF8(p) ?? Loc.T($"Error {code}", $"Fehler {code}"));
    }

    public bool SetOption(string name, string value) =>
        _h != IntPtr.Zero && MpvNative.mpv_set_option_string(_h, name, value) >= 0;

    public void Initialize()
    {
        int r = MpvNative.mpv_initialize(_h);
        if (r < 0) throw new InvalidOperationException("mpv_initialize: " + ErrorString(r));
    }

    public bool SetProperty(string name, string value) =>
        _h != IntPtr.Zero && MpvNative.mpv_set_property_string(_h, name, value) >= 0;

    public string? GetString(string name)
    {
        if (_h == IntPtr.Zero) return null;
        var ptr = MpvNative.mpv_get_property_string(_h, name);
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(ptr); }
        finally { MpvNative.mpv_free(ptr); }
    }

    public double? GetDouble(string name)
    {
        var s = GetString(name);
        if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;
        return null;
    }

    public bool? GetBool(string name)
    {
        var s = GetString(name);
        return s switch { "yes" => true, "no" => false, _ => null };
    }

    public int Command(params string[] args) => Send(args, MpvNative.mpv_command);

    /// <summary>Kehrt sofort zurück; mpv führt den Befehl in seinem eigenen Thread aus.</summary>
    public int CommandAsync(params string[] args) => Send(args, (h, ptrs) => MpvNative.mpv_command_async(h, 0, ptrs));

    private int Send(string[] args, Func<IntPtr, IntPtr[], int> send)
    {
        if (_h == IntPtr.Zero) return -1;
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++) ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            ptrs[args.Length] = IntPtr.Zero;
            return send(_h, ptrs);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
                if (ptrs[i] != IntPtr.Zero) Marshal.FreeCoTaskMem(ptrs[i]);
        }
    }

    /// <summary>Wartet auf ein Event. Liefert (eventId, error). id 0 = Timeout.</summary>
    public (int id, int error) WaitEvent(double timeoutSeconds)
    {
        if (_h == IntPtr.Zero) return (EvShutdown, 0);
        var ev = MpvNative.mpv_wait_event(_h, timeoutSeconds);
        if (ev == IntPtr.Zero) return (0, 0);
        int id = Marshal.ReadInt32(ev, 0);
        int err = Marshal.ReadInt32(ev, 4);
        if (id == EvEndFile)
        {
            var data = Marshal.ReadIntPtr(ev, 16);
            if (data != IntPtr.Zero)
            {
                int reason = Marshal.ReadInt32(data, 0);
                int ferr = Marshal.ReadInt32(data, 4);
                FileEnded?.Invoke(reason, ferr);
                err = ferr;
            }
        }
        else if (id == EvFileLoaded)
        {
            FileLoaded?.Invoke();
        }
        else if (id == EvPlaybackRestart)
        {
            PlaybackRestarted?.Invoke();
        }
        return (id, err);
    }

    /// <summary>Leert die Event-Queue ohne zu blockieren.</summary>
    public void DrainEvents()
    {
        for (int i = 0; i < 64; i++)
        {
            var (id, _) = WaitEvent(0);
            if (id == 0 || id == EvShutdown) break;
        }
    }

    public void Dispose()
    {
        var h = _h;
        _h = IntPtr.Zero;
        if (h != IntPtr.Zero) MpvNative.mpv_terminate_destroy(h);
    }
}
