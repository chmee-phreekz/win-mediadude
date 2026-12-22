# Media Player Regie (WinUI 3)

Windows-Mediaplayer für den Regie-Betrieb: Medienliste, Vorschau, Ausgabe auf zweitem Display, libmpv (hardwarebeschleunigt).

## Bauen
- Visual Studio 2022 mit Workload „.NET-Desktopentwicklung“ und „Windows App SDK C#“ (oder .NET 8 SDK + Windows 10 SDK 19041).
- `libmpv-2.dll` (64 Bit) in den Ordner `libmpv\` legen – sie wird neben die EXE kopiert.
- `dotnet build -c Release -p:Platform=x64` oder in Visual Studio Plattform **x64** wählen.
- Unpackaged + self-contained: kein MSIX, keine installierte Runtime nötig. Bei Paketkonflikten die Versionen von `Microsoft.WindowsAppSDK` / `Microsoft.Windows.SDK.BuildTools` in der .csproj anpassen.

## Bedienung
- Dateien/Ordner in das Fenster ziehen oder „Medien hinzufügen“. Zeilen per Drag & Drop umsortieren.
- Alle Werte direkt in der Tabelle: Wiedergabe (Loop/Einmal), Am Ende (Stop/Pause), Start/Ende (hh:mm:ss:ff), Pegel (−12…+12 dB, Mausrad ±0,5), Mute.
- Pegel-Meter unter dem Wert: nach links und blauer unter 0 dB, nach rechts und roter über 0 dB.
- Vorschau (links) mit Frame-Schritten sowie „Start setzen/Ende setzen“; Ausgabe (rechts) mit Laufzeit | Gesamt | Rest (rot).
- A/B-Roll: Das gewählte Medium wird im Standby-Deck vorgeladen, „Abspielen“ schaltet ohne Ladezeit um.
- Weiter/Zurück wie in PowerPoint: Buttons in der Ausgabe-Karte oder USB-Presenter (Bild ab / Pfeil rechts = nächstes Medium, Bild auf / Pfeil links = vorheriges). Das jeweils nächste Medium wird im Standby-Deck vorgeladen. Das Fenster muss den Fokus haben.
- TCP-API (Companion): Standard-Port 9300, in den Einstellungen änderbar/abschaltbar. Textbefehle, je Zeile (CR/LF) – Antwort `OK …` oder `ERR …`:
  `PLAY` (pausiert: fortsetzen, sonst gewähltes Medium) · `PLAY <n>` (n = Listenposition ab 1) · `PLAY NEXT` · `PLAY PREV` · `STOP` · `PAUSE` (umschalten; `PAUSE ON`/`PAUSE OFF` explizit) · `STATUS` (→ `OK STATUS <ZUSTAND> <Index> <Anzahl>`).
  `POLL` (Alias `TIME`) → `OK POLL <ZUSTAND>;<Index>;<Anzahl>;<Laufzeit>;<Gesamt>;<Rest>;<Name>` mit Zeiten als hh:mm:ss:ff (Laufzeit/Rest relativ zu Start/Ende des Mediums wie in der Oberfläche). Zustand: NONE, PLAYING, PAUSED, HELD. Ohne laufendes Medium: Index 0 und `--:--:--:--`.
  In Companion: Modul „Generic TCP/UDP“, Host = IP des Rechners, Port 9300, Befehl z. B. `PLAY NEXT` mit Abschluss `\n`. Windows-Firewall: beim ersten Start den Zugriff im privaten Netzwerk erlauben (oder eingehende Regel für den Port anlegen). Die API hat keine Authentifizierung – nur im vertrauenswürdigen Netz nutzen.
- Mehrere Outputs (bis 4): Display 1 ist das Hauptdisplay mit der App; Output 1…4 laufen auf Display 2, 3, … Jeder Output hat eigene Medienliste (Reiter oben links über der Liste), eigene Wiedergabe, eigenes Preview/Program und einen eigenen Tonausgang: In den Einstellungen pro Output das Display und den Audio-Endpunkt wählen (HDMI/DisplayPort-Ton der jeweiligen Grafikkartenausgänge erscheint als eigenes Windows-Audiogerät, z. B. „… (NVIDIA High Definition Audio)“). Ohne Auswahl: Windows-Standardgerät. Alle Outputs laufen unabhängig weiter, auch wenn ein anderer Reiter angezeigt wird. Playlisten: `playlist.json` (Output 1), `playlist2.json`, …
- API mit mehreren Outputs: Präfix `OUT<n>` bzw. `O<n>` vor dem Befehl, z. B. `OUT2 PLAY NEXT`, `O3 PLAY 4`, `OUT2 POLL`. Ohne Präfix gilt Output 1. `OUTPUTS` → `OK OUTPUTS 1,2`.
- Einstellungen: Ausgabedisplay und Hardware-Decoding (Neustart nötig).

## Technische Hinweise
- WinUI 3 hat kein HwndHost: Vorschau und Programmmonitor sind native Kindfenster, die über XAML-Platzhaltern liegen (Airspace). Sie werden bei Dialogen kurz ausgeblendet; XAML kann nicht darüber zeichnen.
- Das Ausgabefenster ist rahmenlos, ohne Fokus und ohne Einblendungen.
- Daten: `%AppData%\MediaPlayerRegie` (settings.json, playlist.json, error.log).

## Ungetestet
Dieser Stand wurde ohne Windows/SDK erstellt und nicht kompiliert. Bitte Compilerfehler und die Fensterpositionierung (DPI, Mehrmonitor) prüfen.
