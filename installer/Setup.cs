using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Clip Recorder Setup")]
[assembly: AssemblyProduct("Clip Recorder")]
[assembly: AssemblyVersion("0.3.1.0")]

// One source, two programs:
//   ClipRecorder-Setup.exe  has payload.zip embedded and installs it
//   Uninstall.exe           is the same code without payload and removes the installation
// Installs per user (no admin rights). The app keeps its settings in <folder>\data, so the folder must be writable.
static class Setup
{
    const string Name = "Clip Recorder", Exe = "ClipRecorder.exe", Version = "0.3.1"; // keep equal to Updater.Current in src\Update.cs
    const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClipRecorder";
    // Everything the installer puts into the folder. The uninstaller removes exactly these, never the folder blindly.
    static readonly string[] Files = { Exe, "ffmpeg.exe", "Uninstall.exe", "LIESMICH.txt", "ffmpeg-LICENSE.txt" };

    public static string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClipRecorder");
    static string StartLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"); } }
    static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk"); } }
    static string AutoLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), Name + ".lnk"); } }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    // Setup:     [/silent] [/dir:FOLDER] [/nodesktop] [/autostart] [/start]   (without /silent a window asks for the folder)
    // Uninstall: [/silent] [/purge]   (purge also removes settings and phrases)
    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        bool silent = args.Contains("/silent");
        foreach (var a in args) if (a.StartsWith("/dir:")) Dir = Path.GetFullPath(a.Substring(5));
        try
        {
            if (Payload() == null || args.Contains("/uninstall")) return Uninstall(args, silent);
            if (silent)
            {
                try { Install(!args.Contains("/nodesktop"), args.Contains("/autostart"), null); }
                finally { if (args.Contains("/start") && File.Exists(Path.Combine(Dir, Exe))) Process.Start(Path.Combine(Dir, Exe)); } // update from inside the app: start it again
                return 0;
            }
            Application.EnableVisualStyles();
            Application.Run(new InstallForm());
            return 0;
        }
        catch (Exception e)
        {
            if (silent) Console.Error.WriteLine(e); else MessageBox.Show(e.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    static Stream Payload() { return Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"); }

    // Unpacked size of everything that gets installed.
    public static long Needed() { using (var zip = new ZipArchive(Payload())) return zip.Entries.Sum(e => e.Length); }

    // The app keeps settings and phrases next to its exe, so the folder must be writable without admin rights.
    public static bool CanWrite()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string probe = Path.Combine(Dir, "write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception) { return false; }
    }

    // Windows has one switch that lets classic desktop programs use the microphone. Read only; the user flips it.
    public static bool MicrophoneBlocked()
    {
        const string store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        foreach (var key in new[] { store, store + @"\NonPackaged" })
            using (var k = Registry.CurrentUser.OpenSubKey(key))
                if (k != null && string.Equals(k.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static void Install(bool desktop, bool autostart, Action<int> progress)
    {
        StopApp();
        Directory.CreateDirectory(Dir);
        using (var zip = new ZipArchive(Payload()))
        {
            long total = zip.Entries.Sum(e => e.Length), done = 0;
            var buffer = new byte[1 << 20];
            foreach (var entry in zip.Entries.Where(e => e.Name != ""))
            {
                string target = Path.GetFullPath(Path.Combine(Dir, entry.FullName));
                if (!target.StartsWith(Dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Ungültiger Pfad im Paket: " + entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using (var from = entry.Open())
                using (var to = File.Create(target))
                    for (int n; (n = from.Read(buffer, 0, buffer.Length)) > 0;)
                    {
                        to.Write(buffer, 0, n);
                        done += n;
                        if (progress != null) progress((int)(done * 100 / Math.Max(1, total)));
                    }
            }
        }
        string app = Path.Combine(Dir, Exe);
        Link(StartLink, app);
        if (desktop) Link(DesktopLink, app); else File.Delete(DesktopLink);
        if (autostart) Link(AutoLink, app); else File.Delete(AutoLink);
        using (var key = Registry.CurrentUser.CreateSubKey(RegKey))
        {
            key.SetValue("DisplayName", Name);
            key.SetValue("DisplayVersion", Version);
            key.SetValue("DisplayIcon", app);
            key.SetValue("InstallLocation", Dir);
            key.SetValue("UninstallString", "\"" + Path.Combine(Dir, "Uninstall.exe") + "\"");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(Files.Select(f => Path.Combine(Dir, f)).Where(File.Exists).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
        }
    }

    static void Link(string path, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = target; link.WorkingDirectory = Dir; link.Description = Name;
        link.Save();
    }

    // Closes a running copy from this folder, otherwise its files cannot be replaced.
    static void StopApp()
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe)))
            try
            {
                if (!string.Equals(Path.GetDirectoryName(p.MainModule.FileName), Dir, StringComparison.OrdinalIgnoreCase)) continue;
                p.Kill(); p.WaitForExit(5000);
            }
            catch (Exception) { } // already gone, or not ours to touch
    }

    static int Uninstall(string[] args, bool silent)
    {
        string self = Assembly.GetExecutingAssembly().Location;
        if (!args.Any(a => a.StartsWith("/dir:"))) Dir = Path.GetDirectoryName(self); // Uninstall.exe lives in the installation folder
        if (!File.Exists(Path.Combine(Dir, Exe))) throw new Exception(Name + " ist in diesem Ordner nicht installiert:\n" + Dir);

        bool purge = args.Contains("/purge");
        if (string.Equals(Path.GetDirectoryName(self), Dir, StringComparison.OrdinalIgnoreCase))
        {
            if (!silent)
            {
                if (MessageBox.Show(Name + " deinstallieren?\n\nDeine Clips bleiben erhalten.", Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 0;
                purge = MessageBox.Show("Einstellungen und angelernte Sprüche behalten?", Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.No;
            }
            // A program cannot delete itself, so the work is done by a copy in the temp folder.
            string copy = Path.Combine(Path.GetTempPath(), "ClipRecorder-Uninstall.exe");
            File.Copy(self, copy, true);
            Process.Start(new ProcessStartInfo(copy, "/uninstall /silent \"/dir:" + Dir + "\"" + (purge ? " /purge" : "") + (silent ? "" : " /done")) { UseShellExecute = false });
            return 0;
        }

        StopApp();
        foreach (var f in Files)
            for (int i = 0; ; i++) // the first stage needs a moment to exit
                try { File.Delete(Path.Combine(Dir, f)); break; }
                catch (Exception) { if (i == 30) throw; Thread.Sleep(100); }
        if (purge && Directory.Exists(Path.Combine(Dir, "data"))) Directory.Delete(Path.Combine(Dir, "data"), true);
        if (Directory.Exists(Dir) && !Directory.EnumerateFileSystemEntries(Dir).Any()) Directory.Delete(Dir);
        File.Delete(StartLink); File.Delete(DesktopLink); File.Delete(AutoLink);
        Registry.CurrentUser.DeleteSubKey(RegKey, false);
        if (args.Contains("/done")) MessageBox.Show(Name + " wurde entfernt.", Name);
        // Remove the temp copy once this process has ended.
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del \"" + self + "\"") { CreateNoWindow = true, UseShellExecute = false });
        return 0;
    }
}

class InstallForm : Form
{
    readonly TextBox folder = new TextBox { Width = 330, Margin = new Padding(3, 4, 6, 3) };
    readonly Button browse = new Button { Text = "Durchsuchen …", AutoSize = true };
    readonly Label space = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 2, 3, 12) };
    readonly CheckBox desktop = new CheckBox { Text = "Verknüpfung auf dem Desktop", Checked = true, AutoSize = true };
    readonly CheckBox autostart = new CheckBox { Text = "Mit Windows starten", AutoSize = true };
    readonly Button go = new Button { Text = "Installieren", AutoSize = true, Padding = new Padding(14, 4, 14, 4), Margin = new Padding(3, 10, 3, 0) };
    readonly ProgressBar bar = new ProgressBar { Width = 440, Height = 8, Visible = false };
    readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(440, 0) };
    readonly LinkLabel micLink = new LinkLabel { Text = "Mikrofon-Einstellungen öffnen", AutoSize = true, Visible = false };
    readonly long needed = Setup.Needed();
    bool installed;

    public InstallForm()
    {
        Text = "Clip Recorder installieren"; Font = new Font("Segoe UI", 9.75f); AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(22, 18, 22, 20), WrapContents = false };
        var pick = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0), WrapContents = false };
        pick.Controls.Add(folder); pick.Controls.Add(browse);
        panel.Controls.Add(new Label { Text = "Clip Recorder", Font = new Font("Segoe UI Semibold", 15), AutoSize = true });
        panel.Controls.Add(new Label { Text = "Nimmt dein Spiel im Hintergrund auf und speichert die letzten Minuten,\nsobald du deinen Spruch sagst. Läuft komplett auf deinem PC.", AutoSize = true, Margin = new Padding(3, 4, 3, 16) });
        panel.Controls.Add(new Label { Text = "Installieren nach", AutoSize = true });
        panel.Controls.Add(pick); panel.Controls.Add(space);
        panel.Controls.Add(desktop); panel.Controls.Add(autostart);
        panel.Controls.Add(new Label { Text = "Keine Admin-Rechte nötig. Enthält FFmpeg (GPL-Lizenz, liegt bei).", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 12, 3, 12) });
        panel.Controls.Add(bar); panel.Controls.Add(status); panel.Controls.Add(micLink); panel.Controls.Add(go);
        Controls.Add(panel); AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; AcceptButton = go;

        folder.AccessibleName = "Installationsordner";
        folder.Text = Setup.Dir;
        folder.TextChanged += delegate { ShowSpace(); };
        ShowSpace();
        browse.Click += delegate
        {
            using (var d = new FolderBrowserDialog { Description = "Ordner für Clip Recorder wählen", SelectedPath = Directory.Exists(folder.Text) ? folder.Text : "" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                // Like other installers: the program gets its own subfolder, so it never mixes with other files.
                folder.Text = Path.GetFileName(d.SelectedPath.TrimEnd('\\')).Equals("ClipRecorder", StringComparison.OrdinalIgnoreCase) ? d.SelectedPath : Path.Combine(d.SelectedPath, "ClipRecorder");
            }
        };
        micLink.LinkClicked += delegate { Process.Start("ms-settings:privacy-microphone"); };
        go.Click += delegate { if (installed) Launch(); else Start(); };
    }

    bool Resolve(out string error)
    {
        error = null;
        try { Setup.Dir = Path.GetFullPath(folder.Text.Trim()); }
        catch (Exception) { error = "Das ist kein gültiger Ordner."; return false; }
        return true;
    }

    void ShowSpace()
    {
        string error, text = "Benötigt " + needed / 1000000 + " MB";
        if (Resolve(out error))
            try { var drive = new DriveInfo(Path.GetPathRoot(Setup.Dir)); text += ", frei auf " + drive.Name.TrimEnd('\\') + " " + drive.AvailableFreeSpace / 1000000000 + " GB"; }
            catch (Exception) { }
        space.Text = text;
    }

    void Fail(string message) { status.ForeColor = Color.Firebrick; status.Text = message; }

    void Start()
    {
        string error;
        if (!Resolve(out error)) { Fail(error); return; }
        try { if (new DriveInfo(Path.GetPathRoot(Setup.Dir)).AvailableFreeSpace < needed + 50000000) { Fail("Auf diesem Laufwerk ist zu wenig Platz."); return; } }
        catch (Exception) { }
        if (!Setup.CanWrite()) { Fail("In diesen Ordner kann ohne Admin-Rechte nicht geschrieben werden. Bitte einen anderen wählen, zum Beispiel den vorgeschlagenen."); return; }

        go.Enabled = folder.Enabled = browse.Enabled = desktop.Enabled = autostart.Enabled = false;
        bar.Visible = true; status.ForeColor = SystemColors.ControlText; status.Text = "Kopiere Dateien …";
        bool onDesktop = desktop.Checked, auto = autostart.Checked;
        new Thread(() =>
        {
            Exception failed = null;
            try { Setup.Install(onDesktop, auto, p => BeginInvoke((Action)(() => bar.Value = p))); }
            catch (Exception e) { failed = e; }
            BeginInvoke((Action)(() =>
            {
                go.Enabled = true;
                if (failed != null)
                {
                    Fail("Fehlgeschlagen: " + failed.Message); go.Text = "Nochmal versuchen";
                    folder.Enabled = browse.Enabled = desktop.Enabled = autostart.Enabled = true;
                    return;
                }
                installed = true; bar.Value = 100; go.Text = "Clip Recorder starten";
                status.Text = "Fertig installiert.";
                if (Setup.MicrophoneBlocked())
                {
                    status.Text += " Windows blockiert gerade das Mikrofon für Desktop-Apps. Ohne Mikrofon erkennt Clip Recorder deinen Spruch nicht.";
                    micLink.Visible = true;
                }
            }));
        }) { IsBackground = true }.Start();
    }

    void Launch()
    {
        Process.Start(new ProcessStartInfo(Path.Combine(Setup.Dir, "ClipRecorder.exe")) { WorkingDirectory = Setup.Dir });
        Close();
    }
}
