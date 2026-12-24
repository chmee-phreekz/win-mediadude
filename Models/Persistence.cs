using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AvMultiCue.Models;

internal static class AppPaths
{
    private const string AppFolder = "av-multi-cue";
    /// <summary>Datenordner bis v0.8.15, als die App noch "Media Player Regie" hieß.</summary>
    private const string OldAppFolder = "MediaPlayerRegie";

    private static readonly Lazy<string> _dir = new(() =>
        ResolveDir(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));

    public static string Dir => _dir.Value;

    /// <summary>
    /// Übernimmt beim ersten Start unter neuem Namen Einstellungen und Listen aus dem alten Ordner.
    /// Es wird kopiert, der alte Ordner bleibt unverändert. Klappt das nicht, läuft die App mit dem alten Ordner weiter.
    /// </summary>
    internal static string ResolveDir(string appData)
    {
        var dir = Path.Combine(appData, AppFolder);
        var old = Path.Combine(appData, OldAppFolder);
        if (!Directory.Exists(dir) && Directory.Exists(old))
        {
            // Erst vollständig in einen Zwischenordner, damit ein Abbruch keine halbe Kopie als fertig hinterlässt.
            var tmp = dir + ".tmp";
            try
            {
                if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
                Directory.CreateDirectory(tmp);
                foreach (var file in Directory.GetFiles(old, "*.json"))
                    File.Copy(file, Path.Combine(tmp, Path.GetFileName(file)));
                Directory.Move(tmp, dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!Directory.Exists(dir)) return old;
            }
        }
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string SettingsFile => Path.Combine(Dir, "settings.json");
    public static string PlaylistFile => Path.Combine(Dir, "playlist.json");
    /// <summary>Output 1 behält die bisherige Datei, weitere Outputs bekommen playlist2.json usw.</summary>
    public static string PlaylistFor(int output) => output <= 1 ? PlaylistFile : Path.Combine(Dir, $"playlist{output}.json");
    public static string LogFile => Path.Combine(Dir, "error.log");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void Log(string text)
    {
        try { File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}"); }
        catch { /* Logging darf nie stören */ }
    }
}

internal sealed class OutputConfig
{
    /// <summary>"OFF" = Output nicht verwenden, "" = automatisch (n-tes Display neben dem Hauptdisplay), "WINDOW" = Testfenster, sonst Display-Name (\\.\DISPLAY2).</summary>
    public string Screen { get; set; } = "OFF";

    /// <summary>mpv --audio-device (z. B. "wasapi/{GUID}" eines HDMI-Endpunkts); "" = Windows-Standardgerät.</summary>
    public string AudioDevice { get; set; } = "";
}

internal sealed class AppSettings
{
    public const int MaxOutputs = 4;

    /// <summary>Output 1..4 (Position = Output-Nummer). Display 1 ist immer das Hauptdisplay mit der App-Oberfläche.</summary>
    public List<OutputConfig> Outputs { get; set; } = new();

    /// <summary>"" = Automatisch (zweites Display, sonst Fenster), "WINDOW" = Testfenster, sonst Display-Name (\\.\DISPLAY2).</summary>
    public string OutputScreen { get; set; } = "";

    /// <summary>mpv --hwdec: auto-safe, d3d11va, d3d11va-copy, dxva2, no ...</summary>
    public string HwDec { get; set; } = "auto-safe";

    /// <summary>TCP-Schnittstelle für Companion.</summary>
    public bool ApiEnabled { get; set; } = true;
    public int ApiPort { get; set; } = 9300;

    /// <summary>Sprache der Oberfläche: "en" (Standard) oder "de".</summary>
    public string Language { get; set; } = "en";

    /// <summary>
    /// Ordner, der die Listen automatisch füllt; "" = keiner gewählt. Ob der Watchfolder eingeschaltet ist, wird
    /// bewusst nicht gespeichert: nach jedem Start ist er aus, außer der Startparameter schaltet ihn ein.
    /// </summary>
    public string WatchFolder { get; set; } = "";

    /// <summary>Ordner, der die Listen zuletzt tatsächlich gefüllt hat. Seine Einträge weichen, wenn ein anderer eingeschaltet wird.</summary>
    public string? LastWatchedFolder { get; set; }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), AppPaths.Json) ?? new AppSettings();
                return s.Normalize();
            }
        }
        catch (Exception ex) { AppPaths.Log("Settings laden: " + ex); }
        return new AppSettings().Normalize();
    }

    /// <summary>Alte Einstellungen (ein Ausgabedisplay) werden zu Output 1; es gibt immer vier Slots.</summary>
    public AppSettings Normalize()
    {
        LastWatchedFolder ??= WatchFolder;   // bis v0.8.17 war ein gewählter Ordner immer eingeschaltet
        if (Outputs.Count == 0) Outputs.Add(new OutputConfig { Screen = OutputScreen });
        while (Outputs.Count < MaxOutputs) Outputs.Add(new OutputConfig { Screen = "OFF" });
        if (Outputs.Count > MaxOutputs) Outputs.RemoveRange(MaxOutputs, Outputs.Count - MaxOutputs);
        return this;
    }

    public void Save()
    {
        try { File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, AppPaths.Json)); }
        catch (Exception ex) { AppPaths.Log("Settings speichern: " + ex); }
    }
}

internal static class PlaylistStore
{
    public static List<MediaItem> Load(string? file = null)
    {
        file ??= AppPaths.PlaylistFile;
        try
        {
            if (File.Exists(file))
            {
                var list = JsonSerializer.Deserialize<List<MediaItem>>(File.ReadAllText(file), AppPaths.Json);
                if (list != null) return list;
            }
        }
        catch (Exception ex) { AppPaths.Log("Playlist laden: " + ex); }
        return new List<MediaItem>();
    }

    public static void Save(IEnumerable<MediaItem> items, string? file = null)
    {
        file ??= AppPaths.PlaylistFile;
        try
        {
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items.ToList(), AppPaths.Json));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex) { AppPaths.Log("Playlist speichern: " + ex); }
    }
}
