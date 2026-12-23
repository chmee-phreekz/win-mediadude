using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MediaPlayerRegie.Engine;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie;

// TCP-API: Präfix OUT0 richtet einen Befehl an alle aktiven Outputs
public sealed partial class MainWindow
{
    /// <summary>
    /// Jeder Output führt den Befehl mit seiner eigenen Liste aus; Start, Pause und Fortsetzen geschehen gemeinsam.
    /// Abfragen liefern "&lt;Output&gt;;..." je Output, getrennt durch "||" wie bei LIST. Befehle antworten wie sonst;
    /// Outputs, die nicht konnten, hängen als "||&lt;Output&gt;;ERR ..." an.
    /// </summary>
    private string ExecuteApiAll(string[] parts)
    {
        string cmd = parts[0].ToUpperInvariant();
        string arg = parts.Length > 1 ? parts[1].ToUpperInvariant() : "";

        switch (cmd)
        {
            case "PLAY" when arg == "": return PlayAll("PLAY", null);
            case "PLAY" when arg == "NEXT": return AdvanceAll("PLAY NEXT", +1);
            case "PLAY" when arg is "PREV" or "PREVIOUS" or "BACK": return AdvanceAll("PLAY PREV", -1);
            case "PLAY":
                return int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? PlayAll("PLAY " + n, n) : "ERR argument";
            case "NEXT": return AdvanceAll("NEXT", +1);
            case "PREV" or "PREVIOUS": return AdvanceAll("PREV", -1);

            case "PAUSE":
                PauseAll(arg);
                return "OK PAUSE";

            case "STATUS": return QueryAll(parts, "OK STATUS ", ' ');
            case "POLL" or "TIME": return QueryAll(parts, "OK POLL ", ';');

            default:   // STOP und Unbekanntes: Antwort ist bei allen gleich
                return _channels.Select(ch => For(ch, () => ExecuteApiCommand(parts))).ToList()[0];
        }
    }

    private string QueryAll(string[] parts, string head, char separator) =>
        head + string.Join("||", _channels.Select(ch => $"{ch.Number}{separator}{For(ch, () => ExecuteApiCommand(parts))[head.Length..]}"));

    /// <param name="number">Nummer in der Liste; null = pausierte Outputs fortsetzen, sonst gewähltes (bzw. erstes) Medium.</param>
    private string PlayAll(string reply, int? number)
    {
        var errors = new List<string>();
        var starts = new List<(OutputChannel, MediaItem)>();
        var resume = new List<OutputChannel>();
        foreach (var ch in _channels)
        {
            if (number == null && ch.Engine?.State == PlayState.Paused) resume.Add(ch);
            else if (number is { } n && (n < 1 || n > ch.Items.Count)) errors.Add($"{ch.Number};ERR index {n} (1-{ch.Items.Count})");
            else if (ch.Items.Count == 0) errors.Add($"{ch.Number};ERR list empty");
            else starts.Add((ch, number is { } i ? ch.Items[i - 1] : ch.Selected ?? ch.Items[0]));
        }
        TogglePauseTogether(resume, pause: false);
        StartAll(starts, errors);
        return Reply(reply, errors);
    }

    /// <summary>Am Ende seiner Liste bleibt ein Output stehen, wie beim einzelnen Befehl.</summary>
    private string AdvanceAll(string reply, int delta)
    {
        var errors = new List<string>();
        var starts = new List<(OutputChannel, MediaItem)>();
        foreach (var ch in _channels)
            if (For(ch, () => AdvanceTarget(delta)) is { } it) starts.Add((ch, it));
        StartAll(starts, errors);
        return Reply(reply, errors);
    }

    private string Reply(string reply, List<string> errors) =>
        (errors.Count == _channels.Count ? "ERR " : $"OK {reply}{(errors.Count > 0 ? "||" : "")}") + string.Join("||", errors);

    private void StartAll(List<(OutputChannel Channel, MediaItem Item)> wanted, List<string> errors)
    {
        var starts = new List<(OutputChannel Channel, MediaItem Item)>();
        foreach (var (ch, it) in wanted)
        {
            bool ok = For(ch, () =>
            {
                if (!ReferenceEquals(ch.Selected, it)) Select(it);
                return ch.Engine != null && CanPlay(it);
            });
            if (ok) starts.Add((ch, it));
            else errors.Add($"{ch.Number};ERR file not available");
        }
        if (starts.Count > 0) _ = StartTogether(starts);
    }

    /// <summary>Läuft nach der API-Antwort weiter, denn der gemeinsame Start wartet, bis alle Outputs bereit sind.</summary>
    private async Task StartTogether(List<(OutputChannel Channel, MediaItem Item)> starts)
    {
        try
        {
            await PlaybackEngine.PlayTogether(starts.Select(s => (s.Channel.Engine!, s.Item)).ToList(), TimeSpan.FromSeconds(3), allOrNone: false);
            if (_closed) return;
            foreach (var (ch, it) in starts)
                if (ReferenceEquals(ch.Engine?.Current, it))
                    For(ch, () => { PrerollAfter(it); return true; });
        }
        catch (Exception ex) { AppPaths.Log("OUT0-Start: " + ex); }
    }

    /// <summary>Umschalten gilt für alle gemeinsam: Läuft noch ein Output, pausieren alle, sonst laufen alle weiter.</summary>
    private void PauseAll(string arg)
    {
        bool toggle = !(arg is "ON" or "1" or "OFF" or "0");
        bool pause = toggle ? _channels.Any(c => c.Engine?.State == PlayState.Playing) : arg is "ON" or "1";
        TogglePauseTogether(_channels, pause);
        // Am Ende stehende Medien startet das Umschalten neu, wie beim einzelnen Befehl
        if (toggle && !pause)
            foreach (var ch in _channels.Where(c => c.Engine?.State == PlayState.Held)) ch.Engine!.TogglePause();
    }

    private static void TogglePauseTogether(IEnumerable<OutputChannel> channels, bool pause)
    {
        var from = pause ? PlayState.Playing : PlayState.Paused;
        var engines = channels.Select(c => c.Engine).OfType<PlaybackEngine>().Where(e => e.State == from).ToList();
        foreach (var e in engines) e.SendPause(pause);
        foreach (var e in engines) e.TogglePause();
    }
}
