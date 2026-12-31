using System;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using WF = System.Windows.Forms;

// Asks GitHub for the newest release. When there is one, a card in the side bar offers to install it:
// the setup is downloaded, runs silently into this folder and starts the app again. Settings stay.
static class Updater
{
    public const string Current = "0.3.1"; // keep equal to the version in installer\Setup.cs
    const string Api = "https://api.github.com/repos/FidanML/clip-recorder/releases/latest";

    public class Release { public string Tag, Url; }

    static void Prepare(WebClient wc)
    {
        wc.Headers[HttpRequestHeader.UserAgent] = "ClipRecorder/" + Current;
    }

    public static Release Latest()
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2, .NET 4 only knows it by number
        using (var wc = new WebClient())
        {
            Prepare(wc);
            wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
            string json = wc.DownloadString(Api);
            var tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
            var url = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(https://[^\"]*/ClipRecorder-Setup\\.exe)\"");
            if (!tag.Success || !url.Success) return null;
            return new Release { Tag = tag.Groups[1].Value.TrimStart('v', 'V'), Url = url.Groups[1].Value };
        }
    }

    static System.Version Parse(string s)
    {
        var m = Regex.Match(s ?? "", @"\d+(\.\d+){0,3}");
        if (!m.Success) return null;
        string v = m.Value.Contains(".") ? m.Value : m.Value + ".0";
        System.Version r;
        return System.Version.TryParse(v, out r) ? r : null;
    }

    public static bool Newer(string remote, string local)
    {
        var a = Parse(remote); var b = Parse(local);
        return a != null && b != null && a > b;
    }

    // Downloads the setup and starts it. done runs when the setup is started; the app should quit then.
    public static void Install(Release r, Action<int> progress, Action<string> failed, Action done)
    {
        new Thread(() =>
        {
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                string tmp = Path.Combine(Path.GetTempPath(), "ClipRecorder-Setup-" + r.Tag + ".exe");
                var req = (HttpWebRequest)WebRequest.Create(r.Url);
                req.UserAgent = "ClipRecorder/" + Current;
                using (var resp = req.GetResponse())
                using (var from = resp.GetResponseStream())
                using (var to = File.Create(tmp))
                {
                    long total = resp.ContentLength, got = 0; int last = -1;
                    var buf = new byte[1 << 16];
                    for (int n; (n = from.Read(buf, 0, buf.Length)) > 0;)
                    {
                        to.Write(buf, 0, n); got += n;
                        int pct = total > 0 ? (int)(got * 100 / total) : 0;
                        if (pct != last) { last = pct; progress(pct); }
                    }
                }
                var head = new byte[2];
                using (var f = File.OpenRead(tmp)) f.Read(head, 0, 2);
                if (new FileInfo(tmp).Length < 1000000 || head[0] != 'M' || head[1] != 'Z') throw new Exception("Die heruntergeladene Datei ist kein Setup.");

                string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                string name = "Clip Recorder.lnk";
                bool desktop = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name));
                bool auto = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), name));
                string args = "/silent /start /dir:\"" + dir + "\"" + (desktop ? "" : " /nodesktop") + (auto ? " /autostart" : "");
                Log.Write("Update " + r.Tag + ": starte Setup " + args);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tmp, args) { UseShellExecute = false });
                done();
            }
            catch (Exception e) { Log.Write("Update fehlgeschlagen: " + e.Message); failed(e.Message); }
        }) { IsBackground = true }.Start();
    }
}

partial class Shell
{
    Updater.Release update;

    // Looks now and then every six hours, quietly; no internet is no problem.
    void UpdateCheck()
    {
        new Thread(() =>
        {
            Thread.Sleep(5000);
            while (true)
            {
                try
                {
                    var r = Updater.Latest();
                    if (r != null && Updater.Newer(r.Tag, Updater.Current)) { OnUi(() => ShowUpdate(r)); return; }
                }
                catch (Exception e) { Log.Write("Update prüfen: " + e.Message); }
                Thread.Sleep(TimeSpan.FromHours(6));
            }
        }) { IsBackground = true }.Start();
    }

    void ShowUpdate(Updater.Release r)
    {
        update = r;
        Get<FrameworkElement>("UpdateBar").Visibility = Visibility.Visible;
        Get<TextBlock>("UpdateText").Text = "Version " + r.Tag + " ist da. Du hast " + Updater.Current + ". Einstellungen und Clips bleiben.";
        Log.Write("Update verfügbar: " + r.Tag);
        tray.ShowBalloonTip(5000, "Clip Recorder " + r.Tag, "Ein Update ist da. Im Programm unten links auf „Jetzt aktualisieren“ klicken.", WF.ToolTipIcon.Info);
    }

    void RunUpdate()
    {
        if (update == null) return;
        if (rec != null && rec.Pending > 0 && !Ui.Ask(win, "Jetzt aktualisieren?", "Gerade wird noch ein Clip gespeichert. Beim Aktualisieren wird er nicht fertig.", "Aktualisieren", "Warten")) return;
        var b = Get<Button>("BtnUpdate");
        b.IsEnabled = false; b.Content = "Lade 0 %";
        Updater.Install(update,
            p => OnUi(() => b.Content = "Lade " + p + " %"),
            err => OnUi(() => { b.IsEnabled = true; b.Content = "Nochmal versuchen"; Get<TextBlock>("UpdateText").Text = "Update ging nicht: " + err; }),
            () => OnUi(() => Quit()));
    }
}
