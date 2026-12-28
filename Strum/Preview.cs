using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Strum;

/// <summary>Поточний час. У режимі попереднього перегляду можна "заморозити" час.</summary>
public static class Clock
{
    public static DateTime? Fixed;
    public static DateTime Now => Fixed ?? DateTime.Now;
}

/// <summary>Вигаданий графік для демо й перегляду: черга 4.1 сьогодні 08:00–09:30 і 19:00–21:00.</summary>
public static class DemoData
{
    public static DaySchedule Day(DateTime d, params (string Group, string From, string To)[] items)
    {
        var day = new DaySchedule { Date = d, InfoTime = d.AddHours(-2).AddMinutes(-24) };
        foreach (var g in ScheduleParser.AllGroups) day.Groups[g] = new();
        foreach (var (g, from, to) in items)
            day.Groups[g].Add(new Interval(d + TimeSpan.Parse(from), to == "24:00" ? d.AddDays(1) : d + TimeSpan.Parse(to)));
        return day;
    }

    public static DaySchedule Today(DateTime today) => Day(today, ("4.1", "08:00", "09:30"), ("4.1", "19:00", "21:00"));
}

/// <summary>
/// Службовий режим для розробки: Strum.exe --render &lt;папка&gt;
/// Малює вікно й іконки в PNG у різних станах і темах, щоб перевірити дизайн без кліків.
/// </summary>
public static class Preview
{
    private sealed class Host : IPopupHost
    {
        public Settings Settings { get; } = new() { Group = "4.1" };
        public ScheduleService Service { get; } = new();
        public bool Refreshing => false;
        public PowerStatus CurrentStatus(DateTime now) => StatusCalculator.Compute(Service.Days, Settings.Group, now);
        public void SelectGroup(string group) { }
        public Task RefreshAsync(bool manual = false) => Task.CompletedTask;
        public void ChangeSettings(Action<Settings> change) => change(Settings);
        public void Exit() { }
    }

    public static void Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        RenderPopups(outDir);
        RenderIcons(outDir);
        WriteAppIcon(Path.Combine(outDir, "app.ico"));
    }

    // ---------- Вікно ----------

    private static void RenderPopups(string outDir)
    {
        var today = DateTime.Today;

        DaySchedule Day(DateTime d, params (string g, string from, string to)[] items)
        {
            var day = new DaySchedule { Date = d, InfoTime = today.AddHours(21).AddMinutes(36) };
            foreach (var g in ScheduleParser.AllGroups) day.Groups[g] = new();
            foreach (var (g, from, to) in items)
                day.Groups[g].Add(new Interval(d + TimeSpan.Parse(from), to == "24:00" ? d.AddDays(1) : d + TimeSpan.Parse(to)));
            return day;
        }

        var sample = new Dictionary<DateTime, DaySchedule>
        {
            [today] = Day(today, ("4.1", "08:00", "09:30"), ("4.1", "19:00", "21:00")),
            [today.AddDays(1)] = Day(today.AddDays(1), ("4.1", "13:30", "17:00")),
        };

        // Data = false — графік ще не отримано; Group = "" — черга ще не вибрана (щойно встановлено).
        var scenarios = new (string Name, string Time, PopupView View, bool Data, string Group)[]
        {
            ("on", "12:00", PopupView.Main, true, "4.1"),
            ("soon", "18:50", PopupView.Main, true, "4.1"),
            ("off", "19:30", PopupView.Main, true, "4.1"),
            ("picker", "12:00", PopupView.Picker, true, "4.1"),
            ("settings", "12:00", PopupView.Settings, true, "4.1"),
            ("first-run", "12:00", PopupView.Picker, false, ""),
            ("loading", "12:00", PopupView.Main, false, "4.1"),
            ("no-schedule", "12:00", PopupView.Main, false, "4.1"),
        };

        foreach (var dark in new[] { true, false })
        {
            Theme.ForceDark = dark;
            Theme.Reload();
            var shots = new List<Bitmap>();
            foreach (var sc in scenarios)
            {
                var host = new Host();
                Clock.Fixed = today + TimeSpan.Parse(sc.Time);
                host.Settings.Group = sc.Group;
                if (sc.Data) host.Service.SetDays(sample, Clock.Fixed.Value.AddMinutes(-3));
                if (sc.Name == "no-schedule") host.Service.SetDays(new(), Clock.Fixed.Value.AddMinutes(-3));
                using var form = new PopupForm(host);
                using var layer = form.CaptureLive(sc.View, glass: true);
                var shot = OnDesktop(layer, dark);
                shot.Save(Path.Combine(outDir, $"{(dark ? "dark" : "light")}-{sc.Name}.png"), ImageFormat.Png);
                shots.Add(shot);
            }
            SaveRow(shots, Path.Combine(outDir, $"sheet-{(dark ? "dark" : "light")}.png"));
            foreach (var s in shots) s.Dispose();
        }
    }

    /// <summary>Імітація скла: кольоровий "робочий стіл", розмитий під вікном, + напівпрозорий шар вікна зверху.</summary>
    private static Bitmap OnDesktop(Bitmap layer, bool dark)
    {
        int m = 36;
        int w = layer.Width + 2 * m, h = layer.Height + 2 * m;
        using var desk = FakeWallpaper(w, h, dark);
        using var blurred = Blur(desk, 14);

        var result = new Bitmap(w, h);
        using var g = Graphics.FromImage(result);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawImage(desk, 0, 0);

        var rect = new Rectangle(m, m, layer.Width, layer.Height);
        using var path = Round(rect, 8);
        var state = g.Save();
        g.SetClip(path);
        g.DrawImage(blurred, 0, 0);
        // власний відтінок акрилу Windows (приблизно)
        using (var tint = new SolidBrush(dark ? Color.FromArgb(150, 0x20, 0x20, 0x20) : Color.FromArgb(150, 0xF3, 0xF3, 0xF3)))
            g.FillRectangle(tint, rect);
        g.DrawImage(layer, rect.Location);
        g.Restore(state);
        using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, path);
        return result;
    }

    private static Bitmap FakeWallpaper(int w, int h, bool dark)
    {
        var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(dark ? Color.FromArgb(0x0E, 0x1A, 0x2E) : Color.FromArgb(0xC9, 0xDD, 0xF2));
        void Blob(float x, float y, float r, Color c)
        {
            using var b = new SolidBrush(c);
            g.FillEllipse(b, x * w - r * w, y * h - r * w, 2 * r * w, 2 * r * w);
        }
        Blob(0.15f, 0.2f, 0.35f, dark ? Color.FromArgb(0x3A, 0x2A, 0x8C) : Color.FromArgb(0x9F, 0xB8, 0xFF));
        Blob(0.9f, 0.35f, 0.3f, dark ? Color.FromArgb(0x0F, 0x6E, 0x8C) : Color.FromArgb(0x8F, 0xE3, 0xD8));
        Blob(0.55f, 0.95f, 0.4f, dark ? Color.FromArgb(0x8C, 0x2F, 0x6B) : Color.FromArgb(0xFF, 0xB8, 0xD9));
        return bmp;
    }

    private static Bitmap Blur(Bitmap src, int factor)
    {
        using var small = new Bitmap(Math.Max(1, src.Width / factor), Math.Max(1, src.Height / factor));
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(src, 0, 0, small.Width, small.Height);
        }
        var big = new Bitmap(src.Width, src.Height);
        using (var g = Graphics.FromImage(big))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(small, new Rectangle(0, 0, big.Width, big.Height));
        }
        return big;
    }

    // ---------- Іконки ----------

    private static void RenderIcons(string outDir)
    {
        var levels = new[] { Level.Ok, Level.Soon, Level.VerySoon, Level.Off, Level.None };
        int[] sizes = [16, 20, 24, 32, 96];
        int cell = 110, rowH = 120;
        using var bmp = new Bitmap(cell * levels.Length, rowH * 2);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        for (int row = 0; row < 2; row++)
        {
            bool darkBar = row == 0;
            using (var bg = new SolidBrush(darkBar ? Color.FromArgb(0x1F, 0x1F, 0x1F) : Color.FromArgb(0xEE, 0xEE, 0xEE)))
                g.FillRectangle(bg, 0, row * rowH, bmp.Width, rowH);
            for (int i = 0; i < levels.Length; i++)
            {
                int x = i * cell + 6, y = row * rowH + 6;
                using (var big = TrayIconRenderer.RenderBitmap(levels[i], 96, darkBar)) g.DrawImage(big, x, y, 64, 64);
                int sx = x;
                foreach (var s in sizes[..4])
                {
                    using var ic = TrayIconRenderer.RenderBitmap(levels[i], s, darkBar);
                    g.DrawImage(ic, sx, y + 78, s, s);
                    sx += s + 4;
                }
            }
        }
        bmp.Save(Path.Combine(outDir, "icons.png"), ImageFormat.Png);

        using var app = TrayIconRenderer.RenderAppIcon(256);
        app.Save(Path.Combine(outDir, "app-icon.png"), ImageFormat.Png);
    }

    /// <summary>Записує .ico з кількома розмірами (PNG усередині — так уміє Windows Vista+).</summary>
    private static void WriteAppIcon(string path)
    {
        int[] sizes = [16, 24, 32, 48, 64, 256];
        var pngs = sizes.Select(s =>
        {
            using var b = TrayIconRenderer.RenderAppIcon(s);
            using var ms = new MemoryStream();
            b.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }).ToList();

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            byte d = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            bw.Write(d); bw.Write(d); bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((ushort)1); bw.Write((ushort)32);
            bw.Write(pngs[i].Length); bw.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) bw.Write(p);
    }

    private static void SaveRow(List<Bitmap> shots, string path)
    {
        int w = shots.Sum(s => s.Width), h = shots.Max(s => s.Height);
        using var sheet = new Bitmap(w, h);
        using var g = Graphics.FromImage(sheet);
        int x = 0;
        foreach (var s in shots) { g.DrawImage(s, x, h - s.Height); x += s.Width; }
        sheet.Save(path, ImageFormat.Png);
    }

    private static GraphicsPath Round(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
