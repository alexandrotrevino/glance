using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Glance
{
    /// <summary>
    /// Installs, upgrades and removes Glance for the current user, with no admin rights and nothing but this exe:
    ///   %LOCALAPPDATA%\Programs\Glance\Glance.exe   the installed copy
    ///   Start menu\Programs\Glance.lnk               a shortcut, so it can be found and started again
    ///   HKCU\...\Uninstall\Glance                    its entry in Settings > Apps, which runs "Glance.exe --uninstall"
    ///   HKCU\...\Run, value Glance                   only if "Start when I sign in" is on
    /// Because it is all one file, a signed release stays signed once installed: the exe is copied, never rewritten.
    /// </summary>
    static class Setup
    {
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Glance";
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string RunName = "Glance";
        public const string ShowEventName = "Local\\Glance.Show";
        const string MutexName = "Local\\Glance.SingleInstance";

        public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Glance"); } }
        public static string InstalledExe { get { return Path.Combine(Dir, "Glance.exe"); } }
        static string Shortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Glance.lnk"); } }

        public static bool IsInstalledCopy { get { return SamePath(Application.ExecutablePath, InstalledExe); } }
        public static bool IsInstalled { get { return File.Exists(InstalledExe); } }

        public static Version ThisVersion { get { return Assembly.GetExecutingAssembly().GetName().Version; } }

        public static Version InstalledVersion
        {
            get
            {
                try { return new Version(FileVersionInfo.GetVersionInfo(InstalledExe).FileVersion); }
                catch { return null; }
            }
        }

        public static string Short(Version v)
        {
            if (v == null) return "unknown";
            return v.Revision > 0 ? v.ToString() : v.ToString(3);
        }

        /// <summary>True when the installed exe is byte-for-byte this one.</summary>
        public static bool SameAsInstalled()
        {
            try
            {
                FileInfo a = new FileInfo(Application.ExecutablePath), b = new FileInfo(InstalledExe);
                if (!b.Exists || a.Length != b.Length) return false;
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] ha, hb;
                    using (FileStream s = a.OpenRead()) ha = sha.ComputeHash(s);
                    using (FileStream s = b.OpenRead()) hb = sha.ComputeHash(s);
                    for (int i = 0; i < ha.Length; i++) if (ha[i] != hb[i]) return false;
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool StartupEnabled()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) is string;
        }

        public static void SetStartup(string exe, bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + exe + "\"");
                else k.DeleteValue(RunName, false);
            }
        }

        public static bool IsRunning()
        {
            try { using (Mutex.OpenExisting(MutexName)) return true; }
            catch { return false; }
        }

        /// <summary>Asks the running copy to show itself (a note from the tray). False if none is running.</summary>
        public static bool SignalShow()
        {
            try { using (EventWaitHandle e = EventWaitHandle.OpenExisting(ShowEventName)) e.Set(); return true; }
            catch { return false; }
        }

        /// <summary>Asks any running copy to exit and waits for it; ends it by force if it will not go.</summary>
        public static void StopRunning()
        {
            try { using (EventWaitHandle e = EventWaitHandle.OpenExisting(Program.ExitEventName)) e.Set(); }
            catch { }
            Stopwatch sw = Stopwatch.StartNew();
            while (IsRunning() && sw.ElapsedMilliseconds < 3000) Thread.Sleep(50);
            int me = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcessesByName("Glance"))
            {
                try { if (p.Id != me) { p.Kill(); p.WaitForExit(2000); } }
                catch { }
                finally { p.Dispose(); }
            }
        }

        /// <summary>Installs or upgrades. Returns null on success, or what went wrong.</summary>
        public static string Install(bool startup)
        {
            try
            {
                string src = Application.ExecutablePath;
                Directory.CreateDirectory(Dir);
                StopRunning();

                // Copy beside the target first, then swap it in, so a failed copy never leaves half an exe.
                string tmp = InstalledExe + ".new";
                File.Copy(src, tmp, true);
                Unblock(tmp);
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(InstalledExe)) File.Delete(InstalledExe);
                        File.Move(tmp, InstalledExe);
                        break;
                    }
                    catch (IOException) { if (attempt >= 20) throw; Thread.Sleep(100); }
                    catch (UnauthorizedAccessException) { if (attempt >= 20) throw; Thread.Sleep(100); }
                }

                WriteShortcut(Shortcut, InstalledExe);
                WriteUninstallEntry();
                SetStartup(InstalledExe, startup);
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        /// <summary>Removes everything Install wrote. The exe deletes its own folder once it has exited.</summary>
        public static void Uninstall()
        {
            StopRunning();
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue(RunName, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            Settings.Erase();
            try { if (File.Exists(Shortcut)) File.Delete(Shortcut); } catch { }

            if (IsInstalledCopy)
            {
                // A running exe cannot delete itself: a hidden cmd waits for this process to end, then removes the folder.
                ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/d /c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + Dir + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                try { Process.Start(psi); } catch { }
            }
            else
            {
                try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { }
            }
        }

        public static void StartInstalled()
        {
            try { Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = false, WorkingDirectory = Dir }); }
            catch { }
        }

        static void WriteUninstallEntry()
        {
            string exe = InstalledExe;
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "Glance");
                k.SetValue("DisplayVersion", Short(ThisVersion));
                k.SetValue("Publisher", "Glance contributors");
                k.SetValue("DisplayIcon", exe + ",0");
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + exe + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + exe + "\" --uninstall --quiet");
                k.SetValue("URLInfoAbout", "https://github.com/alexandrotrevino/glance");
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                k.SetValue("EstimatedSize", (int)Math.Max(1, new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        static void WriteShortcut(string lnk, string target)
        {
            object shell = null, link = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                link = Com.Call(shell, "CreateShortcut", lnk);
                Set(link, "TargetPath", target);
                Set(link, "WorkingDirectory", Path.GetDirectoryName(target));
                Set(link, "IconLocation", target + ",0");
                Set(link, "Description", "Press Space in File Explorer to preview the selected file");
                Com.Call(link, "Save");
            }
            finally { Com.Release(link); Com.Release(shell); }
        }

        static void Set(object o, string name, object value)
        {
            o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value });
        }

        /// <summary>
        /// Drops the "downloaded from the internet" mark from the installed copy, as an installer would. The person
        /// has already chosen to run and install this file; leaving the mark would raise a warning at every start.
        /// </summary>
        static void Unblock(string path) { DeleteFile(path + ":Zone.Identifier"); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFile(string path);

        static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        // ---------------------------------------------------------------------------------------------
        // What happens when Glance.exe is opened from anywhere other than its installed location.

        /// <summary>
        /// Opened from a download or a build folder. If it is the installed version, starts (or shows) that one.
        /// Otherwise offers to install or update. Returns true if this process should run Glance itself, portable.
        /// </summary>
        public static bool FromElsewhere()
        {
            if (IsInstalled && SameAsInstalled())
            {
                if (!SignalShow()) StartInstalled();
                return false;
            }

            SetupForm f = new SetupForm();
            Application.Run(f);
            switch (f.Choice)
            {
                case SetupForm.Result.Install:
                    string err = Install(f.Startup);
                    if (err != null)
                    {
                        MessageBox.Show("Glance could not be installed.\n\n" + err, "Glance", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return false;
                    }
                    StartInstalled();
                    return false;
                case SetupForm.Result.Portable:
                    StopRunning();
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>The one-screen installer: what Glance is, whether to start it at sign-in, Install or just run it.</summary>
    sealed class SetupForm : Form
    {
        public enum Result { None, Install, Portable }
        public Result Choice { get; private set; }
        public bool Startup { get { return startup.Checked; } }

        readonly Theme T;
        readonly Bitmap icon;
        readonly string heading, body, note;
        readonly ToggleBox startup;
        readonly PillButton primary, secondary;

        public SetupForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            float scale = DeviceDpi / 96f;
            T = new Theme(Theme.SystemDark(), scale);

            Version have = Setup.IsInstalled ? Setup.InstalledVersion : null;
            Version mine = Setup.ThisVersion;
            if (!Setup.IsInstalled)
            {
                heading = "Install Glance";
                body = "Select a file in File Explorer or on the desktop and press Space to preview it.";
                note = "Installs for you only, with no administrator rights. Remove it any time in Settings > Apps.";
            }
            else if (have == null || mine > have)
            {
                heading = "Update Glance";
                body = "Version " + Setup.Short(have) + " is installed. This is version " + Setup.Short(mine) + ".";
                note = "Glance restarts on the new version.";
            }
            else if (mine == have)
            {
                heading = "Replace Glance";
                body = "A different build of version " + Setup.Short(mine) + " is installed.";
                note = "Glance restarts on this build.";
            }
            else
            {
                heading = "Install an older Glance?";
                body = "Version " + Setup.Short(have) + " is installed. This is the older version " + Setup.Short(mine) + ".";
                note = "Glance restarts on this version.";
            }

            Text = heading;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            BackColor = T.Bg;
            DoubleBuffered = true;
            Font = T.Body;
            ClientSize = new Size(T.S(460), T.S(256));
            icon = AppIcon.Draw(T.S(48));
            using (Bitmap b = AppIcon.Draw(T.S(32))) Icon = Icon.FromHandle(b.GetHicon());

            startup = new ToggleBox(T, "Start Glance when I sign in");
            startup.Checked = !Setup.IsInstalled || Setup.StartupEnabled();
            startup.Bounds = new Rectangle(T.S(88), T.S(138), T.S(340), T.S(28));

            primary = new PillButton(T, Setup.IsInstalled ? (heading == "Update Glance" ? "Update" : "Replace") : "Install", true);
            secondary = new PillButton(T, "Run without installing", false);
            int bh = T.S(32), by = ClientSize.Height - T.S(20) - bh;
            Size ps = primary.Measure(), ss = secondary.Measure();
            primary.Bounds = new Rectangle(ClientSize.Width - T.S(24) - ps.Width, by, ps.Width, bh);
            secondary.Bounds = new Rectangle(primary.Left - T.S(8) - ss.Width, by, ss.Width, bh);
            primary.Click += delegate { Choice = Result.Install; Close(); };
            secondary.Click += delegate { Choice = Result.Portable; Close(); };

            Controls.Add(startup); Controls.Add(secondary); Controls.Add(primary);
            AcceptButton = primary;
            KeyPreview = true;
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = T.Dark ? 1 : 0;
            Native.DwmSetWindowAttribute(Handle, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref dark, 4);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            primary.Focus();
            Activate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int x = T.S(88), w = ClientSize.Width - x - T.S(24);
            g.DrawImage(icon, T.S(24), T.S(24));
            TextFormatFlags f = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            using (Font h = new Font(T.Name.FontFamily, T.S(20), FontStyle.Regular, GraphicsUnit.Pixel))
                TextRenderer.DrawText(g, heading, h, new Rectangle(x, T.S(22), w, T.S(30)), T.Text, f);
            TextRenderer.DrawText(g, body, T.Body, new Rectangle(x, T.S(58), w, T.S(40)), T.Text2, f);
            TextRenderer.DrawText(g, note, T.Small, new Rectangle(x, T.S(98), w, T.S(36)), T.Text3, f);

            // A footer band, as Windows 11 dialogs have, holding the buttons.
            int fy = ClientSize.Height - T.S(72);
            using (SolidBrush b = new SolidBrush(T.Chrome)) g.FillRectangle(b, 0, fy, ClientSize.Width, ClientSize.Height - fy);
            using (Pen p = new Pen(T.Line)) g.DrawLine(p, 0, fy, ClientSize.Width, fy);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { icon.Dispose(); T.Dispose(); }
            base.Dispose(disposing);
        }
    }

    /// <summary>A rounded Windows 11 style button: filled with the accent colour when primary.</summary>
    sealed class PillButton : Button
    {
        readonly Theme T;
        readonly bool accent;
        bool hover, down;

        public PillButton(Theme t, string text, bool primary)
        {
            T = t; accent = primary; Text = text; Font = t.Body;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            FlatStyle = FlatStyle.Flat;
        }

        public Size Measure()
        {
            Size s = TextRenderer.MeasureText(Text, Font);
            return new Size(Math.Max(T.S(96), s.Width + T.S(28)), T.S(32));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush bg = new SolidBrush(Parent != null ? T.Chrome : T.Bg)) g.FillRectangle(bg, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill, text;
            if (accent)
            {
                fill = down ? Blend(T.Accent, T.Bg, 0.2) : hover ? Blend(T.Accent, T.Bg, 0.1) : T.Accent;
                text = T.OnAccent;
            }
            else
            {
                fill = down ? T.Pressed : hover ? T.Hover : T.Control;
                text = T.Text;
            }
            using (GraphicsPath p = Theme.RoundRect(r, T.S(4)))
            {
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                if (!accent) using (Pen pen = new Pen(T.Line)) g.DrawPath(pen, p);
            }
            if (Focused && ShowFocusCues)
                using (GraphicsPath p = Theme.RoundRect(Rectangle.Inflate(r, -2, -2), T.S(3)))
                using (Pen pen = new Pen(accent ? T.OnAccent : T.Text, 1)) g.DrawPath(pen, p);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        static Color Blend(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }
    }

    /// <summary>A Windows 11 style checkbox: rounded square, accent fill and a tick when on.</summary>
    sealed class ToggleBox : CheckBox
    {
        readonly Theme T;
        bool hover;

        public ToggleBox(Theme t, string text)
        {
            T = t; Text = text; Font = t.Body;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush bg = new SolidBrush(T.Bg)) g.FillRectangle(bg, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int s = T.S(20);
            Rectangle box = new Rectangle(0, (Height - s) / 2, s, s);
            using (GraphicsPath p = Theme.RoundRect(box, T.S(4)))
            {
                if (Checked)
                {
                    using (SolidBrush b = new SolidBrush(T.Accent)) g.FillPath(b, p);
                    using (Pen tick = new Pen(T.OnAccent, Math.Max(1.5f, T.S(1.6f))))
                    {
                        tick.StartCap = tick.EndCap = LineCap.Round;
                        g.DrawLines(tick, new[]
                        {
                            new PointF(box.X + s * 0.26f, box.Y + s * 0.52f),
                            new PointF(box.X + s * 0.43f, box.Y + s * 0.68f),
                            new PointF(box.X + s * 0.75f, box.Y + s * 0.34f)
                        });
                    }
                }
                else
                {
                    using (SolidBrush b = new SolidBrush(hover ? T.Hover : T.Control)) g.FillPath(b, p);
                    using (Pen pen = new Pen(T.Text3)) g.DrawPath(pen, p);
                }
            }
            Rectangle tr = new Rectangle(s + T.S(10), 0, Width - s - T.S(10), Height);
            TextRenderer.DrawText(g, Text, Font, tr, T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues)
                using (Pen pen = new Pen(T.Text) { DashStyle = DashStyle.Dot })
                    g.DrawRectangle(pen, Rectangle.Inflate(box, 2, 2));
        }
    }
}
