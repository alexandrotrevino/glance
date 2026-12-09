using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace Glance
{
    /// <summary>
    /// The user's choices, kept in HKCU\Software\Glance. Read once at start and again whenever the settings
    /// window saves. The keyboard hook reads some of these from its own thread, so they are volatile.
    /// </summary>
    static class Settings
    {
        const string Key = @"Software\Glance";

        public static volatile bool RotateKeys = true;      // Alt+R / Alt+Shift+R rotate pictures
        public static volatile bool Peek = true;            // list what is inside folders and zips
        public static volatile bool Dialogs = true;         // Space works in Open and Save dialogs
        public static volatile bool ClipboardKey = true;    // a hotkey previews the file or path on the clipboard
        public static int Hotkey;                           // index into Hotkeys
        public static int TextSize = 1;                     // 0 small, 1 medium, 2 large
        public static string Excluded = "";                 // extensions that only ever get the info card
        public static int PreviewWidth, PreviewHeight;      // a size the user dragged the preview to, in DIPs; 0 = automatic

        static HashSet<string> excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public sealed class HotkeyChoice
        {
            public readonly string Name; public readonly int Modifiers; public readonly int Vk;
            public HotkeyChoice(string name, int mods, int vk) { Name = name; Modifiers = mods; Vk = vk; }
            public override string ToString() { return Name; }
        }

        const int MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8;
        public static readonly HotkeyChoice[] Hotkeys =
        {
            new HotkeyChoice("Ctrl+Alt+Space", MOD_CONTROL | MOD_ALT, 0x20),
            new HotkeyChoice("Win+Alt+Space", MOD_WIN | MOD_ALT, 0x20),
            new HotkeyChoice("Ctrl+Shift+Space", MOD_CONTROL | MOD_SHIFT, 0x20),
        };

        public static HotkeyChoice CurrentHotkey { get { return Hotkeys[Math.Max(0, Math.Min(Hotkeys.Length - 1, Hotkey))]; } }

        public static float TextScale { get { return TextSize == 0 ? 0.85f : TextSize == 2 ? 1.25f : 1f; } }

        public static bool IsExcluded(string ext) { return ext.Length > 0 && excludedSet.Contains(ext); }

        public static void Load()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
                {
                    if (k == null) { Parse(); return; }
                    RotateKeys = Bool(k, "RotateKeys", true);
                    Peek = Bool(k, "Peek", true);
                    Dialogs = Bool(k, "Dialogs", true);
                    ClipboardKey = Bool(k, "ClipboardKey", true);
                    Hotkey = Int(k, "Hotkey", 0);
                    TextSize = Math.Max(0, Math.Min(2, Int(k, "TextSize", 1)));
                    Excluded = k.GetValue("Excluded") as string ?? "";
                    PreviewWidth = Math.Max(0, Int(k, "PreviewWidth", 0));
                    PreviewHeight = Math.Max(0, Int(k, "PreviewHeight", 0));
                }
            }
            catch { }
            Parse();
        }

        public static void Save()
        {
            Parse();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    k.SetValue("RotateKeys", RotateKeys ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Peek", Peek ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Dialogs", Dialogs ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("ClipboardKey", ClipboardKey ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Hotkey", Hotkey, RegistryValueKind.DWord);
                    k.SetValue("TextSize", TextSize, RegistryValueKind.DWord);
                    k.SetValue("Excluded", Excluded ?? "", RegistryValueKind.String);
                    k.SetValue("PreviewWidth", PreviewWidth, RegistryValueKind.DWord);
                    k.SetValue("PreviewHeight", PreviewHeight, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        /// <summary>Removes HKCU\Software\Glance. Called by the uninstaller.</summary>
        public static void Erase()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(Key, false); } catch { }
        }

        /// <summary>"psd, .mkv  iso" becomes "psd mkv iso".</summary>
        public static string Normalize(string s)
        {
            List<string> parts = new List<string>();
            foreach (string p in (s ?? "").Split(new[] { ' ', ',', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string e = p.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant();
                if (e.Length > 0 && e.Length <= 32 && !parts.Contains(e)) parts.Add(e);
            }
            return string.Join(" ", parts.ToArray());
        }

        static void Parse()
        {
            Excluded = Normalize(Excluded);
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string e in Excluded.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)) set.Add(e);
            excludedSet = set;
        }

        static bool Bool(RegistryKey k, string name, bool def)
        {
            object v = k.GetValue(name);
            return v is int ? (int)v != 0 : def;
        }

        static int Int(RegistryKey k, string name, int def)
        {
            object v = k.GetValue(name);
            return v is int ? (int)v : def;
        }
    }
}
