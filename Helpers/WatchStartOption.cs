using System;
using System.Collections.Generic;
using System.Linq;

namespace AvMultiCue.Helpers;

/// <summary>
/// Startparameter <c>--watchfolder [Pfad] enable|disable</c>. Ohne Pfad gilt der gespeicherte Ordner.
/// <c>Enable</c> ist null, wenn enable oder disable fehlt.
/// </summary>
internal sealed record WatchStartOption(string Folder, bool? Enable)
{
    public const string Name = "--watchfolder";

    /// <summary>null, wenn der Parameter nicht angegeben ist.</summary>
    public static WatchStartOption? Parse(IEnumerable<string> args)
    {
        List<string>? values = null;
        foreach (var arg in args.SelectMany(Unfold))
        {
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (values != null) break;
                if (arg.Equals(Name, StringComparison.OrdinalIgnoreCase)) values = new();
                continue;
            }
            values?.Add(arg);
        }
        if (values == null) return null;

        bool? enable = null;
        if (values.Count > 0)
        {
            var last = values[^1];
            if (last.Equals("enable", StringComparison.OrdinalIgnoreCase)) enable = true;
            else if (last.Equals("disable", StringComparison.OrdinalIgnoreCase)) enable = false;
            if (enable != null) values.RemoveAt(values.Count - 1);
        }
        // Zusammengesetzt, damit auch ein Pfad mit Leerzeichen ohne Anführungszeichen ankommt
        return new WatchStartOption(string.Join(' ', values), enable);
    }

    /// <summary>Aus <c>"D:\Medien\" enable</c> macht Windows einen einzigen Wert: <c>D:\Medien" enable</c>. Das wieder trennen.</summary>
    private static IEnumerable<string> Unfold(string arg)
    {
        int quote = arg.IndexOf('"');
        return quote < 0
            ? new[] { arg }
            : arg[(quote + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Prepend(arg[..quote] + "\\");
    }
}
