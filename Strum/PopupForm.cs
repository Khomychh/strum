using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Strum;

/// <summary>Те, що вікну потрібно від програми (щоб його можна було малювати і в режимі перегляду).</summary>
public interface IPopupHost
{
    Settings Settings { get; }
    ScheduleService Service { get; }
    bool Refreshing { get; }
    PowerStatus CurrentStatus(DateTime now);
    void SelectGroup(string group);
    Task RefreshAsync(bool manual = false);
    /// <summary>Змінити налаштування (програма збереже їх і застосує).</summary>
    void ChangeSettings(Action<Settings> change);
    void Exit();
}

/// <summary>Яку "сторінку" показує вікно.</summary>
public enum PopupView { Main, Picker, Settings }

/// <summary>Вікно з деталями, яке з'являється після натискання на іконку. Стиль — як у флайаутів Windows 11.</summary>
public sealed class PopupForm : Form
{
    private const int W = 320;      // ширина (логічні пікселі)
    private const int Pad = 20;     // поля

    private readonly IPopupHost _host;
    private PopupView _view = PopupView.Main;
    private DateTime _lastHidden;

    private readonly List<(Rectangle Rect, Action Action)> _hits = new();
    private Rectangle _hover = Rectangle.Empty;
    private readonly Dictionary<(string, float), Font> _fonts = new();

    public PopupForm(IPopupHost host)
    {
        _host = host;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        // Малюємо самі в буфер з прозорістю (для скла), тому стандартне малювання фону вимикаємо.
        DoubleBuffered = false;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        Text = "Струм";
    }

    /// <summary>Скло (розмиття того, що під вікном) є у Windows 11 22H2 і новіших.</summary>
    public static bool GlassSupported { get; } = Environment.OSVersion.Version.Build >= 22621;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000;  // CS_DROPSHADOW
            cp.ExStyle |= 0x80;        // WS_EX_TOOLWINDOW — не в Alt+Tab
            return cp;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (GlassSupported)
        {
            // Уся площа вікна стає "склом", яке Windows розмиває (ефект Acrylic, як у меню Пуск).
            var m = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(Handle, ref m);
            int acrylic = 3; // DWMSBT_TRANSIENTWINDOW
            DwmSetWindowAttribute(Handle, 38, ref acrylic, sizeof(int)); // DWMWA_SYSTEMBACKDROP_TYPE
        }
        ApplyWindowChrome();
    }

    /// <summary>Заокруглені кути, тонка рамка і темний/світлий відтінок скла — засобами самої Windows 11.</summary>
    private void ApplyWindowChrome()
    {
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        var b = Theme.Border;
        int colorRef = b.R | (b.G << 8) | (b.B << 16);
        DwmSetWindowAttribute(Handle, 34, ref colorRef, sizeof(int)); // DWMWA_BORDER_COLOR
        int dark = Theme.IsDark ? 1 : 0;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ClearFonts();
    }

    private float S => DeviceDpi / 96f;
    private int Px(float v) => (int)Math.Round(v * S);

    private Font Font_(string family, float px)
    {
        var key = (family, px * S);
        if (!_fonts.TryGetValue(key, out var f))
            _fonts[key] = f = new Font(family, px * S, GraphicsUnit.Pixel);
        return f;
    }

    private void ClearFonts()
    {
        foreach (var f in _fonts.Values) f.Dispose();
        _fonts.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ClearFonts();
        base.Dispose(disposing);
    }

    // ---------- Показ / приховування ----------

    public void Toggle()
    {
        if (Visible) { Hide(); return; }
        // Клік по іконці спершу забирає фокус (і вікно ховається) — не відкриваємо його тим самим кліком знову.
        if ((DateTime.Now - _lastHidden).TotalMilliseconds < 300) return;
        ShowNearCursor();
    }

    /// <summary>Права кнопка на іконці — відкрити одразу налаштування.</summary>
    public void ShowSettings()
    {
        if (Visible) { GoTo(PopupView.Settings); return; }
        if ((DateTime.Now - _lastHidden).TotalMilliseconds < 300) return;
        ShowNearCursor(PopupView.Settings);
    }

    private void GoTo(PopupView view)
    {
        _view = view;
        _hover = Rectangle.Empty;
        UpdateView(true);
    }

    public void ShowNearCursor(PopupView view = PopupView.Main, Point? anchor = null)
    {
        _view = view;
        var cursor = anchor ?? Cursor.Position;
        var screen = Screen.FromPoint(cursor);

        int w = Px(W);
        int h = Render(null);
        int m = Px(12);

        // Вільна зона з урахуванням панелі задач — навіть якщо вона автоматично ховається.
        var (area, edge) = Taskbar.FreeArea(screen, Px(48));

        int x, y;
        switch (edge)
        {
            case Taskbar.Edge.Top:
                y = area.Top + m;
                x = Math.Clamp(cursor.X - w / 2, area.Left + m, area.Right - w - m);
                break;
            case Taskbar.Edge.Left:
                x = area.Left + m;
                y = Math.Clamp(cursor.Y - h / 2, area.Top + m, area.Bottom - h - m);
                break;
            case Taskbar.Edge.Right:
                x = area.Right - w - m;
                y = Math.Clamp(cursor.Y - h / 2, area.Top + m, area.Bottom - h - m);
                break;
            default: // знизу — звичайний варіант
                y = area.Bottom - h - m;
                x = Math.Clamp(cursor.X - w / 2, area.Left + m, area.Right - w - m);
                break;
        }
        y = Math.Max(y, area.Top + m);

        Bounds = new Rectangle(x, y, w, h);
        BackColor = Theme.Background;
        ApplyWindowChrome();
        Show();
        Activate();
        Invalidate();
    }

    /// <summary>Перемалювати (resize — якщо змінилась висота вмісту).</summary>
    public void UpdateView(bool resize)
    {
        if (!Visible) return;
        if (resize)
        {
            int h = Render(null);
            if (h != Height)
            {
                bool anchoredTop = Top <= Screen.FromControl(this).WorkingArea.Top + Px(20);
                Bounds = anchoredTop ? new Rectangle(Left, Top, Width, h) : new Rectangle(Left, Bottom - h, Width, h);
            }
        }
        BackColor = Theme.Background;
        ApplyWindowChrome();
        Invalidate();
    }

    /// <summary>Для режиму перегляду: намалювати вікно в картинку (тим самим кодом, що й на екрані).</summary>
    public Bitmap CaptureLive(PopupView view, bool glass)
    {
        _view = view;
        CreateHandle();
        int w = Px(W), h = Render(null);
        Size = new Size(w, h);
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        Paint_(g, glass);
        return bmp;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Hide();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            _lastHidden = DateTime.Now;
            _view = PopupView.Main;
            _hover = Rectangle.Empty;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            if (_view != PopupView.Main) GoTo(PopupView.Main);
            else Hide();
        }
        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    // ---------- Миша ----------

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;
        foreach (var (rect, action) in _hits.ToList())
            if (rect.Contains(e.Location)) { action(); return; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = _hits.FirstOrDefault(h => h.Rect.Contains(e.Location)).Rect;
        Cursor = hit.IsEmpty ? Cursors.Default : Cursors.Hand;
        if (hit != _hover) { _hover = hit; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_hover.IsEmpty) { _hover = Rectangle.Empty; Invalidate(); }
    }

    // ---------- Малювання ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 0 || h <= 0) return;

        // Малюємо в буфер із прозорістю, а потім одним махом копіюємо у вікно:
        // без мерехтіння, і Windows бачить, де має просвічувати скло.
        using var layer = new DibLayer(w, h);
        using (var g = Graphics.FromImage(layer.Bitmap)) Paint_(g, GlassSupported);
        var hdc = e.Graphics.GetHdc();
        try { Native.BitBlt(hdc, 0, 0, w, h, layer.Dc, 0, 0, 0x00CC0020 /* SRCCOPY */); }
        finally { e.Graphics.ReleaseHdc(hdc); }
    }

    private void Paint_(Graphics g, bool glass)
    {
        g.CompositingMode = CompositingMode.SourceCopy;
        g.Clear(glass ? Color.FromArgb(Theme.GlassTintAlpha, Theme.Background) : Theme.Background);
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // На склі ClearType дає кольорові ореоли, тому там звичайне згладжування.
        g.TextRenderingHint = glass
            ? System.Drawing.Text.TextRenderingHint.AntiAliasGridFit
            : System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var now = Clock.Now;
        DrawBackdrop(g, Levels.For(_host.CurrentStatus(now), now));
        Render(g);
    }

    /// <summary>32-бітний буфер (з альфа-каналом), у який можна малювати через GDI+ і копіювати через GDI.</summary>
    private sealed class DibLayer : IDisposable
    {
        public Bitmap Bitmap { get; }
        public IntPtr Dc { get; }
        private readonly IntPtr _hbmp, _old;

        public DibLayer(int w, int h)
        {
            var bi = new Native.BitmapInfoHeader
            {
                Size = Marshal.SizeOf<Native.BitmapInfoHeader>(),
                Width = w, Height = -h, Planes = 1, BitCount = 32,
            };
            _hbmp = Native.CreateDIBSection(IntPtr.Zero, ref bi, 0, out var bits, IntPtr.Zero, 0);
            Dc = Native.CreateCompatibleDC(IntPtr.Zero);
            _old = Native.SelectObject(Dc, _hbmp);
            Bitmap = new Bitmap(w, h, w * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
        }

        public void Dispose()
        {
            Bitmap.Dispose();
            Native.SelectObject(Dc, _old);
            Native.DeleteDC(Dc);
            Native.DeleteObject(_hbmp);
        }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfoHeader
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    }

    /// <summary>
    /// Сучасний фон: м'яке кольорове світіння вгорі (колір = стан світла)
    /// і ледь помітний відтінок акцентного кольору Windows унизу.
    /// </summary>
    private void DrawBackdrop(Graphics g, Level level)
    {
        float w = Width, h = Height;
        bool dark = Theme.IsDark;
        Glow(g, new RectangleF(-w * 0.55f, -h * 0.75f, w * 1.7f, h * 1.25f), Theme.Glow(level), dark ? 140 : 150);
        Glow(g, new RectangleF(w * 0.25f, h * 0.55f, w * 1.2f, h * 0.9f), Theme.Accent, dark ? 34 : 26);
    }

    private static void Glow(Graphics g, RectangleF r, Color c, int alpha)
    {
        using var path = new GraphicsPath();
        path.AddEllipse(r);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = Color.FromArgb(alpha, c),
            SurroundColors = [Color.FromArgb(0, c)],
        };
        brush.SetSigmaBellShape(1f, 1f); // плавне згасання до країв
        g.FillPath(brush, path);
    }

    private const TextFormatFlags Tf = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
    private const TextFormatFlags Center = Tf | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;

    // Текст малюємо через GDI+ зі згладжуванням ClearType — тонше й рівніше, ніж старий GDI.
    private static readonly Graphics MeasureG = Graphics.FromImage(new Bitmap(1, 1));

    private static StringFormat Format(TextFormatFlags flags)
    {
        var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        if (!flags.HasFlag(TextFormatFlags.WordBreak)) sf.FormatFlags |= StringFormatFlags.NoWrap;
        if (flags.HasFlag(TextFormatFlags.HorizontalCenter)) sf.Alignment = StringAlignment.Center;
        if (flags.HasFlag(TextFormatFlags.VerticalCenter)) sf.LineAlignment = StringAlignment.Center;
        return sf;
    }

    private static Size Measure(string s, Font f, int maxWidth = 0)
    {
        using var sf = Format(maxWidth > 0 ? TextFormatFlags.WordBreak : Tf);
        var sz = MeasureG.MeasureString(s, f, maxWidth > 0 ? maxWidth : 100_000, sf);
        return new Size((int)Math.Ceiling(sz.Width), (int)Math.Ceiling(sz.Height));
    }

    private static void Draw(Graphics? g, string s, Font f, Rectangle r, Color c, TextFormatFlags flags = Tf)
    {
        if (g == null) return;
        using var sf = Format(flags);
        using var b = new SolidBrush(c);
        g.DrawString(s, f, b, r, sf);
    }

    /// <summary>Малює вміст (g == null — лише рахує висоту). Повертає висоту вікна.</summary>
    private int Render(Graphics? g)
    {
        _hits.Clear();
        var now = Clock.Now;
        var status = _host.CurrentStatus(now);
        var level = Levels.For(status, now);
        bool picker = _view == PopupView.Picker || status.State == PowerState.NoGroup;

        int pad = Px(Pad), inner = Px(W) - 2 * pad;
        int y = Px(12);

        if (_view == PopupView.Settings)
            return RenderSettings(g, y, pad, inner) + Px(16);

        y = RenderHeader(g, y, pad, inner);
        y += Px(10);
        y = RenderHero(g, y, pad, inner, status, level, now);
        y += Px(24);

        if (picker)
            y = RenderPicker(g, y, pad, inner);
        else
            y = RenderDays(g, y, pad, inner, now);

        return y + Px(18);
    }

    // Верх: "Черга 4.1 ⌄" зліва, "оновити" і "налаштування" справа.
    private int RenderHeader(Graphics? g, int y, int pad, int inner)
    {
        int h = Px(32);
        var group = _host.Settings.Group;

        // кнопка черги
        var label = string.IsNullOrEmpty(group) ? "Черга" : $"Черга {group}";
        var f = Font_(Fonts.Text, 13);
        var icf = Font_(Fonts.Icons, 9);
        var ts = Measure(label, f);
        var chip = new Rectangle(pad - Px(8), y, ts.Width + Px(8 + 6 + 10 + 8), h);
        if (g != null)
        {
            if (chip == _hover) FillRound(g, chip, Px(4), Theme.Hover);
            Draw(g, label, f, new Rectangle(chip.Left + Px(8), y, ts.Width, h), Theme.SubText, Tf | TextFormatFlags.VerticalCenter);
            Draw(g, _view == PopupView.Picker ? "" : "", icf, new Rectangle(chip.Left + Px(8) + ts.Width + Px(6), y, Px(10), h), Theme.SubText, Center);
        }
        _hits.Add((chip, () => GoTo(_view == PopupView.Picker ? PopupView.Main : PopupView.Picker)));

        // іконки справа
        var big = Font_(Fonts.Icons, 14);
        var gear = new Rectangle(pad + inner - h + Px(8), y, h, h);
        var refresh = new Rectangle(gear.Left - h - Px(2), y, h, h);
        if (g != null)
        {
            if (refresh == _hover) FillRound(g, refresh, Px(4), Theme.Hover);
            if (gear == _hover) FillRound(g, gear, Px(4), Theme.Hover);
            Draw(g, "", big, refresh, _host.Refreshing ? Theme.Accent : Theme.SubText, Center);
            Draw(g, "", big, gear, Theme.SubText, Center);
        }
        _hits.Add((refresh, () => _ = _host.RefreshAsync(manual: true)));
        _hits.Add((gear, () => GoTo(PopupView.Settings)));

        return y + h;
    }

    // Головне: великий таймер.
    private int RenderHero(Graphics? g, int y, int pad, int inner, PowerStatus s, Level level, DateTime now)
    {
        string hero, caption;
        var svc = _host.Service;

        switch (s.State)
        {
            case PowerState.Off:
                hero = UaText.Duration(s.Current!.End - now);
                caption = $"до увімкнення {UaText.At(s.Current.End, now)}";
                break;
            case PowerState.On when s.Next != null:
                hero = UaText.Duration(s.Next.Start - now);
                caption = $"до відключення {UaText.At(s.Next.Start, now)}";
                break;
            case PowerState.On:
                hero = "Світло є";
                caption = "Відключень більше не заплановано";
                break;
            case PowerState.NoGroup:
                hero = "Ваша черга?";
                caption = "Виберіть її один раз — далі все автоматично";
                break;
            case PowerState.Unknown when svc.FirstLoad:
                hero = "Завантаження…";
                caption = "Отримуємо графік з Львівобленерго";
                break;
            default:
                hero = "Немає графіка";
                caption = svc.LastFailed ? svc.FailureText
                    : svc.Days.Keys.Any(d => d >= now.Date) ? "Графік на сьогодні ще не опубліковано"
                    : "Львівобленерго зараз не публікує графік";
                break;
        }

        // Стан ("світло є / немає") показує колір фону, тож окремий рядок не потрібен.

        // Великий текст; якщо задовгий — трохи зменшуємо.
        float size = 36;
        Font hf = Font_(Fonts.Display, size);
        while (Measure(hero, hf).Width > inner && size > 24) hf = Font_(Fonts.Display, size -= 2);
        var hs = Measure(hero, hf);
        Draw(g, hero, hf, new Rectangle(pad - Px(2), y, inner + Px(4), hs.Height), Theme.Text);
        y += hs.Height + Px(2);

        var cf = Font_(Fonts.Text, 13);
        var cs = Measure(caption, cf, inner);
        Draw(g, caption, cf, new Rectangle(pad, y, inner, cs.Height), Theme.SubText, Tf | TextFormatFlags.WordBreak);
        return y + cs.Height;
    }

    // Графік: сьогодні і завтра — тонкі шкали на 24 години.
    private int RenderDays(Graphics? g, int y, int pad, int inner, DateTime now)
    {
        var group = _host.Settings.Group;
        // "Завтра" показуємо лише тоді, коли графік на завтра вже опубліковано.
        var days = _host.Service.Days.ContainsKey(now.Date.AddDays(1))
            ? new[] { now.Date, now.Date.AddDays(1) }
            : new[] { now.Date };

        for (int i = 0; i < days.Length; i++)
        {
            var day = days[i];
            _host.Service.Days.TryGetValue(day, out var sched);
            List<Interval>? list = null;
            sched?.Groups.TryGetValue(group, out list);

            string name = i == 0 ? "Сьогодні" : "Завтра";

            // Проміжки: минулі — сірі, майбутні (і поточне) — звичайні.
            var items = new List<(string Text, Color Color)>();
            if (sched == null) items.Add((_host.Service.FirstLoad ? "завантаження…" : _host.Service.LastFailed ? "немає даних" : "не опубліковано", Theme.Faint));
            else if (list == null) items.Add(("немає даних", Theme.Faint));
            else if (list.Count == 0) items.Add(("без відключень", Theme.Faint));
            else
                foreach (var iv in list)
                    items.Add(($"{UaText.Hm(iv.Start, day)}–{UaText.Hm(iv.End, day)}", iv.End <= now ? Theme.Faint : Theme.Text));

            var nf = Font_(Fonts.TextSemibold, 13);
            var df = Font_(Fonts.Text, 13);
            var ns = Measure(name, nf);
            const string sep = "  ·  ";
            int sepW = Measure(sep, df).Width;
            var widths = items.Select(it => Measure(it.Text, df).Width).ToList();
            int total = widths.Sum() + sepW * (items.Count - 1);
            int lineH = Measure("0", df).Height;

            Draw(g, name, nf, new Rectangle(pad, y, ns.Width, ns.Height), Theme.Text);
            if (ns.Width + Px(16) + total <= inner)
            {
                // усе влазить праворуч від назви
                DrawItems(g, items, widths, df, sep, sepW, pad + inner - total, y, int.MaxValue, lineH);
                y += Math.Max(ns.Height, lineH);
            }
            else
            {
                // не влазить — переносимо під назву (з переносом рядків між проміжками)
                y += ns.Height + Px(2);
                y += DrawItems(g, items, widths, df, sep, sepW, pad, y, inner, lineH);
            }
            y += Px(8);

            DrawBar(g, new Rectangle(pad, y, inner, Px(6)), day, list, day == now.Date ? now : null, sched != null);
            y += Px(6);
            y += i < days.Length - 1 ? Px(20) : Px(8);
        }

        // Підписи годин під останньою шкалою
        var hf = Font_(Fonts.Text, 11);
        int lh = 0;
        foreach (var hh in new[] { 0, 6, 12, 18, 24 })
        {
            var t = hh.ToString("00");
            var sz = Measure(t, hf);
            lh = sz.Height;
            int x = pad + (int)(hh / 24f * inner) - sz.Width / 2;
            x = Math.Clamp(x, pad, pad + inner - sz.Width);
            Draw(g, t, hf, new Rectangle(x, y, sz.Width, sz.Height), Theme.Faint);
        }
        y += lh;

        // Попередження внизу — тільки якщо остання перевірка не вдалася.
        var svc = _host.Service;
        if (svc.LastFailed && svc.LastSuccess is { } ls)
        {
            y += Px(14);
            var ff = Font_(Fonts.Text, 12);
            var msg = $"{svc.FailureText} · графік збережено {UaText.At(ls, now)}";
            var ms = Measure(msg, ff, inner);
            Draw(g, msg, ff, new Rectangle(pad, y, inner, ms.Height), Theme.ForLevel(Level.Soon), Tf | TextFormatFlags.WordBreak);
            y += ms.Height;
        }
        return y;
    }

    /// <summary>Малює проміжки в рядок через " · ", переносячи на новий рядок, якщо не влазять. Повертає висоту.</summary>
    private int DrawItems(Graphics? g, List<(string Text, Color Color)> items, List<int> widths, Font f,
        string sep, int sepW, int x, int y, int maxW, int lineH)
    {
        int cx = x, top = y;
        for (int i = 0; i < items.Count; i++)
        {
            bool lineStart = cx == x;
            int need = (lineStart ? 0 : sepW) + widths[i];
            if (!lineStart && cx - x + need > maxW)
            {
                cx = x;
                y += lineH + Px(2);
                lineStart = true;
            }
            if (!lineStart)
            {
                Draw(g, sep, f, new Rectangle(cx, y, sepW, lineH), Theme.Faint);
                cx += sepW;
            }
            Draw(g, items[i].Text, f, new Rectangle(cx, y, widths[i] + Px(2), lineH), items[i].Color);
            cx += widths[i];
        }
        return y - top + lineH;
    }

    private void DrawBar(Graphics? g, Rectangle bar, DateTime day, List<Interval>? list, DateTime? now, bool published)
    {
        if (g == null) return;
        int r = bar.Height / 2;

        if (!published)
        {
            // пунктир — графіка ще немає
            using var pen = new Pen(Theme.Track, bar.Height) { DashStyle = DashStyle.Dot, StartCap = LineCap.Round, EndCap = LineCap.Round };
            int cy = bar.Top + r;
            g.DrawLine(pen, bar.Left + r, cy, bar.Right - r, cy);
            return;
        }

        FillRound(g, bar, r, Theme.Track);

        float X(DateTime t) => bar.Left + (float)Math.Clamp((t - day).TotalHours / 24, 0, 1) * bar.Width;

        if (list != null)
            foreach (var i in list)
            {
                float x1 = X(i.Start), x2 = X(i.End);
                bool past = now.HasValue && i.End <= now.Value;
                var c = past ? Theme.Blend(Theme.Outage, Theme.Background, 0.55f) : Theme.Outage;
                FillRound(g, RectangleF.FromLTRB(x1, bar.Top, Math.Max(x2, x1 + bar.Height), bar.Bottom), r, c);
            }

        if (now.HasValue)
        {
            // минулий час трохи притінений
            float xn = X(now.Value);
            using (var veil = new SolidBrush(Color.FromArgb(110, Theme.Background)))
            {
                var st = g.Save();
                using var clip = RoundPath(bar, r);
                g.SetClip(clip);
                g.FillRectangle(veil, bar.Left, bar.Top, xn - bar.Left, bar.Height);
                g.Restore(st);
            }
            // маркер "зараз": кружечок з обідком кольору фону
            float d = Px(12);
            var circle = new RectangleF(xn - d / 2, bar.Top + bar.Height / 2f - d / 2, d, d);
            using (var ring = new SolidBrush(Theme.Background)) g.FillEllipse(ring, RectangleF.Inflate(circle, Px(2), Px(2)));
            using (var dotB = new SolidBrush(Theme.Text)) g.FillEllipse(dotB, circle);
        }
    }

    // ---------- Налаштування ----------

    private const TextFormatFlags VC = Tf | TextFormatFlags.VerticalCenter;

    private static readonly (int Min, string Label)[] NotifyChoices =
        [(0, "Ні"), (5, "5 хв"), (15, "15 хв"), (30, "30 хв"), (60, "1 год")];

    private int RenderSettings(Graphics? g, int y, int pad, int inner)
    {
        var st = _host.Settings;
        int h = Px(32);

        // Заголовок: ← Налаштування
        var back = new Rectangle(pad - Px(8), y, h, h);
        if (g != null && back == _hover) FillRound(g, back, Px(4), Theme.Hover);
        Draw(g, "", Font_(Fonts.Icons, 12), back, Theme.Text, Center);
        _hits.Add((back, () => GoTo(PopupView.Main)));
        Draw(g, "Налаштування", Font_(Fonts.TextSemibold, 15), new Rectangle(back.Right + Px(4), y, inner, h), Theme.Text, VC);
        y += h + Px(12);

        int cp = Px(14);            // поле всередині картки
        int cw = inner - 2 * cp;    // ширина вмісту картки
        var titleF = Font_(Fonts.Text, 13.5f);
        var capF = Font_(Fonts.Text, 12);
        int gap = Px(6);

        // --- Картка: черга ---
        {
            int rowH = Px(50);
            var card = new Rectangle(pad, y, inner, rowH);
            Card(g, card, card == _hover);
            Draw(g, "Черга", titleF, new Rectangle(card.Left + cp, card.Top, cw, rowH), Theme.Text, VC);
            var val = string.IsNullOrEmpty(st.Group) ? "не вибрана" : st.Group;
            var vf = Font_(Fonts.TextSemibold, 13.5f);
            var vs = Measure(val, vf);
            int chev = Px(12);
            Draw(g, val, vf, new Rectangle(card.Right - cp - chev - Px(8) - vs.Width, card.Top, vs.Width + Px(2), rowH), Theme.SubText, VC);
            Draw(g, "", Font_(Fonts.Icons, 10), new Rectangle(card.Right - cp - chev, card.Top, chev, rowH), Theme.SubText, Center);
            _hits.Add((card, () => GoTo(PopupView.Picker)));
            y += rowH + gap;
        }

        // --- Картка: попередження (сегментований перемикач) ---
        {
            const string title = "Попереджати про відключення";
            const string cap = "За скільки часу показати сповіщення";
            var ts = Measure(title, titleF, cw);
            var cs = Measure(cap, capF, cw);
            int segH = Px(32);
            int cardH = cp + ts.Height + Px(2) + cs.Height + Px(12) + segH + cp;
            var card = new Rectangle(pad, y, inner, cardH);
            Card(g, card, false);

            int ty = card.Top + cp;
            Draw(g, title, titleF, new Rectangle(card.Left + cp, ty, cw, ts.Height), Theme.Text, Tf | TextFormatFlags.WordBreak);
            ty += ts.Height + Px(2);
            Draw(g, cap, capF, new Rectangle(card.Left + cp, ty, cw, cs.Height), Theme.SubText, Tf | TextFormatFlags.WordBreak);
            ty += cs.Height + Px(12);

            var seg = new Rectangle(card.Left + cp, ty, cw, segH);
            if (g != null) FillRound(g, seg, Px(6), Theme.Chip);
            float sw = seg.Width / (float)NotifyChoices.Length;
            var sf = Font_(Fonts.Text, 12.5f);
            var sfSel = Font_(Fonts.TextSemibold, 12.5f);
            for (int i = 0; i < NotifyChoices.Length; i++)
            {
                var (min, label) = NotifyChoices[i];
                var r = Rectangle.Round(new RectangleF(seg.Left + i * sw, seg.Top, sw, seg.Height));
                bool sel = st.NotifyMinutes == min;
                if (g != null)
                {
                    var inset = Rectangle.Inflate(r, -Px(2), -Px(2));
                    if (sel) FillRound(g, inset, Px(5), Theme.Accent);
                    else if (r == _hover) FillRound(g, inset, Px(5), Theme.Hover);
                }
                Draw(g, label, sel ? sfSel : sf, r, sel ? Theme.OnAccent : Theme.Text, Center);
                _hits.Add((r, () => { _host.ChangeSettings(s => s.NotifyMinutes = min); UpdateView(false); }));
            }
            y += cardH + gap;
        }

        // --- Картка: два перемикачі ---
        {
            var rows = new (string Title, string Cap, bool On, Action<Settings> Toggle)[]
            {
                ("Зміни графіка", "Сповіщати, коли графік оновиться", st.NotifyChanges, s => s.NotifyChanges = !s.NotifyChanges),
                ("Автозапуск", "Запускати разом з Windows", st.Autostart, s => s.Autostart = !s.Autostart),
            };
            int switchW = Px(40), textW = cw - switchW - Px(12);
            var heights = rows.Select(r => Px(12) + Measure(r.Title, titleF, textW).Height + Px(2) + Measure(r.Cap, capF, textW).Height + Px(12)).ToArray();
            var card = new Rectangle(pad, y, inner, heights.Sum());
            Card(g, card, false);

            int ry = card.Top;
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                var rr = new Rectangle(card.Left, ry, card.Width, heights[i]);
                if (g != null && rr == _hover) FillRound(g, Rectangle.Inflate(rr, -Px(3), -Px(3)), Px(6), Theme.Hover);
                if (g != null && i > 0)
                {
                    using var pen = new Pen(Theme.Divider);
                    g.DrawLine(pen, card.Left + cp, ry, card.Right - cp, ry);
                }

                int ty = ry + Px(12);
                var th = Measure(row.Title, titleF, textW).Height;
                Draw(g, row.Title, titleF, new Rectangle(card.Left + cp, ty, textW, th), Theme.Text, Tf | TextFormatFlags.WordBreak);
                ty += th + Px(2);
                var ch = Measure(row.Cap, capF, textW).Height;
                Draw(g, row.Cap, capF, new Rectangle(card.Left + cp, ty, textW, ch), Theme.SubText, Tf | TextFormatFlags.WordBreak);

                var sr = new Rectangle(card.Right - cp - switchW, ry + (heights[i] - Px(20)) / 2, switchW, Px(20));
                DrawSwitch(g, sr, row.On);
                var toggle = row.Toggle;
                _hits.Add((rr, () => { _host.ChangeSettings(toggle); UpdateView(false); }));
                ry += heights[i];
            }
            y += card.Height;
        }

        // --- Картка: актуальність даних ---
        y += gap;
        {
            var now = Clock.Now;
            var svc = _host.Service;
            var info = svc.Days.Values.Where(d => d.InfoTime.HasValue).Select(d => d.InfoTime!.Value).DefaultIfEmpty().Max();

            const string title = "Дані Львівобленерго";
            string published = info == default
                ? svc.LastSuccess != null && !svc.LastFailed ? "Графік зараз не опубліковано" : "Графік ще не завантажено"
                : $"Графік від {info:HH:mm}, {info.ToString("d MMMM", UaText.Uk)}";

            string check;
            Color dotColor;
            if (_host.Refreshing) { check = "Оновлення…"; dotColor = Theme.Accent; }
            else if (svc.LastFailed)
            {
                check = svc.LastSuccess is { } ls ? $"{svc.FailureText} · востаннє {UaText.Ago(ls, now)}" : svc.FailureText;
                dotColor = Theme.ForLevel(Level.Soon);
            }
            else if (svc.LastSuccess is { } ok) { check = $"Перевірено {UaText.Ago(ok, now)}"; dotColor = Theme.ForLevel(Level.Ok); }
            else { check = "Ще не перевірялось"; dotColor = Theme.Faint; }

            int btn = Px(32), textW = cw - btn - Px(8), dot = Px(6), dotGap = Px(8);
            var ts = Measure(title, titleF, textW);
            var ps = Measure(published, capF, textW);
            var ks = Measure(check, capF, textW - dot - dotGap);
            int cardH = cp + ts.Height + Px(2) + ps.Height + Px(2) + ks.Height + cp;
            var card = new Rectangle(pad, y, inner, cardH);
            Card(g, card, false);

            int ty = card.Top + cp;
            Draw(g, title, titleF, new Rectangle(card.Left + cp, ty, textW, ts.Height), Theme.Text, Tf | TextFormatFlags.WordBreak);
            ty += ts.Height + Px(2);
            Draw(g, published, capF, new Rectangle(card.Left + cp, ty, textW, ps.Height), Theme.SubText, Tf | TextFormatFlags.WordBreak);
            ty += ps.Height + Px(2);
            if (g != null)
            {
                using var b = new SolidBrush(dotColor);
                g.FillEllipse(b, card.Left + cp, ty + (ks.Height - dot) / 2f, dot, dot);
            }
            Draw(g, check, capF, new Rectangle(card.Left + cp + dot + dotGap, ty, textW - dot - dotGap, ks.Height), Theme.SubText, Tf | TextFormatFlags.WordBreak);

            // кнопка "оновити зараз"
            var rb = new Rectangle(card.Right - cp - btn + Px(6), card.Top + (cardH - btn) / 2, btn, btn);
            if (g != null && rb == _hover) FillRound(g, rb, Px(4), Theme.Hover);
            Draw(g, "", Font_(Fonts.Icons, 14), rb, _host.Refreshing ? Theme.Accent : Theme.SubText, Center);
            _hits.Add((rb, () => _ = _host.RefreshAsync(manual: true)));

            y += cardH;
        }

        // --- Низ: версія і "Вийти" ---
        y += Px(10);
        {
            var ff = Font_(Fonts.Text, 12);
            Draw(g, $"Струм {Updater.Current}", ff, new Rectangle(pad, y, inner, h), Theme.Faint, VC);

            var bf = Font_(Fonts.Text, 13);
            var bs = Measure("Вийти", bf);
            int icon = Px(14);
            var btn = new Rectangle(pad + inner - bs.Width - icon - Px(6) - Px(20) + Px(8), y, bs.Width + icon + Px(6) + Px(20), h);
            if (g != null && btn == _hover) FillRound(g, btn, Px(4), Theme.Hover);
            var color = btn == _hover ? Theme.ForLevel(Level.Off) : Theme.SubText;
            Draw(g, "", Font_(Fonts.Icons, 12), new Rectangle(btn.Left + Px(10), y, icon, h), color, Center);
            Draw(g, "Вийти", bf, new Rectangle(btn.Left + Px(10) + icon + Px(6), y, bs.Width + Px(2), h), color, VC);
            _hits.Add((btn, () => _host.Exit()));
            y += h;
        }
        return y;
    }

    private void Card(Graphics? g, Rectangle r, bool hover)
    {
        if (g == null) return;
        using var path = RoundPath(r, Px(8));
        using (var b = new SolidBrush(hover ? Theme.CardHover : Theme.Card)) g.FillPath(b, path);
        using var pen = new Pen(Theme.CardStroke);
        g.DrawPath(pen, path);
    }

    /// <summary>Перемикач у стилі Windows 11.</summary>
    private void DrawSwitch(Graphics? g, Rectangle r, bool on)
    {
        if (g == null) return;
        float rad = r.Height / 2f;
        float d = Px(12);
        float cy = r.Top + r.Height / 2f;
        if (on)
        {
            FillRound(g, r, rad, Theme.Accent);
            using var knob = new SolidBrush(Theme.OnAccent);
            g.FillEllipse(knob, r.Right - Px(4) - d, cy - d / 2, d, d);
        }
        else
        {
            using (var path = RoundPath(RectangleF.Inflate(r, -0.5f, -0.5f), rad))
            using (var pen = new Pen(Theme.SubText, Math.Max(1f, S)))
                g.DrawPath(pen, path);
            using var knob = new SolidBrush(Theme.SubText);
            g.FillEllipse(knob, r.Left + Px(4), cy - d / 2, d, d);
        }
    }

    // Вибір черги: сітка 4×3.
    private int RenderPicker(Graphics? g, int y, int pad, int inner)
    {
        var current = _host.Settings.Group;
        const int cols = 4;
        int gap = Px(6), bh = Px(36);
        int bw = (inner - gap * (cols - 1)) / cols;
        var bf = Font_(Fonts.TextSemibold, 14);
        var groups = ScheduleParser.AllGroups;

        for (int i = 0; i < groups.Length; i++)
        {
            var grp = groups[i];
            var r = new Rectangle(pad + (i % cols) * (bw + gap), y + (i / cols) * (bh + gap), bw, bh);
            bool sel = grp == current;
            if (g != null)
            {
                var fill = sel ? Theme.Accent : r == _hover ? Theme.Hover : Theme.Chip;
                FillRound(g, r, Px(6), fill);
                Draw(g, grp, bf, r, sel ? Theme.OnAccent : Theme.Text, Center);
            }
            _hits.Add((r, () => { _host.SelectGroup(grp); GoTo(PopupView.Main); }));
        }
        y += (groups.Length + cols - 1) / cols * (bh + gap) - gap + Px(14);

        var lf = Font_(Fonts.Text, 13);
        var link = "Знайти чергу за адресою";
        var ls = Measure(link, lf);
        var icf = Font_(Fonts.Icons, 10);
        var lr = new Rectangle(pad, y, ls.Width + Px(18), ls.Height);
        var color = lr == _hover ? Theme.Blend(Theme.Accent, Theme.Text, 0.3f) : Theme.Accent;
        Draw(g, link, lf, new Rectangle(pad, y, ls.Width, ls.Height), color);
        Draw(g, "", icf, new Rectangle(pad + ls.Width + Px(6), y, Px(12), ls.Height), color, Center);
        _hits.Add((lr, () => Process.Start(new ProcessStartInfo("https://poweron.loe.lviv.ua/") { UseShellExecute = true })));
        return y + ls.Height;
    }

    // ---------- Допоміжне ----------

    private static GraphicsPath RoundPath(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static void FillRound(Graphics g, RectangleF r, float radius, Color c)
    {
        using var path = RoundPath(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }
}
