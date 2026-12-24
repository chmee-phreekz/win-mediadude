using System;
using System.Collections.Generic;
using MediaPlayerRegie.Native;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MediaPlayerRegie.Helpers;

/// <summary>
/// Testbild zur Zuordnung: farbige Nummer des Outputs, weißer Rand sowie Rahmen in 4:3 und 1:2.35.
/// Liegt als eigenes Fenster über der Ausgabe, die Wiedergabe darunter läuft unverändert weiter.
/// </summary>
internal sealed class IdentifyWindow : Window
{
    private const double Line = 2;   // Linienstärke in physischen Pixeln

    public IdentifyWindow(IReadOnlyList<int> outputs)
    {
        Title = "Identify";
        Content = BuildImage(outputs);
    }

    public void ShowOn(ScreenInfo screen)
    {
        AppWindow.IsShownInSwitchers = false;
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32 { X = screen.X, Y = screen.Y, Width = screen.Width, Height = screen.Height });
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        AppWindow.Show(false);   // ohne Aktivierung: der Fokus bleibt in den Einstellungen

        // Das Ausgabefenster liegt immer im Vordergrund, das Testbild muss darüber
        Win32.SetWindowPos(WinRT.Interop.WindowNative.GetWindowHandle(this), Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>Mehrere Nummern erscheinen, wenn mehrere Outputs auf demselben Display liegen.</summary>
    private static FrameworkElement BuildImage(IReadOnlyList<int> outputs)
    {
        var white = new SolidColorBrush(Colors.White);
        Border Frame() => new() { BorderBrush = white, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Border edge = Frame(), academy = Frame(), scope = Frame();
        var badges = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

        var root = new Grid { Background = new SolidColorBrush(Colors.Black) };
        root.Children.Add(edge);
        root.Children.Add(academy);
        root.Children.Add(scope);
        root.Children.Add(badges);

        root.SizeChanged += (_, e) =>
        {
            double scale = root.XamlRoot?.RasterizationScale ?? 1;
            double w = e.NewSize.Width * scale, h = e.NewSize.Height * scale;

            // Größtes Rechteck des Seitenverhältnisses, das auf das Display passt, auf ganze Pixel gerundet
            void Fit(Border b, double ratio)
            {
                double fw = Math.Min(w, h * ratio);
                b.Width = Math.Round(fw) / scale;
                b.Height = Math.Round(fw / ratio) / scale;
                b.BorderThickness = new Thickness(Line / scale);
            }
            Fit(edge, w / h);
            Fit(academy, 4.0 / 3);
            Fit(scope, 2.35);

            double size = Math.Min(e.NewSize.Height * 0.36, e.NewSize.Width * 0.6 / outputs.Count);
            badges.Spacing = size * 0.15;
            badges.Children.Clear();
            foreach (int number in outputs) badges.Children.Add(OutputBadge.Create(number, size));
        };
        return root;
    }
}
