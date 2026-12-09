using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Glance")]
[assembly: AssemblyProduct("Glance")]
[assembly: AssemblyDescription("Press Space in File Explorer to preview the selected file.")]
[assembly: AssemblyCopyright("Glance contributors")]
// Version numbers are stamped by build.ps1 (see -Version) into obj\Version.cs.

namespace Glance
{
    static class Program
    {
        const string MutexName = "Local\\Glance.SingleInstance";
        public const string ExitEventName = "Local\\Glance.Exit";

        [STAThread]
        static int Main(string[] args)
        {
            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (cmd == "--quit") { Quit(); return 0; }
            if (cmd == "--makeicon" && args.Length > 1) { AppIcon.WriteIco(args[1]); return 0; }
            if (cmd == "--probe" && args.Length > 1) { Probe(args[1]); return 0; }
            if (cmd == "--diag" && args.Length > 1) { File.WriteAllText(args[1], ExplorerSelection.Diagnose()); return 0; }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (cmd == "--snapshot" && args.Length > 2) return Snapshot(args);
            if (cmd == "--ztest" && args.Length > 2) return ZTest(args[1], args[2]);

            if (cmd == "--install")
            {
                string err = Setup.Install(Array.IndexOf(args, "--no-startup") < 0);
                if (err != null) { Console.Error.WriteLine(err); return 1; }
                if (Array.IndexOf(args, "--no-start") < 0) Setup.StartInstalled();
                return 0;
            }
            if (cmd == "--uninstall")
            {
                Setup.Uninstall();
                if (Array.IndexOf(args, "--quiet") < 0)
                    MessageBox.Show("Glance has been removed.", "Glance", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            // Opened from a download or build folder: offer to install, or hand over to the installed copy.
            // Shift held while opening, or --portable, runs this copy as it is.
            bool portable = cmd == "--portable" || (Control.ModifierKeys & Keys.Shift) != 0;
            if (!portable && !Setup.IsInstalledCopy && !Setup.FromElsewhere()) return 0;

            bool created;
            using (Mutex mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) { Setup.SignalShow(); return 0; }
                Application.Run(new App());
            }
            return 0;
        }

        static void Quit()
        {
            try { using (EventWaitHandle e = EventWaitHandle.OpenExisting(ExitEventName)) e.Set(); }
            catch { }
        }

        /// <summary>Diagnostics: what Glance would do if Space were pressed right now. Sends no input.</summary>
        static void Probe(string outFile)
        {
            IntPtr fg = Native.GetForegroundWindow();
            Stopwatch sw = Stopwatch.StartNew();
            string first = ExplorerSelection.GetSelectedPath(fg);
            long cold = sw.ElapsedMilliseconds;
            sw.Restart();
            ExplorerSelection.GetSelectedPath(fg);
            File.WriteAllText(outFile, string.Format(
                "foreground class : {0}\r\nfile list focused: {1}\r\nselected         : {2}\r\nselection query  : {3} ms cold, {4} ms warm\r\n",
                Native.ClassName(fg), KeyHook.IsFileListFocused(fg), first == null ? "(none)" : Path.GetFileName(first), cold, sw.ElapsedMilliseconds));
        }

        /// <summary>
        /// Self-test for stacking order: shows a preview off-screen, strips its always-on-top status and
        /// pushes it to the very bottom (the state that made previews open behind everything), then shows
        /// another and reports where the window ended up.
        /// </summary>
        static int ZTest(string file, string outFile)
        {
            PreviewForm f = new PreviewForm(null);
            f.SnapshotMode = true;
            System.Text.StringBuilder log = new System.Text.StringBuilder();
            int phase = 0;
            Stopwatch sw = Stopwatch.StartNew();
            f.OpenAt(Path.GetFullPath(file), Screen.PrimaryScreen.WorkingArea, 1f);
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 30;
            t.Tick += delegate
            {
                if (!(f.Visible && f.Settled) && sw.ElapsedMilliseconds < 8000) return;
                if (phase == 0)
                {
                    log.AppendLine("first show            : " + Stacking(f.Handle));
                    f.ClosePreview();
                    Native.SetWindowPos(f.Handle, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                    Native.SetWindowPos(f.Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                    log.AppendLine("after forced demotion : " + Stacking(f.Handle));
                    phase = 1; sw.Restart();
                    f.OpenAt(Path.GetFullPath(file), Screen.PrimaryScreen.WorkingArea, 1f);
                    return;
                }
                t.Stop();
                log.AppendLine("second show           : " + Stacking(f.Handle));
                File.WriteAllText(outFile, log.ToString());
                Application.ExitThread();
            };
            t.Start();
            Application.Run();
            return 0;
        }

        /// <summary>Counts visible-order position: how many windows sit above this one, and how many of those are not always-on-top.</summary>
        static string Stacking(IntPtr hwnd)
        {
            bool topmost = (Native.GetWindowLongPtr(hwnd, -20).ToInt64() & Native.WS_EX_TOPMOST) != 0;
            int above = 0, ordinaryAbove = 0;
            bool found = false;
            for (IntPtr h = Native.GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = Native.GetWindow(h, 2 /*GW_HWNDNEXT*/))
            {
                if (h == hwnd) { found = true; break; }
                above++;
                if ((Native.GetWindowLongPtr(h, -20).ToInt64() & Native.WS_EX_TOPMOST) == 0) ordinaryAbove++;
            }
            return string.Format("always-on-top={0}, windows above={1}, ordinary (non-topmost) windows above={2}{3}",
                topmost, above, ordinaryAbove, found ? "" : " (window not found in stack)");
        }

        /// <summary>Renders a preview straight to a PNG, with no hook and nothing on screen. Used for testing.</summary>
        static int Snapshot(string[] args)
        {
            PreviewForm f = new PreviewForm(null);
            f.SnapshotMode = true;
            float scale = 1f;
            for (int i = 3; i < args.Length; i++)
            {
                if (args[i] == "--dark") f.ForceDark = true;
                else if (args[i] == "--light") f.ForceDark = false;
                else if (args[i].StartsWith("--scale=")) scale = float.Parse(args[i].Substring(8), System.Globalization.CultureInfo.InvariantCulture);
            }
            Stopwatch sw = Stopwatch.StartNew();
            long firstShown = -1;
            f.OpenAt(Path.GetFullPath(args[1]), Screen.PrimaryScreen.WorkingArea, scale);
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 20;
            t.Tick += delegate
            {
                if (f.Visible && firstShown < 0) firstShown = sw.ElapsedMilliseconds;
                if (!(f.Settled && f.Visible) && sw.ElapsedMilliseconds < 12000) return;
                t.Stop();
                long settled = sw.ElapsedMilliseconds;
                using (Bitmap b = new Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height));
                    b.Save(args[2], ImageFormat.Png);
                }
                Console.WriteLine("shown={0}ms settled={1}ms size={2}x{3}", firstShown, settled, f.Width, f.Height);
                Application.ExitThread();
            };
            t.Start();
            Application.Run();
            return 0;
        }
    }

    /// <summary>The resident part: a keyboard hook, a tray icon, and nothing else until Space is pressed.</summary>
    sealed class App : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "Glance";

        readonly SynchronizationContext ui;
        readonly KeyHook hook = new KeyHook();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer trimTimer = new System.Windows.Forms.Timer();
        readonly EventWaitHandle exitEvent, showEvent;
        PreviewForm form;
        MenuItem startupItem;
        HotkeyWindow hotkeys;
        SettingsForm settingsForm;

        public App()
        {
            ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui);
            Settings.Load();

            // The hook thread only ever posts here; all real work happens on the UI or loader threads.
            hook.SpacePressed = delegate(IntPtr fg) { ui.Post(delegate { OnSpace(fg); }, null); };
            hook.CloseRequested = delegate { ui.Post(delegate { if (form != null) form.ClosePreview(); }, null); };
            hook.SelectionMayHaveChanged = delegate { ui.Post(delegate { if (form != null) form.Nudge(); }, null); };
            hook.OpenWithRequested = delegate { ui.Post(delegate { if (form != null) form.OpenWith(); }, null); };
            hook.CopyPathRequested = delegate { ui.Post(delegate { if (form != null) form.CopyPath(); }, null); };
            hook.CopyTextRequested = delegate { ui.Post(delegate { if (form != null) form.CopyText(); }, null); };
            hook.RotateRequested = delegate(bool clockwise) { ui.Post(delegate { if (form != null) form.Rotate(clockwise); }, null); };
            hook.Start();

            startupItem = new MenuItem("Start with Windows", delegate { SetStartup(!StartupEnabled()); });
            ContextMenu menu = new ContextMenu(new[]
            {
                new MenuItem("Glance " + Setup.Short(Setup.ThisVersion) + " — press Space in File Explorer") { Enabled = false },
                new MenuItem("-"),
                startupItem,
                new MenuItem("Settings…", delegate { ShowSettings(); }),
                new MenuItem("-"),
                new MenuItem("Exit", delegate { ExitThread(); })
            });
            menu.Popup += delegate { startupItem.Checked = StartupEnabled(); };
            tray.ContextMenu = menu;
            tray.Text = "Glance — press Space in File Explorer to preview";
            using (Bitmap b = AppIcon.Draw(SystemInformation.SmallIconSize.Width)) tray.Icon = Icon.FromHandle(b.GetHicon());
            tray.Visible = true;
            tray.DoubleClick += delegate { ShowSettings(); };

            hotkeys = new HotkeyWindow();
            hotkeys.Pressed = OnClipboardHotkey;
            RegisterHotkey(false);

            // Opening Glance again (Start menu, or the exe) while it runs: say where it is instead of doing nothing.
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Setup.ShowEventName);
            WaitForShow();

            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName);
            ThreadPool.RegisterWaitForSingleObject(exitEvent, delegate { ui.Post(delegate { ExitThread(); }, null); }, null, -1, true);

            // Hand memory back once things go quiet: at startup, and after each preview closes.
            trimTimer.Interval = 3000;
            trimTimer.Tick += delegate { trimTimer.Stop(); Trim(); };
            trimTimer.Start();
        }

        void WaitForShow()
        {
            ThreadPool.RegisterWaitForSingleObject(showEvent, delegate
            {
                ui.Post(delegate
                {
                    tray.ShowBalloonTip(5000, "Glance is running",
                        "Select a file in File Explorer and press Space to preview it. Glance lives here in the notification area.",
                        ToolTipIcon.None);
                }, null);
                WaitForShow();
            }, null, -1, true);
        }

        PreviewForm EnsureForm()
        {
            if (form == null)
            {
                form = new PreviewForm(hook);
                form.PreviewClosed = delegate { trimTimer.Stop(); trimTimer.Start(); };
            }
            trimTimer.Stop();
            return form;
        }

        void ShowSettings()
        {
            if (settingsForm != null) { settingsForm.Activate(); return; }
            settingsForm = new SettingsForm();
            settingsForm.FormClosed += delegate
            {
                bool saved = settingsForm.DialogResult == DialogResult.OK;
                settingsForm.Dispose();
                settingsForm = null;
                if (saved) RegisterHotkey(true);
            };
            settingsForm.Show();
        }

        void RegisterHotkey(bool tellIfTaken)
        {
            hotkeys.Unregister();
            if (!Settings.ClipboardKey) return;
            Settings.HotkeyChoice k = Settings.CurrentHotkey;
            if (!hotkeys.Register(k.Modifiers, k.Vk) && tellIfTaken)
                tray.ShowBalloonTip(5000, "Hotkey not available",
                    k.Name + " is already used by another app. Choose a different one in Glance settings.", ToolTipIcon.Warning);
        }

        /// <summary>The clipboard hotkey: preview the copied file, or a copied path, from any app. Pressing it again closes.</summary>
        void OnClipboardHotkey()
        {
            if (form != null && form.IsOpen) { form.ClosePreview(); return; }
            string[] candidates = ClipboardPaths();
            IntPtr fg = Native.GetForegroundWindow();
            if (candidates.Length == 0) { Nothing(); return; }
            // Checking a path can block for seconds (an offline network share), so never on this thread.
            ThreadPool.QueueUserWorkItem(delegate
            {
                string found = null;
                foreach (string c in candidates)
                {
                    try { if (File.Exists(c) || Directory.Exists(c)) { found = Path.GetFullPath(c); break; } } catch { }
                }
                ui.Post(delegate
                {
                    if (found == null) { Nothing(); return; }
                    EnsureForm().OpenAnywhere(found, fg);
                }, null);
            });
        }

        void Nothing()
        {
            tray.ShowBalloonTip(3000, "Nothing to preview",
                "Copy a file, or the path of a file or folder, then press " + Settings.CurrentHotkey.Name + ".", ToolTipIcon.None);
        }

        /// <summary>Copied files first, then a copied path in any of the usual spellings.</summary>
        static string[] ClipboardPaths()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    System.Collections.Specialized.StringCollection files = Clipboard.GetFileDropList();
                    if (files.Count > 0) return new[] { files[0] };
                }
                if (!Clipboard.ContainsText()) return new string[0];
                string t = Clipboard.GetText().Trim();
                int nl = t.IndexOfAny(new[] { '\r', '\n' });
                if (nl >= 0) t = t.Substring(0, nl).Trim();
                t = t.Trim('"', '\'', ' ', '<', '>');
                if (t.Length < 3 || t.Length > 32767) return new string[0];
                if (t.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    Uri u;
                    if (!Uri.TryCreate(t, UriKind.Absolute, out u) || !u.IsFile) return new string[0];
                    t = u.LocalPath;
                }
                t = Environment.ExpandEnvironmentVariables(t).Replace('/', '\\');
                // Only absolute local or network paths: a bare word on the clipboard is not a request to look at the disk.
                bool absolute = (t.Length >= 3 && char.IsLetter(t[0]) && t[1] == ':' && t[2] == '\\') || t.StartsWith("\\\\");
                if (!absolute || t.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return new string[0];
                return new[] { t };
            }
            catch { return new string[0]; }
        }

        void OnSpace(IntPtr explorer)
        {
            string path = ExplorerSelection.GetSelectedPath(explorer);
            if (path == null) { KeyHook.InjectSpace(); return; }   // nothing selected: let Explorer have its space
            EnsureForm().Open(path, explorer);
        }

        static void Trim()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using (Process p = Process.GetCurrentProcess())
                Native.SetProcessWorkingSetSize(p.Handle, new IntPtr(-1), new IntPtr(-1));
        }

        static bool StartupEnabled()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                string v = k == null ? null : k.GetValue(RunName) as string;
                return v != null && v.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        static void SetStartup(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(RunName, false);
            }
        }

        protected override void ExitThreadCore()
        {
            hotkeys.Unregister();
            hotkeys.DestroyHandle();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }
    }

    /// <summary>
    /// The app icon, drawn from assets\glance.svg (and assets\glance-small.svg at tray sizes), which build.ps1
    /// embeds as resources. The same drawing feeds the tray, the setup window and the exe's .ico.
    /// </summary>
    /// <summary>A message-only window that receives the clipboard hotkey (RegisterHotKey).</summary>
    sealed class HotkeyWindow : NativeWindow
    {
        const int WM_HOTKEY = 0x0312, Id = 1, MOD_NOREPEAT = 0x4000;
        public Action Pressed;
        bool registered;

        public HotkeyWindow()
        {
            CreateParams cp = new CreateParams();
            cp.Parent = new IntPtr(-3);   // HWND_MESSAGE
            CreateHandle(cp);
        }

        public bool Register(int modifiers, int vk)
        {
            registered = Native.RegisterHotKey(Handle, Id, modifiers | MOD_NOREPEAT, vk);
            return registered;
        }

        public void Unregister()
        {
            if (registered) { Native.UnregisterHotKey(Handle, Id); registered = false; }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == Id) { if (Pressed != null) Pressed(); return; }
            base.WndProc(ref m);
        }
    }

    static class AppIcon
    {
        const int SmallMax = 20;   // up to here the 16 px grid version is sharper than the scaled-down large one
        static SvgDocument large, small;

        static SvgDocument Doc(bool tiny)
        {
            SvgDocument d = tiny ? small : large;
            if (d != null) return d;
            string name = tiny ? "Glance.icon-small.svg" : "Glance.icon.svg";
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) throw new InvalidOperationException("Missing icon resource " + name);
                d = SvgDocument.Load(s);
            }
            if (tiny) small = d; else large = d;
            return d;
        }

        public static Bitmap Draw(int size)
        {
            Bitmap b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Bitmap src = Doc(size <= SmallMax).Render(size, size))
            using (Graphics g = Graphics.FromImage(b))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(src, 0, 0);
            }
            return b;
        }

        public static void WriteIco(string path)
        {
            int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
            byte[][] pngs = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++)
                using (Bitmap b = Draw(sizes[i]))
                using (MemoryStream ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); pngs[i] = ms.ToArray(); }

            using (BinaryWriter w = new BinaryWriter(File.Create(path)))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] == 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                    w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                    w.Write(pngs[i].Length); w.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (byte[] p in pngs) w.Write(p);
            }
        }
    }
}
