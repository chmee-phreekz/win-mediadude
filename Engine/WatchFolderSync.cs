using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvMultiCue.Helpers;
using AvMultiCue.Models;

namespace AvMultiCue.Engine;

/// <summary>Was der Abgleich von einem Output braucht. Alle Aufrufe kommen auf dem UI-Thread.</summary>
internal interface IWatchTarget
{
    IList<MediaItem> Items { get; }
    /// <summary>false, solange die Liste nicht verändert werden darf (Zeile wird gerade gezogen).</summary>
    bool CanEdit { get; }
    /// <summary>Das Medium ist auf Sendung und darf nicht aus der Liste verschwinden.</summary>
    bool IsLive(MediaItem item);
    /// <summary>Die Datei wird gerade überschrieben: vorgeladene Stände verwerfen.</summary>
    void FileChanging(MediaItem item);
    /// <summary>Die neue Fassung ist vollständig und eingelesen.</summary>
    void FileReplaced(MediaItem item);
    /// <summary>Die Datei ist unlesbar, oder ihr Eintrag verschwindet gleich aus der Liste.</summary>
    void FileLost(MediaItem item);
    void Save();
}

/// <summary>
/// Gleicht die Medienlisten mit dem Watchfolder ab. Einträge aus anderen Ordnern bleiben unberührt, ebenso die
/// Reihenfolge und die Einstellungen (Loop, Pegel, Start/Ende) vorhandener Einträge.
/// </summary>
internal sealed class WatchFolderSync
{
    private const int MaxProbeAttempts = 3;

    private readonly List<string> _roots;
    private readonly Func<string, (MediaItem? item, string error)> _probe;
    private readonly Dictionary<string, FileStamp> _ignored = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (FileStamp Stamp, int Attempts)> _failed = new(StringComparer.OrdinalIgnoreCase);
    // Entfernte Einträge: kommt die Datei unter gleichem Namen zurück, gelten ihre Einstellungen wieder
    private readonly Dictionary<(int Output, string Path), MediaItem> _removed = new();

    public event Action<string>? Message;

    /// <param name="roots">Aktueller Watchfolder und in dieser Sitzung zuvor gewählte, deren Einträge weichen sollen.</param>
    public WatchFolderSync(IEnumerable<string> roots, Func<string, (MediaItem? item, string error)> probe)
    {
        _roots = roots.Select(WatchFolderScanner.Normalize).ToList();
        _probe = probe;
    }

    /// <summary>Von Hand entfernte Einträge erst wieder aufnehmen, wenn sich die Datei ändert oder neu hineinkopiert wird.</summary>
    public void Ignore(MediaItem item)
    {
        if (item.Stamp != null) _ignored[item.Path] = item.Stamp;
    }

    public async Task ApplyAsync(WatchSource source, IWatchTarget target, CancellationToken ct)
    {
        if (!target.CanEdit) return;
        var files = source.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        Forget(_ignored, source.Dir, files);
        Forget(_failed, source.Dir, files);

        bool changed = false;
        try
        {
            changed |= RemoveMissing(source, target, files);

            foreach (var file in source.Files)
            {
                if (file.Stamp == null) continue;
                var known = Find(target, file.Path);
                if (known != null)
                {
                    if (known.Stamp == null) { known.Stamp = file.Stamp; changed = true; }  // Liste aus älterer Version
                    if (known.Stamp == file.Stamp)
                    {
                        known.IsBusy = false;
                        if (!_failed.ContainsKey(file.Path)) known.IsMissing = false;
                        continue;
                    }
                    if (!known.IsBusy)
                    {
                        known.IsBusy = true;
                        target.FileChanging(known);
                    }
                }
                else if (_ignored.TryGetValue(file.Path, out var ignored) && ignored == file.Stamp) continue;

                if (!file.Stable || GaveUp(file)) continue;

                var probed = await Task.Run(() =>
                    WatchFolderScanner.IsComplete(file.Path) ? _probe(file.Path) : ((MediaItem?, string)?)null);
                if (ct.IsCancellationRequested) return;
                if (probed is not { } result) continue;              // wird noch geschrieben
                if (!target.CanEdit) return;                         // nächster Durchlauf

                var (fresh, error) = result;
                known = Find(target, file.Path);                     // Liste kann sich inzwischen geändert haben
                if (fresh == null)
                {
                    NoteFailure(file, error);
                    if (known != null && GaveUp(file))
                    {
                        known.Stamp = file.Stamp;
                        known.IsBusy = false;
                        known.IsMissing = true;
                        target.FileLost(known);
                        changed = true;
                    }
                    continue;
                }

                _failed.Remove(file.Path);
                if (known != null)
                {
                    known.ApplyProbe(fresh);
                    known.IsBusy = known.IsMissing = false;
                    target.FileReplaced(known);
                    Message?.Invoke(Loc.T($"Updated: {known.Name}", $"Aktualisiert: {known.Name}"));
                }
                else
                {
                    if (_removed.Remove(Key(source.Output, file.Path), out var old))
                    {
                        old.ApplyProbe(fresh);
                        old.IsBusy = old.IsMissing = false;
                        fresh = old;
                    }
                    Insert(source, target, fresh);
                    Message?.Invoke(Loc.T($"Added: {fresh.Name}", $"Hinzugefügt: {fresh.Name}"));
                }
                changed = true;
            }
        }
        finally { if (changed && !ct.IsCancellationRequested) target.Save(); }
    }

    private bool RemoveMissing(WatchSource source, IWatchTarget target, Dictionary<string, WatchFile> files)
    {
        bool changed = false;
        foreach (var it in target.Items.ToList())
        {
            if (files.ContainsKey(it.Path) || !IsManaged(source.Output, it.Path)) continue;

            it.IsBusy = false;
            it.IsMissing = true;
            if (target.IsLive(it)) continue;     // MainWindow.Files zeigt das Ersatzbild, Eintrag geht danach
            target.FileLost(it);

            target.Items.Remove(it);
            _removed[Key(source.Output, it.Path)] = it;
            Message?.Invoke(Loc.T($"Removed: {it.Name}", $"Entfernt: {it.Name}"));
            changed = true;
        }
        return changed;
    }

    /// <summary>Liegt die Datei direkt in einem Ordner, der diesen Output füllt?</summary>
    public bool IsManaged(int output, string path)
    {
        var dir = Path.GetDirectoryName(path);
        return dir != null && _roots.Any(r =>
            dir.Equals(WatchFolderScanner.DisplayDir(r, output), StringComparison.OrdinalIgnoreCase) ||
            (output == 1 && dir.Equals(r, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Alphanumerisch zwischen die übrigen Watchfolder-Einträge einsortieren.</summary>
    private void Insert(WatchSource source, IWatchTarget target, MediaItem item)
    {
        int at = target.Items.Count;
        for (int i = 0, last = -1; i < target.Items.Count; i++)
        {
            var other = target.Items[i];
            if (!IsManaged(source.Output, other.Path)) continue;
            if (NaturalNameComparer.Instance.Compare(item.Name, other.Name) < 0) { at = i; break; }
            last = i;
            at = last + 1;
        }
        target.Items.Insert(at, item);
    }

    private bool GaveUp(WatchFile file) =>
        _failed.TryGetValue(file.Path, out var f) && f.Stamp == file.Stamp && f.Attempts >= MaxProbeAttempts;

    private void NoteFailure(WatchFile file, string error)
    {
        int attempts = _failed.TryGetValue(file.Path, out var f) && f.Stamp == file.Stamp ? f.Attempts + 1 : 1;
        _failed[file.Path] = (file.Stamp!, attempts);
        if (attempts < MaxProbeAttempts) return;
        AppPaths.Log($"File check {file.Path}: {error}");
        Message?.Invoke(Loc.T($"Unreadable: {Path.GetFileName(file.Path)} ({error})", $"Nicht lesbar: {Path.GetFileName(file.Path)} ({error})"));
    }

    private static void Forget<T>(Dictionary<string, T> map, string dir, Dictionary<string, WatchFile> files)
    {
        foreach (var path in map.Keys.Where(p => !files.ContainsKey(p) &&
                     dir.Equals(Path.GetDirectoryName(p), StringComparison.OrdinalIgnoreCase)).ToList())
            map.Remove(path);
    }

    private static MediaItem? Find(IWatchTarget t, string path) =>
        t.Items.FirstOrDefault(i => i.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    private static (int, string) Key(int output, string path) => (output, path.ToUpperInvariant());
}
