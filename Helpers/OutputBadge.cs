using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AvMultiCue.Helpers;

/// <summary>Farbige Nummer eines Outputs. Oberfläche und Einstellungen zeigen dieselbe Farbe, damit die Zuordnung sofort klar ist.</summary>
internal static class OutputBadge
{
    // Output 1 = Rot, 2 = Grün, 3 = Blau, 4 = Gelb
    private static readonly Color[] Colors =
    {
        Color.FromArgb(0xFF, 0xE0, 0x3E, 0x3E),
        Color.FromArgb(0xFF, 0x2B, 0x9A, 0x48),
        Color.FromArgb(0xFF, 0x2F, 0x7B, 0xFF),
        Color.FromArgb(0xFF, 0xF5, 0xC5, 0x18)
    };

    private static readonly Color DarkText = Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B);
    private static readonly Color LightText = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

    /// <summary>Farbe des Outputs, mit <paramref name="alpha"/> unter 255 als Tönung für Flächen.</summary>
    public static SolidColorBrush Brush(int number, byte alpha = 0xFF)
    {
        var c = Colors[(number - 1) % Colors.Length];
        return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
    }

    /// <summary>Abgerundetes Quadrat mit fetter Zahl.</summary>
    public static Border Create(int number, double size) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 4),
        Background = Brush(number),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = number.ToString(),
            FontSize = size * 0.58,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((number - 1) % Colors.Length == 3 ? DarkText : LightText),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextLineBounds = TextLineBounds.Tight
        }
    };

    /// <summary>Logo der App: die vier Output-Quadrate im 2x2-Raster, wie in Assets/av-multi-cue.ico.</summary>
    public static Grid CreateLogo(double size)
    {
        double square = size * 7 / 16, gap = size - 2 * square;
        var logo = new Grid { Width = size, Height = size, RowSpacing = gap, ColumnSpacing = gap };
        for (int i = 0; i < 2; i++)
        {
            logo.RowDefinitions.Add(new RowDefinition { Height = new GridLength(square) });
            logo.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(square) });
        }
        for (int i = 0; i < 4; i++)
        {
            var tile = new Border { CornerRadius = new CornerRadius(square / 4), Background = Brush(i + 1) };
            Grid.SetRow(tile, i / 2);
            Grid.SetColumn(tile, i % 2);
            logo.Children.Add(tile);
        }
        return logo;
    }
}
