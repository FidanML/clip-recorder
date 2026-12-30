using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

// First-run tour: what the tool does, a quick picture and sound check, teaching the phrase, and a first clip.
partial class Shell
{
    Window tour;
    int tourStep;
    bool tourWaiting;   // a clip was triggered in the last step and is being saved
    string tourClip;    // the clip that came out of it

    T Tour<T>(string name) where T : class { return (T)tour.FindName(name); }

    void StartTour()
    {
        if (tour != null) { tour.Activate(); return; }
        tour = (Window)Ui.Load("Welcome.xaml");
        if (win.IsVisible) tour.Owner = win;
        tour.SourceInitialized += delegate { Ui.DarkTitle(tour); };
        tourWaiting = false; tourClip = null;
        Tour<Button>("TourBack").Click += delegate { ShowTourStep(tourStep - 1); };
        Tour<Button>("TourSkip").Click += delegate { tour.Close(); };
        Tour<Button>("TourNext").Click += delegate
        {
            if (tourStep < 3) { ShowTourStep(tourStep + 1); return; }
            string clip = tourClip;
            tour.Close();
            if (clip != null) { Get<RadioButton>("NavStart").IsChecked = true; OpenPlayer(clip, TitleOf(clip)); }
        };
        Tour<Button>("TourTeach").Click += delegate { Teach(tour); if (phrases.Count > 0) ShowTourStep(3); else ShowTourStep(2); };
        Tour<Button>("TourClip").Click += delegate { TourTriggered("Knopf"); };
        tour.Closed += delegate { tour = null; cfg.TutorialDone = true; cfg.Save(); };
        ShowTourStep(0);
        tour.Show();
    }

    void ShowTourStep(int step)
    {
        tourStep = Math.Max(0, Math.Min(3, step));
        for (int i = 0; i < 4; i++) Tour<StackPanel>("Tour" + i).Visibility = i == tourStep ? Visibility.Visible : Visibility.Collapsed;
        var dots = Tour<StackPanel>("TourDots");
        dots.Children.Clear();
        for (int i = 0; i < 4; i++)
            dots.Children.Add(new Border { Width = 36, Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 6, 0), Background = Ui.Brush(i <= tourStep ? "Accent" : "Line") });
        Tour<Button>("TourBack").Visibility = tourStep > 0 ? Visibility.Visible : Visibility.Collapsed;
        Tour<Button>("TourSkip").Visibility = tourStep < 3 ? Visibility.Visible : Visibility.Collapsed;

        string names = string.Join(" oder ", phrases.Select(p => "„" + p.Name + "“"));
        if (tourStep == 2)
        {
            Tour<TextBlock>("TourPhraseState").Text = phrases.Count == 0 ? "Noch kein Spruch angelernt. Das ist freiwillig: Clippen geht auch mit " + (hotkeyActive ? HotkeyText : "dem Knopf im Programm") + "." : "Angelernt: " + names + ". Du kannst weitergehen oder noch einen anlernen.";
            Tour<Button>("TourTeach").Content = phrases.Count == 0 ? "Spruch anlernen" : "Noch einen anlernen";
        }
        if (tourStep == 3)
        {
            string key = hotkeyActive ? "drück " + HotkeyText : "nimm den Knopf unten";
            Tour<TextBlock>("TourTryText").Text = (phrases.Count == 0 ? "Ohne Spruch geht es auch: " + key + "." : "Sag jetzt " + names + " oder " + key + ".")
                + " Clip Recorder speichert dann die letzten Sekunden als ersten Clip.";
            if (!tourWaiting && tourClip == null) Tour<TextBlock>("TourTryState").Text = phrases.Count == 0 ? "Bereit." : "Ich höre zu …";
        }
        Tour<Button>("TourNext").Content = tourStep < 3 ? "Weiter" : tourClip != null ? "Clip ansehen" : "Fertig";
    }

    // Called by the 200 ms timer of the main window.
    void TourTick()
    {
        if (tour == null || rec == null) return;
        if (tourStep == 1)
        {
            Tour<TextBlock>("TourVideo").Text = rec.VideoStatus == "ok" ? "läuft, über " + Ui.EncoderName(rec.Encoder) : rec.VideoStatus;
            Tour<ProgressBar>("TourMic").Value = Ui.Meter(rec.Mic.Level);
            Tour<TextBlock>("TourMicState").Text = rec.Mic.Status != "ok" ? rec.Mic.Status : rec.Mic.Level > 0.01 ? "kommt an" : "still";
            Tour<ProgressBar>("TourGame").Value = Ui.Meter(rec.Game.Level);
            Tour<TextBlock>("TourGameState").Text = rec.Game.Status != "ok" ? rec.Game.Status : rec.Game.Level > 0.01 ? "kommt an" : "still";
        }
        else if (tourStep == 3)
        {
            var l = listener;
            var m = l == null ? null : l.Meters.OrderBy(x => x.Now).FirstOrDefault();
            Tour<ProgressBar>("TourTry").Value = m == null || m.Now >= 99 || m.Limit <= 0 ? 0 : Math.Max(0, Math.Min(1, 1 - m.Now / (2 * m.Limit)));
        }
    }

    // In the last step the phrase makes a short clip right away instead of waiting the full "after" time.
    bool TourTriggered(string reason)
    {
        if (tour == null || tourStep != 3 || rec == null) return false;
        if (tourWaiting || tourClip != null) return true;
        tourWaiting = true;
        rec.Clip(reason, Math.Min(20, cfg.BeforeSeconds), 3);
        Tour<TextBlock>("TourTryState").Text = (reason.StartsWith("\"") ? "Erkannt!" : "Clip läuft.") + " Speichere die letzten Sekunden …";
        return true;
    }

    void TourSaved(string file)
    {
        if (tour == null || !tourWaiting) return;
        tourWaiting = false; tourClip = file;
        Tour<TextBlock>("TourTryState").Text = "Dein erster Clip ist fertig. Ab jetzt läuft das im Spiel genauso.";
        Tour<Button>("TourClip").Visibility = Visibility.Collapsed;
        ShowTourStep(3);
    }
}
