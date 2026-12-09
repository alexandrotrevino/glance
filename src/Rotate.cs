using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Windows.Graphics.Imaging;

namespace Glance
{
    /// <summary>
    /// Turns a picture a quarter turn without losing quality.
    /// JPEG: only the orientation tag changes (the same thing the Photos app does); the compressed pixels are copied
    /// untouched, and turning it back restores the original exactly. PNG and BMP: the pixels are turned and saved in
    /// the same lossless format. The new file is written beside the original and swapped in only once complete, so a
    /// failure part-way leaves the original as it was.
    /// Kept in its own class so the Windows imaging engine is only loaded the first time something is rotated.
    /// </summary>
    static class ImageRotate
    {
        public static readonly HashSet<string> Exts = new HashSet<string>(
            new[] { "jpg", "jpeg", "jpe", "jfif", "png", "bmp" }, StringComparer.OrdinalIgnoreCase);

        const long MaxBytes = 256L * 1024 * 1024;
        const string OrientationKey = "System.Photo.Orientation";

        public static bool CanRotate(FileMeta m)
        {
            if (m == null || !m.Exists || m.IsDir || m.OnlineOnly || m.Size <= 0 || m.Size > MaxBytes) return false;
            if (!Exts.Contains(Path.GetExtension(m.Path).TrimStart('.'))) return false;
            try { return (File.GetAttributes(m.Path) & FileAttributes.ReadOnly) == 0; }
            catch { return false; }
        }

        /// <summary>Runs on a background thread. Throws with a short reason on failure.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Rotate(string path, bool clockwise)
        {
            byte[] result;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (MemoryStream outMs = new MemoryStream())
            {
                if (fs.Length > MaxBytes) throw new IOException("The file is too large to rotate here.");
                BitmapDecoder dec = BitmapDecoder.CreateAsync(fs.AsRandomAccessStream()).AsTask().Result;
                if (dec.FrameCount != 1) throw new IOException("Pictures with several frames are not rotated.");
                BitmapEncoder enc = BitmapEncoder.CreateForTranscodingAsync(outMs.AsRandomAccessStream(), dec).AsTask().Result;

                if (dec.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId)
                {
                    ushort current = 1;
                    try
                    {
                        BitmapPropertySet got = dec.BitmapProperties.GetPropertiesAsync(new[] { OrientationKey }).AsTask().Result;
                        BitmapTypedValue v;
                        if (got.TryGetValue(OrientationKey, out v) && v != null && v.Value != null) current = Convert.ToUInt16(v.Value);
                    }
                    catch { }   // no orientation tag yet: the picture is upright
                    BitmapPropertySet set = new BitmapPropertySet();
                    set.Add(OrientationKey, new BitmapTypedValue(Turn(current, clockwise), Windows.Foundation.PropertyType.UInt16));
                    enc.BitmapProperties.SetPropertiesAsync(set).AsTask().Wait();
                }
                else
                {
                    enc.BitmapTransform.Rotation = clockwise ? BitmapRotation.Clockwise90Degrees : BitmapRotation.Clockwise270Degrees;
                }
                enc.FlushAsync().AsTask().Wait();
                result = outMs.ToArray();
            }
            if (result.Length == 0) throw new IOException("Windows returned an empty picture.");

            string dir = Path.GetDirectoryName(path);
            string tmp = Path.Combine(dir, ".~glance-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp");
            try
            {
                File.WriteAllBytes(tmp, result);
                File.Replace(tmp, path, null, true);   // keeps the original's creation time, attributes and permissions
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>
        /// EXIF orientation after a quarter turn. Values 1, 6, 3, 8 are upright turned 0, 90, 180 and 270 degrees
        /// clockwise; 2, 7, 4, 5 are the same four turns of the mirrored picture.
        /// </summary>
        static ushort Turn(ushort o, bool clockwise)
        {
            ushort[] plain = { 1, 6, 3, 8 }, mirrored = { 2, 7, 4, 5 };
            ushort[] ring = Array.IndexOf(mirrored, o) >= 0 ? mirrored : plain;
            int i = Math.Max(0, Array.IndexOf(ring, o));
            return ring[(i + (clockwise ? 1 : 3)) % 4];
        }
    }
}
