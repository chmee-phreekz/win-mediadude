using System;
using System.Collections.Generic;
using MediaPlayerRegie.Helpers;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie.Mpv;

/// <summary>Liest Dauer, Codecs, Auflösung und Audio-Vorhandensein über eine kurzlebige, unsichtbare mpv-Instanz.</summary>
internal static class MediaProbe
{
    private static readonly Dictionary<string, string> Friendly = new(StringComparer.OrdinalIgnoreCase)
    {
        ["h264"] = "H.264", ["hevc"] = "HEVC", ["mpeg2video"] = "MPEG-2", ["mpeg4"] = "MPEG-4",
        ["prores"] = "ProRes", ["dnxhd"] = "DNxHD", ["vp8"] = "VP8", ["vp9"] = "VP9", ["av1"] = "AV1",
        ["mjpeg"] = "MJPEG", ["wmv3"] = "WMV", ["vc1"] = "VC-1", ["cfhd"] = "CineForm",
        ["png"] = "PNG", ["webp"] = "WebP", ["bmp"] = "BMP", ["gif"] = "GIF", ["tiff"] = "TIFF", ["jpegls"] = "JPEG-LS",
        ["aac"] = "AAC", ["ac3"] = "AC-3", ["eac3"] = "E-AC-3", ["mp3"] = "MP3", ["mp2"] = "MP2",
        ["opus"] = "Opus", ["vorbis"] = "Vorbis", ["flac"] = "FLAC", ["alac"] = "ALAC",
        ["dts"] = "DTS", ["truehd"] = "TrueHD", ["wmav2"] = "WMA"
    };

    private static string Pretty(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return "?";
        if (Friendly.TryGetValue(codec, out var f)) return f;
        if (codec.StartsWith("pcm", StringComparison.OrdinalIgnoreCase)) return "PCM";
        return codec.ToUpperInvariant();
    }

    /// <summary>Standard-Anzeigedauer für Bilder (in der Tabelle über "Ende" änderbar).</summary>
    public const double DefaultImageSeconds = 10;

    private static MpvPlayer CreatePlayer()
    {
        var p = new MpvPlayer();
        p.SetOption("config", "no");
        p.SetOption("terminal", "no");
        p.SetOption("idle", "yes");
        p.SetOption("vo", "null");
        p.SetOption("ao", "null");
        p.SetOption("pause", "yes");
        p.SetOption("keep-open", "yes");
        p.SetOption("hwdec", "no");
        p.SetOption("audio-display", "no");
        p.SetOption("ytdl", "no");
        p.SetOption("load-scripts", "no");
        p.SetOption("msg-level", "all=no");
        p.Initialize();
        return p;
    }

    private static bool WaitFor(MpvPlayer p, int eventId, double seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var (id, _) = p.WaitEvent(0.1);
            if (id == eventId) return true;
            if (id == MpvPlayer.EvEndFile || id == MpvPlayer.EvShutdown) return false;
        }
        return false;
    }

    /// <summary>
    /// Erster Zeitstempel und Ende des letzten Videoframes. Die Dauer reicht für einen Loop nicht: Sie zählt die Tonspur
    /// mit, und die ist z. B. bei AAC meist etwas länger als das Bild.
    /// </summary>
    private static (double fileStart, double? videoEnd) ReadLoopData(MpvPlayer p, MediaItem item)
    {
        double start = p.GetDouble("demuxer-start-time") ?? 0;
        if (!item.HasVideo || item.IsImage) return (start, null);

        p.SetProperty("aid", "no");   // sonst kann time-pos das Ende der Tonspur melden
        while (p.WaitEvent(0).id != 0) { }
        double? last = null;
        if (p.Command("seek", "100", "absolute-percent+exact") >= 0 && WaitFor(p, MpvPlayer.EvPlaybackRestart, 5))
            last = p.GetDouble("time-pos");
        double? end = last + 1 / item.FpsSafe;
        return (start, end > item.Duration - 1 && end < item.Duration + 0.5 / item.FpsSafe ? end : null);
    }

    /// <summary>Loop-Daten für Einträge aus Listen älterer Versionen; null, wenn die Datei sich nicht lesen lässt.</summary>
    public static (double fileStart, double? videoEnd)? LoopData(MediaItem item)
    {
        try
        {
            using var p = CreatePlayer();
            if (p.Command("loadfile", item.Path, "replace") < 0 || !WaitFor(p, MpvPlayer.EvPlaybackRestart, 10)) return null;
            return ReadLoopData(p, item);
        }
        catch (Exception ex)
        {
            AppPaths.Log("LoopData " + item.Path + ": " + ex);
            return null;
        }
    }

    public static (MediaItem? item, string error) Probe(string path)
    {
        try
        {
            // vor dem Öffnen merken: ändert sich die Datei währenddessen, fällt es beim nächsten Vergleich auf
            var info = new System.IO.FileInfo(path);
            var stamp = info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;

            using var p = CreatePlayer();
            if (p.Command("loadfile", path, "replace") < 0)
                return (null, Loc.T("The file could not be opened.", "Datei konnte nicht geöffnet werden."));

            bool loaded = WaitFor(p, MpvPlayer.EvFileLoaded, 20);
            if (!loaded) return (null, Loc.T("The file could not be read (unsupported format?).", "Datei konnte nicht gelesen werden (Format nicht unterstützt?)."));

            double dur = p.GetDouble("duration") ?? 0;

            var item = new MediaItem { Path = path, Duration = dur, Stamp = stamp };
            bool stillImage = false;
            int n = (int)(p.GetDouble("track-list/count") ?? 0);
            bool gotVideo = false, gotAudio = false;

            for (int i = 0; i < n; i++)
            {
                string? type = p.GetString($"track-list/{i}/type");
                string? codec = p.GetString($"track-list/{i}/codec");

                if (type == "video" && !gotVideo)
                {
                    bool art = p.GetBool($"track-list/{i}/albumart") == true;
                    if (art) continue; // Cover-Bild zählt nicht als Video
                    gotVideo = true;
                    stillImage = p.GetBool($"track-list/{i}/image") == true;
                    item.HasVideo = true;
                    item.VideoCodec = Pretty(codec);
                    item.Width = (int)(p.GetDouble($"track-list/{i}/demux-w") ?? 0);
                    item.Height = (int)(p.GetDouble($"track-list/{i}/demux-h") ?? 0);
                    double fps = p.GetDouble($"track-list/{i}/demux-fps") ?? 0;
                    if (fps > 1 && fps < 1000) item.Fps = fps;
                }
                else if (type == "audio" && !gotAudio)
                {
                    gotAudio = true;
                    item.HasAudio = true;
                    item.AudioCodec = Pretty(codec);
                }
            }

            if (item.HasVideo && item.Width <= 0)
            {
                item.Width = (int)(p.GetDouble("width") ?? 0);
                item.Height = (int)(p.GetDouble("height") ?? 0);
            }
            // Standbilder haben keine Dauer: feste Anzeigedauer, Zeitablauf übernimmt die App.
            if (item.HasVideo && (stillImage || dur <= 0.01))
            {
                item.IsImage = true;
                item.HasAudio = false;
                item.AudioCodec = "";
                item.Fps = 25;
                item.Duration = DefaultImageSeconds;
                if (item.VideoCodec == "MJPEG") item.VideoCodec = "JPEG";
            }
            else if (dur <= 0.01)
            {
                return (null, Loc.T("The duration could not be determined.", "Dauer konnte nicht ermittelt werden."));
            }

            if (!item.HasVideo && !item.HasAudio) return (null, Loc.T("No video or audio track found.", "Weder Video- noch Audiospur gefunden."));

            item.EndSec = item.Duration;
            if (!item.IsImage)
            {
                WaitFor(p, MpvPlayer.EvPlaybackRestart, 5);
                (item.FileStart, item.VideoEnd) = ReadLoopData(p, item);
            }
            return (item, "");
        }
        catch (Exception ex)
        {
            AppPaths.Log("Probe " + path + ": " + ex);
            return (null, ex.Message);
        }
    }
}
