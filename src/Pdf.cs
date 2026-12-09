using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Glance
{
    /// <summary>Kept separate so the Windows PDF engine is only loaded the first time a PDF is previewed.</summary>
    static class PdfLoader
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static View Open(LoadRequest r, FileMeta m)
        {
            PdfSession s = PdfSession.Open(m.Path);
            try
            {
                int pageW = PdfView.PageWidth(r.MaxContent, s.Aspect[0], r.Scale);
                s.RenderNow(0, pageW);   // the first page arrives with the window; the rest render on demand
                return new PdfView(m, s);
            }
            catch { s.Dispose(); throw; }
        }
    }

    /// <summary>
    /// An open PDF. Pages are rendered one at a time on a worker thread, only when they scroll into
    /// view, at exactly the size shown; a small window of pages around the viewport is kept.
    /// The file is streamed, never loaded whole, so size and page count do not matter.
    /// </summary>
    sealed class PdfSession : IDisposable
    {
        static readonly Guid BmpEncoder = new Guid("69be8bb4-d66d-47c8-865a-ed1589433782");

        FileStream fs;
        PdfDocument doc;
        public int PageCount;
        public float[] Aspect;   // height / width, refined as pages are actually rendered
        public Action Updated;

        readonly object gate = new object();
        readonly Dictionary<int, Bitmap> cache = new Dictionary<int, Bitmap>();
        readonly Dictionary<int, int> widths = new Dictionary<int, int>();
        readonly HashSet<int> failed = new HashSet<int>();
        int wantFirst = -1, wantLast = -1, wantWidth;
        Thread worker;
        bool disposed;

        public static PdfSession Open(string path)
        {
            PdfSession s = new PdfSession();
            try
            {
                s.fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
                s.doc = PdfDocument.LoadFromStreamAsync(s.fs.AsRandomAccessStream()).AsTask().Result;
                s.PageCount = (int)s.doc.PageCount;
                if (s.PageCount < 1) throw new InvalidDataException();
                float a;
                using (PdfPage p = s.doc.GetPage(0)) a = (float)(p.Size.Height / Math.Max(1.0, p.Size.Width));
                s.Aspect = new float[s.PageCount];
                for (int i = 0; i < s.PageCount; i++) s.Aspect[i] = a;
                return s;
            }
            catch { s.CloseDocument(); throw; }
        }

        Bitmap Render(int index, int width, out float aspect)
        {
            using (PdfPage page = doc.GetPage((uint)index))
            {
                aspect = (float)(page.Size.Height / Math.Max(1.0, page.Size.Width));
                PdfPageRenderOptions o = new PdfPageRenderOptions();
                o.DestinationWidth = (uint)width;
                o.DestinationHeight = (uint)Math.Max(1, (int)Math.Round(width * aspect));
                o.BitmapEncoderId = BmpEncoder;   // uncompressed: no PNG encode/decode round trip
                using (InMemoryRandomAccessStream ms = new InMemoryRandomAccessStream())
                {
                    page.RenderToStreamAsync(ms, o).AsTask().Wait();
                    using (Stream s = ms.AsStreamForRead())
                    using (Bitmap tmp = new Bitmap(s))
                        return tmp.Clone(new Rectangle(0, 0, tmp.Width, tmp.Height), PixelFormat.Format32bppPArgb);
                }
            }
        }

        public void RenderNow(int page, int width)
        {
            float a;
            Bitmap b = Render(page, width, out a);
            lock (gate) { cache[page] = b; widths[page] = width; Aspect[page] = a; }
        }

        /// <summary>Tells the worker which pages are on screen, and returns nothing: pages appear via Updated.</summary>
        public void Want(int first, int last, int width)
        {
            lock (gate)
            {
                if (disposed) return;
                wantFirst = first; wantLast = last; wantWidth = width;
                if (NextNeeded() < 0) return;
                if (worker == null)
                {
                    worker = new Thread(Work);
                    worker.IsBackground = true;
                    worker.Name = "Glance.Pdf";
                    worker.Start();
                }
                Monitor.PulseAll(gate);
            }
        }

        public Bitmap Get(int page)
        {
            lock (gate) { Bitmap b; return cache.TryGetValue(page, out b) ? b : null; }
        }

        int NextNeeded()
        {
            if (wantFirst < 0) return -1;
            // visible pages first, then one ahead and one behind
            for (int p = wantFirst; p <= wantLast + 1; p++) if (Needs(p)) return p;
            if (Needs(wantFirst - 1)) return wantFirst - 1;
            return -1;
        }

        bool Needs(int p)
        {
            if (p < 0 || p >= PageCount || failed.Contains(p)) return false;
            int w;
            return !widths.TryGetValue(p, out w) || w != wantWidth;
        }

        void Work()
        {
            while (true)
            {
                int page, width;
                lock (gate)
                {
                    while (!disposed && NextNeeded() < 0) Monitor.Wait(gate);
                    if (disposed) break;
                    page = NextNeeded(); width = wantWidth;
                }
                Bitmap b = null; float aspect = 0;
                try { b = Render(page, width, out aspect); } catch { }
                lock (gate)
                {
                    if (disposed) { if (b != null) b.Dispose(); break; }
                    if (b == null) failed.Add(page);
                    else
                    {
                        Bitmap old;
                        if (cache.TryGetValue(page, out old)) old.Dispose();
                        cache[page] = b; widths[page] = width; Aspect[page] = aspect;
                    }
                    List<int> evict = new List<int>();
                    foreach (int k in cache.Keys) if (k < wantFirst - 3 || k > wantLast + 3) evict.Add(k);
                    foreach (int k in evict) { cache[k].Dispose(); cache.Remove(k); widths.Remove(k); }
                }
                Action u = Updated;
                if (u != null) u();
            }
            CloseDocument();
        }

        void CloseDocument()
        {
            doc = null;
            if (fs != null) { try { fs.Dispose(); } catch { } fs = null; }
        }

        public void Dispose()
        {
            bool closeHere;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                foreach (Bitmap b in cache.Values) b.Dispose();
                cache.Clear(); widths.Clear();
                closeHere = worker == null;
                Monitor.PulseAll(gate);
            }
            if (closeHere) CloseDocument();
        }
    }

    sealed class PdfView : ScrollView
    {
        public const float MarginDips = 18f;
        readonly PdfSession session;
        int currentPage = 1;

        public PdfView(FileMeta meta, PdfSession s) : base(meta) { session = s; }

        public override string StatusRight
        {
            get { return session.PageCount == 1 ? "1 page" : "Page " + currentPage.ToString("N0") + " of " + session.PageCount.ToString("N0"); }
        }
        protected override int WheelStep { get { return T.S(110); } }

        /// <summary>Page width that lets a whole page fit on screen where possible.</summary>
        public static int PageWidth(Size max, float aspect, float scale)
        {
            int m = (int)Math.Round(MarginDips * scale);
            int pw = Math.Min(max.Width - 2 * m, (int)(900 * scale));
            if (pw * aspect + 2 * m > max.Height)
                pw = Math.Max((int)((max.Height - 2 * m) / aspect), Math.Min(pw, (int)(520 * scale)));
            return Math.Max(64, pw);
        }

        public override Size Preferred(Size max)
        {
            int m = T.S(MarginDips);
            int pw = PageWidth(max, session.Aspect[0], T.Scale);
            return new Size(pw + 2 * m, Math.Min(max.Height, (int)Math.Round(pw * session.Aspect[0]) + 2 * m));
        }

        public override void Attach()
        {
            PreviewForm host = Host;
            session.Updated = delegate { host.InvalidateFromAnyThread(); };
        }

        public override void Paint(Graphics g, Rectangle r)
        {
            Viewport = r;
            int m = T.S(MarginDips), gap = T.S(16), pw = r.Width - 2 * m;
            int n = session.PageCount;

            long total = m;
            for (int i = 0; i < n; i++) total += (int)Math.Round(pw * session.Aspect[i]) + (i < n - 1 ? gap : m);
            ContentH = (int)Math.Min(int.MaxValue / 2, total);
            Clamp();

            // find the visible range
            int y = m - ScrollY, first = -1, last = -1, mid = r.Height / 2;
            List<Rectangle> rects = new List<Rectangle>();
            for (int i = 0; i < n; i++)
            {
                int ph = (int)Math.Round(pw * session.Aspect[i]);
                if (y + ph > 0 && y < r.Height)
                {
                    if (first < 0) first = i;
                    last = i;
                    rects.Add(new Rectangle(r.Left + m, r.Top + y, pw, ph));
                    if (y <= mid) currentPage = i + 1;
                }
                else if (first >= 0) break;
                y += ph + gap;
            }
            using (SolidBrush well = new SolidBrush(T.Well)) g.FillRectangle(well, r);
            if (first < 0) return;
            session.Want(first, last, pw);   // must precede Get: it pins these pages in the cache

            g.SetClip(r);
            using (Pen edge = new Pen(Color.FromArgb(T.Dark ? 60 : 22, 0, 0, 0)))
            {
                for (int i = first; i <= last; i++)
                {
                    Rectangle pr = rects[i - first];
                    T.DropShadow(g, pr, T.S(2));   // pages float on the backdrop like paper
                    g.FillRectangle(Brushes.White, pr);
                    Bitmap b = session.Get(i);
                    if (b != null)
                    {
                        if (b.Width == pr.Width && b.Height == pr.Height) g.DrawImageUnscaled(b, pr.Location);
                        else { g.InterpolationMode = InterpolationMode.Bilinear; g.DrawImage(b, pr); g.InterpolationMode = InterpolationMode.Default; }
                    }
                    g.DrawRectangle(edge, pr.X, pr.Y, pr.Width - 1, pr.Height - 1);
                }
            }
            g.ResetClip();
            PaintThumb(g);
        }

        public override void Dispose() { session.Updated = null; session.Dispose(); }
    }
}
