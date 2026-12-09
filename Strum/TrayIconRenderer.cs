using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Strum;

/// <summary>Іконка біля годинника: блискавка із заокругленими кутами, колір — стан світла.</summary>
public static class TrayIconRenderer
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    // Блискавка на сітці 24×24.
    private static readonly PointF[] Bolt =
    [
        new(13.2f, 1.8f), new(3.6f, 13.6f), new(11.4f, 13.6f), new(10.6f, 22.2f),
        new(20.4f, 10.2f), new(12.6f, 10.2f),
    ];

    /// <summary>Чи темна панель задач (вона може відрізнятися від теми програм).</summary>
    public static bool TaskbarDark
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("SystemUsesLightTheme") is not int v || v == 0;
            }
            catch { return true; }
        }
    }

    public static Color ColorFor(Level l, bool darkTaskbar) => (l, darkTaskbar) switch
    {
        (Level.Ok, true) => Color.FromArgb(0x4A, 0xDE, 0x80),
        (Level.Ok, false) => Color.FromArgb(0x16, 0xA3, 0x4A),
        (Level.Soon, true) => Color.FromArgb(0xFF, 0xD4, 0x3B),
        (Level.Soon, false) => Color.FromArgb(0xD9, 0x9A, 0x00),
        (Level.VerySoon, true) => Color.FromArgb(0xFF, 0x92, 0x2B),
        (Level.VerySoon, false) => Color.FromArgb(0xE8, 0x59, 0x0C),
        (Level.Off, true) => Color.FromArgb(0xFF, 0x5C, 0x5C),
        (Level.Off, false) => Color.FromArgb(0xE0, 0x31, 0x31),
        (_, true) => Color.FromArgb(0x9E, 0x9E, 0x9E),
        _ => Color.FromArgb(0x7A, 0x7A, 0x7A),
    };

    /// <summary>Малює блискавку потрібного розміру. Коли світла немає — тільки контур (порожня).</summary>
    public static Bitmap RenderBitmap(Level level, int size, bool darkTaskbar)
    {
        var color = ColorFor(level, darkTaskbar);
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size / 24f;
        var pts = Bolt.Select(p => new PointF(p.X * s, p.Y * s)).ToArray();
        using var path = new GraphicsPath();
        path.AddPolygon(pts);

        bool hollow = level == Level.Off;
        float stroke = (hollow ? 2.2f : 1.6f) * s;
        using var pen = new Pen(color, stroke) { LineJoin = LineJoin.Round };
        if (!hollow)
        {
            using var b = new SolidBrush(color);
            g.FillPath(b, path);
        }
        g.DrawPath(pen, path); // обведення тим самим кольором заокруглює кути
        return bmp;
    }

    public static Icon Render(Level level)
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bmp = RenderBitmap(level, size, TaskbarDark);
        var handle = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    /// <summary>
    /// Іконка самої програми (.exe): блискавка на темному заокругленому квадраті.
    /// З level — блискавка кольору стану (для сповіщень).
    /// </summary>
    public static Bitmap RenderAppIcon(int size, Level? level = null)
    {
        var glowColor = level is { } l0 ? ColorFor(l0, true) : Color.FromArgb(0xFF, 0xC8, 0x3D);
        var top = level is { } l1 ? Theme.Blend(ColorFor(l1, true), Color.White, 0.25f) : Color.FromArgb(0xFF, 0xE0, 0x66);
        var bottom = level is { } l2 ? ColorFor(l2, true) : Color.FromArgb(0xFF, 0xA8, 0x1C);
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float m = size * 0.04f;
        var rect = new RectangleF(m, m, size - 2 * m, size - 2 * m);
        float r = size * 0.22f;
        using var bg = new GraphicsPath();
        bg.AddArc(rect.Left, rect.Top, 2 * r, 2 * r, 180, 90);
        bg.AddArc(rect.Right - 2 * r, rect.Top, 2 * r, 2 * r, 270, 90);
        bg.AddArc(rect.Right - 2 * r, rect.Bottom - 2 * r, 2 * r, 2 * r, 0, 90);
        bg.AddArc(rect.Left, rect.Bottom - 2 * r, 2 * r, 2 * r, 90, 90);
        bg.CloseFigure();
        using (var lg = new LinearGradientBrush(rect, Color.FromArgb(0x2E, 0x33, 0x40), Color.FromArgb(0x12, 0x14, 0x1A), 60f))
            g.FillPath(lg, bg);

        // м'яке світіння за блискавкою
        var glowRect = RectangleF.Inflate(rect, -size * 0.12f, -size * 0.12f);
        using (var gp = new GraphicsPath())
        {
            gp.AddEllipse(glowRect);
            using var pg = new PathGradientBrush(gp)
            {
                CenterColor = Color.FromArgb(110, glowColor),
                SurroundColors = [Color.FromArgb(0, glowColor)],
            };
            g.FillPath(pg, gp);
        }

        float s = size / 24f * 0.62f;
        float off = size * 0.19f;
        var pts = Bolt.Select(p => new PointF(off + p.X * s, off + p.Y * s)).ToArray();
        using var path = new GraphicsPath();
        path.AddPolygon(pts);
        using (var lg = new LinearGradientBrush(new RectangleF(0, off, size, 22 * s), top, bottom, 90f))
        using (var pen = new Pen(lg, 1.6f * s) { LineJoin = LineJoin.Round })
        {
            g.FillPath(lg, path);
            g.DrawPath(pen, path);
        }
        return bmp;
    }
}
