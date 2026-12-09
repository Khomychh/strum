using System.Globalization;

namespace Strum;

/// <summary>Українські підписи: тривалість, час, списки проміжків.</summary>
public static class UaText
{
    public static readonly CultureInfo Uk = CultureInfo.GetCultureInfo("uk-UA");

    public static string Duration(TimeSpan t)
    {
        int total = (int)Math.Ceiling(t.TotalMinutes);
        if (total <= 1) return "менше хвилини";
        int h = total / 60, m = total % 60;
        if (h == 0) return $"{m} хв";
        if (m == 0) return $"{h} год";
        return $"{h} год {m} хв";
    }

    /// <summary>"о 19:00", "завтра о 10:00".</summary>
    public static string At(DateTime t, DateTime now)
    {
        if (t.Date == now.Date) return $"о {t:HH:mm}";
        if (t.Date == now.Date.AddDays(1))
            return t.TimeOfDay == TimeSpan.Zero ? "опівночі" : $"завтра о {t:HH:mm}";
        return $"{t.ToString("d MMMM", Uk)} о {t:HH:mm}";
    }

    /// <summary>"щойно", "3 хв тому", "о 21:40", "вчора о 21:40".</summary>
    public static string Ago(DateTime t, DateTime now)
    {
        var d = now - t;
        if (d < TimeSpan.FromMinutes(1)) return "щойно";
        if (d < TimeSpan.FromMinutes(60)) return $"{(int)d.TotalMinutes} хв тому";
        if (t.Date == now.Date) return $"о {t:HH:mm}";
        if (t.Date == now.Date.AddDays(-1)) return $"вчора о {t:HH:mm}";
        return $"{t.ToString("d MMMM", Uk)} о {t:HH:mm}";
    }

    /// <summary>Час кінця проміжку в межах дня: 00:00 наступного дня показуємо як 24:00.</summary>
    public static string Hm(DateTime t, DateTime day) =>
        t == day.AddDays(1) ? "24:00" : t.ToString("HH:mm");

    public static string Ranges(IEnumerable<Interval> list, DateTime day) =>
        string.Join(", ", list.Select(i => $"{Hm(i.Start, day)}–{Hm(i.End, day)}"));

    public static string DayTitle(DateTime day, DateTime today)
    {
        var name = day == today ? "Сьогодні" : day == today.AddDays(1) ? "Завтра" : day.ToString("dddd", Uk);
        return $"{name} · {day.ToString("dddd, d MMMM", Uk)}";
    }

    public static string StatusTitle(PowerStatus s) => s.State switch
    {
        PowerState.On => "Світло є",
        PowerState.Off => "Світла немає",
        PowerState.NoGroup => "Виберіть чергу",
        _ => "Немає графіка",
    };

    public static string StatusLine(PowerStatus s, DateTime now)
    {
        switch (s.State)
        {
            case PowerState.Off:
                return $"Увімкнуть {At(s.Current!.End, now)} · через {Duration(s.Current.End - now)}";
            case PowerState.On when s.Next != null:
                return $"Вимкнуть {At(s.Next.Start, now)} · через {Duration(s.Next.Start - now)}";
            case PowerState.On:
                return "Відключень більше не заплановано";
            case PowerState.NoGroup:
                return "Натисніть на свою чергу нижче";
            default:
                return "Графік на сьогодні ще не отримано";
        }
    }
}
