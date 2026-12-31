using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;

// ClipRecorder.exe --selftest        ring buffer and phrase detector, no devices needed
// ClipRecorder.exe --record DIR SEC [ENCODER [EXCLUDED,PROGRAMS]]  records SEC seconds for real and cuts the last 10 into DIR
static class SelfTest
{
    static int failed;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) failed++; }

    public static int Run()
    {
        Ring(); Programs(); Routes(); Echo(); Detector();
        Console.WriteLine(failed == 0 ? "alles ok" : failed + " fehlgeschlagen");
        return failed;
    }

    static void Ring()
    {
        string path = Path.GetTempFileName();
        using (var r = new AudioRing(path, 2))
        {
            Func<short, byte[]> block = v => Enumerable.Repeat(BitConverter.GetBytes(v), 960).SelectMany(b => b).ToArray();
            Func<double, short> at = t => BitConverter.ToInt16(r.Read(t, t + 0.001), 0);
            for (int i = 0; i < 300; i++) r.Write(100 + i * 0.01 + (i % 3) * 0.002, block((short)(i + 1)), 480); // 3 s into a 2 s ring, with jitter
            Check(at(102.505) == 251, "Ring: neuester Ton an richtiger Zeit");
            Check(at(100.5) == 0, "Ring: Überschriebenes ist still");
            Check(at(103.5) == 0, "Ring: Zukunft ist still");
            r.Write(103.5, block(777), 480);
            Check(at(103.2) == 0 && at(103.505) == 777 && at(102.905) == 291, "Ring: Lücke wird Stille, Rest bleibt");
        }
    }

    static void Programs()
    {
        // explorer(1) > steam(2) > game(3); explorer > discord(4) > child(5); explorer > mixer(6); browser(7) alone
        var p = new Dictionary<int, Processes.Entry>();
        Action<int, int> add = (id, parent) => p[id] = new Processes.Entry { Parent = parent, Name = "" };
        add(1, 99); add(2, 1); add(3, 2); add(4, 1); add(5, 4); add(6, 1); add(7, 98);
        var got = GameAudio.Choose(p, new[] { 1, 2, 3, 5, 6, 7 }, id => id == 4 || id == 6);
        Check(got.SetEquals(new[] { 2, 7 }), "Programmauswahl: jedes einmal, ohne Sprach-App und Mixer");
    }

    static void Routes()
    {
        Func<string[], List<KeyValuePair<string, string>>> dev = names => names.Select(n => new KeyValuePair<string, string>("id:" + n, n)).ToList();
        var none = dev(new[] { "Lautsprecher (Realtek(R) Audio)" }); var noMics = dev(new[] { "Mikrofon (USB)" });
        Check(MixRoute.Find("", none, noMics, false) == null, "Mix-Ziel: ohne virtuelles Gerät keins");

        var cable = MixRoute.Find("", dev(new[] { "Lautsprecher (Realtek(R) Audio)", "CABLE Input (VB-Audio Virtual Cable)" }), dev(new[] { "Mikrofon (USB)", "CABLE Output (VB-Audio Virtual Cable)" }), false);
        Check(cable != null && cable.Product == "VB-Cable" && cable.SendMic && cable.MicName.StartsWith("CABLE Output"), "Mix-Ziel: VB-Cable mit Mikrofon");

        var waveOut = dev(new[] { "Headphones (2- Elgato Wave:3)", "System (Elgato Virtual Audio)", "Game (Elgato Virtual Audio)", "SFX (Elgato Virtual Audio)", "Stream Mix (Elgato Virtual Audio)" });
        var waveMics = dev(new[] { "Mic In (2- Elgato Wave:3)", "Personal Mix (Elgato Virtual Audio)", "Stream Mix (Elgato Virtual Audio)" });
        var wave = MixRoute.Find("", waveOut, waveMics, false);
        Check(wave != null && wave.OutputName.StartsWith("SFX") && !wave.SendMic && wave.MicName.StartsWith("Stream Mix"), "Mix-Ziel: Wave Link über SFX, ohne Mikrofon");
        Check(MixRoute.Find("", waveOut, waveMics, true).SendMic, "Mix-Ziel: Mikrofon auf Wunsch doch dabei");
        var both = MixRoute.Find("", waveOut.Concat(dev(new[] { "CABLE Input (VB-Audio Virtual Cable)" })).ToList(), waveMics.Concat(dev(new[] { "CABLE Output (VB-Audio Virtual Cable)" })).ToList(), false);
        Check(both.Product == "VB-Cable", "Mix-Ziel: Kabel geht vor Mixer");

        var meter = MixRoute.Find("", dev(new[] { "VoiceMeeter Input (VB-Audio VoiceMeeter VAIO)", "VoiceMeeter Aux Input (VB-Audio VoiceMeeter AUX VAIO)" }), dev(new[] { "VoiceMeeter Output (VB-Audio VoiceMeeter VAIO)" }), false);
        Check(meter != null && meter.OutputName.StartsWith("VoiceMeeter Aux") && meter.Mixer, "Mix-Ziel: Voicemeeter über Aux");
        var sonar = MixRoute.Find("", dev(new[] { "SteelSeries Sonar - Gaming (SteelSeries Sonar Virtual Audio Device)", "SteelSeries Sonar - Aux (SteelSeries Sonar Virtual Audio Device)" }), dev(new[] { "SteelSeries Sonar - Microphone (SteelSeries Sonar Virtual Audio Device)" }), false);
        Check(sonar == null, "Mix-Ziel: Sonar ohne Stream-Mikrofon zählt nicht");
        var manual = MixRoute.Find("id:Lautsprecher (Realtek(R) Audio)", none, noMics, false);
        Check(manual != null && manual.MicName == "" && manual.SendMic, "Mix-Ziel: von Hand gewähltes Gerät wird genommen");
    }

    static void Echo()
    {
        var mic = new float[16000 * 8]; var game = new float[mic.Length]; var clean = new float[mic.Length];
        for (int i = 0; i < mic.Length; i++) { mic[i] = (float)(rnd.NextDouble() - 0.5) * 0.2f; clean[i] = (float)(rnd.NextDouble() - 0.5) * 0.2f; }
        for (int i = 1344; i < mic.Length; i++) game[i] = clean[i] + mic[i - 1344] * 0.7f; // 84 ms later
        double lag; int hit, all;
        ClipAnalysis.Echo(game, mic, out lag, out hit, out all);
        Check(hit == all && Math.Abs(lag - 84) < 1, "Analyse findet doppeltes Mikrofon (84 ms)");
        ClipAnalysis.Echo(clean, mic, out lag, out hit, out all);
        Check(hit == 0 && all == 2, "Analyse meldet sauberen Ton nicht");
    }

    static readonly Random rnd = new Random(1);

    static float[] Say(string voice, string lang, string text, int rate, int pitch, double noise, double gain)
    {
        using (var s = new SpeechSynthesizer())
        using (var ms = new MemoryStream())
        {
            s.SelectVoice(voice);
            s.SetOutputToAudioStream(ms, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            s.SpeakSsml("<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='" + lang + "'><prosody rate='" +
                (rate >= 0 ? "+" : "") + rate + "%' pitch='" + (pitch >= 0 ? "+" : "") + pitch + "%'>" + text + "</prosody></speak>");
            var b = ms.ToArray();
            var x = new float[b.Length / 2 + 9600];
            for (int i = 0; i < x.Length; i++)
            {
                double v = i >= 4800 && i - 4800 < b.Length / 2 ? BitConverter.ToInt16(b, (i - 4800) * 2) / 32768.0 : 0;
                x[i] = (float)(v * gain + (rnd.NextDouble() - 0.5) * 2 * noise);
            }
            return x;
        }
    }

    static void Detector()
    {
        // Synthetic voices only approximate a person; this guards the maths, it does not prove real-life accuracy.
        const string Zira = "Microsoft Zira Desktop", Hedda = "Microsoft Hedda Desktop";
        var installed = new SpeechSynthesizer().GetInstalledVoices().Select(v => v.VoiceInfo.Name).ToList();
        if (installed.Contains(Zira))
            Phrase1(Zira, "en-US", "clip that",
                "So I was going to the store yesterday and then we decided to play another round. Watch out, there is one behind you. I think we should wait here for a moment and then push together.",
                new[] { "click that", "what is that", "keep that in mind", "I need some help over here", "clip", "skip that one", "they are coming from the left side", "let us go back to the base", "that was a really good shot", "please give me the ammo" });
        if (installed.Contains(Hedda))
            Phrase1(Hedda, "de-DE", "Oh mein Gott war das geil",
                "Ich gehe jetzt mal nach links und schaue, ob da noch jemand steht. Pass auf, hinter dir ist einer. Wir sollten hier kurz warten und dann zusammen losgehen.",
                new[] { "Oh mein Gott, was macht der da", "Das war nicht gut", "Hast du noch Munition", "Komm mal her zu mir", "Mein Gott ist das schlecht", "Ich brauche Hilfe, schnell", "Wir gehen jetzt in das Haus", "Der ist links hinter dem Baum" });
    }

    static void Phrase1(string voice, string lang, string text, string normal, string[] others)
    {
        int[] r = { 0, -12, 10, 6, -6 }, p = { 0, 5, -5, 8, -8 };
        var takes = r.Select((v, i) => Say(voice, lang, text, v, p[i], 0.001, 0.8)).ToList();
        var ph = new Phrase(text, takes, Say(voice, lang, normal, 0, 0, 0.001, 0.8));
        double limit = ph.Limit(0.5);
        Console.WriteLine("\"" + text + "\": eigene bis " + ph.WorstOwn.ToString("F2") + ", normales Reden ab " + ph.BestOther.ToString("F2") + ", Grenze " + limit.ToString("F2"));
        int hit = 0, n = 0;
        foreach (int rate in new[] { -15, -3, 4, 14 })
            foreach (int pitch in new[] { -10, 3, 12 })
                foreach (double noise in new[] { 0.001, 0.006 })
                {
                    double d = ph.Scan(Say(voice, lang, text, rate, pitch, noise, 0.6));
                    n++; if (d <= limit) hit++;
                }
        Check(hit >= n * 0.9, "erkannt " + hit + "/" + n);
        int wrong = 0;
        foreach (var o in others)
        {
            double d = ph.Scan(Say(voice, lang, o, 3, 2, 0.001, 0.8));
            if (d <= limit) { wrong++; Console.WriteLine("      Fehlalarm: \"" + o + "\" " + d.ToString("F2")); }
        }
        Check(wrong <= 1, "Fehlalarme " + wrong + "/" + others.Length);

        // Live path: normal speech, then the phrase, fed into a ring in real time.
        int heard = 0, early = 0; bool phraseSaid = false;
        using (var ring = new AudioRing(Path.GetTempFileName(), 30))
        using (new PhraseListener(ring, new List<Phrase> { ph }, () => 0.5, name => { if (phraseSaid) heard++; else early++; }))
        {
            Feed(ring, Say(voice, lang, others[1], 0, 0, 0.001, 0.8));
            phraseSaid = true;
            Feed(ring, Say(voice, lang, text, 3, 2, 0.001, 0.8));
            Thread.Sleep(500);
        }
        Check(early == 0 && heard == 1, "live genau einmal ausgelöst");
    }

    static void Feed(AudioRing ring, float[] x)
    {
        double start = Clock.Now;
        for (int i = 0; i + 160 <= x.Length; i += 160)
        {
            var b = new byte[1920];
            for (int k = 0; k < 960; k++) BitConverter.GetBytes((short)(x[i + k / 6] * 32767)).CopyTo(b, k * 2);
            double t = start + i / 16000.0;
            while (Clock.Now < t + 0.01) Thread.Sleep(2);
            ring.Write(t, b, 480);
        }
    }

    public static int Record(string dir, int seconds, string encoder, string[] excluded)
    {
        var cfg = new Config { Folder = dir, Encoder = encoder, ExcludedApps = excluded, BeforeSeconds = Math.Min(seconds, 10), AfterSeconds = 2 };
        cfg.Upgrade();
        string saved = null;
        using (var rec = new Recorder(cfg))
        {
            rec.ClipSaved += f => saved = f;
            Thread.Sleep(seconds * 1000);
            Console.WriteLine("Video " + rec.VideoStatus + " (" + rec.Encoder + "), Puffer " + rec.Buffered.ToString("F1") + " s, Spiel " + rec.Game.Status +
                ", " + string.Join(", ", rec.Voices.Select(v => v.Key + " " + v.Value.Status)) + ", Mikro " + rec.Mic.Status);
            rec.Clip("Test");
            for (int i = 0; i < 200 && saved == null; i++) Thread.Sleep(100);
        }
        return saved == null ? 1 : 0;
    }
}
