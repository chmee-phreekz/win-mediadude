using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AvMultiCue.Helpers;
using AvMultiCue.Models;
using AvMultiCue.Mpv;
using AvMultiCue.Native;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AvMultiCue.Engine;

/// <summary>
/// Steuert zwei mpv-Instanzen:
///  - "Ausgabe": Vollbild auf dem Ausgabe-Display, mit Ton, Hardware-Dekodierung.
///  - "Vorschau": stumm im kleinen Fenster der Bedienoberfläche, per Geschwindigkeitskorrektur zur Ausgabe synchron gehalten.
/// Alles läuft auf dem UI-Thread; ein Timer (40 ms) pollt Position/Ende.
/// </summary>
internal sealed class PlaybackEngine : IDisposable
{
    private readonly AppSettings _settings;
    private readonly OutputConfig _cfg;
    private readonly int _number;
    private OutputWindow? _form;
    private ScreenInfo? _screen;
    private readonly DispatcherQueue? _dispatcher = DispatcherQueue.GetForCurrentThread();
    private MpvPlayer? _out;    // Player des aktiven (vorderen) Decks
    private MpvPlayer? _prev;   // Program-Monitor (stumme Spiegelung der Ausgabe)
    private MpvPlayer? _cue;    // Preview-Monitor (gewähltes Medium, zum Einrichten von Start/Ende)
    private readonly DispatcherTimer _timer;

    private bool _useVolumeGain = true;
    private Deck[] _decks = Array.Empty<Deck>();
    private Deck? _live;
    private Deck? _pendingTake;
    private object? _together;                   // gemeinsamer Start, der das Standby-Deck gerade vorbereitet
    private DateTime _lastEnd = DateTime.MinValue;
    private DateTime _lastSync = DateTime.MinValue;
    private double _prevSpeed = 1.0;
    private readonly Stopwatch _imgSw = new();   // Zeitablauf für Standbilder
    private double _imgBase;
    private bool _swapPending;                   // Standby hält das laufende Medium mit geänderten Loop-Einstellungen bereit
    private MediaItem? _afterSwap;               // vorgeladenes Medium, das dafür aus dem Standby weichen musste
    private readonly HashSet<string> _loopDataRequested = new(StringComparer.OrdinalIgnoreCase);
    private bool _reloadOnResume;                // Datei wurde ersetzt, während der Loop pausiert war
    private MediaItem? _next;                    // "Am Ende: Next": Medium, das auf das laufende folgt
    private readonly List<MediaItem> _nextFailed = new();   // ließ sich als Nachfolger nicht laden und wird übersprungen
    private DateTime _lastNextCheck = DateTime.MinValue;

    /// <summary>Ein Ausgabe-Deck: eigener mpv-Player + eigenes Panel im Ausgabefenster.</summary>
    private sealed class Deck
    {
        public int Index;
        public MpvPlayer Player = null!;
        public MediaItem? Item;
        public string? Key;
        public bool Loaded;
        public bool FrameReady;                    // geladen, und das erste Bild steht
        public DateTime LoadedAt = DateTime.MinValue;
        public SeamlessLoop? Loop;                 // null = Datei direkt geladen
        public bool Removed;                       // Datei fehlt: Das Deck zeigt stattdessen das Ersatzbild
        public double FirstFrame => Loop != null || Removed ? 0 : Item?.StartSec ?? 0;   // Startpunkt in der Zeit von mpv
        public int? LastPass;                      // Loop wurde auf "einmal" gestellt: nach diesem Durchlauf ist Schluss
    }

    private Deck? Standby => _live != null && _decks.Length == 2 ? _decks[1 - _live.Index] : null;

    /// <summary>Ersatzbild "File removed", liegt neben der EXE.</summary>
    private static string RemovedImage => Path.Combine(AppContext.BaseDirectory, "Assets", "File-removed.png");
    /// <summary>So lange steht das Ersatzbild, dann gilt die Einstellung "Am Ende" des Mediums. Im Loop bleibt es stehen.</summary>
    public const double RemovedSeconds = 5;

    /// <summary>true, wenn das Deck dieses Medium mit den aktuellen Einstellungen enthält und die Datei seither weder verschwunden noch zurückgekehrt ist.</summary>
    private static bool Holds(Deck d, MediaItem it) =>
        ReferenceEquals(d.Item, it) && d.Key == KeyOf(it) && d.Removed == !File.Exists(it.Path);

    private static string KeyOf(MediaItem it) =>
        FormattableString.Invariant($"{it.Path}|{it.StartSec:F4}|{it.EndEff:F4}|{(int)it.Mode}|{it.IsImage}") +
        (it.Mode == LoopMode.Loop ? FormattableString.Invariant($"|{it.FileStart}|{it.VideoEnd}") : "");

    public MediaItem? Current { get; private set; }
    public PlayState State { get; private set; } = PlayState.None;
    public double PositionSec { get; private set; }
    /// <summary>Auf der Ausgabe steht das Ersatzbild, weil die Datei des laufenden Mediums fehlt.</summary>
    public bool ShowsRemoved => Current != null && _live is { Removed: true };
    /// <summary>Beginn und Ende des laufenden Mediums; das Ersatzbild hat eigene Zeiten.</summary>
    public double CurrentStart => ShowsRemoved ? 0 : Current?.StartSec ?? 0;
    public double CurrentEnd => ShowsRemoved ? RemovedSeconds : Current?.EndEff ?? 0;
    public bool OutputVisible => _form is { Visible: true };

    // Preview (Cue)
    public MediaItem? CueItem { get; private set; }
    public double CuePositionSec { get; private set; }
    public bool CuePlaying { get; private set; }

    /// <summary>Liefert das nächste abspielbare Medium der Liste (nach dem letzten wieder das erste); null = keines.</summary>
    public Func<MediaItem, MediaItem?>? NextOf { get; set; }

    public event Action? Ticked;
    public event Action? StateChanged;
    public event Action<string>? Failed;

    public PlaybackEngine(AppSettings settings, OutputConfig cfg, int outputNumber, IntPtr programMonitorHandle, IntPtr cueHandle)
    {
        _settings = settings;
        _cfg = cfg;
        _number = outputNumber;

        _screen = ResolveScreen(cfg.Screen, outputNumber);
        _form = new OutputWindow(_screen, outputNumber);
        var handleA = _form.DeckA;
        var handleB = _form.DeckB;

        _decks = new[] { MakeDeck(0, handleA), MakeDeck(1, handleB) };
        _live = _decks[0];
        _out = _live.Player;
        _form.ShowDeck(0);

        _prev = CreatePlayer(programMonitorHandle, withAudio: false);
        _cue = CreatePlayer(cueHandle, withAudio: false);
        _prev.FileLoaded += () => { if (Current != null && _prev != null && _live != null) ApplyLoop(_prev, Current, _live); };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    // ------------------------------------------------------------------ Screens

    /// <summary>null = Testfenster.</summary>
    /// <summary>Display 1 = Hauptdisplay mit der App-Oberfläche; Outputs laufen auf den übrigen Displays.</summary>
    public static ScreenInfo? ResolveScreen(string setting, int outputNumber = 1)
    {
        var screens = Win32.GetScreens();
        if (setting == "WINDOW") return null;
        if (!string.IsNullOrEmpty(setting))
        {
            var m = screens.FirstOrDefault(s => s.DeviceName == setting);
            if (m != null) return m;
        }
        // automatisch: Output n bekommt das n-te Display neben dem Hauptdisplay (sonst Testfenster)
        var others = screens.Where(s => !s.IsPrimary).OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
        return outputNumber >= 1 && outputNumber <= others.Count ? others[outputNumber - 1] : null;
    }

    // ------------------------------------------------------------------ Player-Erzeugung

    private MpvPlayer CreatePlayer(IntPtr wid, bool withAudio)
    {
        var p = new MpvPlayer();
        p.SetOption("wid", wid.ToInt64().ToString(CultureInfo.InvariantCulture));

        // Neutral & ohne Einblendungen
        p.SetOption("config", "no");
        p.SetOption("terminal", "no");
        p.SetOption("load-scripts", "no");
        p.SetOption("ytdl", "no");
        p.SetOption("osc", "no");
        p.SetOption("osd-level", "0");
        p.SetOption("osd-bar", "no");
        p.SetOption("input-default-bindings", "no");
        p.SetOption("input-vo-keyboard", "no");
        p.SetOption("input-cursor", "no");
        p.SetOption("cursor-autohide", "always");
        p.SetOption("sid", "no");
        p.SetOption("sub-auto", "no");
        p.SetOption("audio-display", "no");
        p.SetOption("msg-level", "all=warn");
        // Fester Titel für Fenster und Tonausgang: Sonst reicht mpv beim nahtlosen Loop die ganze Zeitleiste (über 1 MB) weiter
        p.SetOption("title", "av-multi-cue");

        // Schwarzes Bild im Leerlauf, Standbild am Ende
        p.SetOption("idle", "yes");
        p.SetOption("force-window", "yes");
        p.SetOption("keep-open", "yes");
        p.SetOption("keep-open-pause", "yes");
        p.SetOption("image-display-duration", "inf"); // Standbilder bleiben stehen; Dauer steuert die App
        p.SetOption("background-color", "#000000");
        p.SetOption("background", "#000000"); // ältere mpv-Versionen

        // Seitenverhältnis immer korrekt (Letterbox/Pillarbox), keine Verzerrung
        p.SetOption("keepaspect", "yes");
        p.SetOption("panscan", "0");
        p.SetOption("video-unscaled", "no");

        // Hardware-Beschleunigung, framegenaues Seeken
        p.SetOption("vo", "gpu");
        p.SetOption("hwdec", string.IsNullOrWhiteSpace(_settings.HwDec) ? "auto-safe" : _settings.HwDec);
        p.SetOption("hr-seek", "yes");
        p.SetOption("volume", "100");

        if (!withAudio)
        {
            p.SetOption("ao", "null");
            p.SetOption("aid", "no");
            p.SetOption("mute", "yes");
        }
        else
        {
            p.SetOption("audio-client-name", "av-multi-cue");
            if (!string.IsNullOrWhiteSpace(_cfg.AudioDevice))
                p.SetOption("audio-device", _cfg.AudioDevice); // z. B. HDMI-Endpunkt dieses Displays
        }

        p.Initialize();
        return p;
    }

    private Deck MakeDeck(int index, IntPtr handle)
    {
        var d = new Deck { Index = index, Player = CreatePlayer(handle, withAudio: true) };
        d.Player.FileLoaded += () => OnDeckLoaded(d);
        d.Player.FileEnded += (reason, error) => OnDeckFileEnded(d, reason, error);
        d.Player.PlaybackRestarted += () => d.FrameReady = d.Loaded;
        return d;
    }

    private void OnDeckLoaded(Deck d)
    {
        d.Loaded = true;
        d.LoadedAt = DateTime.UtcNow;
        if (d.Item != null) ApplyLoop(d.Player, d.Item, d); // A-B-Loop nach dem Laden (mpv setzt ihn ggf. zurück)
        if (ReferenceEquals(_pendingTake, d)) CompleteTake(d);
    }

    private void OnDeckFileEnded(Deck d, int reason, int error)
    {
        if (reason != 4) return; // 4 = Fehler beim Öffnen/Dekodieren
        string name = d.Item?.Name ?? "";
        bool wasLive = ReferenceEquals(d, _live) && Current != null;
        bool wasPending = ReferenceEquals(d, _pendingTake);

        // Datei ist weg: Ersatzbild statt Schwarz. Ist schon ein anderer Start unterwegs, löst der gleich ab
        if (!d.Removed && d.Item is { IsBusy: false } gone && !File.Exists(gone.Path))
        {
            if (!wasLive) LoadDeck(d, gone, paused: true);
            else if (_pendingTake == null && _together == null) Play(gone);
            return;
        }

        // Lässt sich der nahtlose Loop nicht öffnen, dieselbe Datei direkt laden (Loop mit Rücksprung)
        if (!wasLive && !d.Loaded && d.Loop != null && d.Item is { IsBusy: false } it)
        {
            AppPaths.Log($"Seamless loop not available, using seek loop: {it.Path} ({MpvPlayer.ErrorString(error)})");
            LoadDeck(d, it, paused: true, seamless: false);
            return;
        }

        bool wasNext = !wasLive && d.Item != null && ReferenceEquals(d.Item, _next);
        if (wasNext) _nextFailed.Add(d.Item!);   // OnTick bzw. HandleEnd nimmt das Medium danach

        d.Item = null; d.Key = null; d.Loaded = false;

        // Loop, dessen Datei gerade überschrieben wird: abwarten, FileReplaced startet die neue Fassung
        if (wasLive && Current is { IsBusy: true, Mode: LoopMode.Loop }) return;

        if (wasLive) StopCurrent();
        else if (wasPending) { _pendingTake = null; CancelSwap(); }
        else if (!wasNext) return; // Fehler beim Vorladen: stillschweigend verwerfen, der Start lädt neu und meldet dann

        Failed?.Invoke(Loc.T($"Playback failed: {name} ({MpvPlayer.ErrorString(error)})", $"Wiedergabe fehlgeschlagen: {name} ({MpvPlayer.ErrorString(error)})"));
    }

    // ------------------------------------------------------------------ A/B-Roll

    /// <summary>
    /// Lädt das Medium im Standby-Deck pausiert am Startframe vor (null = Standby leeren).
    /// Der spätere Start ist dann nur noch Entpausieren + Umschalten.
    /// </summary>
    public void Preroll(MediaItem? it)
    {
        var sb = Standby;
        if (sb == null || _pendingTake != null || _together != null) return;
        if (_swapPending) { _afterSwap = it; return; }   // Standby ist belegt, wird nach dem Wechsel nachgeholt

        if (it == null || ReferenceEquals(it, Current) || it.IsBusy)
        {
            ClearDeck(sb);
            return;
        }
        if (Holds(sb, it)) return; // bereits bereit

        LoadDeck(sb, it, paused: true);
    }

    private static void ClearDeck(Deck d)
    {
        if (d.Item == null) return;
        d.Player.Command("stop");
        d.Item = null; d.Key = null; d.Loaded = false;
    }

    private void LoadDeck(Deck d, MediaItem it, bool paused, bool seamless = true)
    {
        d.Player.DrainEvents();
        d.Item = it;
        d.Key = KeyOf(it);
        d.Loaded = false;
        d.FrameReady = false;
        d.LastPass = null;
        d.Removed = !File.Exists(it.Path);
        d.Loop = seamless && !d.Removed ? CreateLoop(it) : null;
        Configure(d.Player, it, d, withAudio: true, paused);
    }

    private SeamlessLoop? CreateLoop(MediaItem it)
    {
        if (!SeamlessLoop.Supports(it)) return null;
        if (it.FileStart == null)
        {
            RequestLoopData(it);   // Eintrag aus einer älteren Liste: bis dahin Loop mit Rücksprung
            return null;
        }
        return SeamlessLoop.Create(it);
    }

    /// <summary>Holt fehlende Loop-Daten im Hintergrund nach und stellt danach auf den nahtlosen Loop um.</summary>
    private void RequestLoopData(MediaItem it)
    {
        if (_dispatcher is not { } dq || !_loopDataRequested.Add(it.Path)) return;
        var stamp = it.Stamp;
        Task.Run(() =>
        {
            var data = MediaProbe.LoopData(it);
            dq.TryEnqueue(() =>
            {
                if (data == null || _form == null || it.FileStart != null || it.Stamp != stamp) return;
                (it.FileStart, it.VideoEnd) = data.Value;
                if (Standby is { } sb && ReferenceEquals(sb.Item, it) && !_swapPending) Preroll(it);
                if (ReferenceEquals(Current, it)) ApplyLoopLive(it);
            });
        });
    }

    /// <summary>Schaltet das Standby-Deck auf Sendung: Entpausieren, nach vorn, altes Deck leeren.</summary>
    /// <param name="running">true = gemeinsamer Start: Das Deck läuft bereits und ist sichtbar.</param>
    private void CompleteTake(Deck d, bool running = false)
    {
        _pendingTake = null;
        var item = d.Item;
        if (item == null) return;

        var old = _live;
        var pl = d.Player;

        if (!running)
        {
            // Pegel/Mute/Loop könnten sich seit dem Vorladen geändert haben
            if (!item.IsImage)
            {
                ApplyVolume(pl, item.VolumeDb);
                pl.SetProperty("mute", item.Muted ? "yes" : "no");
            }
            ApplyLoop(pl, item, d);
            pl.SetProperty("pause", "no");
            _form?.ShowDeck(d.Index);
        }
        d.LoadedAt = DateTime.UtcNow;

        if (Current != null && !ReferenceEquals(Current, item)) Current.State = PlayState.None;
        _live = d;
        _out = pl;
        _reloadOnResume = false;
        ForgetNext();
        Current = item;
        PositionSec = CurrentStart;
        _lastEnd = DateTime.MinValue;
        _prevSpeed = 1.0;
        _imgBase = CurrentStart;
        _imgSw.Restart();

        if (_prev != null)
        {
            _prev.DrainEvents();
            Configure(_prev, item, d, withAudio: false, paused: false);
        }

        if (old != null && !ReferenceEquals(old, d))
        {
            old.Player.Command("stop"); // altes Deck wird schwarz und ist wieder Standby
            old.Item = null; old.Key = null; old.Loaded = false;
        }

        SetState(PlayState.Playing);

        bool swapped = _swapPending;
        var next = _afterSwap;
        _swapPending = false;
        _afterSwap = null;
        if (swapped && next != null) Preroll(next);
    }

    // ------------------------------------------------------------------ Steuerung

    /// <summary>Spielt das Medium über das Standby-Deck ab (vorgeladen = sofort, sonst nach dem Laden).</summary>
    public bool Play(MediaItem item)
    {
        var sb = Standby;
        if (sb == null || _prev == null) return false;
        CancelTogether();
        if (!ReferenceEquals(item, Current)) { _swapPending = false; _afterSwap = null; }

        sb.Player.DrainEvents();
        if (!Holds(sb, item))
            LoadDeck(sb, item, paused: true);

        _pendingTake = sb;
        if (sb.Loaded) CompleteTake(sb);
        return true;
    }

    // ------------------------------------------------------------------ Gemeinsamer Start mehrerer Outputs

    /// <summary>
    /// Startet auf jedem Output sein Medium, und zwar auf allen möglichst gleichzeitig: Erst laden alle pausiert vor,
    /// dann laufen sie kurz stumm und verdeckt an, und wenn überall wieder das erste Bild steht, starten sie zusammen.
    /// Der Anlauf weckt die Tongeräte: Ein ruhendes Gerät beginnt sonst deutlich später als die anderen, und das Bild
    /// folgt dem Ton. Bis zum Start bleibt die laufende Wiedergabe unberührt.
    /// </summary>
    /// <param name="timeout">Höchstdauer je Schritt (Laden, Anlaufen, Zurückspringen).</param>
    /// <param name="allOrNone">true = wird ein Output nicht bereit, startet keiner (Ergebnis false).
    /// false = die übrigen starten gemeinsam, und dieser Output startet für sich, sobald er kann.</param>
    public static async Task<bool> PlayTogether(IReadOnlyList<(PlaybackEngine Engine, MediaItem Item)> starts, TimeSpan timeout, bool allOrNone = true)
    {
        var token = new object();
        var group = starts.ToList();
        foreach (var (engine, item) in group) engine.PrepareTogether(item, token);

        // Ein späterer Befehl (Start, Stop) nimmt dem Output das Kennzeichen weg und hat damit Vorrang
        bool Mine(PlaybackEngine e) => ReferenceEquals(e._together, token);

        async Task<bool> All(Func<Deck, bool> reached)
        {
            var wait = Stopwatch.StartNew();
            while (true)
            {
                bool late = wait.Elapsed > timeout;
                var lost = group.Where(s => !Mine(s.Engine) || !ReferenceEquals(s.Engine.Standby?.Item, s.Item)
                                            || (late && !reached(s.Engine.Standby!))).ToList();
                if (lost.Count > 0 && allOrNone) return false;
                foreach (var s in lost)
                {
                    group.Remove(s);
                    if (!Mine(s.Engine)) continue;
                    s.Engine.CancelTogether();
                    if (!s.Item.IsBusy) s.Engine.Play(s.Item);   // meldet auch Ladefehler
                }
                if (group.Count == 0) return false;
                if (group.All(s => reached(s.Engine.Standby!))) return true;
                await Task.Delay(20);
            }
        }

        // Standbilder haben keine laufende Zeit und keinen Ton, sie brauchen keinen Anlauf
        static bool Runs(Deck d) => d is { Item.IsImage: false, Removed: false };
        static double RunUp(Deck d) => Math.Min(0.2, (d.Item!.EndEff - d.Item.StartSec) / 2);

        bool ready = await All(d => d.FrameReady);
        if (ready)
        {
            var decks = group.Select(s => s.Engine.Standby!).Where(Runs).ToList();
            foreach (var d in decks) d.Player.SetProperty("mute", "yes");
            foreach (var d in decks) d.Player.SetProperty("pause", "no");
            ready = await All(d => !Runs(d) || d.Player.GetDouble("time-pos") - d.FirstFrame > RunUp(d));
        }
        if (ready)
        {
            foreach (var d in group.Select(s => s.Engine.Standby!).Where(Runs))
            {
                d.Player.SetProperty("pause", "yes");
                d.Player.DrainEvents();
                d.FrameReady = false;
                d.Player.Command("seek", MpvPlayer.Num(d.FirstFrame), "absolute+exact");
                d.Player.SetProperty("mute", d.Item!.Muted ? "yes" : "no");
            }
            ready = await All(d => d.FrameReady);
        }
        if (!ready)
        {
            foreach (var (engine, _) in group)
                if (Mine(engine)) engine.CancelTogether();
            return false;
        }

        // Nur das Entpausieren zählt. Es wartet nicht auf mpv, damit ein Output den nächsten nicht aufhält;
        // alles Übrige (Program-Monitor laden, altes Deck leeren) kommt erst danach.
        var takes = group.Select(s => (s.Engine, Deck: s.Engine.Standby!)).ToList();
        foreach (var (_, d) in takes) d.Player.CommandAsync("set", "pause", "no");
        foreach (var (engine, d) in takes) engine._form?.ShowDeck(d.Index);
        foreach (var (engine, d) in takes)
        {
            engine._together = null;
            engine.CompleteTake(d, running: true);
        }
        return true;
    }

    /// <summary>Medium, das gerade für einen gemeinsamen Start vorbereitet wird.</summary>
    public MediaItem? Upcoming => _together != null ? Standby?.Item : null;

    private void PrepareTogether(MediaItem item, object token)
    {
        if (Standby is not { } sb) return;
        CancelTogether();
        _together = token;
        _pendingTake = null;
        _swapPending = false;
        _afterSwap = null;
        if (Holds(sb, item))
        {
            // Schon vorgeladen; nur der Pegel kann sich seither geändert haben
            if (!item.IsImage) ApplyVolume(sb.Player, item.VolumeDb);
            return;
        }
        LoadDeck(sb, item, paused: true);
    }

    /// <summary>Bricht einen vorbereiteten gemeinsamen Start auf diesem Output ab. Das Deck kann schon angelaufen sein, daher leeren.</summary>
    private void CancelTogether()
    {
        if (_together == null) return;
        _together = null;
        if (Standby is { } sb) ClearDeck(sb);
    }

    /// <summary>
    /// Schickt Pause oder Fortsetzen ohne zu warten an die Ausgabe, damit mehrere Outputs gleichzeitig reagieren.
    /// Den Zustand führt danach <see cref="TogglePause"/> nach.
    /// </summary>
    public void SendPause(bool pause)
    {
        if (State == (pause ? PlayState.Playing : PlayState.Paused) && !_reloadOnResume)
            _out?.CommandAsync("set", "pause", pause ? "yes" : "no");
    }

    private void Configure(MpvPlayer p, MediaItem it, Deck deck, bool withAudio, bool paused)
    {
        p.SetProperty("pause", paused ? "yes" : "no");
        p.SetProperty("speed", "1");
        bool img = it.IsImage || deck.Removed;
        var seamless = deck.Loop;
        p.SetProperty("start", !img && seamless == null && it.StartSec > 0.0005 ? MpvPlayer.Num(it.StartSec) : "0");
        ConfigureDecoder(p, lookahead: seamless != null && it.HasVideo, withAudio ? "512MiB" : "128MiB");

        bool trimmedEnd = !img && it.EndEff < it.Duration - 0.5 / it.FpsSafe;
        // Im Loop übernimmt der A-B-Loop das Ende (sonst würde mpv an der Endzeit nicht zurückspringen).
        bool loop = !img && it.Mode == LoopMode.Loop;
        p.SetProperty("end", trimmedEnd && !loop ? MpvPlayer.Num(it.EndEff) : "none");
        ApplyLoop(p, it, deck);
        if (withAudio && !img)
        {
            ApplyVolume(p, it.VolumeDb);
            p.SetProperty("mute", it.Muted ? "yes" : "no");
        }

        p.Command("loadfile", deck.Removed ? RemovedImage : seamless?.Url ?? it.Path, "replace");
    }

    /// <summary>
    /// Der nahtlose Loop dekodiert auf Vorrat: Beginnt der Abschnitt nicht auf einem Keyframe, muss mpv an der
    /// Loop-Stelle erst ab dem Keyframe davor dekodieren, und der Vorrat überbrückt das. Hardware-Frames im Grafikspeicher
    /// sind knapp und vertragen keinen Vorrat, deshalb dekodiert die Hardware dann mit Kopie in den Hauptspeicher.
    /// </summary>
    private void ConfigureDecoder(MpvPlayer p, bool lookahead, string maxBytes)
    {
        string hw = string.IsNullOrWhiteSpace(_settings.HwDec) ? "auto-safe" : _settings.HwDec;
        if (lookahead) hw = CopyVariant(hw);
        if (!p.SetProperty("hwdec", hw) && lookahead) p.SetProperty("hwdec", "auto-copy"); // ältere mpv-Versionen
        p.SetProperty("vd-queue-enable", lookahead ? "yes" : "no");
        p.SetProperty("vd-queue-max-secs", "1");
        p.SetProperty("vd-queue-max-samples", "64");
        p.SetProperty("vd-queue-max-bytes", maxBytes);
    }

    private static string CopyVariant(string hwdec) => hwdec switch
    {
        "no" => "no",
        "auto" or "yes" => "auto-copy",
        "auto-safe" => "auto-copy-safe",
        _ => hwdec.Contains("-copy", StringComparison.Ordinal) ? hwdec : hwdec + "-copy"
    };

    /// <summary>
    /// Nahtloser Loop: Die Zeitleiste enthält die Wiederholungen schon, hier wird nur ihr Ende gesetzt.
    /// Sonst A-B-Loop innerhalb von Start..Ende (A = Start, B = Ende bzw. Dateiende) plus loop-file als Rückfall.
    /// </summary>
    private static void ApplyLoop(MpvPlayer p, MediaItem it, Deck deck)
    {
        bool loop = !it.IsImage && !deck.Removed && it.Mode == LoopMode.Loop;
        if (deck.Loop is { } seamless)
        {
            p.SetProperty("ab-loop-a", "no");
            p.SetProperty("ab-loop-b", "no");
            p.SetProperty("end", deck.LastPass is { } last ? MpvPlayer.Num(seamless.EndOf(last)) : "none");
            p.SetProperty("loop-file", deck.LastPass == null ? "inf" : "no");
            return;
        }

        bool trimmedEnd = it.EndEff < it.Duration - 0.5 / it.FpsSafe;

        if (loop && (trimmedEnd || it.StartSec > 0.0005))
        {
            p.SetProperty("ab-loop-a", MpvPlayer.Num(it.StartSec));
            p.SetProperty("ab-loop-b", trimmedEnd ? MpvPlayer.Num(it.EndEff) : "no");
        }
        else
        {
            p.SetProperty("ab-loop-a", "no");
            p.SetProperty("ab-loop-b", "no");
        }
        p.SetProperty("loop-file", loop ? "inf" : "no");
    }

    private void ApplyVolume(MpvPlayer p, double db)
    {
        string v = MpvPlayer.Num(db);
        if (_useVolumeGain && p.SetProperty("volume-gain", v)) return;

        // Fallback für ältere mpv-Versionen ohne volume-gain
        _useVolumeGain = false;
        p.SetProperty("af", Math.Abs(db) < 0.01 ? "" : $"lavfi=[volume={v}dB]");
    }

    /// <summary>Pegel sofort ändern, wenn das Medium gerade läuft.</summary>
    public void ApplyVolumeLive(MediaItem item)
    {
        if (_out != null && ReferenceEquals(Current, item)) ApplyVolume(_out, item.VolumeDb);
    }

    /// <summary>Mute sofort ändern, wenn das Medium gerade läuft.</summary>
    public void ApplyMuteLive(MediaItem item)
    {
        if (_out != null && ReferenceEquals(Current, item)) _out.SetProperty("mute", item.Muted ? "yes" : "no");
    }

    /// <summary>
    /// Loop-Modus, Start oder Ende des laufenden Mediums wurden geändert. Der aktuelle Durchlauf läuft zu Ende;
    /// neue Loop-Einstellungen liegen dann im Standby-Deck bereit und werden dort übernommen (siehe HandleEnd).
    /// </summary>
    public void ApplyLoopLive(MediaItem item)
    {
        if (!ReferenceEquals(Current, item) || item.IsImage || _out == null || _live is not { Removed: false } live) return;

        bool loop = item.Mode == LoopMode.Loop;
        bool swap = loop && live.Key != KeyOf(item) && (live.Loop != null || SeamlessLoop.Supports(item));

        if (live.Loop is { } seamless)
            live.LastPass = loop && !swap ? null : live.LastPass ?? seamless.PassAt(_out.GetDouble("time-pos") ?? 0);

        if (swap && live.Loop == null)
        {
            SetBoth("ab-loop-a", "no");
            SetBoth("ab-loop-b", "no");
            SetBoth("loop-file", "no");
            bool trimmedEnd = item.EndEff < item.Duration - 0.5 / item.FpsSafe;
            SetBoth("end", trimmedEnd ? MpvPlayer.Num(item.EndEff) : "none");
        }
        else
        {
            ApplyLoop(_out, item, live);
            if (_prev != null) ApplyLoop(_prev, item, live);
        }

        if (swap) PrepareSwap(item);
        else CancelSwap();
    }

    private void PrepareSwap(MediaItem item)
    {
        if (Standby is not { } sb || _pendingTake != null || _together != null || item.IsBusy || !File.Exists(item.Path)) return;
        if (!_swapPending) _afterSwap = sb.Item;
        _swapPending = true;
        if (!Holds(sb, item)) LoadDeck(sb, item, paused: true);
    }

    private void CancelSwap()
    {
        if (!_swapPending) return;
        var next = _afterSwap;
        _swapPending = false;
        _afterSwap = null;
        Preroll(next);
    }

    public void TogglePause()
    {
        if (Current == null) return;
        switch (State)
        {
            case PlayState.Playing:
                _imgBase += _imgSw.Elapsed.TotalSeconds;
                _imgSw.Reset();
                SetBoth("pause", "yes");
                SetState(PlayState.Paused);
                break;
            case PlayState.Paused when _reloadOnResume:
                Restart(Current);
                break;
            case PlayState.Paused:
                _imgSw.Start();
                SetBoth("pause", "no");
                SetState(PlayState.Playing);
                break;
            case PlayState.Held:
                Restart(Current); // am Ende im Standbild: erneut von vorn
                break;
        }
    }

    /// <summary>Erneut von vorn. Wird die Datei gerade ersetzt, bleibt das stehende Bild; fehlt sie, erscheint das Ersatzbild.</summary>
    private void Restart(MediaItem it)
    {
        if (it.IsBusy) Failed?.Invoke(Loc.T("File is being replaced: ", "Datei wird gerade ersetzt: ") + it.Name);
        else Play(it);
    }

    public void Stop()
    {
        CancelTogether();
        StopCurrent();
    }

    /// <summary>Beendet nur das laufende Medium, etwa an seinem Ende; ein vorbereiteter gemeinsamer Start bleibt bestehen.</summary>
    private void StopCurrent()
    {
        _pendingTake = null;
        _reloadOnResume = false;
        ForgetNext();
        CancelSwap();
        _out?.Command("stop");
        if (_live != null) { _live.Item = null; _live.Key = null; _live.Loaded = false; }
        _prev?.Command("stop");
        _imgSw.Reset();
        _imgBase = 0;
        if (Current != null) Current.State = PlayState.None;
        Current = null;
        State = PlayState.None;
        PositionSec = 0;
        StateChanged?.Invoke();
        Ticked?.Invoke();
    }

    public void ToggleOutput()
    {
        if (_form == null) return;
        if (_form.Visible) _form.Hide();
        else _form.Show();
    }

    private void SetBoth(string name, string value)
    {
        _out?.SetProperty(name, value);
        _prev?.SetProperty(name, value);
    }

    private void SetState(PlayState s)
    {
        State = s;
        if (Current != null) Current.State = s;
        StateChanged?.Invoke();
    }

    // ------------------------------------------------------------------ Dateien, die sich im Betrieb ändern

    /// <summary>Verwirft Standby-Deck und Preview dieses Mediums. Die laufende Ausgabe bleibt unberührt.</summary>
    public void ReleaseFile(MediaItem it)
    {
        if (Standby is { } sb && ReferenceEquals(sb.Item, it))
        {
            if (ReferenceEquals(_pendingTake, sb)) _pendingTake = null;
            ClearDeck(sb);
        }
        if (ReferenceEquals(_afterSwap, it)) _afterSwap = null;
        if (_swapPending && ReferenceEquals(Current, it)) CancelSwap();
        if (ReferenceEquals(CueItem, it)) LoadCue(null);
    }

    /// <summary>
    /// Die Datei liegt in neuer Fassung vor. Ein laufender Loop wechselt sofort darauf, ein pausierter beim Fortsetzen.
    /// Einmal-Medien laufen zu Ende und nehmen die neue Fassung beim nächsten Start.
    /// </summary>
    public void FileReplaced(MediaItem it)
    {
        ReleaseFile(it);
        if (!ReferenceEquals(Current, it) || it.Mode != LoopMode.Loop) return;
        if (State == PlayState.Playing) Play(it);
        else if (State == PlayState.Paused) _reloadOnResume = true;
    }

    /// <summary>
    /// Die Datei wurde gelöscht. Vorgeladene Stände wechseln auf das Ersatzbild, ein gerade ladender Start läuft damit weiter.
    /// Die Ausgabe folgt mit <see cref="ShowRemoved"/>.
    /// </summary>
    public void FileRemoved(MediaItem it)
    {
        bool starting = _pendingTake != null && ReferenceEquals(_pendingTake.Item, it);
        bool ready = Standby is { } sb && ReferenceEquals(sb.Item, it) && !ReferenceEquals(Current, it);
        ReleaseFile(it);
        if (starting) Play(it);
        else if (ready) Preroll(it);
    }

    /// <summary>
    /// Tauscht das laufende Medium gegen das Ersatzbild, auch wenn mpv aus der offenen Datei noch weiterspielen könnte.
    /// Ein pausiertes behält sein Bild bis zum Fortsetzen, ein beendetes sein letztes. Darf wiederholt aufgerufen werden.
    /// </summary>
    /// <returns>true, wenn der Wechsel (oder ein anderer Start) unterwegs ist.</returns>
    public bool ShowRemoved(MediaItem it)
    {
        if (!ReferenceEquals(Current, it) || ShowsRemoved) return false;
        if (_pendingTake != null || _together != null) return true;
        if (State == PlayState.Paused) _reloadOnResume = true;
        if (State != PlayState.Playing || Standby is not { } sb || !File.Exists(RemovedImage)) return false;

        // Das vorgeladene Medium weicht und kommt nach dem Wechsel zurück
        if (!_swapPending) _afterSwap = sb.Item;
        _swapPending = true;
        return Play(it);
    }

    /// <summary>Die Datei ist unlesbar. Die Ausgabe läuft aus der geöffneten Datei weiter, solange das geht.</summary>
    public void FileLost(MediaItem it)
    {
        ReleaseFile(it);
        if (ReferenceEquals(Current, it) && (_live is not { Loaded: true } || _out?.GetBool("idle-active") == true)) StopCurrent();
    }

    // ------------------------------------------------------------------ Preview (Cue)

    /// <summary>Lädt das Medium pausiert am Startpunkt in den Preview-Monitor (null = leeren).</summary>
    public void LoadCue(MediaItem? it)
    {
        var c = _cue;
        if (c == null) return;

        bool removed = it is { IsBusy: false } && !File.Exists(it.Path);
        if (it == null || it.IsBusy || removed)
        {
            // Ohne CueItem bleibt die Bedienung der Preview gesperrt, auch wenn das Ersatzbild steht
            CueItem = null;
            CuePositionSec = 0;
            CuePlaying = false;
            if (removed)
            {
                c.SetProperty("start", "0");
                c.SetProperty("end", "none");
                c.Command("loadfile", RemovedImage, "replace");
            }
            else c.Command("stop");
            return;
        }

        CueItem = it;
        CuePositionSec = it.StartSec;
        CuePlaying = false;
        c.SetProperty("pause", "yes");
        c.SetProperty("speed", "1");
        c.SetProperty("loop-file", "no");
        c.SetProperty("end", "none");
        c.SetProperty("start", it.StartSec > 0.0005 ? MpvPlayer.Num(it.StartSec) : "0");
        c.Command("loadfile", it.Path, "replace");
    }

    public void CueTogglePlay()
    {
        var c = _cue;
        if (c == null || CueItem == null) return;
        bool paused = c.GetBool("pause") != false;
        if (paused)
        {
            if (c.GetBool("eof-reached") == true)
                c.Command("seek", MpvPlayer.Num(CueItem.StartSec), "absolute+exact");
            c.SetProperty("pause", "no");
        }
        else
        {
            c.SetProperty("pause", "yes");
        }
    }

    public void CueSeek(double seconds)
    {
        if (_cue == null || CueItem == null) return;
        _cue.Command("seek", MpvPlayer.Num(Math.Max(0, seconds)), "absolute+exact");
    }

    public void CueStep(bool forward)
    {
        if (_cue == null || CueItem == null) return;
        _cue.SetProperty("pause", "yes");
        _cue.Command(forward ? "frame-step" : "frame-back-step");
    }

    // ------------------------------------------------------------------ Timer

    private void OnTick()
    {
        if (_prev == null || _live == null) return;

        foreach (var d in _decks) d.Player.DrainEvents();   // kann CompleteTake auslösen
        _prev.DrainEvents();

        var o = _out; var p = _prev; var live = _live;
        if (o == null || live == null) return;

        var c = _cue;
        if (c != null)
        {
            c.DrainEvents();
            if (CueItem != null)
            {
                double? cp = c.GetDouble("time-pos");
                if (cp.HasValue) CuePositionSec = cp.Value;
                CuePlaying = c.GetBool("pause") == false && c.GetBool("eof-reached") != true;
            }
        }

        if (Current is { IsImage: true } || ShowsRemoved)
        {
            PositionSec = Math.Min(_imgBase + _imgSw.Elapsed.TotalSeconds, CurrentEnd);
            if (State == PlayState.Playing && PositionSec >= CurrentEnd - 0.001)
                HandleEnd(false);
        }
        else if (Current != null)
        {
            double? pos = o.GetDouble("time-pos");
            if (pos.HasValue)
                PositionSec = live.Loop is { } l ? l.ToSource(pos.Value, live.LastPass ?? l.PassAt(pos.Value)) : pos.Value;

            if (State == PlayState.Playing && live.Loaded &&
                (DateTime.UtcNow - live.LoadedAt).TotalMilliseconds > 400 &&
                (DateTime.UtcNow - _lastEnd).TotalMilliseconds > 500)
            {
                bool eof = o.GetBool("eof-reached") == true;
                bool idle = o.GetBool("idle-active") == true;
                if (eof || idle)
                {
                    _lastEnd = DateTime.UtcNow;
                    HandleEnd(idle);
                }
            }

            SyncPreview(pos);
        }

        PrepareNext();
        Ticked?.Invoke();
    }

    // ------------------------------------------------------------------ Am Ende: Next

    /// <summary>
    /// Hält kurz vor dem Ende das folgende Medium im Standby bereit, auch wenn dort inzwischen ein anderes liegt
    /// (Auswahl geändert) oder die Liste umsortiert wurde.
    /// </summary>
    private void PrepareNext()
    {
        if (Current is not { Mode: LoopMode.Once, EndAction: EndAction.Next } it || State != PlayState.Playing) return;
        if (_pendingTake != null || _together != null || CurrentEnd - PositionSec > 5) return;
        if ((DateTime.UtcNow - _lastNextCheck).TotalMilliseconds < 500) return;
        _lastNextCheck = DateTime.UtcNow;

        _next = FindNext(it);
        if (_next != null) Preroll(_next);
    }

    /// <summary>Schaltet am Ende auf das folgende Medium. Bis es bereit ist, bleibt das letzte Bild stehen.</summary>
    private void PlayNext(MediaItem it)
    {
        if (_pendingTake != null || _together != null) return;   // ein anderer Start ist schon unterwegs und löst ab

        _next = FindNext(it);
        if (_next is not { } next || !Play(next))
        {
            StopCurrent();
            Failed?.Invoke(Loc.T("No playable item follows.", "Kein abspielbares Medium folgt."));
            return;
        }
        if (ReferenceEquals(Current, next) && NextOf?.Invoke(next) is { } afterNext) Preroll(afterNext);
    }

    /// <summary>null, wenn nichts abspielbar ist oder schon alle Kandidaten gescheitert sind.</summary>
    private MediaItem? FindNext(MediaItem it)
    {
        var next = NextOf?.Invoke(_nextFailed.Count > 0 ? _nextFailed[^1] : it);
        return next != null && _nextFailed.Contains(next) ? null : next;
    }

    private void ForgetNext()
    {
        _next = null;
        _nextFailed.Clear();
        _lastNextCheck = DateTime.MinValue;
    }

    private void HandleEnd(bool idle)
    {
        var it = Current;
        if (it == null) return;

        // Zu früh zu Ende und die Datei nicht mehr erreichbar (z. B. Laufwerk abgezogen)
        if (!it.IsImage && !ShowsRemoved && !it.IsBusy && it.Mode == LoopMode.Once && PositionSec < it.EndEff - 1
            && !File.Exists(it.Path) && ShowRemoved(it)) return;

        if (it.Mode == LoopMode.Once && it.EndAction == EndAction.Next) { PlayNext(it); return; }

        if (it.IsImage || ShowsRemoved)
        {
            if (it.Mode == LoopMode.Loop) { _imgBase = CurrentStart; _imgSw.Restart(); }
            else if (it.EndAction == EndAction.Stop) StopCurrent();
            else { _imgSw.Reset(); _imgBase = CurrentEnd; SetState(PlayState.Held); }
            return;
        }

        if (it.Mode == LoopMode.Loop)
        {
            if (_together != null) return;   // wird gleich abgelöst; ein neuer Start hier bräche den gemeinsamen ab
            // Normalerweise loopt mpv selbst (Zeitleiste bzw. loop-file=inf). Das hier ist nur das Sicherheitsnetz.
            if (idle)
            {
                if (it.IsBusy) return;                       // FileReplaced startet die neue Fassung
                if (File.Exists(it.Path)) { Play(it); return; }
                if (ShowRemoved(it)) return;
                StopCurrent();
                Failed?.Invoke(Loc.T("File not found: ", "Datei nicht gefunden: ") + it.Name);
                return;
            }
            if (_live is { } live && live.Key != KeyOf(it) && !it.IsBusy && File.Exists(it.Path))
            {
                Play(it);   // Loop-Einstellungen wurden im Betrieb geändert, die neue Fassung liegt im Standby
                return;
            }
            if (_live is { LastPass: not null } ending)
            {
                ending.LastPass = null;
                if (_out != null) ApplyLoop(_out, it, ending);
                if (_prev != null) ApplyLoop(_prev, it, ending);
            }
            _out?.Command("seek", MpvPlayer.Num(_live?.Loop != null ? 0 : it.StartSec), "absolute+exact");
            SetBoth("pause", "no");
            return;
        }

        if (it.EndAction == EndAction.Stop)
        {
            StopCurrent(); // Ausgabe wird schwarz
        }
        else
        {
            SetBoth("pause", "yes"); // Standbild des letzten Frames
            SetState(PlayState.Held);
        }
    }

    // ------------------------------------------------------------------ Vorschau-Synchronisation

    private void SyncPreview(double? outPos)
    {
        var p = _prev;
        if (p == null || !outPos.HasValue) return;
        if ((DateTime.UtcNow - _lastSync).TotalMilliseconds < 100) return;
        _lastSync = DateTime.UtcNow;

        double? pp = p.GetDouble("time-pos");
        if (!pp.HasValue) return;

        double diff = outPos.Value - pp.Value;

        if (State != PlayState.Playing)
        {
            if (Math.Abs(diff) > 0.02)
                p.Command("seek", MpvPlayer.Num(outPos.Value), "absolute+exact");
            SetPrevSpeed(1.0);
            return;
        }

        if (Math.Abs(diff) > 0.6)
        {
            p.Command("seek", MpvPlayer.Num(outPos.Value), "absolute+exact");
            SetPrevSpeed(1.0);
        }
        else if (Math.Abs(diff) > 0.04)
        {
            SetPrevSpeed(1.0 + Math.Clamp(diff * 0.5, -0.1, 0.1));
        }
        else
        {
            SetPrevSpeed(1.0);
        }
    }

    private void SetPrevSpeed(double speed)
    {
        if (Math.Abs(speed - _prevSpeed) < 0.002) return;
        _prevSpeed = speed;
        _prev?.SetProperty("speed", MpvPlayer.Num(speed));
    }

    // ------------------------------------------------------------------ Aufräumen

    public void Dispose()
    {
        _timer.Stop();
        if (Current != null) Current.State = PlayState.None;
        Current = null;
        State = PlayState.None;

        var decks = _decks; var p = _prev; var c = _cue; var f = _form; var dq = _dispatcher;
        _decks = Array.Empty<Deck>(); _live = null; _pendingTake = null; _together = null;
        _out = null; _prev = null; _cue = null; _form = null;
        CueItem = null;

        // mpv-Fenster werden in eigenen Threads erzeugt; das Zerstören vom UI-Thread aus kann bei
        // eingebetteten Fenstern (wid) blockieren. Daher im Hintergrund, und das Formular erst danach schließen.
        Task.Run(() =>
        {
            foreach (var d in decks)
            {
                try { d.Player.Dispose(); } catch (Exception ex) { AppPaths.Log("Dispose deck: " + ex); }
            }
            try { p?.Dispose(); } catch (Exception ex) { AppPaths.Log("Dispose prev: " + ex); }
            try { c?.Dispose(); } catch (Exception ex) { AppPaths.Log("Dispose cue: " + ex); }
        }).ContinueWith(_ =>
        {
            // Ausgabefenster gehört dem UI-Thread: dort zerstören, nachdem mpv fertig ist
            if (f != null) dq?.TryEnqueue(() => { try { f.Dispose(); } catch (Exception ex) { AppPaths.Log("Dispose output: " + ex); } });
        });
    }
}
