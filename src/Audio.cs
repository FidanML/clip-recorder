using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// One time base for everything: QPC seconds. WASAPI packets carry QPC stamps, video is mapped onto it.
static class Clock
{
    [DllImport("kernel32.dll")] static extern void GetSystemTimePreciseAsFileTime(out long ft);
    public static double Now { get { return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; } }
    public static double UnixNow { get { long ft; GetSystemTimePreciseAsFileTime(out ft); return (ft - 116444736000000000L) / 1e7; } }
}

// Circular 48 kHz / 16 bit / stereo buffer on disk, addressed by time. Gaps read back as silence.
class AudioRing : IDisposable
{
    public const int Rate = 48000, Frame = 4;
    readonly FileStream file;
    readonly long size;
    long pos = -1, first;
    readonly Cursor cursor = new Cursor();

    public AudioRing(string path, double seconds)
    {
        size = (long)(seconds * Rate);
        file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 65536, FileOptions.DeleteOnClose);
        file.SetLength(size * Frame);
    }

    public void Write(double time, byte[] data, int frames) { WriteAt(cursor.Next(time, frames), data, frames); }

    public void WriteAt(long at, byte[] data, int frames)
    {
        lock (file)
        {
            if (pos < 0) pos = first = at;
            if (at != pos)
            {
                if (at > pos)
                {
                    long gap = Math.Min(at - pos, size);
                    pos = at - gap;
                    var zero = new byte[Rate * Frame];
                    while (gap > 0) { int n = (int)Math.Min(gap, Rate); Put(zero, n); gap -= n; }
                }
                pos = at;
                first = Math.Min(first, pos);
            }
            Put(data, frames);
        }
    }

    void Put(byte[] data, int frames)
    {
        int done = 0;
        while (done < frames)
        {
            long slot = pos % size;
            int n = (int)Math.Min(frames - done, size - slot);
            file.Position = slot * Frame;
            file.Write(data, done * Frame, n * Frame);
            done += n; pos += n;
        }
    }

    public byte[] Read(double from, double to)
    {
        long a = (long)(from * Rate), b = (long)(to * Rate);
        var result = new byte[Math.Max(0, b - a) * Frame];
        lock (file)
        {
            if (pos < 0) return result;
            long s = Math.Max(a, Math.Max(first, pos - size)), e = Math.Min(b, pos);
            while (s < e)
            {
                long slot = s % size;
                int n = (int)Math.Min(e - s, size - slot);
                file.Position = slot * Frame;
                int off = (int)((s - a) * Frame), left = n * Frame;
                while (left > 0) { int r = file.Read(result, off, left); if (r <= 0) return result; off += r; left -= r; }
                s += n;
            }
        }
        return result;
    }

    // 16 kHz mono floats for the phrase detector.
    public float[] ReadMono16k(double from, double to)
    {
        var raw = Read(from, to);
        var x = new float[raw.Length / Frame / 3];
        for (int i = 0; i < x.Length; i++)
        {
            int sum = 0;
            for (int k = 0; k < 6; k++) sum += BitConverter.ToInt16(raw, i * 12 + k * 2);
            x[i] = sum / (6f * 32768f);
        }
        return x;
    }

    public void Dispose() { lock (file) file.Dispose(); }
}

// Places packets seamlessly one after another. Jitter is ignored; a gap or lasting clock drift re-syncs to the timestamp.
class Cursor
{
    long pos = -1; double drift;
    public long Next(double time, int frames)
    {
        long at = (long)(time * AudioRing.Rate);
        if (pos < 0) pos = at;
        double off = at - pos;
        drift += (off - drift) * 0.02;
        if (Math.Abs(off) > AudioRing.Rate * 0.08 || Math.Abs(drift) > AudioRing.Rate * 0.015) { pos = at; drift = 0; }
        long result = pos;
        pos += frames;
        return result;
    }
}

abstract class AudioSource : IDisposable
{
    public AudioRing Ring;
    public volatile string Status = "startet";
    public volatile float Level;
    public abstract void Dispose();
}

enum Source { Mic, OnlyApp, AllExceptApp, OnlyPid }

// Captures one source into a ring on its own thread and reconnects by itself when devices or apps come and go.
class AudioCapture : AudioSource
{
    readonly Action<double, byte[], int> sink;
    readonly Source source;
    readonly string target; // mic device id, process name or process id
    readonly Thread thread;
    volatile bool stop;

    public AudioCapture(Source source, string target, AudioRing ring) : this(source, target, ring.Write) { Ring = ring; }

    public AudioCapture(Source source, string target, Action<double, byte[], int> sink)
    {
        this.source = source; this.target = target ?? ""; this.sink = sink;
        thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    void Loop()
    {
        while (!stop)
        {
            try { Capture(); }
            catch (Exception e) { Status = "Fehler: " + e.Message; Log.Write(source + ": " + e.Message); }
            Level = 0;
            for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100);
        }
    }

    // The oldest process of that name is the root of the app's process tree.
    int RootPid(string name) { return source == Source.OnlyPid ? int.Parse(name) : Oldest(name); }

    public static int Oldest(string name)
    {
        if (name == "") return 0;
        int pid = 0; DateTime oldest = DateTime.MaxValue;
        foreach (var p in Process.GetProcessesByName(name))
        {
            try { if (p.StartTime < oldest) { oldest = p.StartTime; pid = p.Id; } } catch { }
            p.Dispose();
        }
        return pid;
    }

    void Capture()
    {
        int pid = source == Source.Mic ? 0 : RootPid(target);
        if (source == Source.OnlyApp && pid == 0) { Status = target + " läuft nicht"; return; }
        string micId = null;
        IAudioClient client;
        if (source == Source.Mic) client = Wasapi.OpenMic(target, out micId);
        else client = Wasapi.OpenLoopback(pid == 0 ? Process.GetCurrentProcess().Id : pid, source == Source.AllExceptApp);

        var fmt = new WAVEFORMATEX { wFormatTag = 1, nChannels = 2, nSamplesPerSec = 48000, wBitsPerSample = 16, nBlockAlign = 4, nAvgBytesPerSec = 192000 };
        int flags = 0x00040000 | unchecked((int)0x80000000) | 0x08000000; // event callback, auto-convert, good resampler
        if (source != Source.Mic) flags |= 0x00020000; // loopback
        using (var ready = new AutoResetEvent(false))
        {
            Wasapi.Check(client.Initialize(0, flags, 2000000, 0, ref fmt, IntPtr.Zero));
            Wasapi.Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            object svc; var iid = typeof(IAudioCaptureClient).GUID;
            Wasapi.Check(client.GetService(ref iid, out svc));
            var cap = (IAudioCaptureClient)svc;
            Wasapi.Check(client.Start());
            Status = "ok";
            if (source == Source.Mic) Log.Write("Mikrofon: " + Wasapi.NameOf(micId));
            var buf = new byte[48000 * 4];
            double nextCheck = Clock.Now + 3;
            try
            {
                while (!stop)
                {
                    ready.WaitOne(200);
                    int frames;
                    Wasapi.Check(cap.GetNextPacketSize(out frames));
                    while (frames > 0)
                    {
                        IntPtr data; int bufFlags; long devPos, qpc;
                        Wasapi.Check(cap.GetBuffer(out data, out frames, out bufFlags, out devPos, out qpc));
                        int bytes = Math.Min(frames * 4, buf.Length);
                        if ((bufFlags & 2) != 0) Array.Clear(buf, 0, bytes); // silent flag
                        else Marshal.Copy(data, buf, 0, bytes);
                        Wasapi.Check(cap.ReleaseBuffer(frames));
                        double now = Clock.Now, t = qpc / 1e7;
                        if ((bufFlags & 4) != 0 || Math.Abs(now - t) > 2) t = now - frames / 48000.0; // bad timestamp
                        sink(t, buf, bytes / 4);
                        int peak = 0;
                        for (int i = 0; i < bytes; i += 16) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(buf, i)));
                        Level = Math.Max(peak / 32768f, Level * 0.9f);
                        Wasapi.Check(cap.GetNextPacketSize(out frames));
                    }
                    if (Clock.Now > nextCheck)
                    {
                        nextCheck = Clock.Now + 3;
                        if (source == Source.Mic ? target == "" && Wasapi.DefaultMicId() != micId : RootPid(target) != pid) return;
                    }
                }
            }
            finally { client.Stop(); Marshal.ReleaseComObject(cap); Marshal.ReleaseComObject(client); }
        }
    }

    public override void Dispose() { stop = true; thread.Join(3000); if (Ring != null) Ring.Dispose(); }
}

static class Wasapi
{
    public static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    static IMMDeviceEnumerator Enumerator()
    {
        return (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
    }

    public static string DefaultMicId()
    {
        IMMDevice d; string id;
        Check(Enumerator().GetDefaultAudioEndpoint(1, 0, out d));
        Check(d.GetId(out id));
        return id;
    }

    // Name of the device Windows plays to by default (role 0 = programs, 2 = calls), "" when there is none.
    public static string DefaultOutputName(int role)
    {
        IMMDevice d; string id;
        if (Enumerator().GetDefaultAudioEndpoint(0, role, out d) < 0 || d == null) return "";
        Check(d.GetId(out id));
        Marshal.ReleaseComObject(d);
        return OutputName(id);
    }

    public static string DefaultMicName()
    {
        try { return NameOf(DefaultMicId()); } catch (Exception) { return ""; }
    }

    public static string NameOf(string id)
    {
        foreach (var m in Mics()) if (m.Key == id) return m.Value;
        return id;
    }

    // Programs that currently have an audio stream open on any output.
    public static HashSet<int> PlayingPids()
    {
        var pids = new HashSet<int>();
        IMMDeviceCollection all; int n;
        Check(Enumerator().EnumAudioEndpoints(0, 1, out all));
        Check(all.GetCount(out n));
        for (int i = 0; i < n; i++)
        {
            IMMDevice d; object o; IAudioSessionEnumerator sessions; int count; var iid = typeof(IAudioSessionManager2).GUID;
            Check(all.Item(i, out d));
            if (d.Activate(ref iid, 23, IntPtr.Zero, out o) < 0) continue;
            Check(((IAudioSessionManager2)o).GetSessionEnumerator(out sessions));
            Check(sessions.GetCount(out count));
            for (int k = 0; k < count; k++)
            {
                object s; int pid;
                if (sessions.GetSession(k, out s) < 0) continue;
                if (((IAudioSessionControl2)s).GetProcessId(out pid) >= 0 && pid != 0) pids.Add(pid);
                Marshal.ReleaseComObject(s);
            }
            Marshal.ReleaseComObject(sessions); Marshal.ReleaseComObject(o); Marshal.ReleaseComObject(d);
        }
        return pids;
    }

    // id -> friendly name
    public static List<KeyValuePair<string, string>> Mics() { return Endpoints(1); }
    public static List<KeyValuePair<string, string>> Outputs() { return Endpoints(0); }

    public static string OutputName(string id)
    {
        foreach (var o in Outputs()) if (o.Key == id) return o.Value;
        return id;
    }

    public static IAudioClient OpenDevice(string id)
    {
        IMMDevice d; object o; var iid = typeof(IAudioClient).GUID;
        Check(Enumerator().GetDevice(id, out d));
        Check(d.Activate(ref iid, 23, IntPtr.Zero, out o));
        return (IAudioClient)o;
    }

    // flow 0 = outputs, 1 = microphones; only active devices
    static List<KeyValuePair<string, string>> Endpoints(int flow)
    {
        var list = new List<KeyValuePair<string, string>>();
        IMMDeviceCollection all; int n;
        Check(Enumerator().EnumAudioEndpoints(flow, 1, out all));
        Check(all.GetCount(out n));
        for (int i = 0; i < n; i++)
        {
            IMMDevice d; string id; IPropertyStore store; PROPVARIANT v;
            Check(all.Item(i, out d));
            Check(d.GetId(out id));
            Check(d.OpenPropertyStore(0, out store));
            var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            Check(store.GetValue(ref key, out v));
            list.Add(new KeyValuePair<string, string>(id, Marshal.PtrToStringUni(v.p1) ?? id));
        }
        return list;
    }

    public static IAudioClient OpenMic(string id, out string usedId)
    {
        IMMDevice d; object o; var iid = typeof(IAudioClient).GUID;
        usedId = id == "" ? DefaultMicId() : id;
        Check(Enumerator().GetDevice(usedId, out d));
        Check(d.Activate(ref iid, 23, IntPtr.Zero, out o));
        return (IAudioClient)o;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid iid, IntPtr prm,
        IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op) { Done.Set(); }
    }

    // Windows process loopback (Windows 10 2004+): sound of one process tree, or everything but it.
    public static IAudioClient OpenLoopback(int pid, bool exclude)
    {
        IntPtr prm = Marshal.AllocHGlobal(12), pv = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(prm, 0, 1); Marshal.WriteInt32(prm, 4, pid); Marshal.WriteInt32(prm, 8, exclude ? 1 : 0);
            for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(pv, i, 0);
            Marshal.WriteInt16(pv, 0, 65); // VT_BLOB
            Marshal.WriteInt32(pv, 8, 12);
            Marshal.WriteIntPtr(pv, 16, prm);
            var handler = new Handler(); var iid = typeof(IAudioClient).GUID;
            IActivateAudioInterfaceAsyncOperation op; int hr; object client;
            Check(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, pv, handler, out op));
            if (!handler.Done.WaitOne(5000)) throw new TimeoutException("Prozess-Audio antwortet nicht");
            op.GetActivateResult(out hr, out client);
            Check(hr);
            return (IAudioClient)client;
        }
        finally { Marshal.FreeHGlobal(prm); Marshal.FreeHGlobal(pv); }
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
struct WAVEFORMATEX { public short wFormatTag, nChannels; public int nSamplesPerSec, nAvgBytesPerSec; public short nBlockAlign, wBitsPerSample, cbSize; }
[StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public int pid; }
[StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public short vt, r1, r2, r3; public IntPtr p1, p2; }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection list);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
}
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection { [PreserveSig] int GetCount(out int n); [PreserveSig] int Item(int i, out IMMDevice device); }
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr prm, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}
[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    [PreserveSig] int GetCount(out int n);
    [PreserveSig] int GetAt(int i, out PROPERTYKEY key);
    [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
}
[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient
{
    [PreserveSig] int Initialize(int share, int flags, long duration, long period, ref WAVEFORMATEX fmt, IntPtr session);
    [PreserveSig] int GetBufferSize(out int n);
    [PreserveSig] int GetStreamLatency(out long l);
    [PreserveSig] int GetCurrentPadding(out int n);
    [PreserveSig] int IsFormatSupported(int share, ref WAVEFORMATEX fmt, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr fmt);
    [PreserveSig] int GetDevicePeriod(out long def, out long min);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr h);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
}
[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(int frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(int frames, int flags);
}
[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devPos, out long qpc);
    [PreserveSig] int ReleaseBuffer(int frames);
    [PreserveSig] int GetNextPacketSize(out int frames);
}
[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionManager2 { void _1(); void _2(); [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e); }
[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionEnumerator { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetSession(int i, [MarshalAs(UnmanagedType.IUnknown)] out object s); }
[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionControl2
{
    void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10(); void _11();
    [PreserveSig] int GetProcessId(out int pid);
}
[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IActivateAudioInterfaceAsyncOperation { void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IActivateAudioInterfaceCompletionHandler { void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op); }
[ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAgileObject { }
