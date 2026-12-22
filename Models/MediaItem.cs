using System;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using MediaPlayerRegie.Helpers;

namespace MediaPlayerRegie.Models;

public enum LoopMode { Loop, Once }
public enum EndAction { Stop, Pause }
public enum PlayState { None, Playing, Paused, Held }

/// <summary>Erkennungsmerkmal einer Dateifassung; ändert es sich, wurde die Datei ersetzt.</summary>
public sealed record FileStamp(long Size, DateTime ModifiedUtc);

/// <summary>Ein Eintrag in der Medienliste inkl. Probe-Ergebnis und Cue-Einstellungen.</summary>
public sealed class MediaItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    // Wir melden bei jeder Änderung "alles geändert" (leerer Name) - die Liste ist klein.
    private void N() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    // ---------- Probe-Daten (persistiert) ----------
    public string Path { get; set; } = "";
    public double Duration { get; set; }
    public double Fps { get; set; } = 25;
    public string VideoCodec { get; set; } = "";
    public string AudioCodec { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }
    /// <summary>Standbild (JPG/PNG ...): "Duration" ist die Anzeigedauer und frei einstellbar.</summary>
    public bool IsImage { get; set; }
    /// <summary>Erster Zeitstempel in der Datei (meist 0); null in Listen älterer Versionen.</summary>
    public double? FileStart { get; set; }
    /// <summary>Ende des letzten Videoframes, oft etwas vor <see cref="Duration"/>; null = nicht ermittelt oder kein Video.</summary>
    public double? VideoEnd { get; set; }
    /// <summary>Fassung der Datei beim Einlesen; null in Listen älterer Versionen.</summary>
    public FileStamp? Stamp { get; set; }

    /// <summary>Übernimmt die Daten einer ersetzten Datei; die Cue-Einstellungen bleiben, soweit sie noch passen.</summary>
    public void ApplyProbe(MediaItem fresh)
    {
        bool wholeFile = EndSec <= 0 || EndSec >= Duration - 0.001;
        if (!(IsImage && fresh.IsImage)) Duration = fresh.Duration;   // eingestellte Anzeigedauer behalten
        Fps = fresh.Fps;
        VideoCodec = fresh.VideoCodec;
        AudioCodec = fresh.AudioCodec;
        Width = fresh.Width;
        Height = fresh.Height;
        HasVideo = fresh.HasVideo;
        HasAudio = fresh.HasAudio;
        IsImage = fresh.IsImage;
        FileStart = fresh.FileStart;
        VideoEnd = fresh.VideoEnd;
        Stamp = fresh.Stamp;
        if (wholeFile || _endSec > Duration) _endSec = Duration;
        if (_startSec >= EndEff) _startSec = 0;
        N();
    }

    // ---------- Cue-Einstellungen (persistiert) ----------
    private LoopMode _mode = LoopMode.Once;
    public LoopMode Mode { get => _mode; set { _mode = value; N(); } }

    private EndAction _endAction = EndAction.Stop;
    public EndAction EndAction { get => _endAction; set { _endAction = value; N(); } }

    private double _startSec;
    public double StartSec { get => _startSec; set { _startSec = value; N(); } }

    private double _endSec;
    /// <summary>0 oder >= Duration bedeutet: bis zum Ende der Datei.</summary>
    public double EndSec { get => _endSec; set { _endSec = value; N(); } }

    /// <summary>Endzeit aus der Tabelle. Bei Standbildern ist sie zugleich die Anzeigedauer und nach oben offen.</summary>
    public void SetEnd(double sec)
    {
        if (IsImage) Duration = sec;
        EndSec = sec >= Duration - 0.001 ? 0 : sec;
    }

    private bool _muted;
    public bool Muted { get => _muted; set { _muted = value; N(); } }

    private double _volumeDb;
    public double VolumeDb { get => _volumeDb; set { _volumeDb = value; N(); } }

    // ---------- Laufzeit (nicht persistiert) ----------
    private PlayState _state = PlayState.None;
    [JsonIgnore] public PlayState State { get => _state; set { _state = value; N(); } }

    private bool _missing;
    [JsonIgnore] public bool IsMissing { get => _missing; set { if (_missing == value) return; _missing = value; N(); } }

    /// <summary>Die Datei wird gerade überschrieben (Watchfolder) und ist noch nicht vollständig.</summary>
    [JsonIgnore] public bool IsBusy { get; set; }

    // ---------- Abgeleitet ----------
    [JsonIgnore] public double FpsSafe => Fps > 0 ? Fps : 25;
    [JsonIgnore] public double EndEff => (EndSec <= 0 || EndSec > Duration) ? Duration : EndSec;
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public bool IsActive => State != PlayState.None;
    [JsonIgnore] public bool IsOnce => Mode == LoopMode.Once;
    [JsonIgnore] public int ModeIndex => (int)Mode;
    [JsonIgnore] public int EndActionIndex => (int)EndAction;

    [JsonIgnore] public string DurationText => Timecode.Format(Duration, FpsSafe);

    [JsonIgnore] public string MuteText => !HasAudio ? "–" : (Muted ? "Mute" : Loc.T("Sound", "Ton"));

    [JsonIgnore] public string CodecText
    {
        get
        {
            if (IsImage) return Loc.T("Image · ", "Bild · ") + VideoCodec;
            string v = HasVideo ? VideoCodec : "–";
            string a = HasAudio ? AudioCodec : "–";
            return HasVideo ? $"{v} / {a}" : a;
        }
    }

    [JsonIgnore] public string ResolutionText =>
        !HasVideo ? "–"
        : IsImage ? string.Format(CultureInfo.InvariantCulture, "{0}×{1}", Width, Height)
        : string.Format(CultureInfo.InvariantCulture, "{0}×{1} @ {2:0.##}", Width, Height, Fps);

    [JsonIgnore] public string AudioText => HasAudio ? Loc.T("Yes", "Ja") : Loc.T("No", "Nein");
    [JsonIgnore] public string ModeText => Mode == LoopMode.Loop ? "Loop" : Loc.T("Once", "Einmal");
    [JsonIgnore] public string EndActionText =>
        Mode == LoopMode.Loop ? "–" : (EndAction == EndAction.Stop ? "Stop" : "Pause");
    [JsonIgnore] public string StartText => Timecode.Format(StartSec, FpsSafe);
    [JsonIgnore] public string EndText => Timecode.Format(EndEff, FpsSafe);
    [JsonIgnore] public string VolumeText => string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} dB", VolumeDb);

    [JsonIgnore] public string StateText => State switch
    {
        PlayState.Playing => "▶",
        PlayState.Paused => "❚❚",
        PlayState.Held => "■",
        _ => ""
    };
}
