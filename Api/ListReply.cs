using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie.Api;

/// <summary>
/// Antwort auf LIST: "OK LIST &lt;Output&gt;;&lt;Anzahl&gt;|&lt;Datei&gt;;&lt;Länge&gt;;&lt;Modus&gt;|...", mehrere Outputs durch "||" getrennt.
/// '|' ist in Windows-Dateinamen verboten und trennt daher eindeutig; ';' kann im Dateinamen vorkommen.
/// </summary>
internal static class ListReply
{
    /// <param name="prefixOutput">Output aus dem Präfix (OUT2 LIST), 0 = ohne Präfix.</param>
    /// <param name="args">Alles nach LIST: leer, "ALL", "2", "OUT2" oder "OUT 2".</param>
    public static string Build(IReadOnlyList<(int Number, IReadOnlyList<MediaItem> Items)> outputs, int prefixOutput, string[] args)
    {
        if (outputs.Count == 0) return "ERR no output";

        int nr = prefixOutput;
        var arg = string.Concat(args).ToUpperInvariant();
        if (arg != "")
        {
            if (prefixOutput != 0) return "ERR argument";
            if (arg != "ALL")
            {
                var digits = arg.StartsWith("OUTPUT", StringComparison.Ordinal) ? arg[6..]
                    : arg.StartsWith("OUT", StringComparison.Ordinal) ? arg[3..]
                    : arg.StartsWith("O", StringComparison.Ordinal) ? arg[1..] : arg;
                if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out nr)) return "ERR argument";
                if (nr == 0) return "ERR unknown output 0";
            }
        }

        var selected = nr == 0 ? outputs : outputs.Where(o => o.Number == nr).ToList();
        if (selected.Count == 0) return $"ERR unknown output {nr}";
        return "OK LIST " + string.Join("||", selected.Select(o =>
            string.Join("|", o.Items.Select(Entry).Prepend($"{o.Number};{o.Items.Count}"))));
    }

    private static string Entry(MediaItem it) =>
        $"{it.Name};{it.DurationText};{(it.Mode == LoopMode.Loop ? "LOOP" : "ONCE")}";
}
