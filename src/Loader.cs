using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace Glance
{
    sealed class LoadRequest
    {
        public int Gen;
        public string Path;
        public Size MaxContent;
        public float Scale;
        public PreviewForm Host;
        public volatile bool Cancelled;
    }

    /// <summary>
    /// Everything that touches the disk or the shell runs here, on a throwaway background thread.
    /// The window never waits on it: results are posted back and ignored if the user has moved on.
    /// </summary>
    static class Loader
    {
        enum Kind { None, Text, Pdf, Svg, Html, Office, Generic }

        const int FolderBudgetMs = 4000;

        static readonly HashSet<string> TextExts = Set(
            "txt md markdown log ini cfg conf config json jsonc json5 xml yaml yml toml csv tsv css scss sass less " +
            "js mjs cjs ts tsx jsx py pyw rb php java c h cpp hpp cc cxx hh cs go rs swift kt kts sh bash zsh fish ps1 psm1 psd1 " +
            "bat cmd sql r lua pl pm vb vbs fs fsx dart gradle properties gitignore gitattributes gitmodules editorconfig env tex bib rst " +
            "srt vtt xaml csproj vbproj fsproj sln props targets resx reg inf nfo diff patch lock cmake mk vue svelte astro " +
            "tf hcl proto graphql gql asm s m mm ipynb plist manifest nuspec http rc def el clj scala hs ml erl ex exs jl nim zig");

        static readonly HashSet<string> NoPreviewExts = Set(
            "exe dll sys msi msix appx cab zip 7z rar gz tgz bz2 xz tar iso img vhd vhdx bin dat db sqlite sqlite3 mdb accdb " +
            "lnk url pyc pyd class jar war nupkg vsix apk ipa dmg pkg deb rpm lib obj o a pdb ilk so dylib ttf otf woff woff2 " +
            "pst ost dmp tmp bak torrent");

        static readonly HashSet<string> MediaExts = Set(
            "jpg jpeg jpe jfif png bmp dib gif tif tiff ico webp heic heif avif jxl jxr wdp dds tga psd " +
            "cr2 cr3 nef arw dng orf rw2 raf pef srw " +
            "mp4 m4v mov avi mkv webm wmv mpg mpeg 3gp mts m2ts ts flv " +
            "mp3 wav flac m4a aac ogg oga opus wma aiff aif mid midi");

        static readonly HashSet<string> ArchiveExts = Set("zip jar nupkg vsix epub apk");

        static HashSet<string> Set(string s)
        {
            return new HashSet<string>(s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        }

        public static void Start(LoadRequest r)
        {
            Thread t = new Thread(delegate() { Run(r); });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Name = "Glance.Loader";
            t.Start();
        }

        static void Run(LoadRequest r)
        {
            FileMeta m;
            try { m = BuildMeta(r.Path); }
            catch
            {
                m = new FileMeta();
                m.Path = r.Path; m.Name = System.IO.Path.GetFileName(r.Path); m.Exists = false;
            }
            string ext = System.IO.Path.GetExtension(m.Path).TrimStart('.');
            Kind kind = Decide(m, ext);
            bool expects = kind != Kind.None;
            r.Host.Post(r, delegate { r.Host.OnMeta(m, expects); });

            if (expects)
            {
                View v = null;
                try { v = Build(r, m, kind, ext); } catch { }
                r.Host.PostContent(r, v, m);
            }
            try { Extras(r, m, ext); } catch { }
            r.Host.Post(r, r.Host.OnDone);
        }

        static Kind Decide(FileMeta m, string ext)
        {
            // Google Drive shortcuts hold no content, only a link: describe them on the card.
            if (m.Exists && !m.IsDir && GoogleDrive.Handles(ext)) { GoogleDrive.Describe(m, ext); return Kind.None; }
            // Online-only cloud files are never read: that would silently download them.
            if (!m.Exists || m.IsDir || m.OnlineOnly || m.Size <= 0) return Kind.None;
            if (Settings.IsExcluded(ext)) return Kind.None;   // the user asked for just the info card
            if (ext.Equals("pdf", StringComparison.OrdinalIgnoreCase)) return Kind.Pdf;
            if (ext.Equals("ai", StringComparison.OrdinalIgnoreCase) || ext.Equals("ait", StringComparison.OrdinalIgnoreCase))
            {
                // Illustrator saves a full PDF inside the file unless "Create PDF Compatible File" was turned off.
                if (StartsWith(m.Path, new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D })) return Kind.Pdf;   // "%PDF-"
                m.Note = "Saved without PDF compatibility, so only Illustrator can show it";
                return Kind.Generic;
            }
            if (ext.Equals("svg", StringComparison.OrdinalIgnoreCase) || ext.Equals("svgz", StringComparison.OrdinalIgnoreCase)) return Kind.Svg;
            if (HtmlReader.Exts.Contains(ext)) return Kind.Html;
            if (OfficeReader.Handles(ext))
            {
                // Password-protected Office files are not zip packages but encrypted compound files.
                if (StartsWith(m.Path, new byte[] { 0xD0, 0xCF, 0x11, 0xE0 })) { m.Note = "Password-protected, so only Office can open it"; return Kind.Generic; }
                return Kind.Office;
            }
            if (TextExts.Contains(ext)) return Kind.Text;
            if (NoPreviewExts.Contains(ext)) return Kind.None;
            return Kind.Generic;
        }

        static bool StartsWith(string path, byte[] want)
        {
            try
            {
                byte[] got = new byte[want.Length];
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    if (fs.Read(got, 0, got.Length) != got.Length) return false;
                for (int i = 0; i < want.Length; i++) if (got[i] != want[i]) return false;
                return true;
            }
            catch { return false; }
        }

        static View Build(LoadRequest r, FileMeta m, Kind kind, string ext)
        {
            View v = null;
            switch (kind)
            {
                case Kind.Pdf:
                    try { v = PdfLoader.Open(r, m); } catch { }
                    return v ?? Thumbnail(r, m);
                case Kind.Text:
                    return TextLoader.Load(m) ?? Thumbnail(r, m);
                case Kind.Svg:
                    // If the drawing cannot be parsed, its source is still worth seeing.
                    try { v = SvgLoader.Load(r, m, ext); } catch { }
                    return v ?? (ext.Equals("svg", StringComparison.OrdinalIgnoreCase) ? TextLoader.Load(m) : null) ?? Thumbnail(r, m);
                case Kind.Html:
                    try { v = HtmlReader.Load(r, m); } catch { }
                    return v ?? TextLoader.Load(m);
                case Kind.Office:
                    try { v = OfficeReader.Load(r, m, ext); } catch { }
                    return v ?? Thumbnail(r, m);
            }
            v = Thumbnail(r, m);
            if (v == null && !MediaExts.Contains(ext)) v = TextLoader.Load(m);   // unknown extension: sniff it
            return v;
        }

        /// <summary>
        /// The shell decodes straight to the size we need (and caches it), so a 50-megapixel photo or a
        /// multi-gigabyte video costs about the same as a small one.
        /// </summary>
        static View Thumbnail(LoadRequest r, FileMeta m)
        {
            if (r.Cancelled) return null;
            Bitmap b = Native.ShellImage(m.Path, r.MaxContent.Width, r.MaxContent.Height, Native.SIIGBF_THUMBNAILONLY);
            return b == null ? null : new ImageView(m, b);
        }

        static FileMeta BuildMeta(string path)
        {
            FileMeta m = new FileMeta();
            m.Path = path;
            m.Name = System.IO.Path.GetFileName(path);
            FileAttributes attr;
            try { attr = File.GetAttributes(path); }
            catch { m.Exists = false; if (string.IsNullOrEmpty(m.Name)) m.Name = path; return m; }

            m.Exists = true;
            m.IsDir = (attr & FileAttributes.Directory) != 0;
            if (m.IsDir)
            {
                DirectoryInfo di = new DirectoryInfo(path);
                m.Modified = di.LastWriteTime; m.Created = di.CreationTime;
                if (di.Parent == null)
                {
                    m.IsDrive = true;
                    m.Name = path.TrimEnd('\\');
                    try
                    {
                        DriveInfo d = new DriveInfo(di.Root.FullName);
                        if (d.IsReady)
                        {
                            m.DriveTotal = d.TotalSize; m.DriveFree = d.AvailableFreeSpace; m.DriveFormat = d.DriveFormat;
                            m.Name = (string.IsNullOrEmpty(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel) + " (" + m.Name + ")";
                        }
                    }
                    catch { }
                }
            }
            else
            {
                FileInfo fi = new FileInfo(path);
                m.Size = fi.Length; m.Modified = fi.LastWriteTime; m.Created = fi.CreationTime;
                const int RecallOnOpen = 0x40000, RecallOnDataAccess = 0x400000;
                m.OnlineOnly = ((int)attr & ((int)FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0;
            }

            Native.SHFILEINFO sfi = new Native.SHFILEINFO();
            const uint SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10;
            Native.SHGetFileInfo(path, (uint)attr, ref sfi, System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.SHFILEINFO)),
                SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES);
            m.TypeName = m.IsDrive ? "Drive" : sfi.szTypeName;

            string ext = System.IO.Path.GetExtension(path);
            if (!m.IsDir && ext.Length > 1)
            {
                StringBuilder sb = new StringBuilder(260);
                uint cch = 260;
                const int ASSOCF_INIT_IGNOREUNKNOWN = 0x400, ASSOCSTR_FRIENDLYAPPNAME = 4;
                if (Native.AssocQueryString(ASSOCF_INIT_IGNOREUNKNOWN, ASSOCSTR_FRIENDLYAPPNAME, ext, null, sb, ref cch) == 0 && sb.Length > 0)
                    m.OpenWith = sb.ToString();
            }

            try { m.Icon = Native.ShellImage(path, 256, 256, Native.SIIGBF_ICONONLY); } catch { }
            return m;
        }

        // ---- facts that can take a while: posted when they are ready ----

        static void Extras(LoadRequest r, FileMeta m, string ext)
        {
            if (!m.Exists || m.IsDrive || r.Cancelled) return;
            if (m.IsDir) { FolderStats(r, m); return; }
            if (m.OnlineOnly) return;
            try { Provenance(r, m, ext); } catch { }
            if (MediaExts.Contains(ext)) MediaProps(r, m);
            else if (ArchiveExts.Contains(ext)) ArchiveStats(r, m);
        }

        /// <summary>Where the file came from, and for programs and installers, who signed it and whether it is intact.</summary>
        static void Provenance(LoadRequest r, FileMeta m, string ext)
        {
            string origin = null;
            try { origin = Trust.Origin(m.Path); } catch { }
            if (origin != null) r.Host.Post(r, delegate { m.Origin = origin; r.Host.OnMetaChanged(m); });

            if (!Trust.SignableExts.Contains(ext) || r.Cancelled) return;
            r.Host.Post(r, delegate { m.Signature = "Checking…"; r.Host.OnMetaChanged(m); });
            string sig;
            try { sig = Trust.Describe(m.Path, m.Size); } catch { sig = "Could not be checked"; }
            r.Host.Post(r, delegate { m.Signature = sig; r.Host.OnMetaChanged(m); });
        }

        static void MediaProps(LoadRequest r, FileMeta m)
        {
            object shell = null, folder = null, item = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                folder = Com.Call(shell, "NameSpace", System.IO.Path.GetDirectoryName(m.Path));
                if (folder == null) return;
                item = Com.Call(folder, "ParseName", System.IO.Path.GetFileName(m.Path));
                if (item == null) return;

                object w = Prop(item, "System.Image.HorizontalSize") ?? Prop(item, "System.Video.FrameWidth");
                object h = Prop(item, "System.Image.VerticalSize") ?? Prop(item, "System.Video.FrameHeight");
                object d = Prop(item, "System.Media.Duration");
                string dims = w != null && h != null ? Convert.ToInt64(w).ToString("N0") + " × " + Convert.ToInt64(h).ToString("N0") : null;
                string dur = d != null ? FileMeta.Span(TimeSpan.FromTicks(Convert.ToInt64(d))) : null;
                if (dims == null && dur == null) return;
                r.Host.Post(r, delegate { m.Dimensions = dims; m.Duration = dur; r.Host.OnMetaChanged(m); });
            }
            finally { Com.Release(item); Com.Release(folder); Com.Release(shell); }
        }

        static object Prop(object item, string name)
        {
            try { return Com.Call(item, "ExtendedProperty", name); }
            catch { return null; }
        }

        const int PeekItems = 8;

        /// <summary>
        /// Counts the files in a zip and lists what sits at its top level. Only the archive's index (its central
        /// directory) is read: nothing is decompressed or extracted, nothing is written to disk, and names are
        /// only ever drawn as text, so a hostile archive (a zip bomb, "../" paths, odd names) has nothing to act on.
        /// </summary>
        static void ArchiveStats(LoadRequest r, FileMeta m)
        {
            int count = 0; long total = 0;
            Dictionary<string, long> topSize = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> topDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (FileStream fs = new FileStream(m.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    if (r.Cancelled) return;
                    string name = e.FullName.Replace('\\', '/').TrimStart('/');
                    int slash = name.IndexOf('/');
                    string top = slash < 0 ? name : name.Substring(0, slash);
                    bool isDir = slash >= 0;
                    if (top.Length > 0 && (topSize.Count < 10000 || topSize.ContainsKey(top)))
                    {
                        long sz; topSize.TryGetValue(top, out sz);
                        topSize[top] = sz + (name.EndsWith("/") ? 0 : e.Length);
                        if (isDir) topDirs.Add(top);
                    }
                    if (name.Length == 0 || name.EndsWith("/")) continue;
                    count++; total += e.Length;
                }
            }
            string text = Plural(count, "file") + "  (" + FileMeta.Bytes(total) + " uncompressed)";

            List<string> names = new List<string>(topSize.Keys);
            names.Sort(delegate(string a, string b)
            {
                bool da = topDirs.Contains(a), db = topDirs.Contains(b);
                return da != db ? (da ? -1 : 1) : string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);
            });
            List<FileMeta.Entry> peek = new List<FileMeta.Entry>();
            foreach (string n in names)
            {
                if (peek.Count == PeekItems) break;
                peek.Add(new FileMeta.Entry(n, topDirs.Contains(n), FileMeta.Bytes(topSize[n])));
            }
            string title = names.Count > PeekItems ? "Inside  (first " + PeekItems + " of " + names.Count.ToString("N0") + ")" : "Inside";
            r.Host.Post(r, delegate
            {
                m.Contains = text;
                if (peek.Count > 0 && Settings.Peek) { m.Entries = peek; m.EntriesTitle = title; }
                r.Host.OnMetaChanged(m);
            });
        }

        static void FolderStats(LoadRequest r, FileMeta m)
        {
            long files = 0, dirs = 0, bytes = 0; int direct = 0, tick = 0;
            List<FileSystemInfo> recent = new List<FileSystemInfo>();   // the newest few top-level items
            bool partial = false, top = true;
            Stopwatch sw = Stopwatch.StartNew();
            long lastPost = 0;
            Stack<string> stack = new Stack<string>();
            stack.Push(m.Path);
            while (stack.Count > 0 && !partial)
            {
                string dir = stack.Pop();
                try
                {
                    foreach (FileSystemInfo e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    {
                        if (top)
                        {
                            direct++;
                            if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0) KeepNewest(recent, e);
                        }
                        if ((e.Attributes & FileAttributes.Directory) != 0)
                        {
                            dirs++;
                            if ((e.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(e.FullName);
                        }
                        else { files++; bytes += ((FileInfo)e).Length; }

                        if ((++tick & 255) == 0)
                        {
                            if (r.Cancelled) return;
                            if (sw.ElapsedMilliseconds > FolderBudgetMs) { partial = true; break; }
                        }
                    }
                }
                catch { }
                if (r.Cancelled) return;
                if (top)
                {
                    top = false;
                    string contains = direct == 0 ? "Empty" : Plural(direct, "item");
                    List<FileMeta.Entry> peek = new List<FileMeta.Entry>();
                    foreach (FileSystemInfo e in recent)
                    {
                        bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                        string when = FileMeta.Short(e.LastWriteTime);
                        string detail = isDir ? when : FileMeta.Bytes(((FileInfo)e).Length) + "  ·  " + when;
                        peek.Add(new FileMeta.Entry(e.Name, isDir, detail));
                    }
                    r.Host.Post(r, delegate
                    {
                        m.Contains = contains;
                        if (peek.Count > 0 && Settings.Peek) { m.Entries = peek; m.EntriesTitle = "Recently changed"; }
                        r.Host.OnMetaChanged(m);
                    });
                }
                else if (sw.ElapsedMilliseconds - lastPost > 200)
                {
                    lastPost = sw.ElapsedMilliseconds;
                    string progress = FileMeta.Bytes(bytes) + "…";
                    r.Host.Post(r, delegate { m.FolderSize = progress; r.Host.OnMetaChanged(m); });
                }
            }
            string size = partial
                ? "More than " + FileMeta.Bytes(bytes) + "  ·  " + files.ToString("N0") + "+ files"
                : FileMeta.Bytes(bytes) + "  ·  " + Plural(files, "file") + (dirs > 0 ? ", " + Plural(dirs, "folder") : "");
            r.Host.Post(r, delegate { m.FolderSize = size; r.Host.OnMetaChanged(m); });
        }

        /// <summary>Keeps the list at the PeekItems most recently modified entries, newest first.</summary>
        static void KeepNewest(List<FileSystemInfo> list, FileSystemInfo e)
        {
            DateTime t = e.LastWriteTimeUtc;
            int i = 0;
            while (i < list.Count && list[i].LastWriteTimeUtc >= t) i++;
            if (i >= PeekItems) return;
            list.Insert(i, e);
            if (list.Count > PeekItems) list.RemoveAt(list.Count - 1);
        }

        static string Plural(long n, string noun)
        {
            return n.ToString("N0") + " " + noun + (n == 1 ? "" : "s");
        }
    }

    /// <summary>Reads only the head of a text file, so a 10 GB log opens as fast as a 10 KB one.</summary>
    static class TextLoader
    {
        const int MaxBytes = 512 * 1024, MaxLines = 20000, MaxLineChars = 2000;

        public static TextView Load(FileMeta m)
        {
            byte[] buf;
            int n;
            long total;
            using (FileStream fs = new FileStream(m.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
            {
                total = fs.Length;
                buf = new byte[(int)Math.Min(total, MaxBytes)];
                n = 0;
                while (n < buf.Length)
                {
                    int got = fs.Read(buf, n, buf.Length - n);
                    if (got <= 0) break;
                    n += got;
                }
            }
            if (n == 0) return null;
            bool truncated = total > n;

            string enc; string text;
            int off = 0;
            if (n >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) { off = 3; enc = "UTF-8"; text = null; }
            else if (n >= 2 && buf[0] == 0xFF && buf[1] == 0xFE) { enc = "UTF-16 LE"; text = Encoding.Unicode.GetString(buf, 2, (n - 2) & ~1); }
            else if (n >= 2 && buf[0] == 0xFE && buf[1] == 0xFF) { enc = "UTF-16 BE"; text = Encoding.BigEndianUnicode.GetString(buf, 2, (n - 2) & ~1); }
            else
            {
                if (LooksBinary(buf, n)) return null;
                enc = "UTF-8"; text = null;
            }

            if (text == null)
            {
                int end = n;
                if (truncated)   // do not cut a line (or a multi-byte character) in half
                {
                    int nl = Array.LastIndexOf(buf, (byte)'\n', n - 1);
                    if (nl > off) end = nl;
                }
                try { text = new UTF8Encoding(false, true).GetString(buf, off, end - off); }
                catch (DecoderFallbackException) { text = Encoding.Default.GetString(buf, off, end - off); enc = "ANSI"; }
            }

            List<string> lines = new List<string>();
            int maxLen = 0, start = 0;
            bool lineCapped = false;
            while (start <= text.Length)
            {
                int nl = text.IndexOf('\n', start);
                int stop = nl < 0 ? text.Length : nl;
                int len = stop - start;
                if (len > 0 && text[stop - 1] == '\r') len--;
                string line = len > MaxLineChars ? text.Substring(start, MaxLineChars) + " …" : text.Substring(start, len);
                if (line.IndexOf('\t') >= 0) line = line.Replace("\t", "    ");
                lines.Add(line);
                if (line.Length > maxLen) maxLen = line.Length;
                if (nl < 0) break;
                start = nl + 1;
                if (lines.Count >= MaxLines) { lineCapped = start < text.Length; break; }
            }
            if (lines.Count > 1 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);

            string note = truncated || lineCapped
                ? "Showing the first " + (lineCapped ? lines.Count.ToString("N0") + " lines" : FileMeta.Bytes(n)) + " of " + FileMeta.Bytes(total)
                : lines.Count.ToString("N0") + (lines.Count == 1 ? " line" : " lines");
            return new TextView(m, lines.ToArray(), maxLen, enc, note);
        }

        static bool LooksBinary(byte[] b, int n)
        {
            int check = Math.Min(n, 8192), odd = 0;
            for (int i = 0; i < check; i++)
            {
                byte c = b[i];
                if (c == 0) return true;
                if (c < 0x20 && c != 9 && c != 10 && c != 13 && c != 12 && c != 0x1B) odd++;
            }
            return odd * 50 > check;
        }
    }
}
