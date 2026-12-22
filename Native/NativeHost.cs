using System;
using MediaPlayerRegie.Helpers;

namespace MediaPlayerRegie.Native;

/// <summary>
/// Natives Kindfenster im Hauptfenster. WinUI 3 hat kein HwndHost; deshalb wird das Fenster über einem
/// XAML-Platzhalter positioniert. mpv rendert per wid in dieses Fenster.
/// </summary>
internal sealed class NativeHost : IDisposable
{
    private IntPtr _handle;
    private int _x, _y, _w, _h;

    public IntPtr Handle => _handle;

    public NativeHost(IntPtr parent)
    {
        _handle = Win32.CreateWindowEx(0, "Static", "",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_CLIPCHILDREN | Win32.WS_CLIPSIBLINGS | Win32.SS_BLACKRECT,
            0, 0, 16, 16, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException(Loc.T("The native video window could not be created.", "Natives Videofenster konnte nicht erstellt werden."));

        // über dem XAML-Inhalt halten
        Win32.SetWindowPos(_handle, IntPtr.Zero, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    public void SetBounds(int x, int y, int w, int h)
    {
        if (_handle == IntPtr.Zero || w < 2 || h < 2) return;
        if (x == _x && y == _y && w == _w && h == _h) return;
        _x = x; _y = y; _w = w; _h = h;

        Win32.MoveWindow(_handle, x, y, w, h, true);

        // mpv-Fenster (Kind des Hosts) auf die neue Größe ziehen
        var host = _handle;
        Win32.EnumChildProc proc = (child, _) =>
        {
            if (Win32.GetParent(child) == host) Win32.MoveWindow(child, 0, 0, w, h, true);
            return true;
        };
        Win32.EnumChildWindows(host, proc, IntPtr.Zero);
        GC.KeepAlive(proc);
    }

    public void SetVisible(bool visible)
    {
        if (_handle != IntPtr.Zero) Win32.ShowWindow(_handle, visible ? Win32.SW_SHOWNOACTIVATE : Win32.SW_HIDE);
    }

    public void Dispose()
    {
        var h = _handle;
        _handle = IntPtr.Zero;
        if (h != IntPtr.Zero) Win32.DestroyWindow(h);
    }
}
