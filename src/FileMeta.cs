using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;

namespace Glance
{
    /// <summary>The basic facts about a file. Built off the UI thread, then only touched on it.</summary>
    sealed class FileMeta : IDisposable
    {
        public string Path, Name, TypeName, OpenWith;
        public bool Exists, IsDir, IsDrive, OnlineOnly;
        public long Size = -1;
        public DateTime Modified, Created;
        public Bitmap Icon;

        // Filled in later, as they become known.
        public string Dimensions, Duration, Contains, FolderSize, Note, Signature, Origin;
        public List<KeyValuePair<string, string>> Extra;   // kind-specific facts, e.g. a Google Drive file's account and link
        public long DriveTotal, DriveFree;
        public string DriveFormat;

        public string Summary()
        {
            List<string> parts = new List<string>();
            if (!string.IsNullOrEmpty(TypeName)) parts.Add(TypeName);
            if (Dimensions != null) parts.Add(Dimensions);
            if (Duration != null) parts.Add(Duration);
            if (Size >= 0 && !IsDir) parts.Add(Bytes(Size));
            return string.Join("  ·  ", parts.ToArray());
        }

        public List<KeyValuePair<string, string>> Rows()
        {
            List<KeyValuePair<string, string>> r = new List<KeyValuePair<string, string>>();
            if (!Exists) { Add(r, "Status", "This item is no longer available"); return r; }
            if (IsDrive)
            {
                if (DriveTotal > 0)
                {
                    Add(r, "Capacity", Bytes(DriveTotal));
                    Add(r, "Free", Bytes(DriveFree) + " available");
                }
                Add(r, "File system", DriveFormat);
                return r;
            }
            if (IsDir)
            {
                Add(r, "Contains", Contains ?? "Counting…");
                Add(r, "Size", FolderSize ?? "Calculating…");
            }
            else
            {
                if (Size >= 0) Add(r, "Size", Size < 1024 ? Bytes(Size) : Bytes(Size) + "  (" + Size.ToString("N0") + " bytes)");
                Add(r, "Dimensions", Dimensions);
                Add(r, "Duration", Duration);
                Add(r, "Contains", Contains);
                if (Extra != null) foreach (KeyValuePair<string, string> kv in Extra) Add(r, kv.Key, kv.Value);
            }
            Add(r, "Modified", When(Modified));
            Add(r, "Created", When(Created));
            Add(r, "Where", System.IO.Path.GetDirectoryName(Path));
            Add(r, "Signature", Signature);
            Add(r, "Origin", Origin);
            if (OnlineOnly) Add(r, "Status", "Online-only — not downloaded to this PC");
            Add(r, "Note", Note);
            return r;
        }

        static void Add(List<KeyValuePair<string, string>> r, string k, string v)
        {
            if (!string.IsNullOrEmpty(v)) r.Add(new KeyValuePair<string, string>(k, v));
        }

        public static string Bytes(long n)
        {
            if (n < 1024) return n.ToString("N0") + (n == 1 ? " byte" : " bytes");
            string[] u = { "KB", "MB", "GB", "TB", "PB" };
            double v = n / 1024.0; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(v >= 100 ? "N0" : v >= 10 ? "N1" : "N2") + " " + u[i];
        }

        public static string When(DateTime t)
        {
            if (t.Year < 1980) return null;
            string time = t.ToString("t", CultureInfo.CurrentCulture);
            DateTime today = DateTime.Today;
            if (t.Date == today) return "Today at " + time;
            if (t.Date == today.AddDays(-1)) return "Yesterday at " + time;
            return t.ToString(t.Year == today.Year ? "MMMM d" : "MMMM d, yyyy", CultureInfo.CurrentCulture) + " at " + time;
        }

        public static string Span(TimeSpan t)
        {
            return t.TotalHours >= 1
                ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                : string.Format("{0}:{1:00}", t.Minutes, t.Seconds);
        }

        public void Dispose()
        {
            if (Icon != null) { Icon.Dispose(); Icon = null; }
        }
    }
}
