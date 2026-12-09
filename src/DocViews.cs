using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Glance
{
    enum BlockKind { Heading, Para, Bullet, Quote, Code, Rule, Caption, Image, Table }

    /// <summary>One piece of a reflowed document: a heading, a paragraph, a list item, a table, a picture.</summary>
    sealed class Block
    {
        public BlockKind Kind;
        public int Level;          // heading level 1-3, or list depth from 0
        public string Text = "";
        public string Marker;      // list bullet or number
        public Bitmap Image;
        public List<string[]> Rows;

        public int Y, H;           // layout, filled in by DocView
        public bool Exact;         // H was measured at the current width rather than estimated
        public int[] RowH;
        public bool[] RowExact;
        public int Cols;

        public static Block Of(BlockKind k, string text) { Block b = new Block(); b.Kind = k; b.Text = text ?? ""; return b; }
    }

    /// <summary>
    /// A document reflowed as readable text: headings, paragraphs, lists, tables and pictures in one centred
    /// column. Used for Word, PowerPoint and HTML files. Only the blocks on screen are drawn, and only the
    /// blocks on screen are measured: the rest get a height estimated from their length, which is replaced
    /// by the measured one as they scroll into view. Measuring wrapped text is the slow part of showing a long
    /// document (about a third of a millisecond a paragraph), so a 3,000-paragraph file costs no more to open
    /// than a short one.
    /// </summary>
    sealed class DocView : ScrollView
    {
        readonly List<Block> blocks;
        readonly string status, note;
        Font h1, h2, h3, body, code, small;
        readonly Dictionary<Font, Metrics> metrics = new Dictionary<Font, Metrics>();
        int laidOutWidth = -1, colX, colW;
        float scale;

        /// <summary>What an estimate needs to know about a font: its line height, average and widest character.</summary>
        sealed class Metrics { public int Line, Em; public float Avg; }

        DocView(FileMeta meta, List<Block> blocks, string status, string note) : base(meta)
        {
            this.blocks = blocks; this.status = status; this.note = note;
        }

        /// <summary>
        /// Builds the view and lays out its first screen on the loader thread, at the width the window will have,
        /// so the window opens with exact positions for what it shows and the UI thread has nothing left to measure.
        /// </summary>
        public static DocView Make(LoadRequest r, FileMeta meta, List<Block> blocks, string status, string note)
        {
            DocView v = new DocView(meta, blocks, status, note);
            v.scale = r.Scale;
            v.CreateFonts();
            v.Layout(Math.Min(r.MaxContent.Width, v.S(840)));
            v.MeasureOnScreen(r.MaxContent.Height);
            return v;
        }

        int S(float dips) { return (int)Math.Round(dips * scale); }

        public override string StatusLeft { get { return string.IsNullOrEmpty(status) ? Meta.Summary() : Meta.Summary() + "  ·  " + status; } }
        public override string StatusRight { get { return note ?? ""; } }
        protected override int WheelStep { get { return S(60); } }

        const TextFormatFlags Wrap = Plain | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.ExpandTabs;

        public override void Attach()
        {
            if (scale == T.Scale && h1 != null) return;
            DisposeFonts();
            scale = T.Scale;
            CreateFonts();
            laidOutWidth = -1;
        }

        void CreateFonts()
        {
            string ui = "Segoe UI", semi = "Segoe UI Semibold";
            h1 = new Font(semi, 25f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            h2 = new Font(semi, 19.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            h3 = new Font(semi, 16f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            body = new Font(ui, 14.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            code = new Font(MonoFamily(), 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            small = new Font(ui, 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            metrics.Clear();
            const string sample = "The quick brown fox jumps over the lazy dog, then 24 more (each one tired).";
            foreach (Font f in new[] { h1, h2, h3, body, code, small })
            {
                Metrics m = new Metrics();
                m.Line = TextRenderer.MeasureText("Ag", f, new Size(int.MaxValue, int.MaxValue), Wrap).Height;
                m.Avg = Math.Max(1f, TextRenderer.MeasureText(sample, f, Size.Empty, Plain | TextFormatFlags.SingleLine).Width / (float)sample.Length);
                // No character is wider than the em, short of ligature-heavy scripts; CJK and emoji are one em
                // (emoji are two UTF-16 units, so they count double here). Used only to prove a line fits.
                m.Em = (int)Math.Ceiling(f.Size * 1.05f);
                metrics[f] = m;
            }
        }

        static string MonoFamily()
        {
            try { using (FontFamily f = new FontFamily("Cascadia Mono")) return f.Name; }
            catch { return "Consolas"; }
        }

        void DisposeFonts()
        {
            Font[] fonts = { h1, h2, h3, body, code, small };
            foreach (Font f in fonts) if (f != null) f.Dispose();
            h1 = h2 = h3 = body = code = small = null;
        }

        Font FontOf(Block b)
        {
            switch (b.Kind)
            {
                case BlockKind.Heading: return b.Level <= 1 ? h1 : b.Level == 2 ? h2 : h3;
                case BlockKind.Code: return code;
                case BlockKind.Caption: return small;
                default: return body;
            }
        }

        int Indent(Block b)
        {
            if (b.Kind == BlockKind.Bullet) return S(26) * (1 + Math.Min(b.Level, 6));
            if (b.Kind == BlockKind.Quote) return S(18);
            if (b.Kind == BlockKind.Code) return S(14);
            return 0;
        }

        int SpaceBefore(Block b)
        {
            switch (b.Kind)
            {
                case BlockKind.Heading: return b.Level <= 1 ? S(26) : S(20);
                case BlockKind.Bullet: return S(4);
                case BlockKind.Caption: return S(22);
                case BlockKind.Rule: return S(18);
                default: return S(10);
            }
        }

        // ------------------------------------------------------------------ layout

        /// <summary>The height of wrapped text: one line when it plainly fits, else measured, or estimated from its length.</summary>
        int TextHeight(string text, Font f, int width, bool exact)
        {
            Metrics fm = metrics[f];
            if (text.Length == 0) return fm.Line;
            if ((long)text.Length * fm.Em <= width && text.IndexOf('\n') < 0 && text.IndexOf('\t') < 0 && text.IndexOf('\r') < 0) return fm.Line;
            if (exact) return TextRenderer.MeasureText(text, f, new Size(width, int.MaxValue), Wrap).Height;
            // Word wrapping leaves a ragged edge of about half a word a line, hence the narrower usable width.
            float usable = Math.Max(fm.Avg, width - fm.Avg * 4);
            int lines = 0, run = 0;
            for (int i = 0; i <= text.Length; i++)
            {
                char c = i < text.Length ? text[i] : '\n';
                if (c == '\n') { lines += Math.Max(1, (int)Math.Ceiling(run * fm.Avg / usable)); run = 0; }
                else if (c == '\t') run += 4;
                else if (c != '\r') run++;
            }
            return lines * fm.Line;
        }

        int BlockHeight(Block b, bool exact)
        {
            int inner = colW - Indent(b);
            switch (b.Kind)
            {
                case BlockKind.Rule: return S(1);
                case BlockKind.Image:
                    if (b.Image == null) return 0;
                    // natural size at this DPI, but never wider than the column or taller than about half a screen
                    double k = Math.Min(scale, Math.Min((double)colW / b.Image.Width, (double)S(520) / b.Image.Height));
                    return Math.Max(1, (int)(b.Image.Height * k));
                case BlockKind.Code: return TextHeight(b.Text, code, inner - S(14), exact) + S(20);
                default: return TextHeight(b.Text, FontOf(b), inner, exact);
            }
        }

        int RowHeight(Block b, int i, bool exact)
        {
            int n = b.Cols, cw = colW / n, cellPad = S(8), maxH = body.Height * 6;
            int rh = body.Height;
            string[] row = b.Rows[i];
            for (int c = 0; c < row.Length && c < n && rh < maxH; c++)
                if (row[c].Length > 0) rh = Math.Max(rh, TextHeight(row[c], body, cw - cellPad * 2, exact));
            return Math.Min(rh, maxH) + cellPad;
        }

        /// <summary>At a new width every height is estimated again, keeping the block at the top of the view in place.</summary>
        void Layout(int width)
        {
            if (width == laidOutWidth) return;
            int anchor = blocks.Count > 0 && ScrollY > 0 ? FirstAt(ScrollY) : -1;
            int offset = anchor >= 0 ? ScrollY - blocks[anchor].Y : 0;
            laidOutWidth = width;
            int pad = S(28);
            colW = Math.Max(S(200), Math.Min(width - pad * 2, S(760)));
            colX = Math.Max(pad, (width - colW) / 2);
            foreach (Block b in blocks)
            {
                if (b.Kind == BlockKind.Table)
                {
                    int n = 0;
                    foreach (string[] r in b.Rows) n = Math.Max(n, r.Length);
                    b.Cols = Math.Max(1, Math.Min(n, 12));
                    b.RowH = new int[b.Rows.Count];
                    b.RowExact = new bool[b.Rows.Count];
                    int h = 0;
                    for (int i = 0; i < b.Rows.Count; i++) h += b.RowH[i] = RowHeight(b, i, false);
                    b.H = h;
                    b.Exact = b.Rows.Count == 0;
                }
                else
                {
                    b.H = BlockHeight(b, false);
                    b.Exact = b.Kind == BlockKind.Rule || b.Kind == BlockKind.Image;
                }
            }
            Reflow(0);
            if (anchor >= 0) ScrollY = blocks[anchor].Y + Math.Min(offset, blocks[anchor].H);
        }

        /// <summary>Positions blocks from the given one on, after a height changed.</summary>
        void Reflow(int from)
        {
            int y = from == 0 ? S(10) : blocks[from - 1].Y + blocks[from - 1].H;
            for (int i = from; i < blocks.Count; i++)
            {
                Block b = blocks[i];
                y += SpaceBefore(b);
                b.Y = y;
                y += b.H;
            }
            ContentH = y + S(36);
        }

        /// <summary>The first block that reaches down to y or below. Blocks are in order, so this is a binary search.</summary>
        int FirstAt(int y)
        {
            int lo = 0, hi = blocks.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (blocks[mid].Y + blocks[mid].H < y) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// Measures the blocks (and table rows) within a margin of the view whose heights are still estimates.
        /// When something above the top of the view changes height, the view moves with it, so what is on
        /// screen stays where it was; things below simply shift down or up.
        /// </summary>
        void MeasureOnScreen(int viewH)
        {
            int margin = S(40);
            for (int pass = 0; pass < 4; pass++)
            {
                bool changed = false;
                for (int i = FirstAt(ScrollY - margin); i < blocks.Count && blocks[i].Y <= ScrollY + viewH + margin; i++)
                {
                    Block b = blocks[i];
                    if (b.Exact) continue;
                    int old = b.H;
                    if (b.Kind == BlockKind.Table) MeasureRows(b, viewH, margin);
                    else
                    {
                        b.H = BlockHeight(b, true);
                        b.Exact = true;
                        if (b.Y < ScrollY) ScrollY += b.H - old;
                    }
                    if (b.H != old) { changed = true; Reflow(i + 1); }
                }
                if (!changed) break;
            }
        }

        void MeasureRows(Block b, int viewH, int margin)
        {
            int y = b.Y;
            bool all = true;
            for (int i = 0; i < b.RowH.Length; i++)
            {
                if (!b.RowExact[i] && y + b.RowH[i] >= ScrollY - margin && y <= ScrollY + viewH + margin)
                {
                    int old = b.RowH[i];
                    b.RowH[i] = RowHeight(b, i, true);
                    b.RowExact[i] = true;
                    if (y < ScrollY) ScrollY += b.RowH[i] - old;
                }
                all &= b.RowExact[i];
                y += b.RowH[i];
            }
            b.H = y - b.Y;
            b.Exact = all;
        }

        public override Size Preferred(Size max)
        {
            int w = Math.Min(max.Width, S(840));
            Layout(w);
            MeasureOnScreen(max.Height);
            return new Size(w, Math.Min(max.Height, Math.Max(S(320), ContentH)));
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            Layout(r.Width);
            Viewport = r;
            Clamp();
            MeasureOnScreen(r.Height);
            Clamp();
            g.SetClip(r);
            int top = ScrollY - S(40), bottom = ScrollY + r.Height + S(40);
            for (int i = FirstAt(top); i < blocks.Count; i++)
            {
                Block b = blocks[i];
                if (b.Y > bottom) break;
                int x = r.Left + colX + Indent(b), y = r.Top + b.Y - ScrollY, w = colW - Indent(b);
                PaintBlock(g, b, new Rectangle(x, y, w, b.H), r);
            }
            g.ResetClip();
            PaintThumb(g);
        }

        void PaintBlock(Graphics g, Block b, Rectangle br, Rectangle view)
        {
            switch (b.Kind)
            {
                case BlockKind.Rule:
                    using (Pen p = new Pen(T.Line)) g.DrawLine(p, br.Left, br.Top, br.Right, br.Top);
                    return;
                case BlockKind.Image:
                    if (b.Image == null) return;
                    int iw = (int)((long)b.Image.Width * b.H / Math.Max(1, b.Image.Height));
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(b.Image, new Rectangle(br.Left + (br.Width - iw) / 2, br.Top, iw, b.H));
                    g.InterpolationMode = InterpolationMode.Default;
                    return;
                case BlockKind.Table:
                    PaintTable(g, b, br, view);
                    return;
                case BlockKind.Bullet:
                    if (!string.IsNullOrEmpty(b.Marker))
                    {
                        Rectangle mr = new Rectangle(br.Left - S(26), br.Top, S(22), body.Height);
                        TextRenderer.DrawText(g, b.Marker, body, mr, T.Text2, Plain | TextFormatFlags.Right | TextFormatFlags.SingleLine);
                    }
                    break;
                case BlockKind.Quote:
                    using (SolidBrush q = new SolidBrush(T.Line)) g.FillRectangle(q, br.Left - S(18), br.Top, S(3), br.Height);
                    break;
                case BlockKind.Code:
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (GraphicsPath p = Theme.RoundRect(br, S(6))) using (SolidBrush cb = new SolidBrush(T.Chrome)) g.FillPath(cb, p);
                    g.SmoothingMode = SmoothingMode.Default;
                    br = new Rectangle(br.Left + S(14), br.Top + S(10), br.Width - S(28), br.Height - S(20));
                    break;
            }
            Color c = b.Kind == BlockKind.Caption ? T.Text3 : b.Kind == BlockKind.Quote ? T.Text2 : T.Text;
            TextRenderer.DrawText(g, b.Text, FontOf(b), br, c, Wrap | TextFormatFlags.PreserveGraphicsClipping);
        }

        void PaintTable(Graphics g, Block b, Rectangle br, Rectangle view)
        {
            int n = b.Cols, cw = br.Width / n, pad = S(8), y = br.Top;
            using (Pen line = new Pen(T.Line))
            using (SolidBrush head = new SolidBrush(T.Chrome))
            {
                for (int i = 0; i < b.Rows.Count; i++)
                {
                    int rh = b.RowH[i];
                    if (y + rh < view.Top || y > view.Bottom) { y += rh; continue; }   // a long table: draw only the rows in view
                    if (i == 0) g.FillRectangle(head, br.Left, y, cw * n, rh);
                    string[] row = b.Rows[i];
                    for (int c = 0; c < n; c++)
                    {
                        if (c < row.Length && row[c].Length > 0)
                            TextRenderer.DrawText(g, row[c], body, new Rectangle(br.Left + c * cw + pad, y + pad / 2, cw - pad * 2, rh - pad), T.Text,
                                Wrap | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
                    }
                    g.DrawLine(line, br.Left, y, br.Left + cw * n, y);
                    y += rh;
                }
                g.DrawLine(line, br.Left, y, br.Left + cw * n, y);
                for (int c = 0; c <= n; c++) g.DrawLine(line, br.Left + c * cw, br.Top, br.Left + c * cw, y);
            }
        }

        public override void Dispose()
        {
            foreach (Block b in blocks) if (b.Image != null) { b.Image.Dispose(); b.Image = null; }
            DisposeFonts();
        }
    }

    sealed class Sheet
    {
        public string Name;
        public List<string[]> Rows = new List<string[]>();
        public List<bool[]> Numeric = new List<bool[]>();
        public int Cols;
        public string Note;     // e.g. "First 5,000 rows of 80,000"
        public int[] Widths;
    }

    /// <summary>A spreadsheet grid with row and column headers, one tab per sheet. Only visible cells are drawn.</summary>
    sealed class SheetView : ScrollView
    {
        readonly List<Sheet> sheets;
        int current, scrollX, rowH, charW;
        Rectangle[] tabRects = new Rectangle[0];

        public SheetView(FileMeta meta, List<Sheet> sheets) : base(meta) { this.sheets = sheets; }

        Sheet S { get { return sheets[current]; } }

        public override string StatusLeft
        {
            get
            {
                string dims = S.Rows.Count.ToString("N0") + (S.Rows.Count == 1 ? " row" : " rows") + " × " + S.Cols.ToString("N0") + (S.Cols == 1 ? " column" : " columns");
                return Meta.Summary() + "  ·  " + (sheets.Count > 1 ? sheets.Count + " sheets  ·  " : "") + dims;
            }
        }
        public override string StatusRight { get { return S.Note ?? ""; } }
        protected override int WheelStep { get { return rowH * 3; } }

        int TabsH { get { return sheets.Count > 1 ? T.S(32) : 0; } }
        int HeadH { get { return rowH; } }
        int Gutter { get { return Math.Max(3, S.Rows.Count.ToString().Length + 1) * charW + T.S(12); } }

        void Measure()
        {
            if (rowH > 0) return;
            Size s = TextRenderer.MeasureText("0000000000", T.Body, Size.Empty, Plain);
            charW = Math.Max(1, s.Width / 10);
            rowH = s.Height + T.S(8);
        }

        int[] Widths()
        {
            Sheet sh = S;
            if (sh.Widths != null) return sh.Widths;
            int[] w = new int[sh.Cols];
            for (int c = 0; c < sh.Cols; c++) w[c] = 4;
            for (int r = 0; r < sh.Rows.Count && r < 400; r++)
            {
                string[] row = sh.Rows[r];
                for (int c = 0; c < row.Length && c < sh.Cols; c++)
                    if (row[c] != null && row[c].Length > w[c]) w[c] = row[c].Length;
            }
            for (int c = 0; c < sh.Cols; c++) w[c] = Math.Max(T.S(56), Math.Min(T.S(300), w[c] * charW + T.S(16)));
            sh.Widths = w;
            return w;
        }

        int TotalWidth()
        {
            int t = 0;
            foreach (int w in Widths()) t += w;
            return t;
        }

        public override Size Preferred(Size max)
        {
            Measure();
            int w = Math.Max(T.S(560), Math.Min(max.Width, Gutter + TotalWidth() + T.S(24)));
            int h = Math.Max(T.S(300), HeadH + S.Rows.Count * rowH + TabsH + T.S(16));
            return new Size(Math.Min(max.Width, w), Math.Min(max.Height, h));
        }

        public override void Wheel(int delta, bool horizontal)
        {
            if (!horizontal) { base.Wheel(delta, false); return; }
            int maxX = Math.Max(0, TotalWidth() - (Viewport.Width - Gutter) + T.S(16));
            scrollX = Math.Max(0, Math.Min(maxX, scrollX - delta * charW * 8 / 120));
            Host.Invalidate();
        }

        public override bool MouseDown(Point p)
        {
            for (int i = 0; i < tabRects.Length; i++)
            {
                if (!tabRects[i].Contains(p)) continue;
                if (i != current) { current = i; ScrollY = 0; scrollX = 0; Host.Invalidate(); }
                return true;
            }
            return base.MouseDown(p);
        }

        static string ColName(int c)
        {
            string s = "";
            for (c++; c > 0; c = (c - 1) / 26) s = (char)('A' + (c - 1) % 26) + s;
            return s;
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            Measure();
            Sheet sh = S;
            int[] widths = Widths();
            int gutter = Gutter, head = HeadH;
            Rectangle grid = new Rectangle(r.Left, r.Top, r.Width, r.Height - TabsH);
            Viewport = new Rectangle(grid.Left, grid.Top + head, grid.Width, grid.Height - head);
            ContentH = sh.Rows.Count * rowH + T.S(8);
            Clamp();
            const TextFormatFlags cell = Plain | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping;

            int first = ScrollY / rowH, last = Math.Min(sh.Rows.Count - 1, (ScrollY + Viewport.Height) / rowH + 1);
            using (Pen line = new Pen(T.Line))
            using (SolidBrush chrome = new SolidBrush(T.Chrome))
            {
                // cells
                g.SetClip(new Rectangle(grid.Left + gutter, Viewport.Top, grid.Width - gutter, Viewport.Height));
                for (int i = first; i <= last; i++)
                {
                    int y = Viewport.Top + i * rowH - ScrollY;
                    string[] row = sh.Rows[i];
                    bool[] num = sh.Numeric[i];
                    int x = grid.Left + gutter - scrollX;
                    for (int c = 0; c < sh.Cols; c++)
                    {
                        int w = widths[c];
                        if (x + w >= grid.Left + gutter && x <= grid.Right && c < row.Length && !string.IsNullOrEmpty(row[c]))
                            TextRenderer.DrawText(g, row[c], T.Body, new Rectangle(x + T.S(6), y, w - T.S(12), rowH), T.Text,
                                cell | (num[c] ? TextFormatFlags.Right : TextFormatFlags.Left));
                        x += w;
                        if (x > grid.Right) break;
                    }
                    g.DrawLine(line, grid.Left + gutter, y + rowH - 1, grid.Right, y + rowH - 1);
                }
                {
                    int x = grid.Left + gutter - scrollX;
                    for (int c = 0; c < sh.Cols && x <= grid.Right; c++) { x += widths[c]; g.DrawLine(line, x - 1, Viewport.Top, x - 1, Viewport.Bottom); }
                }

                // column letters
                g.SetClip(new Rectangle(grid.Left + gutter, grid.Top, grid.Width - gutter, head));
                g.FillRectangle(chrome, grid.Left, grid.Top, grid.Width, head);
                {
                    int x = grid.Left + gutter - scrollX;
                    for (int c = 0; c < sh.Cols && x <= grid.Right; c++)
                    {
                        TextRenderer.DrawText(g, ColName(c), T.Small, new Rectangle(x, grid.Top, widths[c], head), T.Text2, cell | TextFormatFlags.HorizontalCenter);
                        x += widths[c];
                        g.DrawLine(line, x - 1, grid.Top, x - 1, grid.Top + head);
                    }
                }

                // row numbers
                g.SetClip(new Rectangle(grid.Left, grid.Top, gutter, grid.Height));
                g.FillRectangle(chrome, grid.Left, grid.Top, gutter, grid.Height);
                g.SetClip(new Rectangle(grid.Left, Viewport.Top, gutter, Viewport.Height));
                for (int i = first; i <= last; i++)
                {
                    int y = Viewport.Top + i * rowH - ScrollY;
                    TextRenderer.DrawText(g, (i + 1).ToString(), T.Small, new Rectangle(grid.Left, y, gutter - T.S(8), rowH), T.Text3, cell | TextFormatFlags.Right);
                }
                g.ResetClip();
                g.DrawLine(line, grid.Left, grid.Top + head - 1, grid.Right, grid.Top + head - 1);
                g.DrawLine(line, grid.Left + gutter - 1, grid.Top, grid.Left + gutter - 1, grid.Bottom);

                // sheet tabs
                if (TabsH > 0) PaintTabs(g, new Rectangle(r.Left, grid.Bottom, r.Width, TabsH), line, chrome);
            }
            PaintThumb(g);
        }

        void PaintTabs(Graphics g, Rectangle bar, Pen line, SolidBrush chrome)
        {
            g.FillRectangle(chrome, bar);
            g.DrawLine(line, bar.Left, bar.Top, bar.Right, bar.Top);
            tabRects = new Rectangle[sheets.Count];
            int x = bar.Left + T.S(8);
            for (int i = 0; i < sheets.Count; i++)
            {
                string name = sheets[i].Name ?? ("Sheet " + (i + 1));
                int w = Math.Min(T.S(180), TextRenderer.MeasureText(name, T.Small, Size.Empty, Plain).Width + T.S(24));
                Rectangle tr = new Rectangle(x, bar.Top + T.S(4), w, bar.Height - T.S(8));
                tabRects[i] = tr;
                if (i == current)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (GraphicsPath p = Theme.RoundRect(tr, T.S(5))) using (SolidBrush b = new SolidBrush(T.Bg)) g.FillPath(b, p);
                    using (GraphicsPath p = Theme.RoundRect(tr, T.S(5))) g.DrawPath(line, p);
                    g.SmoothingMode = SmoothingMode.Default;
                }
                TextRenderer.DrawText(g, name, T.Small, tr, i == current ? T.Text : T.Text2,
                    Plain | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
                x += w + T.S(4);
                if (x > bar.Right) break;
            }
        }
    }
}
