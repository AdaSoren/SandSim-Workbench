using System;
using System.Collections.Generic;

namespace SandSim.Workbench.Animation;

/// <summary>RGB colour for the software canvas.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Lerp(Rgb a, Rgb b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Rgb((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
    }
    public static readonly Rgb White = new(255, 255, 255);
    public static readonly Rgb Black = new(0, 0, 0);
}

/// <summary>
/// Minimal anti-aliased software canvas (RGBA8, row-major, top-left origin, opaque) for offscreen animation frames.
/// No UI or GPU dependency, so the app and the headless runner draw identical frames.
/// </summary>
public sealed class Canvas
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public Canvas(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width; Height = height;
        Pixels = new byte[width * height * 4];
    }

    public void Clear(Rgb c)
    {
        var p = Pixels;
        for (int i = 0; i < p.Length; i += 4) { p[i] = c.R; p[i + 1] = c.G; p[i + 2] = c.B; p[i + 3] = 255; }
    }

    public Rgb Get(int x, int y)
    {
        int o = (y * Width + x) * 4;
        return new Rgb(Pixels[o], Pixels[o + 1], Pixels[o + 2]);
    }

    public void Blend(int x, int y, Rgb c, double a)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || !(a > 0)) return;
        if (a >= 1) { Set(x, y, c); return; }
        int o = (y * Width + x) * 4;
        var p = Pixels;
        p[o] = (byte)(p[o] + (c.R - p[o]) * a);
        p[o + 1] = (byte)(p[o + 1] + (c.G - p[o + 1]) * a);
        p[o + 2] = (byte)(p[o + 2] + (c.B - p[o + 2]) * a);
    }

    public void Set(int x, int y, Rgb c)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        int o = (y * Width + x) * 4;
        Pixels[o] = c.R; Pixels[o + 1] = c.G; Pixels[o + 2] = c.B; Pixels[o + 3] = 255;
    }

    public void FillRect(double x0, double y0, double x1, double y1, Rgb c, double a = 1)
    {
        int ix0 = Math.Max(0, (int)Math.Floor(x0)), iy0 = Math.Max(0, (int)Math.Floor(y0));
        int ix1 = Math.Min(Width, (int)Math.Ceiling(x1)), iy1 = Math.Min(Height, (int)Math.Ceiling(y1));
        for (int y = iy0; y < iy1; y++)
        {
            double cy = Math.Min(y + 1, y1) - Math.Max(y, y0);
            for (int x = ix0; x < ix1; x++)
            {
                double cx = Math.Min(x + 1, x1) - Math.Max(x, x0);
                Blend(x, y, c, a * Math.Clamp(cx, 0, 1) * Math.Clamp(cy, 0, 1));
            }
        }
    }

    public void StrokeRect(double x0, double y0, double x1, double y1, Rgb c, double a = 1, double width = 1)
    {
        Line(x0, y0, x1, y0, c, a, width);
        Line(x1, y0, x1, y1, c, a, width);
        Line(x1, y1, x0, y1, c, a, width);
        Line(x0, y1, x0, y0, c, a, width);
    }

    /// <summary>Anti-aliased segment of the given width (round caps).</summary>
    public void Line(double x0, double y0, double x1, double y1, Rgb c, double a = 1, double width = 1)
    {
        if (!double.IsFinite(x0 + y0 + x1 + y1)) return;
        double hw = Math.Max(0.35, width * 0.5);
        int bx0 = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1) - hw - 1)), by0 = Math.Max(0, (int)Math.Floor(Math.Min(y0, y1) - hw - 1));
        int bx1 = Math.Min(Width - 1, (int)Math.Ceiling(Math.Max(x0, x1) + hw + 1)), by1 = Math.Min(Height - 1, (int)Math.Ceiling(Math.Max(y0, y1) + hw + 1));
        double dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy;
        for (int y = by0; y <= by1; y++)
        {
            double py = y + 0.5;
            for (int x = bx0; x <= bx1; x++)
            {
                double px = x + 0.5;
                double t = len2 > 0 ? Math.Clamp(((px - x0) * dx + (py - y0) * dy) / len2, 0, 1) : 0;
                double ex = px - (x0 + t * dx), ey = py - (y0 + t * dy);
                double d = Math.Sqrt(ex * ex + ey * ey);
                double cov = Math.Clamp(hw + 0.5 - d, 0, 1);
                if (cov > 0) Blend(x, y, c, a * cov);
            }
        }
    }

    public void Circle(double cx, double cy, double r, Rgb c, double a = 1, double width = 1)
    {
        double hw = width * 0.5;
        ForBox(cx, cy, r + hw + 1, (x, y, d) => Math.Clamp(hw + 0.5 - Math.Abs(d - r), 0, 1), c, a);
    }

    public void FillCircle(double cx, double cy, double r, Rgb c, double a = 1)
    {
        ForBox(cx, cy, r + 1, (x, y, d) => Math.Clamp(r + 0.5 - d, 0, 1), c, a);
    }

    /// <summary>Filled annular sector between radii r0..r1 from angle a0 to a1 (radians, screen angles: 0 = +x, positive = clockwise on screen).</summary>
    public void FillSector(double cx, double cy, double r0, double r1, double a0, double a1, Rgb c, double a = 1)
    {
        double sweep = a1 - a0;
        if (sweep < 0) { (a0, a1) = (a1, a0); sweep = -sweep; }
        bool full = sweep >= 2 * Math.PI - 1e-9;
        ForBox(cx, cy, r1 + 1, (x, y, d) =>
        {
            double radial = Math.Min(Math.Clamp(r1 + 0.5 - d, 0, 1), Math.Clamp(d - r0 + 0.5, 0, 1));
            if (radial <= 0) return 0;
            if (full) return radial;
            double ang = Math.Atan2(y - cy, x - cx);
            double rel = ang - a0;
            rel -= Math.Floor(rel / (2 * Math.PI)) * 2 * Math.PI;
            return rel <= sweep ? radial : 0;
        }, c, a);
    }

    private void ForBox(double cx, double cy, double rad, Func<double, double, double, double> coverage, Rgb c, double a)
    {
        int x0 = Math.Max(0, (int)Math.Floor(cx - rad)), x1 = Math.Min(Width - 1, (int)Math.Ceiling(cx + rad));
        int y0 = Math.Max(0, (int)Math.Floor(cy - rad)), y1 = Math.Min(Height - 1, (int)Math.Ceiling(cy + rad));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                double d = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
                double cov = coverage(px, py, d);
                if (cov > 0) Blend(x, y, c, a * cov);
            }
    }

    // ---------------------------------------------------------------- text

    /// <summary>Pixel width of a string at an integer scale.</summary>
    public static int TextWidth(string s, int scale) => s.Length == 0 ? 0 : (s.Length * (BitmapFont.GlyphW + 1) - 1) * scale;
    public static int TextHeight(int scale) => BitmapFont.GlyphH * scale;

    /// <summary>Draw text with a soft dark shadow so it reads over any background.</summary>
    public void Text(double x, double y, string s, int scale, Rgb c, double a = 1, bool shadow = true)
    {
        int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
        if (shadow)
        {
            int o = Math.Max(1, scale / 2);
            DrawText(ix + o, iy + o, s, scale, Rgb.Black, a * 0.75);
        }
        DrawText(ix, iy, s, scale, c, a);
    }

    private void DrawText(int x, int y, string s, int scale, Rgb c, double a)
    {
        int pen = x;
        foreach (char ch in s)
        {
            var g = BitmapFont.Glyph(ch);
            for (int row = 0; row < BitmapFont.GlyphH; row++)
            {
                byte bits = g[row];
                for (int col = 0; col < BitmapFont.GlyphW; col++)
                {
                    if ((bits & (1 << (BitmapFont.GlyphW - 1 - col))) == 0) continue;
                    for (int sy = 0; sy < scale; sy++)
                        for (int sx = 0; sx < scale; sx++)
                            Blend(pen + col * scale + sx, y + row * scale + sy, c, a);
                }
            }
            pen += (BitmapFont.GlyphW + 1) * scale;
        }
    }
}

/// <summary>A 5×7 bitmap font (ASCII letters, digits, common punctuation and ×). Unknown characters draw as a box.</summary>
public static class BitmapFont
{
    public const int GlyphW = 5, GlyphH = 7;
    private static readonly Dictionary<char, byte[]> Glyphs = Build();
    private static readonly byte[] Unknown = Rows("#####", "#...#", "#...#", "#...#", "#...#", "#...#", "#####");

    public static byte[] Glyph(char c) => Glyphs.TryGetValue(c, out var g) ? g : Unknown;
    public static bool Has(char c) => Glyphs.ContainsKey(c);

    private static byte[] Rows(params string[] rows)
    {
        var b = new byte[GlyphH];
        for (int r = 0; r < GlyphH; r++)
        {
            int v = 0;
            for (int c = 0; c < GlyphW; c++) v = (v << 1) | (rows[r][c] == '#' ? 1 : 0);
            b[r] = (byte)v;
        }
        return b;
    }

    private static Dictionary<char, byte[]> Build()
    {
        var d = new Dictionary<char, byte[]>();
        void G(char c, params string[] rows) => d[c] = Rows(rows);
        G(' ', ".....", ".....", ".....", ".....", ".....", ".....", ".....");
        G('0', ".###.", "#...#", "#..##", "#.#.#", "##..#", "#...#", ".###.");
        G('1', "..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###.");
        G('2', ".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####");
        G('3', "#####", "...#.", "..#..", "...#.", "....#", "#...#", ".###.");
        G('4', "...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#.");
        G('5', "#####", "#....", "####.", "....#", "....#", "#...#", ".###.");
        G('6', "..##.", ".#...", "#....", "####.", "#...#", "#...#", ".###.");
        G('7', "#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#...");
        G('8', ".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###.");
        G('9', ".###.", "#...#", "#...#", ".####", "....#", "...#.", ".##..");
        G('A', ".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#");
        G('B', "####.", "#...#", "#...#", "####.", "#...#", "#...#", "####.");
        G('C', ".###.", "#...#", "#....", "#....", "#....", "#...#", ".###.");
        G('D', "###..", "#..#.", "#...#", "#...#", "#...#", "#..#.", "###..");
        G('E', "#####", "#....", "#....", "####.", "#....", "#....", "#####");
        G('F', "#####", "#....", "#....", "####.", "#....", "#....", "#....");
        G('G', ".###.", "#...#", "#....", "#.###", "#...#", "#...#", ".####");
        G('H', "#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#");
        G('I', ".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###.");
        G('J', "..###", "...#.", "...#.", "...#.", "...#.", "#..#.", ".##..");
        G('K', "#...#", "#..#.", "#.#..", "##...", "#.#..", "#..#.", "#...#");
        G('L', "#....", "#....", "#....", "#....", "#....", "#....", "#####");
        G('M', "#...#", "##.##", "#.#.#", "#.#.#", "#...#", "#...#", "#...#");
        G('N', "#...#", "#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#");
        G('O', ".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###.");
        G('P', "####.", "#...#", "#...#", "####.", "#....", "#....", "#....");
        G('Q', ".###.", "#...#", "#...#", "#...#", "#.#.#", "#..#.", ".##.#");
        G('R', "####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#");
        G('S', ".####", "#....", "#....", ".###.", "....#", "....#", "####.");
        G('T', "#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#..");
        G('U', "#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###.");
        G('V', "#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#..");
        G('W', "#...#", "#...#", "#...#", "#.#.#", "#.#.#", "#.#.#", ".#.#.");
        G('X', "#...#", "#...#", ".#.#.", "..#..", ".#.#.", "#...#", "#...#");
        G('Y', "#...#", "#...#", ".#.#.", "..#..", "..#..", "..#..", "..#..");
        G('Z', "#####", "....#", "...#.", "..#..", ".#...", "#....", "#####");
        G('a', ".....", ".....", ".###.", "....#", ".####", "#...#", ".####");
        G('b', "#....", "#....", "#.##.", "##..#", "#...#", "#...#", "####.");
        G('c', ".....", ".....", ".###.", "#....", "#....", "#...#", ".###.");
        G('d', "....#", "....#", ".##.#", "#..##", "#...#", "#...#", ".####");
        G('e', ".....", ".....", ".###.", "#...#", "#####", "#....", ".###.");
        G('f', "..##.", ".#..#", ".#...", "###..", ".#...", ".#...", ".#...");
        G('g', ".....", ".####", "#...#", "#...#", ".####", "....#", ".###.");
        G('h', "#....", "#....", "#.##.", "##..#", "#...#", "#...#", "#...#");
        G('i', "..#..", ".....", ".##..", "..#..", "..#..", "..#..", ".###.");
        G('j', "...#.", ".....", "..##.", "...#.", "...#.", "#..#.", ".##..");
        G('k', "#....", "#....", "#..#.", "#.#..", "##...", "#.#..", "#..#.");
        G('l', ".##..", "..#..", "..#..", "..#..", "..#..", "..#..", ".###.");
        G('m', ".....", ".....", "##.#.", "#.#.#", "#.#.#", "#...#", "#...#");
        G('n', ".....", ".....", "#.##.", "##..#", "#...#", "#...#", "#...#");
        G('o', ".....", ".....", ".###.", "#...#", "#...#", "#...#", ".###.");
        G('p', ".....", ".....", "####.", "#...#", "####.", "#....", "#....");
        G('q', ".....", ".....", ".##.#", "#..##", ".####", "....#", "....#");
        G('r', ".....", ".....", "#.##.", "##..#", "#....", "#....", "#....");
        G('s', ".....", ".....", ".###.", "#....", ".###.", "....#", "####.");
        G('t', ".#...", ".#...", "###..", ".#...", ".#...", ".#..#", "..##.");
        G('u', ".....", ".....", "#...#", "#...#", "#...#", "#..##", ".##.#");
        G('v', ".....", ".....", "#...#", "#...#", "#...#", ".#.#.", "..#..");
        G('w', ".....", ".....", "#...#", "#...#", "#.#.#", "#.#.#", ".#.#.");
        G('x', ".....", ".....", "#...#", ".#.#.", "..#..", ".#.#.", "#...#");
        G('y', ".....", ".....", "#...#", "#...#", ".####", "....#", ".###.");
        G('z', ".....", ".....", "#####", "...#.", "..#..", ".#...", "#####");
        G('.', ".....", ".....", ".....", ".....", ".....", ".##..", ".##..");
        G(',', ".....", ".....", ".....", ".....", ".##..", "..#..", ".#...");
        G(':', ".....", ".##..", ".##..", ".....", ".##..", ".##..", ".....");
        G(';', ".....", ".##..", ".##..", ".....", ".##..", "..#..", ".#...");
        G('-', ".....", ".....", ".....", "#####", ".....", ".....", ".....");
        G('+', ".....", "..#..", "..#..", "#####", "..#..", "..#..", ".....");
        G('=', ".....", ".....", "#####", ".....", "#####", ".....", ".....");
        G('/', ".....", "....#", "...#.", "..#..", ".#...", "#....", ".....");
        G('(', "...#.", "..#..", ".#...", ".#...", ".#...", "..#..", "...#.");
        G(')', ".#...", "..#..", "...#.", "...#.", "...#.", "..#..", ".#...");
        G('[', ".###.", ".#...", ".#...", ".#...", ".#...", ".#...", ".###.");
        G(']', ".###.", "...#.", "...#.", "...#.", "...#.", "...#.", ".###.");
        G('%', "##...", "##..#", "...#.", "..#..", ".#...", "#..##", "...##");
        G('#', ".#.#.", ".#.#.", "#####", ".#.#.", "#####", ".#.#.", ".#.#.");
        G('!', "..#..", "..#..", "..#..", "..#..", "..#..", ".....", "..#..");
        G('?', ".###.", "#...#", "....#", "...#.", "..#..", ".....", "..#..");
        G('<', "...#.", "..#..", ".#...", "#....", ".#...", "..#..", "...#.");
        G('>', ".#...", "..#..", "...#.", "....#", "...#.", "..#..", ".#...");
        G('_', ".....", ".....", ".....", ".....", ".....", ".....", "#####");
        G('\'', "..#..", "..#..", ".#...", ".....", ".....", ".....", ".....");
        G('"', ".#.#.", ".#.#.", ".....", ".....", ".....", ".....", ".....");
        G('*', ".....", "..#..", "#.#.#", ".###.", "#.#.#", "..#..", ".....");
        G('|', "..#..", "..#..", "..#..", "..#..", "..#..", "..#..", "..#..");
        G('@', ".###.", "#...#", "#.###", "#.#.#", "#.###", "#....", ".####");
        G('&', ".##..", "#..#.", "#.#..", ".#...", "#.#.#", "#..#.", ".##.#");
        G('$', "..#..", ".####", "#.#..", ".###.", "..#.#", "####.", "..#..");
        G('^', "..#..", ".#.#.", "#...#", ".....", ".....", ".....", ".....");
        G('{', "...##", "..#..", "..#..", ".#...", "..#..", "..#..", "...##");
        G('}', "##...", "..#..", "..#..", "...#.", "..#..", "..#..", "##...");
        G('\\', ".....", "#....", ".#...", "..#..", "...#.", "....#", ".....");
        G('`', ".#...", "..#..", ".....", ".....", ".....", ".....", ".....");
        G('µ', ".....", ".....", "#...#", "#...#", "#..##", "##.#.", "#....");
        G('~',".....", ".....", ".#...", "#.#.#", "...#.", ".....", ".....");
        G('×', ".....", "#...#", ".#.#.", "..#..", ".#.#.", "#...#", ".....");
        G('→', ".....", "..#..", "...#.", "#####", "...#.", "..#..", ".....");
        return d;
    }
}
