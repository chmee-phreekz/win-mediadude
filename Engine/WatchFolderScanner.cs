using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie.Engine;

/// <param name="Stamp">null = Metadaten gerade nicht lesbar.</param>
/// <param name="Stable">Größe und Änderungszeit sind seit dem vorigen Durchlauf unverändert.</param>
internal sealed record WatchFile(string Path, FileStamp? Stamp, bool Stable);

/// <summary>Inhalt des Ordners, der die Liste eines Outputs füllt.</summary>
internal sealed record WatchSource(int Output, string Dir, IReadOnlyList<WatchFile> Files);

/// <summary>
/// Liest den Watchfolder ein. Bewusst regelmäßiges Einlesen statt FileSystemWatcher: dessen Ereignisse gehen auf
/// Netzlaufwerken und bei vielen Änderungen verloren, und das Ende eines Kopiervorgangs meldet er nicht.
/// </summary>
internal sealed class WatchFolderScanner
{
    private readonly Func<string, bool> _isMedia;
    private Dictionary<string, FileStamp> _last = new(StringComparer.OrdinalIgnoreCase);

    public string Root { get; }

    public WatchFolderScanner(string root, Func<string, bool> isMedia)
    {
        Root = Normalize(root);
        _isMedia = isMedia;
    }

    public static string Normalize(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir.Trim()));

    public static string DisplayDir(string root, int output) => Path.Combine(root, $"Display{output}");

    /// <summary>
    /// Display1..Display4 füllen Output 1..4; gibt es keinen dieser Ordner, füllt der Watchfolder selbst Output 1.
    /// null = Ordner nicht erreichbar (Laufwerk/Netz weg). Nicht lesbare Unterordner fehlen im Ergebnis.
    /// </summary>
    public IReadOnlyList<WatchSource>? Scan()
    {
        if (!Directory.Exists(Root)) return null;

        var dirs = Enumerable.Range(1, AppSettings.MaxOutputs)
            .Select(n => (Output: n, Dir: DisplayDir(Root, n)))
            .Where(x => Directory.Exists(x.Dir)).ToList();
        if (dirs.Count == 0) dirs.Add((1, Root));

        var seen = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        var result = new List<WatchSource>();
        foreach (var (output, dir) in dirs)
        {
            try { result.Add(new WatchSource(output, dir, ReadDir(dir, seen))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nächster Durchlauf */ }
        }
        _last = seen;

        // Laufwerk während des Einlesens verschwunden: Ergebnis wäre unvollständig
        return Directory.Exists(Root) ? result : null;
    }

    private List<WatchFile> ReadDir(string dir, Dictionary<string, FileStamp> seen)
    {
        var files = new List<WatchFile>();
        foreach (var path in Directory.GetFiles(dir))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith('.') || !_isMedia(path)) continue;   // "._film.mp4" legt macOS an

            FileStamp? stamp;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;                          // gerade gelöscht
                if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                stamp = new FileStamp(info.Length, info.LastWriteTimeUtc);
            }
            catch (FileNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stamp = null; }

            bool stable = stamp != null && stamp.Size > 0 && _last.TryGetValue(path, out var before) && before == stamp;
            if (stamp != null) seen[path] = stamp;
            files.Add(new WatchFile(path, stamp, stable));
        }
        return files.OrderBy(f => Path.GetFileName(f.Path), NaturalNameComparer.Instance).ToList();
    }

    /// <summary>false, solange ein anderes Programm in die Datei schreibt (Kopiervorgang läuft noch).</summary>
    public static bool IsComplete(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return f.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
