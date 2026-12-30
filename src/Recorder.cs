using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Log
{
    public static event Action<string> Line;
    public static readonly string FilePath = Path.Combine(Config.Data, "log.txt"), Triggers = Path.Combine(Config.Data, "triggers");
    static readonly object gate = new object();
    public static void Write(string s)
    {
        s = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
        Console.WriteLine(s);
        lock (gate)
            try
            {
                Directory.CreateDirectory(Config.Data);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 2000000) { File.Delete(FilePath + ".alt"); File.Move(FilePath, FilePath + ".alt"); }
                File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd ") + s + Environment.NewLine);
            }
            catch { } // logging must never stop a recording
        var h = Line; if (h != null) h(s);
    }
}

static class FFmpeg
{
    public static string Exe
    {
        get { var local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"); return File.Exists(local) ? local : "ffmpeg"; }
    }

    public static Process Start(string args, ProcessPriorityClass priority)
    {
        var p = new Process();
        p.StartInfo = new ProcessStartInfo(Exe, "-hide_banner -loglevel error " + args)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        p.Start();
        Job.Add(p);
        try { p.PriorityClass = priority; } catch { }
        return p;
    }

    // Raw stdout of a command.
    public static byte[] Output(string args)
    {
        using (var p = Start(args, ProcessPriorityClass.BelowNormal))
        using (var ms = new MemoryStream())
        {
            p.StandardInput.Close();
            p.ErrorDataReceived += delegate { };
            p.BeginErrorReadLine();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.WaitForExit();
            return ms.ToArray();
        }
    }

    // Runs to completion, returns stderr; ok tells success.
    public static string Run(string args, out bool ok, int timeoutMs = 0)
    {
        using (var p = Start(args, ProcessPriorityClass.BelowNormal))
        {
            var err = new StringBuilder();
            p.StandardInput.Close();
            p.OutputDataReceived += delegate { };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (timeoutMs > 0 && !p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch (InvalidOperationException) { }
                ok = false;
                return "keine Antwort nach " + timeoutMs / 1000 + " s";
            }
            p.WaitForExit();
            ok = p.ExitCode == 0;
            lock (err) return err.ToString().Trim();
        }
    }

    // Kills ffmpeg together with this program, even on a crash. Otherwise it would keep filling the disk.
    static class Job
    {
        [DllImport("kernel32.dll")] static extern IntPtr CreateJobObject(IntPtr sec, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, byte[] info, int len);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        static readonly IntPtr handle = Create();
        static IntPtr Create()
        {
            var h = CreateJobObject(IntPtr.Zero, null);
            var info = new byte[144]; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64)
            BitConverter.GetBytes(0x2000).CopyTo(info, 16); // KILL_ON_JOB_CLOSE
            SetInformationJobObject(h, 9, info, info.Length);
            return h;
        }
        public static void Add(Process p) { AssignProcessToJobObject(handle, p.Handle); }
    }
}

class Segment { public string File; public double Start, End; public string Size; public long Bytes; }

// Keeps the last minutes of screen video (2 s files) and audio (rings), and cuts clips out of them.
class Recorder : IDisposable
{
    class PendingClip { public double Start, End; public bool Cutting; public string Reason; }

    readonly Config cfg;
    readonly string buffer;
    readonly List<Segment> segments = new List<Segment>();
    readonly List<PendingClip> jobs = new List<PendingClip>();
    readonly Thread video;
    readonly ManualResetEvent stopping = new ManualResetEvent(false);
    Process ffmpeg;
    public readonly GameAudio Game;
    public readonly AudioCapture Mic;
    public readonly List<KeyValuePair<string, AudioCapture>> Voices = new List<KeyValuePair<string, AudioCapture>>(); // app name -> its own track

    public event Action<string> ClipSaved;
    public volatile string VideoStatus = "startet", Method = "", Encoder = "", LastError = "";
    public volatile int Restarts;
    bool useWgc = true;

    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(System.Drawing.Point p, int flags);

    public Recorder(Config cfg)
    {
        this.cfg = cfg;
        buffer = Path.Combine(cfg.Folder, ".buffer");
        Directory.CreateDirectory(buffer);
        foreach (var f in Directory.GetFiles(buffer, "seg_*.ts")) TryDelete(f); // leftovers of a crash
        foreach (var d in Directory.GetDirectories(buffer, "Clip_*")) try { Directory.Delete(d, true); } catch (Exception e) { Log.Write("Aufräumen: " + e.Message); }
        Log.Write("Aufnahme startet: " + cfg.BeforeSeconds + " s davor, " + cfg.AfterSeconds + " s danach, " + cfg.Fps + " fps, max. " + cfg.MaxMbit + " Mbit/s, Monitor " + cfg.Monitor);
        double keep = cfg.BeforeSeconds + cfg.AfterSeconds + 180;
        Game = new GameAudio(cfg.VoiceApps, () => cfg.ExcludedApps, new AudioRing(Path.Combine(buffer, "game.pcm"), keep));
        for (int i = 0; i < cfg.VoiceApps.Length; i++)
            Voices.Add(new KeyValuePair<string, AudioCapture>(cfg.VoiceApps[i], new AudioCapture(Source.OnlyApp, cfg.VoiceApps[i], new AudioRing(Path.Combine(buffer, "app_" + i + ".pcm"), keep))));
        Mic = new AudioCapture(Source.Mic, cfg.MicId, new AudioRing(Path.Combine(buffer, "mic.pcm"), keep));
        video = new Thread(VideoLoop) { IsBackground = true };
        video.Start();
    }

    public int Pending { get { lock (segments) return jobs.Count; } }
    public double FfmpegCpu { get { try { var p = ffmpeg; return p == null ? 0 : p.TotalProcessorTime.TotalSeconds; } catch (InvalidOperationException) { return 0; } } }

    public string Stats()
    {
        lock (segments)
        {
            if (segments.Count == 0) return "leer";
            var last = segments.Skip(Math.Max(0, segments.Count - 10)).ToList();
            double mbit = last.Sum(s => s.Bytes) * 8 / 1e6 / Math.Max(0.1, last[last.Count - 1].End - last[0].Start);
            return (segments[segments.Count - 1].End - segments[0].Start).ToString("F0") + " s in " + segments.Count + " Stücken, " + segments.Sum(s => s.Bytes) / 1000000 + " MB auf der Platte, zuletzt " + mbit.ToString("F1") + " Mbit/s";
        }
    }

    public double Buffered
    {
        get { lock (segments) return segments.Count == 0 ? 0 : segments[segments.Count - 1].End - segments[0].Start; }
    }

    // Hardware encoders by vendor, then the processor, which always works.
    public static readonly string[] Encoders = { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };

    // Encoder options, and what has to follow the capture so its GPU frames reach that encoder.
    string Chain(string enc, out string codec)
    {
        string rate = "-maxrate " + cfg.MaxMbit + "M -bufsize " + cfg.MaxMbit * 2 + "M -bf 0 -g " + cfg.Fps; // key frame every second, so clips can start close to the wanted moment
        switch (enc)
        {
            case "h264_nvenc": codec = "-c:v h264_nvenc -preset p4 -rc vbr -cq 24 -b:v 0 " + rate; return "";
            case "h264_amf": codec = "-c:v h264_amf -quality balanced -rc vbr_peak -b:v " + cfg.MaxMbit / 2 + "M " + rate; return "";
            case "h264_qsv": codec = "-c:v h264_qsv -preset medium -global_quality 24 -look_ahead 0 " + rate; return ",hwmap=derive_device=qsv,format=qsv";
            default: codec = "-c:v libx264 -preset ultrafast -crf 23 " + rate; return ",hwdownload,format=bgra,format=yuv420p";
        }
    }

    // Windows Graphics Capture hands out the picture the way an SDR monitor shows it, so clips look the same with HDR on or off.
    // Desktop Duplication (fallback for older Windows) returns raw HDR values, which look washed out.
    string CaptureSource(bool wgc)
    {
        var screens = Screen.AllScreens;
        var area = screens[cfg.Monitor < screens.Length ? cfg.Monitor : 0].Bounds;
        string monitor = ((ulong)MonitorFromPoint(new System.Drawing.Point(area.X + area.Width / 2, area.Y + area.Height / 2), 2).ToInt64()).ToString();
        return wgc ? "gfxcapture=hmonitor=" + monitor + ":max_framerate=" + cfg.Fps + ":output_fmt=8bit"
                   : "ddagrab=output_idx=" + cfg.Monitor + ":framerate=" + cfg.Fps;
    }

    // Tries the real chain (capture -> encoder) for a few frames and takes the first combination that works.
    // The encoder chosen in the settings goes first; the others stay as fallback so recording never just fails.
    string PickEncoder()
    {
        var order = Encoders.ToList();
        if (order.Remove(cfg.Encoder)) order.Insert(0, cfg.Encoder);
        foreach (bool wgc in new[] { true, false })
            foreach (var enc in order)
            {
                if (stopping.WaitOne(0)) return null;
                string codec, tail = Chain(enc, out codec); bool ok;
                string err = FFmpeg.Run("-f lavfi -i \"" + CaptureSource(wgc) + tail + "\" -frames:v 3 " + codec + " -f null -", out ok, 10000);
                if (ok) { useWgc = wgc; return enc; }
                Log.Write("Geht auf diesem PC nicht: " + enc + (wgc ? "" : " mit Desktop Duplication") + " (" + err.Split('\n').Last().Trim() + ")");
            }
        return null;
    }

    void VideoLoop()
    {
        string enc;
        try { enc = PickEncoder(); }
        catch (Exception e) { VideoStatus = "ffmpeg nicht gefunden"; Log.Write("ffmpeg startet nicht: " + e.Message); return; }
        if (enc == null) { if (!stopping.WaitOne(0)) { VideoStatus = "keine Bildaufnahme möglich"; Log.Write("Keine Kombination aus Aufnahme und Encoder funktioniert."); } return; }
        Encoder = enc;
        Log.Write("Video-Encoder: " + enc);
        int run = 0;
        while (!stopping.WaitOne(0))
        {
            try { VideoRun(enc, run++); }
            catch (Exception e) { Log.Write("Video: " + e.Message); }
            if (!stopping.WaitOne(0)) Restarts++;
            VideoStatus = "verbindet neu";
            stopping.WaitOne(1000);
        }
    }

    void VideoRun(string enc, int run)
    {
        string codec, download = Chain(enc, out codec);
        // Every frame is stamped with the system clock: ddagrab's own stamps lose time when frames are skipped.
        // The fps filter then puts them on an even grid.
        double unix = Clock.UnixNow, qpc = Clock.Now;
        string pts = "setpts='(RTCTIME/1000000-" + unix.ToString("F6", CultureInfo.InvariantCulture) + ")/TB',fps=" + cfg.Fps;
        string source = CaptureSource(useWgc);
        Method = useWgc ? "Windows Graphics Capture (SDR, auch bei HDR-Monitor)" : "Desktop Duplication (bei HDR zu hell)";
        string args = "-copyts -f lavfi -i \"" + source + "," + pts + download + "\"" +
            " -fps_mode passthrough " + codec + " -an -f segment -segment_time 1 -reset_timestamps 1 -segment_format mpegts" +
            " -segment_list pipe:1 -segment_list_type csv \"" + Path.Combine(buffer, "seg_" + run + "_%06d.ts") + "\"";
        string size = SizeOfMonitor();
        using (var p = FFmpeg.Start(args, ProcessPriorityClass.AboveNormal))
        {
            ffmpeg = p;
            string err = "";
            p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) err = e.Data; };
            p.BeginErrorReadLine();
            string line;
            bool firstOfRun = true, any = false;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                var c = line.Split(',');
                if (c.Length < 3) continue;
                var seg = new Segment
                {
                    File = Path.Combine(buffer, c[0]), Size = size, Bytes = new FileInfo(Path.Combine(buffer, c[0])).Length,
                    Start = qpc + double.Parse(c[1], CultureInfo.InvariantCulture),
                    End = qpc + double.Parse(c[2], CultureInfo.InvariantCulture)
                };
                // ffmpeg reports the first start as 0 instead of the real first frame, which would shift those 2 s.
                if (firstOfRun) { firstOfRun = false; TryDelete(seg.File); continue; }
                any = true;
                lock (segments) segments.Add(seg);
                VideoStatus = "ok";
                Prune();
            }
            p.WaitForExit();
            ffmpeg = null;
            LastError = err;
            if (useWgc && !any && !stopping.WaitOne(0))
            {
                useWgc = false;
                Log.Write("Windows Graphics Capture geht hier nicht (" + err + "). Nehme Desktop Duplication, mit HDR wird das Bild dann zu hell.");
            }
            if (!stopping.WaitOne(0)) Log.Write("Bildaufnahme unterbrochen, startet neu. " + err);
        }
    }

    string SizeOfMonitor()
    {
        var s = Screen.AllScreens;
        return cfg.Monitor < s.Length ? s[cfg.Monitor].Bounds.Size.ToString() : "";
    }

    void Prune()
    {
        lock (segments)
        {
            double keep = Clock.Now - cfg.BeforeSeconds - 10;
            foreach (var j in jobs) keep = Math.Min(keep, j.Start);
            while (segments.Count > 0 && segments[0].End < keep) { TryDelete(segments[0].File); segments.RemoveAt(0); }
        }
    }

    static void TryDelete(string f) { try { File.Delete(f); } catch (Exception e) { Log.Write("Löschen: " + e.Message); } }

    // Call at the moment the phrase was said. A second call while still waiting extends the same clip.
    public void Clip(string reason) { Clip(reason, cfg.BeforeSeconds, cfg.AfterSeconds); }

    public void Clip(string reason, double before, double after)
    {
        double now = Clock.Now;
        lock (segments)
        {
            var open = jobs.FirstOrDefault(j => !j.Cutting);
            if (open != null)
            {
                // ponytail: extension capped at 60 s because the audio rings only have 180 s of slack
                open.End = Math.Max(open.End, Math.Min(now + after, open.Start + cfg.BeforeSeconds + cfg.AfterSeconds + 60));
                open.Reason += " + " + reason;
                Log.Write("Clip verlängert durch " + reason);
                return;
            }
            var job = new PendingClip { Start = now - before, End = now + after, Reason = reason };
            jobs.Add(job);
            new Thread(() => Finish(job)).Start(); // foreground: closing the app does not kill a running cut
        }
        Log.Write("Clip durch " + reason + ", nehme noch " + after + " s auf");
    }

    void Finish(PendingClip job)
    {
        try
        {
            while (Clock.Now < job.End && !stopping.WaitOne(200)) { }
            double giveUp = Clock.Now + 6;
            while (Clock.Now < giveUp && !stopping.WaitOne(0))
            {
                lock (segments) if (segments.Count > 0 && segments[segments.Count - 1].End >= job.End) break;
                Thread.Sleep(100);
            }
            Thread.Sleep(400); // the game track is final only after a short delay
            List<Segment> use;
            lock (segments)
            {
                job.Cutting = true;
                use = segments.Where(s => s.End > job.Start + 0.5 && s.Start < job.End).ToList();
            }
            if (use.Count == 0) { Log.Write("Kein Video im Puffer, Clip nicht gespeichert"); return; }
            int last = use.FindLastIndex(s => s.Size != use[use.Count - 1].Size); // resolution changed mid-way
            if (last >= 0) { use.RemoveRange(0, last + 1); Log.Write("Auflösung hat gewechselt, Clip beginnt danach"); }
            string file = Cut(use, job.End, job.Reason);
            Log.Write("Gespeichert: " + file + " (" + (Math.Min(use[use.Count - 1].End, job.End) - use[0].Start).ToString("F1") + " s)");
            var h = ClipSaved; if (h != null) h(file);
        }
        catch (Exception e) { Log.Write("Clip fehlgeschlagen: " + e.Message); }
        finally { lock (segments) jobs.Remove(job); }
    }

    string Cut(List<Segment> use, double end, string reason)
    {
        double from = use[0].Start, to = Math.Min(use[use.Count - 1].End, end); // whole seconds at the start, exact at the end
        string name = "Clip_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string work = Path.Combine(buffer, name);
        Directory.CreateDirectory(work);
        try
        {
            // Explicit durations: guessed ones would drift by up to a frame per segment.
            var list = new List<string>();
            for (int i = 0; i < use.Count; i++)
            {
                double d = (i + 1 < use.Count ? use[i + 1].Start : use[i].End) - use[i].Start;
                list.Add("file '" + use[i].File.Replace('\\', '/').Replace("'", "'\\''") + "'");
                list.Add("duration " + d.ToString("F6", CultureInfo.InvariantCulture));
            }
            string listFile = Path.Combine(work, "list.txt");
            File.WriteAllLines(listFile, list);

            var tracks = new List<KeyValuePair<string, AudioSource>>();
            if (cfg.RecordGame) tracks.Add(new KeyValuePair<string, AudioSource>("Spiel und Windows", Game));
            if (cfg.RecordVoice)
                foreach (var v in Voices)
                    if (!cfg.ExcludedApps.Contains(v.Key, StringComparer.OrdinalIgnoreCase)) tracks.Add(new KeyValuePair<string, AudioSource>(v.Key, v.Value));
            if (cfg.RecordMic) tracks.Add(new KeyValuePair<string, AudioSource>("Mikrofon", Mic));

            string inputs = "", maps = "", mixIn = "";
            for (int i = 0; i < tracks.Count; i++)
            {
                string raw = Path.Combine(work, i + ".pcm");
                using (var f = File.Create(raw))
                    for (double t = from; t < to; t += 10) // in pieces, long clips would not fit one array
                    {
                        var b = tracks[i].Value.Ring.Read(t, Math.Min(t + 10, to));
                        f.Write(b, 0, b.Length);
                    }
                inputs += " -f s16le -ar 48000 -ac 2 -i \"" + raw + "\"";
                mixIn += "[" + (i + 1) + ":a]";
                maps += " -map " + (i + 1) + ":a -metadata:s:a:" + (i + 1) + " handler_name=\"" + tracks[i].Key.Replace("\"", "") + "\"";
            }
            // Track 1 is the mix every player uses; the separate tracks follow for editing.
            string audio = tracks.Count == 0 ? " -map 0:v" :
                " -filter_complex \"" + mixIn + "amix=inputs=" + tracks.Count + ":normalize=0,alimiter=limit=0.95:level=0[m]\"" +
                " -map 0:v -map [m] -metadata:s:a:0 handler_name=\"Alles\"" + maps + " -c:a aac -b:a 192k -disposition:a 0 -disposition:a:0 default";
            string tmp = Path.Combine(work, "clip.mp4"), final = Path.Combine(cfg.Folder, name + ".mp4");
            bool ok;
            string err = FFmpeg.Run("-y -f concat -safe 0 -i \"" + listFile + "\"" + inputs + audio + " -metadata comment=\"" + ("Auslöser: " + reason).Replace("\"", "'") + "\" -t " + (to - from).ToString("F3", CultureInfo.InvariantCulture) + " -c:v copy -movflags +faststart \"" + tmp + "\"", out ok);
            if (!ok) throw new Exception(err);
            File.Move(tmp, final);
            return final;
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    public void Dispose()
    {
        stopping.Set();
        try { var p = ffmpeg; if (p != null) p.StandardInput.Write("q"); } catch { }
        if (!video.Join(3000)) { try { var p = ffmpeg; if (p != null) p.Kill(); } catch { } video.Join(2000); }
        // An open clip is still written, just without the remaining seconds.
        for (int i = 0; i < 600; i++) { lock (segments) if (jobs.Count == 0) break; Thread.Sleep(100); }
        Game.Dispose(); foreach (var v in Voices) v.Value.Dispose(); Mic.Dispose();
        lock (segments) { foreach (var s in segments) TryDelete(s.File); segments.Clear(); }
    }
}
