using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Glance
{
    /// <summary>
    /// A small SVG renderer on GDI+. It is a drawing, not a browser: scripts, animation, links and anything
    /// outside the file (external images, fonts, stylesheets, entities) are never loaded or run. Covers shapes,
    /// paths, transforms, groups, use/symbol, CSS classes, gradients, clip paths, basic text and embedded
    /// (data:) images. Filters, masks and patterns are skipped, so the result is close but not always exact.
    /// </summary>
    sealed class SvgDocument
    {
        const int MaxElements = 200000, MaxDepth = 64;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        XmlElement root;
        readonly Dictionary<string, XmlElement> ids = new Dictionary<string, XmlElement>();
        readonly List<CssRule> rules = new List<CssRule>();
        int drawn;
        public float Width, Height;          // intrinsic size in CSS pixels
        RectangleF viewBox;
        string aspect;

        sealed class CssRule { public string Tag, Id; public string[] Classes; public int Specificity, Order; public Dictionary<string, string> Decls; }

        /// <summary>Parses the file, or throws if it is not an SVG this renderer can make sense of.</summary>
        public static SvgDocument Load(Stream s)
        {
            XmlReaderSettings xs = new XmlReaderSettings();
            xs.DtdProcessing = DtdProcessing.Parse;    // Illustrator exports declare entities; they are expanded,
            xs.XmlResolver = null;                     // but nothing outside the file is ever fetched,
            xs.MaxCharactersFromEntities = 1 << 20;    // and entity expansion is bounded (no "billion laughs").
            xs.IgnoreComments = true;
            XmlDocument d = new XmlDocument();
            d.XmlResolver = null;
            using (XmlReader xr = XmlReader.Create(s, xs)) d.Load(xr);
            XmlElement e = d.DocumentElement;
            if (e == null || e.LocalName != "svg") throw new InvalidDataException("Not an SVG document");

            SvgDocument doc = new SvgDocument();
            doc.root = e;
            doc.Index(e, 0);
            doc.Measure();
            return doc;
        }

        void Index(XmlElement e, int depth)
        {
            if (depth > 256) return;
            string id = e.GetAttribute("id");
            if (id.Length > 0 && !ids.ContainsKey(id)) ids[id] = e;
            if (e.LocalName == "style") ParseCss(e.InnerText);
            foreach (XmlNode n in e.ChildNodes)
            {
                XmlElement c = n as XmlElement;
                if (c != null) Index(c, depth + 1);
            }
        }

        void Measure()
        {
            float[] vb = Numbers(root.GetAttribute("viewBox"));
            bool hasVb = vb.Length == 4 && vb[2] > 0 && vb[3] > 0;
            if (hasVb) viewBox = new RectangleF(vb[0], vb[1], vb[2], vb[3]);
            float w = Length(root.GetAttribute("width"), -1, 0), h = Length(root.GetAttribute("height"), -1, 0);
            if (w <= 0 && h <= 0) { w = hasVb ? vb[2] : 300; h = hasVb ? vb[3] : 150; }
            else if (w <= 0) w = hasVb ? h * vb[2] / vb[3] : 300;
            else if (h <= 0) h = hasVb ? w * vb[3] / vb[2] : 150;
            Width = w; Height = h;
            if (!hasVb) viewBox = new RectangleF(0, 0, w, h);
            aspect = root.GetAttribute("preserveAspectRatio").Trim();
        }

        /// <summary>Draws the whole image into a new transparent bitmap of the given pixel size.</summary>
        public Bitmap Render(int pw, int ph)
        {
            Bitmap b = new Bitmap(Math.Max(1, pw), Math.Max(1, ph), PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    g.SetClip(new Rectangle(0, 0, pw, ph));
                    g.MultiplyTransform(ViewBoxTransform(viewBox, new RectangleF(0, 0, pw, ph), aspect));
                    Draw(g, root, Style.Initial(), 1);   // the root's own attributes (fill="none" etc.) apply too
                }
                return b;
            }
            catch { b.Dispose(); throw; }
        }

        static Matrix ViewBoxTransform(RectangleF vb, RectangleF port, string par)
        {
            float sx = port.Width / vb.Width, sy = port.Height / vb.Height;
            string[] p = par.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string align = p.Length > 0 ? p[0] : "xMidYMid";
            bool slice = p.Length > 1 && p[1] == "slice";
            Matrix m = new Matrix();
            if (align == "none") { m.Translate(port.X, port.Y); m.Scale(sx, sy); m.Translate(-vb.X, -vb.Y); return m; }
            float k = slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
            float dx = port.Width - vb.Width * k, dy = port.Height - vb.Height * k;
            float ax = align.Contains("xMid") ? 0.5f : align.Contains("xMax") ? 1f : align.Contains("xMin") ? 0f : 0.5f;
            float ay = align.Contains("YMid") ? 0.5f : align.Contains("YMax") ? 1f : align.Contains("YMin") ? 0f : 0.5f;
            m.Translate(port.X + dx * ax, port.Y + dy * ay);
            m.Scale(k, k);
            m.Translate(-vb.X, -vb.Y);
            return m;
        }

        // ------------------------------------------------------------------ style

        sealed class Style
        {
            public string Fill, Stroke, FillRule, ClipRule, LineCap, LineJoin, Dash, FontFamily, FontWeight, FontStyle, Anchor, Color;
            public float StrokeWidth, FillOpacity, StrokeOpacity, Opacity, FontSize, Miter;
            public bool Visible;

            public static Style Initial()
            {
                Style s = new Style();
                s.Fill = "black"; s.Stroke = "none"; s.FillRule = "nonzero"; s.ClipRule = "nonzero";
                s.LineCap = "butt"; s.LineJoin = "miter"; s.Dash = "none"; s.FontFamily = "sans-serif";
                s.FontWeight = "normal"; s.FontStyle = "normal"; s.Anchor = "start"; s.Color = "black";
                s.StrokeWidth = 1; s.FillOpacity = 1; s.StrokeOpacity = 1; s.Opacity = 1; s.FontSize = 16; s.Miter = 4;
                s.Visible = true;
                return s;
            }

            public Style Inherit()
            {
                Style s = (Style)MemberwiseClone();
                return s;
            }
        }

        static readonly HashSet<string> StyleProps = new HashSet<string>(new[] {
            "fill", "stroke", "stroke-width", "fill-opacity", "stroke-opacity", "opacity", "fill-rule", "clip-rule",
            "stroke-linecap", "stroke-linejoin", "stroke-dasharray", "stroke-miterlimit", "font-family", "font-size",
            "font-weight", "font-style", "text-anchor", "visibility", "display", "color", "clip-path", "stop-color",
            "stop-opacity", "font", "mask", "filter" });

        /// <summary>Presentation attributes, then matching CSS rules, then the style attribute, later winning.</summary>
        Dictionary<string, string> Declarations(XmlElement e)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (XmlAttribute a in e.Attributes)
                if (StyleProps.Contains(a.LocalName)) d[a.LocalName] = a.Value.Trim();
            if (rules.Count > 0)
            {
                string cls = e.GetAttribute("class"), id = e.GetAttribute("id");
                string[] classes = cls.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                List<CssRule> hit = null;
                foreach (CssRule r in rules)
                {
                    if (r.Tag != null && r.Tag != e.LocalName) continue;
                    if (r.Id != null && r.Id != id) continue;
                    bool ok = true;
                    foreach (string c in r.Classes) if (Array.IndexOf(classes, c) < 0) { ok = false; break; }
                    if (!ok) continue;
                    if (hit == null) hit = new List<CssRule>();
                    hit.Add(r);
                }
                if (hit != null)
                {
                    hit.Sort(delegate(CssRule a, CssRule b) { int c = a.Specificity.CompareTo(b.Specificity); return c != 0 ? c : a.Order.CompareTo(b.Order); });
                    foreach (CssRule r in hit) foreach (KeyValuePair<string, string> kv in r.Decls) d[kv.Key] = kv.Value;
                }
            }
            string style = e.GetAttribute("style");
            if (style.Length > 0) foreach (KeyValuePair<string, string> kv in ParseDecls(style)) d[kv.Key] = kv.Value;
            return d;
        }

        static Dictionary<string, string> ParseDecls(string s)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string part in s.Split(';'))
            {
                int c = part.IndexOf(':');
                if (c <= 0) continue;
                string k = part.Substring(0, c).Trim().ToLowerInvariant(), v = part.Substring(c + 1).Trim();
                int imp = v.IndexOf("!important", StringComparison.OrdinalIgnoreCase);
                if (imp >= 0) v = v.Substring(0, imp).Trim();
                if (k.Length > 0 && v.Length > 0) d[k] = v;
            }
            return d;
        }

        /// <summary>Simple selectors only (tag, .class, #id and combinations, in lists). Anything fancier is skipped rather than guessed.</summary>
        void ParseCss(string css)
        {
            StringBuilder sb = new StringBuilder(css.Length);
            for (int i = 0; i < css.Length; i++)   // strip comments
            {
                if (css[i] == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) break;
                    i = end + 1; continue;
                }
                sb.Append(css[i]);
            }
            css = sb.ToString();
            int pos = 0;
            while (pos < css.Length && rules.Count < 10000)
            {
                int open = css.IndexOf('{', pos);
                if (open < 0) break;
                int close = css.IndexOf('}', open);
                if (close < 0) break;
                string sel = css.Substring(pos, open - pos).Trim();
                if (sel.StartsWith("@")) { pos = SkipAtRule(css, open); continue; }
                Dictionary<string, string> decls = ParseDecls(css.Substring(open + 1, close - open - 1));
                foreach (string one in sel.Split(','))
                {
                    CssRule r = Selector(one.Trim());
                    if (r == null) continue;
                    r.Decls = decls; r.Order = rules.Count;
                    rules.Add(r);
                }
                pos = close + 1;
            }
        }

        static int SkipAtRule(string css, int open)
        {
            int depth = 0;
            for (int i = open; i < css.Length; i++)
            {
                if (css[i] == '{') depth++;
                else if (css[i] == '}' && --depth == 0) return i + 1;
            }
            return css.Length;
        }

        static CssRule Selector(string s)
        {
            if (s.Length == 0 || s.IndexOfAny(new[] { ' ', '>', '+', '~', ':', '[' }) >= 0) return null;
            CssRule r = new CssRule();
            List<string> classes = new List<string>();
            int i = 0;
            while (i < s.Length)
            {
                char kind = s[i] == '.' || s[i] == '#' ? s[i] : 't';
                if (kind != 't') i++;
                int j = i;
                while (j < s.Length && s[j] != '.' && s[j] != '#') j++;
                string name = s.Substring(i, j - i);
                if (name.Length == 0) return null;
                if (kind == '.') { classes.Add(name); r.Specificity += 10; }
                else if (kind == '#') { r.Id = name; r.Specificity += 100; }
                else if (name != "*") { r.Tag = name; r.Specificity += 1; }
                i = j;
            }
            r.Classes = classes.ToArray();
            return r;
        }

        Style Apply(Style parent, Dictionary<string, string> d, out bool display, out float opacity)
        {
            Style s = parent.Inherit();
            display = true; opacity = 1;
            string v;
            if (d.TryGetValue("font", out v)) FontShorthand(s, v);
            foreach (KeyValuePair<string, string> kv in d)
            {
                v = kv.Value;
                if (v == "inherit") continue;
                switch (kv.Key)
                {
                    case "fill": s.Fill = v; break;
                    case "stroke": s.Stroke = v; break;
                    case "color": s.Color = v; break;
                    case "stroke-width": s.StrokeWidth = Length(v, s.StrokeWidth, s.FontSize); break;
                    case "fill-opacity": s.FillOpacity = Opac(v); break;
                    case "stroke-opacity": s.StrokeOpacity = Opac(v); break;
                    case "opacity": opacity = Opac(v); break;
                    case "fill-rule": s.FillRule = v; break;
                    case "clip-rule": s.ClipRule = v; break;
                    case "stroke-linecap": s.LineCap = v; break;
                    case "stroke-linejoin": s.LineJoin = v; break;
                    case "stroke-dasharray": s.Dash = v; break;
                    case "stroke-miterlimit": s.Miter = Num(v, 4); break;
                    case "font-family": s.FontFamily = v; break;
                    case "font-size": s.FontSize = FontSize(v, s.FontSize); break;
                    case "font-weight": s.FontWeight = v; break;
                    case "font-style": s.FontStyle = v; break;
                    case "text-anchor": s.Anchor = v; break;
                    case "visibility": s.Visible = v == "visible"; break;
                    case "display": display = v != "none"; break;
                }
            }
            return s;
        }

        void FontShorthand(Style s, string v)
        {
            // e.g. "italic bold 12px/30px Georgia, serif"
            string[] parts = v.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (p == "italic" || p == "oblique") s.FontStyle = p;
                else if (p == "bold" || p == "bolder" || (p.Length == 3 && char.IsDigit(p[0]) && p.EndsWith("00"))) s.FontWeight = p;
                else if (p.Length > 0 && (char.IsDigit(p[0]) || p[0] == '.'))
                {
                    int slash = p.IndexOf('/');
                    s.FontSize = FontSize(slash > 0 ? p.Substring(0, slash) : p, s.FontSize);
                    s.FontFamily = string.Join(" ", parts, i + 1, parts.Length - i - 1);
                    if (s.FontFamily.Length == 0) s.FontFamily = "sans-serif";
                    return;
                }
            }
        }

        static float Opac(string v)
        {
            v = v.Trim();
            float f = v.EndsWith("%") ? Num(v.TrimEnd('%'), 100) / 100f : Num(v, 1);
            return Math.Max(0, Math.Min(1, f));
        }

        static float FontSize(string v, float parent)
        {
            switch (v)
            {
                case "xx-small": return 9; case "x-small": return 10; case "small": return 13; case "medium": return 16;
                case "large": return 18; case "x-large": return 24; case "xx-large": return 32;
                case "smaller": return parent / 1.2f; case "larger": return parent * 1.2f;
            }
            if (v.EndsWith("%")) return parent * Num(v.TrimEnd('%'), 100) / 100f;
            return Length(v, parent, parent);
        }

        // ------------------------------------------------------------------ drawing

        void DrawChildren(Graphics g, XmlElement e, Style s, int depth)
        {
            foreach (XmlNode n in e.ChildNodes)
            {
                XmlElement c = n as XmlElement;
                if (c == null) continue;
                Draw(g, c, s, depth + 1);
                if (e.LocalName == "switch") break;   // render the first (unconditional) choice only
            }
        }

        void Draw(Graphics g, XmlElement e, Style parent, int depth)
        {
            if (depth > MaxDepth || ++drawn > MaxElements) return;
            string tag = e.LocalName;
            switch (tag)
            {
                case "defs": case "style": case "script": case "title": case "desc": case "metadata": case "symbol":
                case "linearGradient": case "radialGradient": case "clipPath": case "mask": case "pattern": case "marker":
                case "filter": case "foreignObject": case "animate": case "animateTransform": case "animateMotion": case "set":
                    return;
            }
            if (e.NamespaceURI.Length > 0 && e.NamespaceURI != "http://www.w3.org/2000/svg") return;   // Illustrator/Inkscape private data

            bool display; float opacity;
            Style s = Apply(parent, Declarations(e), out display, out opacity);
            if (!display) return;
            if (opacity < 1) { s.FillOpacity *= opacity; s.StrokeOpacity *= opacity; }   // group opacity, approximated per shape
            if (opacity <= 0) return;

            GraphicsState saved = g.Save();
            try
            {
                Matrix t = Transform(e.GetAttribute("transform"));
                if (t != null)
                {
                    bool flat = !t.IsInvertible;
                    if (!flat) g.MultiplyTransform(t);
                    t.Dispose();
                    if (flat) return;   // squashed to nothing: nothing to draw
                }
                ApplyClip(g, e);

                switch (tag)
                {
                    case "svg":
                        if (depth > 1) NestedSvg(g, e, s, depth); else DrawChildren(g, e, s, depth);
                        break;
                    case "g": case "a": case "switch":
                        DrawChildren(g, e, s, depth);
                        break;
                    case "use":
                        Use(g, e, s, depth);
                        break;
                    case "text":
                        Text(g, e, s);
                        break;
                    case "image":
                        Image(g, e);
                        break;
                    default:
                        using (GraphicsPath p = Shape(e, s))
                            if (p != null) Paint(g, p, s);
                        break;
                }
            }
            finally { g.Restore(saved); }
        }

        void NestedSvg(Graphics g, XmlElement e, Style s, int depth)
        {
            float x = Length(e.GetAttribute("x"), 0, s.FontSize), y = Length(e.GetAttribute("y"), 0, s.FontSize);
            float w = LengthPct(e.GetAttribute("width"), viewBox.Width, viewBox.Width), h = LengthPct(e.GetAttribute("height"), viewBox.Height, viewBox.Height);
            float[] vb = Numbers(e.GetAttribute("viewBox"));
            g.SetClip(new RectangleF(x, y, w, h), CombineMode.Intersect);
            if (vb.Length == 4 && vb[2] > 0 && vb[3] > 0)
                using (Matrix m = ViewBoxTransform(new RectangleF(vb[0], vb[1], vb[2], vb[3]), new RectangleF(x, y, w, h), e.GetAttribute("preserveAspectRatio").Trim()))
                    g.MultiplyTransform(m);
            else g.TranslateTransform(x, y);
            DrawChildren(g, e, s, depth);
        }

        void Use(Graphics g, XmlElement e, Style s, int depth)
        {
            XmlElement target = Ref(Href(e));
            if (target == null || target == e) return;
            g.TranslateTransform(Length(e.GetAttribute("x"), 0, s.FontSize), Length(e.GetAttribute("y"), 0, s.FontSize));
            if (target.LocalName == "symbol")
            {
                float[] vb = Numbers(target.GetAttribute("viewBox"));
                if (vb.Length == 4 && vb[2] > 0 && vb[3] > 0)
                {
                    float w = LengthPct(e.GetAttribute("width"), vb[2], vb[2]), h = LengthPct(e.GetAttribute("height"), vb[3], vb[3]);
                    using (Matrix m = ViewBoxTransform(new RectangleF(vb[0], vb[1], vb[2], vb[3]), new RectangleF(0, 0, w, h), target.GetAttribute("preserveAspectRatio").Trim()))
                        g.MultiplyTransform(m);
                }
                bool display; float opacity;
                Style ss = Apply(s, Declarations(target), out display, out opacity);
                if (display) DrawChildren(g, target, ss, depth + 1);
                return;
            }
            Draw(g, target, s, depth + 1);
        }

        static string Href(XmlElement e)
        {
            string h = e.GetAttribute("href", "http://www.w3.org/1999/xlink");
            if (h.Length == 0) h = e.GetAttribute("href");
            return h.Trim();
        }

        XmlElement Ref(string r)
        {
            if (r.StartsWith("url(")) r = r.Substring(4).TrimEnd(')').Trim('\'', '"', ' ');
            if (!r.StartsWith("#")) return null;   // only references inside this file
            XmlElement t;
            return ids.TryGetValue(r.Substring(1), out t) ? t : null;
        }

        void ApplyClip(Graphics g, XmlElement e)
        {
            string cp = e.GetAttribute("clip-path");
            if (cp.Length == 0)
            {
                string st = e.GetAttribute("style");
                if (st.Length > 0) ParseDecls(st).TryGetValue("clip-path", out cp);
            }
            if (string.IsNullOrEmpty(cp) || cp == "none") return;
            XmlElement clip = Ref(cp);
            if (clip == null || clip.LocalName != "clipPath") return;
            using (GraphicsPath all = new GraphicsPath())
            {
                bool bbox = clip.GetAttribute("clipPathUnits") == "objectBoundingBox";
                foreach (XmlNode n in clip.ChildNodes)
                {
                    XmlElement c = n as XmlElement;
                    if (c == null) continue;
                    if (c.LocalName == "use") { c = Ref(Href(c)) ?? c; }
                    using (GraphicsPath p = Shape(c, Style.Initial()))
                    {
                        if (p == null) continue;
                        Matrix t = Transform(c.GetAttribute("transform"));
                        if (t != null) { p.Transform(t); t.Dispose(); }
                        all.AddPath(p, false);
                    }
                }
                Matrix ct = Transform(clip.GetAttribute("transform"));
                if (ct != null) { all.Transform(ct); ct.Dispose(); }
                if (bbox)
                {
                    // relative to the clipped element's own bounds
                    using (GraphicsPath self = Shape(e, Style.Initial()))
                    {
                        if (self == null) return;
                        RectangleF b = self.GetBounds();
                        using (Matrix m = new Matrix(b.Width, 0, 0, b.Height, b.X, b.Y)) all.Transform(m);
                    }
                }
                if (all.PointCount == 0) { g.SetClip(RectangleF.Empty, CombineMode.Intersect); return; }
                g.SetClip(all, CombineMode.Intersect);
            }
        }

        GraphicsPath Shape(XmlElement e, Style s)
        {
            float vw = viewBox.Width, vh = viewBox.Height;
            GraphicsPath p = new GraphicsPath(s.FillRule == "evenodd" ? FillMode.Alternate : FillMode.Winding);
            try
            {
                switch (e.LocalName)
                {
                    case "path":
                        SvgPath.Build(p, e.GetAttribute("d"));
                        break;
                    case "rect":
                    {
                        float x = LengthPct(e.GetAttribute("x"), 0, vw), y = LengthPct(e.GetAttribute("y"), 0, vh);
                        float w = LengthPct(e.GetAttribute("width"), 0, vw), h = LengthPct(e.GetAttribute("height"), 0, vh);
                        if (w <= 0 || h <= 0) { p.Dispose(); return null; }
                        float rx = LengthPct(e.GetAttribute("rx"), -1, vw), ry = LengthPct(e.GetAttribute("ry"), -1, vh);
                        if (rx < 0) rx = ry; if (ry < 0) ry = rx;
                        rx = Math.Min(Math.Max(0, rx), w / 2); ry = Math.Min(Math.Max(0, ry), h / 2);
                        if (rx <= 0 || ry <= 0) p.AddRectangle(new RectangleF(x, y, w, h));
                        else
                        {
                            p.AddArc(x, y, rx * 2, ry * 2, 180, 90);
                            p.AddArc(x + w - rx * 2, y, rx * 2, ry * 2, 270, 90);
                            p.AddArc(x + w - rx * 2, y + h - ry * 2, rx * 2, ry * 2, 0, 90);
                            p.AddArc(x, y + h - ry * 2, rx * 2, ry * 2, 90, 90);
                            p.CloseFigure();
                        }
                        break;
                    }
                    case "circle":
                    {
                        float cx = LengthPct(e.GetAttribute("cx"), 0, vw), cy = LengthPct(e.GetAttribute("cy"), 0, vh);
                        float r = LengthPct(e.GetAttribute("r"), 0, (float)Math.Sqrt((vw * vw + vh * vh) / 2));
                        if (r <= 0) { p.Dispose(); return null; }
                        p.AddEllipse(cx - r, cy - r, r * 2, r * 2);
                        break;
                    }
                    case "ellipse":
                    {
                        float cx = LengthPct(e.GetAttribute("cx"), 0, vw), cy = LengthPct(e.GetAttribute("cy"), 0, vh);
                        float rx = LengthPct(e.GetAttribute("rx"), 0, vw), ry = LengthPct(e.GetAttribute("ry"), 0, vh);
                        if (rx <= 0 || ry <= 0) { p.Dispose(); return null; }
                        p.AddEllipse(cx - rx, cy - ry, rx * 2, ry * 2);
                        break;
                    }
                    case "line":
                        p.AddLine(LengthPct(e.GetAttribute("x1"), 0, vw), LengthPct(e.GetAttribute("y1"), 0, vh),
                                  LengthPct(e.GetAttribute("x2"), 0, vw), LengthPct(e.GetAttribute("y2"), 0, vh));
                        break;
                    case "polyline": case "polygon":
                    {
                        float[] n = Numbers(e.GetAttribute("points"));
                        if (n.Length < 4) { p.Dispose(); return null; }
                        PointF[] pts = new PointF[n.Length / 2];
                        for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(n[i * 2], n[i * 2 + 1]);
                        p.AddLines(pts);
                        if (e.LocalName == "polygon") p.CloseFigure();
                        break;
                    }
                    default:
                        p.Dispose(); return null;
                }
                if (p.PointCount == 0) { p.Dispose(); return null; }
                return p;
            }
            catch { p.Dispose(); return null; }
        }

        void Paint(Graphics g, GraphicsPath p, Style s)
        {
            if (!s.Visible) return;
            RectangleF bb = p.GetBounds();
            if (s.Fill != "none")
            {
                using (Brush b = MakeBrush(s.Fill, s.FillOpacity, s, bb))
                    if (b != null) g.FillPath(b, p);
            }
            if (s.Stroke != "none" && s.StrokeWidth > 0)
            {
                RectangleF sb = RectangleF.Inflate(bb, s.StrokeWidth, s.StrokeWidth);
                using (Brush b = MakeBrush(s.Stroke, s.StrokeOpacity, s, sb))
                {
                    if (b == null) return;
                    using (Pen pen = new Pen(b, s.StrokeWidth))
                    {
                        pen.StartCap = pen.EndCap = s.LineCap == "round" ? LineCap.Round : s.LineCap == "square" ? LineCap.Square : LineCap.Flat;
                        pen.LineJoin = s.LineJoin == "round" ? LineJoin.Round : s.LineJoin == "bevel" ? LineJoin.Bevel : LineJoin.MiterClipped;
                        pen.MiterLimit = Math.Max(1, s.Miter);
                        if (s.Dash != "none")
                        {
                            float[] d = Numbers(s.Dash);
                            bool any = false;
                            foreach (float f in d) if (f > 0) any = true;
                            if (any)
                            {
                                if (d.Length % 2 == 1) { float[] dd = new float[d.Length * 2]; d.CopyTo(dd, 0); d.CopyTo(dd, d.Length); d = dd; }
                                for (int i = 0; i < d.Length; i++) d[i] = Math.Max(0.01f, d[i] / s.StrokeWidth);
                                pen.DashPattern = d;
                            }
                        }
                        g.DrawPath(pen, p);
                    }
                }
            }
        }

        /// <summary>A brush for a fill or stroke: a colour or a gradient, sized to cover area.</summary>
        Brush MakeBrush(string paint, float opacity, Style s, RectangleF area)
        {
            paint = paint.Trim();
            if (paint.StartsWith("url("))
            {
                int close = paint.IndexOf(')');
                XmlElement grad = close > 0 ? Ref(paint.Substring(0, close + 1)) : null;
                if (grad != null && (grad.LocalName == "linearGradient" || grad.LocalName == "radialGradient"))
                {
                    Brush b = null;
                    try { b = Gradient(grad, opacity, area); } catch { b = null; }
                    if (b != null) return b;
                }
                string fallback = close > 0 ? paint.Substring(close + 1).Trim() : "";
                if (fallback.Length == 0 || fallback == "none") return null;
                paint = fallback;
            }
            if (paint == "currentColor") paint = s.Color;
            Color c;
            if (!ParseColor(paint, out c)) return null;
            return new SolidBrush(Color.FromArgb((int)Math.Round(c.A * opacity), c));
        }

        /// <summary>Follows href chains so attributes can be inherited from another gradient.</summary>
        string GradAttr(XmlElement grad, string name)
        {
            for (int i = 0; grad != null && i < 8; i++)
            {
                if (grad.HasAttribute(name)) return grad.GetAttribute(name);
                grad = Ref(Href(grad));
            }
            return "";
        }

        List<KeyValuePair<float, Color>> Stops(XmlElement grad, float opacity)
        {
            for (int i = 0; grad != null && i < 8; i++)
            {
                List<KeyValuePair<float, Color>> stops = new List<KeyValuePair<float, Color>>();
                float last = 0;
                foreach (XmlNode n in grad.ChildNodes)
                {
                    XmlElement st = n as XmlElement;
                    if (st == null || st.LocalName != "stop") continue;
                    Dictionary<string, string> d = Declarations(st);
                    string sc, so;
                    Color c;
                    if (!d.TryGetValue("stop-color", out sc) || !ParseColor(sc, out c)) c = Color.Black;
                    float a = d.TryGetValue("stop-opacity", out so) ? Opac(so) : 1;
                    string off = st.GetAttribute("offset").Trim();
                    float o = off.EndsWith("%") ? Num(off.TrimEnd('%'), 0) / 100f : Num(off, 0);
                    o = Math.Max(last, Math.Min(1, Math.Max(0, o)));
                    last = o;
                    stops.Add(new KeyValuePair<float, Color>(o, Color.FromArgb((int)Math.Round(c.A * a * opacity), c)));
                }
                if (stops.Count > 0) return stops;
                grad = Ref(Href(grad));
            }
            return new List<KeyValuePair<float, Color>>();
        }

        Brush Gradient(XmlElement grad, float opacity, RectangleF bb)
        {
            List<KeyValuePair<float, Color>> stops = Stops(grad, opacity);
            if (stops.Count == 0) return null;
            Color first = stops[0].Value, last = stops[stops.Count - 1].Value;
            if (stops.Count == 1) return new SolidBrush(first);
            bool user = GradAttr(grad, "gradientUnits") == "userSpaceOnUse";
            if (!user && (bb.Width <= 0 || bb.Height <= 0)) return new SolidBrush(last);

            // Gradient space -> user space.
            Matrix unit = user ? new Matrix() : new Matrix(bb.Width, 0, 0, bb.Height, bb.X, bb.Y);
            Matrix gt = Transform(GradAttr(grad, "gradientTransform"));
            if (gt != null) { unit.Multiply(gt, MatrixOrder.Prepend); gt.Dispose(); }
            float vw = user ? viewBox.Width : 1, vh = user ? viewBox.Height : 1;
            try
            {
                if (grad.LocalName == "linearGradient")
                {
                    PointF[] p = {
                        new PointF(GradLen(GradAttr(grad, "x1"), 0, vw), GradLen(GradAttr(grad, "y1"), 0, vh)),
                        new PointF(GradLen(GradAttr(grad, "x2"), user ? vw : 1, vw), GradLen(GradAttr(grad, "y2"), 0, vh)) };
                    unit.TransformPoints(p);
                    float dx = p[1].X - p[0].X, dy = p[1].Y - p[0].Y, len2 = dx * dx + dy * dy;
                    if (len2 < 1e-10f) return new SolidBrush(last);
                    // GDI+ repeats linear gradients; SVG pads with the end colours. Stretch the brush so it
                    // spans the whole shape, with the real gradient in the middle and solid ends around it.
                    float t0 = 0, t1 = 1;
                    PointF[] corners = { new PointF(bb.Left, bb.Top), new PointF(bb.Right, bb.Top), new PointF(bb.Left, bb.Bottom), new PointF(bb.Right, bb.Bottom) };
                    foreach (PointF c in corners)
                    {
                        float t = ((c.X - p[0].X) * dx + (c.Y - p[0].Y) * dy) / len2;
                        t0 = Math.Min(t0, t); t1 = Math.Max(t1, t);
                    }
                    t0 -= 0.01f; t1 += 0.01f;
                    PointF a = new PointF(p[0].X + dx * t0, p[0].Y + dy * t0), z = new PointF(p[0].X + dx * t1, p[0].Y + dy * t1);
                    LinearGradientBrush lb = new LinearGradientBrush(a, z, first, last);
                    List<KeyValuePair<float, Color>> s = new List<KeyValuePair<float, Color>>();
                    s.Add(new KeyValuePair<float, Color>(0, first));
                    foreach (KeyValuePair<float, Color> st in stops) s.Add(new KeyValuePair<float, Color>((st.Key - t0) / (t1 - t0), st.Value));
                    s.Add(new KeyValuePair<float, Color>(1, last));
                    lb.InterpolationColors = Blend(s, false);
                    lb.WrapMode = WrapMode.TileFlipXY;
                    return lb;
                }
                else
                {
                    float diag = (float)Math.Sqrt((vw * vw + vh * vh) / 2);
                    float cx = GradLen(GradAttr(grad, "cx"), user ? vw / 2 : 0.5f, vw), cy = GradLen(GradAttr(grad, "cy"), user ? vh / 2 : 0.5f, vh);
                    float r = GradLen(GradAttr(grad, "r"), user ? diag / 2 : 0.5f, diag);
                    string fxs = GradAttr(grad, "fx"), fys = GradAttr(grad, "fy");
                    float fx = fxs.Length > 0 ? GradLen(fxs, cx, vw) : cx, fy = fys.Length > 0 ? GradLen(fys, cy, vh) : cy;
                    if (r <= 0) return new SolidBrush(last);
                    // GDI+ paints a radial gradient only inside its circle; SVG continues the last colour beyond it.
                    // Grow the circle until it covers the shape and squeeze the stops into the original radius.
                    float grow = 1;
                    using (Matrix inv = unit.Clone())
                    {
                        if (inv.IsInvertible)
                        {
                            inv.Invert();
                            PointF[] corners = { new PointF(bb.Left, bb.Top), new PointF(bb.Right, bb.Top), new PointF(bb.Left, bb.Bottom), new PointF(bb.Right, bb.Bottom) };
                            inv.TransformPoints(corners);
                            foreach (PointF c in corners)
                                grow = Math.Max(grow, (float)Math.Sqrt((c.X - cx) * (c.X - cx) + (c.Y - cy) * (c.Y - cy)) / r * 1.02f);
                        }
                    }
                    grow = Math.Min(grow, 1000);
                    if (grow > 1)
                    {
                        List<KeyValuePair<float, Color>> squeezed = new List<KeyValuePair<float, Color>>();
                        foreach (KeyValuePair<float, Color> st in stops) squeezed.Add(new KeyValuePair<float, Color>(st.Key / grow, st.Value));
                        squeezed.Add(new KeyValuePair<float, Color>(1, last));
                        stops = squeezed;
                    }
                    PathGradientBrush pb;
                    using (GraphicsPath circle = new GraphicsPath())
                    {
                        circle.AddEllipse(cx - r * grow, cy - r * grow, r * grow * 2, r * grow * 2);
                        circle.Transform(unit);
                        pb = new PathGradientBrush(circle);
                    }
                    PointF[] f = { new PointF(fx, fy) };
                    unit.TransformPoints(f);
                    pb.CenterPoint = f[0];
                    pb.InterpolationColors = Blend(stops, true);
                    return pb;
                }
            }
            finally { unit.Dispose(); }
        }

        static float GradLen(string v, float dflt, float extent)
        {
            v = v.Trim();
            if (v.Length == 0) return dflt;
            if (v.EndsWith("%")) return Num(v.TrimEnd('%'), 0) / 100f * extent;
            return Length(v, dflt, 16);
        }

        static ColorBlend Blend(List<KeyValuePair<float, Color>> stops, bool reverse)
        {
            List<KeyValuePair<float, Color>> s = new List<KeyValuePair<float, Color>>(stops);
            if (s[0].Key > 0) s.Insert(0, new KeyValuePair<float, Color>(0, s[0].Value));
            if (s[s.Count - 1].Key < 1) s.Add(new KeyValuePair<float, Color>(1, s[s.Count - 1].Value));
            ColorBlend cb = new ColorBlend(s.Count);
            for (int i = 0; i < s.Count; i++)
            {
                int j = reverse ? s.Count - 1 - i : i;
                cb.Colors[i] = s[j].Value;
                cb.Positions[i] = Math.Max(0, Math.Min(1, reverse ? 1 - s[j].Key : s[j].Key));
                if (i > 0 && cb.Positions[i] < cb.Positions[i - 1]) cb.Positions[i] = cb.Positions[i - 1];
            }
            cb.Positions[0] = 0; cb.Positions[s.Count - 1] = 1;
            return cb;
        }

        // ------------------------------------------------------------------ text and images

        void Text(Graphics g, XmlElement e, Style s)
        {
            float x = Length(First(e.GetAttribute("x")), 0, s.FontSize), y = Length(First(e.GetAttribute("y")), 0, s.FontSize);
            x += Length(First(e.GetAttribute("dx")), 0, s.FontSize); y += Length(First(e.GetAttribute("dy")), 0, s.FontSize);
            TextRun(g, e, s, ref x, ref y, 0);
        }

        void TextRun(Graphics g, XmlElement e, Style s, ref float x, ref float y, int depth)
        {
            if (depth > 8) return;
            // Anchoring applies to the whole chunk; measure it once, up front.
            if (depth == 0 && s.Anchor != "start")
            {
                string all = Collapse(e.InnerText);
                using (FontFamily ff = Family(s.FontFamily))
                {
                    float w = MeasureRun(g, all, ff, s);
                    x -= s.Anchor == "middle" ? w / 2 : s.Anchor == "end" ? w : 0;
                }
            }
            foreach (XmlNode n in e.ChildNodes)
            {
                if (n.NodeType == XmlNodeType.Text || n.NodeType == XmlNodeType.CDATA || n.NodeType == XmlNodeType.SignificantWhitespace || n.NodeType == XmlNodeType.Whitespace)
                {
                    string t = Collapse(n.Value);
                    if (t.Length == 0) continue;
                    x += Glyphs(g, t, x, y, s);
                    continue;
                }
                XmlElement c = n as XmlElement;
                if (c == null || (c.LocalName != "tspan" && c.LocalName != "a" && c.LocalName != "textPath")) continue;
                bool display; float opacity;
                Style cs = Apply(s, Declarations(c), out display, out opacity);
                if (!display) continue;
                if (opacity < 1) { cs.FillOpacity *= opacity; cs.StrokeOpacity *= opacity; }
                if (c.HasAttribute("x")) x = Length(First(c.GetAttribute("x")), x, cs.FontSize);
                if (c.HasAttribute("y")) y = Length(First(c.GetAttribute("y")), y, cs.FontSize);
                x += Length(First(c.GetAttribute("dx")), 0, cs.FontSize); y += Length(First(c.GetAttribute("dy")), 0, cs.FontSize);
                if (c.HasAttribute("x") && cs.Anchor != "start")
                {
                    using (FontFamily ff = Family(cs.FontFamily))
                    {
                        float w = MeasureRun(g, Collapse(c.InnerText), ff, cs);
                        x -= cs.Anchor == "middle" ? w / 2 : w;
                    }
                }
                TextRun(g, c, cs, ref x, ref y, depth + 1);
            }
        }

        static string First(string list)
        {
            string[] p = list.Split(new[] { ' ', ',', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            return p.Length > 0 ? p[0] : "";
        }

        static string Collapse(string t)
        {
            StringBuilder sb = new StringBuilder(t.Length);
            bool space = false;
            foreach (char ch in t)
            {
                if (ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r') { space = true; continue; }
                if (space && sb.Length > 0) sb.Append(' ');
                else if (space && sb.Length == 0 && t.Length > 0 && (t[0] == ' ')) sb.Append(' ');
                space = false;
                sb.Append(ch);
            }
            if (space) sb.Append(' ');
            return sb.ToString();
        }

        static FontStyle Fs(Style s)
        {
            FontStyle fs = FontStyle.Regular;
            int w;
            if (s.FontWeight == "bold" || s.FontWeight == "bolder" || (int.TryParse(s.FontWeight, out w) && w >= 600)) fs |= FontStyle.Bold;
            if (s.FontStyle == "italic" || s.FontStyle == "oblique") fs |= FontStyle.Italic;
            return fs;
        }

        static FontFamily Family(string list)
        {
            foreach (string raw in list.Split(','))
            {
                string name = raw.Trim().Trim('\'', '"').Trim();
                switch (name.ToLowerInvariant())
                {
                    case "serif": return new FontFamily(GenericFontFamilies.Serif);
                    case "sans-serif": case "system-ui": case "-apple-system": return new FontFamily(GenericFontFamilies.SansSerif);
                    case "monospace": return new FontFamily(GenericFontFamilies.Monospace);
                }
                try
                {
                    FontFamily f = new FontFamily(name);
                    if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) return f;
                    f.Dispose();
                }
                catch { }
            }
            return new FontFamily(GenericFontFamilies.SansSerif);
        }

        static FontStyle Supported(FontFamily ff, FontStyle fs)
        {
            if (ff.IsStyleAvailable(fs)) return fs;
            if (ff.IsStyleAvailable(fs & FontStyle.Bold)) return fs & FontStyle.Bold;
            return FontStyle.Regular;
        }

        static float MeasureRun(Graphics g, string t, FontFamily ff, Style s)
        {
            if (t.Length == 0 || s.FontSize <= 0) return 0;
            using (Font f = new Font(ff, s.FontSize, Supported(ff, Fs(s)), GraphicsUnit.Pixel))
            using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                return g.MeasureString(t, f, PointF.Empty, sf).Width;
            }
        }

        /// <summary>Draws one run of text with its baseline at y and returns its advance.</summary>
        float Glyphs(Graphics g, string t, float x, float y, Style s)
        {
            if (s.FontSize <= 0) return 0;
            using (FontFamily ff = Family(s.FontFamily))
            using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            using (GraphicsPath p = new GraphicsPath())
            {
                FontStyle fs = Supported(ff, Fs(s));
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                float ascent = s.FontSize * ff.GetCellAscent(fs) / ff.GetEmHeight(fs);
                p.AddString(t, ff, (int)fs, s.FontSize, new PointF(x, y - ascent), sf);
                Paint(g, p, s);
                return MeasureRun(g, t, ff, s);
            }
        }

        /// <summary>Only images embedded in the file (data: URIs) are drawn. Linked files and URLs are never opened.</summary>
        void Image(Graphics g, XmlElement e)
        {
            string href = Href(e);
            if (!href.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return;
            int comma = href.IndexOf(',');
            if (comma < 0 || href.LastIndexOf(";base64", comma, StringComparison.OrdinalIgnoreCase) < 0) return;
            if (href.IndexOf("svg", 0, comma, StringComparison.OrdinalIgnoreCase) >= 0) return;
            byte[] data;
            try { data = Convert.FromBase64String(href.Substring(comma + 1).Trim()); } catch { return; }
            using (MemoryStream ms = new MemoryStream(data))
            using (Bitmap img = new Bitmap(ms))
            {
                float x = Length(e.GetAttribute("x"), 0, 16), y = Length(e.GetAttribute("y"), 0, 16);
                float w = Length(e.GetAttribute("width"), img.Width, 16), h = Length(e.GetAttribute("height"), img.Height, 16);
                if (w <= 0 || h <= 0) return;
                RectangleF box = new RectangleF(x, y, w, h);
                GraphicsState st = g.Save();
                g.SetClip(box, CombineMode.Intersect);
                using (Matrix m = ViewBoxTransform(new RectangleF(0, 0, img.Width, img.Height), box, e.GetAttribute("preserveAspectRatio").Trim()))
                    g.MultiplyTransform(m);
                g.DrawImage(img, new RectangleF(0, 0, img.Width, img.Height));
                g.Restore(st);
            }
        }

        // ------------------------------------------------------------------ values

        static Matrix Transform(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            Matrix m = new Matrix();
            int i = 0;
            while (i < s.Length)
            {
                int open = s.IndexOf('(', i);
                if (open < 0) break;
                int close = s.IndexOf(')', open);
                if (close < 0) break;
                string name = s.Substring(i, open - i).Trim(' ', ',', '\t', '\n', '\r');
                float[] a = Numbers(s.Substring(open + 1, close - open - 1));
                {
                    switch (name)
                    {
                        case "matrix": if (a.Length == 6) using (Matrix t = new Matrix(a[0], a[1], a[2], a[3], a[4], a[5])) m.Multiply(t); break;
                        case "translate": if (a.Length >= 1) m.Translate(a[0], a.Length > 1 ? a[1] : 0); break;
                        case "scale": if (a.Length >= 1) m.Scale(a[0], a.Length > 1 ? a[1] : a[0]); break;
                        case "rotate":
                            if (a.Length == 3) m.RotateAt(a[0], new PointF(a[1], a[2]));
                            else if (a.Length >= 1) m.Rotate(a[0]);
                            break;
                        case "skewX": if (a.Length >= 1) m.Shear((float)Math.Tan(a[0] * Math.PI / 180), 0); break;
                        case "skewY": if (a.Length >= 1) m.Shear(0, (float)Math.Tan(a[0] * Math.PI / 180)); break;
                    }
                }
                i = close + 1;
            }
            return m;   // may be singular (e.g. scale(0)); callers that draw check IsInvertible
        }

        internal static float[] Numbers(string s)
        {
            List<float> r = new List<float>();
            int i = 0;
            float f;
            while (NumberAt(s, ref i, out f)) r.Add(f);
            return r.ToArray();
        }

        /// <summary>Reads the next number in an SVG list ("1,2 3-4.5.5e2"), skipping separators. False at the end or on junk.</summary>
        internal static bool NumberAt(string s, ref int i, out float value)
        {
            value = 0;
            if (s == null) return false;
            while (i < s.Length && (s[i] == ' ' || s[i] == ',' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
            if (i >= s.Length) return false;
            int start = i;
            if (s[i] == '+' || s[i] == '-') i++;
            bool digits = false, dot = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (c >= '0' && c <= '9') { digits = true; i++; }
                else if (c == '.' && !dot) { dot = true; i++; }
                else break;
            }
            if (!digits) { i = start; return false; }
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                int save = i; i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                if (i < s.Length && s[i] >= '0' && s[i] <= '9') { while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++; }
                else i = save;
            }
            double d;
            if (!double.TryParse(s.Substring(start, i - start), NumberStyles.Float, Inv, out d)) return false;
            value = (float)d;
            return true;
        }

        static float Num(string s, float dflt)
        {
            int i = 0; float f;
            return NumberAt(s, ref i, out f) ? f : dflt;
        }

        /// <summary>A length in user units (px). Percentages resolve against extent when given, else the default is used.</summary>
        static float Length(string s, float dflt, float fontSize)
        {
            return LengthPct(s, dflt, -1, fontSize);
        }

        static float LengthPct(string s, float dflt, float extent)
        {
            return LengthPct(s, dflt, extent, 16);
        }

        static float LengthPct(string s, float dflt, float extent, float fontSize)
        {
            if (string.IsNullOrEmpty(s)) return dflt;
            s = s.Trim();
            int i = 0; float f;
            if (!NumberAt(s, ref i, out f)) return dflt;
            string unit = s.Substring(i).Trim().ToLowerInvariant();
            switch (unit)
            {
                case "": case "px": return f;
                case "%": return extent >= 0 ? f / 100f * extent : dflt;
                case "pt": return f * 4f / 3f;
                case "pc": return f * 16;
                case "mm": return f * 96f / 25.4f;
                case "cm": return f * 96f / 2.54f;
                case "in": return f * 96;
                case "em": return f * fontSize;
                case "ex": return f * fontSize / 2;
                case "rem": return f * 16;
                default: return f;
            }
        }

        internal static bool ParseColor(string v, out Color c)
        {
            c = Color.Black;
            if (string.IsNullOrEmpty(v)) return false;
            v = v.Trim();
            string lv = v.ToLowerInvariant();
            if (lv == "none" || lv == "transparent") { c = Color.Transparent; return lv == "transparent"; }
            try
            {
                if (lv.StartsWith("#"))
                {
                    string h = lv.Substring(1);
                    if (h.Length == 3 || h.Length == 4)
                    {
                        StringBuilder sb = new StringBuilder();
                        foreach (char ch in h) { sb.Append(ch); sb.Append(ch); }
                        h = sb.ToString();
                    }
                    if (h.Length != 6 && h.Length != 8) return false;
                    int r = Convert.ToInt32(h.Substring(0, 2), 16), g = Convert.ToInt32(h.Substring(2, 2), 16), b = Convert.ToInt32(h.Substring(4, 2), 16);
                    int a = h.Length == 8 ? Convert.ToInt32(h.Substring(6, 2), 16) : 255;
                    c = Color.FromArgb(a, r, g, b);
                    return true;
                }
                if (lv.StartsWith("rgb") || lv.StartsWith("hsl"))
                {
                    int open = lv.IndexOf('('), close = lv.IndexOf(')');
                    if (open < 0 || close < open) return false;
                    string[] parts = lv.Substring(open + 1, close - open - 1).Split(new[] { ',', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3) return false;
                    float a = parts.Length > 3 ? Opac(parts[3]) : 1;
                    if (lv.StartsWith("rgb"))
                    {
                        int[] ch = new int[3];
                        for (int i = 0; i < 3; i++)
                        {
                            float f = parts[i].EndsWith("%") ? Num(parts[i].TrimEnd('%'), 0) * 2.55f : Num(parts[i], 0);
                            ch[i] = (int)Math.Round(Math.Max(0, Math.Min(255, f)));
                        }
                        c = Color.FromArgb((int)Math.Round(a * 255), ch[0], ch[1], ch[2]);
                    }
                    else
                    {
                        float hh = ((Num(parts[0], 0) % 360) + 360) % 360 / 360f, ss = Num(parts[1].TrimEnd('%'), 0) / 100f, ll = Num(parts[2].TrimEnd('%'), 0) / 100f;
                        float q = ll < 0.5f ? ll * (1 + ss) : ll + ss - ll * ss, p = 2 * ll - q;
                        c = Color.FromArgb((int)Math.Round(a * 255), Hue(p, q, hh + 1f / 3), Hue(p, q, hh), Hue(p, q, hh - 1f / 3));
                    }
                    return true;
                }
                Color k = Color.FromName(v);
                if (k.IsKnownColor && !k.IsSystemColor) { c = k; return true; }
                if (lv == "rebeccapurple") { c = Color.FromArgb(102, 51, 153); return true; }
            }
            catch { }
            return false;
        }

        static int Hue(float p, float q, float t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            float v = t < 1f / 6 ? p + (q - p) * 6 * t : t < 0.5f ? q : t < 2f / 3 ? p + (q - p) * (2f / 3 - t) * 6 : p;
            return (int)Math.Round(Math.Max(0, Math.Min(1, v)) * 255);
        }
    }

    /// <summary>SVG path data ("M10 10 h5 a2 2 0 0 1 ...") into a GraphicsPath, arcs converted to curves.</summary>
    static class SvgPath
    {
        public static void Build(GraphicsPath p, string d)
        {
            if (string.IsNullOrEmpty(d)) return;
            int i = 0, guard = 0;
            char cmd = ' ';
            PointF cur = PointF.Empty, start = PointF.Empty, ctrl = PointF.Empty;
            char prev = ' ';
            bool open = false;
            float[] a = new float[7];
            while (i < d.Length && guard++ < 2000000)
            {
                while (i < d.Length && (d[i] == ' ' || d[i] == ',' || d[i] == '\t' || d[i] == '\n' || d[i] == '\r')) i++;
                if (i >= d.Length) break;
                char c = d[i];
                if (char.IsLetter(c) && c != 'e' && c != 'E') { cmd = c; i++; }
                else if (cmd == ' ') return;
                else if (cmd == 'M') cmd = 'L';
                else if (cmd == 'm') cmd = 'l';

                bool rel = char.IsLower(cmd);
                char up = char.ToUpperInvariant(cmd);
                int n = up == 'M' || up == 'L' || up == 'T' ? 2 : up == 'H' || up == 'V' ? 1 : up == 'S' || up == 'Q' ? 4 : up == 'C' ? 6 : up == 'A' ? 7 : 0;
                if (up == 'Z')
                {
                    if (open) p.CloseFigure();
                    open = false; cur = start; prev = 'Z';
                    continue;
                }
                for (int k = 0; k < n; k++)
                {
                    if (up == 'A' && (k == 3 || k == 4))
                    {
                        // flags may be written without separators: "a1 1 0 00 1 1"
                        while (i < d.Length && (d[i] == ' ' || d[i] == ',')) i++;
                        if (i < d.Length && (d[i] == '0' || d[i] == '1')) { a[k] = d[i] - '0'; i++; continue; }
                        return;
                    }
                    if (!SvgDocument.NumberAt(d, ref i, out a[k])) return;
                }
                float ox = rel ? cur.X : 0, oy = rel ? cur.Y : 0;
                switch (up)
                {
                    case 'M':
                        if (open) p.StartFigure();
                        cur = start = new PointF(a[0] + ox, a[1] + oy);
                        open = false;
                        break;
                    case 'L': case 'H': case 'V':
                    {
                        PointF to = up == 'L' ? new PointF(a[0] + ox, a[1] + oy) : up == 'H' ? new PointF(a[0] + ox, cur.Y) : new PointF(cur.X, a[0] + oy);
                        p.AddLine(cur, to); open = true; cur = to;
                        break;
                    }
                    case 'C': case 'S':
                    {
                        PointF c1, c2, to;
                        if (up == 'C') { c1 = new PointF(a[0] + ox, a[1] + oy); c2 = new PointF(a[2] + ox, a[3] + oy); to = new PointF(a[4] + ox, a[5] + oy); }
                        else
                        {
                            char pu = char.ToUpperInvariant(prev);
                            c1 = pu == 'C' || pu == 'S' ? new PointF(2 * cur.X - ctrl.X, 2 * cur.Y - ctrl.Y) : cur;
                            c2 = new PointF(a[0] + ox, a[1] + oy); to = new PointF(a[2] + ox, a[3] + oy);
                        }
                        p.AddBezier(cur, c1, c2, to); open = true;
                        ctrl = c2; cur = to;
                        break;
                    }
                    case 'Q': case 'T':
                    {
                        PointF q, to;
                        if (up == 'Q') { q = new PointF(a[0] + ox, a[1] + oy); to = new PointF(a[2] + ox, a[3] + oy); }
                        else
                        {
                            char pu = char.ToUpperInvariant(prev);
                            q = pu == 'Q' || pu == 'T' ? new PointF(2 * cur.X - ctrl.X, 2 * cur.Y - ctrl.Y) : cur;
                            to = new PointF(a[0] + ox, a[1] + oy);
                        }
                        p.AddBezier(cur, new PointF(cur.X + 2f / 3 * (q.X - cur.X), cur.Y + 2f / 3 * (q.Y - cur.Y)),
                                         new PointF(to.X + 2f / 3 * (q.X - to.X), to.Y + 2f / 3 * (q.Y - to.Y)), to);
                        open = true; ctrl = q; cur = to;
                        break;
                    }
                    case 'A':
                    {
                        PointF to = new PointF(a[5] + ox, a[6] + oy);
                        Arc(p, cur, a[0], a[1], a[2], a[3] != 0, a[4] != 0, to);
                        open = true; cur = to;
                        break;
                    }
                }
                prev = cmd;
            }
        }

        /// <summary>Endpoint arc to centre form (SVG spec, appendix B.2.4), then one cubic per quarter turn or less.</summary>
        static void Arc(GraphicsPath p, PointF from, float rx, float ry, float angle, bool large, bool sweep, PointF to)
        {
            if (from == to) return;
            rx = Math.Abs(rx); ry = Math.Abs(ry);
            if (rx < 1e-6 || ry < 1e-6) { p.AddLine(from, to); return; }
            double phi = angle * Math.PI / 180, cos = Math.Cos(phi), sin = Math.Sin(phi);
            double dx = (from.X - to.X) / 2.0, dy = (from.Y - to.Y) / 2.0;
            double x1 = cos * dx + sin * dy, y1 = -sin * dx + cos * dy;
            double lambda = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry);
            double Rx = rx, Ry = ry;
            if (lambda > 1) { double s = Math.Sqrt(lambda); Rx *= s; Ry *= s; }
            double num = Rx * Rx * Ry * Ry - Rx * Rx * y1 * y1 - Ry * Ry * x1 * x1;
            double den = Rx * Rx * y1 * y1 + Ry * Ry * x1 * x1;
            double co = Math.Sqrt(Math.Max(0, num / den)) * (large == sweep ? -1 : 1);
            double cxp = co * Rx * y1 / Ry, cyp = -co * Ry * x1 / Rx;
            double cx = cos * cxp - sin * cyp + (from.X + to.X) / 2.0, cy = sin * cxp + cos * cyp + (from.Y + to.Y) / 2.0;
            double t1 = Math.Atan2((y1 - cyp) / Ry, (x1 - cxp) / Rx);
            double t2 = Math.Atan2((-y1 - cyp) / Ry, (-x1 - cxp) / Rx);
            double dt = t2 - t1;
            if (sweep && dt < 0) dt += 2 * Math.PI;
            else if (!sweep && dt > 0) dt -= 2 * Math.PI;
            int segs = (int)Math.Ceiling(Math.Abs(dt) / (Math.PI / 2) - 1e-9);
            if (segs < 1) segs = 1;
            double step = dt / segs, k = 4.0 / 3.0 * Math.Tan(step / 4);
            PointF cur = from;
            for (int i = 0; i < segs; i++)
            {
                double a1 = t1 + i * step, a2 = a1 + step;
                double c1x = Math.Cos(a1) - k * Math.Sin(a1), c1y = Math.Sin(a1) + k * Math.Cos(a1);
                double c2x = Math.Cos(a2) + k * Math.Sin(a2), c2y = Math.Sin(a2) - k * Math.Cos(a2);
                PointF q1 = Map(c1x, c1y, Rx, Ry, cos, sin, cx, cy), q2 = Map(c2x, c2y, Rx, Ry, cos, sin, cx, cy);
                PointF end = i == segs - 1 ? to : Map(Math.Cos(a2), Math.Sin(a2), Rx, Ry, cos, sin, cx, cy);
                p.AddBezier(cur, q1, q2, end);
                cur = end;
            }
        }

        static PointF Map(double x, double y, double rx, double ry, double cos, double sin, double cx, double cy)
        {
            x *= rx; y *= ry;
            return new PointF((float)(cos * x - sin * y + cx), (float)(sin * x + cos * y + cy));
        }
    }

    /// <summary>Turns an .svg file into a picture sized for the preview window.</summary>
    static class SvgLoader
    {
        const long MaxBytes = 32L * 1024 * 1024;

        public static View Load(LoadRequest r, FileMeta m, string ext)
        {
            if (m.Size > MaxBytes) return null;
            SvgDocument doc;
            using (FileStream fs = new FileStream(m.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (ext.Equals("svgz", StringComparison.OrdinalIgnoreCase))
                    using (Stream z = new GZipStream(fs, CompressionMode.Decompress))
                    using (Stream capped = new CappedStream(z, MaxBytes * 4))
                        doc = SvgDocument.Load(capped);
                else doc = SvgDocument.Load(fs);
            }
            if (r.Cancelled) return null;

            // Vectors scale freely: small icons are drawn up to a comfortable size instead of being enlarged afterwards.
            float w = doc.Width, h = doc.Height;
            float fit = Math.Min(r.MaxContent.Width / w, r.MaxContent.Height / h);
            float want = Math.Max(1f, Math.Min(fit, Math.Max(w, h) < 480 * r.Scale ? 480 * r.Scale / Math.Max(w, h) : 1f));
            float k = Math.Min(fit, want);
            Bitmap b = doc.Render((int)Math.Round(w * k), (int)Math.Round(h * k));
            string dims = Math.Round(w).ToString("N0") + " × " + Math.Round(h).ToString("N0");
            r.Host.Post(r, delegate { m.Dimensions = dims; r.Host.OnMetaChanged(m); });
            ImageView v = new ImageView(m, b);
            v.Checkerboard = true;
            return v;
        }
    }

    /// <summary>Reads through another stream and fails past a limit, so a tiny .svgz cannot inflate without bound.</summary>
    sealed class CappedStream : Stream
    {
        readonly Stream inner; readonly long limit; long read;
        public CappedStream(Stream s, long max) { inner = s; limit = max; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            read += n;
            if (read > limit) throw new InvalidDataException("Decompressed data is too large");
            return n;
        }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { return read; } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }
}
