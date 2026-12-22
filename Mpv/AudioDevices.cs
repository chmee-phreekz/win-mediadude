using System;
using System.Collections.Generic;
using System.Text.Json;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie.Mpv;

/// <summary>Listet die Audio-Endpunkte (inkl. HDMI/DisplayPort der Grafikkarte) über eine kurzlebige mpv-Instanz.</summary>
internal static class AudioDevices
{
    public static List<(string Name, string Description)> List()
    {
        var result = new List<(string, string)>();
        try
        {
            using var p = new MpvPlayer();
            p.SetOption("config", "no");
            p.SetOption("terminal", "no");
            p.SetOption("idle", "yes");
            p.SetOption("vo", "null");
            p.SetOption("load-scripts", "no");
            p.SetOption("ytdl", "no");
            p.SetOption("msg-level", "all=no");
            p.Initialize();

            var json = p.GetString("audio-device-list");
            if (string.IsNullOrWhiteSpace(json)) return result;

            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var desc = el.TryGetProperty("description", out var d) ? d.GetString() ?? name : name;
                if (name.Length > 0 && name != "auto") result.Add((name, desc));
            }
        }
        catch (Exception ex) { AppPaths.Log("Audiogeräte: " + ex.Message); }
        return result;
    }
}
