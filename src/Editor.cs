using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

// Turns a clip into a short for TikTok, Reels or Shorts: pieces of the clip, vertical picture, a title and an end card.
// Everything is drawn by ffmpeg in one go, so the result is a normal MP4 next to the other clips.
class ClipEditor
{
    class Piece { public double From, To; }
    class Info { public int Width = 1920, Height = 1080; public double Seconds, Fps = 60; public bool Audio; }

    public const int FormatCrop = 0, FormatBlur = 1, FormatOriginal = 2;
    static readonly string[] ColorNames = { "Weiß", "Gelb", "Orange", "Twitch-Lila" };
    static readonly string[] ColorValues = { "#FFFFFF", "#FFE14D", "#FF5A36", "#A970FF" };
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    readonly Config cfg; readonly string file, encoder, work;
    readonly Window w;
    readonly MediaElement player = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Stretch = Stretch.Fill };
    readonly Grid frame = new Grid();
    readonly Canvas overlay = new Canvas { Background = Brushes.Transparent, ClipToBounds = true };
    readonly Rectangle shadeLeft = Shade(), shadeRight = Shade(), cropBorder = new Rectangle { StrokeThickness = 4, IsHitTestVisible = false };
    readonly TextBlock titlePreview = new TextBlock { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Bold, IsHitTestVisible = false,
        FontFamily = new FontFamily("Segoe UI"), Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 0, Opacity = 1 } };
    readonly Slider seek = new Slider { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center, SmallChange = 0.1, LargeChange = 2 };
    readonly Canvas timeline = new Canvas { Height = 8, Margin = new Thickness(8, 4, 8, 0), ClipToBounds = true };
    readonly TextBlock time = new TextBlock { Text = "Lade …", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), MinWidth = 110 };
    readonly Button play = new Button();
    readonly ComboBox format = new ComboBox(), color = new ComboBox();
    readonly Slider position = new Slider { Minimum = 0, Maximum = 1, Value = 0.5, LargeChange = 0.1, SmallChange = 0.02 };
    readonly Slider titleSize = new Slider { Minimum = 40, Maximum = 160, LargeChange = 10, SmallChange = 5 };
    readonly Slider endSeconds = new Slider { Minimum = 2, Maximum = 8, TickFrequency = 1, IsSnapToTickEnabled = true, LargeChange = 1 };
    readonly TextBox title = new TextBox { AcceptsReturn = true, MaxLength = 120, MinHeight = 60, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox endLine1 = new TextBox { MaxLength = 60 }, endLine2 = new TextBox { MaxLength = 60 };
    readonly CheckBox titleFirst = new CheckBox { Content = "Nur in den ersten 3 Sekunden" }, endCard = new CheckBox { Content = "Endkarte anhängen" };
    readonly TextBlock formatNote = new TextBlock(), pieceNote = new TextBlock(), status = new TextBlock(), sizeLabel = new TextBlock(), endLabel = new TextBlock();
    readonly WrapPanel pieceChips = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
    readonly StackPanel positionRow = new StackPanel(), endFields = new StackPanel();
    readonly ProgressBar progress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
    readonly Button export = new Button { Content = "Video erstellen" };
    readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
    readonly List<Piece> pieces = new List<Piece>();

    Info info = new Info();
    double? markIn;
    bool paused, seekFromCode, dragging, busy, ready;
    volatile bool cancel;
    string preview;
    public string Watch; // set when the user wants to see the new video right away

    static Rectangle Shade() { return new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), IsHitTestVisible = false }; }

    public ClipEditor(Config cfg, string file, string encoder)
    {
        this.cfg = cfg; this.file = file; this.encoder = encoder ?? "";
        work = Path.Combine(cfg.Folder, ".buffer", "edit");
        w = new Window
        {
            Title = "Bearbeiten: " + Path.GetFileNameWithoutExtension(file), Width = 1180, Height = 760, MinWidth = 980, MinHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, UseLayoutRounding = true,
            Background = Ui.Brush("Bg"), Foreground = Ui.Brush("Text"), FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 13
        };
        w.SourceInitialized += delegate { Ui.DarkTitle(w); };
        w.Content = Layout();
        Wire();
        w.Closing += (s, e) =>
        {
            if (busy && !Ui.Ask(w, "Abbrechen?", "Das Video wird gerade erstellt. Beim Schließen wird es nicht fertig.", "Schließen", "Weiter warten")) { e.Cancel = true; return; }
            cancel = true;
        };
        w.Closed += delegate { timer.Stop(); player.Stop(); player.Close(); player.Source = null; CleanUp(); };
    }

    public void Show(Window owner)
    {
        if (owner != null && owner.IsVisible) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Load();
        timer.Start();
        w.ShowDialog();
    }

    // ---------- layout

    FrameworkElement Layout()
    {
        var root = new Grid { Margin = new Thickness(24, 20, 24, 20) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });

        // left: picture, timeline, play controls
        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frame.Children.Add(player);
        overlay.Children.Add(shadeLeft); overlay.Children.Add(shadeRight); overlay.Children.Add(cropBorder); overlay.Children.Add(titlePreview);
        frame.Children.Add(overlay);
        cropBorder.Stroke = Ui.Brush("Accent");
        left.Children.Add(new Border { Background = Brushes.Black, CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Child = new Viewbox { Stretch = Stretch.Uniform, Child = frame } });

        var bar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        play.Style = Ui.Style("PlayButton"); play.Content = ""; play.ToolTip = "Abspielen (Leertaste)";
        DockPanel.SetDock(play, Dock.Left); DockPanel.SetDock(time, Dock.Right);
        bar.Children.Add(play); bar.Children.Add(time);
        var seekStack = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        seekStack.Children.Add(seek); seekStack.Children.Add(timeline);
        bar.Children.Add(seekStack);
        Grid.SetRow(bar, 1); left.Children.Add(bar);

        var marks = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var setIn = new Button { Content = "Anfang hier  (I)" }; setIn.Click += delegate { MarkIn(); };
        var setOut = new Button { Content = "Ende hier, Stück fertig  (O)" }; setOut.Click += delegate { MarkOut(); };
        var clear = new Button { Content = "Alle Stücke löschen" }; clear.Click += delegate { pieces.Clear(); markIn = null; ShowPieces(); };
        marks.Children.Add(setIn); marks.Children.Add(setOut); marks.Children.Add(clear);
        Grid.SetRow(marks, 2); left.Children.Add(marks);
        var pieceBox = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        pieceNote.Style = Ui.Style("Sub"); pieceNote.TextWrapping = TextWrapping.Wrap;
        pieceBox.Children.Add(pieceNote); pieceBox.Children.Add(pieceChips);
        Grid.SetRow(pieceBox, 3); left.Children.Add(pieceBox);
        root.Children.Add(left);

        // right: settings and export
        var side = new DockPanel();
        Grid.SetColumn(side, 2);
        var foot = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        status.Style = Ui.Style("Sub"); status.TextWrapping = TextWrapping.Wrap; status.Margin = new Thickness(0, 0, 0, 10);
        progress.Style = Ui.Style("Meter"); progress.Foreground = Ui.Brush("Accent");
        export.Style = Ui.Style("Primary"); export.HorizontalAlignment = HorizontalAlignment.Stretch; export.Margin = new Thickness(0);
        foot.Children.Add(progress); foot.Children.Add(status); foot.Children.Add(export);
        DockPanel.SetDock(foot, Dock.Bottom);
        side.Children.Add(foot);

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "Format", Style = Ui.Style("H2"), Margin = new Thickness(0, 0, 0, 8) });
        foreach (var f in new[] { "Hochformat 9:16, Ausschnitt", "Hochformat 9:16, ganzes Bild", "Original (wie aufgenommen)" }) format.Items.Add(f);
        panel.Children.Add(format);
        formatNote.Style = Ui.Style("Sub"); formatNote.TextWrapping = TextWrapping.Wrap; formatNote.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(formatNote);
        positionRow.Margin = new Thickness(0, 12, 0, 0);
        positionRow.Children.Add(new TextBlock { Text = "Bildausschnitt", Foreground = Ui.Brush("Muted"), Margin = new Thickness(0, 0, 0, 8) });
        positionRow.Children.Add(position);
        panel.Children.Add(positionRow);

        panel.Children.Add(new TextBlock { Text = "Titel", Style = Ui.Style("H2"), Margin = new Thickness(0, 24, 0, 8) });
        panel.Children.Add(title);
        var sizeHead = new DockPanel { Margin = new Thickness(0, 12, 0, 8) };
        DockPanel.SetDock(sizeLabel, Dock.Right); sizeLabel.FontWeight = FontWeights.SemiBold;
        sizeHead.Children.Add(sizeLabel); sizeHead.Children.Add(new TextBlock { Text = "Schriftgröße", Foreground = Ui.Brush("Muted") });
        panel.Children.Add(sizeHead); panel.Children.Add(titleSize);
        panel.Children.Add(new TextBlock { Text = "Farbe", Foreground = Ui.Brush("Muted"), Margin = new Thickness(0, 12, 0, 8) });
        foreach (var c in ColorNames) color.Items.Add(c);
        panel.Children.Add(color);
        titleFirst.Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(titleFirst);

        panel.Children.Add(new TextBlock { Text = "Endkarte", Style = Ui.Style("H2"), Margin = new Thickness(0, 24, 0, 8) });
        panel.Children.Add(endCard);
        endFields.Margin = new Thickness(0, 12, 0, 0);
        endFields.Children.Add(new TextBlock { Text = "Obere Zeile", Foreground = Ui.Brush("Muted"), Margin = new Thickness(0, 0, 0, 8) });
        endFields.Children.Add(endLine1);
        endFields.Children.Add(new TextBlock { Text = "Dein Kanal", Foreground = Ui.Brush("Muted"), Margin = new Thickness(0, 12, 0, 8) });
        endFields.Children.Add(endLine2);
        var endHead = new DockPanel { Margin = new Thickness(0, 12, 0, 8) };
        DockPanel.SetDock(endLabel, Dock.Right); endLabel.FontWeight = FontWeights.SemiBold;
        endHead.Children.Add(endLabel); endHead.Children.Add(new TextBlock { Text = "Dauer", Foreground = Ui.Brush("Muted") });
        endFields.Children.Add(endHead); endFields.Children.Add(endSeconds);
        panel.Children.Add(endFields);

        side.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Content = panel, Padding = new Thickness(0, 0, 10, 0) });
        root.Children.Add(side);
        return root;
    }

    // ---------- behaviour

    void Wire()
    {
        format.SelectedIndex = Math.Max(0, Math.Min(2, cfg.EditFormat));
        titleSize.Value = Math.Max(40, Math.Min(160, cfg.EditTitleSize));
        color.SelectedIndex = Math.Max(0, Math.Min(ColorValues.Length - 1, cfg.EditTitleColor));
        titleFirst.IsChecked = cfg.EditTitleFirst;
        endCard.IsChecked = cfg.EndCard;
        endLine1.Text = cfg.EndLine1; endLine2.Text = cfg.EndLine2;
        endSeconds.Value = Math.Max(2, Math.Min(8, cfg.EndSeconds));

        format.SelectionChanged += delegate { Redraw(); };
        position.ValueChanged += delegate { Redraw(); };
        title.TextChanged += delegate { Redraw(); };
        titleSize.ValueChanged += delegate { Redraw(); };
        color.SelectionChanged += delegate { Redraw(); };
        endCard.Click += delegate { Redraw(); };
        endSeconds.ValueChanged += delegate { Redraw(); };

        play.Click += delegate { TogglePlay(); };
        seek.ValueChanged += delegate { if (!seekFromCode && ready) player.Position = TimeSpan.FromSeconds(seek.Value); };
        player.MediaOpened += delegate
        {
            ready = true;
            if (player.NaturalDuration.HasTimeSpan && info.Seconds <= 0) info.Seconds = player.NaturalDuration.TimeSpan.TotalSeconds;
            seek.Maximum = Math.Max(0.1, info.Seconds);
            player.Pause(); paused = true; PlayIcon();
            Redraw(); ShowPieces();
        };
        player.MediaEnded += delegate { player.Pause(); paused = true; PlayIcon(); };
        player.MediaFailed += (s, e) => { status.Text = "Vorschau geht nicht: " + e.ErrorException.Message; };
        timeline.SizeChanged += delegate { DrawTimeline(); };

        overlay.MouseLeftButtonDown += (s, e) => { if (format.SelectedIndex != FormatCrop) { TogglePlay(); return; } dragging = true; overlay.CaptureMouse(); Drag(e.GetPosition(overlay).X); };
        overlay.MouseMove += (s, e) => { if (dragging) Drag(e.GetPosition(overlay).X); };
        overlay.MouseLeftButtonUp += delegate { dragging = false; overlay.ReleaseMouseCapture(); };
        overlay.Cursor = Cursors.SizeWE;

        w.PreviewKeyDown += (s, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) return;
            if (e.Key == Key.Space) { TogglePlay(); e.Handled = true; }
            else if (e.Key == Key.I) { MarkIn(); e.Handled = true; }
            else if (e.Key == Key.O) { MarkOut(); e.Handled = true; }
            else if (e.Key == Key.Left) { Jump(-1); e.Handled = true; }
            else if (e.Key == Key.Right) { Jump(1); e.Handled = true; }
            else if (e.Key == Key.Escape) { w.Close(); e.Handled = true; }
        };
        export.Click += delegate { if (busy) cancel = true; else Export(); };
        timer.Tick += delegate { Tick(); };
        status.Text = "Lade den Clip …";
        ShowPieces();
    }

    void Load()
    {
        new Thread(() =>
        {
            Info got = null; string copy = null;
            try
            {
                Directory.CreateDirectory(work);
                got = Probe(file);
                // The Windows player stays silent on files with several audio tracks, so the preview gets only track 1.
                copy = Path.Combine(work, "preview_" + Process.GetCurrentProcess().Id + "_" + Environment.TickCount + ".mp4");
                bool ok;
                string err = FFmpeg.Run("-y -i \"" + file + "\" -map 0:v:0 -map 0:a:0? -c copy \"" + copy + "\"", out ok);
                if (!ok) { Log.Write("Editor-Vorschau fehlgeschlagen, nehme Original: " + err.Split('\n').Last().Trim()); copy = null; }
            }
            catch (Exception e) { Log.Write("Editor laden: " + e.Message); }
            w.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!w.IsVisible) return;
                if (got != null) info = got;
                preview = copy;
                frame.Width = info.Width; frame.Height = info.Height;
                overlay.Width = info.Width; overlay.Height = info.Height;
                player.Source = new Uri(copy ?? file);
                player.Play(); // MediaOpened pauses again, this only makes it load
                status.Text = "";
                Redraw();
            }));
        }) { IsBackground = true }.Start();
    }

    static Info Probe(string path)
    {
        bool ok;
        string s = FFmpeg.Run("-loglevel info -i \"" + path + "\"", out ok);
        var i = new Info();
        var d = Regex.Match(s, @"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)");
        if (d.Success) i.Seconds = int.Parse(d.Groups[1].Value) * 3600 + int.Parse(d.Groups[2].Value) * 60 + double.Parse(d.Groups[3].Value, Inv);
        var v = Regex.Match(s, @"Video: [^\r\n]*?, (\d{2,5})x(\d{2,5})");
        if (v.Success) { i.Width = int.Parse(v.Groups[1].Value); i.Height = int.Parse(v.Groups[2].Value); }
        var f = Regex.Match(s, @"Video: [^\r\n]*?(\d+(?:\.\d+)?) fps");
        if (f.Success) i.Fps = double.Parse(f.Groups[1].Value, Inv);
        i.Audio = Regex.IsMatch(s, @"Stream #\d+:\d+[^\r\n]*: Audio:");
        return i;
    }

    void TogglePlay()
    {
        if (!ready) return;
        if (paused && player.Position.TotalSeconds >= info.Seconds - 0.05) player.Position = TimeSpan.Zero;
        paused = !paused;
        if (paused) player.Pause(); else player.Play();
        PlayIcon();
    }

    void PlayIcon() { play.Content = paused ? "" : ""; play.ToolTip = paused ? "Abspielen (Leertaste)" : "Pause (Leertaste)"; }

    void Jump(double by) { if (ready) player.Position = TimeSpan.FromSeconds(Math.Max(0, Math.Min(info.Seconds, player.Position.TotalSeconds + by))); }

    double Now { get { return ready ? Math.Min(info.Seconds, player.Position.TotalSeconds) : 0; } }

    void MarkIn() { if (!ready) return; markIn = Now; ShowPieces(); }

    void MarkOut()
    {
        if (!ready) return;
        double from = markIn ?? (pieces.Count > 0 ? pieces.Last().To : 0), to = Now;
        if (to - from < 0.3) { pieceNote.Text = "Das Ende muss hinter dem Anfang liegen. Erst zum Ende des Stücks spulen, dann „Ende hier“ drücken."; return; }
        pieces.Add(new Piece { From = from, To = to });
        markIn = null;
        ShowPieces();
    }

    void Drag(double x)
    {
        double cw = info.Height * 9.0 / 16, room = info.Width - cw;
        if (room <= 0) return;
        position.Value = Math.Max(0, Math.Min(1, (x - cw / 2) / room));
    }

    static string T(double s) { return ((int)(s / 60)) + ":" + (s % 60).ToString("00.0", Inv); }

    double Total
    {
        get
        {
            double main = pieces.Count == 0 ? info.Seconds : pieces.Sum(p => p.To - p.From);
            return main + (endCard.IsChecked == true ? endSeconds.Value : 0);
        }
    }

    void ShowPieces()
    {
        pieceChips.Children.Clear();
        for (int i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            var go = new Button { Style = Ui.Style("Bare"), Content = new TextBlock { Text = (i + 1) + ".  " + T(p.From) + " bis " + T(p.To), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) }, ToolTip = "Hinspringen" };
            go.Click += delegate { if (ready) player.Position = TimeSpan.FromSeconds(p.From); };
            var x = new Button { Style = Ui.Style("IconButton"), Content = "", ToolTip = "Stück entfernen", Width = 26, Height = 26, FontSize = 10 };
            x.Click += delegate { pieces.Remove(p); ShowPieces(); };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(go); row.Children.Add(x);
            pieceChips.Children.Add(new Border { Background = Ui.Brush("Field"), CornerRadius = new CornerRadius(15), Padding = new Thickness(0, 2, 3, 2), Margin = new Thickness(0, 0, 8, 8), Child = row });
        }
        string state = markIn.HasValue ? "Anfang gesetzt bei " + T(markIn.Value) + ". Jetzt zum Ende spulen und „Ende hier“ drücken (O)."
            : pieces.Count == 0 ? "Ohne Stücke wird der ganze Clip genommen. Für ein Stück: zum Anfang spulen, „Anfang hier“ (I), zum Ende spulen, „Ende hier“ (O). Mehrere Stücke werden hintereinander gesetzt."
            : "";
        pieceNote.Text = state + (state == "" ? "" : " ") + "Länge des fertigen Videos: " + T(Total) + (Total > 60 ? " (TikTok und Reels zeigen bis 60 s am besten)" : "");
        DrawTimeline();
    }

    void DrawTimeline()
    {
        timeline.Children.Clear();
        double width = timeline.ActualWidth;
        if (width < 10 || info.Seconds <= 0) return;
        timeline.Children.Add(new Rectangle { Width = width, Height = 4, Fill = Ui.Brush("Line"), RadiusX = 2, RadiusY = 2 });
        Canvas.SetTop(timeline.Children[0], 2);
        foreach (var p in pieces)
        {
            var r = new Rectangle { Width = Math.Max(2, (p.To - p.From) / info.Seconds * width), Height = 8, Fill = Ui.Brush("Accent"), RadiusX = 2, RadiusY = 2 };
            Canvas.SetLeft(r, p.From / info.Seconds * width);
            timeline.Children.Add(r);
        }
        if (markIn.HasValue)
        {
            var m = new Rectangle { Width = 2, Height = 8, Fill = Ui.Brush("Good") };
            Canvas.SetLeft(m, markIn.Value / info.Seconds * width);
            timeline.Children.Add(m);
        }
    }

    void Redraw()
    {
        int f = format.SelectedIndex;
        double W = info.Width, H = info.Height, cw = H * 9.0 / 16;
        sizeLabel.Text = ((int)titleSize.Value).ToString();
        endLabel.Text = (int)endSeconds.Value + " s";
        positionRow.Visibility = f == FormatCrop ? Visibility.Visible : Visibility.Collapsed;
        endFields.IsEnabled = endCard.IsChecked == true; endFields.Opacity = endFields.IsEnabled ? 1 : 0.45;
        formatNote.Text = f == FormatCrop ? "1080 × 1920. Den hellen Bereich im Bild mit der Maus verschieben, zum Beispiel aufs Fadenkreuz oder die Facecam."
            : f == FormatBlur ? "1080 × 1920. Das ganze Bild in der Mitte, oben und unten der gleiche Clip unscharf. Gut, wenn alles im Bild wichtig ist."
            : "Gleiche Größe wie die Aufnahme, zum Beispiel für YouTube.";
        overlay.Cursor = f == FormatCrop ? Cursors.SizeWE : Cursors.Hand;

        bool crop = f == FormatCrop && W > cw;
        double x = crop ? (W - cw) * position.Value : 0, boxW = crop ? cw : W;
        shadeLeft.Visibility = shadeRight.Visibility = cropBorder.Visibility = crop ? Visibility.Visible : Visibility.Collapsed;
        if (crop)
        {
            shadeLeft.Width = Math.Max(0, x); shadeLeft.Height = H; Canvas.SetLeft(shadeLeft, 0);
            shadeRight.Width = Math.Max(0, W - x - cw); shadeRight.Height = H; Canvas.SetLeft(shadeRight, x + cw);
            cropBorder.Width = cw; cropBorder.Height = H; Canvas.SetLeft(cropBorder, x);
        }
        // Title as it will look. For the blurred format the picture is smaller than the frame, so the preview only roughly fits there.
        string text = title.Text.Trim();
        titlePreview.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        titlePreview.Text = text;
        // Font sizes count in pixels of a 1920 high picture. In the blurred format the clip is 1080 wide.
        double scale = H / 1920.0;
        if (f == FormatBlur) { boxW = W; scale = W / 1080.0; }
        titlePreview.FontSize = Math.Max(4, titleSize.Value * scale);
        titlePreview.Width = boxW * 0.92;
        titlePreview.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ColorValues[Math.Max(0, color.SelectedIndex)]));
        Canvas.SetLeft(titlePreview, x + boxW * 0.04);
        Canvas.SetTop(titlePreview, f == FormatBlur ? H * 0.04 : H * 0.08);
        ShowPieces();
    }

    void Tick()
    {
        if (!ready) return;
        double at = Now;
        seekFromCode = true; seek.Value = at; seekFromCode = false;
        time.Text = T(at) + " / " + T(info.Seconds);
        titlePreview.Opacity = titleFirst.IsChecked == true && FinalTime(at) >= 3 ? 0.35 : 1;
    }

    // Where a moment of the clip lands in the finished video, or -1 when it is cut away.
    double FinalTime(double at)
    {
        if (pieces.Count == 0) return at;
        double sum = 0;
        foreach (var p in pieces) { if (at >= p.From && at <= p.To) return sum + at - p.From; sum += p.To - p.From; }
        return -1;
    }

    // ---------- export

    static string FontFile()
    {
        foreach (var f in new[] { "segoeuib.ttf", "arialbd.ttf", "arial.ttf" })
        {
            string p = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), f);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // Paths inside a filter: forward slashes and an escaped drive colon, the form ffmpeg accepts on Windows.
    static string FilterPath(string p) { return p.Replace('\\', '/').Replace(":", "\\:"); }
    static string N(double v) { return v.ToString("0.###", Inv); }
    static string Hex(string c) { return "0x" + c.TrimStart('#'); }

    string WriteText(string name, string text)
    {
        string p = System.IO.Path.Combine(work, name + ".txt");
        File.WriteAllText(p, text.Replace("\r\n", "\n").Replace("\r", "\n").Trim('\n'), new UTF8Encoding(false));
        return p;
    }

    string Graph(out double total)
    {
        int f = format.SelectedIndex;
        if (f == FormatCrop && info.Width < info.Height * 9 / 16) f = FormatBlur; // already narrower than 9:16, nothing to cut away
        int ow = f == FormatOriginal ? info.Width / 2 * 2 : 1080, oh = f == FormatOriginal ? info.Height / 2 * 2 : 1920;
        int fps = (int)Math.Round(Math.Max(24, Math.Min(120, info.Fps)));
        var use = pieces.Count > 0 ? pieces.ToList() : new List<Piece> { new Piece { From = 0, To = info.Seconds } };
        string font = FontFile();
        var g = new StringBuilder();
        total = 0;
        for (int i = 0; i < use.Count; i++)
        {
            var p = use[i]; total += p.To - p.From;
            g.Append("[0:v:0]trim=start=" + N(p.From) + ":end=" + N(p.To) + ",setpts=PTS-STARTPTS[v" + i + "];");
            if (info.Audio) g.Append("[0:a:0]atrim=start=" + N(p.From) + ":end=" + N(p.To) + ",asetpts=PTS-STARTPTS,aformat=sample_rates=48000:channel_layouts=stereo[a" + i + "];");
            else g.Append("anullsrc=r=48000:cl=stereo,atrim=duration=" + N(p.To - p.From) + "[a" + i + "];");
        }
        for (int i = 0; i < use.Count; i++) g.Append("[v" + i + "][a" + i + "]");
        g.Append("concat=n=" + use.Count + ":v=1:a=1[cv][ca];");

        string tail = ",setsar=1,fps=" + fps + ",format=yuv420p[fv];";
        if (f == FormatCrop)
            g.Append("[cv]crop=w=trunc(ih*9/16/2)*2:h=ih:x=(iw-ow)*" + N(position.Value) + ":y=0,scale=1080:1920" + tail);
        else if (f == FormatBlur)
            g.Append("[cv]split[b0][f0];[b0]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=24:2,eq=brightness=-0.08[bg];[f0]scale=1080:-2[fg];[bg][fg]overlay=(W-w)/2:(H-h)/2" + tail);
        else
            g.Append("[cv]scale=" + ow + ":" + oh + tail);

        string last = "fv", text = title.Text.Trim();
        if (text != "" && font != null)
        {
            double scale = f == FormatOriginal ? oh / 1920.0 : 1;
            int size = (int)Math.Round(titleSize.Value * scale);
            g.Append("[fv]drawtext=fontfile='" + FilterPath(font) + "':textfile='" + FilterPath(WriteText("title", text)) + "':expansion=none:fontsize=" + size +
                ":fontcolor=" + Hex(ColorValues[Math.Max(0, color.SelectedIndex)]) + ":borderw=" + Math.Max(2, size / 14) + ":bordercolor=black@0.85:line_spacing=" + size / 6 +
                ":x=(w-text_w)/2:y=h*" + (f == FormatBlur ? "0.06" : "0.1") + (titleFirst.IsChecked == true ? ":enable='lt(t,3)'" : "") + "[tv];");
            last = "tv";
        }

        if (endCard.IsChecked == true)
        {
            double d = endSeconds.Value; total += d;
            g.Append("color=c=0x0E0E10:s=" + ow + "x" + oh + ":r=" + fps + ":d=" + N(d) + ",format=yuv420p");
            if (font != null)
            {
                int big = (int)(oh * 0.045), small = (int)(oh * 0.028);
                if (endLine1.Text.Trim() != "")
                    g.Append(",drawtext=fontfile='" + FilterPath(font) + "':textfile='" + FilterPath(WriteText("end1", endLine1.Text.Trim())) + "':expansion=none:fontsize=" + small + ":fontcolor=0xECEDEE:x=(w-text_w)/2:y=h/2-text_h-" + (big / 2 + 30));
                if (endLine2.Text.Trim() != "")
                    g.Append(",drawtext=fontfile='" + FilterPath(font) + "':textfile='" + FilterPath(WriteText("end2", endLine2.Text.Trim())) + "':expansion=none:fontsize=" + big + ":fontcolor=white:box=1:boxcolor=0x9146FF:boxborderw=" + big / 2 + ":x=(w-text_w)/2:y=h/2");
            }
            g.Append(",fade=t=in:st=0:d=0.4,setsar=1[ev];");
            g.Append("anullsrc=r=48000:cl=stereo,atrim=duration=" + N(d) + "[ea];");
            g.Append("[ca]afade=t=out:st=" + N(Math.Max(0, total - d - 0.4)) + ":d=0.4[cf];");
            g.Append("[" + last + "][cf][ev][ea]concat=n=2:v=1:a=1[outv][outa]");
        }
        else g.Append("[" + last + "]null[outv];[ca]anull[outa]");
        return g.ToString();
    }

    // Hardware encoder of this PC first, the processor as fallback.
    List<string> Codecs()
    {
        var list = new List<string>();
        if (encoder == "h264_nvenc") list.Add("-c:v h264_nvenc -preset p5 -rc vbr -cq 21 -b:v 0");
        if (encoder == "h264_amf") list.Add("-c:v h264_amf -quality quality -rc cqp -qp_i 20 -qp_p 22");
        if (encoder == "h264_qsv") list.Add("-c:v h264_qsv -global_quality 22");
        list.Add("-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p");
        return list;
    }

    void Export()
    {
        if (!ready || info.Seconds <= 0) return;
        Save();
        double total; string graph;
        try { Directory.CreateDirectory(work); graph = Graph(out total); }
        catch (Exception e) { status.Text = "Geht nicht: " + e.Message; return; }
        if (FontFile() == null && (title.Text.Trim() != "" || endCard.IsChecked == true)) Log.Write("Editor: keine Schrift gefunden, Text wird weggelassen");
        string name = CleanName(Path.GetFileNameWithoutExtension(file)) + " (Short)", target = Path.Combine(cfg.Folder, name + ".mp4");
        for (int n = 2; File.Exists(target); n++) target = Path.Combine(cfg.Folder, name + " " + n + ".mp4");
        string tmp = Path.Combine(work, "out.mp4");
        busy = true; cancel = false;
        export.Content = "Abbrechen"; export.ClearValue(FrameworkElement.StyleProperty);
        progress.Value = 0; progress.Visibility = Visibility.Visible;
        status.Text = "Wird erstellt …";
        Log.Write("Editor: " + Path.GetFileName(file) + " -> " + Path.GetFileName(target) + ", " + format.SelectedItem + ", " + (pieces.Count == 0 ? "ganzer Clip" : pieces.Count + " Stücke") + ", " + T(total));
        var codecs = Codecs();
        new Thread(() =>
        {
            string err = ""; bool ok = false;
            foreach (var codec in codecs)
            {
                if (cancel) break;
                string args = "-i \"" + file + "\" -filter_complex \"" + graph + "\" -map \"[outv]\" -map \"[outa]\" " + codec + " -c:a aac -b:a 192k -movflags +faststart \"" + tmp + "\"";
                ok = Encode(args, total, out err);
                if (ok) break;
                if (!cancel) Log.Write("Editor: " + codec.Split(' ')[1] + " ging nicht: " + Last(err));
            }
            if (ok && !cancel)
                try { File.Move(tmp, target); }
                catch (Exception e) { ok = false; err = e.Message; }
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            w.Dispatcher.BeginInvoke(new Action(() => Done(ok && !cancel, cancel, target, err)));
        }) { IsBackground = true }.Start();
    }

    bool Encode(string args, double total, out string err)
    {
        using (var p = FFmpeg.Start("-y -nostats -progress pipe:1 " + args, ProcessPriorityClass.BelowNormal))
        {
            var sb = new StringBuilder();
            p.StandardInput.Close();
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.BeginErrorReadLine();
            string line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (cancel) { try { p.Kill(); } catch (InvalidOperationException) { } break; }
                var m = Regex.Match(line, @"^out_time_(?:us|ms)=(\d+)");
                if (m.Success && total > 0)
                {
                    double done = long.Parse(m.Groups[1].Value) / 1e6 / total;
                    w.Dispatcher.BeginInvoke(new Action(() => { progress.Value = Math.Min(1, done); status.Text = "Wird erstellt … " + (int)(Math.Min(1, done) * 100) + " %"; }));
                }
            }
            p.WaitForExit();
            lock (sb) err = sb.ToString().Trim();
            return !cancel && p.ExitCode == 0;
        }
    }

    static string Last(string err) { var lines = err.Split('\n').Select(l => l.Trim()).Where(l => l != "").ToList(); return lines.Count == 0 ? "" : lines.Last(); }

    void Done(bool ok, bool stopped, string target, string err)
    {
        busy = false;
        export.Content = "Video erstellen"; export.Style = Ui.Style("Primary");
        progress.Visibility = Visibility.Collapsed;
        if (!w.IsVisible) return;
        if (stopped) { status.Text = "Abgebrochen."; return; }
        if (!ok) { status.Text = "Hat nicht geklappt: " + Last(err) + " (Details im Log)"; Log.Write("Editor fehlgeschlagen: " + err); return; }
        Log.Write("Editor: gespeichert " + Path.GetFileName(target));
        status.Text = "Gespeichert: " + Path.GetFileName(target);
        if (Ui.Ask(w, "Video fertig", "„" + Path.GetFileNameWithoutExtension(target) + "“ liegt jetzt bei deinen Clips.", "Ansehen", "Weiter bearbeiten")) { Watch = target; w.Close(); }
    }

    void Save()
    {
        cfg.EditFormat = format.SelectedIndex; cfg.EditTitleSize = (int)titleSize.Value; cfg.EditTitleColor = color.SelectedIndex; cfg.EditTitleFirst = titleFirst.IsChecked == true;
        cfg.EndCard = endCard.IsChecked == true; cfg.EndLine1 = endLine1.Text; cfg.EndLine2 = endLine2.Text; cfg.EndSeconds = (int)endSeconds.Value;
        try { cfg.Save(); } catch (Exception e) { Log.Write("Einstellungen speichern: " + e.Message); }
    }

    void CleanUp()
    {
        Save();
        new Thread(() =>
        {
            for (int i = 0; i < 20; i++) // the player may need a moment to let go of the preview
                try { if (preview != null && File.Exists(preview)) File.Delete(preview); break; }
                catch (IOException) { Thread.Sleep(150); }
        }) { IsBackground = true }.Start();
    }

    static string CleanName(string s) { return string.Concat(s.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.'); }
}
