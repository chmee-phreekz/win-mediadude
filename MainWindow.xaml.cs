using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AvMultiCue.Api;
using AvMultiCue.Engine;
using AvMultiCue.Helpers;
using AvMultiCue.Models;
using AvMultiCue.Mpv;
using AvMultiCue.Native;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace AvMultiCue;

internal sealed record Choice(string Label, string Value);

public sealed partial class MainWindow : Window
{
    private static readonly string[] MediaExt =
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".mxf", ".flv",
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg",
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff"
    };

    private readonly AppSettings _settings = AppSettings.Load();
    private IntPtr _hwnd;

    // Mehrere Outputs: _view = in der Oberfläche gezeigter Output, _ctx = Ziel einer API-Operation (sonst _view)
    private readonly List<OutputChannel> _channels = new();
    private readonly ObservableCollection<MediaItem> _noItems = new();
    private OutputChannel? _view, _ctx;
    private bool _switching;
    private OutputChannel? Ctx => _ctx ?? _view;
    private ObservableCollection<MediaItem> _items => Ctx?.Items ?? _noItems;
    private PlaybackEngine? _engine => Ctx?.Engine;
    private NativeHost? _cueHost => _view?.CueHost;
    private NativeHost? _progHost => _view?.ProgHost;
    private CommandServer? _api;
    private bool _cueUpdating, _cueDragging, _closed;

    public MainWindow()
    {
        Loc.Set(_settings.Language);
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppLogo.Child = OutputBadge.CreateLogo(16);
        // Taskleiste und Alt+Tab; ohne die Datei startet die App trotzdem
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "av-multi-cue.ico")); }
        catch (Exception ex) { AppPaths.Log("Icon: " + ex.Message); }
        try { SystemBackdrop = new MicaBackdrop(); } catch (Exception ex) { AppPaths.Log("Mica: " + ex.Message); }
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 980));

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        MediaList.ItemsSource = _noItems;

        CueSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _cueDragging = true), true);
        CueSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => _cueDragging = false), true);
        CueSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => _cueDragging = false), true);

        Closed += MainWindow_Closed;
    }

    // ------------------------------------------------------------------ Start / Ende

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (_channels.Count > 0) return;
        var watchError = ApplyWatchStartOption();   // läuft erst mit den Outputs an, siehe StartWatch() unten

        if (!MpvNative.IsAvailable(out var msg))
        {
            StatusText.Text = msg;
            _ = ShowMessage(Loc.T("libmpv not found", "libmpv nicht gefunden"), msg);
            return;
        }

        var errors = new List<string>();
        for (int i = 0; i < _settings.Outputs.Count; i++)
        {
            var cfg = _settings.Outputs[i];
            if (cfg.Screen == "OFF") continue;
            var ch = new OutputChannel(i + 1, cfg);
            try
            {
                ch.CueHost = new NativeHost(_hwnd);
                ch.ProgHost = new NativeHost(_hwnd);
                ch.CueHost.SetVisible(false);
                ch.ProgHost.SetVisible(false);
                ch.Engine = new PlaybackEngine(_settings, cfg, ch.Number, ch.ProgHost.Handle, ch.CueHost.Handle);
                ch.Engine.NextOf = it => Neighbour(ch.Items, ch.Items.IndexOf(it), +1);
                ch.Engine.Ticked += () => { if (ReferenceEquals(ch, _view)) OnTick(); };
                ch.Engine.StateChanged += () => { if (ReferenceEquals(ch, _view)) OnStateChanged(); };
                ch.Engine.Failed += m => DispatcherQueue.TryEnqueue(() => StatusText.Text = $"{ch.Title}: {m}");
            }
            catch (Exception ex)
            {
                AppPaths.Log($"Start {ch.Title}: " + ex);
                errors.Add($"{ch.Title}: {ex.Message}");
                try { ch.Engine?.Dispose(); } catch { }
                try { ch.CueHost?.Dispose(); ch.ProgHost?.Dispose(); } catch { }
                continue;
            }

            foreach (var it in PlaylistStore.Load(ch.PlaylistFile))
            {
                it.IsMissing = !File.Exists(it.Path);
                it.State = PlayState.None;
                ch.Items.Add(it);
            }
            _channels.Add(ch);
        }

        Root.LayoutUpdated += (_, _) => UpdateHosts();

        if (_channels.Count == 0)
        {
            StatusText.Text = Loc.T("No output configured. Choose a display in the settings.", "Kein Output konfiguriert – bitte in den Einstellungen ein Display wählen.");
            if (errors.Count > 0) _ = ShowMessage(Loc.T("Start failed", "Start fehlgeschlagen"), string.Join("\n", errors));
            return;
        }

        foreach (var ch in _channels)
            OutputBar.Children.Add(CreateOutputTab(ch));
        SwitchView(_channels[0]);

        StatusText.Text = Loc.T($"Ready · {_channels.Count} output(s)", $"Bereit · {_channels.Count} Output(s)");
        if (errors.Count > 0) StatusText.Text += Loc.T(" · Errors: ", " · Fehler: ") + string.Join("; ", errors);
        StartApi();
        if (watchError != null) StatusText.Text += " · " + watchError;
        StartWatch();
        _ = FileLoop();
    }

    /// <summary>Reiter mit farbiger Nummer; der gewählte ist in der Farbe des Outputs getönt.</summary>
    private ToggleButton CreateOutputTab(OutputChannel ch)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        content.Children.Add(OutputBadge.Create(ch.Number, 28));
        content.Children.Add(new TextBlock { Text = ch.Title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var tab = new ToggleButton { Content = content, Tag = ch, Padding = new Thickness(6, 5, 14, 5), CornerRadius = new CornerRadius(10) };
        AutomationProperties.SetName(tab, ch.Title);
        foreach (var state in new[] { "Checked", "CheckedPointerOver", "CheckedPressed" })
        {
            tab.Resources["ToggleButtonBackground" + state] = OutputBadge.Brush(ch.Number, 0x40);
            tab.Resources["ToggleButtonBorderBrush" + state] = OutputBadge.Brush(ch.Number);
            tab.Resources["ToggleButtonForeground" + state] = new SolidColorBrush(Microsoft.UI.Colors.White);
        }
        tab.Click += (_, _) =>
        {
            SwitchView(ch);
            UpdateOutputTabs();   // ein Klick auf den gewählten Reiter würde ihn sonst abwählen
        };
        return tab;
    }

    private void UpdateOutputTabs()
    {
        foreach (var tab in OutputBar.Children.OfType<ToggleButton>())
            tab.IsChecked = ReferenceEquals(tab.Tag, _view);
    }

    private static string DisplayLabel(OutputChannel ch)
    {
        string screen = ch.Config.Screen;
        if (screen == "WINDOW") return Loc.T("Test window", "Testfenster");
        var s = ch.Engine != null ? PlaybackEngine.ResolveScreen(screen, ch.Number) : null;
        return s == null ? Loc.T("Test window (no display)", "Testfenster (kein Display)") : $"Display {DisplayNumber(s)} · {s.Width}×{s.Height}";
    }

    /// <summary>Display 1 = Hauptdisplay; die übrigen werden nach Gerätename ab 2 durchnummeriert.</summary>
    internal static int DisplayNumber(ScreenInfo s)
    {
        var all = Win32.GetScreens();
        var ordered = all.Where(x => x.IsPrimary)
                         .Concat(all.Where(x => !x.IsPrimary).OrderBy(x => x.DeviceName, StringComparer.OrdinalIgnoreCase))
                         .ToList();
        int i = ordered.FindIndex(x => x.DeviceName == s.DeviceName);
        return i < 0 ? 0 : i + 1;
    }

    private void SwitchView(OutputChannel ch)
    {
        if (ReferenceEquals(ch, _view)) return;

        _view?.CueHost?.SetVisible(false);
        _view?.ProgHost?.SetVisible(false);

        _switching = true;
        try
        {
            _view = ch;
            MediaList.ItemsSource = ch.Items;
            MediaList.SelectedItem = ch.Selected != null && ch.Items.Contains(ch.Selected) ? ch.Selected : null;
        }
        finally { _switching = false; }

        ch.CueHost?.SetVisible(true);
        ch.ProgHost?.SetVisible(true);
        UpdateFrames();
        UpdateHosts();

        UpdateOutputTabs();
        ProgramBadge.Child = OutputBadge.Create(ch.Number, 22);
        ListCard.BorderBrush = OutputBadge.Brush(ch.Number, 0x99);
        UpdateOutputTexts(ch);
        ResetCueSlider(ch.Engine?.CueItem);
        OnStateChanged();
        OnTick();
        StatusText.Text = Loc.T($"{ch.Title} · {ch.Items.Count} items", $"{ch.Title} · {ch.Items.Count} Medien");
    }

    private void UpdateOutputTexts(OutputChannel ch)
    {
        ProgramHeader.Text = Loc.T("PROGRAM", "AUSGABE") + $" · {ch.Title.ToUpperInvariant()} · {DisplayLabel(ch).ToUpperInvariant()}";
        OutputBtn.Content = ch.Engine is { OutputVisible: true }
            ? Loc.T("Hide output", "Ausgabe ausblenden")
            : Loc.T("Show output", "Ausgabe einblenden");
    }

    /// <summary>Stellt die Oberfläche sofort um. Die Wiedergabe bleibt davon unberührt.</summary>
    private void ApplyLanguage(string language)
    {
        _settings.Language = language;
        Loc.Set(language);
        Bindings.Update();

        var ch = _view;
        if (ch == null) return;
        _switching = true;                       // Zeilen neu aufbauen, ohne Preview und Standby neu zu laden
        try
        {
            MediaList.ItemsSource = null;
            MediaList.ItemsSource = ch.Items;
            MediaList.SelectedItem = ch.Selected != null && ch.Items.Contains(ch.Selected) ? ch.Selected : null;
        }
        finally { _switching = false; }
        UpdateOutputTexts(ch);
        OnStateChanged();
        OnTick();
    }

    private void SavePlaylist(OutputChannel? ch = null)
    {
        ch ??= Ctx;
        if (ch != null) PlaylistStore.Save(ch.Items, ch.PlaylistFile);
    }

    /// <summary>Wählt ein Medium des Kontext-Outputs aus (Oberfläche nur, wenn dieser Output gerade angezeigt wird).</summary>
    private void Select(MediaItem? it)
    {
        var ch = Ctx;
        if (ch == null) return;
        ch.Selected = it;
        if (ReferenceEquals(ch, _view))
        {
            MediaList.SelectedItem = it;           // löst MediaList_SelectionChanged aus
            if (it != null) MediaList.ScrollIntoView(it);
        }
        else
        {
            ch.Engine?.LoadCue(it);
            ch.Engine?.Preroll(it);
        }
    }

    // ------------------------------------------------------------------ TCP-API (Companion)

    private void StartApi()
    {
        if (!_settings.ApiEnabled) return;
        try
        {
            _api = new CommandServer(_settings.ApiPort, HandleApiCommand);
            _api.Start();
            StatusText.Text += $" · API: TCP {_settings.ApiPort}";
        }
        catch (Exception ex)
        {
            AppPaths.Log("API-Start: " + ex);
            _api = null;
            StatusText.Text += Loc.T($" · API failed to start (port {_settings.ApiPort}): {ex.Message}", $" · API-Start fehlgeschlagen (Port {_settings.ApiPort}): {ex.Message}");
        }
    }

    /// <summary>Wird vom API-Thread aufgerufen; die Ausführung läuft auf dem UI-Thread.</summary>
    private Task<string> HandleApiCommand(string line)
    {
        var tcs = new TaskCompletionSource<string>();
        if (_closed || !DispatcherQueue.TryEnqueue(() =>
        {
            try { tcs.SetResult(ExecuteApi(line)); }
            catch (Exception ex) { tcs.SetResult("ERR " + ex.Message); }
        }))
            tcs.SetResult("ERR busy");
        return tcs.Task;
    }

    private string ExecuteApi(string line)
    {
        var parts = line.Split(new[] { ' ', '\t', ':', '=' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) return "ERR empty";

        // Output wählen: "OUT2 PLAY NEXT", "O2 PLAY 3" oder "OUT 2 PLAY NEXT"; OUT0 = alle, ohne Präfix gilt Output 1
        int outNr = 0;
        int given = parts.Count;
        var first = parts[0].ToUpperInvariant();
        var m = System.Text.RegularExpressions.Regex.Match(first, @"^(OUT|OUTPUT|O)(\d+)$");
        if (m.Success) { outNr = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture); parts.RemoveAt(0); }
        else if ((first == "OUT" || first == "OUTPUT") && parts.Count > 1 && int.TryParse(parts[1], out var n2)) { outNr = n2; parts.RemoveRange(0, 2); }
        if (parts.Count == 0) return "ERR empty";
        bool all = outNr == 0 && parts.Count < given;

        if (parts[0].Equals("OUTPUTS", StringComparison.OrdinalIgnoreCase) && (all || parts.Count == given))
            return $"OK OUTPUTS {string.Join(",", _channels.Select(c => c.Number))}";

        // LIST ohne Output-Angabe liefert alle Listen, daher vor der Wahl des Ziel-Outputs
        if (parts[0].Equals("LIST", StringComparison.OrdinalIgnoreCase))
            return ListReply.Build(_channels.Select(c => (c.Number, (IReadOnlyList<MediaItem>)c.Items)).ToList(),
                outNr, parts.Skip(1).ToArray());

        // Bei nur einem Output ist OUT0 dasselbe wie der Befehl ohne Präfix, auch in der Antwort
        if (all && _channels.Count > 1) return ExecuteApiAll(parts.ToArray());

        var target = outNr == 0 ? _channels.FirstOrDefault() : _channels.FirstOrDefault(c => c.Number == outNr);
        if (target == null) return outNr == 0 ? "ERR no output" : $"ERR unknown output {outNr}";

        return For(target, () => ExecuteApiCommand(parts.ToArray()));
    }

    /// <summary>Führt etwas mit diesem Output als Ziel aus, unabhängig vom gerade angezeigten.</summary>
    private T For<T>(OutputChannel ch, Func<T> action)
    {
        var saved = _ctx;
        _ctx = ch;
        try { return action(); }
        finally { _ctx = saved; }
    }

    private string ExecuteApiCommand(string[] parts)
    {
        if (_engine == null) return "ERR engine";
        string cmd = parts[0].ToUpperInvariant();
        string arg = parts.Length > 1 ? parts[1].ToUpperInvariant() : "";

        switch (cmd)
        {
            case "PLAY":
                if (arg == "")
                {
                    // pausiert: fortsetzen, sonst gewähltes (bzw. erstes) Medium abspielen
                    if (_engine.State == PlayState.Paused) { _engine.TogglePause(); return "OK PLAY"; }
                    if (_items.Count == 0) return "ERR list empty";
                    StartPlay(Selected ?? _items[0], select: true);
                    return "OK PLAY";
                }
                if (arg == "NEXT") { Advance(+1); return "OK PLAY NEXT"; }
                if (arg == "PREV" || arg == "PREVIOUS" || arg == "BACK") { Advance(-1); return "OK PLAY PREV"; }
                if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                {
                    if (n < 1 || n > _items.Count) return $"ERR index {n} (1-{_items.Count})";
                    StartPlay(_items[n - 1], select: true);
                    return "OK PLAY " + n;
                }
                return "ERR argument";

            case "NEXT": Advance(+1); return "OK NEXT";
            case "PREV":
            case "PREVIOUS": Advance(-1); return "OK PREV";

            case "STOP": _engine.Stop(); return "OK STOP";

            case "PAUSE":
                if (arg == "ON" || arg == "1") { if (_engine.State == PlayState.Playing) _engine.TogglePause(); }
                else if (arg == "OFF" || arg == "0") { if (_engine.State == PlayState.Paused) _engine.TogglePause(); }
                else _engine.TogglePause();
                return "OK PAUSE";

            case "STATUS":
                {
                    var cur = _engine.Current;
                    int idx = cur != null ? _items.IndexOf(cur) + 1 : 0;
                    return $"OK STATUS {_engine.State.ToString().ToUpperInvariant()} {idx} {_items.Count}";
                }

            case "POLL":
            case "TIME":
                {
                    // OK POLL <ZUSTAND>;<Index>;<Anzahl>;<Laufzeit>;<Gesamt>;<Rest>;<Name>
                    var cur = _engine.Current;
                    string state = _engine.State.ToString().ToUpperInvariant();
                    int count = _items.Count;
                    if (cur == null)
                        return $"OK POLL {state};0;{count};--:--:--:--;--:--:--:--;--:--:--:--;";

                    double fps = cur.FpsSafe;
                    double total = Math.Max(0.001, _engine.CurrentEnd - _engine.CurrentStart);
                    double elapsed = Math.Clamp(_engine.PositionSec - _engine.CurrentStart, 0, total);
                    return $"OK POLL {state};{_items.IndexOf(cur) + 1};{count};" +
                           $"{Timecode.Format(elapsed, fps)};{Timecode.Format(total, fps)};" +
                           $"{Timecode.Format(Math.Max(0, total - elapsed), fps)};{cur.Name}";
                }

            default: return "ERR unknown command";
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args) => Shutdown();

    /// <summary>Speichert Listen und Einstellungen und gibt Outputs und API-Port frei.</summary>
    private void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        HideIdentify();
        StopWatch();
        try { _api?.Dispose(); } catch { }
        foreach (var ch in _channels)
        {
            try { PlaylistStore.Save(ch.Items, ch.PlaylistFile); } catch { }
            try { ch.Engine?.Dispose(); } catch (Exception ex) { AppPaths.Log("Engine dispose: " + ex); }
            ch.Engine = null;
            try { ch.CueHost?.Dispose(); ch.ProgHost?.Dispose(); } catch { }
        }
        try { _settings.Save(); } catch { }
    }

    // ------------------------------------------------------------------ Layout der nativen Fenster

    private static double FrameWidth(double cell) => Math.Max(160, Math.Min(cell, 520));

    private void UpdateFrames()
    {
        double w = FrameWidth(CueCell.ActualWidth > 0 ? CueCell.ActualWidth : 448);
        CueFrame.Width = w; CueFrame.Height = Math.Round(w * 9 / 16);
        double pw = FrameWidth(ProgramCell.ActualWidth > 0 ? ProgramCell.ActualWidth : 448);
        ProgramFrame.Width = pw; ProgramFrame.Height = Math.Round(pw * 9 / 16);
        TimesGrid.Width = pw;
    }

    private void CueCell_SizeChanged(object sender, SizeChangedEventArgs e) { UpdateFrames(); UpdateHosts(); }
    private void ProgramCell_SizeChanged(object sender, SizeChangedEventArgs e) { UpdateFrames(); UpdateHosts(); }

    private void UpdateHosts()
    {
        if (_closed || Root.XamlRoot == null) return;
        Place(_cueHost, CueFrame);
        Place(_progHost, ProgramFrame);
    }

    private void Place(NativeHost? host, FrameworkElement frame)
    {
        if (host == null || frame.ActualWidth < 2) return;
        try
        {
            double scale = Root.XamlRoot.RasterizationScale;
            var p = frame.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(0, 0));
            host.SetBounds((int)Math.Round(p.X * scale), (int)Math.Round(p.Y * scale),
                           (int)Math.Round(frame.ActualWidth * scale), (int)Math.Round(frame.ActualHeight * scale));
        }
        catch { /* Element noch nicht im visuellen Baum */ }
    }

    private void SetHostsVisible(bool v)
    {
        _cueHost?.SetVisible(v);
        _progHost?.SetVisible(v);
    }

    // ------------------------------------------------------------------ Dialoge

    private async Task ShowMessage(string title, string text)
    {
        SetHostsVisible(false);
        try
        {
            var dlg = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "OK",
                XamlRoot = Root.XamlRoot,
                DefaultButton = ContentDialogButton.Close
            };
            await dlg.ShowAsync();
        }
        finally { SetHostsVisible(true); }
    }

    // ------------------------------------------------------------------ Import

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files == null || files.Count == 0) return;
        await ImportPaths(files.Select(f => f.Path).ToList());
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.T("Add to list", "Zur Liste hinzufügen");
        }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var def = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = new List<string>();
            foreach (var si in items)
            {
                if (si.IsOfType(StorageItemTypes.Folder)) paths.AddRange(EnumerateFolder(si.Path));
                else paths.Add(si.Path);
            }
            await ImportPaths(paths);
        }
        catch (Exception ex) { AppPaths.Log("Drop: " + ex); StatusText.Text = Loc.T("Drop failed: ", "Drop fehlgeschlagen: ") + ex.Message; }
        finally { def.Complete(); }
    }

    private static IEnumerable<string> EnumerateFolder(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    private async Task ImportPaths(List<string> paths)
    {
        var wanted = paths.Where(p => !string.IsNullOrEmpty(p) && IsMedia(p)).ToList();
        if (wanted.Count == 0) { StatusText.Text = Loc.T("No supported files.", "Keine unterstützten Dateien."); return; }

        var target = Ctx;               // Ziel-Output beim Start festhalten (Tabwechsel während des Einlesens)
        if (target == null) { StatusText.Text = Loc.T("No output available.", "Kein Output vorhanden."); return; }
        var errors = new List<string>();
        int ok = 0;
        for (int i = 0; i < wanted.Count; i++)
        {
            var path = wanted[i];
            StatusText.Text = Loc.T($"Reading item {i + 1}/{wanted.Count}: {Path.GetFileName(path)}…", $"Lese Medium {i + 1}/{wanted.Count}: {Path.GetFileName(path)} …");
            var (item, err) = await Task.Run(() => MediaProbe.Probe(path));
            if (item == null) { errors.Add($"{Path.GetFileName(path)}: {err}"); continue; }
            target.Items.Add(item);
            ok++;
        }
        SavePlaylist(target);
        StatusText.Text = Loc.T($"{target.Title}: {ok} items added", $"{target.Title}: {ok} Medien hinzugefügt") + (errors.Count > 0 ? Loc.T($", {errors.Count} errors.", $", {errors.Count} Fehler.") : ".");
        if (errors.Count > 0) await ShowMessage(Loc.T("Not imported", "Nicht importiert"), string.Join("\n", errors.Take(12)));
    }

    // ------------------------------------------------------------------ Liste

    private MediaItem? Selected => Ctx?.Selected;

    private void MediaList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switching || _view?.Engine == null) return;
        var it = MediaList.SelectedItem as MediaItem;
        _view.Selected = it;
        _view.Engine.LoadCue(it);
        _view.Engine.Preroll(it);     // Standby-Deck vorladen -> sofortiger Start
        ResetCueSlider(_view.Engine.CueItem);
    }

    private void MediaList_DragItemsStarting(object sender, DragItemsStartingEventArgs e) => _listDragging = true;

    private void MediaList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _listDragging = false;
        SavePlaylist();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var it = Selected;
        if (it == null) return;
        if (_engine?.Current == it) _engine.Stop();
        _watchSync?.Ignore(it);

        // Auswahl rückt auf den folgenden Eintrag, am Listenende auf den vorherigen. Vor dem Entfernen,
        // sonst fällt sie kurz auf "nichts" und die Preview wird zwischendurch geleert.
        int i = _items.IndexOf(it);
        var next = i + 1 < _items.Count ? _items[i + 1] : i > 0 ? _items[i - 1] : null;
        if (next != null) Select(next);
        _items.Remove(it);
        SavePlaylist();
        StatusText.Text = Loc.T($"{_items.Count} items", $"{_items.Count} Medien");
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int delta)
    {
        var it = Selected;
        if (it == null) return;
        int i = _items.IndexOf(it), j = i + delta;
        if (j < 0 || j >= _items.Count) return;
        _items.Move(i, j);
        Select(it);
        SavePlaylist();
    }

    // ------------------------------------------------------------------ Program

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        var it = Selected ?? _items.FirstOrDefault();
        if (it != null) StartPlay(it);
    }

    private void RowPlay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MediaItem it)
        {
            Select(it);
            StartPlay(it);
        }
    }

    private void StartPlay(MediaItem it, bool select = false)
    {
        if (_engine == null) return;
        if (select && !ReferenceEquals(Selected, it)) Select(it);   // lädt Preview und Standby-Deck vor
        if (!CanPlay(it)) return;
        if (!_engine.Play(it)) { StatusText.Text = Loc.T("Playback failed: ", "Abspielen fehlgeschlagen: ") + it.Name; return; }

        PrerollAfter(it);
    }

    private bool CanPlay(MediaItem it)
    {
        if (!File.Exists(it.Path))
        {
            // Startet trotzdem: Die Engine zeigt dafür das Ersatzbild "File removed"
            it.IsBusy = false;
            it.IsMissing = true;
            StatusText.Text = Loc.T("File not found: ", "Datei nicht gefunden: ") + it.Name;
            return true;
        }
        if (it.IsBusy) { StatusText.Text = Loc.T("File is being replaced: ", "Datei wird gerade ersetzt: ") + it.Name; return false; }
        it.IsMissing = false;
        return true;
    }

    /// <summary>Lädt das nächste Medium im Standby-Deck vor, damit "Weiter" ohne Ladezeit schaltet.</summary>
    private void PrerollAfter(MediaItem it)
    {
        if (_engine == null) return;
        int idx = _items.IndexOf(it);
        if (idx >= 0 && Neighbour(_items, idx, +1) is { } next) _engine.Preroll(next);
    }

    // ------------------------------------------------------------------ Weiter / Zurück (USB-Presenter)

    private void Next_Click(object sender, RoutedEventArgs e) => Advance(+1);
    private void Prev_Click(object sender, RoutedEventArgs e) => Advance(-1);

    /// <summary>
    /// Weiter schaltet das nächste Medium der Liste auf die Ausgabe, nach dem letzten wieder das erste.
    /// Zurück schaltet das vorherige und bleibt am Anfang der Liste stehen.
    /// </summary>
    private void Advance(int delta)
    {
        if (AdvanceTarget(delta) is { } it) StartPlay(it, select: true);
    }

    /// <summary>Medium, auf das Weiter/Zurück schaltet; null am Anfang der Liste oder wenn nichts abspielbar ist.</summary>
    private MediaItem? AdvanceTarget(int delta)
    {
        if (_engine == null || _items.Count == 0) return null;

        var baseItem = _engine.Upcoming ?? _engine.Current;   // schnelles Weiter-Weiter zählt ab dem Medium, das gleich startet
        if (baseItem == null || ReferenceEquals(baseItem, Ctx?.SyncItem))
        {
            // noch nichts auf Sendung (oder nur der Sync-Test): erste Taste startet das gewählte (bzw. erste) Medium
            return Selected ?? _items[0];
        }

        int idx = _items.IndexOf(baseItem);
        if (idx < 0) idx = Math.Max(0, Selected != null ? _items.IndexOf(Selected) : 0);
        var target = Neighbour(_items, idx, delta);
        if (target == null)
            StatusText.Text = delta > 0 ? Loc.T("No playable item in the list.", "Kein abspielbares Medium in der Liste.") : Loc.T("Start of list.", "Anfang der Liste.");
        return target;
    }

    /// <summary>
    /// Nächstes Medium in dieser Richtung; gerade überschriebene Dateien werden übersprungen. Fehlende nicht, für sie
    /// erscheint das Ersatzbild.
    /// Vorwärts geht es nach dem letzten beim ersten weiter, notfalls bis zum Ausgangspunkt selbst.
    /// </summary>
    private static MediaItem? Neighbour(IList<MediaItem> items, int index, int delta)
    {
        for (int n = 1; n <= items.Count; n++)
        {
            int i = index + n * delta;
            if (i < 0) return null;
            var it = items[i % items.Count];
            if (it.IsBusy) continue;
            if (!File.Exists(it.Path)) it.IsMissing = true;
            return it;
        }
        return null;
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Eingabe in Textfeldern/Auswahlfeldern nicht stören (Pfeiltasten gehören dort dem Feld)
        bool editing = e.OriginalSource is TextBox or ComboBox or ComboBoxItem or Slider;

        int delta = 0;
        switch (e.Key)
        {
            case VirtualKey.PageDown: delta = +1; break;   // Presenter "Weiter"
            case VirtualKey.PageUp: delta = -1; break;     // Presenter "Zurück"
            case VirtualKey.Right when !editing: delta = +1; break;
            case VirtualKey.Left when !editing: delta = -1; break;
        }
        if (delta == 0) return;

        e.Handled = true;
        Advance(delta);
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => _engine?.TogglePause();
    private void Stop_Click(object sender, RoutedEventArgs e) => _engine?.Stop();

    private void ToggleOutput_Click(object sender, RoutedEventArgs e)
    {
        _engine?.ToggleOutput();
        if (_view != null) UpdateOutputTexts(_view);
    }

    private void OnStateChanged()
    {
        if (_closed || _engine == null) return;
        bool paused = _engine.State == PlayState.Paused;
        PauseLabel.Text = paused ? Loc.T("Resume", "Weiter") : "Pause";
        PauseIcon.Glyph = paused ? "" : "";
        NowText.Text = _engine.Current != null ? _engine.Current.Name : Loc.T("No item active", "Kein Medium aktiv");
        if (_engine.Current == null) ClearProgramTimes();
    }

    private void ClearProgramTimes()
    {
        ElapsedText.Text = TotalText.Text = RemText.Text = "--:--:--:--";
        PosBar.Value = 0;
    }

    private void OnTick()
    {
        if (_closed || _engine == null) return;

        // Program
        var cur = _engine.Current;
        if (cur != null)
        {
            double fps = cur.FpsSafe;
            double total = Math.Max(0.001, _engine.CurrentEnd - _engine.CurrentStart);
            double elapsed = Math.Clamp(_engine.PositionSec - _engine.CurrentStart, 0, total);
            ElapsedText.Text = Timecode.Format(elapsed, fps);
            TotalText.Text = Timecode.Format(total, fps);
            RemText.Text = Timecode.Format(Math.Max(0, total - elapsed), fps);
            PosBar.Value = elapsed / total;
        }

        // Preview
        var cue = _engine.CueItem;
        if (cue != null)
        {
            double fps = cue.FpsSafe;
            double pos = Math.Clamp(_engine.CuePositionSec, 0, cue.Duration);
            CueText.Text = Timecode.Format(pos, fps) + " / " + Timecode.Format(cue.Duration, fps);
            if (!_cueDragging)
            {
                _cueUpdating = true;
                try { CueSlider.Value = pos; } finally { _cueUpdating = false; }
            }
            bool playing = _engine.CuePlaying;
            CuePlayLabel.Text = playing ? "Pause" : "Play";
            CuePlayIcon.Glyph = playing ? "" : "";
        }
    }

    // ------------------------------------------------------------------ Preview

    private void ResetCueSlider(MediaItem? it)
    {
        _cueUpdating = true;
        try
        {
            CueSlider.IsEnabled = it != null && !it.IsImage;
            CueSlider.Maximum = it != null ? Math.Max(0.1, it.Duration) : 1;
            CueSlider.StepFrequency = it != null ? 1.0 / it.FpsSafe : 0.01;
            CueSlider.Value = 0;
        }
        finally { _cueUpdating = false; }

        CueText.Text = it == null ? "--:--:--:-- / --:--:--:--"
            : Timecode.Format(0, it.FpsSafe) + " / " + Timecode.Format(it.Duration, it.FpsSafe);
        CuePlayLabel.Text = "Play";
        CuePlayIcon.Glyph = "";
    }

    private void CueSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_cueUpdating || _engine == null) return;
        _engine.CueSeek(e.NewValue);
    }

    private void CuePlay_Click(object sender, RoutedEventArgs e) => _engine?.CueTogglePlay();
    private void CueStepBack_Click(object sender, RoutedEventArgs e) => _engine?.CueStep(false);
    private void CueStepFwd_Click(object sender, RoutedEventArgs e) => _engine?.CueStep(true);
    private void CueGoStart_Click(object sender, RoutedEventArgs e) => _engine?.CueSeek(Selected?.StartSec ?? 0);
    private void CueGoEnd_Click(object sender, RoutedEventArgs e)
    {
        var it = Selected;
        if (it != null) _engine?.CueSeek(Math.Max(0, it.EndEff - 1.0 / it.FpsSafe));
    }

    private void CueSetStart_Click(object sender, RoutedEventArgs e)
    {
        var it = _engine?.CueItem;
        if (it == null || _engine == null) return;
        double t = Timecode.SnapToFrame(_engine.CuePositionSec, it.FpsSafe);
        if (t >= it.EndEff) { StatusText.Text = Loc.T("The start time must be before the end time.", "Startzeit muss vor der Endzeit liegen."); return; }
        it.StartSec = t;
        AfterTimingChange(it);
    }

    private void CueSetEnd_Click(object sender, RoutedEventArgs e)
    {
        var it = _engine?.CueItem;
        if (it == null || _engine == null) return;
        double t = Timecode.SnapToFrame(_engine.CuePositionSec, it.FpsSafe);
        if (t <= it.StartSec) { StatusText.Text = Loc.T("The end time must be after the start time.", "Endzeit muss nach der Startzeit liegen."); return; }
        it.EndSec = t >= it.Duration - 0.001 ? 0 : t;
        AfterTimingChange(it);
    }

    private void AfterTimingChange(MediaItem it)
    {
        SavePlaylist();
        if (_engine?.Current == it) _engine.ApplyLoopLive(it);
    }

    // ------------------------------------------------------------------ Zellen bearbeiten

    private static MediaItem? ItemOf(object sender) => (sender as FrameworkElement)?.Tag as MediaItem;

    private void Cell_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb) tb.SelectAll();
    }

    /// <summary>"Once"/"Einmal" beschriften. Neu auswählen, weil das geschlossene Feld den alten Text behielte.</summary>
    private void ModeCell_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox cb || cb.Items[(int)LoopMode.Once] is not ComboBoxItem once) return;
        var text = Loc.T("Once", "Einmal");
        if (Equals(once.Content, text)) return;
        int selected = cb.SelectedIndex;
        cb.SelectedIndex = -1;
        once.Content = text;
        cb.SelectedIndex = selected;
    }

    private void ModeCell_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null || sender is not ComboBox cb || cb.SelectedIndex < 0) return;
        var mode = (LoopMode)cb.SelectedIndex;
        if (it.Mode == mode) return;
        it.Mode = mode;
        AfterTimingChange(it);
    }

    private void EndActionCell_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null || sender is not ComboBox cb || cb.SelectedIndex < 0) return;
        var action = (EndAction)cb.SelectedIndex;
        if (it.EndAction == action) return;
        it.EndAction = action;
        SavePlaylist();
    }

    private void MuteCell_Click(object sender, RoutedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null || !it.HasAudio) return;
        it.Muted = !it.Muted;
        _engine?.ApplyMuteLive(it);
        SavePlaylist();
    }

    // Start
    private void StartCell_LostFocus(object sender, RoutedEventArgs e) => CommitStart(sender);
    private void StartCell_KeyDown(object sender, KeyRoutedEventArgs e) { if (e.Key == VirtualKey.Enter) { CommitStart(sender); e.Handled = true; } }

    private void CommitStart(object sender)
    {
        var it = ItemOf(sender);
        if (it == null || sender is not TextBox tb) return;
        if (Timecode.TryParse(tb.Text, it.FpsSafe, out var sec))
        {
            sec = Timecode.SnapToFrame(sec, it.FpsSafe);
            if (sec >= 0 && sec < it.EndEff) { it.StartSec = sec; AfterTimingChange(it); return; }
        }
        it.StartSec = it.StartSec;           // zurücksetzen -> Anzeige aktualisieren
        tb.Text = it.StartText;
    }

    // Ende
    private void EndCell_LostFocus(object sender, RoutedEventArgs e) => CommitEnd(sender);
    private void EndCell_KeyDown(object sender, KeyRoutedEventArgs e) { if (e.Key == VirtualKey.Enter) { CommitEnd(sender); e.Handled = true; } }

    private void CommitEnd(object sender)
    {
        var it = ItemOf(sender);
        if (it == null || sender is not TextBox tb) return;
        if (Timecode.TryParse(tb.Text, it.FpsSafe, out var sec))
        {
            sec = Timecode.SnapToFrame(sec, it.FpsSafe);
            if (sec > it.StartSec)
            {
                it.SetEnd(sec);
                AfterTimingChange(it);
                return;
            }
        }
        it.EndSec = it.EndSec;
        tb.Text = it.EndText;
    }

    // Pegel
    private void VolCell_LostFocus(object sender, RoutedEventArgs e) => CommitVolume(sender);
    private void VolCell_KeyDown(object sender, KeyRoutedEventArgs e) { if (e.Key == VirtualKey.Enter) { CommitVolume(sender); e.Handled = true; } }

    private void CommitVolume(object sender)
    {
        var it = ItemOf(sender);
        if (it == null || sender is not TextBox tb) return;
        var text = tb.Text.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Replace(',', '.').Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
        {
            SetVolume(it, db);
            return;
        }
        it.VolumeDb = it.VolumeDb;
        tb.Text = it.VolumeText;
    }

    private void VolCell_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var it = ItemOf(sender);
        if (it == null) return;
        int delta = e.GetCurrentPoint(null).Properties.MouseWheelDelta;
        if (delta == 0) return;
        SetVolume(it, it.VolumeDb + (delta > 0 ? 0.5 : -0.5));
        e.Handled = true;
    }

    private void SetVolume(MediaItem it, double db)
    {
        it.VolumeDb = Math.Round(Math.Clamp(db, -12, 12) * 10) / 10;
        _engine?.ApplyVolumeLive(it);
        SavePlaylist();
    }
}
