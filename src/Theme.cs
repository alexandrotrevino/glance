using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace Glance
{
    /// <summary>
    /// Colours, fonts and DPI scaling for one preview session. Follows the system light/dark setting and the
    /// user's Windows accent colour, and uses Windows 11's Segoe UI Variable where it is installed.
    /// </summary>
    sealed class Theme : IDisposable
    {
        public readonly bool Dark;
        public readonly float Scale;
        public readonly float TextScale;   // the user's text size for text and code previews

        /// <summary>
        /// Bg: the content surface. Chrome: header and footer. Well: the backdrop behind pages and pictures.
        /// Line: hairlines. Text/Text2/Text3: primary, secondary, tertiary text. Control/Hover/Pressed: button fills.
        /// Accent/OnAccent: the user's accent colour and text drawn on it. Critical: warnings (a nearly full drive).
        /// </summary>
        public readonly Color Bg, Chrome, Well, Line, Text, Text2, Text3, Control, Hover, Pressed,
                              Accent, OnAccent, Critical, Track, Thumb, Gutter, Shadow;
        public readonly Font Title, Name, Body, Label, Small, Mono, Glyph, GlyphSmall;

        public Theme(bool dark, float scale)
        {
            Dark = dark; Scale = scale; TextScale = Settings.TextScale;
            // Neutrals follow Windows 11's own surfaces (Mica-like greys) so the window sits naturally beside Explorer.
            if (dark)
            {
                Bg = Rgb(32, 32, 32); Chrome = Rgb(39, 39, 39); Well = Rgb(26, 26, 26); Line = Rgb(52, 52, 52);
                Text = Rgb(255, 255, 255); Text2 = Rgb(197, 197, 197); Text3 = Rgb(135, 135, 135);
                Control = Rgb(50, 50, 50); Hover = Rgb(60, 60, 60); Pressed = Rgb(44, 44, 44);
                Track = Rgb(58, 58, 58); Thumb = Rgb(160, 160, 160); Gutter = Rgb(36, 36, 36);
                Critical = Rgb(255, 99, 97); Shadow = Color.FromArgb(90, 0, 0, 0);
            }
            else
            {
                Bg = Rgb(255, 255, 255); Chrome = Rgb(249, 249, 249); Well = Rgb(238, 238, 240); Line = Rgb(229, 229, 229);
                Text = Rgb(26, 26, 26); Text2 = Rgb(96, 96, 96); Text3 = Rgb(140, 140, 140);
                Control = Rgb(255, 255, 255); Hover = Rgb(243, 243, 243); Pressed = Rgb(235, 235, 235);
                Track = Rgb(230, 230, 230); Thumb = Rgb(138, 138, 138); Gutter = Rgb(250, 250, 250);
                Critical = Rgb(196, 43, 28); Shadow = Color.FromArgb(46, 0, 0, 0);
            }
            Accent = SystemAccent(dark);
            OnAccent = Luma(Accent) > 0.55 ? Rgb(0, 0, 0) : Rgb(255, 255, 255);

            string text = Pick("Segoe UI Variable Text", "Segoe UI");
            string textSemi = Pick("Segoe UI Variable Text Semibold", "Segoe UI Variable Text Semib", "Segoe UI Semibold", text);
            string display = Pick("Segoe UI Variable Display Semibold", "Segoe UI Variable Display Semib", "Segoe UI Semibold", text);
            Title = Px(textSemi, 13.5f);
            Name = Px(display, 22f);
            Body = Px(text, 13.5f);
            Label = Px(text, 12.5f);
            Small = Px(text, 12f);
            Mono = Px(Pick("Cascadia Mono", "Consolas"), 13f * TextScale);
            string icons = Pick("Segoe Fluent Icons", "Segoe MDL2 Assets");
            Glyph = Px(icons, 10f);
            GlyphSmall = Px(icons, 11f);
        }

        static Color Rgb(int r, int g, int b) { return Color.FromArgb(r, g, b); }

        static double Luma(Color c) { return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0; }

        Font Px(string family, float dips)
        {
            return new Font(family, dips * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        /// <summary>The first font family that is installed, or the last name given.</summary>
        static string Pick(params string[] families)
        {
            for (int i = 0; i < families.Length - 1; i++) if (Has(families[i])) return families[i];
            return families[families.Length - 1];
        }

        static bool Has(string family)
        {
            try { using (FontFamily f = new FontFamily(family)) return string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>
        /// The accent colour Windows itself uses for text and fills: a lighter shade in dark mode, a deeper one
        /// in light mode, taken from the system's accent palette. Falls back to Windows' default blue.
        /// </summary>
        static Color SystemAccent(bool dark)
        {
            try
            {
                byte[] p = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
                if (p != null && p.Length >= 32)
                {
                    int i = (dark ? 1 : 4) * 4;   // palette runs Light3, Light2, Light1, Base, Dark1, Dark2, Dark3
                    return Rgb(p[i], p[i + 1], p[i + 2]);
                }
            }
            catch { }
            return dark ? Rgb(96, 205, 255) : Rgb(0, 95, 184);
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
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>A soft shadow under a rectangle: a few stacked, widening rounded rectangles of falling opacity.</summary>
        public void DropShadow(Graphics g, Rectangle r, int radius)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int steps = Math.Max(3, S(6));
            for (int i = steps; i >= 1; i--)
            {
                Rectangle s = new Rectangle(r.X - i, r.Y - i + S(1.5f), r.Width + 2 * i, r.Height + 2 * i);
                int a = Shadow.A * (steps - i + 1) / (steps * steps / 2 + steps);
                using (GraphicsPath p = RoundRect(s, radius + i))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(Math.Max(1, a), Shadow)))
                    g.FillPath(b, p);
            }
            g.SmoothingMode = old;
        }

        /// <summary>Eases t in [0,1] out, fast at first and gently settling (cubic).</summary>
        public static double EaseOut(double t)
        {
            if (t <= 0) return 0;
            if (t >= 1) return 1;
            double u = 1 - t;
            return 1 - u * u * u;
        }

        public void Dispose()
        {
            Title.Dispose(); Name.Dispose(); Body.Dispose(); Label.Dispose(); Small.Dispose(); Mono.Dispose();
            Glyph.Dispose(); GlyphSmall.Dispose();
        }
    }
}
