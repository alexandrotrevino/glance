using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace Glance
{
    /// <summary>
    /// The preview window. It never takes keyboard focus, so Explorer keeps it: arrow keys still move
    /// the selection and the preview simply follows.
    /// </summary>
    sealed class PreviewForm : Form
    {
        const int ShowDelayMs = 150;    // wait this long for a result before showing a placeholder
        const int GraceMs = 200;        // wait this long for rich content before showing the info card
        const int StallMs = 8000;       // stop saying "Loading" after this long
        const int PollMs = 300;
        const int OpenAnimMs = 170;     // fade in and rise into place
        const int CloseAnimMs = 90;     // fade out

        public Theme T;
        public bool SnapshotMode;
        public bool? ForceDark;
        public bool Settled;
        public Action PreviewClosed;

        readonly KeyHook hook;
        readonly Timer showTimer = new Timer(), graceTimer = new Timer(), stallTimer = new Timer();
        readonly Timer pollTimer = new Timer(), nudgeTimer = new Timer(), fadeTimer = new Timer();

        View view;
        FileMeta pendingMeta;
        LoadRequest req;
        string currentPath;
        Rectangle workArea;
        float scale = 1f;
        int gen;
        bool active;
        Rectangle rcOpen, rcClose, rcPin;
        int hot;       // 0 none, 1 open, 2 close, 3 pin
        int pressed;   // which button the mouse went down on
        bool viewCapture;
        Point dragFrom; bool dragArmed;   // a press on the preview body that may turn into dragging the file out
        Rectangle rcGrab;   // the file's icon and name in the header: a handle for dragging the file out
        string toast; readonly Timer toastTimer = new Timer();
        bool rotating;
        bool pinned;     // stays open when you switch to another app
        bool anywhere;   // opened with the clipboard hotkey, not from an Explorer selection
        bool sizing;     // the user is dragging an edge
        Size sizeAtStart;

        // Window animation. The laid-out position is 'target'; while opening, the window sits a little below it.
        readonly Stopwatch animClock = new Stopwatch();
        Rectangle target;
        bool opening, closing;

        public PreviewForm(KeyHook hook)
        {
            this.hook = hook;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false; MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            showTimer.Interval = ShowDelayMs; showTimer.Tick += delegate { showTimer.Stop(); ShowPlaceholder(); };
            graceTimer.Interval = GraceMs; graceTimer.Tick += delegate { graceTimer.Stop(); ShowInfo(pendingMeta, true); };
            stallTimer.Interval = StallMs; stallTimer.Tick += delegate { stallTimer.Stop(); StopLoadingHint(); };
            pollTimer.Interval = PollMs; pollTimer.Tick += delegate { Follow(); };
            nudgeTimer.Interval = 45; nudgeTimer.Tick += delegate { nudgeTimer.Stop(); Follow(); };
            fadeTimer.Interval = 10; fadeTimer.Tick += delegate { Animate(); };
            toastTimer.Interval = 1400; toastTimer.Tick += delegate { toastTimer.Stop(); toast = null; Invalidate(); };

            IntPtr h = Handle;   // create the handle now so background threads can post to us
            int round = 2;
            Native.DwmSetWindowAttribute(h, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref round, 4);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                cp.ClassStyle |= Native.CS_DROPSHADOW;
                return cp;
            }
        }

        // ---------------------------------------------------------------- session

        public bool IsOpen { get { return active; } }

        /// <summary>Opened by the clipboard hotkey, over whatever app is in front. It stays until Esc, the hotkey or close.</summary>
        public void OpenAnywhere(string path, IntPtr foreground)
        {
            Open(path, foreground);
            anywhere = true;
            if (hook != null) hook.AnywhereMode = true;
        }

        public void Open(string path, IntPtr explorer)
        {
            anywhere = false;
            if (hook != null) hook.AnywhereMode = false;
            IntPtr mon = Native.MonitorFromWindow(explorer, 2);
            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.MONITORINFO));
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (Native.GetMonitorInfo(mon, ref mi))
                wa = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
            uint dx, dy;
            float s = Native.GetDpiForMonitor(mon, 0, out dx, out dy) == 0 ? dx / 96f : 1f;
            OpenAt(path, wa, s);
        }

        public void OpenAt(string path, Rectangle area, float dpiScale)
        {
            bool dark = ForceDark ?? Theme.SystemDark();
            if (T == null || T.Dark != dark || T.Scale != dpiScale || T.TextScale != Settings.TextScale)
            {
                if (T != null) T.Dispose();
                T = new Theme(dark, dpiScale);
                int border = ColorTranslator.ToWin32(T.Line);
                Native.DwmSetWindowAttribute(Handle, 34 /*DWMWA_BORDER_COLOR*/, ref border, 4);
                int darkFrame = dark ? 1 : 0;   // lets DWM draw a shadow and border that suit the theme
                Native.DwmSetWindowAttribute(Handle, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref darkFrame, 4);
            }
            if (closing) FinishClose(false);   // reopened mid-fade: this is the same session carrying on
            workArea = area; scale = dpiScale;
            active = true;
            if (hook != null) { hook.PreviewHwnd = Handle; hook.PreviewVisible = true; }
            if (!SnapshotMode) pollTimer.Start();
            LoadPath(path);
        }

        public void ClosePreview()
        {
            if (!active) return;
            active = false;
            gen++;
            if (req != null) req.Cancelled = true;
            showTimer.Stop(); graceTimer.Stop(); stallTimer.Stop(); pollTimer.Stop(); nudgeTimer.Stop(); fadeTimer.Stop();
            if (hook != null) { hook.PreviewVisible = false; hook.RotatableShowing = false; hook.AnywhereMode = false; }
            pinned = false; anywhere = false;
            currentPath = null;
            dragArmed = false;
            toastTimer.Stop(); toast = null;
            hot = 0; pressed = 0;
            if (viewCapture) { viewCapture = false; Capture = false; }
            opening = false;
            if (Visible && !SnapshotMode && view != null)
            {
                // Fade out; the view stays on screen until the fade ends. A new preview cuts the fade short.
                closing = true;
                animClock.Restart();
                fadeTimer.Start();
                return;
            }
            FinishClose(true);
        }

        void FinishClose(bool notify)
        {
            closing = false;
            fadeTimer.Stop();
            Hide();
            Opacity = 1;
            SetView(null);
            DisposeMeta(ref pendingMeta, null);
            if (notify && PreviewClosed != null) PreviewClosed();
        }

        /// <summary>Called (via the hook) when a key that could move Explorer's selection was pressed.</summary>
        public void Nudge()
        {
            if (!active) return;
            nudgeTimer.Stop(); nudgeTimer.Start();
        }

        /// <summary>Keep the preview on whatever Explorer has selected; close when Explorer is left.</summary>
        void Follow()
        {
            if (!active || anywhere) return;
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == Handle || fg == IntPtr.Zero) return;
            if (!KeyHook.IsExplorerWindow(fg)) { if (!pinned) ClosePreview(); return; }
            string p = ExplorerSelection.GetSelectedPath(fg);
            if (p != null && !string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase)) LoadPath(p);
        }

        void LoadPath(string path)
        {
            currentPath = path;
            gen++;
            if (req != null) req.Cancelled = true;
            graceTimer.Stop(); stallTimer.Stop();
            Settled = false;

            int chromeH = T.S(44) + T.S(30);
            req = new LoadRequest();
            req.Gen = gen; req.Path = path; req.Scale = scale; req.Host = this;
            req.MaxContent = new Size((int)(workArea.Width * 0.80), (int)(workArea.Height * 0.86) - chromeH);
            if (!Visible) { showTimer.Stop(); showTimer.Start(); }
            Loader.Start(req);
        }

        // ---------------------------------------------------------------- results from the loader

        public void Post(LoadRequest r, Action a)
        {
            try { BeginInvoke((MethodInvoker)delegate { if (r.Gen == gen && active) a(); }); }
            catch { }
        }

        public void PostContent(LoadRequest r, View v, FileMeta m)
        {
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (r.Gen == gen && active) OnContent(v, m);
                    else if (v != null) v.Dispose();
                });
            }
            catch { if (v != null) v.Dispose(); }
        }

        public void InvalidateFromAnyThread()
        {
            try { BeginInvoke((MethodInvoker)delegate { Invalidate(); }); } catch { }
        }

        public void OnMeta(FileMeta m, bool expectsContent)
        {
            DisposeMeta(ref pendingMeta, m);
            pendingMeta = m;
            if (!expectsContent) { ShowInfo(m, false); return; }
            // Rich content usually lands within a few milliseconds. Only fall back to the info card if it does not.
            graceTimer.Start();
            stallTimer.Start();
        }

        void OnContent(View v, FileMeta m)
        {
            graceTimer.Stop(); stallTimer.Stop();
            if (v != null) { SetView(v); return; }
            ShowInfo(m, false);
        }

        public void OnMetaChanged(FileMeta m)
        {
            if (view == null || view.Meta != m) return;
            if (view is InfoView) Relayout();
            Invalidate();
        }

        public void OnDone() { Settled = true; }

        void ShowPlaceholder()
        {
            if (!active || Visible || currentPath == null) return;
            FileMeta m = new FileMeta();
            m.Path = currentPath; m.Name = System.IO.Path.GetFileName(currentPath); m.Exists = true; m.TypeName = "";
            InfoView iv = new InfoView(m);
            iv.Loading = true;
            SetView(iv);
        }

        void ShowInfo(FileMeta m, bool loading)
        {
            if (m == null) return;
            InfoView iv = view as InfoView;
            if (iv != null && iv.Meta == m) { iv.Loading = loading; Relayout(); Invalidate(); return; }
            iv = new InfoView(m);
            iv.Loading = loading;
            SetView(iv);
        }

        void StopLoadingHint()
        {
            InfoView iv = view as InfoView;
            if (iv != null && iv.Loading) { iv.Loading = false; Relayout(); Invalidate(); }
        }

        void SetView(View v)
        {
            View old = view;
            view = v;
            viewCapture = false;
            if (old != null)
            {
                FileMeta om = old.Meta;
                old.Dispose();
                if (om != pendingMeta && (v == null || om != v.Meta)) om.Dispose();
            }
            if (hook != null) hook.RotatableShowing = v is ImageView && ImageRotate.CanRotate(v.Meta);
            if (v == null) return;
            showTimer.Stop();
            v.Host = this;
            v.Attach();
            Relayout();
            Present();
            Invalidate();
        }

        void DisposeMeta(ref FileMeta m, FileMeta replacement)
        {
            if (m != null && m != replacement && (view == null || view.Meta != m)) m.Dispose();
            m = null;
        }

        // ---------------------------------------------------------------- window

        int HeaderH { get { return T.S(44); } }
        int FooterH { get { return view != null && !view.FullBleed ? T.S(30) : 0; } }

        void Relayout()
        {
            if (view == null || sizing) return;
            Size max = req != null ? req.MaxContent : new Size(workArea.Width / 2, workArea.Height / 2);
            Size c = view.Preferred(max);
            int w = c.Width, h = view.FullBleed ? c.Height : c.Height + HeaderH + FooterH;
            if (Settings.PreviewWidth > 0 && Settings.PreviewHeight > 0 && !SnapshotMode)
            {
                w = T.S(Settings.PreviewWidth); h = T.S(Settings.PreviewHeight);   // a size the user chose by dragging an edge
            }
            w = Math.Min(w, workArea.Width - T.S(40)); h = Math.Min(h, workArea.Height - T.S(40));
            Rectangle b = new Rectangle(workArea.Left + (workArea.Width - w) / 2, workArea.Top + (workArea.Height - h) / 2, w, h);
            if (SnapshotMode) b.Location = new Point(-32000, -32000);
            target = b;
            if (opening) b.Offset(0, RiseOffset());
            if (Bounds != b) Bounds = b;
        }

        void Present()
        {
            if (Visible) { BringToTop(false); return; }
            if (SnapshotMode) { BringToTop(true); return; }
            Opacity = 0;
            opening = true;
            animClock.Restart();
            Bounds = new Rectangle(target.X, target.Y + RiseOffset(), target.Width, target.Height);
            BringToTop(true);
            fadeTimer.Start();
        }

        double OpenProgress { get { return Theme.EaseOut(animClock.ElapsedMilliseconds / (double)OpenAnimMs); } }

        int RiseOffset() { return (int)Math.Round(T.S(10) * (1 - OpenProgress)); }

        /// <summary>
        /// Puts the window above everything else without taking focus. The always-on-top flag given at
        /// creation is not enough: Windows can drop it later, and a window that never activates then
        /// sinks to the bottom of the stack and opens behind everything. So it is re-asserted on every show.
        /// </summary>
        void BringToTop(bool show)
        {
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | (show ? Native.SWP_SHOWWINDOW : 0));
        }

        /// <summary>One frame of the open or close animation.</summary>
        void Animate()
        {
            if (closing)
            {
                double t = animClock.ElapsedMilliseconds / (double)CloseAnimMs;
                if (t >= 1) FinishClose(true);
                else Opacity = 1 - t * t;   // ease in: lingers a moment, then drops away
                return;
            }
            if (!opening) { fadeTimer.Stop(); return; }
            double e = OpenProgress;
            Point p = new Point(target.X, target.Y + RiseOffset());
            if (Location != p) Location = p;
            if (e >= 1)
            {
                opening = false;
                Opacity = 1;
                fadeTimer.Stop();
                BringToTop(false);   // leaving layered mode rewrites window styles
            }
            else Opacity = Math.Max(0.01, e);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case Native.WM_MOUSEACTIVATE:
                    m.Result = new IntPtr(Native.MA_NOACTIVATE);
                    return;
                case Native.WM_NCLBUTTONDBLCLK:
                    // Double-clicking the title bar goes back to sizing each preview to fit its file.
                    if (Settings.PreviewWidth > 0)
                    {
                        Settings.PreviewWidth = Settings.PreviewHeight = 0;
                        Settings.Save();
                        Relayout();
                        Toast("Size fits each file again");
                    }
                    return;
                case 0x0231: /*WM_ENTERSIZEMOVE*/
                    sizing = true; sizeAtStart = Size;
                    break;
                case 0x0232: /*WM_EXITSIZEMOVE*/
                    sizing = false;
                    if (Size != sizeAtStart && T != null)
                    {
                        // Remember the size, in device-independent pixels, for every preview from now on.
                        Settings.PreviewWidth = (int)Math.Round(Width / T.Scale);
                        Settings.PreviewHeight = (int)Math.Round(Height / T.Scale);
                        Settings.Save();
                        Rectangle b = Bounds;
                        target = b;
                    }
                    break;
                case Native.WM_NCHITTEST:
                    if (T != null)
                    {
                        long l = m.LParam.ToInt64();
                        Point p = PointToClient(new Point((short)(l & 0xFFFF), (short)((l >> 16) & 0xFFFF)));
                        int edge = SizingEdge(p);
                        if (edge != 0 && !SnapshotMode) { m.Result = new IntPtr(edge); return; }
                        if (p.Y < HeaderH && !rcOpen.Contains(p) && !rcClose.Contains(p) && !rcPin.Contains(p) && !rcGrab.Contains(p)) { m.Result = new IntPtr(Native.HTCAPTION); return; }
                    }
                    break;
            }
            base.WndProc(ref m);
        }

        /// <summary>The resize hit-test code for a point near the window's edge, or 0.</summary>
        int SizingEdge(Point p)
        {
            int b = T.S(6), w = ClientSize.Width, h = ClientSize.Height;
            bool l = p.X < b, r = p.X >= w - b, t = p.Y < b, d = p.Y >= h - b;
            if (t && l) return 13; if (t && r) return 14; if (d && l) return 16; if (d && r) return 17;   // corners
            if (l) return 10; if (r) return 11; if (t) return 12; if (d) return 15;
            return 0;
        }

        // ---------------------------------------------------------------- painting

        const TextFormatFlags Plain = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        const string OpenGlyph = "", CloseGlyph = "";

        /// <summary>Types where "Open" means "run this program", so the button says so. (Scripts keep "Open with Windows Script Host", which already says it.)</summary>
        static readonly System.Collections.Generic.HashSet<string> RunsCode = new System.Collections.Generic.HashSet<string>(
            "exe com scr cpl msi msp bat cmd hta pif appref-ms".Split(' '), StringComparer.OrdinalIgnoreCase);

        string OpenLabel
        {
            get
            {
                FileMeta m = view.Meta;
                if (!m.IsDir && RunsCode.Contains(System.IO.Path.GetExtension(m.Path).TrimStart('.'))) return "Run";
                return m.IsDir || string.IsNullOrEmpty(m.OpenWith) ? "Open" : "Open with " + m.OpenWith;
            }
        }

        void LayoutChrome()
        {
            int bh = T.S(30), top = (HeaderH - bh) / 2;
            rcClose = new Rectangle(ClientSize.Width - T.S(8) - T.S(36), top, T.S(36), bh);
            rcPin = anywhere ? Rectangle.Empty : new Rectangle(rcClose.Left - T.S(2) - T.S(36), top, T.S(36), bh);
            int left = rcPin.IsEmpty ? rcClose.Left : rcPin.Left;
            if (!view.Meta.Exists || view.Meta.Icon == null && view.Meta.TypeName == "") { rcOpen = Rectangle.Empty; return; }
            int tw = TextRenderer.MeasureText(OpenLabel, T.Label, Size.Empty, Plain).Width;
            int bw = Math.Min(tw + T.S(14) + T.S(8) + T.S(11) + T.S(14), ClientSize.Width / 2);
            rcOpen = new Rectangle(left - T.S(4) - bw, top, bw, bh);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (T == null) return;
            g.Clear(T.Bg);
            if (view == null) return;
            LayoutChrome();

            Rectangle client = ClientRectangle;
            int hh = HeaderH, fh = FooterH;
            bool bleed = view.FullBleed;
            Rectangle content = bleed ? client : new Rectangle(0, hh, client.Width, client.Height - hh - fh);
            view.Paint(g, content);

            rcGrab = Rectangle.Empty;
            if (!bleed)
            {
                using (SolidBrush chrome = new SolidBrush(T.Chrome))
                using (Pen line = new Pen(T.Line))
                {
                    g.FillRectangle(chrome, 0, 0, client.Width, hh);
                    g.DrawLine(line, 0, hh - 1, client.Width, hh - 1);
                    g.FillRectangle(chrome, 0, client.Height - fh, client.Width, fh);
                    g.DrawLine(line, 0, client.Height - fh, client.Width, client.Height - fh);
                }

                int x = T.S(14);
                if (view.Meta.Icon != null)
                {
                    int isz = T.S(20);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(view.Meta.Icon, new Rectangle(x, (hh - isz) / 2, isz, isz));
                    g.InterpolationMode = InterpolationMode.Default;
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    x += isz + T.S(10);
                }
                int titleRight = (!rcOpen.IsEmpty ? rcOpen.Left : !rcPin.IsEmpty ? rcPin.Left : rcClose.Left) - T.S(12);
                int nameW = TextRenderer.MeasureText(view.Meta.Name ?? "", T.Title, Size.Empty, Plain).Width;
                rcGrab = view.Meta.Exists ? Rectangle.FromLTRB(T.S(6), T.S(4), Math.Min(titleRight, x + nameW) + T.S(6), hh - T.S(4)) : Rectangle.Empty;
                TextRenderer.DrawText(g, view.Meta.Name ?? "", T.Title, new Rectangle(x, 0, titleRight - x, hh - 1), T.Text,
                    Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

                Rectangle fr = new Rectangle(T.S(14), client.Height - fh + 1, client.Width - T.S(28), fh - 1);
                string right = view.StatusRight ?? "";
                int rw = right.Length == 0 ? 0 : TextRenderer.MeasureText(right, T.Small, Size.Empty, Plain).Width;
                if (rw > 0)
                    TextRenderer.DrawText(g, right, T.Small, fr, T.Text2, Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(g, view.StatusLeft ?? "", T.Small, new Rectangle(fr.X, fr.Y, fr.Width - rw - T.S(16), fr.Height), T.Text2,
                    Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }

            if (!rcOpen.IsEmpty) PaintOpenButton(g);
            PaintPinButton(g);
            PaintCloseButton(g);
            if (toast != null) PaintToast(g);
        }

        /// <summary>A short confirmation ("Path copied") floating near the bottom edge.</summary>
        void PaintToast(Graphics g)
        {
            Size ts = TextRenderer.MeasureText(toast, T.Label, Size.Empty, Plain);
            int w = ts.Width + T.S(28), h = T.S(32);
            Rectangle r = new Rectangle((ClientSize.Width - w) / 2, ClientSize.Height - FooterH - h - T.S(14), w, h);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Theme.RoundRect(r, h / 2))
            using (SolidBrush b = new SolidBrush(T.Chrome))
            using (Pen pen = new Pen(T.Line))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
            g.SmoothingMode = SmoothingMode.Default;
            TextRenderer.DrawText(g, toast, T.Label, r, T.Text,
                Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine);
        }

        void Toast(string text)
        {
            toast = text;
            toastTimer.Stop(); toastTimer.Start();
            Invalidate();
        }

        /// <summary>A Windows 11 style standard button: a subtly raised fill with a hairline edge, darker when pressed.</summary>
        void PaintOpenButton(Graphics g)
        {
            Rectangle br = new Rectangle(rcOpen.X, rcOpen.Y, rcOpen.Width - 1, rcOpen.Height - 1);
            bool down = pressed == 1 && hot == 1;
            Color fill = down ? T.Pressed : hot == 1 ? T.Hover : T.Control;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Theme.RoundRect(br, T.S(4)))
            using (SolidBrush b = new SolidBrush(fill))
            using (Pen pen = new Pen(T.Line))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
            g.SmoothingMode = SmoothingMode.Default;

            Color ink = down ? T.Text2 : T.Text;
            int gx = rcOpen.X + T.S(12), gw = T.S(14);
            TextRenderer.DrawText(g, OpenGlyph, T.GlyphSmall, new Rectangle(gx, rcOpen.Y, gw, rcOpen.Height), down ? T.Text3 : T.Text2,
                Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine);
            int lx = gx + gw + T.S(8);
            TextRenderer.DrawText(g, OpenLabel, T.Label, new Rectangle(lx, rcOpen.Y, rcOpen.Right - T.S(12) - lx, rcOpen.Height), ink,
                Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        /// <summary>The pin: keeps the preview open when you switch to another app. Filled while pinned.</summary>
        void PaintPinButton(Graphics g)
        {
            if (rcPin.IsEmpty) return;
            if (hot == 3 || pinned)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = Theme.RoundRect(rcPin, T.S(4)))
                using (SolidBrush fill = new SolidBrush(pressed == 3 ? T.Pressed : T.Hover))
                    g.FillPath(fill, p);
                g.SmoothingMode = SmoothingMode.Default;
            }
            TextRenderer.DrawText(g, pinned ? "\uE841" : "\uE718", T.Glyph, rcPin, pinned ? T.Accent : hot == 3 ? T.Text : T.Text2,
                Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine);
        }

        void PaintCloseButton(Graphics g)
        {
            if (hot == 2)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = Theme.RoundRect(rcClose, T.S(4)))
                using (SolidBrush fill = new SolidBrush(pressed == 2 ? T.Pressed : T.Hover))
                    g.FillPath(fill, p);
                g.SmoothingMode = SmoothingMode.Default;
            }
            TextRenderer.DrawText(g, CloseGlyph, T.Glyph, rcClose, hot == 2 ? T.Text : T.Text2,
                Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine);
        }

        // ---------------------------------------------------------------- mouse

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (view == null || !active) return;
            int h = HitButton(e.Location);
            if (h != hot) { hot = h; Invalidate(); }
            if (viewCapture) view.MouseMove(e.Location);
            else if (dragArmed && (e.Button & MouseButtons.Left) != 0)
            {
                Size ds = SystemInformation.DragSize;
                if (Math.Abs(e.X - dragFrom.X) > ds.Width / 2 || Math.Abs(e.Y - dragFrom.Y) > ds.Height / 2) DragOut();
            }
            else if (pressed == 0) view.Hover(e.Location);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hot != 0) { hot = 0; Invalidate(); }
            if (view != null && !viewCapture) view.Hover(new Point(-1, -1));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (view == null || !active || e.Button != MouseButtons.Left) return;
            int h = HitButton(e.Location);
            if (h != 0) { pressed = h; hot = h; Capture = true; Invalidate(); return; }
            if (view.MouseDown(e.Location)) { viewCapture = true; Capture = true; return; }
            if (currentPath != null && view.Meta.Exists) { dragArmed = true; dragFrom = e.Location; }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            dragArmed = false;
            if (pressed != 0)
            {
                // Like any button, it acts on release, and only if the pointer is still over it.
                int p = pressed;
                pressed = 0;
                Capture = false;
                Invalidate();
                if (!active) return;
                if (p == 1 && rcOpen.Contains(e.Location)) OpenFile();
                else if (p == 2 && rcClose.Contains(e.Location)) ClosePreview();
                else if (p == 3 && rcPin.Contains(e.Location))
                {
                    pinned = !pinned;
                    Toast(pinned ? "Pinned: stays open in other apps" : "Unpinned");
                }
                return;
            }
            if (viewCapture) { viewCapture = false; Capture = false; if (view != null) view.MouseUp(); }
        }

        int HitButton(Point p)
        {
            return rcOpen.Contains(p) ? 1 : rcClose.Contains(p) ? 2 : rcPin.Contains(p) ? 3 : 0;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (view != null && active) view.Wheel(e.Delta, (ModifierKeys & Keys.Shift) != 0);
        }

        /// <summary>
        /// Drags the previewed file out, exactly as if it were dragged from Explorer: the shell supplies the data and
        /// the drag picture, so mail, chat, browsers and folders all accept it. Copy (or a shortcut) only, never a
        /// move: dropping a preview somewhere should not take the file away from where it is. The window stays
        /// non-activating throughout, so Explorer keeps the keyboard.
        /// </summary>
        void DragOut()
        {
            dragArmed = false;
            string p = currentPath;
            if (p == null) return;
            Capture = false;
            try
            {
                Application.OleRequired();
                Native.ShellDragFile(Handle, p, Native.DROPEFFECT_COPY | Native.DROPEFFECT_LINK);
            }
            catch { }
        }

        /// <summary>Ctrl+Enter: the Windows "Open with" chooser for the previewed file.</summary>
        public void OpenWith()
        {
            if (!active || currentPath == null) return;
            string p = currentPath;
            bool dir = view != null && view.Meta.IsDir;
            IntPtr owner = Native.GetForegroundWindow();
            ClosePreview();
            if (dir)
            {
                // Explorer's own Ctrl+Enter on a folder: open it in a new window.
                try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + p + "\"") { UseShellExecute = true }); } catch { }
                return;
            }
            // The chooser is modal; give it its own thread so the preview window never stalls behind it.
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                try
                {
                    Native.OPENASINFO oi = new Native.OPENASINFO();
                    oi.pcszFile = p;
                    oi.oaifInFlags = Native.OAIF_ALLOW_REGISTRATION | Native.OAIF_REGISTER_EXT | Native.OAIF_EXEC;
                    Native.SHOpenWithDialog(owner, ref oi);
                }
                catch { }
            });
            t.SetApartmentState(System.Threading.ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        /// <summary>Ctrl+Shift+C: the full path, in quotes, as Explorer's "Copy as path" gives it.</summary>
        public void CopyPath()
        {
            if (!active || currentPath == null) return;
            if (SetClipboard("\"" + currentPath + "\"")) Toast("Path copied");
        }

        /// <summary>Ctrl+Alt+C: the text shown in a text preview.</summary>
        public void CopyText()
        {
            if (!active) return;
            TextView tv = view as TextView;
            if (tv == null) { Toast("No text to copy in this preview"); return; }
            if (SetClipboard(tv.AllText())) Toast(tv.Partial ? "Copied the text shown (the start of the file)" : "Text copied");
        }

        static bool SetClipboard(string text)
        {
            // The clipboard can be briefly held by another program; try a few times rather than fail.
            for (int i = 0; i < 4; i++)
            {
                try { Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true); return true; }
                catch (System.Runtime.InteropServices.ExternalException) { System.Threading.Thread.Sleep(40); }
            }
            return false;
        }

        /// <summary>R / Shift+R: turn the previewed picture a quarter turn, then show it again.</summary>
        public void Rotate(bool clockwise)
        {
            if (!active || rotating || currentPath == null || !(view is ImageView) || !ImageRotate.CanRotate(view.Meta)) return;
            string p = currentPath;
            rotating = true;
            System.Threading.Thread t = new System.Threading.Thread(delegate()
            {
                string error = null;
                try { ImageRotate.Rotate(p, clockwise); }
                catch (Exception ex)
                {
                    Exception inner = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                    error = inner is IOException || inner is UnauthorizedAccessException ? inner.Message : "Windows could not rotate this picture.";
                }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        rotating = false;
                        if (!active || !string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase)) return;
                        if (error != null) { Toast("Not rotated: " + error); return; }
                        LoadPath(p);
                        Toast(clockwise ? "Rotated right" : "Rotated left");
                    });
                }
                catch { rotating = false; }
            });
            t.SetApartmentState(System.Threading.ApartmentState.MTA);
            t.IsBackground = true;
            t.Start();
        }

        void OpenFile()
        {
            string p = currentPath;
            ClosePreview();
            try { if (p != null) Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
            catch { }
        }
    }
}
