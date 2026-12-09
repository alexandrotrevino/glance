using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Glance
{
    /// <summary>One way of showing a file. Views are plain painters, not controls: the window stays a single surface.</summary>
    abstract class View : IDisposable
    {
        public PreviewForm Host;
        public readonly FileMeta Meta;

        protected View(FileMeta meta) { Meta = meta; }
        protected Theme T { get { return Host.T; } }

        public virtual bool FullBleed { get { return false; } }
        public virtual string StatusLeft { get { return Meta.Summary(); } }
        public virtual string StatusRight { get { return ""; } }

        /// <summary>Called once, on the UI thread, when the view is put on screen.</summary>
        public virtual void Attach() { }
        public abstract Size Preferred(Size max);
        public abstract void Paint(Graphics g, Rectangle r);
        public virtual void Wheel(int delta, bool horizontal) { }
        public virtual bool MouseDown(Point p) { return false; }
        public virtual void MouseMove(Point p) { }
        public virtual void MouseUp() { }
        public virtual void Dispose() { }

        protected const TextFormatFlags Plain = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
    }

    /// <summary>Vertical scrolling with a slim, draggable indicator.</summary>
    abstract class ScrollView : View
    {
        protected int ScrollY, ContentH;
        protected Rectangle Viewport;
        bool dragging; int dragOffset;

        protected ScrollView(FileMeta meta) : base(meta) { }

        protected abstract int WheelStep { get; }
        protected int MaxScroll { get { return Math.Max(0, ContentH - Viewport.Height); } }
        protected void Clamp() { ScrollY = Math.Max(0, Math.Min(MaxScroll, ScrollY)); }

        Rectangle Thumb()
        {
            if (ContentH <= Viewport.Height || Viewport.Height <= 0) return Rectangle.Empty;
            int track = Viewport.Height - T.S(8);
            int th = (int)Math.Max(T.S(32), (long)track * Viewport.Height / ContentH);
            int ty = Viewport.Top + T.S(4) + (int)((long)(track - th) * ScrollY / Math.Max(1, MaxScroll));
            return new Rectangle(Viewport.Right - T.S(10), ty, T.S(6), th);
        }

        protected void PaintThumb(Graphics g)
        {
            Rectangle t = Thumb();
            if (t.IsEmpty) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Theme.RoundRect(t, t.Width / 2))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(dragging ? 230 : 150, T.Thumb)))
                g.FillPath(b, p);
            g.SmoothingMode = SmoothingMode.Default;
        }

        public override void Wheel(int delta, bool horizontal)
        {
            ScrollY -= delta * WheelStep / 120;
            Clamp();
            Host.Invalidate();
        }

        public override bool MouseDown(Point p)
        {
            Rectangle t = Thumb();
            if (t.IsEmpty || p.X < Viewport.Right - T.S(18) || !Viewport.Contains(p)) return false;
            dragOffset = t.Contains(new Point(t.X, p.Y)) ? p.Y - t.Top : t.Height / 2;
            dragging = true;
            MouseMove(p);
            return true;
        }

        public override void MouseMove(Point p)
        {
            if (!dragging) return;
            Rectangle t = Thumb();
            int range = Viewport.Height - T.S(8) - t.Height;
            if (range <= 0) return;
            ScrollY = (int)((long)(p.Y - dragOffset - Viewport.Top - T.S(4)) * MaxScroll / range);
            Clamp();
            Host.Invalidate();
        }

        public override void MouseUp() { if (dragging) { dragging = false; Host.Invalidate(); } }
    }

    /// <summary>The default card: a large icon and the facts worth knowing, for anything without a visual preview.</summary>
    sealed class InfoView : View
    {
        public bool Loading;

        public InfoView(FileMeta meta) : base(meta) { }

        public override bool FullBleed { get { return true; } }

        const TextFormatFlags NameFlags = Plain | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis;

        int Pad { get { return T.S(36); } }
        int IconSize { get { return T.S(148); } }
        int Width { get { return T.S(680); } }
        int ColX { get { return Pad + IconSize + T.S(34); } }
        int ColW { get { return Width - ColX - Pad; } }
        int RowH { get { return T.S(25); } }

        int NameHeight()
        {
            int oneLine = TextRenderer.MeasureText("Ag", T.Name, Size.Empty, Plain).Height;
            int h = TextRenderer.MeasureText(Meta.Name ?? "", T.Name, new Size(ColW, 10000), NameFlags).Height;
            return Math.Max(oneLine, Math.Min(h, oneLine * 2));
        }

        int TextBlockHeight(int rows)
        {
            int h = NameHeight() + T.S(6) + T.S(20) + T.S(18) + rows * RowH;
            if (Meta.IsDrive && Meta.DriveTotal > 0) h += T.S(22);
            if (Loading) h += T.S(26);
            return h;
        }

        public override Size Preferred(Size max)
        {
            int h = Math.Max(IconSize, TextBlockHeight(Meta.Rows().Count)) + T.S(52) + T.S(40);
            return new Size(Width, Math.Max(T.S(300), h));
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            List<KeyValuePair<string, string>> rows = Meta.Rows();
            int blockH = TextBlockHeight(rows.Count);
            int top = r.Top + T.S(52), avail = r.Height - T.S(52) - T.S(40);

            // icon
            Rectangle ir = new Rectangle(r.Left + Pad, top + Math.Max(0, (avail - IconSize) / 2), IconSize, IconSize);
            if (Meta.Icon != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(Meta.Icon, ir);
                g.InterpolationMode = InterpolationMode.Default;
                g.PixelOffsetMode = PixelOffsetMode.Default;
            }

            int x = r.Left + ColX, y = top + Math.Max(0, (avail - blockH) / 2);
            int nameH = NameHeight();
            TextRenderer.DrawText(g, Meta.Name ?? "", T.Name, new Rectangle(x, y, ColW, nameH), T.Text, NameFlags);
            y += nameH + T.S(6);
            TextRenderer.DrawText(g, Meta.TypeName ?? "", T.Body, new Rectangle(x, y, ColW, T.S(20)), T.Text2, Plain | TextFormatFlags.EndEllipsis);
            y += T.S(20) + T.S(9);
            using (Pen pen = new Pen(T.Line)) g.DrawLine(pen, x, y, x + ColW, y);
            y += T.S(9);

            int labelW = T.S(92);
            foreach (KeyValuePair<string, string> row in rows)
            {
                TextRenderer.DrawText(g, row.Key, T.Body, new Rectangle(x, y, labelW, RowH), T.Text2, Plain | TextFormatFlags.VerticalCenter);
                TextFormatFlags vf = Plain | TextFormatFlags.VerticalCenter | (row.Key == "Where" ? TextFormatFlags.PathEllipsis : TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, row.Value, T.Body, new Rectangle(x + labelW, y, ColW - labelW, RowH), T.Text, vf);
                y += RowH;
            }

            if (Meta.IsDrive && Meta.DriveTotal > 0)
            {
                Rectangle bar = new Rectangle(x, y + T.S(10), ColW, T.S(6));
                double used = 1.0 - (double)Meta.DriveFree / Meta.DriveTotal;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = Theme.RoundRect(bar, bar.Height / 2)) using (SolidBrush b = new SolidBrush(T.Track)) g.FillPath(b, p);
                Rectangle fill = new Rectangle(bar.X, bar.Y, Math.Max(bar.Height, (int)(bar.Width * used)), bar.Height);
                using (GraphicsPath p = Theme.RoundRect(fill, fill.Height / 2))
                using (SolidBrush b = new SolidBrush(used > 0.9 ? Color.FromArgb(232, 72, 60) : T.Accent)) g.FillPath(b, p);
                g.SmoothingMode = SmoothingMode.Default;
                y += T.S(22);
            }

            if (Loading)
                TextRenderer.DrawText(g, "Loading preview…", T.Small, new Rectangle(x, y + T.S(6), ColW, T.S(20)), T.Text3, Plain);
        }
    }

    /// <summary>A picture: photos, video frames, album art, anything the shell can thumbnail.</summary>
    sealed class ImageView : View
    {
        Bitmap bmp;
        /// <summary>Draw a checkerboard behind the picture, so transparent artwork (SVG) stays visible in either theme.</summary>
        public bool Checkerboard;

        public ImageView(FileMeta meta, Bitmap b) : base(meta) { bmp = b; }

        public override Size Preferred(Size max)
        {
            // The shell may hand back something larger than the box we asked for; size the window to the fitted image.
            double k = Math.Min(1.0, Math.Min((double)max.Width / bmp.Width, (double)max.Height / bmp.Height));
            int w = (int)Math.Round(bmp.Width * k), h = (int)Math.Round(bmp.Height * k);
            return new Size(Math.Min(max.Width, Math.Max(w, T.S(440))), Math.Min(max.Height, Math.Max(h, T.S(300))));
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            if (bmp == null) return;
            double k = Math.Min(1.0, Math.Min((double)r.Width / bmp.Width, (double)r.Height / bmp.Height));
            int w = Math.Max(1, (int)Math.Round(bmp.Width * k)), h = Math.Max(1, (int)Math.Round(bmp.Height * k));
            Rectangle d = new Rectangle(r.Left + (r.Width - w) / 2, r.Top + (r.Height - h) / 2, w, h);
            if (Checkerboard) PaintChecker(g, d);
            if (k < 1.0) g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(bmp, d);
            g.InterpolationMode = InterpolationMode.Default;
        }

        void PaintChecker(Graphics g, Rectangle d)
        {
            int cell = T.S(8);
            Color a = T.Dark ? Color.FromArgb(44, 44, 48) : Color.White, b = T.Dark ? Color.FromArgb(56, 56, 61) : Color.FromArgb(236, 236, 240);
            using (SolidBrush ba = new SolidBrush(a)) g.FillRectangle(ba, d);
            using (SolidBrush bb = new SolidBrush(b))
                for (int y = d.Top; y < d.Bottom; y += cell)
                    for (int x = d.Left + (((y - d.Top) / cell) % 2) * cell; x < d.Right; x += cell * 2)
                        g.FillRectangle(bb, x, y, Math.Min(cell, d.Right - x), Math.Min(cell, d.Bottom - y));
        }

        public override void Dispose() { if (bmp != null) { bmp.Dispose(); bmp = null; } }
    }

    /// <summary>Monospaced text with line numbers. Only the visible lines are ever drawn.</summary>
    sealed class TextView : ScrollView
    {
        readonly string[] lines;
        readonly int maxLen;
        readonly string encoding, note;
        int lineH, charW, scrollX;

        public TextView(FileMeta meta, string[] lines, int maxLen, string encoding, string note) : base(meta)
        {
            this.lines = lines; this.maxLen = maxLen; this.encoding = encoding; this.note = note;
        }

        public override string StatusLeft { get { return Meta.Summary() + "  ·  " + encoding; } }
        public override string StatusRight { get { return note; } }
        protected override int WheelStep { get { return lineH * 3; } }

        void Measure()
        {
            if (lineH > 0) return;
            Size s = TextRenderer.MeasureText("0000000000", T.Mono, Size.Empty, Plain);
            charW = Math.Max(1, s.Width / 10);
            lineH = s.Height + T.S(3);
        }

        int Gutter { get { return (lines.Length.ToString().Length + 1) * charW + T.S(22); } }

        public override Size Preferred(Size max)
        {
            Measure();
            int w = Math.Max(T.S(560), Math.Min(T.S(900), Gutter + maxLen * charW + T.S(40)));
            int h = Math.Max(T.S(260), lines.Length * lineH + T.S(24));
            return new Size(Math.Min(max.Width, w), Math.Min(max.Height, h));
        }

        public override void Wheel(int delta, bool horizontal)
        {
            if (!horizontal) { base.Wheel(delta, false); return; }
            int maxX = Math.Max(0, maxLen * charW + T.S(40) - (Viewport.Width - Gutter));
            scrollX = Math.Max(0, Math.Min(maxX, scrollX - delta * charW * 8 / 120));
            Host.Invalidate();
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            Measure();
            Viewport = r;
            int pad = T.S(12);
            ContentH = lines.Length * lineH + pad * 2;
            Clamp();

            int gutter = Gutter;
            int first = Math.Max(0, (ScrollY - pad) / lineH);
            int last = Math.Min(lines.Length - 1, (ScrollY - pad + r.Height) / lineH + 1);
            const TextFormatFlags f = Plain | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping;

            Rectangle textClip = new Rectangle(r.Left + gutter, r.Top, r.Width - gutter, r.Height);
            g.SetClip(textClip);
            for (int i = first; i <= last; i++)
            {
                if (lines[i].Length == 0) continue;
                int y = r.Top + pad + i * lineH - ScrollY;
                TextRenderer.DrawText(g, lines[i], T.Mono, new Point(r.Left + gutter - scrollX, y), T.Text, f);
            }
            g.SetClip(r);
            for (int i = first; i <= last; i++)
            {
                int y = r.Top + pad + i * lineH - ScrollY;
                Rectangle nr = new Rectangle(r.Left, y, gutter - T.S(14), lineH);
                TextRenderer.DrawText(g, (i + 1).ToString(), T.Mono, nr, T.Text3, f | TextFormatFlags.Right);
            }
            g.ResetClip();
            PaintThumb(g);
        }
    }
}
