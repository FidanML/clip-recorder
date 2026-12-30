using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

// Sound fingerprint: MFCC + deltas, 10 ms steps, 16 kHz mono.
static class Mfcc
{
    const int Win = 400, N = 512, Mels = 26, Ceps = 12;
    public const int Hop = 160, Dim = Ceps * 2;
    static readonly double[] window = Enumerable.Range(0, Win).Select(i => 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Win - 1))).ToArray();
    static readonly double[,] mel = MelBank();

    static double[,] MelBank()
    {
        Func<double, double> toMel = f => 2595 * Math.Log10(1 + f / 700), toHz = m => 700 * (Math.Pow(10, m / 2595) - 1);
        double lo = toMel(100), hi = toMel(7000);
        var hz = Enumerable.Range(0, Mels + 2).Select(i => toHz(lo + (hi - lo) * i / (Mels + 1))).ToArray();
        var bank = new double[Mels, N / 2 + 1];
        for (int m = 0; m < Mels; m++)
            for (int k = 0; k <= N / 2; k++)
            {
                double f = k * 16000.0 / N;
                bank[m, k] = Math.Max(0, Math.Min((f - hz[m]) / (hz[m + 1] - hz[m]), (hz[m + 2] - f) / (hz[m + 2] - hz[m + 1])));
            }
        return bank;
    }

    public static float[][] Compute(float[] x)
    {
        int frames = Math.Max(0, (x.Length - Win) / Hop + 1);
        var c = new float[frames][];
        var re = new double[N]; var im = new double[N]; var e = new double[Mels];
        for (int t = 0; t < frames; t++)
        {
            Array.Clear(re, 0, N); Array.Clear(im, 0, N);
            for (int i = 0; i < Win; i++)
            {
                int p = t * Hop + i;
                re[i] = (x[p] - (p > 0 ? 0.97 * x[p - 1] : 0)) * window[i];
            }
            Fft(re, im);
            for (int m = 0; m < Mels; m++)
            {
                double s = 0;
                for (int k = 0; k <= N / 2; k++) if (mel[m, k] > 0) s += mel[m, k] * (re[k] * re[k] + im[k] * im[k]);
                e[m] = Math.Log(s + 1e-4); // floor hides quiet background noise
            }
            c[t] = new float[Dim + 1];
            double power = 0;
            for (int i = 0; i < Win; i++) power += x[t * Hop + i] * x[t * Hop + i];
            c[t][Dim] = (float)Math.Log(power / Win + 1e-9); // loudness, only tells speech from pauses
            for (int q = 1; q <= Ceps; q++)
            {
                double s = 0;
                for (int m = 0; m < Mels; m++) s += e[m] * Math.Cos(Math.PI * q * (m + 0.5) / Mels);
                c[t][q - 1] = (float)(s * Math.Sqrt(2.0 / Mels) * (1 + 11 * Math.Sin(Math.PI * q / 22)) / 10);
            }
        }
        return Normalize(c);
    }

    // Subtracts the average of the speech within +-0.6 s, so microphone and room colour cancel out. Then adds deltas.
    static float[][] Normalize(float[][] c)
    {
        int n = c.Length;
        var r = new float[n][];
        for (int t = 0; t < n; t++)
        {
            int a = Math.Max(0, t - 60), b = Math.Min(n, t + 61), used = 0;
            float loud = float.MinValue;
            for (int i = a; i < b; i++) loud = Math.Max(loud, c[i][Dim]);
            Func<int, bool> speech = i => IsSpeech(c[i]) && c[i][Dim] > loud - 5;
            for (int i = a; i < b; i++) if (speech(i)) used++;
            bool all = used < 8;
            if (all) used = b - a;
            var mean = new double[Ceps];
            for (int i = a; i < b; i++) if (all || speech(i)) for (int d = 0; d < Ceps; d++) mean[d] += c[i][d];
            r[t] = new float[Dim + 1];
            for (int d = 0; d < Ceps; d++) r[t][d] = (float)(c[t][d] - mean[d] / used);
            r[t][Dim] = c[t][Dim];
        }
        for (int t = 0; t < n; t++)
            for (int d = 0; d < Ceps; d++)
                r[t][Ceps + d] = 0.75f * (r[Math.Min(t + 2, n - 1)][d] - r[Math.Max(t - 2, 0)][d]);
        return r;
    }

    public static bool IsSpeech(float[] frame) { return frame[Dim] > -11; }

    public static double Distance(float[] a, float[] b)
    {
        double s = 0;
        for (int d = 0; d < Dim; d++) { double z = a[d] - b[d]; s += z * z; }
        return Math.Sqrt(s);
    }

    public static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { var a = re[i]; re[i] = re[j]; re[j] = a; a = im[i]; im[i] = im[j]; im[j] = a; }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double wr = Math.Cos(2 * Math.PI / len), wi = -Math.Sin(2 * Math.PI / len);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi; re[a] += xr; im[a] += xi;
                    double z = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = z;
                }
            }
        }
    }
}

// A phrase the user taught by saying it a few times. No model, no language: it only compares sound.
// Score = how badly the takes fit, relative to how well the user's own normal speech fits the same moment.
// That second half matters: without it, everything the same person says looks similar.
class Phrase
{
    public string Name;
    public double WorstOwn, BestOther; // calibration result: smaller score = more similar
    public bool Reliable { get { return BestOther > WorstOwn * 1.12; } }
    readonly List<float[][]> templates = new List<float[][]>();
    readonly float[][] normal;
    readonly int maxLen;
    const int Settle = 30; // frames of sound after the phrase before judging it
    public double WindowSeconds { get { return (maxLen * 1.6 + 100 + Settle) / 100; } }

    public static double Rms(float[] x, int from, int n)
    {
        double s = 0; int e = Math.Min(x.Length, from + n);
        for (int i = from; i < e; i++) s += x[i] * x[i];
        return Math.Sqrt(s / Math.Max(1, e - from));
    }

    // Frame range of the spoken part. Null when nothing was said.
    public static int[] Trim(float[] x)
    {
        const int B = 320; // 20 ms = 2 frames
        int n = x.Length / B;
        if (n < 10) return null;
        var e = Enumerable.Range(0, n).Select(i => Rms(x, i * B, B)).ToArray();
        double peak = e.Max(), floor = e.OrderBy(v => v).ElementAt(n / 10);
        if (peak < 0.004 || peak < floor * 4) return null;
        double limit = Math.Max(peak * 0.06, floor * 2.5);
        int a = Array.FindIndex(e, v => v > limit), b = Array.FindLastIndex(e, v => v > limit);
        if (b - a < 12) return null; // under a quarter second is a click, not a phrase
        return new[] { Math.Max(0, a - 2) * 2, Math.Min(n - 1, b + 2) * 2 };
    }

    public Phrase(string name, List<float[]> takes, float[] normalSpeech)
    {
        Name = name;
        var raw = new List<float[][]>();
        foreach (var x in takes)
        {
            var range = Trim(x);
            if (range == null) continue;
            var f = Mfcc.Compute(x);
            raw.Add(f);
            templates.Add(f.Skip(range[0]).Take(range[1] - range[0]).ToArray());
        }
        if (templates.Count < 3) throw new Exception("Zu wenige brauchbare Aufnahmen für \"" + name + "\"");
        maxLen = templates.Max(t => t.Length);

        var speech = Mfcc.Compute(normalSpeech);
        normal = speech.Where(Mfcc.IsSpeech).ToArray();
        if (normal.Length < 200) throw new Exception("Zu wenig normales Reden aufgenommen (mindestens ein paar Sätze)");

        // Each take against the others shows how much the user varies.
        var own = raw.Select((f, i) => Best(f, normal, i, 0, f.Length)).OrderBy(d => d).ToList();
        WorstOwn = own[own.Count - (own.Count >= 5 ? 2 : 1)]; // one botched take must not spoil the limit
        // Normal speech shows what must not match. Judged half against half, never against itself.
        int mid = speech.Length / 2;
        var h1 = speech.Take(mid).ToArray(); var h2 = speech.Skip(mid).ToArray();
        BestOther = Math.Min(Best(h1, h2.Where(Mfcc.IsSpeech).ToArray(), -1, 0, h1.Length), Best(h2, h1.Where(Mfcc.IsSpeech).ToArray(), -1, 0, h2.Length));
        if (double.IsInfinity(BestOther)) BestOther = WorstOwn * 1.4;
    }

    public double Limit(double sensitivity) // 0 = strict, 1 = eager
    {
        double half = Math.Max(BestOther - WorstOwn, WorstOwn * 0.1) / 2;
        return WorstOwn + half + (sensitivity - 0.5) * 2 * half;
    }

    // Best match anywhere in a recording.
    public double Scan(float[] x) { var f = Mfcc.Compute(x); return Best(f, normal, -1, 0, f.Length); }

    // Looks for a phrase that ended just now. Neighbouring calls overlap, so none is missed.
    public double Live(float[] x)
    {
        var f = Mfcc.Compute(x);
        return Best(f, normal, -1, f.Length - Settle - 15, f.Length - Settle);
    }

    // Lowest score of any match ending in [from, to).
    double Best(float[][] w, float[][] background, int skip, int from, int to)
    {
        from = Math.Max(0, from);
        var ends = Enumerable.Range(from, Math.Max(0, to - from))
            .Where(j => Enumerable.Range(j - 10, 20).Count(k => k >= 0 && k < w.Length && Mfcc.IsSpeech(w[k])) > 3).ToArray();
        if (ends.Length == 0 || background.Length == 0) return double.PositiveInfinity;

        // How well ordinary speech explains each moment: mean of the 5 nearest normal frames.
        var g = new double[w.Length];
        for (int j = 0; j < w.Length; j++)
        {
            var near = new double[5];
            for (int k = 0; k < 5; k++) near[k] = double.PositiveInfinity;
            foreach (var n in background)
            {
                double d = Mfcc.Distance(w[j], n);
                if (d >= near[4]) continue;
                int k = 4;
                while (k > 0 && near[k - 1] > d) { near[k] = near[k - 1]; k--; }
                near[k] = d;
            }
            g[j] = near.Where(d => !double.IsInfinity(d)).Average();
        }
        var costs = templates.Where((t, i) => i != skip).Select(t => Dtw(t, w, g)).ToList();
        return ends.Min(j => costs.Select(c => c[j]).OrderBy(c => c).Take(2).Average()); // two takes must agree
    }

    // Dynamic time warping: cost of the phrase ending at each frame, spoken faster or slower.
    static double[] Dtw(float[][] tpl, float[][] w, double[] g)
    {
        int m = w.Length;
        double[] prev = new double[m], cur = new double[m];
        for (int i = 0; i < tpl.Length; i++)
        {
            for (int j = 0; j < m; j++)
            {
                double s = Mfcc.Distance(tpl[i], w[j]) - g[j] + 3;
                if (i == 0) { cur[j] = s; continue; }
                double best = prev[j] + 0.5 * s; // standing still costs extra
                if (j > 0) best = Math.Min(best, prev[j - 1]);
                if (j > 1) best = Math.Min(best, prev[j - 2] + 0.25 * s);
                cur[j] = best + s;
            }
            var tmp = prev; prev = cur; cur = tmp;
        }
        for (int j = 0; j < m; j++) prev[j] /= tpl.Length;
        return prev;
    }

    // Storage: <root>\<phrase>\take_N.wav and normal.wav
    public static void Save(string root, string name, List<float[]> takes, float[] normal)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        for (int i = 0; i < takes.Count; i++) WriteWav(Path.Combine(dir, "take_" + (i + 1) + ".wav"), takes[i]);
        WriteWav(Path.Combine(dir, "normal.wav"), normal);
    }

    public static List<Phrase> LoadAll(string root)
    {
        var list = new List<Phrase>();
        if (!Directory.Exists(root)) return list;
        foreach (var dir in Directory.GetDirectories(root))
            try
            {
                var takes = Directory.GetFiles(dir, "take_*.wav").Select(ReadWav).ToList();
                list.Add(new Phrase(Path.GetFileName(dir), takes, ReadWav(Path.Combine(dir, "normal.wav"))));
            }
            catch (Exception e) { Log.Write("Spruch " + Path.GetFileName(dir) + ": " + e.Message); }
        return list;
    }

    public static void WriteWav(string path, float[] x)
    {
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write("RIFF".ToCharArray()); w.Write(36 + x.Length * 2); w.Write("WAVEfmt ".ToCharArray());
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
            w.Write("data".ToCharArray()); w.Write(x.Length * 2);
            foreach (var v in x) w.Write((short)(Math.Max(-1, Math.Min(1, v)) * 32767));
        }
    }

    static float[] ReadWav(string path) // only reads files written above
    {
        var b = File.ReadAllBytes(path);
        var x = new float[(b.Length - 44) / 2];
        for (int i = 0; i < x.Length; i++) x[i] = BitConverter.ToInt16(b, 44 + i * 2) / 32768f;
        return x;
    }
}

// Listens to the microphone ring ten times a second.
class PhraseListener : IDisposable
{
    public class Meter { public string Name; public double Now, Best, Limit, BestAt; public double[] History = new double[300]; public int Count; } // 30 s of scores
    public readonly List<Meter> Meters = new List<Meter>(); // for the diagnosis window
    readonly Thread thread;
    volatile bool stop;

    public PhraseListener(AudioRing mic, List<Phrase> phrases, Func<double> sensitivity, Action<string> heard)
    {
        foreach (var p in phrases) Meters.Add(new Meter { Name = p.Name, Now = 99, Best = 99 });
        thread = new Thread(() =>
        {
            double quietUntil = 0;
            while (!stop)
            {
                Thread.Sleep(100);
                double now = Clock.Now - 0.05;
                if (now < quietUntil) continue;
                for (int i = 0; i < phrases.Count; i++)
                {
                    var p = phrases[i]; var m = Meters[i];
                    var x = mic.ReadMono16k(now - p.WindowSeconds, now);
                    double d = Math.Min(99, p.Live(x)), limit = p.Limit(sensitivity());
                    m.Now = d; m.Limit = limit; m.History[m.Count % m.History.Length] = d; m.Count++;
                    if (d < m.Best || now - m.BestAt > 10) { m.Best = d; m.BestAt = now; }
                    if (d > limit) continue;
                    string why = "\"" + p.Name + "\" " + d.ToString("F2") + " (Grenze " + limit.ToString("F2") + ")";
                    Log.Write("Gehört: " + why);
                    KeepSample(p.Name, d, x);
                    quietUntil = now + 3;
                    heard(why);
                    break;
                }
            }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    // What the detector heard, so a false alarm can be listened to later.
    static void KeepSample(string name, double score, float[] x)
    {
        try
        {
            Directory.CreateDirectory(Log.Triggers);
            Phrase.WriteWav(Path.Combine(Log.Triggers, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + name + "_" + score.ToString("F2") + ".wav"), x);
            foreach (var old in Directory.GetFiles(Log.Triggers, "*.wav").OrderByDescending(f => f).Skip(50)) File.Delete(old);
        }
        catch (Exception e) { Log.Write("Hörprobe: " + e.Message); }
    }

    public void Dispose() { stop = true; thread.Join(2000); }
}
