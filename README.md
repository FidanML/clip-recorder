# Clip Recorder (Arbeitstitel)

Nimmt im Hintergrund dauernd den Bildschirm auf und behält nur die letzten Minuten. Sagst du deinen Spruch
(z. B. "clip that"), wird daraus ein Video. Läuft komplett lokal, ohne KI-Modell.

## Starten

1. `build.cmd` ausführen (nutzt den C#-Compiler, der in Windows steckt)
2. `bin\ClipRecorder.exe` starten
3. **Spruch anlernen**: 5x sagen, danach 15 Sekunden normal reden

Braucht Windows 10 2004 oder neuer und `ffmpeg` (Version mit `ddagrab`) im PATH oder als `bin\ffmpeg.exe`.

## Weitergeben

`installer\build.cmd` baut `dist\ClipRecorder-Setup.exe` (ca. 90 MB): eine Datei mit Programm, ffmpeg und Uninstaller.
Das Setup fragt nach dem Ordner, braucht keine Admin-Rechte und trägt sich unter "Apps" in Windows ein.
Ohne Fenster: `ClipRecorder-Setup.exe /silent [/dir:ORDNER] [/nodesktop] [/autostart]`.

Die Setup-Datei ist nicht signiert. Windows zeigt beim ersten Start "Der Computer wurde durch Windows geschützt";
weiter geht es über "Weitere Informationen" und "Trotzdem ausführen".

## Wie es funktioniert

- **Bild:** ffmpeg greift den Monitor über Windows Graphics Capture ab, die Grafikkarte komprimiert (NVENC, AMF, sonst CPU).
  Das Bild kommt immer als normales SDR an, Clips sehen also mit und ohne HDR-Monitor gleich aus. Stücke von 1 Sekunde,
  alte werden laufend gelöscht. Beim Clippen werden sie nur zusammengefügt, nicht neu berechnet.
- **Ton:** drei getrennte Aufnahmen: Sprach-App (Discord), alles andere (Spiel, Windows), Mikrofon.
  Im Clip ist Spur 1 der Mix, danach folgen die Einzelspuren für den Schnitt.
  Läuft Mixer-Software (Elgato Wave Link, Voicemeeter ...), wird jedes Programm einzeln aufgenommen. Der Mixer spielt
  sonst alles ein zweites Mal ab, auch das eigene Mikrofon.
- **Spruch:** Klangvergleich (MFCC + Dynamic Time Warping) mit deinen Aufnahmen, gemessen gegen dein normales Reden.
  Jede Sprache, jeder Spruch.
- **Clip-Länge:** Ende exakt, Anfang bis zu 1 Sekunde früher (Schnitt nur an ganzen Stücken).
- **Clips:** Die Startseite zeigt alle Videos im Clip-Ordner, als Kacheln oder Liste, sortierbar. Klick aufs Bild spielt den
  Clip im Programm ab (Spur 1, der Mix). Umbenennen: Doppelklick auf den Namen, tippen, Enter. Löschen legt in den Papierkorb.
- **Oberfläche:** WPF, Layout in `src/*.xaml`, wird in die EXE eingebettet.
- Einstellungen und Sprüche liegen in `bin\data`, der Puffer in `<Speicherort>\.buffer`.

## Wenn etwas nicht stimmt

Knopf **Diagnose**: Pegel aller Quellen, aufgenommene Programme, Spruch-Abstand live, Clip-Analyse (Aussetzer,
stille Spuren, doppeltes Mikrofon). `bin\data\log.txt` hält alles fest, `bin\data\triggers` die letzten 50 Auslöser zum Anhören.

    bin\ClipRecorder.exe --analyze clip.mp4 > analyse.txt

## Testen

    bin\ClipRecorder.exe --selftest > test.txt
    bin\ClipRecorder.exe --record C:\Temp\cliptest 20 > test.txt
