# Clip Recorder (Arbeitstitel)

Nimmt im Hintergrund dauernd den Bildschirm auf und behält nur die letzten Minuten. Sagst du deinen Spruch
(z. B. "clip that") oder drückst deine Tastenkombination (Standard: Strg + Alt + C), wird daraus ein Video. Läuft komplett lokal, ohne KI-Modell.

## Download

**[ClipRecorder-Setup.exe herunterladen](https://github.com/FidanML/clip-recorder/releases/latest/download/ClipRecorder-Setup.exe)** (ca. 40 MB, Windows 10 ab Version 2004 oder Windows 11)

Setup starten, Ordner wählen, fertig. Beim ersten Start führt eine kurze Einführung bis zum ersten Clip.

**Updates:** Ab Version 0.3.0 schaut das Programm selbst nach, ob es eine neue Version gibt. Dann erscheint unten links „Update verfügbar“; ein Klick auf „Jetzt aktualisieren“ lädt sie, installiert sie in den gleichen Ordner und startet neu. Einstellungen, Sprüche und Clips bleiben.

Die Datei ist nicht signiert. Windows zeigt deshalb "Der Computer wurde durch Windows geschützt";
weiter geht es über "Weitere Informationen" und "Trotzdem ausführen".

| Grafikkarte | Video wird berechnet von | Stand |
|---|---|---|
| Nvidia | Grafikkarte (NVENC) | getestet |
| AMD | Grafikkarte (AMF) | eingebaut, noch nicht auf echter Hardware getestet |
| Intel | Grafik (Quick Sync) | eingebaut, noch nicht auf echter Hardware getestet |
| egal welche | Prozessor (x264) | getestet, kostet mehr Leistung |

Das Programm probiert beim Start der Reihe nach aus, was auf dem PC wirklich funktioniert, und nimmt notfalls den Prozessor.
Welcher Weg aktiv ist, steht auf der Seite "Bild".

## Selbst bauen

Jede Änderung auf GitHub wird automatisch gebaut (Actions, Reiter „Build“). Die fertige `ClipRecorder-Setup.exe` liegt dort unter „Artifacts“.


1. `build.cmd` ausführen (nutzt den C#-Compiler, der in Windows steckt)
2. `bin\ClipRecorder.exe` starten, die Einführung führt durch das Anlernen des Spruchs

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
- **Ton:** getrennte Aufnahmen: Spiel und Windows, Mikrofon, dazu jede App mit eigener Spur (z. B. Discord), wählbar auf der Seite "Ton".
  Im Clip ist Spur 1 der Mix, danach folgen die Einzelspuren für den Schnitt.
  Läuft Mixer-Software (Elgato Wave Link, Voicemeeter ...), wird jedes Programm einzeln aufgenommen. Der Mixer spielt
  sonst alles ein zweites Mal ab, auch das eigene Mikrofon.
- **Nicht aufnehmen:** Auf der Seite "Ton" lassen sich Programme ausschließen (Musik, Browser, Sprach-Chat). Sie sind dann in keinem Clip zu hören.
- **Spruch:** Klangvergleich (MFCC + Dynamic Time Warping) mit deinen Aufnahmen, gemessen gegen dein normales Reden.
  Jede Sprache, jeder Spruch.
- **Clip-Länge:** Ende exakt, Anfang bis zu 1 Sekunde früher (Schnitt nur an ganzen Stücken).
- **Clips:** Die Startseite zeigt alle Videos im Clip-Ordner, als Kacheln oder Liste, sortierbar. Klick aufs Bild spielt den
  Clip im Programm ab. Der Player bekommt dafür eine Kopie mit nur der Mix-Spur, weil er bei mehreren Tonspuren stumm bleibt. Umbenennen: Doppelklick auf den Namen, tippen, Enter. Löschen legt in den Papierkorb.
- **Editor:** Knopf „Bearbeiten“ im Player oder das Stift-Symbol an einem Clip. Macht daraus ein Video für TikTok, Reels oder Shorts:
  Hochformat 1080 × 1920 (Ausschnitt mit der Maus verschieben, oder ganzes Bild mit unscharfem Hintergrund), mehrere Stücke
  hintereinander (Tasten I und O), ein Titel und eine Endkarte, z. B. mit deinem Twitch-Kanal. Das Ergebnis landet als
  „… (Short).mp4“ bei den Clips. Gerechnet wird auf der Grafikkarte, sonst auf dem Prozessor.
- **Ton in den Voice-Chat:** Auf der Seite „Ton“. Schickt das Mikrofon zusammen mit gewählten Programmen (YouTube, Spotify …)
  in [VB-Cable](https://vb-audio.com/Cable/). In Discord oder im Spiel „CABLE Output“ als Mikrofon wählen, dann hören die
  anderen die Musik mit. Lautstärke getrennt einstellbar, auf Wunsch wird die Musik leiser, solange du redest.
- **Oberfläche:** WPF, Layout in `src/*.xaml`, wird in die EXE eingebettet.
- Einstellungen und Sprüche liegen in `bin\data`, der Puffer in `<Speicherort>\.buffer`.

## Wenn etwas nicht stimmt

Knopf **Diagnose**: Pegel aller Quellen, aufgenommene Programme, Spruch-Abstand live, Clip-Analyse (Aussetzer,
stille Spuren, doppeltes Mikrofon). `bin\data\log.txt` hält alles fest, `bin\data\triggers` die letzten 50 Auslöser zum Anhören.

    bin\ClipRecorder.exe --analyze clip.mp4 > analyse.txt

## Testen

    bin\ClipRecorder.exe --selftest > test.txt
    bin\ClipRecorder.exe --record C:\Temp\cliptest 20 > test.txt
