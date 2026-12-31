using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

// ClipRecorder.exe --shots CLIP MUSIC STILL DIR   saves pictures of the main window and the editor into DIR, used by the build
static class Shots
{
    public static int Run(string clip, string music, string still, string dir)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add((ResourceDictionary)Ui.Load("Theme.xaml"));
        Directory.CreateDirectory(dir);
        try
        {
            var main = (Window)Ui.Load("Main.xaml");
            main.WindowStartupLocation = WindowStartupLocation.Manual; main.Left = 0; main.Top = 0;
            Find<TextBlock>(main, "StatusText").Text = "Aufnahme läuft";
            Find<System.Windows.Shapes.Ellipse>(main, "StatusDot").Fill = Ui.Brush("Accent");
            Find<TextBlock>(main, "BufferText").Text = "Puffer 4:12 von 5:00";
            Find<ProgressBar>(main, "BufferBar").Value = 0.84;
            main.Show();
            Pump(1500);
            Save(main, Path.Combine(dir, "1-start.png"));

            Find<FrameworkElement>(main, "PageStart").Visibility = Visibility.Collapsed;
            Find<FrameworkElement>(main, "PageAudio").Visibility = Visibility.Visible;
            Find<RadioButton>(main, "NavAudio").IsChecked = true;
            Find<FrameworkElement>(main, "MixWrongOut").Visibility = Visibility.Visible;
            Find<TextBlock>(main, "MixWrongText").Text = "Windows gibt den Ton gerade auf „CABLE Input (VB-Audio Virtual Cable)“ aus, deshalb hörst du im Kopfhörer nichts. Rechtsklick auf das Lautsprecher-Symbol unten rechts, „Soundeinstellungen“, bei „Ausgabe“ deinen Kopfhörer wählen. In Discord bei Einstellungen, Sprache und Video, „Ausgabegerät“ ebenfalls den Kopfhörer.";
            Pump(500);
            Find<FrameworkElement>(main, "MixWrongOut").BringIntoView();
            Pump(800);
            Save(main, Path.Combine(dir, "2-ton.png"));
            main.Close();
        }
        catch (Exception e) { Console.WriteLine("Hauptfenster: " + e); }

        logFile = Path.Combine(dir, "shots.log");
        new System.Threading.Thread(() => { System.Threading.Thread.Sleep(150000); Note("Zeit abgelaufen, Ende"); Environment.Exit(3); }) { IsBackground = true }.Start();
        try
        {
            Note("Editor öffnen");
            var cfg = new Config { Folder = Path.GetDirectoryName(clip) };
            var ed = new ClipEditor(cfg, clip, "") { NoSave = true, NoPlayer = true };
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            int step = 0;
            t.Tick += delegate
            {
                step++;
                try
                {
                    Note("Schritt " + step);
                    if (step == 1) { Save(ed.Win, Path.Combine(dir, "3-editor-leer.png")); ed.Demo(null, still); t.Interval = TimeSpan.FromSeconds(3); }
                    else if (step == 2) { Save(ed.Win, Path.Combine(dir, "3-editor.png")); ed.Demo(music, still); }
                    else { t.Stop(); Save(ed.Win, Path.Combine(dir, "4-editor-musik.png")); Note("schließen"); Environment.Exit(0); }
                }
                catch (Exception e) { Note("Editor: " + e); Environment.Exit(2); }
            };
            t.Start();
            ed.Show(null);
        }
        catch (Exception e) { Note("Editor: " + e); }
        return 0;
    }

    static string logFile;
    static void Note(string s) { try { File.AppendAllText(logFile, DateTime.Now.ToString("HH:mm:ss.f") + "  " + s + "\r\n"); } catch (IOException) { } }

    static T Find<T>(Window w, string name) where T : class
    {
        var o = w.FindName(name) as T;
        if (o == null) throw new Exception(name + " fehlt");
        return o;
    }

    static void Pump(int ms)
    {
        var f = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += delegate { t.Stop(); f.Continue = false; };
        t.Start();
        Dispatcher.PushFrame(f);
    }

    static void Save(Window w, string path)
    {
        w.UpdateLayout();
        var c = (FrameworkElement)w.Content;
        int width = (int)Math.Ceiling(c.ActualWidth + c.Margin.Left + c.Margin.Right), height = (int)Math.Ceiling(c.ActualHeight + c.Margin.Top + c.Margin.Bottom);
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(w.Background ?? Brushes.Black, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(c) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(c.Margin.Left, c.Margin.Top, c.ActualWidth, c.ActualHeight));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(path)) enc.Save(fs);
        if (logFile != null) Note("gespeichert " + path);
    }
}
