using System;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MediaPlayerRegie.Helpers;

/// <summary>Funktionen für x:Bind (Farben/Werte abhängig vom Medium).</summary>
public static class UiConv
{
    private static readonly SolidColorBrush Transparent = new(Colors.Transparent);
    private static readonly SolidColorBrush ActiveRow = new(Color.FromArgb(0x55, 0x2E, 0xA0, 0x5C));
    private static readonly SolidColorBrush MissingText = new(Color.FromArgb(0xFF, 0xF0, 0x61, 0x5C));
    private static readonly SolidColorBrush NormalText = new(Color.FromArgb(0xFF, 0xF2, 0xF3, 0xF5));
    private static readonly SolidColorBrush MuteOn = new(Color.FromArgb(0xFF, 0xB0, 0x40, 0x40));
    private static readonly SolidColorBrush MuteOff = new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));

    // Meter: neutral grau-blau bei 0 dB -> kräftig blau (-12 dB) bzw. kräftig rot (+12 dB)
    private static readonly (byte r, byte g, byte b) Neutral = (0x8A, 0x93, 0xA3);
    private static readonly (byte r, byte g, byte b) Blue = (0x2F, 0x7B, 0xFF);
    private static readonly (byte r, byte g, byte b) Red = (0xFF, 0x3B, 0x3B);

    public static Brush RowBackground(bool active) => active ? ActiveRow : Transparent;
    public static Brush NameBrush(bool missing) => missing ? MissingText : NormalText;
    public static Brush MuteBackground(bool muted) => muted ? MuteOn : MuteOff;

    private static double Fraction(double db) => Math.Clamp(Math.Abs(db) / 12.0, 0, 1);

    private static Brush Lerp((byte r, byte g, byte b) to, double t)
    {
        byte L(byte a, byte b) => (byte)Math.Round(a + (b - a) * t);
        return new SolidColorBrush(Color.FromArgb(0xFF, L(Neutral.r, to.r), L(Neutral.g, to.g), L(Neutral.b, to.b)));
    }

    /// <summary>Linke Meterhälfte (Pegel unter 0 dB): wächst und wird mit sinkendem Pegel blauer.</summary>
    public static double NegValue(double db) => db < 0 ? Fraction(db) * 100 : 0;
    public static Brush NegBrush(double db) => Lerp(Blue, db < 0 ? Fraction(db) : 0);

    /// <summary>Rechte Meterhälfte (Pegel über 0 dB): wächst und wird mit steigendem Pegel roter.</summary>
    public static double PosValue(double db) => db > 0 ? Fraction(db) * 100 : 0;
    public static Brush PosBrush(double db) => Lerp(Red, db > 0 ? Fraction(db) : 0);
}
