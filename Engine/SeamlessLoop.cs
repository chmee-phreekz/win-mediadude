using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie.Engine;

/// <summary>
/// Nahtloser Loop: Der Abschnitt Start..Ende wird als mpv-EDL viele Male aneinandergehängt. mpv spielt dann eine
/// lange Zeitleiste ab, statt am Ende zurückzuspringen (loop-file und A-B-Loop verursachen dort Standbild und Tonlücke).
/// </summary>
internal sealed class SeamlessLoop
{
    /// <summary>So lange soll ein Loop laufen, bevor mpv einmal zurückspringt.</summary>
    private const double TargetSeconds = 7 * 24 * 3600;
    private const int MinPasses = 2;
    private const int MaxPasses = 20000;

    // Zeitstempel an der Loop-Stelle liegen durch Rundung minimal neben der Grenze
    private const double Epsilon = 0.0005;

    // MPEG-Streams ohne Index: Der Sprung zum Abschnittsanfang trifft dort nicht zuverlässig, der A-B-Loop ist besser.
    private static readonly HashSet<string> Unsupported = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".m2ts", ".mts", ".m2t", ".mpg", ".mpeg", ".mpe", ".vob", ".m2v", ".m1v", ".h264", ".264", ".hevc", ".h265", ".265"
    };

    public string Url { get; }
    public double Start { get; }
    public double Length { get; }
    public int Passes { get; }

    private SeamlessLoop(string url, double start, double length, int passes)
    {
        Url = url;
        Start = start;
        Length = length;
        Passes = passes;
    }

    public static bool Supports(MediaItem it) =>
        !it.IsImage && it.Mode == LoopMode.Loop && LengthOf(it) >= 0.04 &&
        !Unsupported.Contains(System.IO.Path.GetExtension(it.Path));

    public static SeamlessLoop Create(MediaItem it)
    {
        double len = LengthOf(it);
        int passes = (int)Math.Clamp(Math.Ceiling(TargetSeconds / len), MinPasses, MaxPasses);

        // %n% = Länge des Pfads in Bytes; damit sind Kommas und Semikolons im Dateinamen erlaubt
        string segment = $"%{Encoding.UTF8.GetByteCount(it.Path)}%{it.Path}";
        if (it.StartSec > Epsilon) segment += ",start=" + Num(it.StartSec + (it.FileStart ?? 0));   // EDL-Zeiten zählen ab dem ersten Zeitstempel der Datei
        segment += ",length=" + Num(len);

        var sb = new StringBuilder("edl://!no_chapters", 32 + passes * (segment.Length + 1));
        for (int i = 0; i < passes; i++) sb.Append(';').Append(segment);
        return new SeamlessLoop(sb.ToString(), it.StartSec > Epsilon ? it.StartSec : 0, len, passes);
    }

    /// <summary>Bei Video auf ganze Frames gerundet, sonst stünde an der Loop-Stelle ein Frame zu kurz oder zu lang.</summary>
    private static double LengthOf(MediaItem it)
    {
        // Bis zum letzten Bild loopen: Der überstehende Rest der Tonspur wäre sonst Standbild mit Tonlücke.
        // Manche Container zählen auch die Zeit vor dem ersten Bild zur Dauer.
        double end = it.EndEff;
        if (it.HasVideo && it.VideoEnd is { } v && v < it.Duration && it.Duration - v < 0.1 + (it.FileStart ?? 0)) end = Math.Min(end, v);

        double len = end - (it.StartSec > Epsilon ? it.StartSec : 0);
        if (it.HasVideo) len = Math.Round(len * it.FpsSafe) / it.FpsSafe;
        return Math.Round(len, 6);   // wie in der URL, damit beide Rechnungen über viele Durchläufe gleich bleiben
    }

    /// <summary>Durchlauf (ab 0), zu dem eine Position auf der Zeitleiste gehört.</summary>
    public int PassAt(double timeline) => Math.Clamp((int)Math.Floor((timeline + Epsilon) / Length), 0, Passes - 1);

    /// <summary>Position in der Datei zu einer Position auf der Zeitleiste.</summary>
    public double ToSource(double timeline, int pass) => Start + Math.Clamp(timeline - pass * Length, 0, Length);

    /// <summary>Ende eines Durchlaufs auf der Zeitleiste.</summary>
    public double EndOf(int pass) => (pass + 1) * Length;

    private static string Num(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);
}
