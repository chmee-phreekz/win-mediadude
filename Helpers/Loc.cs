namespace MediaPlayerRegie.Helpers;

/// <summary>Sprache der Oberfläche: Englisch ist Standard, Deutsch wählbar. TCP-Antworten und Logs sind davon unabhängig.</summary>
public static class Loc
{
    public const string English = "en", GermanCode = "de";

    public static bool German { get; private set; }

    public static void Set(string? language) => German = language == GermanCode;

    /// <summary>Beide Fassungen stehen an der Verwendungsstelle, damit keine Übersetzung fehlen kann.</summary>
    public static string T(string en, string de) => German ? de : en;
}
