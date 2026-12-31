using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Serialization;
using WF = System.Windows.Forms;

public class Config
{
    public string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Clips");
    public int BeforeSeconds = 300, AfterSeconds = 30, Fps = 60, Monitor = 0, MaxMbit = 30, Sensitivity = 50;
    public string MicId = "";
    public string VoiceApp = "Discord"; // only read from settings of older versions, see Load
    public string[] VoiceApps;          // apps that get a track of their own
    public bool RecordGame = true, RecordVoice = true, RecordMic = true;
    public string ClipView = "grid"; public int ClipSort = 0;
    public string Encoder = "auto"; // or one of Recorder.Encoders
    public bool TutorialDone;
    public string[] ExcludedApps = new string[0]; // process names whose sound never ends up in a clip
    public int HotkeyMods = 3, HotkeyKey = 0x43; // Ctrl+Alt+C; key 0 = off
    // editor, remembered between clips
    public int EditFormat = 0, EditTitleSize = 90, EditTitleColor = 0, EndSeconds = 3;
    public int EditZoom = 100, EditTitlePlace = 0, EditClipVolume = 100, EditMusicVolume = 30;
    public bool EditTitleFirst, EndCard = true, EditFade;
    public string EndLine1 = "Mehr davon live auf", EndLine2 = "twitch.tv/deinname";
    // voice chat mix: microphone plus programs into a virtual cable
    public bool MixOn;
    public string[] MixApps = new string[0];
    public string MixOutput = ""; // device id, "" = find VB-Cable by itself
    public int MixMicGain = 100, MixAppGain = 50;
    public bool MixDuck = true;
    public bool MixMicToMixer; // send the microphone although the mixer product (Wave Link ...) already has it

    public static readonly string Data = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
    public static readonly string Phrases = Path.Combine(Data, "phrases");
    static readonly string file = Path.Combine(Data, "config.xml");

    public static Config Load()
    {
        Config c;
        try { using (var s = File.OpenRead(file)) c = (Config)new XmlSerializer(typeof(Config)).Deserialize(s); }
        catch (Exception e)
        {
            if (!(e is FileNotFoundException || e is DirectoryNotFoundException)) Log.Write("Einstellungen unlesbar, nehme Standard: " + e.Message);
            c = new Config();
        }
        c.Upgrade();
        return c;
    }

    // Older versions knew a single voice app.
    public void Upgrade()
    {
        if (VoiceApps == null) VoiceApps = string.IsNullOrWhiteSpace(VoiceApp) ? new string[0] : new[] { VoiceApp.Trim() };
        VoiceApp = "";
    }
    public void Save()
    {
        Directory.CreateDirectory(Data);
        using (var s = File.Create(file)) new XmlSerializer(typeof(Config)).Serialize(s, this);
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        if (args.Length == 1 && args[0] == "--selftest") return SelfTest.Run();
        if (args.Length >= 3 && args.Length <= 5 && args[0] == "--record") return SelfTest.Record(args[1], int.Parse(args[2]), args.Length > 3 ? args[3] : "auto", args.Length > 4 ? args[4].Split(',') : new string[0]);
        if (args.Length == 2 && args[0] == "--analyze") { Console.WriteLine(ClipAnalysis.Run(args[1])); return 0; }
        bool first;
        using (new Mutex(true, "ClipRecorder.SingleInstance", out first))
        {
            if (!first) { MessageBox.Show("Clip Recorder läuft schon (Symbol unten rechts neben der Uhr)."); return 0; }
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Ui.Load("Theme.xaml"));
            app.DispatcherUnhandledException += (s, e) => { Log.Write("Fehler in der Oberfläche: " + e.Exception); e.Handled = true; };
            new Shell().Run(app);
        }
        return 0;
    }
}

static class Ui
{
    public static object Load(string name) { using (var s = typeof(Ui).Assembly.GetManifestResourceStream(name)) return XamlReader.Load(s); }
    public static Brush Brush(string key) { return (Brush)Application.Current.Resources[key]; }
    public static Style Style(string key) { return (Style)Application.Current.Resources[key]; }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    public static void DarkTitle(Window w) { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(w).Handle, 20, ref on, 4); }

    public static string Time(double s) { var t = TimeSpan.FromSeconds(Math.Round(s)); return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00"); }
    public static string Length(int seconds) { return seconds < 60 ? seconds + " s" : seconds % 60 == 0 ? seconds / 60 + " min" : (seconds / 60.0).ToString("0.0") + " min"; }
    // 50 dB scale, so quiet sound is still visible.
    public static double Meter(float level) { return level < 0.001 ? 0 : Math.Max(0.03, Math.Min(1, 1 + 20 * Math.Log10(level) / 50)); }
    public static string Db(float level) { return level < 0.0005 ? "still" : (20 * Math.Log10(level)).ToString("F0") + " dB"; }
    public static double Scale { get { using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96.0; } }

    public static string EncoderName(string enc)
    {
        switch (enc)
        {
            case "h264_nvenc": return "Nvidia-Grafikkarte";
            case "h264_amf": return "AMD-Grafikkarte";
            case "h264_qsv": return "Intel-Grafik";
            case "libx264": return "Prozessor";
            default: return enc == "" ? "wird geprüft" : enc;
        }
    }

    public static string Size(long bytes) { return bytes >= 1000000000 ? (bytes / 1e9).ToString("0.0") + " GB" : bytes / 1000000 + " MB"; }

    // Dialog in the app's own look. Without "no" it is a plain notice.
    public static bool Ask(Window owner, string title, string text, string yes, string no)
    {
        bool result = false;
        var w = new Window
        {
            Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height, Width = 440, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Background = Brush("Bg"), Foreground = Brush("Text"), FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 13
        };
        if (owner != null && owner.IsVisible) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new StackPanel { Margin = new Thickness(26, 22, 26, 22) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = text, Style = Style("Sub"), Margin = new Thickness(0, 8, 0, 24) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (no != null) row.Children.Add(new Button { Content = no, IsCancel = true });
        var ok = new Button { Content = yes, Style = Style("Primary"), IsDefault = true, IsCancel = no == null, Margin = new Thickness(0) };
        ok.Click += delegate { result = true; w.Close(); };
        row.Children.Add(ok); panel.Children.Add(row);
        w.Content = panel;
        w.SourceInitialized += delegate { DarkTitle(w); };
        w.ShowDialog();
        return result;
    }

    public static System.Drawing.Icon Icon()
    {
        var b = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(b))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var back = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(20, 21, 24))) g.FillEllipse(back, 1, 1, 30, 30);
            using (var dot = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 90, 54))) g.FillEllipse(dot, 9, 9, 14, 14);
        }
        return System.Drawing.Icon.FromHandle(b.GetHicon());
    }
}

// Small notice in the corner of the captured monitor. Never takes focus and is invisible to the recording.
class Toast
{
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, int affinity);

    readonly Window w;
    readonly TextBlock title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 14 }, sub = new TextBlock { Margin = new Thickness(0, 2, 0, 0) };
    readonly DispatcherTimer hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };

    public Toast()
    {
        title.Foreground = Ui.Brush("Text"); sub.Foreground = Ui.Brush("Muted");
        var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        text.Children.Add(title); text.Children.Add(sub);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Ui.Brush("Accent"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(text);
        w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false,
            ShowActivated = false, Focusable = false, IsHitTestVisible = false, SizeToContent = SizeToContent.WidthAndHeight,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 13,
            Content = new Border { Background = new SolidColorBrush(Color.FromArgb(240, 20, 21, 24)), BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 20, 12), Child = row }
        };
        w.SourceInitialized += delegate
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            SetWindowLongPtr(h, -20, new IntPtr(GetWindowLongPtr(h, -20).ToInt64() | 0x08000000 | 0x20 | 0x80)); // no focus, click-through, no taskbar
            SetWindowDisplayAffinity(h, 0x11); // excluded from capture
        };
        hide.Tick += delegate { hide.Stop(); w.Hide(); };
    }

    public void Show(string head, string line, int monitor)
    {
        title.Text = head; sub.Text = line;
        var screens = WF.Screen.AllScreens;
        var area = screens[monitor < screens.Length ? monitor : 0].Bounds;
        double scale = Ui.Scale;
        w.Show();
        w.UpdateLayout();
        w.Left = area.Right / scale - w.ActualWidth - 24; w.Top = area.Top / scale + 24;
        hide.Stop(); hide.Start();
    }

    public void Close() { w.Close(); }
}

partial class Shell
{
    readonly Config cfg = Config.Load();
    Recorder rec;
    PhraseListener listener;
    List<Phrase> phrases = new List<Phrase>();
    volatile int sensitivity;
    List<KeyValuePair<string, string>> mics = new List<KeyValuePair<string, string>>();
    readonly HashSet<string> thumbTried = new HashSet<string>();
    readonly List<string> pendingOwn = new List<string>(); // own-track apps as shown, before "Übernehmen"
    int playTicket; bool playLoading;
    readonly Dictionary<string, ProgressBar> phraseMeters = new Dictionary<string, ProgressBar>();
    readonly Dictionary<string, TextBlock> phraseNotes = new Dictionary<string, TextBlock>();

    Window win; Toast toast; WF.NotifyIcon tray;
    readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
    bool quitting, loading = true, recOff; // recOff: the user stopped the recording by hand
    WF.MenuItem trayRec;
    string page = "Start";
    double cpuAt, cpuApp, cpuFf; string cpuText = "";
    string playing; bool paused, seekFromCode; double resumeAt; Action renamePlaying;

    T Get<T>(string name) where T : class { return (T)win.FindName(name); }
    void OnUi(Action a) { win.Dispatcher.BeginInvoke(a); }

    public void Run(Application app)
    {
        win = (Window)Ui.Load("Main.xaml");
        var icon = Ui.Icon();
        win.Icon = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        win.SourceInitialized += delegate { Ui.DarkTitle(win); };
        toast = new Toast();
        Wire();

        tray = new WF.NotifyIcon { Icon = icon, Text = "Clip Recorder", Visible = true };
        tray.DoubleClick += delegate { ShowWindow(); };
        tray.ContextMenu = new WF.ContextMenu(new[] {
            new WF.MenuItem("Öffnen", delegate { ShowWindow(); }),
            new WF.MenuItem("Jetzt clippen", delegate { ClipNow("Knopf"); }),
            trayRec = new WF.MenuItem("Aufnahme beenden", delegate { ToggleRecording(); }),
            new WF.MenuItem("Beenden", delegate { Quit(); }) });
        Get<Button>("BtnRecToggle").Click += delegate { ToggleRecording(); };
        Get<Button>("BtnUpdate").Click += delegate { RunUpdate(); };

        try { Get<TextBox>("TxtLog").Text = string.Join("\r\n", File.ReadAllLines(Log.FilePath).Reverse().Take(60).Reverse()) + "\r\n"; } catch (IOException) { }
        Log.Line += s => OnUi(() => { var box = Get<TextBox>("TxtLog"); if (box.Text.Length > 60000) box.Text = box.Text.Substring(30000); box.AppendText(s + "\r\n"); box.ScrollToEnd(); });
        win.PreviewKeyDown += (s, e) => { if (HotkeyCapture(e)) return;
            if (playing == null || Get<TextBox>("PlayerName").IsVisible) return;
            if (e.Key == System.Windows.Input.Key.F2) { renamePlaying(); e.Handled = true; }
            if (e.Key == System.Windows.Input.Key.Escape) { ClosePlayer(); e.Handled = true; } };
        win.Closing += (s, e) =>
        {
            ClosePlayer();
            if (quitting) return;
            e.Cancel = true; win.Hide();
            hotkeyCapturing = false; HotkeyRegister(true);
            tray.ShowBalloonTip(3000, "Clip Recorder", "Läuft weiter. Beenden: Rechtsklick auf dieses Symbol.", WF.ToolTipIcon.Info);
        };
        timer.Tick += delegate { Tick(); };
        timer.Start();
        win.Show();
        HotkeyInit();
        Start();
        StartMix();
        UpdateCheck();
        RefreshClips();
        CleanPlayTemp();
        if (!cfg.TutorialDone) StartTour();
        app.Run();
    }

    void ShowWindow() { win.Show(); win.WindowState = WindowState.Normal; win.Activate(); }

    void Quit()
    {
        quitting = true; timer.Stop(); cfg.Save(); Stop(); StopMix();
        tray.Visible = false; tray.Dispose(); toast.Close();
        Application.Current.Shutdown();
    }

    // ---------- wiring

    void Wire()
    {
        var pages = new[] { "Start", "Phrase", "Audio", "Video", "Diag" };
        foreach (var p in pages)
        {
            string name = p;
            Get<RadioButton>("Nav" + p).Checked += delegate
            {
                foreach (var q in pages) Get<FrameworkElement>("Page" + q).Visibility = q == name ? Visibility.Visible : Visibility.Collapsed;
                page = name;
            };
        }
        var player = Get<MediaElement>("Player"); var seek = Get<Slider>("SliderSeek"); var volume = Get<Slider>("SliderVolume");
        Get<Button>("BtnBack").Click += delegate { ClosePlayer(); };
        Get<Button>("BtnPlay").Click += delegate
        {
            if (paused && player.NaturalDuration.HasTimeSpan && player.Position >= player.NaturalDuration.TimeSpan) player.Position = TimeSpan.Zero; // again from the start
            paused = !paused;
            if (paused) player.Pause(); else player.Play();
            PlayIcon();
        };
        Get<Button>("BtnReveal").Click += delegate { if (playing != null) Reveal(playing); };
        Get<Button>("BtnDelete").Click += delegate { DeletePlaying(); };
        Get<Button>("BtnEdit").Click += delegate { OpenEditor(playing); };
        renamePlaying = Inline(Get<TextBlock>("PlayerTitle"), Get<TextBox>("PlayerName"), () => Path.GetFileNameWithoutExtension(playing), RenamePlaying);
        seek.ValueChanged += delegate { if (!seekFromCode) player.Position = TimeSpan.FromSeconds(seek.Value); };
        volume.ValueChanged += delegate { player.Volume = volume.Value; };
        player.MediaOpened += delegate { if (resumeAt > 0) { player.Position = TimeSpan.FromSeconds(resumeAt); resumeAt = 0; return; } Log.Write("Spiele ab: " + Path.GetFileName(playing) + " (" + Ui.Time(player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan.TotalSeconds : 0) + ")"); };
        player.MediaEnded += delegate { player.Pause(); paused = true; PlayIcon(); };
        player.MediaFailed += (s, e) => { Log.Write("Abspielen fehlgeschlagen: " + e.ErrorException.Message); Get<TextBlock>("PlayerTitle").Text = "Lässt sich hier nicht abspielen: " + e.ErrorException.Message; };

        Get<Button>("BtnClip").Click += delegate { ClipNow("Knopf"); };
        Get<Button>("BtnFolder").Click += delegate { Directory.CreateDirectory(cfg.Folder); Process.Start("explorer.exe", "\"" + cfg.Folder + "\""); };
        Get<Button>("BtnTeach").Click += delegate { Teach(win); };
        Get<Button>("BtnTour").Click += delegate { StartTour(); };
        Get<Button>("BtnApply").Click += delegate { Apply(); };
        Get<Button>("BtnPickFolder").Click += delegate
        {
            using (var d = new WF.FolderBrowserDialog { SelectedPath = Get<TextBox>("TxtFolder").Text })
                if (d.ShowDialog() == WF.DialogResult.OK) { Get<TextBox>("TxtFolder").Text = d.SelectedPath; Dirty(); }
        };
        Get<Button>("BtnAnalyze").Click += delegate { Analyze(); };
        Get<Button>("BtnTriggers").Click += delegate { Directory.CreateDirectory(Log.Triggers); Process.Start("explorer.exe", "\"" + Log.Triggers + "\""); };
        Get<Button>("BtnLog").Click += delegate { if (File.Exists(Log.FilePath)) Process.Start("notepad.exe", "\"" + Log.FilePath + "\""); };
        Get<Button>("BtnCopy").Click += delegate { Clipboard.SetText(Facts() + "\r\n" + Get<TextBox>("TxtLog").Text); };

        var before = Get<Slider>("SliderBefore"); var after = Get<Slider>("SliderAfter"); var mbit = Get<Slider>("SliderMbit"); var sens = Get<Slider>("SliderSens");
        before.Value = Math.Max(0.5, Math.Min(30, cfg.BeforeSeconds / 60.0)); after.Value = Math.Min(120, cfg.AfterSeconds); mbit.Value = Math.Max(5, Math.Min(100, cfg.MaxMbit));
        sens.Value = Math.Max(0, Math.Min(100, cfg.Sensitivity)); sensitivity = (int)sens.Value;
        RoutedPropertyChangedEventHandler<double> changed = delegate { Labels(); Dirty(); };
        before.ValueChanged += changed; after.ValueChanged += changed; mbit.ValueChanged += changed;
        sens.ValueChanged += delegate { sensitivity = cfg.Sensitivity = (int)sens.Value; }; // live, no restart

        // Which sources end up in a clip is decided when it is cut, so these are live too.
        Action<string, Func<bool>, Action<bool>> toggle = (name, get, set) =>
        {
            var box = Get<CheckBox>(name); box.IsChecked = get();
            box.Click += delegate { set(box.IsChecked == true); cfg.Save(); };
        };
        toggle("SwGame", () => cfg.RecordGame, v => cfg.RecordGame = v);
        toggle("SwVoice", () => cfg.RecordVoice, v => cfg.RecordVoice = v);
        toggle("SwMic", () => cfg.RecordMic, v => cfg.RecordMic = v);

        var mic = Get<ComboBox>("CmbMic"); var monitor = Get<ComboBox>("CmbMonitor"); var fps = Get<ComboBox>("CmbFps");
        mic.Items.Add("Windows-Standard");
        try { mics = Wasapi.Mics(); } catch (Exception e) { Log.Write("Mikrofone: " + e.Message); }
        foreach (var m in mics) mic.Items.Add(m.Value);
        mic.SelectedIndex = mics.FindIndex(m => m.Key == cfg.MicId) + 1;
        foreach (var s in WF.Screen.AllScreens) monitor.Items.Add(s.Bounds.Width + " x " + s.Bounds.Height + (s.Primary ? " (Hauptmonitor)" : ""));
        monitor.SelectedIndex = cfg.Monitor < monitor.Items.Count ? cfg.Monitor : 0;
        foreach (int f in new[] { 30, 60, 120 }.Union(new[] { cfg.Fps }).OrderBy(f => f)) fps.Items.Add(f);
        fps.SelectedItem = cfg.Fps;
        var encoder = Get<ComboBox>("CmbEncoder");
        encoder.Items.Add("Automatisch (empfohlen)");
        foreach (var e in Recorder.Encoders) encoder.Items.Add(Ui.EncoderName(e) + (e == "libx264" ? " (kostet Leistung)" : ""));
        encoder.SelectedIndex = Array.IndexOf(Recorder.Encoders, cfg.Encoder) + 1;
        SelectionChangedEventHandler picked = delegate { Dirty(); };
        encoder.SelectionChanged += picked;
        mic.SelectionChanged += picked; monitor.SelectionChanged += picked; fps.SelectionChanged += picked;

        var pick = Get<ComboBox>("CmbExclude");
        pick.DropDownOpened += delegate { FillPrograms(pick, cfg.ExcludedApps.Concat(pendingOwn)); };
        Get<Button>("BtnExclude").Click += delegate
        {
            var name = pick.SelectedItem as string;
            if (name == null) return;
            cfg.ExcludedApps = cfg.ExcludedApps.Concat(new[] { name }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); // new array: the audio thread reads it
            cfg.Save(); pick.Items.Clear(); ShowExcluded();
        };
        ShowExcluded();

        var own = Get<ComboBox>("CmbOwnTrack");
        own.DropDownOpened += delegate { FillPrograms(own, pendingOwn.Concat(cfg.ExcludedApps)); };
        Get<Button>("BtnOwnTrack").Click += delegate
        {
            var name = own.SelectedItem as string;
            if (name == null) return;
            pendingOwn.Add(name); own.Items.Clear(); ShowOwnTracks(); Dirty();
        };
        pendingOwn.AddRange(cfg.VoiceApps);
        ShowOwnTracks();
        Get<TextBox>("TxtFolder").Text = cfg.Folder;
        var sort = Get<ComboBox>("CmbSort");
        foreach (var o in new[] { "Neueste zuerst", "Älteste zuerst", "Name A bis Z", "Größte zuerst", "Längste zuerst" }) sort.Items.Add(o);
        sort.SelectedIndex = Math.Max(0, Math.Min(4, cfg.ClipSort));
        sort.SelectionChanged += delegate { cfg.ClipSort = sort.SelectedIndex; cfg.Save(); RefreshClips(); };
        Get<RadioButton>(cfg.ClipView == "list" ? "ViewList" : "ViewGrid").IsChecked = true;
        Get<RadioButton>("ViewGrid").Checked += delegate { cfg.ClipView = "grid"; cfg.Save(); RefreshClips(); };
        Get<RadioButton>("ViewList").Checked += delegate { cfg.ClipView = "list"; cfg.Save(); RefreshClips(); };
        WireMix();
        Labels();
        loading = false;
    }

    // Offers the programs that have sound open right now, or had it since they started.
    void FillPrograms(ComboBox box, IEnumerable<string> taken)
    {
        box.Items.Clear();
        try
        {
            var procs = Processes.Snapshot(); int self = Process.GetCurrentProcess().Id;
            foreach (var name in Wasapi.PlayingPids().Where(p => p != self && procs.ContainsKey(p)).Select(p => procs[p].Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !taken.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                box.Items.Add(name);
        }
        catch (Exception e) { Log.Write("Programme auflisten: " + e.Message); }
    }

    Border Chip(string name, string removeTip, Action remove)
    {
        var x = IconButton("\uE711", removeTip, remove);
        x.Width = x.Height = 26; x.FontSize = 10;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) });
        row.Children.Add(x);
        return new Border { Background = Ui.Brush("Field"), CornerRadius = new CornerRadius(15), Padding = new Thickness(0, 2, 3, 2), Margin = new Thickness(0, 0, 8, 8), Child = row };
    }

    // Apps with a track of their own. Edited here, active after "Übernehmen" because each needs its own capture.
    void ShowOwnTracks()
    {
        var panel = Get<WrapPanel>("OwnTrackPanel");
        panel.Children.Clear();
        Get<TextBlock>("OwnTrackNone").Visibility = pendingOwn.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var app in pendingOwn.ToList())
        {
            string name = app;
            panel.Children.Add(Chip(name, name + " entfernen", () => { pendingOwn.Remove(name); ShowOwnTracks(); Dirty(); }));
        }
    }

    // The "never record" list as removable chips. Changes apply within a second, no restart.
    void ShowExcluded()
    {
        var panel = Get<WrapPanel>("ExcludedPanel");
        panel.Children.Clear();
        Get<TextBlock>("ExcludedNone").Visibility = cfg.ExcludedApps.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var app in cfg.ExcludedApps)
        {
            string name = app;
            panel.Children.Add(Chip(name, name + " wieder aufnehmen", () =>
            {
                cfg.ExcludedApps = cfg.ExcludedApps.Where(n => !n.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                cfg.Save(); ShowExcluded();
            }));
        }
    }

    void Labels()
    {
        int before = (int)(Get<Slider>("SliderBefore").Value * 60), after = (int)Get<Slider>("SliderAfter").Value, mbit = (int)Get<Slider>("SliderMbit").Value;
        Get<TextBlock>("LblBefore").Text = Ui.Length(before);
        Get<TextBlock>("LblAfter").Text = Ui.Length(after);
        Get<TextBlock>("LblMbit").Text = mbit + " Mbit/s, ein Clip höchstens " + (mbit * (before + after) / 8000.0).ToString("0.0") + " GB";
    }

    void Dirty() { if (!loading) Get<Border>("ApplyBar").Visibility = Visibility.Visible; }

    void Apply()
    {
        Stop(); // uses the old settings until everything is written
        cfg.BeforeSeconds = (int)(Get<Slider>("SliderBefore").Value * 60); cfg.AfterSeconds = (int)Get<Slider>("SliderAfter").Value; cfg.MaxMbit = (int)Get<Slider>("SliderMbit").Value;
        cfg.Fps = (int)Get<ComboBox>("CmbFps").SelectedItem; cfg.Monitor = Math.Max(0, Get<ComboBox>("CmbMonitor").SelectedIndex);
        int mic = Get<ComboBox>("CmbMic").SelectedIndex; cfg.MicId = mic > 0 ? mics[mic - 1].Key : "";
        cfg.VoiceApps = pendingOwn.ToArray();
        cfg.Folder = Get<TextBox>("TxtFolder").Text;
        int enc = Get<ComboBox>("CmbEncoder").SelectedIndex; cfg.Encoder = enc > 0 ? Recorder.Encoders[enc - 1] : "auto";
        cfg.Save();
        Get<Border>("ApplyBar").Visibility = Visibility.Collapsed;
        if (!recOff) Start();
        RestartMix(); // the microphone may have changed
        RefreshClips();
    }

    // ---------- recorder

    void Start()
    {
        try
        {
            rec = new Recorder(cfg);
            rec.ClipSaved += f => OnUi(() =>
            {
                System.Media.SystemSounds.Asterisk.Play();
                toast.Show("Clip gespeichert", Path.GetFileName(f), cfg.Monitor);
                RefreshClips();
                TourSaved(f);
            });
            LoadPhrases();
        }
        catch (Exception e) { rec = null; Log.Write("Start fehlgeschlagen: " + e.Message); Ui.Ask(win, "Aufnahme startet nicht", e.Message, "OK", null); }
        RecToggleLook();
    }

    // The X next to "Aufnahme läuft": stops recording until the user starts it again here or in the tray menu.
    void ToggleRecording()
    {
        if (rec != null)
        {
            if (rec.Pending > 0 && !Ui.Ask(win, "Aufnahme beenden?", "Gerade wird noch ein Clip gespeichert. Beim Beenden wird er nicht fertig.", "Beenden", "Weiter aufnehmen")) return;
            recOff = true; Stop();
            Log.Write("Aufnahme von Hand beendet");
        }
        else { recOff = false; Start(); Log.Write("Aufnahme von Hand gestartet"); }
        RecToggleLook();
    }

    void RecToggleLook()
    {
        var b = Get<Button>("BtnRecToggle");
        bool on = rec != null;
        b.Content = on ? "\uE711" : "\uE768";
        b.ToolTip = on ? "Aufnahme beenden. Bis du sie wieder startest, wird nichts aufgenommen und es gibt keine Clips." : "Aufnahme wieder starten";
        System.Windows.Automation.AutomationProperties.SetName(b, on ? "Aufnahme beenden" : "Aufnahme starten");
        if (trayRec != null) trayRec.Text = on ? "Aufnahme beenden" : "Aufnahme starten";
    }

    void Stop()
    {
        if (listener != null) { listener.Dispose(); listener = null; }
        if (rec != null)
        {
            System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            rec.Dispose(); rec = null;
            System.Windows.Input.Mouse.OverrideCursor = null;
        }
        if (!quitting) RecToggleLook();
    }

    void ClipNow(string reason)
    {
        if (rec == null) return;
        if (TourTriggered(reason)) return;
        rec.Clip(reason);
        toast.Show("Clip läuft", cfg.AfterSeconds > 0 ? "Nehme noch " + Ui.Length(cfg.AfterSeconds) + " auf" : "Wird gespeichert", cfg.Monitor);
    }

    void LoadPhrases()
    {
        if (listener != null) { listener.Dispose(); listener = null; }
        phrases = Phrase.LoadAll(Config.Phrases);
        var panel = Get<StackPanel>("PhrasePanel");
        panel.Children.Clear(); phraseMeters.Clear(); phraseNotes.Clear();
        foreach (var p in phrases)
        {
            string name = p.Name;
            var del = IconButton("\uE74D", "Spruch löschen", null); del.Margin = new Thickness(16, 0, 0, 0);
            del.Click += delegate
            {
                if (!Ui.Ask(win, "Spruch löschen?", "„" + name + "“ und die Aufnahmen dazu werden entfernt.", "Löschen", "Abbrechen")) return;
                Directory.Delete(Path.Combine(Config.Phrases, name), true);
                LoadPhrases();
            };
            DockPanel.SetDock(del, Dock.Right);
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new TextBlock { Text = "„" + name + "“", FontSize = 16, FontWeight = FontWeights.SemiBold });
            head.Children.Add(new TextBlock { Text = p.Reliable ? "sitzt gut" : "unsicher, besser neu anlernen", Foreground = Ui.Brush(p.Reliable ? "Good" : "Accent"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var meter = new ProgressBar { Style = Ui.Style("Meter"), Margin = new Thickness(0, 12, 0, 6) };
            var note = new TextBlock { Style = Ui.Style("Sub") };
            var body = new StackPanel();
            body.Children.Add(head); body.Children.Add(meter); body.Children.Add(note);
            var row = new DockPanel();
            row.Children.Add(del); row.Children.Add(body);
            panel.Children.Add(new Border { Style = Ui.Style("CardBox"), Child = row });
            phraseMeters[name] = meter; phraseNotes[name] = note;
        }
        if (phrases.Count > 0 && rec != null) listener = new PhraseListener(rec.Mic.Ring, phrases, () => sensitivity / 100.0, why => OnUi(() => ClipNow(why)));
    }

    void Teach(Window owner)
    {
        if (rec == null) return;
        if (listener != null) { listener.Dispose(); listener = null; } // must not clip while practising
        new TeachDialog(rec.Mic).Show(owner);
        LoadPhrases();
    }

    // ---------- player

    string PlayTemp(int ticket) { return Path.Combine(cfg.Folder, ".buffer", "play_" + ticket + ".mp4"); }

    void CleanPlayTemp()
    {
        try { foreach (var f in Directory.GetFiles(Path.Combine(cfg.Folder, ".buffer"), "play_*.mp4")) try { File.Delete(f); } catch (IOException) { } }
        catch (IOException) { }
    }

    // The Windows player behind MediaElement stays silent on files with several audio tracks.
    // So it gets a copy with the picture and only track 1, the mix. Copying streams takes about a second per GB.
    void OpenPlayer(string file, string title)
    {
        var player = Get<MediaElement>("Player");
        player.Stop(); player.Close(); player.Source = null;
        CleanPlayTemp();
        playing = file; paused = false; playLoading = true;
        int ticket = ++playTicket;
        Get<TextBlock>("PlayerTitle").Text = title;
        PlayIcon();
        Get<Grid>("PlayerView").Visibility = Visibility.Visible;
        new Thread(() =>
        {
            string temp = PlayTemp(ticket); bool ok = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(temp));
                string err = FFmpeg.Run("-y -i \"" + file + "\" -map 0:v -map 0:a:0? -c copy \"" + temp + "\"", out ok);
                if (!ok) Log.Write("Abspiel-Kopie fehlgeschlagen, spiele Original: " + err.Split('\n').Last().Trim());
            }
            catch (Exception e) { Log.Write("Abspiel-Kopie: " + e.Message); }
            OnUi(() =>
            {
                if (ticket != playTicket || playing != file) return; // closed or switched meanwhile
                playLoading = false;
                player.Volume = Get<Slider>("SliderVolume").Value;
                player.Source = new Uri(ok ? temp : file);
                if (paused) player.Pause(); else player.Play();
            });
        }) { IsBackground = true }.Start();
    }

    void ClosePlayer()
    {
        if (playing == null) return;
        var player = Get<MediaElement>("Player");
        player.Stop(); player.Close(); player.Source = null; // lets go of the file
        playing = null; playLoading = false; playTicket++;
        CleanPlayTemp();
        Get<TextBox>("PlayerName").Visibility = Visibility.Collapsed; Get<TextBlock>("PlayerTitle").Visibility = Visibility.Visible;
        Get<Grid>("PlayerView").Visibility = Visibility.Collapsed;
    }

    // Explorer-style rename: double-click a name, type, Enter. Escape cancels, clicking elsewhere saves.
    // Returns the action that starts editing, for keyboard access.
    Action Inline(TextBlock label, TextBox box, Func<string> current, Action<string> commit)
    {
        label.Cursor = System.Windows.Input.Cursors.IBeam; label.ToolTip = "Doppelklick zum Umbenennen";
        Action<bool> end = save =>
        {
            if (box.Visibility != Visibility.Visible) return;
            box.Visibility = Visibility.Collapsed; label.Visibility = Visibility.Visible;
            if (save) commit(box.Text);
        };
        Action begin = () =>
        {
            box.Text = current(); label.Visibility = Visibility.Collapsed; box.Visibility = Visibility.Visible;
            box.Focus(); box.SelectAll();
        };
        label.MouseLeftButtonDown += (s, e) => { if (e.ClickCount == 2) { e.Handled = true; begin(); } };
        box.KeyDown += (s, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter) { end(true); e.Handled = true; }
            else if (e.Key == System.Windows.Input.Key.Escape) { end(false); e.Handled = true; }
        };
        box.LostKeyboardFocus += delegate { end(true); };
        return begin;
    }

    static string CleanName(string s) { return string.Concat(s.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.'); }
    static string DateOf(string f) { var when = File.GetLastWriteTime(f); return (when.Date == DateTime.Today ? "Heute" : when.ToString("dd.MM.yyyy")) + ", " + when.ToString("HH:mm") + " Uhr"; }
    static string TitleOf(string f) { return Path.GetFileNameWithoutExtension(f); }

    // Returns the new path, or null when nothing was renamed.
    string RenameFile(string old, string wanted)
    {
        string name = CleanName(wanted), target = Path.Combine(Path.GetDirectoryName(old), name + ".mp4");
        if (name == "" || string.Equals(target, old, StringComparison.OrdinalIgnoreCase)) return null;
        if (File.Exists(target)) { Ui.Ask(win, "Name schon vergeben", "Einen Clip mit diesem Namen gibt es schon.", "OK", null); return null; }
        try
        {
            for (int i = 0; ; i++) // a player may need a moment to release the file
                try { File.Move(old, target); break; }
                catch (IOException) { if (i == 20) throw; Thread.Sleep(100); }
            string thumbs = Path.Combine(cfg.Folder, ".buffer", "thumbs");
            foreach (var ext in new[] { ".jpg", ".txt" })
                if (File.Exists(Path.Combine(thumbs, Path.GetFileNameWithoutExtension(old) + ext))) File.Move(Path.Combine(thumbs, Path.GetFileNameWithoutExtension(old) + ext), Path.Combine(thumbs, name + ext));
            Log.Write("Umbenannt: " + Path.GetFileName(old) + " -> " + name + ".mp4");
            return target;
        }
        catch (Exception e) { Log.Write("Umbenennen fehlgeschlagen: " + e.Message); Ui.Ask(win, "Umbenennen fehlgeschlagen", e.Message, "OK", null); return null; }
    }

    void RenamePlaying(string wanted)
    {
        string old = playing;
        if (old == null || CleanName(wanted) == "" || CleanName(wanted) == Path.GetFileNameWithoutExtension(old)) return;
        var player = Get<MediaElement>("Player");
        double at = player.Position.TotalSeconds;
        player.Stop(); player.Close(); player.Source = null; // the file must be free to be renamed
        string now = RenameFile(old, wanted) ?? old;
        resumeAt = Math.Max(0.01, at);
        OpenPlayer(now, TitleOf(now));
        RefreshClips();
    }

    void PlayIcon()
    {
        var b = Get<Button>("BtnPlay");
        b.Content = paused ? "\uE768" : "\uE769"; b.ToolTip = paused ? "Abspielen" : "Pause";
        System.Windows.Automation.AutomationProperties.SetName(b, paused ? "Abspielen" : "Pause");
    }

    Button IconButton(string glyph, string what, Action click)
    {
        var b = new Button { Style = Ui.Style("IconButton"), Content = glyph, ToolTip = what, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(b, what);
        if (click != null) b.Click += delegate { click(); };
        return b;
    }

    static void Reveal(string file) { Process.Start("explorer.exe", "/select,\"" + file + "\""); }

    void DeletePlaying() { if (playing != null) DeleteClip(playing); }

    // Goes to the recycle bin, so a wrong click can be undone there.
    void DeleteClip(string file)
    {
        if (!Ui.Ask(win, "Clip löschen?", "„" + TitleOf(file) + "“ landet im Papierkorb.", "In den Papierkorb", "Abbrechen")) return;
        if (file == playing) ClosePlayer();
        try
        {
            for (int i = 0; ; i++) // the player needs a moment to release the file
                try { Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin); break; }
                catch (IOException) { if (i == 20) throw; Thread.Sleep(100); }
            string thumb = Path.Combine(cfg.Folder, ".buffer", "thumbs", Path.GetFileNameWithoutExtension(file));
            File.Delete(thumb + ".jpg"); File.Delete(thumb + ".txt");
            Log.Write("In den Papierkorb: " + Path.GetFileName(file));
        }
        catch (Exception e) { Log.Write("Löschen fehlgeschlagen: " + e.Message); Ui.Ask(win, "Löschen fehlgeschlagen", e.Message, "OK", null); }
        RefreshClips();
    }

    // ---------- live display

    void Tick()
    {
        var r = rec;
        bool ok = r != null && r.VideoStatus == "ok";
        string state = r == null ? (recOff ? "Aufnahme beendet" : "Gestoppt") : r.Pending > 0 ? "Clip wird gespeichert" : ok ? "Aufnahme läuft" : "Bild: " + r.VideoStatus;
        double have = r == null ? 0 : Math.Min(r.Buffered, cfg.BeforeSeconds);
        Get<TextBlock>("StatusText").Text = state;
        Get<System.Windows.Shapes.Ellipse>("StatusDot").Fill = Ui.Brush(ok ? "Accent" : "Muted");
        Get<TextBlock>("BufferText").Text = "Puffer " + Ui.Time(have) + " von " + Ui.Time(cfg.BeforeSeconds);
        Get<ProgressBar>("BufferBar").Value = have / cfg.BeforeSeconds;
        TourTick();
        if (playing != null)
        {
            var player = Get<MediaElement>("Player"); var seek = Get<Slider>("SliderSeek");
            double total = player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan.TotalSeconds : 0, at = player.Position.TotalSeconds;
            if (total > 0 && at >= total) { at = total; if (!paused) { player.Pause(); paused = true; PlayIcon(); } } // some files never report their end
            seekFromCode = true; seek.Maximum = Math.Max(1, total); seek.Value = at; seekFromCode = false;
            Get<TextBlock>("PlayerTime").Text = playLoading ? "Lade …" : Ui.Time(at) + " / " + Ui.Time(total);
        }
        if (r == null) return;

        if (page == "Start")
        {
            Get<TextBlock>("Headline").Text = state;
            string span = Ui.Length(cfg.BeforeSeconds) + " davor und " + Ui.Length(cfg.AfterSeconds) + " danach";
            var ways = phrases.Select(p => "sag „" + p.Name + "“").ToList();
            if (hotkeyActive) ways.Add("drück " + HotkeyText);
            string how = ways.Count == 0 ? "Clippen geht gerade nur über den Knopf." : char.ToUpper(ways[0][0]) + string.Join(" oder ", ways).Substring(1) + ".";
            Get<TextBlock>("Subline").Text = how + " Gespeichert werden " + span + ".";
        }
        else if (page == "Audio")
        {
            Action<string, AudioSource> show = (key, a) =>
            {
                Get<ProgressBar>("Meter" + key).Value = Ui.Meter(a.Level);
                Get<TextBlock>("St" + key).Text = a.Status != "ok" ? a.Status : a.Level > 0.01 ? "Ton da" : "still";
            };
            show("Game", r.Game); show("Mic", r.Mic);
            Get<ProgressBar>("MeterVoice").Value = r.Voices.Count == 0 ? 0 : Ui.Meter(r.Voices.Max(v => v.Value.Level));
            Get<TextBlock>("StVoice").Text = r.Voices.Count == 0 ? "keine ausgewählt"
                : string.Join(", ", r.Voices.Select(v => cfg.ExcludedApps.Contains(v.Key, StringComparer.OrdinalIgnoreCase) ? v.Key + " ausgeschlossen" : v.Value.Status != "ok" ? v.Value.Status : v.Key + (v.Value.Level > 0.01 ? ": Ton da" : ": still")));
            Get<TextBlock>("TxtPrograms").Text = r.Game.Info;
            MixTick();
        }
        else if (page == "Video")
        {
            Get<TextBlock>("EncoderNow").Text = r.Encoder == "" ? "Wird gerade geprüft …"
                : "Gerade aktiv: " + Ui.EncoderName(r.Encoder) + (cfg.Encoder != "auto" && cfg.Encoder != r.Encoder ? ". Die gewählte Art geht auf diesem PC nicht." : ".");
        }
        else if (page == "Phrase")
        {
            var l = listener;
            if (l != null)
                foreach (var m in l.Meters)
                {
                    if (!phraseMeters.ContainsKey(m.Name)) continue;
                    // Full bar = identical, the trigger point sits at half.
                    phraseMeters[m.Name].Value = m.Now >= 99 || m.Limit <= 0 ? 0 : Math.Max(0, Math.Min(1, 1 - m.Now / (2 * m.Limit)));
                    phraseMeters[m.Name].Foreground = Ui.Brush(m.Now <= m.Limit ? "Accent" : "Good");
                    phraseNotes[m.Name].Text = m.Now >= 99 ? "Wartet auf Sprache. Löst aus, sobald der Balken über die Hälfte geht."
                        : "Abstand " + m.Now.ToString("F1") + ", löst aus unter " + m.Limit.ToString("F1");
                }
        }
        else if (page == "Diag")
        {
            Get<TextBlock>("TxtFacts").Text = Facts();
            DrawGraph();
        }
    }

    string Facts()
    {
        var r = rec;
        if (r == null) return "Aufnahme läuft nicht";
        if (Clock.Now - cpuAt > 1)
        {
            double app = Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds, ff = r.FfmpegCpu, dt = Clock.Now - cpuAt;
            if (cpuAt > 0 && ff >= cpuFf) cpuText = "App " + ((app - cpuApp) / dt * 100).ToString("F0") + " %, ffmpeg " + ((ff - cpuFf) / dt * 100).ToString("F0") + " % von einem Kern";
            cpuAt = Clock.Now; cpuApp = app; cpuFf = ff;
        }
        var sb = new StringBuilder();
        Action<string, string> row = (k, v) => sb.AppendLine(k.PadRight(15) + v);
        var screens = WF.Screen.AllScreens;
        var area = screens[cfg.Monitor < screens.Length ? cfg.Monitor : 0].Bounds;
        row("Bild", r.VideoStatus + ", " + area.Width + " x " + area.Height + ", " + cfg.Fps + " Bilder/s");
        row("Aufnahmeweg", r.Method + ", Encoder " + r.Encoder + " (" + Ui.EncoderName(r.Encoder) + ")");
        row("Puffer", r.Stats());
        row("Clip-Länge", cfg.BeforeSeconds + " s davor, " + cfg.AfterSeconds + " s danach, offene Clips: " + r.Pending);
        row("Neustarts Bild", r.Restarts + (r.LastError == "" ? "" : ", letzter Fehler: " + r.LastError));
        row("Rechenlast", cpuText);
        sb.AppendLine();
        row("Mikrofon", Ui.Db(r.Mic.Level).PadRight(9) + r.Mic.Status);
        foreach (var v in r.Voices) row("Eigene Spur", Ui.Db(v.Value.Level).PadRight(9) + v.Key + ", " + v.Value.Status);
        row("Spiel-Spur", Ui.Db(r.Game.Level).PadRight(9) + r.Game.Status);
        row("Nie aufnehmen", cfg.ExcludedApps.Length == 0 ? "-" : string.Join(", ", cfg.ExcludedApps));
        row("Voice-Chat", MixFacts());
        foreach (var tap in r.Game.Levels()) row("", "  " + Ui.Db(tap.Value).PadRight(9) + tap.Key);
        sb.AppendLine();
        var l = listener;
        if (l == null) sb.AppendLine("Kein Spruch aktiv");
        else
            foreach (var m in l.Meters)
            {
                var p = phrases.FirstOrDefault(q => q.Name == m.Name);
                row("Spruch", "\"" + m.Name + "\" jetzt " + (m.Now >= 99 ? "still" : m.Now.ToString("F2")) + ", bester in 10 s " + (m.Best >= 99 ? "-" : m.Best.ToString("F2")) + ", löst aus unter " + m.Limit.ToString("F2"));
                if (p != null) row("", "Training: eigene Aufnahmen bis " + p.WorstOwn.ToString("F2") + ", normales Reden ab " + p.BestOther.ToString("F2") + (p.Reliable ? " (gut)" : " (unsicher)"));
            }
        return sb.ToString();
    }

    // Score over time. Low = close to the phrase, so the curve dips under the dashed limit when it triggers.
    void DrawGraph()
    {
        var canvas = Get<Canvas>("Graph");
        canvas.Children.Clear();
        var l = listener;
        double w = canvas.ActualWidth, h = canvas.ActualHeight;
        if (l == null || l.Meters.Count == 0 || w < 10) { Get<TextBlock>("GraphNow").Text = "kein Spruch aktiv"; return; }
        var m = l.Meters[0];
        const double Top = 8; // anything above is "nothing like it"
        Func<double, double> y = d => h - 2 - Math.Min(d, Top) / Top * (h - 4);
        canvas.Children.Add(new System.Windows.Shapes.Line { X1 = 0, X2 = w, Y1 = y(m.Limit), Y2 = y(m.Limit), Stroke = Ui.Brush("Accent"), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 4 } });
        var line = new System.Windows.Shapes.Polyline { Stroke = Ui.Brush("Text"), StrokeThickness = 1.5 };
        int size = m.History.Length, n = Math.Min(m.Count, size);
        for (int i = 0; i < n; i++) line.Points.Add(new Point(w - (n - 1 - i) * w / (size - 1), y(m.History[(m.Count - n + i) % size])));
        canvas.Children.Add(line);
        Get<TextBlock>("GraphNow").Text = "„" + m.Name + "“  jetzt " + (m.Now >= 99 ? "still" : m.Now.ToString("F1")) + "  Grenze " + m.Limit.ToString("F1");
    }

    void Analyze()
    {
        var d = new Microsoft.Win32.OpenFileDialog { InitialDirectory = cfg.Folder, Filter = "Clips|*.mp4" };
        if (d.ShowDialog(win) != true) return;
        string f = d.FileName;
        Log.Write("Analysiere " + Path.GetFileName(f) + " ...");
        new Thread(() =>
        {
            try { foreach (var line in ClipAnalysis.Run(f).Split('\n')) if (line.Trim() != "") Log.Write("  " + line.Trim()); }
            catch (Exception e) { Log.Write("Analyse fehlgeschlagen: " + e.Message); }
        }) { IsBackground = true }.Start();
    }

    // ---------- clip list

    class ClipInfo { public string File, Title, Date, Thumb; public DateTime When; public long Bytes; public int Seconds; }

    static int ReadLength(string txt)
    {
        if (!File.Exists(txt)) return 0;
        string s = File.ReadAllText(txt); int n;
        if (int.TryParse(s, out n)) return n;
        var m = Regex.Match(s, @"(\d+):(\d+)"); // format of earlier versions
        return m.Success ? int.Parse(m.Groups[1].Value) * 60 + int.Parse(m.Groups[2].Value) : 0;
    }

    void RefreshClips()
    {
        string thumbs = Path.Combine(cfg.Folder, ".buffer", "thumbs");
        var clips = (Directory.Exists(cfg.Folder) ? Directory.GetFiles(cfg.Folder, "*.mp4") : new string[0]).Select(f =>
        {
            string jpg = Path.Combine(thumbs, Path.GetFileNameWithoutExtension(f) + ".jpg");
            return new ClipInfo { File = f, Title = TitleOf(f), Date = DateOf(f), Thumb = jpg, When = File.GetLastWriteTime(f), Bytes = new FileInfo(f).Length, Seconds = ReadLength(Path.ChangeExtension(jpg, ".txt")) };
        });
        switch (cfg.ClipSort)
        {
            case 1: clips = clips.OrderBy(c => c.When); break;
            case 2: clips = clips.OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase); break;
            case 3: clips = clips.OrderByDescending(c => c.Bytes); break;
            case 4: clips = clips.OrderByDescending(c => c.Seconds); break;
            default: clips = clips.OrderByDescending(c => c.When); break;
        }
        var all = clips.ToList();
        Get<TextBlock>("ClipsTitle").Text = all.Count == 0 ? "Alle Clips" : "Alle Clips (" + all.Count + ")";
        Get<TextBlock>("NoClips").Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool list = cfg.ClipView == "list";
        Panel panel = list ? (Panel)new StackPanel() : new WrapPanel();
        foreach (var c in all) panel.Children.Add(list ? ClipRow(c) : ClipCard(c));
        Get<Border>("ClipsHost").Child = panel;

        var missing = all.Where(c => !File.Exists(c.Thumb) && thumbTried.Add(c.File)).Select(c => c.File).ToList();
        if (missing.Count == 0) return;
        new Thread(() =>
        {
            Directory.CreateDirectory(thumbs);
            int done = 0;
            foreach (var f in missing)
            {
                if (++done % 6 == 0) OnUi(RefreshClips); // show progress on long lists
                string jpg = Path.Combine(thumbs, Path.GetFileNameWithoutExtension(f) + ".jpg");
                bool ok;
                string info = FFmpeg.Run("-loglevel info -y -ss 1 -i \"" + f + "\" -frames:v 1 -vf scale=432:-2 -q:v 5 \"" + jpg + "\"", out ok);
                var d = Regex.Match(info, @"Duration: (\d+):(\d+):(\d+)");
                if (d.Success) File.WriteAllText(Path.ChangeExtension(jpg, ".txt"), (int.Parse(d.Groups[1].Value) * 3600 + int.Parse(d.Groups[2].Value) * 60 + int.Parse(d.Groups[3].Value)).ToString());
            }
            OnUi(RefreshClips);
        }) { IsBackground = true }.Start();
    }

    // Preview picture with the length in the corner. Click plays.
    Button Picture(ClipInfo c, double width, double height)
    {
        var picture = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(6), Background = Ui.Brush("Field") };
        if (File.Exists(c.Thumb))
            try
            {
                var image = new BitmapImage();
                image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 432; image.UriSource = new Uri(c.Thumb); image.EndInit(); image.Freeze();
                picture.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            }
            catch (Exception e) { Log.Write("Vorschaubild: " + e.Message); }
        if (c.Seconds > 0)
            picture.Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6), Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromArgb(210, 0, 0, 0)),
                Child = new TextBlock { Text = Ui.Time(c.Seconds), FontSize = 11, Foreground = Brushes.White }
            };
        var open = new Button { Style = Ui.Style("Bare"), Content = picture, ToolTip = "Ansehen" };
        System.Windows.Automation.AutomationProperties.SetName(open, "Clip " + c.Title);
        open.Click += delegate { OpenPlayer(c.File, c.Title); };
        return open;
    }

    // Name that turns into a text field on double-click.
    Grid NameField(ClipInfo c)
    {
        var label = new TextBlock { Text = c.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        var box = new TextBox { Visibility = Visibility.Collapsed, MaxLength = 120 };
        System.Windows.Automation.AutomationProperties.SetName(box, "Name des Clips");
        Inline(label, box, () => Path.GetFileNameWithoutExtension(c.File), wanted => { if (RenameFile(c.File, wanted) != null) RefreshClips(); });
        var name = new Grid { MinHeight = 22 };
        name.Children.Add(label); name.Children.Add(box);
        return name;
    }

    StackPanel Actions(ClipInfo c)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(IconButton("\uE70F", "Bearbeiten (TikTok, Reels, Shorts)", () => OpenEditor(c.File)));
        row.Children.Add(IconButton("\uE838", "Im Ordner zeigen", () => Reveal(c.File)));
        row.Children.Add(IconButton("\uE74D", "Löschen", () => DeleteClip(c.File)));
        return row;
    }

    FrameworkElement ClipCard(ClipInfo c)
    {
        var name = NameField(c); name.Width = 212; name.Margin = new Thickness(2, 8, 2, 0);
        var actions = Actions(c);
        DockPanel.SetDock(actions, Dock.Right);
        var foot = new DockPanel { Margin = new Thickness(2, 0, -4, -4) };
        foot.Children.Add(actions);
        foot.Children.Add(new TextBlock { Text = c.Date + ", " + Ui.Size(c.Bytes), Style = Ui.Style("Sub"), TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var card = new StackPanel { Width = 216 };
        card.Children.Add(Picture(c, 216, 122)); card.Children.Add(name); card.Children.Add(foot);
        return new Border { Background = Ui.Brush("Card"), CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Margin = new Thickness(0, 0, 14, 14), Child = card };
    }

    FrameworkElement ClipRow(ClipInfo c)
    {
        var grid = new Grid();
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), new GridLength(150), new GridLength(70), new GridLength(80), GridLength.Auto }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        Action<FrameworkElement, int> put = (e, column) => { Grid.SetColumn(e, column); grid.Children.Add(e); };
        Func<string, TextBlock> cell = text => new TextBlock { Text = text, Style = Ui.Style("Sub"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
        var name = NameField(c); name.Margin = new Thickness(14, 0, 14, 0); name.VerticalAlignment = VerticalAlignment.Center;
        put(Picture(c, 112, 63), 0); put(name, 1); put(cell(c.Date), 2); put(cell(c.Seconds > 0 ? Ui.Time(c.Seconds) + " min" : ""), 3); put(cell(Ui.Size(c.Bytes)), 4); put(Actions(c), 5);
        return new Border { Background = Ui.Brush("Card"), CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 8, 6, 8), Margin = new Thickness(0, 0, 0, 8), Child = grid };
    }
}

// Five takes of the phrase, then 15 seconds of normal talk as counter-example.
class TeachDialog
{
    const int Takes = 5; const double TakeSeconds = 3, NormalSeconds = 15;
    readonly AudioCapture mic;
    readonly List<float[]> takes = new List<float[]>();
    readonly Window w = (Window)Ui.Load("Teach.xaml");
    readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
    readonly TextBox name; readonly TextBlock info; readonly Button go; readonly ProgressBar meter; readonly StackPanel dots;
    bool recording; double startAt;

    public TeachDialog(AudioCapture mic)
    {
        this.mic = mic;
        name = (TextBox)w.FindName("TxtName"); info = (TextBlock)w.FindName("Info"); go = (Button)w.FindName("BtnGo");
        meter = (ProgressBar)w.FindName("Meter"); dots = (StackPanel)w.FindName("Dots");
        w.SourceInitialized += delegate { Ui.DarkTitle(w); };
        go.Click += delegate
        {
            if (Clean(name.Text) == "") { info.Text = "Bitte erst deinen Spruch eintippen."; return; }
            name.IsEnabled = go.IsEnabled = false; recording = true; startAt = Clock.Now + 0.3;
        };
        timer.Tick += delegate { Tick(); };
        w.Closed += delegate { timer.Stop(); };
        Prompt("");
    }

    public void Show(Window owner) { w.Owner = owner; timer.Start(); w.ShowDialog(); }

    static string Clean(string s) { return string.Concat(s.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.'); }

    void Prompt(string note)
    {
        dots.Children.Clear();
        for (int i = 0; i <= Takes; i++)
            dots.Children.Add(new Border { Width = i == Takes ? 72 : 36, Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 6, 0), Background = Ui.Brush(i < takes.Count ? "Good" : i == takes.Count ? "Accent" : "Line") });
        info.Text = note + (takes.Count < Takes
            ? "Aufnahme " + (takes.Count + 1) + " von " + Takes + ": Knopf drücken, dann den Spruch einmal sagen. Mal lauter, mal schneller, so wie im Spiel."
            : "Fast fertig: Knopf drücken und 15 Sekunden ganz normal reden, ohne den Spruch.");
        go.IsEnabled = true; go.Focus();
    }

    void Tick()
    {
        meter.Value = Ui.Meter(mic.Level);
        if (!recording) return;
        bool normal = takes.Count >= Takes;
        double len = normal ? NormalSeconds : TakeSeconds, left = startAt + len - Clock.Now;
        if (left > -0.2) { info.Text = (normal ? "Rede einfach normal … " : "Jetzt sagen!  ") + Math.Max(0, Math.Ceiling(left)); return; }
        recording = false;
        var x = mic.Ring.ReadMono16k(startAt, startAt + len);
        if (!normal)
        {
            bool ok = Phrase.Trim(x) != null;
            if (ok) takes.Add(x);
            Prompt(ok ? "Gut. " : "Nichts gehört, bitte nochmal. ");
            return;
        }
        try
        {
            string n = Clean(name.Text);
            var ph = new Phrase(n, takes, x);
            Phrase.Save(Config.Phrases, n, takes, x);
            Ui.Ask(w, ph.Reliable ? "Spruch sitzt" : "Gespeichert, aber unsicher", ph.Reliable ? "Ab jetzt wird geclippt, sobald du ihn sagst." : "Der Spruch ähnelt deinem normalen Reden stark. Ein längerer, auffälligerer Spruch klappt besser.", "OK", null);
            w.Close();
        }
        catch (Exception e) { takes.Clear(); Prompt(e.Message + ". "); }
    }
}
