using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

// System-wide key combination that clips, so nobody has to train a phrase.
partial class Shell
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, int modifiers, int key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    const int HotkeyId = 1, WmHotkey = 0x0312, ModAlt = 1, ModCtrl = 2, ModShift = 4, ModNoRepeat = 0x4000;

    bool hotkeyActive, hotkeyCapturing;

    string HotkeyText
    {
        get
        {
            if (cfg.HotkeyKey == 0) return "Keine";
            var parts = new List<string>();
            if ((cfg.HotkeyMods & ModCtrl) != 0) parts.Add("Strg");
            if ((cfg.HotkeyMods & ModAlt) != 0) parts.Add("Alt");
            if ((cfg.HotkeyMods & ModShift) != 0) parts.Add("Umschalt");
            string key = KeyInterop.KeyFromVirtualKey(cfg.HotkeyKey).ToString();
            parts.Add(key.Length == 2 && key[0] == 'D' && char.IsDigit(key[1]) ? key.Substring(1) : key); // D1 -> 1
            return string.Join(" + ", parts);
        }
    }

    void HotkeyInit()
    {
        HwndSource.FromHwnd(new WindowInteropHelper(win).Handle).AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == WmHotkey && w.ToInt32() == HotkeyId) { ClipNow("Taste " + HotkeyText); handled = true; }
            return IntPtr.Zero;
        });
        Get<Button>("BtnHotkey").Click += delegate
        {
            hotkeyCapturing = true;
            HotkeyRegister(false); // otherwise pressing the old combination would clip instead of being read
            Get<Button>("BtnHotkey").Content = "Kombination drücken …";
            Get<TextBlock>("HotkeyState").Text = "Esc bricht ab, Entf schaltet die Tastenkombination aus.";
        };
        HotkeyRegister(true);
    }

    void HotkeyRegister(bool on)
    {
        IntPtr hwnd = new WindowInteropHelper(win).Handle;
        UnregisterHotKey(hwnd, HotkeyId);
        hotkeyActive = on && cfg.HotkeyKey != 0 && RegisterHotKey(hwnd, HotkeyId, cfg.HotkeyMods | ModNoRepeat, cfg.HotkeyKey);
        if (!on) return;
        Get<Button>("BtnHotkey").Content = HotkeyText;
        Get<TextBlock>("HotkeyState").Text = cfg.HotkeyKey == 0 ? "Ausgeschaltet. Klick auf den Knopf, um eine Kombination festzulegen."
            : hotkeyActive ? "Clippt sofort, auch mitten im Spiel. Zum Ändern auf den Knopf klicken."
            : "Diese Kombination benutzt schon ein anderes Programm. Bitte eine andere wählen.";
        if (cfg.HotkeyKey != 0 && !hotkeyActive) Log.Write("Tastenkombination " + HotkeyText + " ist schon belegt");
    }

    // Returns true when the key press belonged to choosing a new combination.
    bool HotkeyCapture(KeyEventArgs e)
    {
        if (!hotkeyCapturing) return false;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt || key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin) return true; // wait for the real key
        int mods = ((Keyboard.Modifiers & ModifierKeys.Control) != 0 ? ModCtrl : 0) | ((Keyboard.Modifiers & ModifierKeys.Alt) != 0 ? ModAlt : 0) | ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? ModShift : 0);
        if (key == Key.Escape) { }
        else if (key == Key.Delete || key == Key.Back) { cfg.HotkeyKey = 0; cfg.HotkeyMods = 0; }
        else if ((mods & (ModCtrl | ModAlt)) == 0 && !(key >= Key.F1 && key <= Key.F24))
        {
            // A plain letter would clip every time it is typed in chat.
            Get<TextBlock>("HotkeyState").Text = "Bitte mit Strg oder Alt kombinieren, oder eine F-Taste nehmen.";
            return true;
        }
        else { cfg.HotkeyKey = KeyInterop.VirtualKeyFromKey(key); cfg.HotkeyMods = mods; }
        hotkeyCapturing = false;
        cfg.Save();
        HotkeyRegister(true);
        return true;
    }
}
