using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaPlayerRegie.Engine;
using MediaPlayerRegie.Helpers;
using MediaPlayerRegie.Models;
using MediaPlayerRegie.Mpv;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MediaPlayerRegie;

// Sync-Test: startet den mitgelieferten Testclip aus den Einstellungen auf allen aktiven Outputs gemeinsam
public sealed partial class MainWindow
{
    private static string SyncClipPath => Path.Combine(AppContext.BaseDirectory, "TestMedia", "Sync-Test_1080p50_20s.mp4");

    private bool _syncStarting;

    private bool SyncTestRunning => _channels.Any(c => c.SyncItem != null && ReferenceEquals(c.Engine?.Current, c.SyncItem));

    private FrameworkElement BuildSyncTestPanel()
    {
        var muted = (Brush)Application.Current.Resources["MutedBrush"];
        var start = new Button { Content = Loc.T("Start on all outputs", "Auf allen Outputs starten") };
        var stop = new Button { Content = Loc.T("Stop test", "Test stoppen") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = muted, VerticalAlignment = VerticalAlignment.Center };

        void Update()
        {
            start.IsEnabled = !_syncStarting && _channels.Count > 0;
            stop.IsEnabled = !_syncStarting && SyncTestRunning;
        }

        start.Click += async (_, _) =>
        {
            if (_syncStarting) return;
            _syncStarting = true;
            Update();
            status.Text = Loc.T("Loading the test clip…", "Testclip wird geladen …");
            try { status.Text = await StartSyncTest(); }
            catch (Exception ex)
            {
                AppPaths.Log("Sync-Test: " + ex);
                status.Text = Loc.T("Sync test failed: ", "Sync-Test fehlgeschlagen: ") + ex.Message;
            }
            _syncStarting = false;
            Update();
        };
        stop.Click += (_, _) =>
        {
            StopSyncTest();
            status.Text = Loc.T("Test stopped.", "Test gestoppt.");
            Update();
        };

        if (SyncTestRunning) status.Text = Loc.T("The test is running.", "Der Test läuft.");
        Update();

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(stop, 1);
        Grid.SetColumn(status, 2);
        row.Children.Add(start);
        row.Children.Add(stop);
        row.Children.Add(status);
        return SettingsSection("\uE895", Loc.T("Output sync test", "Sync-Test der Outputs"),
            Loc.T("Starts the test clip with timecode, flash and beep on all active outputs at the same time and loops it. It replaces whatever is playing there and keeps running after you close the settings.", "Startet den Testclip mit Timecode, Blitz und Beep auf allen aktiven Outputs gleichzeitig und wiederholt ihn. Er ersetzt die laufende Wiedergabe und läuft weiter, wenn du die Einstellungen schließt."),
            row);
    }

    /// <summary>Liefert den Text für die Statuszeile.</summary>
    private async Task<string> StartSyncTest()
    {
        var path = SyncClipPath;
        if (!File.Exists(path)) return Loc.T("Test clip not found: ", "Testclip nicht gefunden: ") + path;

        var (probe, error) = await Task.Run(() => MediaProbe.Probe(path));
        if (probe == null) return Loc.T("Test clip not readable: ", "Testclip nicht lesbar: ") + error;
        if (_closed) return "";

        // Jeder Output braucht einen eigenen Eintrag, weil der Eintrag den Wiedergabezustand trägt
        var channels = _channels.Where(c => c.Engine != null).ToList();
        var starts = channels.Select(c =>
        {
            var item = new MediaItem { Path = path, Mode = LoopMode.Loop };
            item.ApplyProbe(probe);
            return (Engine: c.Engine!, Item: item);
        }).ToList();

        if (!await PlaybackEngine.PlayTogether(starts, TimeSpan.FromSeconds(10)))
            return Loc.T("Not started: at least one output was not ready in time.", "Nicht gestartet: Mindestens ein Output war nicht rechtzeitig bereit.");

        for (int i = 0; i < channels.Count; i++)
        {
            channels[i].SyncItem = starts[i].Item;
            if (!starts[i].Engine.OutputVisible) starts[i].Engine.ToggleOutput();
        }
        if (_view != null) UpdateOutputTexts(_view);
        OnStateChanged();
        return Loc.T("Running on: ", "Läuft auf: ") + string.Join(", ", channels.Select(c => c.Title));
    }

    private void StopSyncTest()
    {
        foreach (var ch in _channels)
        {
            if (ch.SyncItem != null && ReferenceEquals(ch.Engine?.Current, ch.SyncItem))
            {
                ch.Engine.Stop();
                ch.Engine.Preroll(ch.Selected);   // Standby war vom Testclip belegt
            }
            ch.SyncItem = null;
        }
    }
}
