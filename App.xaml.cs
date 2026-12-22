using MediaPlayerRegie.Models;
using Microsoft.UI.Xaml;

namespace MediaPlayerRegie;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        // Ein Fehler in der Oberfläche darf den laufenden Show-Betrieb nicht beenden.
        UnhandledException += (_, e) =>
        {
            AppPaths.Log("Unbehandelte Ausnahme: " + e.Exception);
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
