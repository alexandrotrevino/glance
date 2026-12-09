using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Glance
{
    /// <summary>
    /// The item selected in an Open or Save dialog. Those dialogs live inside other apps and are not listed with
    /// Explorer's windows, so the folder comes from the dialog's address bar and the item from UI Automation
    /// (the same accessibility interface screen readers use). Kept in its own class so UI Automation is only
    /// loaded the first time a dialog is previewed.
    /// </summary>
    static class DialogSelection
    {
        static readonly Regex AbsolutePath = new Regex(@"([A-Za-z]:\\.*|\\\\[^\\]+\\.*)$");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string Get(IntPtr dialog)
        {
            string folder = Folder(dialog);
            if (folder == null) return null;

            AutomationElement focus = AutomationElement.FocusedElement;
            if (focus == null) return null;
            // In details view the focus can sit on a cell inside the row; the row carries the item's name.
            AutomationElement item = focus;
            for (int i = 0; i < 3 && item != null; i++)
            {
                ControlType t = item.Current.ControlType;
                if (t == ControlType.ListItem || t == ControlType.DataItem) break;
                item = TreeWalker.ControlViewWalker.GetParent(item);
            }
            if (item == null) return null;
            if (item.Current.NativeWindowHandle != 0) return null;   // focus left the file list
            string name = item.Current.Name;
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            return Resolve(folder, name, item);
        }

        /// <summary>The dialog's current folder, from the address bar ("Address: C:\Users\me\Pictures").</summary>
        static string Folder(IntPtr dialog)
        {
            string found = null;
            Native.EnumChildWindows(dialog, delegate(IntPtr h, IntPtr l)
            {
                if (Native.ClassName(h) != "ToolbarWindow32") return true;
                string text = WindowText(h);
                if (string.IsNullOrEmpty(text)) return true;
                Match m = AbsolutePath.Match(text);
                if (m.Success && Directory.Exists(m.Value)) { found = m.Value; return false; }
                string known = KnownFolder(text);
                if (known != null) { found = known; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>Libraries and special folders show a name, not a path ("Address: Downloads").</summary>
        static string KnownFolder(string text)
        {
            int colon = text.IndexOf(':');
            if (colon < 0 || colon > 40) return null;
            string label = text.Substring(colon + 1).Trim();
            if (label.Length == 0) return null;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Path.Combine(profile, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                profile,
            };
            foreach (string c in candidates)
            {
                if (string.IsNullOrEmpty(c) || !Directory.Exists(c)) continue;
                if (string.Equals(DisplayName(c), label, StringComparison.CurrentCultureIgnoreCase)) return c;
            }
            return null;
        }

        /// <summary>
        /// The list shows display names, which leave out the extension when Explorer hides known extensions.
        /// Try the name as is, then files with that name and any extension, using the Type column to choose.
        /// </summary>
        static string Resolve(string folder, string name, AutomationElement item)
        {
            string direct = Path.Combine(folder, name);
            if (File.Exists(direct) || Directory.Exists(direct)) return direct;

            List<string> matches = new List<string>();
            try
            {
                foreach (string f in Directory.EnumerateFileSystemEntries(folder, name + ".*"))
                    if (string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase)) matches.Add(f);
            }
            catch { }
            if (matches.Count == 0) return null;
            if (matches.Count == 1) return matches[0];

            HashSet<string> cells = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            try
            {
                foreach (AutomationElement c in item.FindAll(TreeScope.Children, Condition.TrueCondition))
                    cells.Add(c.Current.Name ?? "");
            }
            catch { }
            foreach (string f in matches)
                if (cells.Contains(TypeName(f))) return f;
            return matches[0];
        }

        static string WindowText(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(1024);
            Native.GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static string DisplayName(string path)
        {
            Native.SHFILEINFO sfi = new Native.SHFILEINFO();
            Native.SHGetFileInfo(path, 0, ref sfi, System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.SHFILEINFO)), 0x200 /*SHGFI_DISPLAYNAME*/);
            return sfi.szDisplayName ?? "";
        }

        static string TypeName(string path)
        {
            Native.SHFILEINFO sfi = new Native.SHFILEINFO();
            Native.SHGetFileInfo(path, 0, ref sfi, System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.SHFILEINFO)), 0x400 /*SHGFI_TYPENAME*/);
            return sfi.szTypeName ?? "";
        }
    }
}
