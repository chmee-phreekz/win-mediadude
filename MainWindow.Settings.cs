using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AvMultiCue.Engine;
using AvMultiCue.Helpers;
using AvMultiCue.Models;
using AvMultiCue.Mpv;
using AvMultiCue.Native;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;

namespace AvMultiCue;

// Einstellungsdialog: eine Karte je Bereich, eine Kachel je Output
public sealed partial class MainWindow
{
    private static Brush MutedText => (Brush)Application.Current.Resources["MutedBrush"];

    /// <summary>Karte mit Symbol, Überschrift, Erklärung und Inhalt.</summary>
    private static Border SettingsSection(string glyph, string title, string? description, FrameworkElement content)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        header.Children.Add(new FontIcon { Glyph = glyph, FontSize = 18 });
        header.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(header);
        if (description != null)
            panel.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Foreground = MutedText });
        panel.Children.Add(content);

        return new Border { Style = (Style)Application.Current.Resources["CardStyle"], Padding = new Thickness(20), Child = panel };
    }

    /// <summary>Verteilt die Elemente auf gleich breite Spalten.</summary>
    private static Grid Columns(int columns, double spacing, params FrameworkElement[] children)
    {
        var g = new Grid { ColumnSpacing = spacing, RowSpacing = spacing };
        for (int c = 0; c < columns; c++)
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < children.Length; i++)
        {
            if (i % columns == 0) g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(children[i], i % columns);
            Grid.SetRow(children[i], i / columns);
            g.Children.Add(children[i]);
        }
        return g;
    }

    private static ComboBox ChoiceBox(string? header, List<Choice> choices, string value)
    {
        var box = new ComboBox { ItemsSource = choices, DisplayMemberPath = "Label", HorizontalAlignment = HorizontalAlignment.Stretch, Header = header };
        box.SelectedItem = choices.FirstOrDefault(c => c.Value == value) ?? choices[0];
        return box;
    }

    /// <summary>Behält ein gerade nicht angeschlossenes Gerät als Auswahl, damit Speichern es nicht verwirft.</summary>
    private static List<Choice> WithCurrent(List<Choice> choices, string value) =>
        choices.Any(c => c.Value == value)
            ? choices
            : choices.Append(new Choice(Loc.T("Not connected: ", "Nicht angeschlossen: ") + value, value)).ToList();

    /// <summary>Kachel eines Outputs in seiner Farbe. <c>Read</c> liefert die gewählten Werte.</summary>
    private static (FrameworkElement View, Func<(string Screen, string Audio)> Read) BuildOutputTile(
        int number, OutputConfig cfg, List<Choice> screens, List<Choice> audio, Action screenChanged)
    {
        bool used = cfg.Screen != "OFF";
        string title = $"Output {number}";
        string screen = used ? cfg.Screen : "";   // beim Einschalten zuerst "Automatisch"

        var badge = OutputBadge.Create(number, 44);
        var name = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var toggle = new ToggleSwitch { IsOn = used, OnContent = Loc.T("On", "An"), OffContent = Loc.T("Off", "Aus"), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title);

        var header = new Grid { ColumnSpacing = 14 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(name, 1);
        Grid.SetColumn(toggle, 2);
        header.Children.Add(badge);
        header.Children.Add(name);
        header.Children.Add(toggle);

        var screenBox = ChoiceBox("Display", WithCurrent(screens, screen), screen);
        var audioBox = ChoiceBox(Loc.T("Audio", "Ton"), WithCurrent(audio, cfg.AudioDevice), cfg.AudioDevice);

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(header);
        panel.Children.Add(screenBox);
        panel.Children.Add(audioBox);
        var tile = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Child = panel };

        void Update()
        {
            screenBox.IsEnabled = audioBox.IsEnabled = toggle.IsOn;
            badge.Opacity = name.Opacity = toggle.IsOn ? 1 : 0.4;
            tile.Background = toggle.IsOn ? OutputBadge.Brush(number, 0x26) : new SolidColorBrush(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF));
        }
        toggle.Toggled += (_, _) => { Update(); screenChanged(); };
        screenBox.SelectionChanged += (_, _) => screenChanged();
        Update();

        return (tile, () => (toggle.IsOn ? ((Choice)screenBox.SelectedItem).Value : "OFF", ((Choice)audioBox.SelectedItem).Value));
    }

    // ------------------------------------------------------------------ Identify

    private readonly List<IdentifyWindow> _identify = new();

    /// <summary>Zeigt auf jedem Display die Nummern der Outputs, die nach der übergebenen Auswahl dort laufen. Liefert die Zahl der Displays.</summary>
    private int ShowIdentify(IEnumerable<string> screens)
    {
        HideIdentify();
        var byDisplay = screens
            .Select((setting, i) => (Number: i + 1, Screen: setting == "OFF" ? null : PlaybackEngine.ResolveScreen(setting, i + 1)))
            .Where(x => x.Screen != null)
            .GroupBy(x => x.Screen!);
        foreach (var display in byDisplay)
        {
            var w = new IdentifyWindow(display.Select(x => x.Number).ToList());
            _identify.Add(w);   // vor dem Anzeigen, damit es auch nach einem Fehler geschlossen wird
            w.ShowOn(display.Key);
        }
        return _identify.Count;
    }

    private void HideIdentify()
    {
        foreach (var w in _identify) w.Close();
        _identify.Clear();
    }

    /// <summary>Startet die Anwendung neu. Erst nach dem Aufräumen, damit die neue Instanz Listen und API-Port frei vorfindet.</summary>
    private void Restart()
    {
        Shutdown();
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true };
        // Der Schalter wird nicht gespeichert; hier soll er so bleiben, wie er gerade steht. Der Ordner ist gespeichert.
        if (_watchEnabled) start.Arguments = WatchStartOption.Name + " enable";
        try { Process.Start(start)?.Dispose(); }
        catch (Exception ex) { AppPaths.Log("Neustart: " + ex); }
        Application.Current.Exit();
    }

    /// <summary>Watchfolder: Schalter und Pfad. Ausschalten behält den Pfad, er muss nicht neu gesucht werden.</summary>
    private (FrameworkElement View, TextBox Path, ToggleSwitch Enabled) BuildWatchFolderRow()
    {
        var path = new TextBox { Text = _settings.WatchFolder, PlaceholderText = Loc.T("No folder selected", "Kein Ordner gewählt") };
        AutomationProperties.SetName(path, Loc.T("Watch folder", "Watchfolder"));
        var pick = new Button { Content = Loc.T("Browse…", "Auswählen …") };
        var enabled = new ToggleSwitch { IsOn = _watchEnabled, OnContent = Loc.T("On", "An"), OffContent = Loc.T("Off", "Aus"), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(enabled, Loc.T("Watch folder on or off", "Watchfolder an oder aus"));
        pick.Click += async (_, _) =>
        {
            try
            {
                // Startet unter "Videos", danach merkt sich Windows den zuletzt gewählten Ordner. Die eigene Kennung
                // trennt das vom Dialog "Medien hinzufügen".
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.VideosLibrary,
                    SettingsIdentifier = "Watchfolder"
                };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
                picker.FileTypeFilter.Add("*");
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;
                // Die Videos-Bibliothek selbst hat keinen Pfad: dann den Ordner dahinter nehmen
                if (!string.IsNullOrEmpty(folder.Path)) path.Text = folder.Path;
                else if (folder.IsEqual(KnownFolders.VideosLibrary))
                    path.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            }
            catch (Exception ex) { AppPaths.Log("Ordnerauswahl: " + ex); }
        };

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pick, 1);
        Grid.SetColumn(enabled, 2);
        row.Children.Add(path);
        row.Children.Add(pick);
        row.Children.Add(enabled);
        return (row, path, enabled);
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        // Breite und Höhe richten sich nach dem Fenster; ist es schmal, stehen die Karten untereinander
        var window = Root.XamlRoot.Size;
        double width = Math.Clamp(window.Width - 120, 440, 1080);
        double height = Math.Clamp(window.Height - 240, 240, 900);
        int columns = width >= 800 ? 2 : 1;

        // Display 1 = Hauptdisplay mit der App; Outputs laufen auf Display 2, 3, …
        var screenChoices = new List<Choice>
        {
            new(Loc.T("Automatic (next free display)", "Automatisch (nächstes freies Display)"), ""),
            new(Loc.T("Test window (not fullscreen)", "Testfenster (kein Vollbild)"), "WINDOW")
        };
        foreach (var s in Win32.GetScreens().Where(x => !x.IsPrimary).OrderBy(x => x.DeviceName, StringComparer.OrdinalIgnoreCase))
            screenChoices.Add(new($"Display {DisplayNumber(s)} · {s.Width}×{s.Height} ({s.DeviceName})", s.DeviceName));

        var audioChoices = new List<Choice> { new(Loc.T("Windows default device", "Windows-Standardgerät"), "") };
        foreach (var (name, desc) in AudioDevices.List())
            audioChoices.Add(new(desc, name));

        var hwChoices = new List<Choice>
        {
            new(Loc.T("Automatic (safe)", "Automatisch (sicher)"), "auto-safe"),
            new(Loc.T("Automatic", "Automatisch"), "auto"),
            new("Direct3D 11", "d3d11va"),
            new(Loc.T("Off (software)", "Aus (Software)"), "no")
        };
        var languageChoices = new List<Choice> { new("English", Loc.English), new("Deutsch", Loc.GermanCode) };

        // Identify folgt der Auswahl in den Kacheln, auch bevor sie gespeichert ist
        var identify = new ToggleButton { Content = Loc.T("Identify", "Identifizieren") };
        var restart = new Button { Content = Loc.T("Restart for changes", "Für Änderungen neu starten") };
        var outputStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = MutedText, VerticalAlignment = VerticalAlignment.Center };
        var outputs = new List<(FrameworkElement View, Func<(string Screen, string Audio)> Read)>();

        bool restartNow = false, restartAsked = false;

        void UpdateIdentify()
        {
            restartAsked = false;
            outputStatus.Text = "";
            if (identify.IsChecked != true) { HideIdentify(); return; }
            try
            {
                if (ShowIdentify(outputs.Select(o => o.Read().Screen)) == 0)
                    outputStatus.Text = Loc.T("No active output has a connected display.", "Kein aktiver Output hat ein angeschlossenes Display.");
            }
            catch (Exception ex)
            {
                AppPaths.Log("Identify: " + ex);
                outputStatus.Text = Loc.T("Identify failed: ", "Identifizieren fehlgeschlagen: ") + ex.Message;
            }
        }
        identify.Click += (_, _) => UpdateIdentify();
        for (int i = 0; i < _settings.Outputs.Count; i++)
            outputs.Add(BuildOutputTile(i + 1, _settings.Outputs[i], screenChoices, audioChoices, UpdateIdentify));

        var outputActions = new Grid { ColumnSpacing = 10 };
        outputActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outputActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outputActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(restart, 1);
        Grid.SetColumn(outputStatus, 2);
        outputActions.Children.Add(identify);
        outputActions.Children.Add(restart);
        outputActions.Children.Add(outputStatus);
        var outputPanel = new StackPanel { Spacing = 16 };
        outputPanel.Children.Add(Columns(columns, 12, outputs.Select(o => o.View).ToArray()));
        outputPanel.Children.Add(outputActions);

        var (watchRow, watchBox, watchSwitch) = BuildWatchFolderRow();

        var hwBox = ChoiceBox(Loc.T("Hardware acceleration", "Hardware-Beschleunigung"), hwChoices, _settings.HwDec);
        var languageBox = ChoiceBox("Language / Sprache", languageChoices, Loc.German ? Loc.GermanCode : Loc.English);
        var general = new StackPanel { Spacing = 12 };
        general.Children.Add(languageBox);
        general.Children.Add(hwBox);

        var apiSwitch = new ToggleSwitch { Header = Loc.T("TCP API", "TCP-API"), IsOn = _settings.ApiEnabled, OnContent = Loc.T("On", "An"), OffContent = Loc.T("Off", "Aus") };
        var portBox = new NumberBox { Header = "Port", Minimum = 1024, Maximum = 65535, Value = _settings.ApiPort,
                                      SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var api = new StackPanel { Spacing = 12 };
        api.Children.Add(apiSwitch);
        api.Children.Add(portBox);

        var sections = new StackPanel { Spacing = 16, Padding = new Thickness(0, 0, 16, 0) };   // rechts Platz für die Bildlaufleiste
        sections.Children.Add(SettingsSection("\uE7F4", "Outputs",
            Loc.T("Display 1 is the main display with this window. Each output has its own display, media list and audio device (for example, the HDMI audio endpoint of that display).", "Display 1 ist das Hauptdisplay mit dieser Oberfläche. Jeder Output hat ein eigenes Display, eine eigene Medienliste und einen eigenen Tonausgang (z. B. den HDMI-Audioendpunkt dieses Displays)."),
            outputPanel));
        sections.Children.Add(SettingsSection("\uE8B7", Loc.T("Watch folder", "Watchfolder"),
            Loc.T("Media files in this folder fill the list of output 1 in alphanumeric order. If it contains subfolders named Display1 to Display4, these fill the lists of outputs 1 to 4 instead. After every start of the app, the watch folder is off.", "Mediendateien in diesem Ordner füllen die Liste von Output 1, alphanumerisch sortiert. Gibt es darin Unterordner Display1 bis Display4, füllen stattdessen diese die Listen von Output 1 bis 4. Nach jedem Start der App ist der Watchfolder aus."),
            watchRow));
        sections.Children.Add(BuildSyncTestPanel());
        sections.Children.Add(Columns(columns, 16,
            SettingsSection("\uE713", Loc.T("General", "Allgemein"), null, general),
            SettingsSection("\uE968", "Companion", null, api)));

        var content = new StackPanel { Spacing = 12, Width = width };
        content.Children.Add(new ScrollViewer { Content = sections, MaxHeight = height, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("Language and watch folder apply immediately. All other changes apply after restarting the app.", "Sprache und Watchfolder gelten sofort, alle anderen Änderungen nach einem Neustart der Anwendung."),
            Foreground = MutedText,
            TextWrapping = TextWrapping.Wrap
        });

        SetHostsVisible(false);
        ContentDialogResult res;
        try
        {
            var dlg = new ContentDialog
            {
                Title = Loc.T("Settings", "Einstellungen"),
                Content = content,
                PrimaryButtonText = Loc.T("Save", "Speichern"),
                CloseButtonText = Loc.T("Cancel", "Abbrechen"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Root.XamlRoot
            };
            // Ohne diese Werte begrenzt WinUI den Dialog auf 548 × 756
            dlg.Resources["ContentDialogMaxWidth"] = width + 60;
            dlg.Resources["ContentDialogMaxHeight"] = height + 240;
            restart.Click += (_, _) =>
            {
                // Läuft gerade etwas, braucht es einen zweiten Klick: der Neustart macht alle Outputs schwarz
                if (!restartAsked && _channels.Any(c => c.Engine?.Current != null))
                {
                    restartAsked = true;
                    outputStatus.Text = Loc.T("This interrupts playback on all outputs. Click again to restart.", "Das unterbricht die Wiedergabe auf allen Outputs. Zum Neustart noch einmal klicken.");
                    return;
                }
                restartNow = true;
                dlg.Hide();
            };
            res = await dlg.ShowAsync();
        }
        finally
        {
            HideIdentify();
            SetHostsVisible(true);
        }

        if (_closed || (res != ContentDialogResult.Primary && !restartNow)) return;

        for (int i = 0; i < outputs.Count; i++)
            (_settings.Outputs[i].Screen, _settings.Outputs[i].AudioDevice) = outputs[i].Read();
        _settings.OutputScreen = _settings.Outputs[0].Screen == "OFF" ? "" : _settings.Outputs[0].Screen;
        _settings.HwDec = (hwBox.SelectedItem as Choice)?.Value ?? "auto-safe";
        _settings.ApiEnabled = apiSwitch.IsOn;
        if (!double.IsNaN(portBox.Value)) _settings.ApiPort = (int)Math.Clamp(portBox.Value, 1024, 65535);
        ApplyLanguage((languageBox.SelectedItem as Choice)?.Value ?? Loc.English);
        var watchError = ApplyWatchFolder(watchBox.Text, watchSwitch.IsOn);
        _settings.Save();
        if (restartNow && watchError == null) { Restart(); return; }
        StatusText.Text = watchError ?? Loc.T("Settings saved. Changes other than language and watch folder apply after a restart.", "Einstellungen gespeichert. Außer Sprache und Watchfolder gelten Änderungen erst nach einem Neustart.");
    }
}
