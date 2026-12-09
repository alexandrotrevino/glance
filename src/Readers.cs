using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Glance
{
    /// <summary>
    /// Reads Word, Excel and PowerPoint files (the zip-of-XML formats from Office 2007 on) without Office.
    /// Only text, tables and the embedded thumbnail are read. Macros, links, embedded objects and external
    /// references are never run or followed, and every read is capped so a hostile file cannot exhaust memory.
    /// </summary>
    static class OfficeReader
    {
        public static readonly HashSet<string> WordExts = Set("docx docm dotx dotm");
        public static readonly HashSet<string> ExcelExts = Set("xlsx xlsm xltx xltm");
        public static readonly HashSet<string> SlideExts = Set("pptx pptm potx potm ppsx ppsm");

        const int MaxBlocks = 3000, MaxChars = 300000, MaxRows = 5000, MaxCols = 200, MaxStrings = 1000000, MaxStringChars = 32 * 1024 * 1024;
        const long MaxXmlBytes = 256L * 1024 * 1024;

        static HashSet<string> Set(string s)
        {
            return new HashSet<string>(s.Split(' '), StringComparer.OrdinalIgnoreCase);
        }

        public static bool Handles(string ext)
        {
            return WordExts.Contains(ext) || ExcelExts.Contains(ext) || SlideExts.Contains(ext);
        }

        public static View Load(LoadRequest r, FileMeta m, string ext)
        {
            using (FileStream fs = new FileStream(m.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                if (WordExts.Contains(ext)) return Word(r, m, zip);
                if (ExcelExts.Contains(ext)) return Excel(r, m, zip);
                return Slides(r, m, zip);
            }
        }

        // ------------------------------------------------------------------ package plumbing

        static XmlReader Open(ZipArchive zip, string part)
        {
            ZipArchiveEntry e = zip.GetEntry(part.TrimStart('/'));
            if (e == null) return null;
            XmlReaderSettings xs = new XmlReaderSettings();
            xs.DtdProcessing = DtdProcessing.Prohibit;   // OOXML never has a DTD; refusing one rules out entity tricks
            xs.XmlResolver = null;
            xs.IgnoreComments = true;
            xs.IgnoreProcessingInstructions = true;
            xs.MaxCharactersInDocument = MaxXmlBytes;   // guards against zip bombs
            return XmlReader.Create(e.Open(), xs);
        }

        /// <summary>Relationship id to part path, resolved against the folder of the part that owns them.</summary>
        static Dictionary<string, string> Rels(ZipArchive zip, string part)
        {
            Dictionary<string, string> map = new Dictionary<string, string>();
            int slash = part.LastIndexOf('/');
            string dir = slash >= 0 ? part.Substring(0, slash + 1) : "";
            string relPart = dir + "_rels/" + part.Substring(slash + 1) + ".rels";
            using (XmlReader x = Open(zip, relPart))
            {
                if (x == null) return map;
                while (x.Read())
                {
                    if (x.NodeType != XmlNodeType.Element || x.LocalName != "Relationship") continue;
                    if (x.GetAttribute("TargetMode") == "External") continue;
                    string id = x.GetAttribute("Id"), target = x.GetAttribute("Target");
                    if (id == null || target == null) continue;
                    map[id] = Resolve(dir, target);
                }
            }
            return map;
        }

        static string Resolve(string dir, string target)
        {
            if (target.StartsWith("/")) return target.Substring(1);
            List<string> parts = new List<string>(dir.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
            foreach (string p in target.Split('/'))
            {
                if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (p != "." && p.Length > 0) parts.Add(p);
            }
            return string.Join("/", parts.ToArray());
        }

        static string R(XmlReader x, string name)
        {
            // attributes in the relationships namespace, whatever prefix the file uses
            return x.GetAttribute(name, "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                ?? x.GetAttribute(name, "http://purl.oclc.org/ooxml/officeDocument/relationships");
        }

        static string W(XmlReader x, string name)
        {
            for (int i = 0; i < x.AttributeCount; i++)
            {
                x.MoveToAttribute(i);
                if (x.LocalName == name) { string v = x.Value; x.MoveToElement(); return v; }
            }
            x.MoveToElement();
            return null;
        }

        static Bitmap Thumbnail(ZipArchive zip)
        {
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (!e.FullName.StartsWith("docProps/thumbnail", StringComparison.OrdinalIgnoreCase)) continue;
                if (e.Length <= 0 || e.Length > 8 * 1024 * 1024) return null;
                if (e.FullName.EndsWith(".wmf", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".emf", StringComparison.OrdinalIgnoreCase)) return null;
                try
                {
                    using (Stream s = e.Open())
                    using (MemoryStream ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        ms.Position = 0;
                        using (Bitmap b = new Bitmap(ms)) return new Bitmap(b);
                    }
                }
                catch { return null; }
            }
            return null;
        }

        static string Words(int n) { return n.ToString("N0") + (n == 1 ? " word" : " words"); }

        static int CountWords(string s)
        {
            int n = 0; bool inWord = false;
            foreach (char c in s)
            {
                bool w = !char.IsWhiteSpace(c);
                if (w && !inWord) n++;
                inWord = w;
            }
            return n;
        }

        // ------------------------------------------------------------------ Word

        sealed class NumLevel { public string Format, Text; }

        /// <summary>numId -> level -> format, from numbering.xml, so numbered lists show 1. 2. 3. and bullets show bullets.</summary>
        static Dictionary<string, Dictionary<int, NumLevel>> Numbering(ZipArchive zip, string part)
        {
            Dictionary<string, Dictionary<int, NumLevel>> abs = new Dictionary<string, Dictionary<int, NumLevel>>();
            Dictionary<string, string> num = new Dictionary<string, string>();
            using (XmlReader x = Open(zip, part))
            {
                if (x == null) return new Dictionary<string, Dictionary<int, NumLevel>>();
                string curAbs = null, curNum = null; int lvl = -1;
                while (x.Read())
                {
                    if (x.NodeType != XmlNodeType.Element) continue;
                    switch (x.LocalName)
                    {
                        case "abstractNum": curAbs = W(x, "abstractNumId"); curNum = null; if (curAbs != null) abs[curAbs] = new Dictionary<int, NumLevel>(); break;
                        case "num": curNum = W(x, "numId"); curAbs = null; break;
                        case "abstractNumId": if (curNum != null) { string v = W(x, "val"); if (v != null) num[curNum] = v; } break;
                        case "lvl": if (curAbs != null && int.TryParse(W(x, "ilvl"), out lvl)) abs[curAbs][lvl] = new NumLevel(); else lvl = -1; break;
                        case "numFmt": if (curAbs != null && lvl >= 0 && abs[curAbs].ContainsKey(lvl)) abs[curAbs][lvl].Format = W(x, "val"); break;
                        case "lvlText": if (curAbs != null && lvl >= 0 && abs[curAbs].ContainsKey(lvl)) abs[curAbs][lvl].Text = W(x, "val"); break;
                    }
                }
            }
            Dictionary<string, Dictionary<int, NumLevel>> map = new Dictionary<string, Dictionary<int, NumLevel>>();
            foreach (KeyValuePair<string, string> kv in num)
            {
                Dictionary<int, NumLevel> levels;
                if (abs.TryGetValue(kv.Value, out levels)) map[kv.Key] = levels;
            }
            return map;
        }

        /// <summary>
        /// styleId -> heading level (1-3), from the style's outline level or its name ("heading 2", "Title"),
        /// and styleId -> numbering, for list styles such as "List Bullet" that number every paragraph using them.
        /// </summary>
        static Dictionary<string, int> HeadingStyles(ZipArchive zip, string part, out Dictionary<string, KeyValuePair<string, int>> lists)
        {
            Dictionary<string, int> map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            lists = new Dictionary<string, KeyValuePair<string, int>>(StringComparer.OrdinalIgnoreCase);
            using (XmlReader x = Open(zip, part))
            {
                if (x == null) return map;
                string id = null;
                while (x.Read())
                {
                    if (x.NodeType != XmlNodeType.Element) continue;
                    if (x.LocalName == "style") { id = W(x, "type") == "paragraph" ? W(x, "styleId") : null; continue; }
                    if (id == null) continue;
                    if (x.LocalName == "name")
                    {
                        string n = (W(x, "val") ?? "").ToLowerInvariant();
                        if (n == "title") map[id] = 1;
                        else if (n == "subtitle") map[id] = 3;
                        else if (n.StartsWith("heading ")) { int l; if (int.TryParse(n.Substring(8), out l)) map[id] = Math.Min(3, l); }
                    }
                    else if (x.LocalName == "outlineLvl" && !map.ContainsKey(id))
                    {
                        int l; if (int.TryParse(W(x, "val"), out l) && l < 9) map[id] = Math.Min(3, l + 1);
                    }
                    else if (x.LocalName == "numId")
                    {
                        KeyValuePair<string, int> cur; lists.TryGetValue(id, out cur);
                        lists[id] = new KeyValuePair<string, int>(W(x, "val"), cur.Value);
                    }
                    else if (x.LocalName == "ilvl")
                    {
                        KeyValuePair<string, int> cur; lists.TryGetValue(id, out cur); int l; int.TryParse(W(x, "val"), out l);
                        lists[id] = new KeyValuePair<string, int>(cur.Key, l);
                    }
                }
            }
            return map;
        }

        static string Marker(NumLevel lv, int count)
        {
            if (lv == null || lv.Format == null || lv.Format == "bullet") return "•";
            if (lv.Format == "none") return "";
            string n;
            switch (lv.Format)
            {
                case "lowerLetter": n = Letters(count, 'a'); break;
                case "upperLetter": n = Letters(count, 'A'); break;
                case "lowerRoman": n = Roman(count).ToLowerInvariant(); break;
                case "upperRoman": n = Roman(count); break;
                default: n = count.ToString(CultureInfo.InvariantCulture); break;
            }
            string t = lv.Text ?? "%1.";
            int pct = t.IndexOf('%');
            return pct >= 0 && pct + 1 < t.Length ? t.Substring(0, pct) + n + t.Substring(pct + 2) : n + ".";
        }

        static string Letters(int n, char a)
        {
            string s = "";
            for (; n > 0; n = (n - 1) / 26) s = (char)(a + (n - 1) % 26) + s;
            return s;
        }

        static string Roman(int n)
        {
            if (n <= 0 || n >= 4000) return n.ToString(CultureInfo.InvariantCulture);
            string[] r = { "M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I" };
            int[] v = { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < v.Length; i++) while (n >= v[i]) { sb.Append(r[i]); n -= v[i]; }
            return sb.ToString();
        }

        static View Word(LoadRequest r, FileMeta m, ZipArchive zip)
        {
            string main = "word/document.xml";
            using (XmlReader x = Open(zip, "_rels/.rels"))
                if (x != null)
                    while (x.Read())
                        if (x.NodeType == XmlNodeType.Element && x.LocalName == "Relationship" && (x.GetAttribute("Type") ?? "").EndsWith("/officeDocument"))
                            main = Resolve("", x.GetAttribute("Target") ?? main);
            int slash = main.LastIndexOf('/');
            string dir = slash >= 0 ? main.Substring(0, slash + 1) : "";
            Dictionary<string, KeyValuePair<string, int>> styleLists;
            Dictionary<string, int> headings = HeadingStyles(zip, dir + "styles.xml", out styleLists);
            Dictionary<string, Dictionary<int, NumLevel>> numbering = Numbering(zip, dir + "numbering.xml");
            Dictionary<string, int> counters = new Dictionary<string, int>();

            List<Block> blocks = new List<Block>();
            int words = 0, chars = 0;
            bool capped = false;
            using (XmlReader x = Open(zip, main))
            {
                if (x == null) return null;
                List<string> stack = new List<string>();
                StringBuilder para = new StringBuilder();
                string style = null, numId = null; int ilvl = -1, outline = -1;
                int tableDepth = 0;
                bool inText = false;
                List<string[]> table = null; List<string> row = null; StringBuilder cell = null;

                while (!capped && x.Read())
                {
                    if (r.Cancelled) return null;
                    if (inText && IsText(x)) { para.Append(x.Value); continue; }
                    if (x.NodeType == XmlNodeType.Element)
                    {
                        string n = x.LocalName;
                        string parent = stack.Count > 0 ? stack[stack.Count - 1] : "";
                        switch (n)
                        {
                            case "p": para.Length = 0; style = null; numId = null; ilvl = -1; outline = -1; break;
                            case "pStyle": style = W(x, "val"); break;
                            case "numId": numId = W(x, "val"); break;
                            case "ilvl": int.TryParse(W(x, "val"), out ilvl); break;
                            case "outlineLvl": if (parent == "pPr") int.TryParse(W(x, "val"), out outline); break;
                            case "t": inText = parent == "r" && !x.IsEmptyElement; break;   // not delText or instrText: deleted text and field codes stay hidden
                            case "tab": if (parent == "r") para.Append('\t'); break;
                            case "br": case "cr": if (parent == "r") para.Append('\n'); break;
                            case "noBreakHyphen": para.Append('-'); break;
                            case "sym": para.Append('□'); break;
                            case "tbl":
                                if (++tableDepth == 1) table = new List<string[]>();
                                break;
                            case "tr": if (tableDepth == 1) row = new List<string>(); break;
                            case "tc": if (tableDepth == 1) cell = new StringBuilder(); break;
                        }
                        if (!x.IsEmptyElement) stack.Add(n);
                        continue;
                    }
                    if (x.NodeType != XmlNodeType.EndElement) continue;
                    string end = x.LocalName;
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    if (end == "t") inText = false;
                    if (end == "p")
                    {
                        string text = para.ToString();
                        if (tableDepth > 0)
                        {
                            if (cell != null && text.Trim().Length > 0) { if (cell.Length > 0) cell.Append('\n'); cell.Append(text.Trim()); }
                            continue;
                        }
                        if (capped) continue;
                        words += CountWords(text);
                        int level;
                        KeyValuePair<string, int> sl;
                        if (numId == null && style != null && styleLists.TryGetValue(style, out sl) && sl.Key != null) { numId = sl.Key; if (ilvl < 0) ilvl = sl.Value; }
                        if (ilvl < 0) ilvl = 0;
                        if ((style != null && headings.TryGetValue(style, out level)) || (outline >= 0 && outline < 9 && (level = Math.Min(3, outline + 1)) > 0))
                        {
                            if (text.Trim().Length > 0) blocks.Add(Heading(text.Trim(), level));
                        }
                        else if (numId != null && numId != "0")
                        {
                            Dictionary<int, NumLevel> levels; NumLevel lv = null;
                            if (numbering.TryGetValue(numId, out levels)) levels.TryGetValue(ilvl, out lv);
                            string key = numId + "/" + ilvl;
                            int count; counters.TryGetValue(key, out count); counters[key] = ++count;
                            for (int deeper = ilvl + 1; deeper < 9; deeper++) counters.Remove(numId + "/" + deeper);
                            Block b = Block.Of(BlockKind.Bullet, text.Trim());
                            b.Level = ilvl; b.Marker = Marker(lv, count);
                            blocks.Add(b);
                        }
                        else if (style != null && style.IndexOf("quote", StringComparison.OrdinalIgnoreCase) >= 0)
                            blocks.Add(Block.Of(BlockKind.Quote, text.Trim()));
                        else if (text.Trim().Length > 0 || (blocks.Count > 0 && blocks[blocks.Count - 1].Text.Length > 0))
                            blocks.Add(Block.Of(BlockKind.Para, text.TrimEnd()));
                        chars += text.Length;
                        if (blocks.Count >= MaxBlocks || chars >= MaxChars) capped = true;
                    }
                    else if (end == "tc" && tableDepth == 1 && row != null && cell != null) row.Add(cell.ToString());
                    else if (end == "tr" && tableDepth == 1 && table != null && row != null && table.Count < 500) table.Add(row.ToArray());
                    else if (end == "tbl" && --tableDepth == 0 && table != null)
                    {
                        if (!capped && table.Count > 0) { Block b = Block.Of(BlockKind.Table, ""); b.Rows = table; blocks.Add(b); }
                        table = null;
                    }
                }
            }
            Trim(blocks);
            if (blocks.Count == 0) blocks.Add(Block.Of(BlockKind.Caption, "This document has no text."));
            return DocView.Make(r, m, blocks, capped ? "More than " + Words(words) : Words(words), capped ? "Showing the beginning of the document" : null);
        }

        static Block Heading(string text, int level)
        {
            Block b = Block.Of(BlockKind.Heading, text);
            b.Level = level;
            return b;
        }

        static void Trim(List<Block> blocks)
        {
            while (blocks.Count > 0 && blocks[blocks.Count - 1].Kind == BlockKind.Para && blocks[blocks.Count - 1].Text.Trim().Length == 0)
                blocks.RemoveAt(blocks.Count - 1);
        }

        // ------------------------------------------------------------------ PowerPoint

        static View Slides(LoadRequest r, FileMeta m, ZipArchive zip)
        {
            string pres = "ppt/presentation.xml";
            Dictionary<string, string> rels = Rels(zip, pres);
            List<string> order = new List<string>();
            using (XmlReader x = Open(zip, pres))
            {
                if (x == null) return null;
                while (x.Read())
                    if (x.NodeType == XmlNodeType.Element && x.LocalName == "sldId")
                    {
                        string target, id = R(x, "id");
                        if (id != null && rels.TryGetValue(id, out target)) order.Add(target);
                    }
            }

            List<Block> blocks = new List<Block>();
            Bitmap thumb = Thumbnail(zip);
            if (thumb != null) { Block tb = Block.Of(BlockKind.Image, ""); tb.Image = thumb; blocks.Add(tb); }
            int chars = 0, shown = 0;
            for (int i = 0; i < order.Count; i++)
            {
                if (r.Cancelled) { foreach (Block b in blocks) if (b.Image != null) b.Image.Dispose(); return null; }
                if (blocks.Count >= MaxBlocks || chars >= MaxChars) break;
                blocks.Add(Block.Of(BlockKind.Caption, "Slide " + (i + 1)));
                int before = blocks.Count;
                chars += Slide(zip, order[i], blocks);
                if (blocks.Count == before) blocks.Add(Block.Of(BlockKind.Para, "(No text on this slide)"));
                shown++;
            }
            if (order.Count == 0) blocks.Add(Block.Of(BlockKind.Caption, "This presentation has no slides."));
            string status = order.Count.ToString("N0") + (order.Count == 1 ? " slide" : " slides");
            return DocView.Make(r, m, blocks, status, shown < order.Count ? "Showing the text of " + shown + " of " + order.Count + " slides" : "Slide text");
        }

        /// <summary>Adds one slide's text: titles as headings, body placeholders as bullets, tables as tables. Returns characters read.</summary>
        static int Slide(ZipArchive zip, string part, List<Block> blocks)
        {
            int chars = 0;
            using (XmlReader x = Open(zip, part))
            {
                if (x == null) return 0;
                string ph = null; bool inShape = false;
                StringBuilder para = new StringBuilder();
                int lvl = 0, shapeDepth = 0, tableDepth = 0;
                List<string[]> table = null; List<string> row = null; StringBuilder cell = null;
                bool inText = false;
                while (x.Read())
                {
                    if (inText && IsText(x)) { para.Append(x.Value); continue; }
                    if (x.NodeType == XmlNodeType.Element)
                    {
                        switch (x.LocalName)
                        {
                            case "sp": if (!x.IsEmptyElement) { inShape = true; shapeDepth = x.Depth; ph = null; } break;
                            case "ph": if (inShape) ph = x.GetAttribute("type") ?? "body"; break;
                            case "p": para.Length = 0; lvl = 0; break;
                            case "pPr": int.TryParse(x.GetAttribute("lvl"), out lvl); break;
                            case "t": inText = !x.IsEmptyElement; break;
                            case "br": para.Append('\n'); break;
                            case "tbl": if (++tableDepth == 1) table = new List<string[]>(); break;
                            case "tr": if (tableDepth == 1) row = new List<string>(); break;
                            case "tc": if (tableDepth == 1) cell = new StringBuilder(); break;
                        }
                        continue;
                    }
                    if (x.NodeType != XmlNodeType.EndElement) continue;
                    switch (x.LocalName)
                    {
                        case "t": inText = false; break;
                        case "sp": if (x.Depth == shapeDepth) { inShape = false; ph = null; } break;
                        case "p":
                        {
                            string text = para.ToString().Trim();
                            chars += text.Length;
                            if (text.Length == 0) break;
                            if (tableDepth > 0) { if (cell != null) { if (cell.Length > 0) cell.Append('\n'); cell.Append(text); } break; }
                            if (ph == "title" || ph == "ctrTitle") blocks.Add(Heading(text, 2));
                            else if (ph == "subTitle") blocks.Add(Block.Of(BlockKind.Para, text));
                            else if (ph == "body" || (ph != null && ph != "sldNum" && ph != "dt" && ph != "ftr" && ph != "hdr"))
                            {
                                Block b = Block.Of(BlockKind.Bullet, text); b.Level = lvl; b.Marker = "•"; blocks.Add(b);
                            }
                            else if (ph == null) blocks.Add(Block.Of(BlockKind.Para, text));
                            break;
                        }
                        case "tc": if (tableDepth == 1 && row != null && cell != null) row.Add(cell.ToString()); break;
                        case "tr": if (tableDepth == 1 && table != null && row != null && table.Count < 200) table.Add(row.ToArray()); break;
                        case "tbl":
                            if (--tableDepth == 0 && table != null && table.Count > 0) { Block b = Block.Of(BlockKind.Table, ""); b.Rows = table; blocks.Add(b); }
                            break;
                    }
                }
            }
            return chars;
        }

        // ------------------------------------------------------------------ Excel

        static View Excel(LoadRequest r, FileMeta m, ZipArchive zip)
        {
            string wb = "xl/workbook.xml";
            Dictionary<string, string> rels = Rels(zip, wb);
            List<KeyValuePair<string, string>> order = new List<KeyValuePair<string, string>>();
            bool date1904 = false;
            using (XmlReader x = Open(zip, wb))
            {
                if (x == null) return null;
                while (x.Read())
                {
                    if (x.NodeType != XmlNodeType.Element) continue;
                    if (x.LocalName == "workbookPr") date1904 = x.GetAttribute("date1904") == "1" || x.GetAttribute("date1904") == "true";
                    if (x.LocalName != "sheet") continue;
                    string state = x.GetAttribute("state"), target, id = R(x, "id");
                    if (state == "hidden" || state == "veryHidden") continue;
                    if (id != null && rels.TryGetValue(id, out target)) order.Add(new KeyValuePair<string, string>(x.GetAttribute("name"), target));
                }
            }
            if (order.Count == 0) return null;
            string[] strings = SharedStrings(zip, r);
            if (r.Cancelled) return null;
            NumberFormats fmt = NumberFormats.Read(zip);
            fmt.Date1904 = date1904;

            List<Sheet> sheets = new List<Sheet>();
            foreach (KeyValuePair<string, string> s in order)
            {
                if (r.Cancelled || sheets.Count >= 64) break;
                Sheet sh = ReadSheet(zip, s.Value, strings, fmt, r);
                if (sh == null) continue;
                sh.Name = s.Key;
                sheets.Add(sh);
            }
            if (sheets.Count == 0) return null;
            return new SheetView(m, sheets);
        }

        static string[] SharedStrings(ZipArchive zip, LoadRequest r)
        {
            List<string> list = new List<string>();
            using (XmlReader x = Open(zip, "xl/sharedStrings.xml"))
            {
                if (x == null) return new string[0];
                StringBuilder sb = new StringBuilder();
                bool inSi = false, inText = false, inPhonetic = false;
                long total = 0;
                while (x.Read() && list.Count < MaxStrings && total < MaxStringChars)
                {
                    if (inText && IsText(x)) { if (sb.Length < 32768) { sb.Append(x.Value); total += x.Value.Length; } continue; }
                    if (x.NodeType == XmlNodeType.Element)
                    {
                        if (x.LocalName == "si") { sb.Length = 0; inSi = !x.IsEmptyElement; if (!inSi) list.Add(""); }
                        else if (x.LocalName == "rPh") inPhonetic = !x.IsEmptyElement;   // phonetic guides are not shown in cells
                        else if (x.LocalName == "t") inText = inSi && !inPhonetic && !x.IsEmptyElement;
                    }
                    else if (x.NodeType == XmlNodeType.EndElement)
                    {
                        if (x.LocalName == "t") inText = false;
                        else if (x.LocalName == "rPh") inPhonetic = false;
                        else if (x.LocalName == "si") { list.Add(sb.ToString()); inSi = false; if ((list.Count & 4095) == 0 && r.Cancelled) break; }
                    }
                }
            }
            return list.ToArray();
        }

        static int ColumnIndex(string cellRef)
        {
            if (string.IsNullOrEmpty(cellRef)) return -1;
            int c = 0, i = 0;
            while (i < cellRef.Length && char.IsLetter(cellRef[i])) { c = c * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1); i++; }
            return i == 0 ? -1 : c - 1;
        }

        static Sheet ReadSheet(ZipArchive zip, string part, string[] strings, NumberFormats fmt, LoadRequest r)
        {
            Sheet sh = new Sheet();
            int totalRows = 0;
            bool truncated = false;
            using (XmlReader x = Open(zip, part))
            {
                if (x == null) return null;
                string[] row = null; bool[] num = null;
                int rowIndex = -1, col = -1, style = 0;
                string type = null;
                StringBuilder value = new StringBuilder();
                bool stop = false, hasValue = false, inValue = false, inInline = false, inPhonetic = false;
                while (!stop && x.Read())
                {
                    if (inValue && IsText(x)) { if (value.Length < 32768) value.Append(x.Value); continue; }
                    if (x.NodeType == XmlNodeType.Element)
                    {
                        switch (x.LocalName)
                        {
                            case "dimension":
                            {
                                string rf = x.GetAttribute("ref") ?? "";
                                int colon = rf.IndexOf(':');
                                string last = colon >= 0 ? rf.Substring(colon + 1) : rf;
                                int digits = 0; while (digits < last.Length && char.IsLetter(last[digits])) digits++;
                                int.TryParse(last.Substring(digits), out totalRows);
                                break;
                            }
                            case "row":
                            {
                                int rn;
                                int next = int.TryParse(x.GetAttribute("r"), out rn) ? rn - 1 : rowIndex + 1;
                                if (next >= MaxRows) { stop = truncated = true; break; }
                                while (sh.Rows.Count < next) { sh.Rows.Add(new string[0]); sh.Numeric.Add(new bool[0]); }
                                rowIndex = next;
                                row = new string[MaxCols]; num = new bool[MaxCols];
                                col = -1;
                                if (x.IsEmptyElement) { sh.Rows.Add(new string[0]); sh.Numeric.Add(new bool[0]); row = null; }
                                break;
                            }
                            case "c":
                            {
                                int ci = ColumnIndex(x.GetAttribute("r"));
                                col = ci >= 0 ? ci : col + 1;
                                type = x.GetAttribute("t");
                                int.TryParse(x.GetAttribute("s"), out style);
                                value.Length = 0; hasValue = false;
                                break;
                            }
                            case "v": inValue = !x.IsEmptyElement; hasValue = true; break;
                            case "is": inInline = !x.IsEmptyElement; hasValue = true; break;
                            case "rPh": inPhonetic = !x.IsEmptyElement; break;
                            case "t": if (inInline && !inPhonetic) inValue = !x.IsEmptyElement; break;
                        }
                        continue;
                    }
                    if (x.NodeType != XmlNodeType.EndElement) continue;
                    switch (x.LocalName)
                    {
                        case "v": case "t": inValue = false; break;
                        case "is": inInline = false; break;
                        case "rPh": inPhonetic = false; break;
                    }
                    if (x.LocalName == "c" && row != null && col >= 0 && col < MaxCols && hasValue)
                    {
                        bool isNum;
                        row[col] = CellText(type, value.ToString(), style, strings, fmt, out isNum);
                        num[col] = isNum;
                    }
                    else if (x.LocalName == "row" && row != null)
                    {
                        int used = row.Length;
                        while (used > 0 && string.IsNullOrEmpty(row[used - 1])) used--;
                        Array.Resize(ref row, used); Array.Resize(ref num, used);
                        sh.Rows.Add(row); sh.Numeric.Add(num);
                        if (used > sh.Cols) sh.Cols = used;
                        row = null;
                        if ((sh.Rows.Count & 255) == 0 && r.Cancelled) return null;
                    }
                }
            }
            while (sh.Rows.Count > 0 && sh.Rows[sh.Rows.Count - 1].Length == 0) { sh.Rows.RemoveAt(sh.Rows.Count - 1); sh.Numeric.RemoveAt(sh.Numeric.Count - 1); }
            if (truncated)
                sh.Note = "First " + sh.Rows.Count.ToString("N0") + (totalRows > sh.Rows.Count ? " of " + totalRows.ToString("N0") : "") + " rows";
            if (sh.Cols == 0) sh.Cols = 1;
            if (sh.Rows.Count == 0) { sh.Rows.Add(new string[0]); sh.Numeric.Add(new bool[0]); }
            return sh;
        }

        static bool IsText(XmlReader x)
        {
            XmlNodeType t = x.NodeType;
            return t == XmlNodeType.Text || t == XmlNodeType.CDATA || t == XmlNodeType.SignificantWhitespace || t == XmlNodeType.Whitespace;
        }

        static string CellText(string type, string v, int style, string[] strings, NumberFormats fmt, out bool numeric)
        {
            numeric = false;
            switch (type)
            {
                case "s": { int i; return int.TryParse(v, out i) && i >= 0 && i < strings.Length ? strings[i] : ""; }
                case "b": return v == "1" ? "TRUE" : "FALSE";
                case "e": case "str": case "inlineStr": return v;
            }
            double d;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return v;
            numeric = true;
            return fmt.Format(d, style);
        }

        /// <summary>Just enough of Excel's number formats to show dates as dates, percentages as percentages and fixed decimals.</summary>
        sealed class NumberFormats
        {
            readonly List<int> xfToFmt = new List<int>();
            readonly Dictionary<int, string> custom = new Dictionary<int, string>();
            public bool Date1904;

            public static NumberFormats Read(ZipArchive zip)
            {
                NumberFormats f = new NumberFormats();
                using (XmlReader x = Open(zip, "xl/styles.xml"))
                {
                    if (x == null) return f;
                    bool inXfs = false;
                    while (x.Read())
                    {
                        if (x.NodeType == XmlNodeType.EndElement && x.LocalName == "cellXfs") inXfs = false;
                        if (x.NodeType != XmlNodeType.Element) continue;
                        if (x.LocalName == "numFmt")
                        {
                            int id; if (int.TryParse(x.GetAttribute("numFmtId"), out id)) f.custom[id] = x.GetAttribute("formatCode") ?? "";
                        }
                        else if (x.LocalName == "cellXfs") inXfs = !x.IsEmptyElement;
                        else if (x.LocalName == "xf" && inXfs)
                        {
                            int id; int.TryParse(x.GetAttribute("numFmtId"), out id); f.xfToFmt.Add(id);
                        }
                    }
                }
                return f;
            }

            static readonly Dictionary<int, string> Builtin = new Dictionary<int, string> {
                { 1, "0" }, { 2, "0.00" }, { 3, "#,##0" }, { 4, "#,##0.00" }, { 9, "0%" }, { 10, "0.00%" }, { 11, "0.00E+00" },
                { 14, "d" }, { 15, "d" }, { 16, "d" }, { 17, "d" }, { 18, "t" }, { 19, "t" }, { 20, "t" }, { 21, "t" }, { 22, "g" },
                { 37, "#,##0" }, { 38, "#,##0" }, { 39, "#,##0.00" }, { 40, "#,##0.00" }, { 45, "t" }, { 46, "t" }, { 47, "t" }, { 49, "@" } };

            public string Format(double v, int style)
            {
                int id = style >= 0 && style < xfToFmt.Count ? xfToFmt[style] : 0;
                string code;
                if (!custom.TryGetValue(id, out code) && !Builtin.TryGetValue(id, out code)) code = "General";
                string kind = DateKind(code);
                if (kind != null && v >= 0 && v < 2958466)
                {
                    try
                    {
                        DateTime t = DateTime.FromOADate(Date1904 ? v + 1462 : v);
                        return kind == "t" ? t.ToString(v >= 1 ? "g" : "T", CultureInfo.CurrentCulture) : t.ToString(kind == "g" ? "g" : "d", CultureInfo.CurrentCulture);
                    }
                    catch { }
                }
                if (code.IndexOf('%') >= 0) { int pd = Decimals(code); return (v * 100).ToString(pd > 0 ? "0." + new string('0', pd) : "0", CultureInfo.CurrentCulture) + "%"; }
                if (code.IndexOf("E+", StringComparison.OrdinalIgnoreCase) >= 0) return v.ToString("0.00E+00", CultureInfo.CurrentCulture);
                if (code == "General" || code == "@") return Math.Abs(v) >= 1e15 || (v != 0 && Math.Abs(v) < 1e-9) ? v.ToString("G10", CultureInfo.CurrentCulture) : Math.Round(v, 10).ToString("0.##########", CultureInfo.CurrentCulture);
                int dec = Decimals(code);
                bool group = code.Contains("#,##") || code.Contains("#,0");
                return v.ToString((group ? "#,##0" : "0") + (dec > 0 ? "." + new string('0', dec) : ""), CultureInfo.CurrentCulture);
            }

            static int Decimals(string code)
            {
                int dot = code.IndexOf('.');
                if (dot < 0) return 0;
                int n = 0;
                for (int i = dot + 1; i < code.Length && (code[i] == '0' || code[i] == '#'); i++) n++;
                return n;
            }

            /// <summary>"d", "t" or "g" (date, time, both) if the format shows a date or time, else null.</summary>
            static string DateKind(string code)
            {
                if (code == "d" || code == "t" || code == "g") return code;
                StringBuilder sb = new StringBuilder();
                bool quote = false, bracket = false;
                foreach (char c in code)
                {
                    if (c == '"') { quote = !quote; continue; }
                    if (quote) continue;
                    if (c == '[') { bracket = true; continue; }
                    if (c == ']') { bracket = false; continue; }
                    if (!bracket && c != '\\') sb.Append(char.ToLowerInvariant(c));
                }
                string s = sb.ToString();
                int sc = s.IndexOf(';');
                if (sc >= 0) s = s.Substring(0, sc);
                if (s.Contains("general")) return null;
                bool date = s.IndexOfAny(new[] { 'y', 'd' }) >= 0, time = s.IndexOfAny(new[] { 'h', 's' }) >= 0;
                if (!date && !time && s.Contains("m") && !s.Contains("0") && !s.Contains("#")) date = true;
                return date && time ? "g" : date ? "d" : time ? "t" : null;
            }
        }
    }

    /// <summary>
    /// HTML as a reader view: the page's text, headings, lists, tables and code, laid out by Glance itself.
    /// No browser engine is involved, so scripts never run and nothing is fetched (no images, styles,
    /// fonts, frames or tracking pixels). For a page that is all script and no text, the caller shows the source.
    /// </summary>
    static class HtmlReader
    {
        public static readonly HashSet<string> Exts = new HashSet<string>(new[] { "html", "htm", "xhtml", "shtml" }, StringComparer.OrdinalIgnoreCase);

        const int MaxBytes = 4 * 1024 * 1024, MaxBlocks = 3000;

        static readonly HashSet<string> Skip = new HashSet<string>(new[] {
            "script", "style", "template", "svg", "math", "iframe", "object", "embed", "canvas", "audio", "video",
            "select", "datalist", "head", "noembed", "noframes" });
        static readonly HashSet<string> BlockTags = new HashSet<string>(new[] {
            "p", "div", "section", "article", "header", "footer", "main", "nav", "aside", "address", "figure", "figcaption",
            "form", "fieldset", "details", "summary", "dl", "dt", "dd", "center", "body", "html", "legend", "caption", "hgroup",
            "h1", "h2", "h3", "h4", "h5", "h6", "li", "ul", "ol", "blockquote", "pre", "table", "tr", "hr", "br", "label" });
        static readonly HashSet<string> Void = new HashSet<string>(new[] {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr" });

        public static View Load(LoadRequest r, FileMeta m)
        {
            byte[] buf;
            int n;
            long total;
            using (FileStream fs = new FileStream(m.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                total = fs.Length;
                buf = new byte[(int)Math.Min(total, MaxBytes)];
                n = 0;
                while (n < buf.Length) { int got = fs.Read(buf, n, buf.Length - n); if (got <= 0) break; n += got; }
            }
            string html = Decode(buf, n);
            string title;
            int words;
            List<Block> blocks = Parse(html, r, out title, out words);
            if (blocks == null || words < 3) return null;   // a script-only shell: let the caller show the source instead
            if (!string.IsNullOrEmpty(title)) blocks.Insert(0, Heading(title, 1));
            string note = total > n ? "Reader view of the first " + FileMeta.Bytes(n) : "Reader view · scripts and web content not loaded";
            return DocView.Make(r, m, blocks, words.ToString("N0") + (words == 1 ? " word" : " words"), note);
        }

        static Block Heading(string t, int level) { Block b = Block.Of(BlockKind.Heading, t); b.Level = level; return b; }

        static string Decode(byte[] b, int n)
        {
            if (n >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, n - 3);
            if (n >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, n - 2);
            if (n >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, n - 2);
            string head = Encoding.ASCII.GetString(b, 0, Math.Min(n, 4096));
            Match cs = Regex.Match(head, "charset\\s*=\\s*[\"']?([A-Za-z0-9_\\-:.]+)", RegexOptions.IgnoreCase);
            if (cs.Success && !cs.Groups[1].Value.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            {
                try { return Encoding.GetEncoding(cs.Groups[1].Value).GetString(b, 0, n); } catch { }
            }
            try { return new UTF8Encoding(false, true).GetString(b, 0, n); }
            catch (DecoderFallbackException) { return Encoding.Default.GetString(b, 0, n); }
        }

        sealed class State
        {
            public List<Block> Blocks = new List<Block>();
            public StringBuilder Text = new StringBuilder();
            public BlockKind Kind = BlockKind.Para;
            public int Level;
            public string Marker;
            public int Pre, Quote;
            public List<int> Lists = new List<int>();     // per open list: next number, or -1 for bullets
            public List<string[]> Table; public List<string> Row; StringBuilder cellSaved;
            public bool InCell;
            public int Words;

            public void Flush()
            {
                string t = Pre > 0 ? Text.ToString().Trim('\n', '\r') : Text.ToString().Trim();
                Text.Length = 0;
                if (InCell) { cellSaved = cellSaved ?? new StringBuilder(); if (t.Length > 0) { if (cellSaved.Length > 0) cellSaved.Append(' '); cellSaved.Append(t); } return; }
                BlockKind k = Kind;
                if (t.Length == 0 || Blocks.Count >= MaxBlocks) return;
                if (k == BlockKind.Para && Quote > 0) k = BlockKind.Quote;
                Block b = Block.Of(k, t);
                b.Level = Level; b.Marker = Marker;
                Blocks.Add(b);
                Words += CountWords(t);
                Marker = null;
                if (k != BlockKind.Bullet) { Kind = Pre > 0 ? BlockKind.Code : BlockKind.Para; Level = 0; }
            }

            public void StartCell() { Flush(); InCell = true; cellSaved = new StringBuilder(); }
            public void EndCell()
            {
                if (!InCell) return;
                Flush();
                InCell = false;
                if (Row != null) Row.Add(cellSaved.ToString());
                cellSaved = null;
            }

            static int CountWords(string s)
            {
                int n = 0; bool w = false;
                foreach (char c in s) { bool on = !char.IsWhiteSpace(c); if (on && !w) n++; w = on; }
                return n;
            }
        }

        static List<Block> Parse(string html, LoadRequest r, out string title, out int words)
        {
            title = null;
            State s = new State();
            int i = 0, len = html.Length;
            while (i < len)
            {
                if ((i & 0xFFFF) == 0 && r.Cancelled) { words = 0; return null; }
                char c = html[i];
                if (c != '<')
                {
                    int next = html.IndexOf('<', i);
                    if (next < 0) next = len;
                    Append(s, WebUtility.HtmlDecode(html.Substring(i, next - i)));
                    i = next;
                    continue;
                }
                if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                {
                    int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? len : end + 3; continue;
                }
                if (i + 1 < len && (html[i + 1] == '!' || html[i + 1] == '?'))
                {
                    if (string.CompareOrdinal(html, i, "<![CDATA[", 0, 9) == 0)
                    {
                        int end = html.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                        if (end < 0) end = len;
                        Append(s, html.Substring(i + 9, end - i - 9));
                        i = Math.Min(len, end + 3); continue;
                    }
                    int gt = html.IndexOf('>', i);
                    i = gt < 0 ? len : gt + 1; continue;
                }
                bool closing = i + 1 < len && html[i + 1] == '/';
                int ns = i + (closing ? 2 : 1), ne = ns;
                while (ne < len && (char.IsLetterOrDigit(html[ne]) || html[ne] == '-' || html[ne] == ':')) ne++;
                if (ne == ns) { Append(s, "<"); i++; continue; }   // a bare "<" in text
                string tag = html.Substring(ns, ne - ns).ToLowerInvariant();
                int tagEnd = TagEnd(html, ne);
                string attrs = html.Substring(ne, Math.Max(0, tagEnd - ne));
                i = tagEnd < len ? tagEnd + 1 : len;
                bool selfClosing = attrs.EndsWith("/");

                if (!closing && tag == "title" && title == null)
                {
                    int end = html.IndexOf("</title", i, StringComparison.OrdinalIgnoreCase);
                    if (end < 0) end = len;
                    title = Regex.Replace(WebUtility.HtmlDecode(html.Substring(i, end - i)), "\\s+", " ").Trim();
                    i = end; continue;
                }
                if (!closing && Skip.Contains(tag) && !selfClosing)
                {
                    // Skip the element's contents without interpreting them.
                    if (tag == "head") continue;   // still read <title> inside it; other head content is never text
                    int end = html.IndexOf("</" + tag, i, StringComparison.OrdinalIgnoreCase);
                    if (end < 0) { i = len; continue; }
                    int gt = html.IndexOf('>', end);
                    i = gt < 0 ? len : gt + 1;
                    continue;
                }
                if (closing) Close(s, tag); else Open(s, tag, attrs);
                if (!closing && (selfClosing || Void.Contains(tag)) && !Void.Contains(tag)) Close(s, tag);
            }
            s.Flush();
            if (s.Table != null) EndTable(s);
            words = s.Words;
            return s.Blocks;
        }

        static int TagEnd(string html, int from)
        {
            char q = '\0';
            for (int j = from; j < html.Length; j++)
            {
                char c = html[j];
                if (q != '\0') { if (c == q) q = '\0'; continue; }
                if (c == '"' || c == '\'') q = c;
                else if (c == '>') return j;
            }
            return html.Length;
        }

        static string Attr(string attrs, string name)
        {
            Match m = Regex.Match(attrs, "(?:^|\\s)" + name + "\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        }

        static void Append(State s, string t)
        {
            if (t.Length == 0) return;
            if (s.Pre > 0) { s.Text.Append(t.Replace("\r\n", "\n").Replace("\t", "    ")); return; }
            foreach (char c in t)
            {
                if (char.IsWhiteSpace(c) && c != '\u00A0')
                {
                    if (s.Text.Length > 0 && s.Text[s.Text.Length - 1] != ' ' && s.Text[s.Text.Length - 1] != '\n') s.Text.Append(' ');
                }
                else s.Text.Append(c);
            }
        }

        static void Open(State s, string tag, string attrs)
        {
            if (tag == "br") { if (s.Pre > 0) s.Text.Append('\n'); else { TrimEndSpace(s.Text); s.Text.Append('\n'); } return; }
            if (tag == "img")
            {
                string alt = Attr(attrs, "alt");
                if (!string.IsNullOrEmpty(alt)) Append(s, " [" + alt.Trim() + "] ");
                return;
            }
            if (tag == "input")
            {
                string v = Attr(attrs, "value") ?? Attr(attrs, "placeholder");
                if (!string.IsNullOrEmpty(v)) Append(s, " [" + v.Trim() + "] ");
                return;
            }
            if (tag == "td" || tag == "th") { if (s.Table != null) s.StartCell(); else s.Flush(); return; }
            if (tag == "tr") { if (s.Table != null) { s.EndCell(); EndRow(s); s.Row = new List<string>(); } else s.Flush(); return; }
            if (tag == "table")
            {
                if (s.Table != null) { s.Flush(); return; }   // nested table: its text joins the current cell
                s.Flush();
                s.Table = new List<string[]>();
                return;
            }
            if (!BlockTags.Contains(tag)) return;
            s.Flush();
            switch (tag)
            {
                case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                    s.Kind = BlockKind.Heading; s.Level = Math.Min(3, tag[1] - '0'); break;
                case "ul": case "ol":
                    int start = 1;
                    if (tag == "ol") { string st = Attr(attrs, "start"); if (st != null) int.TryParse(st, out start); }
                    s.Lists.Add(tag == "ol" ? start : -1); break;
                case "li":
                    s.Kind = BlockKind.Bullet; s.Level = Math.Max(0, s.Lists.Count - 1);
                    if (s.Lists.Count > 0 && s.Lists[s.Lists.Count - 1] >= 0) { s.Marker = s.Lists[s.Lists.Count - 1] + "."; s.Lists[s.Lists.Count - 1]++; }
                    else s.Marker = "•";
                    break;
                case "pre": s.Pre++; s.Kind = BlockKind.Code; break;
                case "blockquote": s.Quote++; break;
                case "hr": s.Blocks.Add(Block.Of(BlockKind.Rule, "")); break;
                case "dt": s.Kind = BlockKind.Heading; s.Level = 3; break;
            }
        }

        static void Close(State s, string tag)
        {
            if (tag == "td" || tag == "th") { if (s.Table != null) s.EndCell(); return; }
            if (tag == "tr") { if (s.Table != null) { s.EndCell(); EndRow(s); } return; }
            if (tag == "table") { if (s.Table != null && !s.InCell) EndTable(s); else s.Flush(); return; }
            if (!BlockTags.Contains(tag)) return;
            s.Flush();
            switch (tag)
            {
                case "ul": case "ol": if (s.Lists.Count > 0) s.Lists.RemoveAt(s.Lists.Count - 1); s.Kind = s.Lists.Count > 0 ? BlockKind.Bullet : BlockKind.Para; break;
                case "li": s.Kind = s.Lists.Count > 0 ? BlockKind.Bullet : BlockKind.Para; s.Level = Math.Max(0, s.Lists.Count - 1); s.Marker = null; break;
                case "pre": if (s.Pre > 0) s.Pre--; s.Kind = BlockKind.Para; break;
                case "blockquote": if (s.Quote > 0) s.Quote--; break;
                default: if (s.Kind == BlockKind.Heading) { s.Kind = BlockKind.Para; s.Level = 0; } break;
            }
        }

        static void EndRow(State s)
        {
            if (s.Row != null && s.Row.Count > 0 && s.Table.Count < 1000) s.Table.Add(s.Row.ToArray());
            s.Row = null;
        }

        static void EndTable(State s)
        {
            s.EndCell(); EndRow(s);
            List<string[]> t = s.Table;
            s.Table = null;
            if (t.Count == 0) return;
            // Layout tables (one column, or one row) read better as plain paragraphs.
            int cols = 0; foreach (string[] row in t) cols = Math.Max(cols, row.Length);
            if (cols <= 1 || t.Count == 1)
            {
                foreach (string[] row in t) foreach (string c in row) if (c.Trim().Length > 0) { s.Text.Append(c); s.Flush(); }
                return;
            }
            Block b = Block.Of(BlockKind.Table, "");
            b.Rows = t;
            s.Blocks.Add(b);
        }

        static void TrimEndSpace(StringBuilder sb)
        {
            while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
        }
    }

    /// <summary>
    /// Google Drive for desktop shows Docs, Sheets and Slides as small shortcut files (.gdoc, .gsheet, ...).
    /// The content lives in Google's cloud, so the preview is an info card naming the kind, the account and
    /// the link. Fetching the content would need a Google sign-in and network access, which Glance does not do.
    /// </summary>
    static class GoogleDrive
    {
        static readonly Dictionary<string, string[]> Kinds = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) {
            { "gdoc", new[] { "Google Docs document", "document" } },
            { "gsheet", new[] { "Google Sheets spreadsheet", "spreadsheets" } },
            { "gslides", new[] { "Google Slides presentation", "presentation" } },
            { "gdraw", new[] { "Google Drawings drawing", "drawings" } },
            { "gform", new[] { "Google Forms form", "forms" } },
            { "gsite", new[] { "Google Sites site", null } },
            { "gmap", new[] { "Google My Maps map", null } },
            { "gtable", new[] { "Google Tables table", null } },
            { "gjam", new[] { "Jamboard", null } },
            { "gscript", new[] { "Google Apps Script project", null } },
        };

        public static bool Handles(string ext) { return Kinds.ContainsKey(ext); }

        /// <summary>Fills in the card's rows from the shortcut. Runs on the loader thread before the card is shown.</summary>
        public static void Describe(FileMeta m, string ext)
        {
            string[] kind = Kinds[ext];
            if (string.IsNullOrEmpty(m.TypeName) || m.TypeName.EndsWith(" File", StringComparison.OrdinalIgnoreCase)) m.TypeName = kind[0];
            m.Extra = new List<KeyValuePair<string, string>>();
            m.Extra.Add(new KeyValuePair<string, string>("Stored in", "Google Drive (cloud only, opens in your browser)"));
            if (m.OnlineOnly || m.Size <= 0 || m.Size > 64 * 1024) return;
            string json;
            try { json = File.ReadAllText(m.Path, Encoding.UTF8); } catch { return; }
            string url = Field(json, "url"), id = Field(json, "doc_id"), email = Field(json, "email");
            if (string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(id) && Regex.IsMatch(id, "^[A-Za-z0-9_\\-]+$"))
                url = kind[1] != null ? "https://docs.google.com/" + kind[1] + "/d/" + id + "/edit" : "https://drive.google.com/open?id=" + id;
            if (!string.IsNullOrEmpty(email)) m.Extra.Add(new KeyValuePair<string, string>("Account", email));
            if (!string.IsNullOrEmpty(url)) m.Extra.Add(new KeyValuePair<string, string>("Link", url));
        }

        static string Field(string json, string name)
        {
            Match mt = Regex.Match(json, "\"" + name + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.){0,2000})\"");
            return mt.Success ? Regex.Unescape(mt.Groups[1].Value) : null;
        }
    }
}
