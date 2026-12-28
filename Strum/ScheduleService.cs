using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Strum;

/// <summary>Завантажує графік з сайту Львівобленерго і зберігає копію на диску (щоб працювало без інтернету).</summary>
public sealed class ScheduleService
{
    private const string Url = "https://api.loe.lviv.ua/api/menus?page=1&type=photo-grafic";

    private static readonly string CachePath = Path.Combine(Settings.DataDir, "cache.json");

    private static readonly string ErrorLogPath = Path.Combine(Settings.DataDir, "errors.log");

    // Відповідь сайту важить кілька мегабайт — на повільному інтернеті 20 секунд замало.
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public Dictionary<DateTime, DaySchedule> Days { get; private set; } = new();
    public DateTime? LastSuccess { get; private set; }
    public bool LastFailed { get; private set; }

    /// <summary>Чому не вдалася остання перевірка — короткий текст для вікна і сповіщень.</summary>
    public string FailureText { get; private set; } = NoConnection;

    private const string NoConnection = "Немає зв'язку з сайтом";

    /// <summary>Графік ще жодного разу не отримано (ні з сайту, ні зі збереженої копії) — іде перше завантаження.</summary>
    public bool FirstLoad => LastSuccess == null && !LastFailed;

    public ScheduleService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Strum/1.0");
        // Просимо завжди той самий формат відповіді.
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/ld+json");
    }

    public async Task<bool> RefreshAsync()
    {
        try
        {
            var json = await _http.GetStringAsync(Url);
            var fresh = ParseResponse(json); // може бути порожнім: графіка зараз просто немає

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
        catch (Exception ex)
        {
            LastFailed = true;
            FailureText = ex switch
            {
                HttpRequestException { StatusCode: not null } => "Сайт тимчасово не працює",
                HttpRequestException or TaskCanceledException or IOException => NoConnection,
                _ => "Не вдалося прочитати дані сайту",
            };
            LogError(ex);
            return false;
        }
    }

    /// <summary>Записує справжню причину невдачі у %APPDATA%\Strum\errors.log, щоб її можна було подивитися.</summary>
    private static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDir);
            // Щоб файл не ріс безкінечно: коли більший за 200 КБ — починаємо заново.
            if (File.Exists(ErrorLogPath) && new FileInfo(ErrorLogPath).Length > 200_000)
                File.Delete(ErrorLogPath);

            var reason = ex switch
            {
                TaskCanceledException => "сайт не відповів вчасно (повільний інтернет або сайт перевантажений)",
                HttpRequestException { StatusCode: { } code } => $"сайт повернув помилку {(int)code} {code}",
                HttpRequestException => "немає з'єднання з сайтом (немає інтернету, DNS, VPN чи фаєрвол)",
                JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException => "сайт відповів, але формат даних незрозумілий (можливо, сайт змінився)",
                _ => "інша помилка",
            };
            File.AppendAllText(ErrorLogPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {reason}{Environment.NewLine}    {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
        }
        catch { /* не вдалося записати журнал — не критично */ }
    }

    /// <summary>Для демо: зімітувати відсутність зв'язку.</summary>
    public void SimulateFailure()
    {
        LastFailed = true;
        FailureText = NoConnection;
    }

    /// <summary>Для режиму перегляду: підставити готовий графік.</summary>
    public void SetDays(Dictionary<DateTime, DaySchedule> days, DateTime fetchedAt)
    {
        Days = days;
        LastSuccess = fetchedAt;
        LastFailed = false;
    }

    /// <summary>
    /// Розбирає відповідь сайту. Порожній результат — теж правильна відповідь: Львівобленерго зараз не публікує графік.
    /// Якщо відповідь незрозуміла — виняток.
    /// </summary>
    public static Dictionary<DateTime, DaySchedule> ParseResponse(string json)
    {
        var htmls = ExtractHtml(json);
        if (htmls.Count == 0) throw new InvalidDataException("У відповіді сервера немає полів з графіком");

        var days = ParseAll(htmls);
        if (days.Count == 0 && !htmls.All(IsBlank))
            throw new InvalidDataException("Текст графіка у відповіді сервера не розпізнано");
        return days;
    }

    /// <summary>Чи немає в HTML жодного тексту (лише теги й пробіли).</summary>
    private static bool IsBlank(string html) =>
        string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")));

    private static List<string> ExtractHtml(string json)
    {
        var list = new List<string>();
        using var doc = JsonDocument.Parse(json);
        // Список буває в обгортці "hydra:member" або просто масивом.
        var root = doc.RootElement;
        var menus = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("hydra:member");
        foreach (var menu in menus.EnumerateArray())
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
