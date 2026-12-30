using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

// Sends the microphone together with chosen programs (YouTube, Spotify ...) into a virtual cable, usually VB-Cable.
// In Discord or the game the user picks "CABLE Output" as microphone, so the others hear the music too.
// The user still hears the programs on the headset as before, only the copy goes into the cable.
class MicMix : IDisposable
{
    public const string CableUrl = "https://vb-audio.com/Cable/";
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

    // Finds the cable: a chosen device, otherwise the first output whose name starts with "CABLE Input".
    public static string FindCable(string chosen)
    {
        var outs = Wasapi.Outputs();
        if (chosen != "" && outs.Any(o => o.Key == chosen)) return chosen;
        var cable = outs.FirstOrDefault(o => o.Value.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase))
            .Key ?? outs.FirstOrDefault(o => o.Value.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0 && o.Value.IndexOf("Input", StringComparison.OrdinalIgnoreCase) >= 0).Key;
        return cable;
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
        string id = FindCable(outputId);
        if (id == null) { Status = "VB-Cable nicht gefunden"; return; }
        Device = Wasapi.OutputName(id);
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
            Log.Write("Voice-Chat-Mix spielt auf: " + Device);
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
                    mic.MixInto(acc, n, MicGain);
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
                    if (Clock.Now > nextCheck) { nextCheck = Clock.Now + 3; if (FindCable(outputId) != id) return; } // device gone or changed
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
