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
using Microsoft.UI.Xaml;

namespace AvMultiCue;

// Watchfolder: füllt die Listen der Outputs automatisch aus einem Ordner
public sealed partial class MainWindow
{
    private readonly List<string> _formerWatchFolders = new();
    private WatchFolderSync? _watchSync;
    private CancellationTokenSource? _watchCts;
    private bool _watchEnabled;   // gilt nur für diese Sitzung, siehe AppSettings.WatchFolder
    private bool _listDragging;

    private static bool IsMedia(string path) => MediaExt.Contains(Path.GetExtension(path).ToLowerInvariant());

    private void StartWatch()
    {
        RunWatch();
        // Ein nicht erreichbarer Ordner ändert die Anzeige nicht: die Funktion bleibt eingeschaltet und wartet auf ihn
        WatchBadge.Visibility = _watchCts != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RunWatch()
    {
        StopWatch();
        if (!_watchEnabled || string.IsNullOrWhiteSpace(_settings.WatchFolder) || _channels.Count == 0) return;
        try
        {
            var scanner = new WatchFolderScanner(_settings.WatchFolder, IsMedia);
            // Beim Wechsel weichen die Einträge des vorigen Ordners, auch wenn dazwischen ein Neustart lag
            if (_settings.LastWatchedFolder is { Length: > 0 } last) _formerWatchFolders.Add(last);
            _formerWatchFolders.RemoveAll(f => f.Equals(_settings.WatchFolder, StringComparison.OrdinalIgnoreCase));
            _settings.LastWatchedFolder = _settings.WatchFolder;
            var sync = new WatchFolderSync(_formerWatchFolders.Prepend(scanner.Root), MediaProbe.Probe);
            sync.Message += m => StatusText.Text = Loc.T("Watch folder · ", "Watchfolder · ") + m;
            _watchSync = sync;
            _watchCts = new CancellationTokenSource();
            _ = WatchLoop(scanner, sync, _watchCts.Token);
        }
        catch (Exception ex)
        {
            AppPaths.Log("Watchfolder-Start: " + ex);
            StatusText.Text = Loc.T("Watch folder: ", "Watchfolder: ") + ex.Message;
        }
    }

    /// <summary>Wertet den Startparameter aus. Ohne ihn bleibt der Watchfolder aus. Liefert eine Fehlermeldung oder null.</summary>
    private string? ApplyWatchStartOption()
    {
        if (WatchStartOption.Parse(Environment.GetCommandLineArgs().Skip(1)) is not { } option) return null;

        var error = option.Enable is { } enable
            ? ApplyWatchFolder(option.Folder == "" ? _settings.WatchFolder : option.Folder, enable)
            : Loc.T($"{WatchStartOption.Name}: enable or disable is missing.", $"{WatchStartOption.Name}: enable oder disable fehlt.");
        if (error != null) AppPaths.Log("Startparameter: " + error);
        else _settings.Save();
        return error;
    }

    /// <summary>Übernimmt Ordner und Schalter sofort. Liefert eine Fehlermeldung oder null.</summary>
    private string? ApplyWatchFolder(string text, bool enabled)
    {
        if (!enabled) DisableWatch();   // Ausschalten gilt auch dann, wenn der Pfad nicht stimmt

        string folder = "";
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { folder = WatchFolderScanner.Normalize(text); }
            catch (Exception ex) { return Loc.T("Watch folder not applied: ", "Watchfolder nicht übernommen: ") + ex.Message; }
            if (!Path.IsPathFullyQualified(text.Trim())) return Loc.T("Watch folder not applied: enter a full path.", "Watchfolder nicht übernommen: vollständigen Pfad angeben.");
        }
        else if (enabled) return Loc.T("Watch folder not applied: choose a folder first.", "Watchfolder nicht übernommen: zuerst einen Ordner wählen.");

        if (enabled == _watchEnabled && folder.Equals(_settings.WatchFolder, StringComparison.OrdinalIgnoreCase)) return null;
        _settings.WatchFolder = folder;
        _watchEnabled = enabled;
        StartWatch();
        return null;
    }

    /// <summary>Schaltet aus; alle Listen bleiben stehen.</summary>
    private void DisableWatch()
    {
        _watchEnabled = false;
        StartWatch();
        // Wird gerade eine Datei überschrieben, meldet niemand mehr ihr Ende: der Eintrag darf nicht gesperrt bleiben
        foreach (var it in _channels.SelectMany(c => c.Items)) it.IsBusy = false;
    }

    private void StopWatch()
    {
        _watchCts?.Cancel();
        _watchCts = null;
        _watchSync = null;
    }

    /// <summary>Läuft auf dem UI-Thread; Dateizugriffe liegen im Hintergrund. Kein Fehler darf die Schleife beenden.</summary>
    private async Task WatchLoop(WatchFolderScanner scanner, WatchFolderSync sync, CancellationToken ct)
    {
        string lastProblem = "";
        while (!ct.IsCancellationRequested)
        {
            string problem = "";
            try
            {
                var sources = await Task.Run(scanner.Scan);
                if (ct.IsCancellationRequested) return;
                if (sources == null) problem = Loc.T("Folder unavailable, lists stay unchanged: ", "Ordner nicht erreichbar, Listen bleiben unverändert: ") + scanner.Root;
                else
                {
                    foreach (var source in sources)
                    {
                        var ch = _channels.FirstOrDefault(c => c.Number == source.Output);
                        if (ch == null) { problem = Loc.T($"Display{source.Output} is ignored because output {source.Output} is not enabled.", $"Display{source.Output} wird ignoriert, Output {source.Output} ist nicht aktiv."); continue; }
                        await sync.ApplyAsync(source, new WatchTarget(this, ch), ct);
                        if (ct.IsCancellationRequested) return;
                    }
                }
            }
            catch (Exception ex) { problem = ex.Message; if (problem != lastProblem) AppPaths.Log("Watchfolder: " + ex); }

            if (problem != lastProblem && !_closed)
                StatusText.Text = Loc.T("Watch folder · ", "Watchfolder · ") + (problem == "" ? Loc.T("working again", "wieder in Ordnung") : problem);
            lastProblem = problem;

            try { await Task.Delay(1000, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private sealed class WatchTarget : IWatchTarget
    {
        private readonly MainWindow _w;
        private readonly OutputChannel _ch;

        public WatchTarget(MainWindow w, OutputChannel ch) { _w = w; _ch = ch; }

        private bool IsShown(MediaItem it) => ReferenceEquals(_ch, _w._view) && ReferenceEquals(_ch.Selected, it);

        public IList<MediaItem> Items => _ch.Items;
        public bool CanEdit => !_w._listDragging;
        public bool IsLive(MediaItem item) => ReferenceEquals(_ch.Engine?.Current, item);
        public void Save() => _w.SavePlaylist(_ch);

        public void FileChanging(MediaItem item)
        {
            _ch.Engine?.ReleaseFile(item);
            if (IsShown(item)) _w.ResetCueSlider(null);
        }

        public void FileReplaced(MediaItem item)
        {
            _ch.Engine?.FileReplaced(item);
            if (!ReferenceEquals(_ch.Selected, item)) return;
            _ch.Engine?.LoadCue(item);
            _ch.Engine?.Preroll(item);
            if (IsShown(item)) _w.ResetCueSlider(item);
        }

        /// <summary>Die Datei ist gelöscht, der Eintrag bleibt in der Liste.</summary>
        public void FileRemoved(MediaItem item)
        {
            _ch.Engine?.FileRemoved(item);
            if (!ReferenceEquals(_ch.Selected, item)) return;
            _ch.Engine?.LoadCue(item);
            if (IsShown(item)) _w.ResetCueSlider(null);
        }

        public void FileLost(MediaItem item)
        {
            _ch.Engine?.FileLost(item);
            if (IsShown(item)) _w.ResetCueSlider(null);
            // In der gezeigten Liste hebt das Entfernen die Auswahl selbst auf
            else if (ReferenceEquals(_ch.Selected, item) && !IsLive(item)) _ch.Selected = null;
        }
    }
}
