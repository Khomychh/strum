using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Strum;

/// <summary>Один проміжок без світла.</summary>
public sealed record Interval(DateTime Start, DateTime End);

/// <summary>Графік на один день для всіх черг.</summary>
public sealed class DaySchedule
{
    public required DateTime Date { get; init; }
    public DateTime? InfoTime { get; init; }
    public Dictionary<string, List<Interval>> Groups { get; } = new();
}

public enum PowerState { NoGroup, Unknown, On, Off }

/// <summary>Стан світла зараз: Current — поточне відключення, Next — наступне.</summary>
public sealed record PowerStatus(PowerState State, Interval? Current, Interval? Next)
{
    public DateTime? NextChange => State == PowerState.Off ? Current?.End : Next?.Start;
}

public static partial class ScheduleParser
{
    public static readonly string[] AllGroups =
        ["1.1", "1.2", "2.1", "2.2", "3.1", "3.2", "4.1", "4.2", "5.1", "5.2", "6.1", "6.2"];

    [GeneratedRegex(@"відключень на (\d{2}\.\d{2}\.\d{4})")]
    private static partial Regex DateRx();

    [GeneratedRegex(@"станом на (\d{1,2}:\d{2}) (\d{2}\.\d{2}\.\d{4})")]
    private static partial Regex InfoRx();

    [GeneratedRegex(@"Група\s+(\d+\.\d+)\.?\s*(.*)")]
    private static partial Regex GroupRx();

    [GeneratedRegex(@"з\s*(\d{1,2}):(\d{2})\s*до\s*(\d{1,2}):(\d{2})")]
    private static partial Regex RangeRx();

    /// <summary>
    /// Розбирає текст на кшталт:
    /// "Графік погодинних відключень на 09.12.2026 ... Група 4.1. Електроенергії немає з 08:00 до 09:30, з 19:00 до 21:00."
    /// </summary>
    public static DaySchedule? Parse(string html)
    {
        var text = WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "\n"));

        var dm = DateRx().Match(text);
        if (!dm.Success) return null;
        var date = DateTime.ParseExact(dm.Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture);

        DateTime? info = null;
        var im = InfoRx().Match(text);
        if (im.Success && DateTime.TryParseExact($"{im.Groups[2].Value} {im.Groups[1].Value}", "dd.MM.yyyy H:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var it))
            info = it;

        var day = new DaySchedule { Date = date, InfoTime = info };

        foreach (var rawLine in text.Split('\n'))
        {
            var gm = GroupRx().Match(rawLine.Trim());
            if (!gm.Success) continue;

            var list = new List<Interval>();
            foreach (Match r in RangeRx().Matches(gm.Groups[2].Value))
            {
                var start = date.AddHours(int.Parse(r.Groups[1].Value)).AddMinutes(int.Parse(r.Groups[2].Value));
                var end = date.AddHours(int.Parse(r.Groups[3].Value)).AddMinutes(int.Parse(r.Groups[4].Value));
                if (end <= start) end = end.AddDays(1); // напр. "з 22:00 до 00:00"
                list.Add(new Interval(start, end));
            }
            day.Groups[gm.Groups[1].Value] = list;
        }

        return day.Groups.Count > 0 ? day : null;
    }
}

public static class StatusCalculator
{
    /// <summary>Усі відомі відключення черги, відсортовані; суміжні (23:00–24:00 + 00:00–02:00) зливаються.</summary>
    public static List<Interval> Outages(IReadOnlyDictionary<DateTime, DaySchedule> days, string group)
    {
        var all = days.Values
            .Where(d => d.Groups.ContainsKey(group))
            .SelectMany(d => d.Groups[group])
            .OrderBy(i => i.Start)
            .ToList();

        var merged = new List<Interval>();
        foreach (var i in all)
        {
            if (merged.Count > 0 && i.Start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = last with { End = i.End > last.End ? i.End : last.End };
            }
            else merged.Add(i);
        }
        return merged;
    }

    public static PowerStatus Compute(IReadOnlyDictionary<DateTime, DaySchedule> days, string group, DateTime now)
    {
        if (string.IsNullOrEmpty(group)) return new(PowerState.NoGroup, null, null);

        var outages = Outages(days, group);
        var current = outages.FirstOrDefault(o => o.Start <= now && now < o.End);
        if (current != null)
            return new(PowerState.Off, current, outages.FirstOrDefault(o => o.Start > now));

        bool todayKnown = days.TryGetValue(now.Date, out var today) && today.Groups.ContainsKey(group);
        if (!todayKnown) return new(PowerState.Unknown, null, null);

        return new(PowerState.On, null, outages.FirstOrDefault(o => o.Start > now));
    }
}
