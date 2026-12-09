using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace Glance
{
    /// <summary>Colours, fonts and DPI scaling for one preview session. Follows the system light/dark setting.</summary>
    sealed class Theme : IDisposable
    {
        public readonly bool Dark;
        public readonly float Scale;
        public readonly Color Bg, Chrome, Line, Text, Text2, Text3, Hover, Accent, Track, Thumb;
        public readonly Font Title, Name, Body, Small, Mono, Glyph;

        public Theme(bool dark, float scale)
        {
            Dark = dark; Scale = scale;
            if (dark)
            {
                Bg = Color.FromArgb(28, 28, 30); Chrome = Color.FromArgb(36, 36, 39); Line = Color.FromArgb(56, 56, 60);
                Text = Color.FromArgb(245, 245, 247); Text2 = Color.FromArgb(162, 162, 170); Text3 = Color.FromArgb(110, 110, 118);
                Hover = Color.FromArgb(58, 58, 63); Accent = Color.FromArgb(76, 160, 255);
                Track = Color.FromArgb(52, 52, 56); Thumb = Color.FromArgb(120, 120, 128);
            }
            else
            {
                Bg = Color.FromArgb(250, 250, 251); Chrome = Color.FromArgb(243, 243, 245); Line = Color.FromArgb(222, 222, 226);
                Text = Color.FromArgb(28, 28, 30); Text2 = Color.FromArgb(104, 104, 112); Text3 = Color.FromArgb(150, 150, 158);
                Hover = Color.FromArgb(228, 228, 232); Accent = Color.FromArgb(0, 103, 192);
                Track = Color.FromArgb(226, 226, 230); Thumb = Color.FromArgb(150, 150, 158);
            }
            string ui = "Segoe UI", semi = Has("Segoe UI Semibold") ? "Segoe UI Semibold" : ui;
            Title = Px(semi, 13.5f);
            Name = Px(semi, 21f);
            Body = Px(ui, 13.5f);
            Small = Px(ui, 12.5f);
            Mono = Px(Has("Cascadia Mono") ? "Cascadia Mono" : "Consolas", 13f);
            Glyph = Px(Has("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", 10f);
        }

        Font Px(string family, float dips)
        {
            return new Font(family, dips * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        static bool Has(string family)
        {
            try { using (FontFamily f = new FontFamily(family)) return string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        public int S(float dips) { return (int)Math.Round(dips * Scale); }

        public static bool SystemDark()
        {
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                return v is int && (int)v == 0;
            }
            catch { return false; }
        }

        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = Math.Max(1, radius * 2);
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void Dispose()
        {
            Title.Dispose(); Name.Dispose(); Body.Dispose(); Small.Dispose(); Mono.Dispose(); Glyph.Dispose();
        }
    }
}
