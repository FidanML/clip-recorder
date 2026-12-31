using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

// Where the voice chat mix is played, and which microphone the user then picks in Discord or the game.
// Windows only offers real recording devices as microphones, so the mix needs a virtual audio device that is already there.
class MixRoute
{
    public string OutputId, OutputName, MicName = "", Product = "";
    public bool Mixer;   // the product mixes the real microphone in by itself (Wave Link, Voicemeeter, Sonar)
    public bool SendMic; // whether our mix carries the microphone

    static bool Has(string s, params string[] parts) { return parts.All(p => s.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0); }
    static string First(List<KeyValuePair<string, string>> list, Func<string, bool> match) { return list.Select(d => d.Value).FirstOrDefault(match) ?? ""; }

    // What "automatic" may pick, best first. A plain cable wins: it carries everything and nothing can end up twice.
    // Of a mixer only the channel meant for extra sound is taken, never "System" or "Game", which the user routes himself.
    static readonly Func<string, bool>[] Auto =
    {
        n => n.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase),
        n => Has(n, "CABLE", "Input"),
        n => Has(n, "Virtual Audio Cable") && !Has(n, "VB-Audio"),
        n => Has(n, "SFX", "Elgato") || Has(n, "Wave Link", "SFX"),
        n => Has(n, "VoiceMeeter", "Aux", "In"),
        n => Has(n, "VoiceMeeter", "In"),
        n => Has(n, "SteelSeries Sonar", "Aux"),
    };

    // Recognises the product behind a playback device; null when it is none that leads to a microphone.
    static MixRoute Describe(KeyValuePair<string, string> o, List<KeyValuePair<string, string>> mics)
    {
        string n = o.Value;
        var r = new MixRoute { OutputId = o.Key, OutputName = n };
        if (Has(n, "CABLE", "Input")) { r.Product = "VB-Cable"; r.MicName = First(mics, m => Has(m, "CABLE", "Output")); }
        else if (Has(n, "Virtual Audio Cable") && !Has(n, "VB-Audio")) { r.Product = "Virtual Audio Cable"; r.MicName = First(mics, m => m.Equals(n, StringComparison.OrdinalIgnoreCase)); }
        else if (Has(n, "Elgato Virtual Audio") || Has(n, "Wave Link")) { r.Product = "Elgato Wave Link"; r.Mixer = true; r.MicName = First(mics, m => Has(m, "Stream Mix") || Has(m, "Wave Link", "Stream")); }
        else if (Has(n, "VoiceMeeter")) { r.Product = "Voicemeeter"; r.Mixer = true; r.MicName = First(mics, m => Has(m, "VoiceMeeter") && (Has(m, "Output") || Has(m, "Out B1"))); }
        else if (Has(n, "SteelSeries Sonar")) { r.Product = "SteelSeries Sonar"; r.Mixer = true; r.MicName = First(mics, m => Has(m, "SteelSeries Sonar", "Stream")); }
        else return null;
        return r.MicName == "" ? null : r;
    }

    // chosen = device id from the settings, "" = automatic.
    public static MixRoute Find(string chosen, List<KeyValuePair<string, string>> outputs, List<KeyValuePair<string, string>> mics, bool micToMixer)
    {
        MixRoute r = null;
        var picked = outputs.FirstOrDefault(o => o.Key == chosen);
        if (chosen != "" && picked.Key != null) r = Describe(picked, mics) ?? new MixRoute { OutputId = picked.Key, OutputName = picked.Value };
        else
            foreach (var want in Auto)
            {
                var o = outputs.FirstOrDefault(d => want(d.Value));
                if (o.Key != null && (r = Describe(o, mics)) != null) break;
            }
        if (r != null) r.SendMic = !r.Mixer || micToMixer;
        return r;
    }
}

// Sends chosen programs (YouTube, Spotify ...), and the microphone where needed, into a virtual audio device.
// In Discord or the game the user picks that device's microphone, so the others hear the music too.
// The user still hears the programs on the headset as before, only a copy goes out.
class MicMix : IDisposable
{
    public const string CableUrl = "https://vb-audio.com/Cable/";
    public const string Missing = "kein virtuelles Audiogerät gefunden";
    const int Rate = AudioRing.Rate;
    const int Keep = Rate / 8, Trim = Rate / 25; // more than 125 ms waiting gets cut back to 40 ms, so the delay never grows

    // Samples of one source, waiting to be mixed. Written by its capture thread, read by the output thread.
    class Fifo
    {
        readonly short[] buf = new short[Rate * 2];
        int read, count; // in frames
        public volatile float Level;
        public void Write(byte[] data, int frames)
        {
            lock (buf)
                for (int i = 0; i < frames; i++)
                {
                    if (count == Rate) { read = (read + 1) % Rate; count--; }
                    int k = (read + count) % Rate * 2;
                    buf[k] = BitConverter.ToInt16(data, i * 4); buf[k + 1] = BitConverter.ToInt16(data, i * 4 + 2);
                    count++;
                }
        }
        // Adds up to n frames into acc; missing frames stay silent.
        public void MixInto(float[] acc, int n, float gain)
        {
            lock (buf)
            {
                if (count > Keep) { read = (read + count - Trim) % Rate; count = Trim; }
                int take = Math.Min(n, count);
                for (int i = 0; i < take; i++)
                {
                    int k = (read + i) % Rate * 2;
                    acc[i * 2] += buf[k] * gain; acc[i * 2 + 1] += buf[k + 1] * gain;
                }
                read = (read + take) % Rate; count -= take;
            }
        }
    }

    readonly Fifo mic = new Fifo();
    readonly List<KeyValuePair<string, Fifo>> apps = new List<KeyValuePair<string, Fifo>>();
    readonly List<AudioCapture> captures = new List<AudioCapture>();
    readonly Thread output;
    readonly string outputId;
    volatile bool stop;
    float duck = 1;

    public volatile string Status = "startet", Device = "";
    public volatile MixRoute Route;
    public volatile bool MicToMixer; // send the microphone even though the mixer product has it already
    public volatile float MicGain = 1, AppGain = 0.5f, OutLevel;
    public volatile bool Duck = true;

    public float MicLevel { get { return mic.Level; } }
    public List<KeyValuePair<string, float>> AppLevels() { lock (apps) return apps.Select(a => new KeyValuePair<string, float>(a.Key, a.Value.Level)).ToList(); }
    public IEnumerable<AudioCapture> Captures { get { return captures; } }

    public MicMix(string micId, string[] appNames, string outputId)
    {
        this.outputId = outputId ?? "";
        GameAudio.SelfPlays = true; // our sound must not end up in the clip's game track
        captures.Add(new AudioCapture(Source.Mic, micId, (t, data, n) => Feed(mic, data, n)));
        foreach (var name in appNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var f = new Fifo();
            lock (apps) apps.Add(new KeyValuePair<string, Fifo>(name, f));
            captures.Add(new AudioCapture(Source.OnlyApp, name, (t, data, n) => Feed(f, data, n)));
        }
        output = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.Highest };
        output.Start();
        Log.Write("Voice-Chat-Mix an: Mikrofon" + (appNames.Length == 0 ? "" : " + " + string.Join(", ", appNames)));
    }

    static void Feed(Fifo f, byte[] data, int frames)
    {
        f.Write(data, frames);
        int peak = 0;
        for (int i = 0; i < frames * 4; i += 16) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(data, i)));
        f.Level = Math.Max(peak / 32768f, f.Level * 0.9f);
    }

    void Loop()
    {
        while (!stop)
        {
            try { Render(); }
            catch (Exception e) { Status = "Fehler: " + e.Message; Log.Write("Voice-Chat-Mix: " + e.Message); }
            OutLevel = 0;
            for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
        }
    }

    void Render()
    {
        var route = MixRoute.Find(outputId, Wasapi.Outputs(), Wasapi.Mics(), MicToMixer);
        Route = route;
        if (route == null) { Status = Missing; return; }
        string id = route.OutputId;
        Device = route.OutputName;
        var client = Wasapi.OpenDevice(id);
        var fmt = new WAVEFORMATEX { wFormatTag = 1, nChannels = 2, nSamplesPerSec = Rate, wBitsPerSample = 16, nBlockAlign = 4, nAvgBytesPerSec = Rate * 4 };
        int flags = 0x00040000 | unchecked((int)0x80000000) | 0x08000000; // event callback, auto-convert, good resampler
        using (var ready = new AutoResetEvent(false))
        {
            Wasapi.Check(client.Initialize(0, flags, 300000, 0, ref fmt, IntPtr.Zero)); // 30 ms buffer
            Wasapi.Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            int size;
            Wasapi.Check(client.GetBufferSize(out size));
            object svc; var iid = typeof(IAudioRenderClient).GUID;
            Wasapi.Check(client.GetService(ref iid, out svc));
            var render = (IAudioRenderClient)svc;
            var acc = new float[size * 2]; var bytes = new byte[size * 4];
            IntPtr data;
            Wasapi.Check(render.GetBuffer(size, out data)); Wasapi.Check(render.ReleaseBuffer(size, 2)); // start with silence
            Wasapi.Check(client.Start());
            Status = "ok";
            Log.Write("Voice-Chat-Mix spielt auf: " + Device + (route.SendMic ? " (mit Mikrofon)" : " (ohne Mikrofon, das mischt " + route.Product + ")"));
            double nextCheck = Clock.Now + 3;
            try
            {
                while (!stop)
                {
                    ready.WaitOne(200);
                    int padding;
                    Wasapi.Check(client.GetCurrentPadding(out padding));
                    int n = size - padding;
                    if (n <= 0) continue;
                    Array.Clear(acc, 0, n * 2);
                    // Talking pushes the programs down to a third, so the voice stays clear.
                    float want = Duck && mic.Level * MicGain > 0.06f ? 0.33f : 1f;
                    duck += (want - duck) * (want < duck ? 0.5f : 0.05f);
                    mic.MixInto(acc, n, route.SendMic ? MicGain : 0); // always drained, its level also drives the ducking
                    lock (apps) foreach (var a in apps) a.Value.MixInto(acc, n, AppGain * duck);
                    int peak = 0;
                    for (int i = 0; i < n * 2; i++)
                    {
                        int v = (int)Math.Max(-32768, Math.Min(32767, acc[i]));
                        bytes[i * 2] = (byte)v; bytes[i * 2 + 1] = (byte)(v >> 8);
                        if (Math.Abs(v) > peak) peak = Math.Abs(v);
                    }
                    OutLevel = Math.Max(peak / 32768f, OutLevel * 0.9f);
                    Wasapi.Check(render.GetBuffer(n, out data));
                    Marshal.Copy(bytes, 0, data, n * 4);
                    Wasapi.Check(render.ReleaseBuffer(n, 0));
                    if (Clock.Now > nextCheck)
                    {
                        nextCheck = Clock.Now + 3;
                        var now = MixRoute.Find(outputId, Wasapi.Outputs(), Wasapi.Mics(), MicToMixer);
                        if (now == null || now.OutputId != id || now.SendMic != route.SendMic) return; // device gone or settings changed
                    }
                }
            }
            finally { client.Stop(); Marshal.ReleaseComObject(render); Marshal.ReleaseComObject(client); }
        }
    }

    public void Dispose()
    {
        stop = true; output.Join(2000);
        foreach (var c in captures) c.Dispose();
        GameAudio.SelfPlays = false;
        Log.Write("Voice-Chat-Mix aus");
    }
}
