// SPDX-License-Identifier: MPL-2.0
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Quartz.WorkspaceSwitcher
{
    // The compositor owns interpolation. Never create a target while hidden
    // or in accessibility modes. A failed attachment uses the D2D indicator.
    sealed class SelectionMark : IDisposable
    {
        [DllImport("WorkspaceDirect.dll")] static extern IntPtr AttachMark(IntPtr window);
        [DllImport("WorkspaceDirect.dll")] static extern int PlaceMark(IntPtr scene, int x, int y, int w, int h, int color, int period);
        [DllImport("WorkspaceDirect.dll")] static extern void DetachMark(IntPtr scene);
        IntPtr scene;
        public bool Attached { get { return scene != IntPtr.Zero; } }
        bool failed;
        Rectangle last;
        Color ink;

        public bool Place(IntPtr window, Rectangle bounds, Color color)
        {
            if (!Glass.Motion || Glass.Contrast) { Hide(); return false; }
            if (failed) return false;
            if (scene == IntPtr.Zero)
            {
                try { scene = AttachMark(window); }
                catch (DllNotFoundException) { }
                catch (BadImageFormatException) { }
                catch (EntryPointNotFoundException) { }
                Log.Write("Windows Composition selection " + (scene == IntPtr.Zero ? "unavailable" : "attached"));
            }
            if (scene != IntPtr.Zero && last == bounds && ink == color) return true;
            if (scene == IntPtr.Zero || PlaceMark(scene, bounds.X, bounds.Y, bounds.Width, bounds.Height, color.ToArgb(), 165) == 0)
            {
                Dispose();
                failed = true;
                return false;
            }
            last = bounds;
            ink = color;
            return true;
        }

        public void Hide()
        {
            if (scene != IntPtr.Zero && !last.IsEmpty) PlaceMark(scene, 0, 0, 0, 0, 0, 0);
            last = Rectangle.Empty;
        }

        public void Dispose()
        {
            if (scene != IntPtr.Zero) DetachMark(scene);
            scene = IntPtr.Zero;
            last = Rectangle.Empty;
        }
    }

    enum TypeRole { Title, Label, Body, Caption, Icon }
    // Shared code points in Segoe Fluent Icons and Segoe MDL2 Assets.
    enum Glyph { Close = 0xE711, Play = 0xE768, Pause = 0xE769, Return = 0xE72B,
        Bring = 0xE8A7, Pointer = 0xE962 }

    static class Direct
    {
        const string Library = "WorkspaceDirect.dll";
        static bool available = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Library));
        public static bool Painted { get; private set; }

        [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern int PaintLabelWithFace(IntPtr dc, int x, int y, int width, int height, int color,
            string text, float size, int weight, int alignment, int face);

        [DllImport(Library, ExactSpelling = true)]
        static extern int PaintRound(IntPtr dc, int x, int y, int width, int height, int color, float radius);

        public static bool Draw(Graphics g, Rectangle r, Color color, float radius, string text = null,
            Font font = null, StringAlignment align = StringAlignment.Near)
        {
            if (!available || r.Width < 1 || r.Height < 1) return false;
            float size = font == null ? 0 : font.SizeInPoints * g.DpiY / 72f;
            int weight = font != null && (font.Bold || font.Name.IndexOf("semibol", StringComparison.OrdinalIgnoreCase) >= 0) ? 600 : 400;
            IntPtr dc = g.GetHdc();
            try
            {
                int result = text == null
                    ? PaintRound(dc, r.X, r.Y, r.Width, r.Height, color.ToArgb(), radius)
                    : PaintLabelWithFace(dc, r.X, r.Y, r.Width, r.Height, color.ToArgb(), text, size, weight, (int)align, font.Name == "Segoe Fluent Icons" ? 1 : font.Name == "Segoe MDL2 Assets" ? 2 : 0);
                if (result != 0) Painted = true;
                return result != 0;
            }
            catch (DllNotFoundException) { available = false; return false; }
            catch (BadImageFormatException) { available = false; return false; }
            catch (EntryPointNotFoundException) { available = false; return false; }
            finally { g.ReleaseHdc(dc); }
        }
    }

    // Shared drawing primitives.
    static class Glass
    {
        public static readonly string Dot = ((char)0x00B7).ToString();

        public static bool Dark, Contrast, Transparent, Motion;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool ReadAnimationSetting(uint action, uint param, out int enabled, uint flags);

        public static Font Type(TypeRole role, float scale)
        {
            switch (role)
            {
                case TypeRole.Title: return PickFont(TextSemiboldFamilies, 13.5f * scale);
                case TypeRole.Label: return PickFont(TextSemiboldFamilies, 10.5f * scale);
                case TypeRole.Caption: return PickFont(TextFamilies, 9f * scale);
                case TypeRole.Icon: return PickFont(new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }, 12f * scale);
                default: return PickFont(TextFamilies, 10.5f * scale);
            }
        }

        public static void Icon(Graphics g, Glyph glyph, Font font, Color ink, Rectangle bounds)
        {
            DrawText(g, ((char)glyph).ToString(), font, ink, bounds, StringAlignment.Center);
        }

        public static Color Button(Graphics g, Rectangle bounds, float radius, bool selected, bool hover, bool pressed)
        {
            if (!selected && !hover && !pressed) return TextPrimary;
            Color fill = pressed || (selected && hover) ? ChromeFillPressed :
                selected ? Selection : ChromeFillHover;
            FillSurface(g, bounds, radius, fill);
            return SelectedText;
        }
        public static Color Canvas, TextPrimary, TextSecondaryHover, TextSecondary, TextTertiary;
        public static Color Accent, Paused, Takeover, Selection, SelectedText, Border;
        public static Color ChromeFill, ChromeFillHover, ChromeFillPressed;

        static Glass() { Refresh(); }

        public static void Refresh()
        {
            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            bool dark = Equals(Registry.GetValue(key, "AppsUseLightTheme", 1), 0);
            bool transparent = Equals(Registry.GetValue(key, "EnableTransparency", 1), 1);
            object color = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null);
            int abgr = color is int ? (int)color : unchecked((int)0xffd77800);
            ApplyPalette(dark, transparent, SystemInformation.HighContrast,
                Color.FromArgb(abgr & 255, (abgr >> 8) & 255, (abgr >> 16) & 255));
        }

        public static Color Mix(Color from, Color to, int percent)
        {
            int rest = 100 - percent;
            return Color.FromArgb((from.R * rest + to.R * percent) / 100,
                (from.G * rest + to.G * percent) / 100, (from.B * rest + to.B * percent) / 100);
        }

        internal static void ApplyPalette(bool dark, bool transparent, bool contrast, Color accent)
        {
            int enabled;
            Motion = !contrast && ReadAnimationSetting(0x1042, 0, out enabled, 0) && enabled != 0;
            Contrast = contrast;
            Dark = contrast ? SystemColors.Window.GetBrightness() < 0.5f : dark;
            Transparent = transparent && !contrast;
            Canvas = contrast ? SystemColors.Window : Mix(dark ? Color.FromArgb(12,13,17) : Color.FromArgb(246,247,250), accent, 3);
            TextPrimary = contrast ? SystemColors.WindowText : dark ? Color.FromArgb(248,249,252) : Color.FromArgb(21,26,36);
            Accent = contrast ? SystemColors.Highlight : Mix(accent, dark ? Color.White : Color.Black, dark ? 40 : 32);
            ChromeFill = contrast ? Canvas : Mix(Canvas, dark ? Color.White : Color.WhiteSmoke, dark ? 7 : 52);
            TextSecondaryHover = contrast ? TextPrimary : Mix(TextPrimary, ChromeFill, 9);
            TextSecondary = contrast ? TextPrimary : Mix(TextPrimary, ChromeFill, 28);
            TextTertiary = contrast ? TextPrimary : Mix(TextPrimary, ChromeFill, 38);
            Border = contrast ? TextPrimary : Mix(ChromeFill, TextPrimary, dark ? 20 : 15);
            Selection = contrast ? SystemColors.Highlight : Mix(ChromeFill, Accent, dark ? 23 : 13);
            SelectedText = contrast ? SystemColors.HighlightText : TextPrimary;
            ChromeFillHover = contrast ? Selection : Mix(ChromeFill, TextPrimary, 7);
            ChromeFillPressed = contrast ? Selection : Mix(ChromeFill, Accent, dark ? 32 : 19);
            Paused = contrast ? TextPrimary : dark ? Color.FromArgb(255,190,89) : Color.FromArgb(143,79,0);
            Takeover = contrast ? TextPrimary : dark ? Color.FromArgb(255,121,117) : Color.FromArgb(186,38,50);
        }

        public static void PaintMaterial(Graphics g, Rectangle bounds, bool mica)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(mica ? Color.Transparent : ChromeFill);
            g.CompositingMode = CompositingMode.SourceOver;
        }

        // One chrome system for the overlay, takeover pill and dock. Sizes are
        // 96-dpi pixels, scaled by each form's S(); spacing steps by Unit.
        public const float Unit = 4f;
        public const float ChromeH = 11 * Unit;      // every capsule: top pill, Take control, notice, takeover pill
        public const float ChromeInset = Unit;      // top pill around its segments
        public const float ChromePadX = 5 * Unit;   // capsule edge to text
        public const float InlineGap = 2 * Unit;    // dot to text, text to separator
        public const float FrameGap = 3 * Unit;     // chrome to the frame edge
        public const float Edge = 4 * Unit;         // floor to the screen / work-area edge
        public const float StatusDot = 6f;
        public const float CardRadius = 3 * Unit;

        public static readonly string[] TextFamilies = { "Segoe UI Variable Text", "Segoe UI" };
        public static readonly string[] TextSemiboldFamilies = { "Segoe UI Variable Text Semibold", "Segoe UI Variable Text Semibol", "Segoe UI Semibold" };

        static Font PickFont(string[] families, float points)
        {
            foreach (string name in families)
            {
                try
                {
                    using (FontFamily family = new FontFamily(name))
                    {
                        if (family.IsStyleAvailable(FontStyle.Regular))
                        {
                            return new Font(name, points, FontStyle.Regular, GraphicsUnit.Point);
                        }
                    }
                }
                catch (ArgumentException) { }
            }
            return new Font("Segoe UI", points, FontStyle.Regular, GraphicsUnit.Point);
        }

        static StringFormat MakeFormat(StringAlignment align)
        {
            StringFormat sf = new StringFormat(StringFormat.GenericTypographic);
            sf.Alignment = align;
            sf.LineAlignment = StringAlignment.Center;
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            return sf;
        }

        public static int MeasureWidth(string text, Font font)
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            using (StringFormat sf = MakeFormat(StringAlignment.Near))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                return (int)Math.Ceiling(g.MeasureString(text, font, 100000, sf).Width);
            }
        }

        public static void DrawText(Graphics g, string text, Font font, Color color, Rectangle r, StringAlignment align)
        {
            if (Direct.Draw(g, r, color, 0, text, font, align)) return;
            using (StringFormat sf = MakeFormat(align))
            using (SolidBrush brush = new SolidBrush(color))
            {
                g.DrawString(text, font, brush, new RectangleF(r.X, r.Y, r.Width, r.Height), sf);
            }
        }

        public static GraphicsPath RoundedPath(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d <= 0.5f)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void FillSurface(Graphics g, Rectangle r, float radius, Color fill)
        {
            if (!Contrast && Direct.Draw(g, r, fill, radius)) return;
            using (GraphicsPath shape = RoundedPath(r, radius))
            using (SolidBrush brush = new SolidBrush(fill))
            {
                g.FillPath(brush, shape);
                if (Contrast)
                    using (Pen outline = new Pen(Color.FromArgb(fill.A, Border))) g.DrawPath(outline, shape);
            }
        }

        // Pre-scaled, pre-rounded image so each frame is a plain 1:1 blit.
        public static Bitmap RoundedImage(Image src, Size size, float radius)
        {
            if (size.Width <= 0 || size.Height <= 0) return null;
            Bitmap result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(result))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                RectangleF rf = new RectangleF(0f, 0f, size.Width, size.Height);
                using (GraphicsPath path = RoundedPath(rf, radius))
                {
                    if (src != null)
                    {
                        using (TextureBrush tb = new TextureBrush(src, WrapMode.TileFlipXY))
                        {
                            tb.ScaleTransform((float)size.Width / src.Width, (float)size.Height / src.Height);
                            g.FillPath(tb, path);
                        }
                    }
                    else
                    {
                        using (SolidBrush b = new SolidBrush(Glass.Canvas))
                        {
                            g.FillPath(b, path);
                        }
                    }
                }
            }
            return result;
        }
    }

    sealed class DialogButton : Button
    {
        readonly bool primary;
        bool hot, down;

        public DialogButton(bool primary)
        {
            this.primary = primary;
            Size = new Size(102, 36);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
        }

        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; base.OnMouseUp(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Glass.ChromeFill);
            Color ink = Glass.Button(g, ClientRectangle, Height / 5f, primary && Enabled, hot && Enabled, down && Enabled);
            Glass.DrawText(g, Text, Font, Enabled ? ink : SystemColors.GrayText, ClientRectangle, StringAlignment.Center);
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4), ink, Glass.ChromeFill);
        }
    }

    class GlassMenuRenderer : ToolStripProfessionalRenderer
    {
        public static Color Surface { get { return Glass.ChromeFill; } }
        public static Color TextColor { get { return Glass.TextPrimary; } }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            Glass.PaintMaterial(e.Graphics, e.ToolStrip.ClientRectangle, false);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(Glass.Border))
            {
                e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Glass.RoundedPath(new RectangleF(4f, 1f, e.Item.Width - 8f, e.Item.Height - 2f), e.Item.Height / 5f))
            using (SolidBrush b = new SolidBrush(Glass.Selection))
            {
                e.Graphics.FillPath(b, p);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(Glass.Border))
            {
                e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Glass.SelectedText : e.Item.ForeColor;
            base.OnRenderItemText(e);
        }
    }
}
