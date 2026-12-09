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
        /// <summary>The pointer moved without a button held; (-1,-1) when it left the window.</summary>
        public virtual void Hover(Point p) { }
        public virtual void Dispose() { }

        protected const TextFormatFlags Plain = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
    }

    /// <summary>Vertical scrolling with a slim indicator that widens into a draggable bar when the pointer comes near.</summary>
    abstract class ScrollView : View
    {
        protected int ScrollY, ContentH;
        protected Rectangle Viewport;
        bool dragging, near; int dragOffset;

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
            int w = dragging || near ? T.S(8) : T.S(4);
            return new Rectangle(Viewport.Right - T.S(4) - w, ty, w, th);
        }

        protected void PaintThumb(Graphics g)
        {
            Rectangle t = Thumb();
            if (t.IsEmpty) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (dragging || near)
            {
                Rectangle track = new Rectangle(t.X, Viewport.Top + T.S(4), t.Width, Viewport.Height - T.S(8));
                using (GraphicsPath p = Theme.RoundRect(track, t.Width / 2))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(T.Dark ? 60 : 90, T.Track)))
                    g.FillPath(b, p);
            }
            using (GraphicsPath p = Theme.RoundRect(t, t.Width / 2))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(dragging ? 235 : near ? 200 : 140, T.Thumb)))
                g.FillPath(b, p);
            g.SmoothingMode = SmoothingMode.Default;
        }

        public override void Hover(Point p)
        {
            bool n = MaxScroll > 0 && Viewport.Contains(p) && p.X >= Viewport.Right - T.S(18);
            if (n != near) { near = n; Host.Invalidate(); }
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

        int Pad { get { return T.S(40); } }
        int TopPad { get { return T.S(56); } }      // clears the floating Open and close buttons
        int BottomPad { get { return T.S(44); } }
        int IconSize { get { return T.S(144); } }
        int Width { get { return T.S(680); } }
        int ColX { get { return Pad + IconSize + T.S(36); } }
        int ColW { get { return Width - ColX - Pad; } }
        int RowH { get { return T.S(26); } }
        int LabelW { get { return T.S(96); } }

        int NameHeight()
        {
            int oneLine = TextRenderer.MeasureText("Ag", T.Name, Size.Empty, Plain).Height;
            int h = TextRenderer.MeasureText(Meta.Name ?? "", T.Name, new Size(ColW, 10000), NameFlags).Height;
            return Math.Max(oneLine, Math.Min(h, oneLine * 2));
        }

        bool HasCapacity { get { return Meta.IsDrive && Meta.DriveTotal > 0; } }

        int TextBlockHeight(int rows)
        {
            int h = NameHeight() + T.S(4) + T.S(20) + T.S(14) + T.S(12) + rows * RowH;
            if (HasCapacity) h += T.S(26);
            if (Loading) h += T.S(30);
            h += EntriesHeight;
            return h;
        }

        int EntryCount { get { return Meta.Entries == null ? 0 : Meta.Entries.Count; } }
        int EntriesHeight { get { return EntryCount == 0 ? 0 : T.S(16) + RowH + EntryCount * RowH; } }

        public override Size Preferred(Size max)
        {
            int h = Math.Max(IconSize, TextBlockHeight(Meta.Rows().Count)) + TopPad + BottomPad;
            return new Size(Width, Math.Max(T.S(300), h));
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            List<KeyValuePair<string, string>> rows = Meta.Rows();
            int blockH = TextBlockHeight(rows.Count);
            int top = r.Top + TopPad, avail = r.Height - TopPad - BottomPad;

            // icon, optically centred against the text block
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
            y += nameH + T.S(4);
            TextRenderer.DrawText(g, Meta.TypeName ?? "", T.Body, new Rectangle(x, y, ColW, T.S(20)), T.Text2, Plain | TextFormatFlags.EndEllipsis);
            y += T.S(20) + T.S(14);
            using (Pen pen = new Pen(T.Line)) g.DrawLine(pen, x, y, x + ColW, y);
            y += T.S(12);

            foreach (KeyValuePair<string, string> row in rows)
            {
                TextRenderer.DrawText(g, row.Key, T.Label, new Rectangle(x, y, LabelW, RowH), T.Text3, Plain | TextFormatFlags.VerticalCenter);
                TextFormatFlags vf = Plain | TextFormatFlags.VerticalCenter | (row.Key == "Where" ? TextFormatFlags.PathEllipsis : TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, row.Value, T.Body, new Rectangle(x + LabelW, y, ColW - LabelW, RowH), T.Text, vf);
                y += RowH;
            }

            if (HasCapacity)
            {
                Rectangle bar = new Rectangle(x, y + T.S(12), ColW, T.S(6));
                double used = 1.0 - (double)Meta.DriveFree / Meta.DriveTotal;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = Theme.RoundRect(bar, bar.Height / 2)) using (SolidBrush b = new SolidBrush(T.Track)) g.FillPath(b, p);
                Rectangle fill = new Rectangle(bar.X, bar.Y, Math.Max(bar.Height, (int)(bar.Width * used)), bar.Height);
                using (GraphicsPath p = Theme.RoundRect(fill, fill.Height / 2))
                using (SolidBrush b = new SolidBrush(used > 0.9 ? T.Critical : T.Accent)) g.FillPath(b, p);
                g.SmoothingMode = SmoothingMode.Default;
                y += T.S(26);
            }

            if (EntryCount > 0)
            {
                // A peek inside: the folder's newest items, or what sits at the top of an archive.
                y += T.S(16);
                TextRenderer.DrawText(g, Meta.EntriesTitle ?? "", T.Label, new Rectangle(x, y, ColW, RowH), T.Text3,
                    Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                y += RowH;
                int gw = T.S(22);
                foreach (FileMeta.Entry en in Meta.Entries)
                {
                    TextRenderer.DrawText(g, en.IsDir ? "\uE8B7" : "\uE7C3", T.GlyphSmall, new Rectangle(x, y, gw, RowH), T.Text3,
                        Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                    string detail = en.Detail ?? "";
                    int dw = detail.Length == 0 ? 0 : Math.Min(ColW / 2, TextRenderer.MeasureText(detail, T.Small, Size.Empty, Plain).Width + T.S(2));
                    if (dw > 0)
                        TextRenderer.DrawText(g, detail, T.Small, new Rectangle(x + ColW - dw, y, dw, RowH), T.Text2,
                            Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                    TextRenderer.DrawText(g, en.Name, T.Body, new Rectangle(x + gw, y, ColW - gw - dw - T.S(12), RowH), T.Text,
                        Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                    y += RowH;
                }
            }

            if (Loading)
            {
                // a small accent dot reads as "in progress" without the noise of a spinner
                int d = T.S(6), ly = y + T.S(10);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (SolidBrush b = new SolidBrush(T.Accent)) g.FillEllipse(b, x, ly + (T.S(20) - d) / 2, d, d);
                g.SmoothingMode = SmoothingMode.Default;
                TextRenderer.DrawText(g, "Loading preview\u2026", T.Label, new Rectangle(x + d + T.S(8), ly, ColW - d - T.S(8), T.S(20)), T.Text3,
                    Plain | TextFormatFlags.VerticalCenter);
            }
        }
    }

    /// <summary>A picture: photos, video frames, album art, anything the shell can thumbnail.</summary>
    sealed class ImageView : View
    {
        Bitmap bmp;
        readonly bool translucent;

        public ImageView(FileMeta meta, Bitmap b) : base(meta) { bmp = b; translucent = HasTransparency(b); }

        /// <summary>
        /// Whether any pixel is see-through, so a transparency grid belongs behind it. Runs on the loader thread;
        /// opaque formats arrive without an alpha channel and are answered without looking at a pixel.
        /// </summary>
        static unsafe bool HasTransparency(Bitmap b)
        {
            if (b == null || !Image.IsAlphaPixelFormat(b.PixelFormat)) return false;
            System.Drawing.Imaging.BitmapData d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < d.Height; y++)
                {
                    byte* row = (byte*)d.Scan0 + (long)y * d.Stride;
                    for (int x = 0; x < d.Width; x++) if (row[x * 4 + 3] != 255) return true;
                }
                return false;
            }
            finally { b.UnlockBits(d); }
        }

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
            // Letterboxing sits on a slightly recessed backdrop so the picture's edges read clearly.
            if (d.Width < r.Width || d.Height < r.Height)
                using (SolidBrush well = new SolidBrush(T.Well)) g.FillRectangle(well, r);
            if (translucent) PaintChecker(g, d);
            if (k < 1.0) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; }
            g.DrawImage(bmp, d);
            g.InterpolationMode = InterpolationMode.Default;
            g.PixelOffsetMode = PixelOffsetMode.Default;
        }

        void PaintChecker(Graphics g, Rectangle d)
        {
            int c = T.S(8);
            using (Bitmap tile = new Bitmap(c * 2, c * 2))
            {
                using (Graphics tg = Graphics.FromImage(tile))
                using (SolidBrush a = new SolidBrush(T.Dark ? Color.FromArgb(56, 56, 56) : Color.FromArgb(255, 255, 255)))
                using (SolidBrush b = new SolidBrush(T.Dark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(232, 232, 232)))
                {
                    tg.FillRectangle(a, 0, 0, c * 2, c * 2);
                    tg.FillRectangle(b, c, 0, c, c);
                    tg.FillRectangle(b, 0, c, c, c);
                }
                using (TextureBrush tb = new TextureBrush(tile))
                {
                    tb.TranslateTransform(d.X, d.Y);
                    g.FillRectangle(tb, d);
                }
            }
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

        /// <summary>The lines as shown (tabs as spaces, very long lines cut), joined for the clipboard.</summary>
        public string AllText() { return string.Join("\r\n", lines); }
        /// <summary>True when only the start of the file was read.</summary>
        public bool Partial { get { return note != null && note.StartsWith("Showing the first"); } }

        public override string StatusLeft { get { return Meta.Summary() + "  ·  " + encoding; } }
        public override string StatusRight { get { return note; } }
        protected override int WheelStep { get { return lineH * 3; } }

        void Measure()
        {
            if (lineH > 0) return;
            Size s = TextRenderer.MeasureText("0000000000", T.Mono, Size.Empty, Plain);
            charW = Math.Max(1, s.Width / 10);
            lineH = s.Height + T.S(5);
        }

        int Gutter { get { return (lines.Length.ToString().Length + 1) * charW + T.S(28); } }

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
            // line numbers sit in their own quiet strip, divided from the text by a hairline
            int strip = gutter - T.S(12);
            using (SolidBrush gb = new SolidBrush(T.Gutter)) g.FillRectangle(gb, r.Left, r.Top, strip, r.Height);
            using (Pen ln = new Pen(T.Line)) g.DrawLine(ln, r.Left + strip, r.Top, r.Left + strip, r.Bottom);
            for (int i = first; i <= last; i++)
            {
                int y = r.Top + pad + i * lineH - ScrollY;
                Rectangle nr = new Rectangle(r.Left, y, strip - T.S(10), lineH);
                TextRenderer.DrawText(g, (i + 1).ToString(), T.Mono, nr, T.Text3, f | TextFormatFlags.Right);
            }
            g.ResetClip();
            PaintThumb(g);
        }
    }
}
