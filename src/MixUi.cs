using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

// The "Ton in den Voice-Chat" card on the sound page, and opening the editor.
partial class Shell
{
    MicMix mix;
    List<KeyValuePair<string, string>> outputs = new List<KeyValuePair<string, string>>();
    bool fillingOutputs, cableMissing;

    void WireMix()
    {
        var on = Get<CheckBox>("SwMix");
        on.IsChecked = cfg.MixOn;
        on.Click += delegate { cfg.MixOn = on.IsChecked == true; cfg.Save(); RestartMix(); };
        Get<Button>("BtnCable").Click += delegate
        {
            try { Process.Start(MicMix.CableUrl); }
            catch (Exception e) { Log.Write("Link öffnen: " + e.Message); }
        };

        var outBox = Get<ComboBox>("CmbMixOut");
        FillOutputs();
        outBox.DropDownOpened += delegate { FillOutputs(); };
        outBox.SelectionChanged += delegate
        {
            if (fillingOutputs || outBox.SelectedIndex < 0) return;
            string id = outBox.SelectedIndex > 0 ? outputs[outBox.SelectedIndex - 1].Key : "";
            if (id == cfg.MixOutput) return;
            cfg.MixOutput = id; cfg.Save(); RestartMix();
        };

        var pick = Get<ComboBox>("CmbMixApp");
        pick.DropDownOpened += delegate { FillPrograms(pick, cfg.MixApps); };
        Get<Button>("BtnMixApp").Click += delegate
        {
            var name = pick.SelectedItem as string;
            if (name == null) return;
            cfg.MixApps = cfg.MixApps.Concat(new[] { name }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            cfg.Save(); pick.Items.Clear(); ShowMixApps(); RestartMix();
        };
        ShowMixApps();

        // Volumes and ducking apply live, they are saved with the other settings when the program ends.
        var micGain = Get<Slider>("SliderMixMic"); var appGain = Get<Slider>("SliderMixApp"); var duck = Get<CheckBox>("SwMixDuck");
        micGain.Value = Math.Max(0, Math.Min(200, cfg.MixMicGain)); appGain.Value = Math.Max(0, Math.Min(150, cfg.MixAppGain));
        duck.IsChecked = cfg.MixDuck;
        micGain.ValueChanged += delegate { cfg.MixMicGain = (int)micGain.Value; MixLevels(); };
        appGain.ValueChanged += delegate { cfg.MixAppGain = (int)appGain.Value; MixLevels(); };
        duck.Click += delegate { cfg.MixDuck = duck.IsChecked == true; MixLevels(); cfg.Save(); };
        MixLevels();
    }

    void FillOutputs()
    {
        var box = Get<ComboBox>("CmbMixOut");
        fillingOutputs = true;
        try
        {
            try { outputs = Wasapi.Outputs(); } catch (Exception e) { Log.Write("Ausgabegeräte: " + e.Message); }
            box.Items.Clear();
            box.Items.Add("Automatisch (VB-Cable suchen)");
            foreach (var o in outputs) box.Items.Add(o.Value);
            box.SelectedIndex = outputs.FindIndex(o => o.Key == cfg.MixOutput) + 1;
            cableMissing = !outputs.Any(o => o.Value.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        finally { fillingOutputs = false; }
    }

    void ShowMixApps()
    {
        var panel = Get<WrapPanel>("MixAppPanel");
        panel.Children.Clear();
        Get<TextBlock>("MixAppsNone").Visibility = cfg.MixApps.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var app in cfg.MixApps)
        {
            string name = app;
            panel.Children.Add(Chip(name, name + " nicht mehr mitschicken", () =>
            {
                cfg.MixApps = cfg.MixApps.Where(n => !n.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                cfg.Save(); ShowMixApps(); RestartMix();
            }));
        }
    }

    void MixLevels()
    {
        Get<TextBlock>("LblMixMic").Text = cfg.MixMicGain + " %";
        Get<TextBlock>("LblMixApp").Text = cfg.MixAppGain + " %";
        var m = mix;
        if (m == null) return;
        m.MicGain = cfg.MixMicGain / 100f; m.AppGain = cfg.MixAppGain / 100f; m.Duck = cfg.MixDuck;
    }

    void StartMix()
    {
        if (!cfg.MixOn || mix != null) return;
        try { mix = new MicMix(cfg.MicId, cfg.MixApps, cfg.MixOutput); MixLevels(); }
        catch (Exception e) { mix = null; Log.Write("Voice-Chat-Mix startet nicht: " + e.Message); }
    }

    void StopMix()
    {
        if (mix == null) return;
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try { mix.Dispose(); } catch (Exception e) { Log.Write("Voice-Chat-Mix beenden: " + e.Message); }
        mix = null;
        System.Windows.Input.Mouse.OverrideCursor = null;
    }

    void RestartMix() { StopMix(); StartMix(); }

    void MixTick()
    {
        var m = mix;
        Get<DockPanel>("MixMissing").Visibility = (m != null ? m.Status == "VB-Cable nicht gefunden" : cableMissing) ? Visibility.Visible : Visibility.Collapsed;
        Get<ProgressBar>("MeterMix").Value = m == null ? 0 : Ui.Meter(m.OutLevel);
        Get<TextBlock>("StMix").Text = m == null ? "aus" : m.Status != "ok" ? m.Status : m.OutLevel > 0.01 ? "Ton geht raus" : "still";
    }

    string MixFacts()
    {
        var m = mix;
        if (m == null) return "aus";
        return Ui.Db(m.OutLevel).PadRight(9) + m.Status + (m.Device == "" ? "" : ", auf " + m.Device) + ", Mikrofon " + Ui.Db(m.MicLevel)
            + string.Concat(m.AppLevels().Select(a => ", " + a.Key + " " + Ui.Db(a.Value)));
    }

    // ---------- editor

    void OpenEditor(string file)
    {
        if (file == null || !File.Exists(file)) return;
        ClosePlayer();
        var editor = new ClipEditor(cfg, file, rec != null ? rec.Encoder : "");
        editor.Show(win);
        RefreshClips();
        if (editor.Watch != null && File.Exists(editor.Watch)) OpenPlayer(editor.Watch, TitleOf(editor.Watch));
    }
}
