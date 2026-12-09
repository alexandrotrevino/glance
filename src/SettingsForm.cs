using System;
using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

namespace Glance
{
    /// <summary>The settings window, opened from the tray icon. Styled like the setup window.</summary>
    sealed class SettingsForm : Form
    {
        readonly Theme T;
        readonly ToggleBox startup, rotate, peek, dialogs, clip;
        readonly ComboBox hotkey, textSize;
        readonly TextBox excluded;
        readonly PillButton save, cancel, resetSize;
        int yText, yExcluded, ySize;

        public SettingsForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            T = new Theme(Theme.SystemDark(), DeviceDpi / 96f);
            Text = "Glance settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            BackColor = T.Bg;
            DoubleBuffered = true;
            Font = T.Body;
            using (Bitmap b = AppIcon.Draw(T.S(32))) Icon = Icon.FromHandle(b.GetHicon());

            int x = T.S(24), w = T.S(472), rh = T.S(30), y = T.S(70);
            startup = Toggle("Start Glance when I sign in", Setup.StartupEnabled(), x, ref y, w);
            rotate = Toggle("Rotate pictures with Alt+R and Alt+Shift+R", Settings.RotateKeys, x, ref y, w);
            peek = Toggle("List what's inside folders and zip files", Settings.Peek, x, ref y, w);
            dialogs = Toggle("Preview with Space in Open and Save dialogs", Settings.Dialogs, x, ref y, w);
            clip = Toggle("Preview the copied file or path with", Settings.ClipboardKey, x, ref y, T.S(300));
            hotkey = Combo(Settings.Hotkeys, Settings.Hotkey, new Rectangle(x + T.S(310), y - T.S(34), T.S(162), rh));
            clip.CheckedChanged += delegate { hotkey.Enabled = clip.Checked; };
            hotkey.Enabled = clip.Checked;

            y += T.S(14);
            yText = y;
            textSize = Combo(new object[] { "Small", "Medium", "Large" }, Settings.TextSize, new Rectangle(x + T.S(310), y, T.S(162), rh));
            y += rh + T.S(14);

            yExcluded = y;
            y += T.S(24);
            excluded = new TextBox();
            excluded.Text = Settings.Excluded;
            excluded.Font = T.Body;
            excluded.BackColor = T.Control; excluded.ForeColor = T.Text;
            excluded.BorderStyle = BorderStyle.FixedSingle;
            excluded.Bounds = new Rectangle(x, y, w, T.S(28));
            Controls.Add(excluded);
            y += T.S(28) + T.S(18);

            ySize = y;
            resetSize = new PillButton(T, "Reset", false);
            Size rs = resetSize.Measure();
            resetSize.Bounds = new Rectangle(x + w - rs.Width, y - T.S(4), rs.Width, rs.Height);
            resetSize.Enabled = Settings.PreviewWidth > 0;
            resetSize.Click += delegate { Settings.PreviewWidth = Settings.PreviewHeight = 0; resetSize.Enabled = false; Invalidate(); };
            Controls.Add(resetSize);
            y += T.S(36);

            ClientSize = new Size(T.S(520), y + T.S(72));

            save = new PillButton(T, "Save", true);
            cancel = new PillButton(T, "Cancel", false);
            int bh = T.S(32), by = ClientSize.Height - T.S(20) - bh;
            Size ps = save.Measure(), cs = cancel.Measure();
            save.Bounds = new Rectangle(ClientSize.Width - T.S(24) - ps.Width, by, ps.Width, bh);
            cancel.Bounds = new Rectangle(save.Left - T.S(8) - cs.Width, by, cs.Width, bh);
            save.Click += delegate { Apply(); DialogResult = DialogResult.OK; Close(); };
            cancel.Click += delegate { Close(); };
            Controls.Add(cancel); Controls.Add(save);
            AcceptButton = save;
            CancelButton = cancel;
        }

        ToggleBox Toggle(string text, bool on, int x, ref int y, int w)
        {
            ToggleBox t = new ToggleBox(T, text);
            t.Checked = on;
            t.Bounds = new Rectangle(x, y, w, T.S(30));
            Controls.Add(t);
            y += T.S(34);
            return t;
        }

        ComboBox Combo(object[] items, int selected, Rectangle bounds)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.FlatStyle = FlatStyle.Flat;
            c.Font = T.Body;
            c.BackColor = T.Control; c.ForeColor = T.Text;
            c.Items.AddRange(items);
            c.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, selected));
            c.Bounds = bounds;
            Controls.Add(c);
            return c;
        }

        void Apply()
        {
            if (startup.Checked != Setup.StartupEnabled())
                try { Setup.SetStartup(Application.ExecutablePath, startup.Checked); } catch { }
            Settings.RotateKeys = rotate.Checked;
            Settings.Peek = peek.Checked;
            Settings.Dialogs = dialogs.Checked;
            Settings.ClipboardKey = clip.Checked;
            Settings.Hotkey = hotkey.SelectedIndex;
            Settings.TextSize = textSize.SelectedIndex;
            Settings.Excluded = excluded.Text;
            Settings.Save();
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
            Activate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int x = T.S(24), w = ClientSize.Width - 2 * x;
            TextFormatFlags f = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            using (Font h = new Font(T.Name.FontFamily, T.S(20), FontStyle.Regular, GraphicsUnit.Pixel))
                TextRenderer.DrawText(g, "Settings", h, new Rectangle(x, T.S(20), w, T.S(32)), T.Text, f);

            TextRenderer.DrawText(g, "Text size in text and code previews", T.Body, new Rectangle(x, yText, T.S(300), T.S(30)), T.Text, f);
            TextRenderer.DrawText(g, "Show only the info card for these file types (for example: psd mkv iso)", T.Body,
                new Rectangle(x, yExcluded, w, T.S(22)), T.Text, f);
            string size = Settings.PreviewWidth > 0
                ? "Preview size: " + Settings.PreviewWidth + " × " + Settings.PreviewHeight + " (drag the preview's edges to change)"
                : "Preview size: fits each file (drag the preview's edges to set your own)";
            TextRenderer.DrawText(g, size, T.Small, new Rectangle(x, ySize - T.S(4), w - resetSize.Width - T.S(12), T.S(30)), T.Text2, f);

            int fy = ClientSize.Height - T.S(72);
            using (SolidBrush b = new SolidBrush(T.Chrome)) g.FillRectangle(b, 0, fy, ClientSize.Width, ClientSize.Height - fy);
            using (Pen p = new Pen(T.Line)) g.DrawLine(p, 0, fy, ClientSize.Width, fy);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) T.Dispose();
            base.Dispose(disposing);
        }
    }
}
