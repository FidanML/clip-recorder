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
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

// Turns a clip into a short for TikTok, Reels or Shorts. The timeline works like a cut page in a video editor:
// the clip lies on a track, it gets split at the red line, pieces are deleted, trimmed at their edges, moved and sped up.
// Everything is drawn by ffmpeg in one go, so the result is a normal MP4 next to the other clips.
class ClipEditor
{
    class Seg
    {
        public double From, To, Speed = 1; // seconds of the source clip, speed 2 = twice as fast
        public double Len { get { return (To - From) / Speed; } }
        public Seg Copy() { return new Seg { From = From, To = To, Speed = Speed }; }
    }
    class Info { public int Width = 1920, Height = 1080; public double Seconds, Fps = 60; public bool Audio; }
    enum Mode { None, Scrub, TrimLeft, TrimRight, Move }

    public const int FormatCrop = 0, FormatBlur = 1, FormatOriginal = 2;
    static readonly string[] ColorNames = { "Weiß", "Gelb", "Orange", "Twitch-Lila" };
    static readonly string[] ColorValues = { "#FFFFFF", "#FFE14D", "#FF5A36", "#A970FF" };
    static readonly string[] Places = { "Oben", "Mitte", "Unten" };
    static readonly double[] Speeds = { 0.5, 0.75, 1, 1.5, 2, 3 };
    static readonly string[] SpeedNames = { "0,5× langsam", "0,75×", "1× normal", "1,5×", "2× schnell", "3×" };
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";

    // timeline geometry in pixels
    const double Pad = 10, RulerH = 24, VideoTop = 28, VideoH = 64, LabelH = 17, AudioTop = 96, AudioH = 42, MusicTop = 142, MusicH = 20, TrackH = 168;
    const double MinPiece = 0.2, MaxZoom = 60, Grip = 7;
    const int PeakRate = 100; // waveform values per second

    static readonly Brush TrackBg = Frozen("#111215"), LaneBg = Frozen("#1A1B20"), VideoFill = Frozen("#2A4A75"), VideoLabel = Frozen("#1C3456"),
        AudioFill = Frozen("#21452F"), Wave = Frozen("#7FD69A"), MusicFill = Frozen("#4A3372"), Select = Frozen("#FFB347"), Edge = Frozen("#0B121C"),
        HeadBrush = Frozen("#FF4D4D"), TickMark = Frozen("#4D5159"), Drop = Frozen("#FFFFFF");

    readonly Config cfg; readonly string file, encoder, work;
    readonly Window w;
    readonly MediaElement player = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Stretch = Stretch.Fill };
    readonly MediaElement music = new MediaElement { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, Width = 0, Height = 0 };
    readonly Grid frame = new Grid();
    readonly Canvas overlay = new Canvas { Background = Brushes.Transparent, ClipToBounds = true };
    readonly Rectangle shadeLeft = Shade(), shadeRight = Shade(), shadeTop = Shade(), shadeBottom = Shade(), cropBorder = new Rectangle { StrokeThickness = 4, IsHitTestVisible = false };
    readonly TextBlock titlePreview = new TextBlock { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Bold, IsHitTestVisible = false,
        FontFamily = new FontFamily("Segoe UI"), Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 0, Opacity = 1 } };

    readonly Canvas track = new Canvas { Height = TrackH, ClipToBounds = true, Background = TrackBg, Focusable = true, FocusVisualStyle = null };
    readonly Rectangle playLine = new Rectangle { Width = 2, Height = TrackH, Fill = HeadBrush, IsHitTestVisible = false };
    readonly Polygon playKnob = new Polygon { Fill = HeadBrush, IsHitTestVisible = false, Points = new PointCollection { new Point(-6, 0), new Point(6, 0), new Point(6, 8), new Point(0, 14), new Point(-6, 8) } };
    readonly TextBlock time = new TextBlock { Text = "Lade …", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), MinWidth = 120, FontFamily = new FontFamily("Cascadia Mono, Consolas") };
    readonly TextBlock lengthLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
    readonly TextBlock hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 0, 0) };
    readonly Button play = new Button(), export = new Button { Content = "Video erstellen" };
    readonly ComboBox format = new ComboBox(), color = new ComboBox(), place = new ComboBox(), speed = new ComboBox { Width = 130 };
    readonly Slider zoomPic = new Slider { Minimum = 100, Maximum = 250, LargeChange = 25, SmallChange = 5 };
    readonly Slider timeZoom = new Slider { Minimum = 0, Maximum = 1, Width = 120, VerticalAlignment = VerticalAlignment.Center, LargeChange = 0.1, SmallChange = 0.02 };
    readonly Slider titleSize = new Slider { Minimum = 40, Maximum = 160, LargeChange = 10, SmallChange = 5 };
    readonly Slider endSeconds = new Slider { Minimum = 2, Maximum = 8, TickFrequency = 1, IsSnapToTickEnabled = true, LargeChange = 1 };
    readonly Slider clipVolume = new Slider { Minimum = 0, Maximum = 200, LargeChange = 10, SmallChange = 5 };
    readonly Slider musicVolume = new Slider { Minimum = 0, Maximum = 100, LargeChange = 10, SmallChange = 5 };
    readonly TextBox title = new TextBox { AcceptsReturn = true, MaxLength = 120, MinHeight = 60, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox endLine1 = new TextBox { MaxLength = 60 }, endLine2 = new TextBox { MaxLength = 60 };
    readonly CheckBox titleFirst = new CheckBox { Content = "Nur in den ersten 3 Sekunden" }, endCard = new CheckBox { Content = "Endkarte anhängen" };
    readonly CheckBox fade = new CheckBox { Content = "Am Anfang einblenden, am Ende ausblenden" };
    readonly TextBlock formatNote = new TextBlock(), status = new TextBlock(), sizeLabel = new TextBlock(), endLabel = new TextBlock(), zoomLabel = new TextBlock(),
        clipVolLabel = new TextBlock(), musicVolLabel = new TextBlock(), musicName = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly StackPanel cropRow = new StackPanel(), endFields = new StackPanel(), musicFields = new StackPanel();
    readonly ProgressBar progress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
    readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
    readonly Stack<List<Seg>> undo = new Stack<List<Seg>>(), redo = new Stack<List<Seg>>();

    List<Seg> segs = new List<Seg>();
    Info info = new Info();
    BitmapSource[] thumbs; float[] peaks; double thumbAspect = 16.0 / 9;
    int selected = -1, playSeg;
    double outPos, zoom = 1, scroll, pps, cropX = 0.5, cropY = 0.5, jumpOut, musicLen;
    bool paused = true, busy, ready, quiet, picDrag;
    DateTime jumped, hintUntil;
    Mode drag; int dragSeg, moveTarget; double dragX0, leftGap; Seg dragOrig; List<Seg> dragBefore; bool moved;
    string musicFile;
    volatile bool cancel;
    string preview;
    public string Watch; // set when the user wants to see the new video right away

    static Rectangle Shade() { return new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), IsHitTestVisible = false }; }
    static Brush Frozen(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }

    public ClipEditor(Config cfg, string file, string encoder)
    {
        this.cfg = cfg; this.file = file; this.encoder = encoder ?? "";
        work = Path.Combine(cfg.Folder, ".buffer", "edit");
        w = new Window
        {
            Title = "Bearbeiten: " + Path.GetFileNameWithoutExtension(file), Width = 1280, Height = 860, MinWidth = 1060, MinHeight = 700,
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
        w.Closed += delegate
        {
            timer.Stop(); player.Stop(); player.Close(); player.Source = null;
            music.Stop(); music.Close(); music.Source = null;
            CleanUp();
        };
    }

    public void Show(Window owner)
    {
        if (owner != null && owner.IsVisible) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Load();
        timer.Start();
        w.ShowDialog();
    }

    // ---------- layout

    static Button Tool(string glyph, string text, string tip)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, text == "" ? 0 : 7, 0) });
        if (text != "") sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return new Button { Content = sp, ToolTip = tip, Margin = new Thickness(0, 0, 6, 0) };
    }

    static Button Icon(string glyph, string tip)
    {
        return new Button { Style = Ui.Style("IconButton"), Content = glyph, ToolTip = tip, Width = 34, Height = 34, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
    }

    static DockPanel Head(string text, TextBlock value, double top)
    {
        var d = new DockPanel { Margin = new Thickness(0, top, 0, 8) };
        DockPanel.SetDock(value, Dock.Right); value.FontWeight = FontWeights.SemiBold;
        d.Children.Add(value); d.Children.Add(new TextBlock { Text = text, Foreground = Ui.Brush("Muted") });
        return d;
    }

    static TextBlock Label(string text, double top) { return new TextBlock { Text = text, Foreground = Ui.Brush("Muted"), Margin = new Thickness(0, top, 0, 8) }; }
    static TextBlock Section(string text) { return new TextBlock { Text = text, Style = Ui.Style("H2"), Margin = new Thickness(0, 24, 0, 8) }; }

    FrameworkElement Layout()
    {
        var root = new Grid { Margin = new Thickness(24, 20, 24, 20) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });

        // left: picture, transport, tools, timeline
        var left = new Grid();
        for (int i = 0; i < 5; i++) left.RowDefinitions.Add(new RowDefinition { Height = i == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        frame.Children.Add(player);
        frame.Children.Add(music);
        foreach (var e in new UIElement[] { shadeLeft, shadeRight, shadeTop, shadeBottom, cropBorder, titlePreview }) overlay.Children.Add(e);
        frame.Children.Add(overlay);
        cropBorder.Stroke = Ui.Brush("Accent");
        left.Children.Add(new Border { Background = Brushes.Black, CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Child = new Viewbox { Stretch = Stretch.Uniform, Child = frame } });

        var bar = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        var prevCut = Icon("", "Zum vorigen Schnitt (Pfeil hoch)"); prevCut.Click += delegate { Cut(-1); };
        var back = Icon("", "Ein Bild zurück (Pfeil links, mit Umschalt 1 Sekunde)"); back.Click += delegate { Step(-1, false); };
        play.Style = Ui.Style("PlayButton"); play.Margin = new Thickness(4, 0, 8, 0);
        var fwd = Icon("", "Ein Bild vor (Pfeil rechts, mit Umschalt 1 Sekunde)"); fwd.Click += delegate { Step(1, false); };
        var nextCut = Icon("", "Zum nächsten Schnitt (Pfeil runter)"); nextCut.Click += delegate { Cut(1); };
        foreach (var b in new UIElement[] { prevCut, back, play, fwd, nextCut, time }) { DockPanel.SetDock(b, Dock.Left); bar.Children.Add(b); }
        DockPanel.SetDock(lengthLabel, Dock.Right); bar.Children.Add(lengthLabel);
        Grid.SetRow(bar, 1); left.Children.Add(bar);

        var tools = new DockPanel { Margin = new Thickness(0, 12, 0, 8) };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        var zoomOut = Tool("", "", "Zeitleiste kleiner (Minus)"); zoomOut.Click += delegate { SetZoom(zoom / 1.5, HeadX()); };
        var zoomIn = Tool("", "", "Zeitleiste größer (Plus, oder Strg und Mausrad)"); zoomIn.Click += delegate { SetZoom(zoom * 1.5, HeadX()); };
        var fit = Tool("", "Alles", "Die ganze Zeitleiste zeigen"); fit.Margin = new Thickness(6, 0, 0, 0); fit.Click += delegate { SetZoom(1, Pad); };
        zoomIn.Margin = new Thickness(6, 0, 0, 0);
        right.Children.Add(zoomOut); right.Children.Add(timeZoom); right.Children.Add(zoomIn); right.Children.Add(fit);
        DockPanel.SetDock(right, Dock.Right); tools.Children.Add(right);
        var leftTools = new StackPanel { Orientation = Orientation.Horizontal };
        var cut = Tool("", "Schneiden", "Das Stück an der roten Linie teilen (B)"); cut.Click += delegate { Split(); };
        var del = Tool("", "Löschen", "Das ausgewählte Stück entfernen, die Lücke schließt sich (Entf)"); del.Click += delegate { DeleteSelected(); };
        var dup = Tool("", "Doppeln", "Das ausgewählte Stück noch einmal dahinter setzen, z. B. für eine Wiederholung in Zeitlupe (Strg+D)"); dup.Click += delegate { Duplicate(); };
        var undoB = Tool("", "", "Rückgängig (Strg+Z)"); undoB.Click += delegate { Undo(); };
        var redoB = Tool("", "", "Wiederholen (Strg+Y)"); redoB.Click += delegate { Redo(); };
        undoB.Margin = new Thickness(10, 0, 6, 0);
        foreach (var n in SpeedNames) speed.Items.Add(n);
        speed.ToolTip = "Tempo des ausgewählten Stücks";
        speed.VerticalAlignment = VerticalAlignment.Center;
        var speedLabel = new TextBlock { Text = "Tempo", Foreground = Ui.Brush("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        foreach (var b in new UIElement[] { cut, del, dup, undoB, redoB, speedLabel, speed }) leftTools.Children.Add(b);
        tools.Children.Add(leftTools);
        Grid.SetRow(tools, 2); left.Children.Add(tools);

        var trackBox = new Border { CornerRadius = new CornerRadius(6), Background = TrackBg, BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(1), Child = track };
        Grid.SetRow(trackBox, 3); left.Children.Add(trackBox);
        hint.Style = Ui.Style("Sub"); hint.TextWrapping = TextWrapping.Wrap; hint.Margin = new Thickness(2, 8, 0, 0);
        Grid.SetRow(hint, 4); left.Children.Add(hint);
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
        cropRow.Children.Add(Head("Zoom", zoomLabel, 12));
        cropRow.Children.Add(zoomPic);
        var center = new Button { Content = "Ausschnitt zentrieren", Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        center.Click += delegate { cropX = cropY = 0.5; Redraw(); };
        cropRow.Children.Add(center);
        panel.Children.Add(cropRow);

        panel.Children.Add(Section("Titel"));
        panel.Children.Add(title);
        panel.Children.Add(Head("Schriftgröße", sizeLabel, 12)); panel.Children.Add(titleSize);
        var row = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) }); row.ColumnDefinitions.Add(new ColumnDefinition());
        var colorBox = new StackPanel(); colorBox.Children.Add(Label("Farbe", 0)); colorBox.Children.Add(color);
        var placeBox = new StackPanel(); placeBox.Children.Add(Label("Position", 0)); placeBox.Children.Add(place);
        Grid.SetColumn(placeBox, 2); row.Children.Add(colorBox); row.Children.Add(placeBox);
        panel.Children.Add(row);
        foreach (var c in ColorNames) color.Items.Add(c);
        foreach (var p in Places) place.Items.Add(p);
        titleFirst.Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(titleFirst);

        panel.Children.Add(Section("Ton"));
        panel.Children.Add(Head("Ton vom Clip", clipVolLabel, 0)); panel.Children.Add(clipVolume);
        var pick = Tool("", "Musik wählen …", "Eine MP3- oder andere Musikdatei unter das Video legen");
        pick.Margin = new Thickness(0, 14, 0, 0); pick.HorizontalAlignment = HorizontalAlignment.Left;
        pick.Click += delegate { PickMusic(); };
        panel.Children.Add(pick);
        var nameRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var clearMusic = new Button { Style = Ui.Style("IconButton"), Content = "", ToolTip = "Musik entfernen", Width = 26, Height = 26, FontSize = 10 };
        clearMusic.Click += delegate { SetMusic(null); };
        DockPanel.SetDock(clearMusic, Dock.Right); nameRow.Children.Add(clearMusic); nameRow.Children.Add(musicName);
        musicFields.Children.Add(nameRow);
        musicFields.Children.Add(Head("Lautstärke Musik", musicVolLabel, 10)); musicFields.Children.Add(musicVolume);
        musicFields.Children.Add(new TextBlock { Text = "Läuft ab dem Anfang und wiederholt sich, wenn sie kürzer ist als das Video.", Style = Ui.Style("Sub"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(musicFields);
        fade.Margin = new Thickness(0, 14, 0, 0);
        panel.Children.Add(fade);

        panel.Children.Add(Section("Endkarte"));
        panel.Children.Add(endCard);
        endFields.Margin = new Thickness(0, 12, 0, 0);
        endFields.Children.Add(Label("Obere Zeile", 0));
        endFields.Children.Add(endLine1);
        endFields.Children.Add(Label("Dein Kanal", 12));
        endFields.Children.Add(endLine2);
        endFields.Children.Add(Head("Dauer", endLabel, 12)); endFields.Children.Add(endSeconds);
        panel.Children.Add(endFields);

        side.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Content = panel, Padding = new Thickness(0, 0, 10, 0) });
        root.Children.Add(side);
        return root;
    }

    // ---------- behaviour

    void Wire()
    {
        format.SelectedIndex = Math.Max(0, Math.Min(2, cfg.EditFormat));
        zoomPic.Value = Math.Max(100, Math.Min(250, cfg.EditZoom));
        titleSize.Value = Math.Max(40, Math.Min(160, cfg.EditTitleSize));
        color.SelectedIndex = Math.Max(0, Math.Min(ColorValues.Length - 1, cfg.EditTitleColor));
        place.SelectedIndex = Math.Max(0, Math.Min(Places.Length - 1, cfg.EditTitlePlace));
        titleFirst.IsChecked = cfg.EditTitleFirst;
        clipVolume.Value = Math.Max(0, Math.Min(200, cfg.EditClipVolume));
        musicVolume.Value = Math.Max(0, Math.Min(100, cfg.EditMusicVolume));
        fade.IsChecked = cfg.EditFade;
        endCard.IsChecked = cfg.EndCard;
        endLine1.Text = cfg.EndLine1; endLine2.Text = cfg.EndLine2;
        endSeconds.Value = Math.Max(2, Math.Min(8, cfg.EndSeconds));
        musicFields.Visibility = Visibility.Collapsed;
        speed.SelectedIndex = 2; speed.IsEnabled = false;
        PlayIcon();

        format.SelectionChanged += delegate { Redraw(); };
        zoomPic.ValueChanged += delegate { Redraw(); };
        title.TextChanged += delegate { Redraw(); };
        titleSize.ValueChanged += delegate { Redraw(); };
        color.SelectionChanged += delegate { Redraw(); };
        place.SelectionChanged += delegate { Redraw(); };
        endCard.Click += delegate { Redraw(); };
        endSeconds.ValueChanged += delegate { Redraw(); };
        clipVolume.ValueChanged += delegate { player.Volume = Math.Min(1, clipVolume.Value / 100); Redraw(); DrawTrack(); };
        musicVolume.ValueChanged += delegate { music.Volume = musicVolume.Value / 100; Redraw(); };
        speed.SelectionChanged += delegate { SpeedPicked(); };
        timeZoom.ValueChanged += delegate { if (!quiet) SetZoom(Math.Pow(MaxZoom, timeZoom.Value), HeadX()); };

        play.Click += delegate { TogglePlay(); };
        player.MediaOpened += delegate
        {
            ready = true;
            if (player.NaturalDuration.HasTimeSpan && info.Seconds <= 0) info.Seconds = player.NaturalDuration.TimeSpan.TotalSeconds;
            if (segs.Count == 0 && info.Seconds > 0) segs.Add(new Seg { From = 0, To = info.Seconds });
            player.Volume = Math.Min(1, clipVolume.Value / 100);
            Pause(); SeekOut(0);
            Redraw(); DrawTrack(); ShowHint();
        };
        player.MediaEnded += delegate { if (!paused) Advance(); };
        player.MediaFailed += (s, e) => { status.Text = "Vorschau geht nicht: " + e.ErrorException.Message; };
        music.MediaOpened += delegate { musicLen = music.NaturalDuration.HasTimeSpan ? music.NaturalDuration.TimeSpan.TotalSeconds : 0; if (paused) music.Pause(); SyncMusic(); };
        music.MediaEnded += delegate { music.Position = TimeSpan.Zero; if (!paused) music.Play(); };
        music.MediaFailed += (s, e) => { status.Text = "Musik geht nicht: " + e.ErrorException.Message; SetMusic(null); };

        track.SizeChanged += delegate { DrawTrack(); };
        track.MouseLeftButtonDown += (s, e) => TrackDown(e);
        track.MouseMove += (s, e) => TrackMove(e);
        track.MouseLeftButtonUp += delegate { TrackUp(); };
        track.LostMouseCapture += delegate { TrackUp(); };
        track.PreviewMouseWheel += (s, e) =>
        {
            var p = e.GetPosition(track);
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) SetZoom(zoom * (e.Delta > 0 ? 1.25 : 0.8), p.X);
            else if (pps > 0) { scroll -= e.Delta / 120.0 * (track.ActualWidth - 2 * Pad) / pps * 0.15; DrawTrack(); }
            e.Handled = true;
        };

        overlay.MouseLeftButtonDown += (s, e) =>
        {
            track.Focus();
            if (format.SelectedIndex != FormatCrop) { TogglePlay(); return; }
            picDrag = true; overlay.CaptureMouse(); MovePicture(e.GetPosition(overlay));
        };
        overlay.MouseMove += (s, e) => { if (picDrag) MovePicture(e.GetPosition(overlay)); };
        overlay.MouseLeftButtonUp += delegate { picDrag = false; overlay.ReleaseMouseCapture(); };

        w.PreviewKeyDown += (s, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) { if (e.Key == Key.Escape) { track.Focus(); e.Handled = true; } return; }
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var k = e.Key == Key.System ? e.SystemKey : e.Key;
            bool handled = true;
            if (k == Key.Space) TogglePlay();
            else if (ctrl && k == Key.Z) { if (shift) Redo(); else Undo(); }
            else if (ctrl && k == Key.Y) Redo();
            else if (ctrl && k == Key.D) Duplicate();
            else if (ctrl && k == Key.B) Split();
            else if (ctrl) handled = false;
            else if (k == Key.B || k == Key.S) Split();
            else if (k == Key.Delete || k == Key.Back) DeleteSelected();
            else if (k == Key.I) TrimHere(true);
            else if (k == Key.O) TrimHere(false);
            else if (k == Key.Left) Step(-1, shift);
            else if (k == Key.Right) Step(1, shift);
            else if (k == Key.Up) Cut(-1);
            else if (k == Key.Down) Cut(1);
            else if (k == Key.Home) SeekOut(0);
            else if (k == Key.End) SeekOut(OutLen);
            else if (k == Key.OemPlus || k == Key.Add) SetZoom(zoom * 1.5, HeadX());
            else if (k == Key.OemMinus || k == Key.Subtract) SetZoom(zoom / 1.5, HeadX());
            else if (k == Key.Escape) { if (selected >= 0) { selected = -1; DrawTrack(); SyncSpeedBox(); } else w.Close(); }
            else handled = false;
            e.Handled = handled;
        };
        export.Click += delegate { if (busy) cancel = true; else Export(); };
        timer.Tick += delegate { Tick(); };
        status.Text = "Lade den Clip …";
        ShowHint();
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
                thumbAspect = info.Width / (double)Math.Max(1, info.Height);
                frame.Width = info.Width; frame.Height = info.Height;
                overlay.Width = info.Width; overlay.Height = info.Height;
                status.Text = "";
                if (NoPlayer) // screenshots on a PC without sound: no player, the timeline still works
                {
                    ready = true;
                    if (segs.Count == 0 && info.Seconds > 0) segs.Add(new Seg { From = 0, To = info.Seconds });
                    Redraw(); DrawTrack(); ShowHint();
                    return;
                }
                player.Source = new Uri(copy ?? file);
                player.Play(); // MediaOpened pauses again, this only makes it load
                Redraw();
            }));

            // pictures and waveform for the timeline come a moment later
            if (got == null) return;
            string src = copy ?? file;
            BitmapSource[] pics = null; float[] wave = null;
            try { pics = Thumbs(src, got); } catch (Exception e) { Log.Write("Editor-Vorschaubilder: " + e.Message); }
            try { if (got.Audio) wave = Peaks(src); } catch (Exception e) { Log.Write("Editor-Tonwelle: " + e.Message); }
            w.Dispatcher.BeginInvoke(new Action(() => { thumbs = pics; peaks = wave; DrawTrack(); }));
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

    // A row of small pictures across the clip, made by ffmpeg as one wide image and cut into pieces.
    BitmapSource[] Thumbs(string src, Info i)
    {
        if (i.Seconds <= 0) return null;
        int count = Math.Max(8, Math.Min(150, (int)Math.Ceiling(i.Seconds * 1.5)));
        int th = 72, tw = Math.Max(32, (int)Math.Round(th * i.Width / (double)Math.Max(1, i.Height) / 2) * 2);
        string png = Path.Combine(work, "thumbs_" + Process.GetCurrentProcess().Id + "_" + Environment.TickCount + ".png");
        bool ok;
        string err = FFmpeg.Run("-y -i \"" + src + "\" -an -sn -vf \"fps=" + (count / i.Seconds).ToString("0.######", Inv) + ",scale=" + tw + ":" + th + ",tile=" + count + "x1\" -frames:v 1 \"" + png + "\"", out ok, 90000);
        if (!ok || !File.Exists(png)) { Log.Write("Editor-Vorschaubilder: " + Last(err)); return null; }
        var bi = new BitmapImage();
        using (var fs = File.OpenRead(png))
        {
            bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = fs; bi.EndInit();
        }
        bi.Freeze();
        try { File.Delete(png); } catch (IOException) { }
        int n = Math.Min(count, bi.PixelWidth / tw);
        var list = new BitmapSource[n];
        for (int k = 0; k < n; k++) { var c = new CroppedBitmap(bi, new Int32Rect(k * tw, 0, tw, Math.Min(th, bi.PixelHeight))); c.Freeze(); list[k] = c; }
        return n > 0 ? list : null;
    }

    // Loudness per hundredth of a second, 1 = loudest moment of the clip.
    static float[] Peaks(string src)
    {
        const int rate = 8000, per = rate / PeakRate;
        byte[] raw = FFmpeg.Output("-i \"" + src + "\" -map 0:a:0 -ac 1 -ar " + rate + " -f s16le pipe:1");
        if (raw.Length < 4) return null;
        var pk = new float[raw.Length / 2 / per + 1];
        for (int i = 0; i + 1 < raw.Length; i += 2)
        {
            float a = Math.Abs((short)(raw[i] | raw[i + 1] << 8) / 32768f);
            int b = i / 2 / per;
            if (a > pk[b]) pk[b] = a;
        }
        float max = pk.Max();
        if (max > 0.01f) for (int b = 0; b < pk.Length; b++) pk[b] = (float)Math.Sqrt(pk[b] / max);
        return pk;
    }

    // ---------- the edit: pieces of the source in a row

    double OutLen { get { double s = 0; foreach (var g in segs) s += g.Len; return s; } }

    double SegStart(int index) { double s = 0; for (int i = 0; i < index && i < segs.Count; i++) s += segs[i].Len; return s; }

    // Which piece plays at a moment of the finished video, and the moment of the source that shows there.
    int SegAt(double t, out double src)
    {
        double s = 0;
        for (int i = 0; i < segs.Count; i++)
        {
            double len = segs[i].Len;
            if (t < s + len || i == segs.Count - 1)
            {
                src = Math.Min(segs[i].To, segs[i].From + Math.Max(0, Math.Min(len, t - s)) * segs[i].Speed);
                return i;
            }
            s += len;
        }
        src = 0; return -1;
    }

    List<Seg> Snapshot() { return segs.Select(s => s.Copy()).ToList(); }
    void Push() { undo.Push(Snapshot()); redo.Clear(); }
    void Undo() { if (undo.Count == 0) { Hint("Nichts mehr rückgängig zu machen."); return; } redo.Push(Snapshot()); segs = undo.Pop(); AfterEdit(); }
    void Redo() { if (redo.Count == 0) return; undo.Push(Snapshot()); segs = redo.Pop(); AfterEdit(); }

    void AfterEdit()
    {
        if (selected >= segs.Count) selected = segs.Count - 1;
        SeekOut(Math.Min(outPos, OutLen));
        DrawTrack(); UpdateLength(); SyncSpeedBox(); ShowHint();
    }

    void Split()
    {
        if (!ready || segs.Count == 0) return;
        double src; int i = SegAt(outPos, out src);
        var s = segs[i];
        if (src - s.From < MinPiece || s.To - src < MinPiece) { Hint("Zu nah an einem Schnitt. Die rote Linie etwas weiter schieben und nochmal B drücken."); return; }
        Push();
        segs.Insert(i + 1, new Seg { From = src, To = s.To, Speed = s.Speed });
        s.To = src;
        selected = i + 1;
        AfterEdit();
    }

    void DeleteSelected()
    {
        if (selected < 0 || selected >= segs.Count) { Hint("Erst ein Stück in der Zeitleiste anklicken, dann Entf drücken."); return; }
        if (segs.Count == 1) { Hint("Das letzte Stück bleibt. Zum Kürzen die Ränder ziehen oder mit B schneiden."); return; }
        Push();
        double at = SegStart(selected);
        segs.RemoveAt(selected);
        if (selected >= segs.Count) selected = segs.Count - 1;
        outPos = Math.Min(at, OutLen);
        AfterEdit();
    }

    void Duplicate()
    {
        if (selected < 0 || selected >= segs.Count) { Hint("Erst ein Stück anklicken, dann Doppeln."); return; }
        Push();
        segs.Insert(selected + 1, segs[selected].Copy());
        selected++;
        outPos = SegStart(selected);
        AfterEdit();
    }

    // I and O: the piece under the red line starts or ends right there.
    void TrimHere(bool start)
    {
        if (!ready || segs.Count == 0) return;
        double src; int i = SegAt(outPos, out src);
        var s = segs[i];
        if (start)
        {
            if (src - s.From < 0.02) return;
            if (s.To - src < MinPiece) { Hint("Zu nah am Ende des Stücks."); return; }
            Push(); s.From = src; outPos = SegStart(i);
        }
        else
        {
            if (src - s.From < MinPiece) { Hint("Zu nah am Anfang des Stücks."); return; }
            Push(); s.To = src; outPos = SegStart(i) + s.Len;
        }
        selected = i;
        AfterEdit();
    }

    void SpeedPicked()
    {
        if (quiet || selected < 0 || selected >= segs.Count || speed.SelectedIndex < 0) return;
        double v = Speeds[speed.SelectedIndex];
        if (Math.Abs(segs[selected].Speed - v) < 1e-9) return;
        Push();
        segs[selected].Speed = v;
        outPos = SegStart(selected);
        AfterEdit();
        track.Focus();
    }

    void SyncSpeedBox()
    {
        quiet = true;
        bool any = selected >= 0 && selected < segs.Count;
        speed.IsEnabled = any;
        int k = 2;
        if (any) for (int i = 0; i < Speeds.Length; i++) if (Math.Abs(Speeds[i] - segs[selected].Speed) < 1e-9) k = i;
        speed.SelectedIndex = k;
        quiet = false;
    }

    // ---------- playback across the pieces

    void SeekOut(double t)
    {
        if (!ready || segs.Count == 0) return;
        outPos = Math.Max(0, Math.Min(OutLen, t));
        double src;
        playSeg = SegAt(Math.Min(outPos, Math.Max(0, OutLen - 0.001)), out src);
        if (playSeg < 0) return;
        player.Position = TimeSpan.FromSeconds(src);
        player.SpeedRatio = segs[playSeg].Speed;
        jumped = DateTime.Now; jumpOut = outPos;
        SyncMusic();
        PlaceHead();
    }

    void SyncMusic()
    {
        if (musicFile == null) return;
        music.Position = TimeSpan.FromSeconds(musicLen > 0 ? outPos % musicLen : outPos);
    }

    void TogglePlay()
    {
        if (!ready || segs.Count == 0) return;
        if (paused)
        {
            SeekOut(outPos >= OutLen - 0.05 ? 0 : outPos);
            paused = false;
            player.Play();
            if (musicFile != null) music.Play();
        }
        else Pause();
        PlayIcon();
    }

    void Pause() { paused = true; player.Pause(); music.Pause(); PlayIcon(); }

    void PlayIcon() { play.Content = paused ? "" : ""; play.ToolTip = paused ? "Abspielen (Leertaste)" : "Pause (Leertaste)"; }

    // End of a piece while playing: on to the next one, or stop at the end.
    void Advance()
    {
        if (playSeg + 1 < segs.Count)
        {
            playSeg++;
            var n = segs[playSeg];
            player.Position = TimeSpan.FromSeconds(n.From);
            player.SpeedRatio = n.Speed;
            outPos = SegStart(playSeg);
            jumped = DateTime.Now; jumpOut = outPos;
        }
        else { Pause(); outPos = OutLen; }
    }

    void Step(int dir, bool second)
    {
        if (!ready) return;
        if (!paused && !second) Pause();
        SeekOut(outPos + dir * (second ? 1 : 1 / Math.Max(1, info.Fps)));
        Follow();
    }

    void Cut(int dir)
    {
        if (!ready) return;
        double best = dir < 0 ? 0 : OutLen, s = 0;
        for (int i = 0; i <= segs.Count; i++)
        {
            if (dir < 0 && s < outPos - 0.01) best = s;
            if (dir > 0 && s > outPos + 0.01) { best = s; break; }
            if (i < segs.Count) s += segs[i].Len;
        }
        SeekOut(best);
        Follow();
    }

    void Tick()
    {
        if (!ready) return;
        if (!paused && playSeg >= 0 && playSeg < segs.Count && drag == Mode.None)
        {
            var s = segs[playSeg];
            double since = (DateTime.Now - jumped).TotalSeconds;
            if (since < 0.2) outPos = Math.Min(OutLen, jumpOut + since); // the player needs a moment after a jump
            else
            {
                double src = player.Position.TotalSeconds;
                if (src >= s.To - 0.015) Advance();
                else outPos = SegStart(playSeg) + Math.Max(0, src - s.From) / s.Speed;
            }
            Follow();
        }
        PlaceHead();
        time.Text = T(outPos) + " / " + T(OutLen);
        titlePreview.Opacity = titleFirst.IsChecked == true && outPos >= 3 ? 0.35 : 1;
        if (hintUntil != DateTime.MinValue && DateTime.Now > hintUntil) ShowHint();
    }

    // ---------- timeline drawing

    double X(double t) { return Pad + (t - scroll) * pps; }
    double XT(double x) { return pps > 0 ? scroll + (x - Pad) / pps : 0; }
    double HeadX() { double x = X(outPos); return x >= 0 && x <= track.ActualWidth ? x : track.ActualWidth / 2; }

    void SetZoom(double z, double anchorX)
    {
        double W = track.ActualWidth;
        if (W < 40) return;
        double t = XT(anchorX);
        zoom = Math.Max(1, Math.Min(MaxZoom, z));
        pps = (W - 2 * Pad) / Math.Max(0.5, OutLen) * zoom;
        scroll = t - (anchorX - Pad) / pps;
        quiet = true; timeZoom.Value = Math.Log(zoom) / Math.Log(MaxZoom); quiet = false;
        DrawTrack();
    }

    // Keeps the red line in view while playing or stepping.
    void Follow()
    {
        if (pps <= 0 || drag != Mode.None) return;
        double x = X(outPos), W = track.ActualWidth;
        if (x > W - Pad - 30 || x < Pad) { scroll = outPos - 0.1 * (W - 2 * Pad) / pps; DrawTrack(); }
    }

    void PlaceHead()
    {
        double x = X(outPos);
        var v = pps > 0 && x >= -2 && x <= track.ActualWidth + 2 ? Visibility.Visible : Visibility.Hidden;
        playLine.Visibility = playKnob.Visibility = v;
        Canvas.SetLeft(playLine, x - 1);
        Canvas.SetLeft(playKnob, x);
    }

    void Lane(double top, double height, double W)
    {
        var r = new Rectangle { Width = W, Height = height, Fill = LaneBg, IsHitTestVisible = false };
        Canvas.SetTop(r, top); track.Children.Add(r);
    }

    void Text(string s, double x, double y, double size, Brush brush)
    {
        var t = new TextBlock { Text = s, FontSize = size, Foreground = brush, IsHitTestVisible = false };
        Canvas.SetLeft(t, x); Canvas.SetTop(t, y); track.Children.Add(t);
    }

    void DrawTrack()
    {
        track.Children.Clear();
        double W = track.ActualWidth;
        if (W < 40 || segs.Count == 0 || info.Seconds <= 0) return;
        double len = Math.Max(0.5, OutLen), vis = W - 2 * Pad;
        pps = vis / len * zoom;
        scroll = Math.Max(0, Math.Min(scroll, Math.Max(0, len - vis / pps)));

        Lane(VideoTop, VideoH, W); Lane(AudioTop, AudioH, W); Lane(MusicTop, MusicH, W);
        Ruler(W);

        double start = 0;
        for (int i = 0; i < segs.Count; i++)
        {
            double l = segs[i].Len;
            double s = start + (drag == Mode.TrimLeft && i >= dragSeg ? leftGap : 0);
            start += l;
            double x0 = X(s), x1 = X(s + l);
            if (x1 < -2 || x0 > W + 2) continue;
            DrawSeg(i, x0, x1, W);
        }

        if (musicFile != null)
        {
            double x0 = Math.Max(0, X(0)), x1 = Math.Min(W, X(OutLen));
            var m = new Border { Width = Math.Max(2, x1 - x0), Height = MusicH, Background = MusicFill, CornerRadius = new CornerRadius(3), IsHitTestVisible = false,
                Child = new TextBlock { Text = "♪  " + Path.GetFileName(musicFile), FontSize = 10.5, Foreground = Brushes.White, Margin = new Thickness(6, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis } };
            Canvas.SetLeft(m, x0); Canvas.SetTop(m, MusicTop); track.Children.Add(m);
        }
        else Text("Musik: keine (rechts unter „Ton“ hinzufügen)", Pad + 4, MusicTop + 3, 10.5, Ui.Brush("Muted"));

        if (drag == Mode.Move && moved)
        {
            var d = new Rectangle { Width = 3, Height = AudioTop + AudioH - VideoTop + 8, Fill = Drop, IsHitTestVisible = false };
            Canvas.SetLeft(d, X(SegStart(moveTarget)) - 1.5); Canvas.SetTop(d, VideoTop - 4); track.Children.Add(d);
        }
        track.Children.Add(playLine); track.Children.Add(playKnob);
        PlaceHead();
    }

    void Ruler(double W)
    {
        double[] steps = { 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        double step = steps[steps.Length - 1];
        foreach (var st in steps) if (st * pps >= 70) { step = st; break; }
        double minor = step / 5;
        if (minor * pps < 7) minor = step;
        double t0 = Math.Floor(scroll / minor) * minor, end = XT(W);
        for (int k = 0; k < 3000; k++)
        {
            double t = t0 + k * minor;
            if (t > end) break;
            if (t < -1e-9) continue;
            bool major = Math.Abs(t / step - Math.Round(t / step)) < 1e-6;
            double x = X(t), h = major ? 9 : 4;
            var r = new Rectangle { Width = 1, Height = h, Fill = TickMark, IsHitTestVisible = false };
            Canvas.SetLeft(r, x); Canvas.SetTop(r, RulerH - h); track.Children.Add(r);
            if (major) Text(step < 1 ? T(t) : Clock(t), x + 4, 3, 10, Ui.Brush("Muted"));
        }
    }

    void Outline(double x, double y, double wd, double ht, bool sel)
    {
        var r = new Rectangle { Width = wd, Height = ht, Stroke = sel ? Select : Edge, StrokeThickness = sel ? 2 : 1, RadiusX = 3, RadiusY = 3, IsHitTestVisible = false };
        Canvas.SetLeft(r, x); Canvas.SetTop(r, y); track.Children.Add(r);
    }

    void DrawSeg(int i, double x0, double x1, double W)
    {
        var sg = segs[i];
        bool sel = i == selected;
        double wd = Math.Max(2, x1 - x0), op = drag == Mode.Move && moved && i == dragSeg ? 0.45 : 1;
        double from = Math.Max(0, -x0), to = Math.Min(wd, W - x0); // visible part, in pixels of this piece

        // picture lane
        var v = new Canvas { Width = wd, Height = VideoH, ClipToBounds = true, Background = VideoFill, Opacity = op, IsHitTestVisible = false };
        if (thumbs != null)
        {
            double th = VideoH - LabelH, tw = Math.Max(20, th * thumbAspect);
            for (double tx = Math.Floor(from / tw) * tw; tx < to; tx += tw)
            {
                double src = Math.Min(sg.To, sg.From + (tx + tw / 2) / pps * sg.Speed);
                int k = Math.Max(0, Math.Min(thumbs.Length - 1, (int)(src / info.Seconds * thumbs.Length)));
                var img = new Image { Source = thumbs[k], Width = tw, Height = th, Stretch = Stretch.UniformToFill };
                Canvas.SetLeft(img, tx); Canvas.SetTop(img, LabelH); v.Children.Add(img);
            }
        }
        string name = (i + 1) + "   " + T(sg.Len) + (Math.Abs(sg.Speed - 1) > 1e-9 ? "   " + sg.Speed.ToString("0.##", CultureInfo.GetCultureInfo("de-DE")) + "×" : "");
        v.Children.Add(new Border { Width = wd, Height = LabelH, Background = VideoLabel,
            Child = new TextBlock { Text = name, FontSize = 10.5, Foreground = Brushes.White, Margin = new Thickness(6, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis } });
        Canvas.SetLeft(v, x0); Canvas.SetTop(v, VideoTop); track.Children.Add(v);
        Outline(x0, VideoTop, wd, VideoH, sel);

        // sound lane with the waveform
        var a = new Canvas { Width = wd, Height = AudioH, ClipToBounds = true, Background = AudioFill, Opacity = op, IsHitTestVisible = false };
        if (peaks != null)
        {
            var geo = new StreamGeometry();
            double mid = AudioH / 2, amp = (AudioH - 6) / 2 * Math.Min(1.6, clipVolume.Value / 100);
            using (var ctx = geo.Open())
                for (double c = Math.Floor(from / 2) * 2; c < to; c += 2)
                {
                    int b0 = (int)((sg.From + c / pps * sg.Speed) * PeakRate), b1 = Math.Max(b0 + 1, (int)((sg.From + (c + 2) / pps * sg.Speed) * PeakRate));
                    float pk = 0;
                    for (int b = Math.Max(0, b0); b < b1 && b < peaks.Length; b++) if (peaks[b] > pk) pk = peaks[b];
                    double h = Math.Max(0.5, Math.Min(mid - 1, pk * amp));
                    ctx.BeginFigure(new Point(c + 1, mid - h), false, false);
                    ctx.LineTo(new Point(c + 1, mid + h), true, false);
                }
            geo.Freeze();
            a.Children.Add(new System.Windows.Shapes.Path { Data = geo, Stroke = Wave, StrokeThickness = 1.4 });
        }
        else if (!info.Audio && wd > 60)
        {
            var t = new TextBlock { Text = "kein Ton", FontSize = 10.5, Foreground = Ui.Brush("Muted"), Margin = new Thickness(6, 12, 0, 0) };
            a.Children.Add(t);
        }
        Canvas.SetLeft(a, x0); Canvas.SetTop(a, AudioTop); track.Children.Add(a);
        Outline(x0, AudioTop, wd, AudioH, sel);

        if (sel) // grips to trim
            foreach (var gx in new[] { x0, x1 - 5 })
            {
                var g = new Rectangle { Width = 5, Height = AudioTop + AudioH - VideoTop, Fill = Select, RadiusX = 2, RadiusY = 2, IsHitTestVisible = false };
                Canvas.SetLeft(g, gx); Canvas.SetTop(g, VideoTop); track.Children.Add(g);
            }
    }

    // ---------- timeline mouse

    bool OnLanes(Point p) { return p.Y >= VideoTop && p.Y < AudioTop + AudioH; }

    int SegAtX(double x)
    {
        double s = 0;
        for (int i = 0; i < segs.Count; i++)
        {
            double a = X(s), b = X(s + segs[i].Len);
            s += segs[i].Len;
            if (x >= a && x < b) return i;
        }
        return -1;
    }

    // The nearest edge of a piece under the mouse, for trimming.
    bool FindEdge(double x, out int seg, out bool left)
    {
        seg = -1; left = false;
        double best = Grip + 1, s = 0;
        for (int i = 0; i < segs.Count; i++)
        {
            double a = X(s), b = X(s + segs[i].Len);
            s += segs[i].Len;
            double dl = x - a, dr = b - x;
            if ((dl >= 0 || i == 0) && Math.Abs(dl) <= Grip && Math.Abs(dl) < best) { best = Math.Abs(dl); seg = i; left = true; }
            if ((dr >= 0 || i == segs.Count - 1) && Math.Abs(dr) <= Grip && Math.Abs(dr) < best) { best = Math.Abs(dr); seg = i; left = false; }
        }
        return seg >= 0;
    }

    void TrackDown(MouseButtonEventArgs e)
    {
        track.Focus();
        if (!ready || segs.Count == 0 || pps <= 0) return;
        var p = e.GetPosition(track);
        dragX0 = p.X; moved = false;
        if (OnLanes(p))
        {
            int edge; bool left;
            if (FindEdge(p.X, out edge, out left))
            {
                if (!paused) Pause();
                dragSeg = selected = edge; dragOrig = segs[edge].Copy(); dragBefore = Snapshot(); leftGap = 0;
                drag = left ? Mode.TrimLeft : Mode.TrimRight;
                track.CaptureMouse(); DrawTrack(); SyncSpeedBox();
                return;
            }
            int i = SegAtX(p.X);
            if (i >= 0)
            {
                dragSeg = selected = i; drag = Mode.Move; moveTarget = i;
                SeekOut(XT(p.X));
                track.CaptureMouse(); DrawTrack(); SyncSpeedBox();
                return;
            }
            selected = -1; SyncSpeedBox();
        }
        drag = Mode.Scrub;
        SeekOut(XT(p.X));
        track.CaptureMouse(); DrawTrack();
    }

    void TrackMove(MouseEventArgs e)
    {
        var p = e.GetPosition(track);
        if (drag == Mode.None)
        {
            int s; bool l;
            track.Cursor = ready && OnLanes(p) && FindEdge(p.X, out s, out l) ? Cursors.SizeWE : p.Y < RulerH ? Cursors.Hand : Cursors.Arrow;
            return;
        }
        if (pps <= 0) return;
        double dt = (p.X - dragX0) / pps;
        if (drag == Mode.Scrub) SeekOut(XT(p.X));
        else if (drag == Mode.TrimLeft)
        {
            double f = Math.Max(0, Math.Min(dragOrig.To - MinPiece, dragOrig.From + dt * dragOrig.Speed));
            segs[dragSeg].From = f;
            leftGap = (f - dragOrig.From) / dragOrig.Speed;
            player.Position = TimeSpan.FromSeconds(f); // shows the new first picture
            DrawTrack(); UpdateLength();
        }
        else if (drag == Mode.TrimRight)
        {
            double t = Math.Max(dragOrig.From + MinPiece, Math.Min(info.Seconds, dragOrig.To + dt * dragOrig.Speed));
            segs[dragSeg].To = t;
            player.Position = TimeSpan.FromSeconds(Math.Max(dragOrig.From, t - 1 / Math.Max(1, info.Fps)));
            DrawTrack(); UpdateLength();
        }
        else if (drag == Mode.Move)
        {
            if (!moved && Math.Abs(p.X - dragX0) > 6 && segs.Count > 1) moved = true;
            if (!moved) return;
            int best = 0; double bestD = double.MaxValue;
            for (int k = 0; k <= segs.Count; k++) { double d = Math.Abs(X(SegStart(k)) - p.X); if (d < bestD) { bestD = d; best = k; } }
            moveTarget = best;
            DrawTrack();
        }
    }

    void TrackUp()
    {
        if (drag == Mode.None) return;
        var was = drag;
        drag = Mode.None;
        track.ReleaseMouseCapture();
        if (was == Mode.TrimLeft || was == Mode.TrimRight)
        {
            var s = segs[dragSeg];
            if (Math.Abs(s.From - dragOrig.From) > 1e-6 || Math.Abs(s.To - dragOrig.To) > 1e-6) { undo.Push(dragBefore); redo.Clear(); }
            leftGap = 0;
            SeekOut(was == Mode.TrimLeft ? SegStart(dragSeg) : SegStart(dragSeg) + s.Len - 1 / Math.Max(1, info.Fps));
        }
        else if (was == Mode.Move && moved)
        {
            int to = moveTarget > dragSeg ? moveTarget - 1 : moveTarget;
            if (to != dragSeg)
            {
                Push();
                var s = segs[dragSeg];
                segs.RemoveAt(dragSeg); segs.Insert(to, s);
                selected = to;
                SeekOut(SegStart(to));
            }
        }
        moved = false;
        DrawTrack(); UpdateLength(); SyncSpeedBox(); ShowHint();
    }

    // ---------- picture and side panel

    void MovePicture(Point p)
    {
        double W = info.Width, H = info.Height, z = zoomPic.Value / 100, cw = H / z * 9 / 16, ch = H / z;
        if (W - cw > 1) cropX = Math.Max(0, Math.Min(1, (p.X - cw / 2) / (W - cw)));
        if (H - ch > 1) cropY = Math.Max(0, Math.Min(1, (p.Y - ch / 2) / (H - ch)));
        Redraw();
    }

    static void Place(FrameworkElement e, double x, double y, double wd, double ht)
    {
        e.Width = Math.Max(0, wd); e.Height = Math.Max(0, ht);
        Canvas.SetLeft(e, x); Canvas.SetTop(e, y);
    }

    void Redraw()
    {
        int f = format.SelectedIndex;
        double W = info.Width, H = info.Height, z = zoomPic.Value / 100, cw = H / z * 9 / 16, ch = H / z;
        sizeLabel.Text = ((int)titleSize.Value).ToString();
        endLabel.Text = (int)endSeconds.Value + " s";
        zoomLabel.Text = (int)zoomPic.Value + " %";
        clipVolLabel.Text = clipVolume.Value < 1 ? "stumm" : (int)clipVolume.Value + " %";
        musicVolLabel.Text = (int)musicVolume.Value + " %";
        cropRow.Visibility = f == FormatCrop ? Visibility.Visible : Visibility.Collapsed;
        endFields.IsEnabled = endCard.IsChecked == true; endFields.Opacity = endFields.IsEnabled ? 1 : 0.45;
        formatNote.Text = f == FormatCrop ? "1080 × 1920. Den hellen Rahmen im Bild mit der Maus verschieben. Mit Zoom gehst du näher ran, zum Beispiel an die Facecam."
            : f == FormatBlur ? "1080 × 1920. Das ganze Bild in der Mitte, oben und unten der gleiche Clip unscharf. Gut, wenn alles im Bild wichtig ist."
            : "Gleiche Größe wie die Aufnahme, zum Beispiel für YouTube.";
        bool crop = f == FormatCrop && cw <= W + 0.5;
        overlay.Cursor = !crop ? Cursors.Hand : z > 1.001 ? Cursors.SizeAll : Cursors.SizeWE;

        double x = crop ? (W - cw) * cropX : 0, y = crop ? (H - ch) * cropY : 0;
        foreach (var r in new[] { shadeLeft, shadeRight, shadeTop, shadeBottom, cropBorder }) r.Visibility = crop ? Visibility.Visible : Visibility.Collapsed;
        if (crop)
        {
            Place(shadeLeft, 0, 0, x, H);
            Place(shadeRight, x + cw, 0, W - x - cw, H);
            Place(shadeTop, x, 0, cw, y);
            Place(shadeBottom, x, y + ch, cw, H - y - ch);
            Place(cropBorder, x, y, cw, ch);
        }

        // Title as it will look. Font sizes count in pixels of a 1920 high picture; in the blurred format the clip is 1080 wide.
        string text = title.Text.Trim();
        titlePreview.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
        titlePreview.Text = text;
        bool blur = f == FormatBlur || f == FormatCrop && !crop;
        double boxX = crop ? x : 0, boxY = crop ? y : 0, boxW = crop ? cw : W, boxH = crop ? ch : H;
        double scale = crop ? ch / 1920 : blur ? W / 1080 : H / 1920;
        titlePreview.FontSize = Math.Max(4, titleSize.Value * scale);
        titlePreview.Width = boxW * 0.92;
        titlePreview.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ColorValues[Math.Max(0, color.SelectedIndex)]));
        titlePreview.Measure(new Size(boxW * 0.92, double.PositiveInfinity));
        double tH = titlePreview.DesiredSize.Height;
        int pl = Math.Max(0, place.SelectedIndex);
        double top = pl == 1 ? (boxH - tH) / 2 : pl == 2 ? boxH * 0.72 - tH : boxH * (blur ? 0.06 : 0.1);
        Canvas.SetLeft(titlePreview, boxX + boxW * 0.04);
        Canvas.SetTop(titlePreview, boxY + top);
        UpdateLength();
    }

    void UpdateLength()
    {
        bool end = endCard.IsChecked == true;
        double total = OutLen + (end ? endSeconds.Value : 0);
        lengthLabel.Text = "Fertiges Video: " + T(total) + (end ? "  (mit Endkarte)" : "");
        lengthLabel.Foreground = total > 60 ? Ui.Brush("Accent") : Ui.Brush("Text");
        lengthLabel.ToolTip = total > 60 ? "TikTok und Reels zeigen Videos bis 60 Sekunden am besten" : null;
    }

    const string Keys = "B schneiden · Entf löschen · Ränder ziehen zum Kürzen · Stück ziehen zum Verschieben · I / O: Anfang / Ende hierher · ← → Bild für Bild (Umschalt: 1 s) · ↑ ↓ zum Schnitt · Strg+Z rückgängig · Strg+Mausrad zoomen";

    void ShowHint()
    {
        hintUntil = DateTime.MinValue;
        hint.Foreground = Ui.Brush("Muted");
        hint.Text = segs.Count <= 1 && undo.Count == 0
            ? "So geht's: Die rote Linie an die Stelle schieben, an der geschnitten werden soll, und B drücken. Ein Stück anklicken und mit Entf löschen, die Lücke schließt sich. Die Ränder eines Stücks kannst du mit der Maus ziehen.   " + Keys
            : Keys;
    }

    void Hint(string message)
    {
        hint.Text = message;
        hint.Foreground = Ui.Brush("Accent");
        hintUntil = DateTime.Now.AddSeconds(5);
    }

    void PickMusic()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Musik wählen",
            Filter = "Musik (mp3, m4a, wav, ogg, flac)|*.mp3;*.m4a;*.aac;*.wav;*.ogg;*.opus;*.flac;*.wma|Alle Dateien|*.*"
        };
        if (dlg.ShowDialog(w) == true) SetMusic(dlg.FileName);
    }

    void SetMusic(string path)
    {
        musicFile = path; musicLen = 0;
        music.Stop();
        if (path == null) { music.Source = null; musicFields.Visibility = Visibility.Collapsed; }
        else
        {
            musicName.Text = Path.GetFileName(path);
            musicName.ToolTip = path;
            musicFields.Visibility = Visibility.Visible;
            music.Volume = musicVolume.Value / 100;
            if (!NoPlayer) { music.Source = new Uri(path); music.Play(); } // MediaOpened pauses again when the preview is paused
        }
        DrawTrack();
    }

    static string T(double s) { s = Math.Max(0, Math.Floor(s * 10 + 1e-6) / 10); return ((int)(s / 60)) + ":" + (s % 60).ToString("00.0", Inv); }
    static string Clock(double s) { int v = (int)Math.Round(s); return v / 60 + ":" + (v % 60).ToString("00"); }

    // ---------- export

    static string FontFile()
    {
        foreach (var f in new[] { "segoeuib.ttf", "arialbd.ttf", "arial.ttf" })
        {
            string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), f);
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
        string p = Path.Combine(work, name + ".txt");
        File.WriteAllText(p, text.Replace("\r\n", "\n").Replace("\r", "\n").Trim('\n'), new UTF8Encoding(false));
        return p;
    }

    string Graph(out double total)
    {
        int f = format.SelectedIndex;
        double z = zoomPic.Value / 100;
        if (f == FormatCrop && info.Width < info.Height / z * 9 / 16 - 0.5) f = FormatBlur; // narrower than the frame, nothing to cut away
        int ow = f == FormatOriginal ? info.Width / 2 * 2 : 1080, oh = f == FormatOriginal ? info.Height / 2 * 2 : 1920;
        int fps = (int)Math.Round(Math.Max(24, Math.Min(120, info.Fps)));
        string font = FontFile();
        bool fadeOn = fade.IsChecked == true, endOn = endCard.IsChecked == true;
        var g = new StringBuilder();
        double main = 0;
        for (int i = 0; i < segs.Count; i++)
        {
            var p = segs[i]; main += p.Len;
            bool fast = Math.Abs(p.Speed - 1) > 1e-9;
            g.Append("[0:v:0]trim=start=" + N(p.From) + ":end=" + N(p.To) + ",setpts=(PTS-STARTPTS)" + (fast ? "/" + N(p.Speed) : "") + "[v" + i + "];");
            if (info.Audio) g.Append("[0:a:0]atrim=start=" + N(p.From) + ":end=" + N(p.To) + ",asetpts=PTS-STARTPTS,aformat=sample_rates=48000:channel_layouts=stereo" + (fast ? ",atempo=" + N(p.Speed) : "") + "[a" + i + "];");
            else g.Append("anullsrc=r=48000:cl=stereo,atrim=duration=" + N(p.Len) + "[a" + i + "];");
        }
        for (int i = 0; i < segs.Count; i++) g.Append("[v" + i + "][a" + i + "]");
        g.Append("concat=n=" + segs.Count + ":v=1:a=1[cv][c0];");

        string fx = (fadeOn ? ",fade=t=in:st=0:d=0.5" : "") + (fadeOn && !endOn ? ",fade=t=out:st=" + N(Math.Max(0, main - 0.5)) + ":d=0.5" : "");
        string tail = ",setsar=1,fps=" + fps + fx + ",format=yuv420p[fv];";
        if (f == FormatCrop)
            g.Append("[cv]crop=w=trunc(ih*9/16/" + N(z) + "/2)*2:h=trunc(ih/" + N(z) + "/2)*2:x=(iw-ow)*" + N(cropX) + ":y=(ih-oh)*" + N(cropY) + ",scale=1080:1920:flags=lanczos" + tail);
        else if (f == FormatBlur)
            g.Append("[cv]split[b0][f0];[b0]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=24:2,eq=brightness=-0.08[bg];[f0]scale=1080:-2[fg];[bg][fg]overlay=(W-w)/2:(H-h)/2" + tail);
        else
            g.Append("[cv]scale=" + ow + ":" + oh + tail);

        // sound: volume, fades, music underneath
        var af = new List<string>();
        double vol = clipVolume.Value / 100;
        if (Math.Abs(vol - 1) > 0.001) af.Add("volume=" + N(vol));
        if (fadeOn) af.Add("afade=t=in:st=0:d=0.5");
        if (fadeOn && !endOn) af.Add("afade=t=out:st=" + N(Math.Max(0, main - 0.5)) + ":d=0.5");
        g.Append("[c0]" + (af.Count > 0 ? string.Join(",", af) : "anull") + "[c1];");
        string ca = "c1";
        if (musicFile != null)
        {
            g.Append("[1:a:0]aformat=sample_rates=48000:channel_layouts=stereo,atrim=duration=" + N(main) + ",asetpts=PTS-STARTPTS,volume=" + N(musicVolume.Value / 100) +
                ",afade=t=out:st=" + N(Math.Max(0, main - 1)) + ":d=1[mu];");
            g.Append("[c1][mu]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[c2];");
            ca = "c2";
        }

        string last = "fv", text = title.Text.Trim();
        if (text != "" && font != null)
        {
            double scale = f == FormatOriginal ? oh / 1920.0 : 1;
            int size = (int)Math.Round(titleSize.Value * scale);
            int pl = Math.Max(0, place.SelectedIndex);
            string y = pl == 1 ? "(h-text_h)/2" : pl == 2 ? "h*0.72-text_h" : "h*" + (f == FormatBlur ? "0.06" : "0.1");
            g.Append("[fv]drawtext=fontfile='" + FilterPath(font) + "':textfile='" + FilterPath(WriteText("title", text)) + "':expansion=none:fontsize=" + size +
                ":fontcolor=" + Hex(ColorValues[Math.Max(0, color.SelectedIndex)]) + ":borderw=" + Math.Max(2, size / 14) + ":bordercolor=black@0.85:line_spacing=" + size / 6 +
                ":x=(w-text_w)/2:y=" + y + (titleFirst.IsChecked == true ? ":enable='lt(t,3)'" : "") + "[tv];");
            last = "tv";
        }

        total = main;
        if (endOn)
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
            g.Append("[" + ca + "]afade=t=out:st=" + N(Math.Max(0, main - 0.4)) + ":d=0.4[cf];");
            g.Append("[" + last + "][cf][ev][ea]concat=n=2:v=1:a=1[outv][outa]");
        }
        else g.Append("[" + last + "]null[outv];[" + ca + "]anull[outa]");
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
        if (!ready || info.Seconds <= 0 || segs.Count == 0) return;
        if (OutLen < 0.3) { status.Text = "Das Video ist zu kurz."; return; }
        if (musicFile != null && !File.Exists(musicFile)) { status.Text = "Die Musikdatei gibt es nicht mehr."; SetMusic(null); return; }
        if (!paused) Pause();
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
        Log.Write("Editor: " + Path.GetFileName(file) + " -> " + Path.GetFileName(target) + ", " + format.SelectedItem + ", " + segs.Count + " Stücke, " + T(total) + (musicFile != null ? ", mit Musik" : ""));
        var codecs = Codecs();
        string inputs = "-i \"" + file + "\"" + (musicFile != null ? " -stream_loop -1 -i \"" + musicFile + "\"" : "");
        new Thread(() =>
        {
            string err = ""; bool ok = false;
            foreach (var codec in codecs)
            {
                if (cancel) break;
                string args = inputs + " -filter_complex \"" + graph + "\" -map \"[outv]\" -map \"[outa]\" " + codec + " -c:a aac -b:a 192k -movflags +faststart \"" + tmp + "\"";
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

    // ---------- screenshots of the editor (ClipRecorder.exe --shots), shows a made-up edit

    public bool NoSave, NoPlayer;
    public Window Win { get { return w; } }

    public void Demo(string musicPath, string still)
    {
        if (still != null && File.Exists(still) && player.Opacity > 0)
        {
            var bi = new BitmapImage();
            using (var fs = File.OpenRead(still)) { bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = fs; bi.EndInit(); }
            bi.Freeze();
            frame.Children.Insert(0, new Image { Source = bi, Stretch = Stretch.Fill }); // the player shows no picture in a rendered screenshot
            player.Opacity = 0;
        }
        title.Text = "DAS WAR KNAPP!";
        if (musicPath != null && File.Exists(musicPath)) SetMusic(musicPath);
        zoomPic.Value = 130; cropX = 0.62; cropY = 0.4;
        double len = Math.Max(4, info.Seconds);
        segs = new List<Seg> { new Seg { From = len * 0.05, To = len * 0.3 }, new Seg { From = len * 0.42, To = len * 0.55, Speed = 0.5 }, new Seg { From = len * 0.65, To = len * 0.9 } };
        undo.Push(Snapshot());
        selected = 1;
        outPos = SegStart(1) + segs[1].Len * 0.4;
        SeekOut(outPos);
        Redraw(); DrawTrack(); SyncSpeedBox(); ShowHint();
        PlaceHead();
        time.Text = T(outPos) + " / " + T(OutLen);
    }

    void Save()
    {
        cfg.EditFormat = format.SelectedIndex; cfg.EditZoom = (int)zoomPic.Value;
        cfg.EditTitleSize = (int)titleSize.Value; cfg.EditTitleColor = color.SelectedIndex; cfg.EditTitlePlace = place.SelectedIndex; cfg.EditTitleFirst = titleFirst.IsChecked == true;
        cfg.EditClipVolume = (int)clipVolume.Value; cfg.EditMusicVolume = (int)musicVolume.Value; cfg.EditFade = fade.IsChecked == true;
        cfg.EndCard = endCard.IsChecked == true; cfg.EndLine1 = endLine1.Text; cfg.EndLine2 = endLine2.Text; cfg.EndSeconds = (int)endSeconds.Value;
        if (NoSave) return;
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
