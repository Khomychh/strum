using System.Text.Json;

namespace Strum;

/// <summary>Завантажує графік з сайту Львівобленерго і зберігає копію на диску (щоб працювало без інтернету).</summary>
public sealed class ScheduleService
{
    private const string Url = "https://api.loe.lviv.ua/api/menus?page=1&type=photo-grafic";

    private static readonly string CachePath = Path.Combine(Settings.DataDir, "cache.json");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public Dictionary<DateTime, DaySchedule> Days { get; private set; } = new();
    public DateTime? LastSuccess { get; private set; }
    public bool LastFailed { get; private set; }

    public ScheduleService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Strum/1.0");
    }

    public async Task<bool> RefreshAsync()
    {
        try
        {
            var json = await _http.GetStringAsync(Url);
            var htmls = ExtractHtml(json);
            var fresh = ParseAll(htmls);
            if (fresh.Count == 0) throw new InvalidDataException("Графік не знайдено у відповіді сервера");

            // Залишаємо збережені дні, яких сайт уже не показує, але які ще актуальні.
            foreach (var (date, day) in Days)
                if (date >= DateTime.Today && !fresh.ContainsKey(date))
                    fresh[date] = day;

            Days = fresh;
            LastSuccess = DateTime.Now;
            LastFailed = false;
            SaveCache(Days.Values);
            return true;
        }
        catch
        {
            LastFailed = true;
            return false;
        }
    }

    /// <summary>Для демо: зімітувати відсутність зв'язку.</summary>
    public void SimulateFailure() => LastFailed = true;

    /// <summary>Для режиму перегляду: підставити готовий графік.</summary>
    public void SetDays(Dictionary<DateTime, DaySchedule> days, DateTime fetchedAt)
    {
        Days = days;
        LastSuccess = fetchedAt;
        LastFailed = false;
    }

    private static List<string> ExtractHtml(string json)
    {
        var list = new List<string>();
        using var doc = JsonDocument.Parse(json);
        foreach (var menu in doc.RootElement.GetProperty("hydra:member").EnumerateArray())
        {
            if (!menu.TryGetProperty("menuItems", out var items)) continue;
            foreach (var item in items.EnumerateArray())
                if (item.TryGetProperty("rawHtml", out var h) && h.ValueKind == JsonValueKind.String)
                    list.Add(h.GetString()!);
        }
        return list;
    }

    private static Dictionary<DateTime, DaySchedule> ParseAll(IEnumerable<string> htmls)
    {
        var result = new Dictionary<DateTime, DaySchedule>();
        foreach (var html in htmls)
        {
            var day = ScheduleParser.Parse(html);
            if (day == null) continue;
            // Якщо раптом два графіки на одну дату — беремо новіший.
            if (!result.TryGetValue(day.Date, out var old) || (day.InfoTime ?? DateTime.MinValue) >= (old.InfoTime ?? DateTime.MinValue))
                result[day.Date] = day;
        }
        return result;
    }

    // ---------- Кеш ----------

    private sealed class CacheFile
    {
        public DateTime? FetchedAt { get; set; }
        public List<CachedDay> Days { get; set; } = new();
    }

    private sealed class CachedDay
    {
        public DateTime Date { get; set; }
        public DateTime? InfoTime { get; set; }
        public Dictionary<string, List<DateTime[]>> Groups { get; set; } = new();
    }

    public void LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return;
            var cache = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath));
            if (cache == null) return;

            var days = new Dictionary<DateTime, DaySchedule>();
            foreach (var cd in cache.Days.Where(d => d.Date >= DateTime.Today.AddDays(-1)))
            {
                var day = new DaySchedule { Date = cd.Date, InfoTime = cd.InfoTime };
                foreach (var (g, ranges) in cd.Groups)
                    day.Groups[g] = ranges.Where(r => r.Length == 2).Select(r => new Interval(r[0], r[1])).ToList();
                days[cd.Date] = day;
            }
            Days = days;
            LastSuccess = cache.FetchedAt;
        }
        catch { /* пошкоджений кеш — просто ігноруємо */ }
    }

    private void SaveCache(IEnumerable<DaySchedule> days)
    {
        try
        {
            var cache = new CacheFile
            {
                FetchedAt = LastSuccess,
                Days = days.Select(d => new CachedDay
                {
                    Date = d.Date,
                    InfoTime = d.InfoTime,
                    Groups = d.Groups.ToDictionary(kv => kv.Key, kv => kv.Value.Select(i => new[] { i.Start, i.End }).ToList()),
                }).ToList(),
            };
            Directory.CreateDirectory(Settings.DataDir);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(cache));
        }
        catch { /* не вдалося зберегти — не критично */ }
    }
}
