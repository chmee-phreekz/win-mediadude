using System.Collections.ObjectModel;
using MediaPlayerRegie.Models;
using MediaPlayerRegie.Native;

namespace MediaPlayerRegie.Engine;

/// <summary>Ein Output: eigenes Ausgabefenster/Display, eigene Wiedergabe-Engine, eigene Medienliste, eigener HDMI-Ton.</summary>
internal sealed class OutputChannel
{
    public int Number { get; }
    public OutputConfig Config { get; }
    public ObservableCollection<MediaItem> Items { get; } = new();
    public PlaybackEngine? Engine { get; set; }
    public NativeHost? CueHost { get; set; }
    public NativeHost? ProgHost { get; set; }
    public MediaItem? Selected { get; set; }
    /// <summary>Testclip des Sync-Tests auf diesem Output; steht nicht in der Medienliste.</summary>
    public MediaItem? SyncItem { get; set; }

    public string Title => $"Output {Number}";
    public string PlaylistFile => AppPaths.PlaylistFor(Number);

    public OutputChannel(int number, OutputConfig config)
    {
        Number = number;
        Config = config;
    }
}
