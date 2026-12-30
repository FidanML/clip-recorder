using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

// "Game and Windows" track: everything except the voice app.
// Mixer software (Wave Link, Voicemeeter ...) plays every sound, and the user's own voice, a second time.
// Windows can only leave out one program, so with a mixer running each program is captured on its own and summed here.
class GameAudio : AudioSource
{
    static readonly string[] Mixers = { "wavelink", "voicemeeter", "steelseriessonar", "goxlr", "nvidia broadcast" };
    const int Size = AudioRing.Rate * 2; // 2 s of summing space
    const double Delay = 0.25;           // wait for all programs before a moment is final

    class Tap { public AudioCapture Capture; public string Name; }

    readonly string[] ownTrack; // apps recorded on tracks of their own, so they stay out of this one
    readonly Func<string[]> excluded; // programs the user never wants to hear in a clip
    readonly int[] sum = new int[Size * 2];
    readonly Dictionary<int, Tap> taps = new Dictionary<int, Tap>(); // key 0 = everything except the voice app
    readonly Thread scan, pump;
    long done = (long)(Clock.Now * AudioRing.Rate);
    volatile bool stop;
    public volatile string Info = "";
    public static volatile bool SelfPlays; // this program plays sound itself (voice chat mix), which must stay out of the clip

    public List<KeyValuePair<string, float>> Levels() { lock (taps) return taps.Values.Select(t => new KeyValuePair<string, float>(t.Name, t.Capture.Level)).ToList(); }

    public GameAudio(string[] ownTrack, Func<string[]> excluded, AudioRing ring)
    {
        this.ownTrack = ownTrack; this.excluded = excluded; Ring = ring;
        pump = new Thread(Pump) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        scan = new Thread(Scan) { IsBackground = true };
        pump.Start(); scan.Start();
    }

    void Scan()
    {
        while (!stop)
        {
            try { Update(); }
            catch (Exception e) { Status = "Fehler: " + e.Message; Log.Write("Programme suchen: " + e.Message); }
            for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100);
        }
        foreach (var t in taps.Values) t.Capture.Dispose();
    }

    void Update()
    {
        var procs = Processes.Snapshot();
        string mixer;
        var want = Wanted(procs, out mixer);
        foreach (int pid in taps.Keys.Where(k => !want.Contains(k)).ToList())
        {
            Log.Write("Ton aus: " + taps[pid].Name);
            taps[pid].Capture.Dispose();
            lock (taps) taps.Remove(pid);
        }
        foreach (int pid in want.Where(k => !taps.ContainsKey(k)))
        {
            var cursor = new Cursor();
            Action<double, byte[], int> add = (time, data, n) => Add(cursor.Next(time, n), data, n);
            var tap = new Tap { Name = pid == 0 ? (ownTrack.Length == 0 ? "alles" : "alles außer " + ownTrack[0]) : procs[pid].Name };
            tap.Capture = pid == 0 ? new AudioCapture(Source.AllExceptApp, ownTrack.Length == 0 ? "" : ownTrack[0], add) : new AudioCapture(Source.OnlyPid, pid.ToString(), add);
            lock (taps) taps[pid] = tap;
            Log.Write("Ton an: " + tap.Name);
        }
        var broken = taps.Values.FirstOrDefault(t => t.Capture.Status.StartsWith("Fehler"));
        Status = broken != null ? broken.Name + ": " + broken.Capture.Status : "ok";
        Level = taps.Count == 0 ? 0 : taps.Values.Max(t => t.Capture.Level);
        Info = (mixer != null ? mixer + " erkannt, nehme Programme einzeln auf: " : taps.ContainsKey(0) ? "" : "Nehme Programme einzeln auf: ") +
            string.Join(", ", taps.Values.Select(t => t.Name + (t.Capture.Level > 0.01 ? " (Ton da)" : "")));
    }

    HashSet<int> Wanted(Dictionary<int, Processes.Entry> procs, out string mixer)
    {
        mixer = procs.Values.Select(p => p.Name).FirstOrDefault(IsMixer);
        var skip = excluded();
        // Windows can leave out only one program per capture. With more to leave out, programs are captured one by one too.
        // A capture of everything but one app includes this program, so with an own track and our own sound playing, go one by one as well.
        if (mixer == null && skip.Length == 0 && (ownTrack.Length == 0 || ownTrack.Length == 1 && !SelfPlays)) return new HashSet<int> { 0 };
        int self = Process.GetCurrentProcess().Id;
        // An own track holds one running copy of its app (the oldest, with everything it started).
        // Further copies of the same program stay in this track, so their sound is not lost.
        var own = new HashSet<int>(ownTrack.Select(AudioCapture.Oldest));
        return Choose(procs, Wasapi.PlayingPids(), p => p == self || IsMixer(procs[p].Name) || own.Contains(p)
            || skip.Contains(procs[p].Name, StringComparer.OrdinalIgnoreCase));
    }

    static bool IsMixer(string name) { return Mixers.Any(m => name.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0); }

    // A capture always includes child processes. So: never take a program whose children contain a banned one,
    // and never take a program whose parent is already taken, or it would be heard twice.
    // ponytail: parents come from process ids, which Windows may reuse; check start times if an app ever goes missing
    public static HashSet<int> Choose(Dictionary<int, Processes.Entry> procs, IEnumerable<int> playing, Func<int, bool> banned)
    {
        Func<int, List<int>> parents = pid =>
        {
            var up = new List<int>(); Processes.Entry e;
            while (procs.TryGetValue(pid, out e) && procs.ContainsKey(e.Parent) && !up.Contains(e.Parent) && up.Count < 50) { pid = e.Parent; up.Add(pid); }
            return up;
        };
        var aboveBanned = new HashSet<int>(procs.Keys.Where(banned).SelectMany(parents));
        var ok = playing.Where(p => procs.ContainsKey(p) && !banned(p) && !aboveBanned.Contains(p) && !parents(p).Any(banned)).ToList();
        return new HashSet<int>(ok.Where(p => !parents(p).Any(ok.Contains)));
    }

    void Add(long at, byte[] data, int frames)
    {
        lock (sum)
            for (int i = 0; i < frames; i++)
            {
                long t = at + i;
                if (t < done || t >= done + Size) continue;
                int k = (int)(t % Size) * 2;
                sum[k] += BitConverter.ToInt16(data, i * 4);
                sum[k + 1] += BitConverter.ToInt16(data, i * 4 + 2);
            }
    }

    void Pump()
    {
        var block = new byte[Size * 4];
        while (!stop)
        {
            Thread.Sleep(50);
            int n; long at;
            lock (sum)
            {
                at = done;
                n = (int)Math.Min(Size, (long)((Clock.Now - Delay) * AudioRing.Rate) - done);
                if (n <= 0) continue;
                for (int i = 0; i < n * 2; i++)
                {
                    int k = (int)((at * 2 + i) % (Size * 2)), v = Math.Max(-32768, Math.Min(32767, sum[k]));
                    sum[k] = 0;
                    block[i * 2] = (byte)v; block[i * 2 + 1] = (byte)(v >> 8);
                }
                done += n;
            }
            Ring.WriteAt(at, block, n);
        }
    }

    public override void Dispose() { stop = true; scan.Join(5000); pump.Join(1000); Ring.Dispose(); }
}

static class Processes
{
    public class Entry { public int Parent; public string Name; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public int dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    public static Dictionary<int, Entry> Snapshot()
    {
        var all = new Dictionary<int, Entry>();
        IntPtr h = CreateToolhelp32Snapshot(2, 0);
        var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf(typeof(PROCESSENTRY32)) };
        for (bool ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e))
            if (e.th32ProcessID != 0) all[e.th32ProcessID] = new Entry { Parent = e.th32ParentProcessID, Name = e.szExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? e.szExeFile.Substring(0, e.szExeFile.Length - 4) : e.szExeFile };
        CloseHandle(h);
        return all;
    }
}
