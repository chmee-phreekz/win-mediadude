using System;
using System.Collections.Generic;
using System.Globalization;

namespace MediaPlayerRegie.Models;

/// <summary>Alphanumerische Sortierung von Dateinamen wie im Explorer: "2.mp4" vor "10.mp4", Groß/Klein egal.</summary>
internal sealed class NaturalNameComparer : IComparer<string>
{
    public static readonly NaturalNameComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        a ??= ""; b ??= "";
        // Erst ohne Endung vergleichen, sonst stünde "Film 1.mp4" vor "Film.mp4"
        int c = CompareParts(System.IO.Path.GetFileNameWithoutExtension(a), System.IO.Path.GetFileNameWithoutExtension(b));
        if (c == 0) c = CompareParts(System.IO.Path.GetExtension(a), System.IO.Path.GetExtension(b));
        return c != 0 ? c : string.CompareOrdinal(a, b);
    }

    private static int CompareParts(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            bool da = char.IsAsciiDigit(a[i]), db = char.IsAsciiDigit(b[j]);
            if (da != db) return da ? -1 : 1;

            string pa = Next(a, ref i, da), pb = Next(b, ref j, db);
            int c;
            if (da)
            {
                pa = pa.TrimStart('0'); pb = pb.TrimStart('0');
                c = pa.Length != pb.Length ? pa.Length.CompareTo(pb.Length) : string.CompareOrdinal(pa, pb);
            }
            else c = CultureInfo.InvariantCulture.CompareInfo.Compare(pa, pb, CompareOptions.IgnoreCase);
            if (c != 0) return c;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static string Next(string s, ref int pos, bool digits)
    {
        int start = pos;
        while (pos < s.Length && char.IsAsciiDigit(s[pos]) == digits) pos++;
        return s[start..pos];
    }
}
