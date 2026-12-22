using System;

namespace MediaPlayerRegie.Models;

/// <summary>Timecode hh:mm:ss:ff (Non-Drop, Basis = gerundete Framerate).</summary>
internal static class Timecode
{
    public static int Nominal(double fps) => fps <= 0 ? 25 : Math.Max(1, (int)Math.Round(fps));

    public static string Format(double seconds, double fps)
    {
        if (fps <= 0) fps = 25;
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        long frames = (long)Math.Round(seconds * fps);
        int nom = Nominal(fps);
        long totalSec = frames / nom;
        int ff = (int)(frames % nom);
        long h = totalSec / 3600;
        long m = (totalSec / 60) % 60;
        long s = totalSec % 60;
        return $"{h:00}:{m:00}:{s:00}:{ff:00}";
    }

    /// <summary>
    /// Akzeptiert "hh:mm:ss:ff", rechtsbündig ergänzt ("12:05" = 12 s 5 Frames).
    /// Trenner: ':' ';' '.' ','.
    /// </summary>
    public static bool TryParse(string? text, double fps, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (fps <= 0) fps = 25;
        var parts = text.Trim().Split(new[] { ':', ';', '.', ',' }, StringSplitOptions.None);
        if (parts.Length == 0 || parts.Length > 4) return false;

        var v = new long[4]; // h m s f, rechtsbündig gefüllt
        for (int i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], out var n) || n < 0) return false;
            v[4 - parts.Length + i] = n;
        }

        int nom = Nominal(fps);
        if (v[3] >= nom) return false;
        long frames = ((v[0] * 60 + v[1]) * 60 + v[2]) * nom + v[3];
        seconds = frames / fps;
        return true;
    }

    public static double SnapToFrame(double seconds, double fps)
    {
        if (fps <= 0) fps = 25;
        return Math.Round(seconds * fps) / fps;
    }
}
