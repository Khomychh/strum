using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Strum;

/// <summary>
/// Службова самоперевірка: Strum.exe --selftest &lt;файл&gt;
/// Нічого не показує на екрані — лише перевіряє ключові частини і пише результат у файл.
/// </summary>
public static class SelfTest
{
    public static void Run(string outFile)
    {
        var lines = new List<string>();
        void Check(string name, Func<string> test)
        {
            try { lines.Add($"OK   {name}: {test()}"); }
            catch (Exception ex) { lines.Add($"FAIL {name}: {ex.GetType().Name}: {ex.Message}"); }
        }

        Check("Завантаження графіка з сайту", () =>
        {
            var svc = new ScheduleService();
            if (!svc.RefreshAsync().GetAwaiter().GetResult()) throw new Exception("немає даних");
            if (svc.Days.Count == 0) return "зв'язок є, графік зараз не опубліковано";
            return string.Join("; ", svc.Days.OrderBy(d => d.Key).Select(d =>
                $"{d.Key:dd.MM}: {d.Value.Groups.Count} черг, 4.1 = [{UaText.Ranges(d.Value.Groups.GetValueOrDefault("4.1") ?? new(), d.Key)}]"));
        });

        Check("Різні відповіді сайту", () =>
        {
            static string Menu(string html) => "{\"menuItems\":[{\"name\":\"Today\",\"rawHtml\":\"" + html + "\"},{\"name\":\"Arhiv\"}]}";
            static string Hydra(string menu) => "{\"hydra:member\":[" + menu + "]}";
            static bool Fails(string json)
            {
                try { ScheduleService.ParseResponse(json); return false; }
                catch (Exception) { return true; }
            }
            const string good = "<p>Графік погодинних відключень на 10.12.2026</p><p>Група 4.1. Електроенергії немає з 08:00 до 09:30.</p>";

            Expect(ScheduleService.ParseResponse(Hydra(Menu(good))).Count == 1, "звичайна відповідь");
            Expect(ScheduleService.ParseResponse("[" + Menu(good) + "]").Count == 1, "простий масив");
            Expect(ScheduleService.ParseResponse(Hydra(Menu(""))).Count == 0, "графіка немає");
            Expect(ScheduleService.ParseResponse(Hydra(Menu("<p>&nbsp;</p>"))).Count == 0, "лише порожні теги");
            Expect(Fails(Hydra(Menu("<p>Щось зовсім інше</p>"))), "незрозумілий текст — помилка");
            Expect(Fails(Hydra("")), "немає полів — помилка");
            Expect(Fails("{}"), "інша структура — помилка");
            return "7 випадків правильні";
        });

        Check("Розбір тексту з різними випадками", () =>
        {
            var d = ScheduleParser.Parse("<p>Графік погодинних відключень на 10.12.2026</p><p>Інформація станом на 9:05 10.12.2026</p>" +
                "<p>Група 1.1. Електроенергії немає з 22:00 до 24:00.</p><p>Група 1.2. Електроенергія є.</p>" +
                "<p>Група 2.1. Електроенергії немає з 7:00 до 9:30, з 23:00 до 00:00.</p>")!;
            var day = new DateTime(2026, 12, 10);
            Expect(d.Date == day, "дата");
            Expect(d.InfoTime == day.AddHours(9).AddMinutes(5), "час оновлення");
            Expect(UaText.Ranges(d.Groups["1.1"], day) == "22:00–24:00", "до 24:00");
            Expect(d.Groups["1.2"].Count == 0, "світло є");
            Expect(UaText.Ranges(d.Groups["2.1"], day) == "07:00–09:30, 23:00–24:00", "до 00:00 і одна цифра");
            return "усі випадки правильні";
        });

        Check("Відключення через північ", () =>
        {
            var d1 = new DateTime(2026, 12, 10);
            var days = new Dictionary<DateTime, DaySchedule>
            {
                [d1] = DemoData.Day(d1, ("4.1", "23:00", "24:00")),
                [d1.AddDays(1)] = DemoData.Day(d1.AddDays(1), ("4.1", "00:00", "02:00")),
            };
            var s = StatusCalculator.Compute(days, "4.1", d1.AddHours(23).AddMinutes(30));
            Expect(s.State == PowerState.Off && s.Current!.End == d1.AddDays(1).AddHours(2), "злиття проміжків");
            Expect(UaText.Hm(s.Current!.End, s.Current.Start.Date) == "02:00", "час кінця в сповіщенні");
            return $"{UaText.StatusLine(s, d1.AddHours(23).AddMinutes(30))}";
        });

        Check("Сповіщення про зміни графіка", () =>
        {
            var d = new DateTime(2026, 12, 10);
            var noon = d.AddHours(12);
            List<Interval> L(DateTime day, params string[] r) =>
                r.Select(x => x.Split('-')).Select(p => new Interval(day + TimeSpan.Parse(p[0]), day + TimeSpan.Parse(p[1]))).ToList();
            Dictionary<DateTime, List<Interval>> D(params (DateTime Day, List<Interval> L)[] x) => x.ToDictionary(t => t.Day, t => t.L);
            string? Msg(Dictionary<DateTime, List<Interval>>? o, Dictionary<DateTime, List<Interval>> n, DateTime now) =>
                TrayApp.DescribeChange(o, n, "4.1", now) is { } m ? $"{m.Title} | {m.Body}" : null;

            var morningEvening = D((d, L(d, "08:00-09:30", "19:00-21:00")));
            Expect(Msg(morningEvening, D((d, L(d, "08:00-10:00", "19:00-21:00"))), noon) == null, "змінилось лише минуле — тиша");
            Expect(Msg(morningEvening, D((d, L(d, "08:00-09:30"))), noon) == "Скасували відключення на сьогодні | Черга 4.1: до кінця дня без відключень", "скасували вечірнє");
            Expect(Msg(morningEvening, D((d, L(d, "08:00-09:30", "18:00-21:00"))), noon) == "Змінився графік на сьогодні | Черга 4.1: без світла 18:00–21:00", "змінили вечірнє");
            Expect(Msg(morningEvening, D((d, L(d, "08:00-09:30", "19:00-21:00")), (d.AddDays(1), L(d.AddDays(1), "13:30-17:00"))), noon)
                   == "З'явився графік на завтра | Черга 4.1: без світла 13:30–17:00", "графік на завтра");
            Expect(Msg(morningEvening, D((d, L(d, "08:00-09:30", "19:00-21:00")), (d.AddDays(1), L(d.AddDays(1)))), noon) == null, "завтра без відключень — тиша");
            Expect(Msg(null, D((d, L(d, "19:00-21:00"))), noon) == null, "перше завантаження — тиша");
            Expect(Msg(new(), D((d, L(d, "19:00-21:00"))), noon) == "З'явився графік на сьогодні | Черга 4.1: без світла 19:00–21:00", "графік з'явився після перерви");
            Expect(Msg(morningEvening, new(), noon) == null, "графік зник — тиша");
            Expect(Msg(morningEvening, morningEvening, noon) == null, "нічого не змінилось — тиша");
            return "9 випадків правильні";
        });

        Check("Сучасні сповіщення Windows (без показу)", () =>
        {
            var xml = new XmlDocument();
            xml.LoadXml("<toast scenario=\"urgent\"><visual><binding template=\"ToastGeneric\"><text>t</text></binding></visual></toast>");
            var toast = new ToastNotification(xml);
            var notifier = ToastNotificationManager.CreateToastNotifier("Strum.Lviv.Svitlo");
            return $"бібліотека завантажилась, стан дозволу: {notifier.Setting}";
        });

        Check("Оновлення: розбір релізу GitHub", () =>
        {
            static string Json(string tag, string name = "Strum.exe", string digest = "\"sha256:ab\"") =>
                "{\"tag_name\":\"" + tag + "\",\"assets\":[{\"name\":\"" + name + "\",\"size\":5,\"digest\":" + digest + ",\"browser_download_url\":\"u\"}]}";
            foreach (var tag in new[] { "1.0.10", "v1.0.10", "v.1.0.10" })
                Expect(Updater.ParseRelease(Json(tag)) is { } r && r.Version == new Version(1, 0, 10) && r.Sha256 == "ab", tag);
            Expect(Updater.ParseRelease(Json("1.0.10"))!.Version > new Version(1, 0, 9), "1.0.10 новіша за 1.0.9");
            Expect(Updater.ParseRelease(Json("beta")) == null, "незрозуміла версія");
            Expect(Updater.ParseRelease(Json("1.0.10", name: "other.zip")) == null, "немає Strum.exe");
            Expect(Updater.ParseRelease(Json("1.0.10", digest: "null")) == null, "немає контрольної суми");
            return $"поточна версія {Updater.Current}";
        });

        Check("Панель задач", () =>
        {
            var s = Screen.PrimaryScreen!;
            var (area, edge) = Taskbar.FreeArea(s, 48);
            return $"екран {s.Bounds.Size}, вільно до y={area.Bottom}, край {edge}";
        });

        Check("Скло", () => PopupForm.GlassSupported ? "підтримується" : "немає (буде звичайний фон)");

        File.WriteAllLines(outFile, lines);
    }

    private static void Expect(bool ok, string what)
    {
        if (!ok) throw new Exception($"не збігається: {what}");
    }
}
