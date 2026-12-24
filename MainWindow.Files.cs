using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvMultiCue.Engine;
using AvMultiCue.Helpers;
using AvMultiCue.Models;
using AvMultiCue.Mpv;

namespace AvMultiCue;

// Prüft jede Sekunde die Dateien aller Listen, mit und ohne Watchfolder: gelöscht, zurückgekehrt oder verändert
public sealed partial class MainWindow
{
    private enum FileState { Present, Deleted, Unreachable }

    /// <summary>Was die Prüfung über einen Listeneintrag schon weiß.</summary>
    private sealed class FileTrack
    {
        public FileStamp? Last;
        public int Misses;
        public bool Removed;
        /// <summary>Übernimmt geänderte Dateien wie im Watchfolder. Je Eintrag einer, weil eine Datei mehrfach in der Liste stehen kann.</summary>
        public readonly WatchFolderSync Changes = new(Array.Empty<string>(), MediaProbe.Probe);
    }

    private readonly Dictionary<MediaItem, FileTrack> _fileTracks = new();

    /// <summary>
    /// "Gelöscht" nur, wenn das Laufwerk bzw. die Netzfreigabe noch da ist: Bei einem kurzen Netzausfall
    /// spielt mpv aus seinem Puffer weiter und soll nicht unterbrochen werden.
    /// </summary>
    private static (FileState State, FileStamp? Stamp) ReadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) return (FileState.Present, new FileStamp(info.Length, info.LastWriteTimeUtc));
        }
        catch (FileNotFoundException) { }   // gerade gelöscht
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (FileState.Present, null); }
        return (Directory.Exists(Path.GetPathRoot(path)) ? FileState.Deleted : FileState.Unreachable, null);
    }

    /// <summary>Läuft auf dem UI-Thread; Dateizugriffe liegen im Hintergrund. Kein Fehler darf die Schleife beenden.</summary>
    private async Task FileLoop()
    {
        string lastError = "";
        while (!_closed)
        {
            try
            {
                var entries = _channels.SelectMany(ch => ch.Items.Select(it => (Channel: ch, Item: it))).ToList();
                var paths = entries.Select(e => e.Item.Path).Distinct().ToList();
                var files = await Task.Run(() => paths.ToDictionary(p => p, ReadFile));

                foreach (var gone in _fileTracks.Keys.Except(entries.Select(e => e.Item)).ToList()) _fileTracks.Remove(gone);
                foreach (var (ch, it) in entries)
                {
                    if (_closed) return;
                    if (!ch.Items.Contains(it)) continue;   // inzwischen entfernt
                    var (state, stamp) = files[it.Path];
                    await CheckFile(ch, it, state, stamp);
                }
                lastError = "";
            }
            catch (Exception ex)
            {
                if (ex.Message != lastError) AppPaths.Log("Dateiprüfung: " + ex);
                lastError = ex.Message;
            }
            await Task.Delay(1000);
        }
    }

    private async Task CheckFile(OutputChannel ch, MediaItem it, FileState state, FileStamp? stamp)
    {
        if (!_fileTracks.TryGetValue(it, out var track))
        {
            _fileTracks[it] = track = new FileTrack();
            track.Changes.Message += m => StatusText.Text = $"{ch.Title}: {m}";
        }
        var target = new WatchTarget(this, ch);

        if (state != FileState.Present)
        {
            it.IsMissing = true;
            track.Last = null;
            // Erst beim zweiten Mal: Viele Programme speichern, indem sie die Datei löschen und neu anlegen
            if (state == FileState.Unreachable || ++track.Misses < 2) return;
            if (!track.Removed)
            {
                track.Removed = true;
                it.IsBusy = false;
                target.FileRemoved(it);
                StatusText.Text = $"{ch.Title}: " + Loc.T("File removed: ", "Datei gelöscht: ") + it.Name;
            }
            ch.Engine?.ShowRemoved(it);
            return;
        }

        bool returned = track.Removed;
        if (returned || track.Misses > 0) it.IsMissing = false;
        track.Misses = 0;
        track.Removed = false;
        if (stamp == null) return;

        bool stable = stamp.Size > 0 && track.Last == stamp;
        track.Last = stamp;
        if (returned && (it.Stamp == null || it.Stamp == stamp)) target.FileReplaced(it);   // dieselbe Fassung ist wieder da

        if (_watchSync?.IsManaged(ch.Number, it.Path) == true) return;                      // Änderungen übernimmt der Watchfolder
        var file = new WatchFile(it.Path, stamp, stable);
        await track.Changes.ApplyAsync(new WatchSource(ch.Number, "", new[] { file }), new SingleItemTarget(target, it), CancellationToken.None);
    }

    /// <summary>Beschränkt den Abgleich auf einen Eintrag.</summary>
    private sealed class SingleItemTarget : IWatchTarget
    {
        private readonly WatchTarget _target;
        public SingleItemTarget(WatchTarget target, MediaItem item) { _target = target; Items = new[] { item }; }

        public IList<MediaItem> Items { get; }
        public bool CanEdit => _target.CanEdit;
        public bool IsLive(MediaItem item) => _target.IsLive(item);
        public void FileChanging(MediaItem item) => _target.FileChanging(item);
        public void FileReplaced(MediaItem item) => _target.FileReplaced(item);
        public void FileLost(MediaItem item) => _target.FileLost(item);
        public void Save() => _target.Save();
    }
}
