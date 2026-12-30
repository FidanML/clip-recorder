using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Examines a saved clip: ClipRecorder.exe --analyze clip.mp4
static class ClipAnalysis
{
    const int Rate = 16000;

    public static string Run(string file)
    {
        var r = new StringBuilder();
        r.AppendLine("Clip: " + Path.GetFileName(file) + ", " + new FileInfo(file).Length / 1000000 + " MB");
        string meta = Encoding.UTF8.GetString(FFmpeg.Output("-i \"" + file + "\" -f ffmetadata -"));
        var why = Regex.Match(meta, "^comment=(.*)$", RegexOptions.Multiline);
        r.AppendLine(why.Success ? why.Groups[1].Value.Replace("\\", "").Trim() : "Auslöser: unbekannt (älterer Clip)");

        // Picture: time stamps of every frame, without decoding.
        var times = new List<double>(); double unit = 0;
        foreach (var line in Encoding.ASCII.GetString(FFmpeg.Output("-i \"" + file + "\" -map 0:v -c copy -f framecrc -")).Split('\n'))
        {
            var tb = Regex.Match(line, @"^#tb 0: (\d+)/(\d+)");
            if (tb.Success) unit = double.Parse(tb.Groups[1].Value) / double.Parse(tb.Groups[2].Value);
            var c = line.Split(',');
            if (!line.StartsWith("#") && c.Length > 3) times.Add(long.Parse(c[2].Trim(), CultureInfo.InvariantCulture) * unit);
        }
        if (times.Count < 2) return r.Append("Kein Bild im Clip").ToString();
        times.Sort();
        double len = times[times.Count - 1] - times[0], normal = len / (times.Count - 1);
        var gaps = times.Skip(1).Select((t, i) => new { At = times[i], Len = t - times[i] }).Where(g => g.Len > normal * 2.5).ToList();
        r.AppendLine("Bild: " + len.ToString("F1") + " s, " + (1 / normal).ToString("F1") + " Bilder/s, " +
            (gaps.Count == 0 ? "keine Aussetzer" : gaps.Count + " Aussetzer, längster " + gaps.Max(g => g.Len).ToString("F2") + " s bei " + gaps.OrderByDescending(g => g.Len).First().At.ToString("F1") + " s"));

        // Tracks: 0 = mix, then the single sources; the microphone is always last.
        var names = new List<string>(); var tracks = new List<float[]>();
        string info; bool ok;
        info = FFmpeg.Run("-loglevel info -i \"" + file + "\"", out ok); // "no output file" is expected, the stream list is what counts
        foreach (Match m in Regex.Matches(info, @"Stream #0:\d+.*?: Audio:[\s\S]*?handler_name\s*: (.*)")) names.Add(m.Groups[1].Value.Trim());
        for (int i = 0; i < names.Count; i++)
        {
            var raw = FFmpeg.Output("-i \"" + file + "\" -map 0:a:" + i + " -ac 1 -ar " + Rate + " -f s16le -");
            var x = new float[raw.Length / 2];
            for (int k = 0; k < x.Length; k++) x[k] = BitConverter.ToInt16(raw, k * 2) / 32768f;
            tracks.Add(x);
            double peak = x.Length == 0 ? 0 : x.Max(v => Math.Abs(v));
            int active = 0, secs = x.Length / Rate;
            for (int s = 0; s < secs; s++) if (Phrase.Rms(x, s * Rate, Rate) > 0.002) active++;
            r.AppendLine("Ton " + (i + 1) + " " + (names[i] == "SoundHandler" ? "(ohne Namen)" : names[i]) + ": " + (peak < 0.001 ? "STILL" : "Ton in " + active + " von " + secs + " s, Spitze " + (peak * 100).ToString("F0") + " %") +
                (peak > 0.99 ? ", ÜBERSTEUERT" : ""));
        }
        for (int i = 1; i + 1 < tracks.Count; i++)
        {
            double lag; int hit, all;
            Echo(tracks[i], tracks[tracks.Count - 1], out lag, out hit, out all);
            string who = "Mikrofon in Tonspur " + (i + 1) + ": ";
            r.AppendLine(who + (all == 0 ? "nicht prüfbar, Mikrofon war still" : hit * 3 > all && hit > 1
                ? "DOPPELT, um " + lag.ToString("F0") + " ms versetzt (" + hit + " von " + all + " Stellen). Ein Programm spielt dein Mikrofon ab."
                : "nicht doppelt (" + hit + " von " + all + " Stellen)"));
        }
        return r.ToString();
    }

    // Is b (microphone) contained in a? Phase correlation in 4 s pieces, lag within +-0.6 s.
    public static void Echo(float[] a, float[] b, out double lagMs, out int hit, out int all)
    {
        const int W = 4 * Rate, N = 131072, Max = Rate * 6 / 10;
        var lags = new List<double>(); all = 0;
        for (int at = 0; at + W <= Math.Min(a.Length, b.Length); at += W)
        {
            if (Phrase.Rms(b, at, W) < 0.003 || Phrase.Rms(a, at, W) < 0.0005) continue;
            all++;
            double[] ar = new double[N], ai = new double[N], br = new double[N], bi = new double[N];
            for (int i = 0; i < W; i++) { ar[i] = a[at + i]; br[i] = b[at + i]; }
            Mfcc.Fft(ar, ai); Mfcc.Fft(br, bi);
            for (int k = 0; k < N; k++)
            {
                double f = Math.Min(k, N - k) * (double)Rate / N, re = ar[k] * br[k] + ai[k] * bi[k], im = ai[k] * br[k] - ar[k] * bi[k];
                double m = f < 150 || f > 4000 ? 0 : 1 / (Math.Sqrt(re * re + im * im) + 1e-9);
                ar[k] = re * m; ai[k] = -im * m; // conjugate: forward transform then acts as the inverse
            }
            Mfcc.Fft(ar, ai);
            double best = 0, sq = 0; int where = 0;
            for (int l = -Max; l <= Max; l++) { double v = Math.Abs(ar[(l + N) % N]); sq += v * v; if (v > best) { best = v; where = l; } }
            if (best / Math.Sqrt(sq / (2 * Max + 1)) > 12) lags.Add(where * 1000.0 / Rate);
        }
        hit = lags.Count;
        lags.Sort();
        lagMs = hit == 0 ? 0 : lags[hit / 2];
    }
}
