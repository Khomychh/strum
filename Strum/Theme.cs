using Microsoft.Win32;

namespace Strum;

/// <summary>Наскільки "тривожний" поточний стан — від цього залежить колір.</summary>
public enum Level { None, Ok, Soon, VerySoon, Off }

public static class Levels
{
    public static Level For(PowerStatus s, DateTime now)
    {
        switch (s.State)
        {
            case PowerState.Off: return Level.Off;
            case PowerState.On:
                if (s.Next == null) return Level.Ok;
                var left = s.Next.Start - now;
                if (left <= TimeSpan.FromMinutes(15)) return Level.VerySoon;
                if (left <= TimeSpan.FromMinutes(60)) return Level.Soon;
                return Level.Ok;
            default: return Level.None;
        }
    }
}

/// <summary>Кольори в стилі Windows 11 (світла/темна тема + системний акцентний колір).</summary>
public static class Theme
{
    /// <summary>Для попереднього перегляду: примусово темна/світла тема.</summary>
    public static bool? ForceDark;

    public static bool IsDark { get; private set; }
    private static Color _accentDark = Color.FromArgb(0x60, 0xCD, 0xFF);
    private static Color _accentLight = Color.FromArgb(0x00, 0x5F, 0xB8);

    static Theme() => Reload();

    /// <summary>Перечитати тему Windows (викликається при зміні налаштувань).</summary>
    public static void Reload()
    {
        IsDark = ForceDark ?? ReadIsDark();
        ReadAccent();
    }

    private static bool ReadIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    private static void ReadAccent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] p && p.Length >= 32)
            {
                // Палітра: Light3, Light2, Light1, Base, Dark1, Dark2, Dark3 (по 4 байти RGBA)
                Color At(int i) => Color.FromArgb(p[i * 4], p[i * 4 + 1], p[i * 4 + 2]);
                _accentDark = At(1);  // у темній темі Windows бере Light2
                _accentLight = At(4); // у світлій — Dark1
            }
        }
        catch { }
    }

    private static Color Pick(int dark, int light) => Color.FromArgb(unchecked((int)0xFF000000) | (IsDark ? dark : light));

    public static Color Background => Pick(0x2B2B2B, 0xF9F9F9);
    public static Color Border => Pick(0x404040, 0xDADADA);
    public static Color Text => Pick(0xFFFFFF, 0x1B1B1B);
    public static Color SubText => Pick(0xC5C5C5, 0x5C5C5C);
    public static Color Faint => Pick(0x8E8E8E, 0x8C8C8C);
    /// <summary>Наскільки щільно фарбувати фон поверх скла (0 — чисте скло, 255 — непрозоро).</summary>
    public static int GlassTintAlpha => IsDark ? 55 : 65;

    // Напівпрозорі "плівки" — гарно лягають і на скло, і на звичайний фон.
    public static Color Hover => IsDark ? Color.FromArgb(22, 255, 255, 255) : Color.FromArgb(14, 0, 0, 0);
    public static Color Chip => IsDark ? Color.FromArgb(16, 255, 255, 255) : Color.FromArgb(10, 0, 0, 0);
    // Картки на сторінці налаштувань (як у Параметрах Windows 11).
    public static Color Card => IsDark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(150, 255, 255, 255);
    public static Color CardHover => IsDark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(200, 255, 255, 255);
    public static Color CardStroke => IsDark ? Color.FromArgb(50, 0, 0, 0) : Color.FromArgb(16, 0, 0, 0);
    public static Color Divider => IsDark ? Color.FromArgb(22, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0);

    public static Color Track => IsDark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
    public static Color Accent => IsDark ? _accentDark : _accentLight;
    public static Color OnAccent => IsDark ? Color.Black : Color.White;

    /// <summary>Колір відключень на шкалі.</summary>
    public static Color Outage => Pick(0xF0707A, 0xD13438);

    /// <summary>Спокійні "системні" кольори для тексту у вікні.</summary>
    public static Color ForLevel(Level l) => l switch
    {
        Level.Ok => Pick(0x6CCB5F, 0x0F7B0F),
        Level.Soon => Pick(0xFCE100, 0x9D5D00),
        Level.VerySoon => Pick(0xFFA94D, 0xBC4B00),
        Level.Off => Pick(0xFF99A4, 0xC42B1C),
        _ => Faint,
    };

    /// <summary>Колір світіння на фоні вікна.</summary>
    public static Color Glow(Level l) => l switch
    {
        Level.Ok => Pick(0x2FBF5A, 0x4CC973),
        Level.Soon => Pick(0xF2B90C, 0xF5C93A),
        Level.VerySoon => Pick(0xF57A1F, 0xF79A4A),
        Level.Off => Pick(0xE5484D, 0xEF6A6E),
        _ => Pick(0x707070, 0xA0A0A0),
    };

    public static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
}

/// <summary>Шрифти Windows 11 (Segoe UI Variable) із запасним варіантом для Windows 10.</summary>
public static class Fonts
{
    private static readonly HashSet<string> Installed = FontFamily.Families.Select(f => f.Name).ToHashSet();

    private static string Fam(string preferred, string fallback) => Installed.Contains(preferred) ? preferred : fallback;

    public static readonly string Text = Fam("Segoe UI Variable Text", "Segoe UI");
    public static readonly string TextSemibold = Fam("Segoe UI Variable Text Semibold", "Segoe UI Semibold");
    public static readonly string Display = Fam("Segoe UI Variable Display Semib", "Segoe UI Semibold");
    public static readonly string Icons = Fam("Segoe Fluent Icons", "Segoe MDL2 Assets");
}
