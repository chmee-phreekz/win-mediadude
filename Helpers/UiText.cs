namespace MediaPlayerRegie.Helpers;

/// <summary>Feste Beschriftungen für x:Bind im XAML. Nach einem Sprachwechsel liest Bindings.Update() sie neu.</summary>
public static class UiText
{
    /// <summary>Name mit Versionsnummer aus der Projektdatei, z. B. "Media Player Regie v0.8.7".</summary>
    public static string AppTitle { get; } = "Media Player Regie v" + typeof(UiText).Assembly.GetName().Version?.ToString(3);

    public static string RowPlayTip => Loc.T("Send this item to the output", "Dieses Medium auf die Ausgabe schalten");
    public static string LevelTip => Loc.T("Type a value or use the mouse wheel (±0.5 dB)", "Wert eingeben oder Mausrad (±0,5 dB)");
    public static string MuteTip => Loc.T("Mute this item's audio", "Audiospur dieses Mediums stummschalten");
    public static string PreviewHeader => Loc.T("PREVIEW – SELECTED ITEM", "VORSCHAU · PREVIEW – GEWÄHLTES MEDIUM");
    public static string CuePlayTip => Loc.T("Play / pause the preview", "Preview abspielen / pausieren");
    public static string FrameBackTip => Loc.T("1 frame back", "1 Frame zurück");
    public static string FrameForwardTip => Loc.T("1 frame forward", "1 Frame vor");
    public static string GoToStart => Loc.T("Go to start", "Zum Start");
    public static string GoToEnd => Loc.T("Go to end", "Zum Ende");
    public static string SetStart => Loc.T("Set start", "Start setzen");
    public static string SetStartTip => Loc.T("Use the current preview position as start time", "Aktuelle Preview-Position als Startzeit übernehmen");
    public static string SetEnd => Loc.T("Set end", "Ende setzen");
    public static string SetEndTip => Loc.T("Use the current preview position as end time", "Aktuelle Preview-Position als Endzeit übernehmen");
    public static string PlayTip => Loc.T("Send the selected item to the output", "Gewähltes Medium auf die Ausgabe schalten");
    public static string Play => Loc.T("Play", "Abspielen");
    public static string PreviousTip => Loc.T("Previous (presenter: Page Up / left arrow)", "Zurück (Presenter: Bild auf / Pfeil links)");
    public static string NextTip => Loc.T("Next (presenter: Page Down / right arrow)", "Weiter (Presenter: Bild ab / Pfeil rechts)");
    public static string Settings => Loc.T("Settings", "Einstellungen");
    public static string AddMedia => Loc.T("Add media", "Medien hinzufügen");
    public static string Remove => Loc.T("Remove", "Entfernen");
    public static string MoveUpTip => Loc.T("Move up", "Nach oben");
    public static string MoveDownTip => Loc.T("Move down", "Nach unten");
    public static string ListHint => Loc.T("Drag files or folders into the window · Drag rows to reorder · Edit values directly in the table", "Dateien oder Ordner in das Fenster ziehen · Zeilen per Drag & Drop umsortieren · Werte direkt in der Tabelle ändern");
    public static string ColumnLength => Loc.T("Length", "Länge");
    public static string ColumnResolution => Loc.T("Resolution", "Auflösung");
    public static string ColumnPlayback => Loc.T("Playback", "Wiedergabe");
    public static string ColumnAtEnd => Loc.T("At end", "Am Ende");
    public static string ColumnEnd => Loc.T("End", "Ende");
    public static string ColumnLevel => Loc.T("Level (dB)", "Pegel (dB)");
}
