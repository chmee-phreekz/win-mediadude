using System;
using MediaPlayerRegie.Helpers;
using MediaPlayerRegie.Native;

namespace MediaPlayerRegie.Engine;

/// <summary>
/// Reines Ausgabefenster: schwarz, rahmenlos, ohne Fokus, ohne jede Einblendung. Enthält zwei übereinanderliegende
/// Decks (A/B); das vordere sendet, das hintere hält das nächste Medium startbereit.
/// </summary>
internal sealed class OutputWindow : IDisposable
{
    private IntPtr _handle;
    public IntPtr DeckA { get; }
    public IntPtr DeckB { get; }
    public bool Visible { get; private set; }

    /// <param name="screen">null = Testfenster (kein Vollbild).</param>
    public OutputWindow(ScreenInfo? screen, int number = 1)
    {
        int w, h;
        if (screen != null)
        {
            w = screen.Width; h = screen.Height;
            _handle = Win32.CreateWindowEx(
                Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                "Static", "",
                Win32.WS_POPUP | Win32.WS_CLIPCHILDREN | Win32.SS_BLACKRECT,
                screen.X, screen.Y, w, h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }
        else
        {
            w = 960; h = 540;
            uint style = Win32.WS_CAPTION | Win32.WS_CLIPCHILDREN | Win32.SS_BLACKRECT; // Titelleiste ohne Schließen-Knopf
            var r = new Win32.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            Win32.AdjustWindowRectEx(ref r, style, false, Win32.WS_EX_TOOLWINDOW);

            int x = 100, y = 100;
            var primary = Win32.GetScreens().Find(s => s.IsPrimary);
            int off = (Math.Max(1, number) - 1) * 40; // mehrere Testfenster versetzt
            if (primary != null) { x = primary.X + primary.Width - (r.Right - r.Left) - 24 - off; y = primary.Y + 24 + off; }

            _handle = Win32.CreateWindowEx(Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                "Static", Loc.T($"Output {number} (test window)", $"Output {number} (Testfenster)"), style,
                x, y, r.Right - r.Left, r.Bottom - r.Top, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }

        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException(Loc.T("The output window could not be created.", "Ausgabefenster konnte nicht erstellt werden."));

        uint childStyle = Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_CLIPCHILDREN | Win32.WS_CLIPSIBLINGS | Win32.SS_BLACKRECT;
        DeckA = Win32.CreateWindowEx(0, "Static", "", childStyle, 0, 0, w, h, _handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        DeckB = Win32.CreateWindowEx(0, "Static", "", childStyle, 0, 0, w, h, _handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        Show();
        ShowDeck(0);
    }

    public void Show()
    {
        Win32.ShowWindow(_handle, Win32.SW_SHOWNOACTIVATE);
        Visible = true;
    }

    public void Hide()
    {
        Win32.ShowWindow(_handle, Win32.SW_HIDE);
        Visible = false;
    }

    /// <summary>Bringt das Deck (0 = A, 1 = B) nach vorn.</summary>
    public void ShowDeck(int index) =>
        Win32.SetWindowPos(index == 0 ? DeckA : DeckB, IntPtr.Zero, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);

    public void Dispose()
    {
        var h = _handle;
        _handle = IntPtr.Zero;
        if (h != IntPtr.Zero) Win32.DestroyWindow(h);
    }
}
