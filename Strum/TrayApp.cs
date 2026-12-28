using Microsoft.Win32;

namespace Strum;

/// <summary>Головна логіка: іконка біля годинника, таймери, сповіщення, налаштування.</summary>
public sealed class TrayApp : ApplicationContext, IPopupHost
{
    private readonly NotifyIcon _tray;
    private readonly PopupForm _popup;
    private readonly System.Windows.Forms.Timer _tick;
    private readonly System.Windows.Forms.Timer _fetch;

    private Icon? _icon;
    private string _iconKey = "";
    private readonly HashSet<DateTime> _warned = new();
    /// <summary>Попередній графік моєї черги; null — ще жодного разу не завантажували.</summary>
    private Dictionary<DateTime, List<Interval>>? _signatures;

    /// <summary>Звичайна перевірка графіка — раз на 5 хвилин.</summary>
    private const int NormalFetchMs = 5 * 60_000;

    /// <summary>Після невдачі пробуємо знову: спочатку часто, потім рідше (далі — як звичайно).</summary>
    private static readonly int[] RetryDelaysMs = { 30_000, 60_000, 2 * 60_000 };

    private int _failures;

    /// <summary>Чи є нова версія програми — перша перевірка через хвилину після запуску, далі кожні 6 годин (без інтернету — кожні 15 хв).</summary>
    private const int FirstUpdateCheckMs = 60_000, UpdateCheckMs = 6 * 60 * 60_000, UpdateRetryMs = 15 * 60_000;
    private bool _installing;

    private readonly Updater _updater = new();
    private readonly System.Windows.Forms.Timer _update = new() { Interval = FirstUpdateCheckMs };

    public Settings Settings { get; }
    public ScheduleService Service { get; } = new();
    public bool Refreshing { get; private set; }

    private readonly bool _demo;
    private readonly bool _quiet;

    public TrayApp(bool demo = false, bool quiet = false)
    {
        _demo = demo;
        _quiet = quiet;
        bool firstRun = false;
        if (demo)
        {
            // Демо: вигадані дані, нічого не зберігаємо і не чіпаємо автозапуск.
            Settings = new Settings { Group = "4.1", NotifyMinutes = 30, NotifyChanges = true, ReadOnly = true };
        }
        else
        {
            Settings = Settings.Load();
            firstRun = !Settings.FirstRunDone;
            if (firstRun)
            {
                Settings.FirstRunDone = true;
                Settings.Save();
            }
            Autostart.Apply(Settings.Autostart); // заодно оновлює шлях, якщо .exe перенесли
            Service.LoadCache();
        }
        _signatures = Signatures();

        _popup = new PopupForm(this);
        _popup.CreateControl();
        _ = _popup.Handle; // щоб можна було відкривати вікно з інших потоків (клік по сповіщенню)
        Notifier.Clicked += OnNotificationClicked;

        // Ліва кнопка — графік, права — одразу налаштування.
        _tray = new NotifyIcon { Text = "Струм" };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _popup.Toggle();
            else if (e.Button == MouseButtons.Right) _popup.ShowSettings();
        };
        _tray.BalloonTipClicked += (_, _) => _popup.ShowNearCursor();
        UpdateTray();
        _tray.Visible = true;

        _tick = new System.Windows.Forms.Timer { Interval = 15_000 };
        _tick.Tick += (_, _) => OnTick();
        _tick.Start();

        _fetch = new System.Windows.Forms.Timer { Interval = NormalFetchMs };
        _fetch.Tick += async (_, _) => await RefreshAsync();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        if (demo)
        {
            _tick.Stop();
            _ = RunDemoAsync();
            return;
        }

        _fetch.Start();
        _update.Tick += async (_, _) =>
        {
            _update.Interval = UpdateCheckMs;
            if (!await _updater.CheckAsync()) _update.Interval = UpdateRetryMs;
        };
        _update.Start();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _ = RefreshAsync();

        // Через кілька секунд Windows уже знає про нашу іконку — просимо показувати її біля годинника.
        _ = Task.Delay(4000).ContinueWith(_ => TrayPromotion.TryPromote());

        if (firstRun) _popup.ShowNearCursor(PopupView.Picker);
    }

    // ---------- Стан ----------

    public PowerStatus CurrentStatus(DateTime now) => StatusCalculator.Compute(Service.Days, Settings.Group, now);

    public void SelectGroup(string group)
    {
        Settings.Group = group;
        Settings.Save();
        _warned.Clear();
        _signatures = Signatures();
        UpdateTray();
    }

    public async Task RefreshAsync(bool manual = false)
    {
        if (Refreshing) return;
        Refreshing = true;
        _popup.UpdateView(false);
        try
        {
            await Service.RefreshAsync();
        }
        finally
        {
            Refreshing = false;
        }

        ScheduleNextFetch();

        if (!Service.LastFailed) CheckScheduleChanges();
        UpdateTray();
        _popup.UpdateView(true);

        if (manual && Service.LastFailed)
            Notify("Не вдалося оновити", Service.FailureText + (Service.Days.ContainsKey(Clock.Now.Date) ? ". Показано збережений графік." : "."), Level.Soon);
    }

    /// <summary>
    /// Коли наступна перевірка: після вдалої — через 5 хв;
    /// після невдалих — через 30 с, 1 хв, 2 хв, а далі знову кожні 5 хв.
    /// </summary>
    private void ScheduleNextFetch()
    {
        if (_demo) return;
        int interval;
        if (Service.LastFailed)
        {
            interval = _failures < RetryDelaysMs.Length ? RetryDelaysMs[_failures] : NormalFetchMs;
            _failures++;
        }
        else
        {
            _failures = 0;
            interval = NormalFetchMs;
        }
        // Зупинка й запуск — щоб відлік почався саме з цього моменту.
        _fetch.Stop();
        _fetch.Interval = interval;
        _fetch.Start();
    }

    private void OnTick()
    {
        UpdateTray();
        WarnBeforeOutage();
        _popup.UpdateView(false);
        InstallUpdateIfQuiet();
    }

    /// <summary>
    /// Встановлює завантажене оновлення (програма на кілька секунд перезапускається) — лише коли це нікому не завадить:
    /// вікно закрите і відключення не ось-ось. Інакше попередження могло б прийти двічі або запізнитися.
    /// </summary>
    private async void InstallUpdateIfQuiet()
    {
        if (_installing || _updater.Ready == null || _popup.Visible || Refreshing) return;
        var now = Clock.Now;
        var status = CurrentStatus(now);
        if (status.State == PowerState.On && status.Next is { } next &&
            next.Start - now < TimeSpan.FromMinutes(Settings.NotifyMinutes + 2)) return;

        _installing = true;
        if (await _updater.StartInstallAsync()) ExitThread();
        else _installing = false;
    }

    // ---------- Іконка і підказка ----------

    private void UpdateTray()
    {
        var now = Clock.Now;
        var status = CurrentStatus(now);

        var level = Levels.For(status, now);
        var key = $"{level}|{SystemInformation.SmallIconSize.Width}|{TrayIconRenderer.TaskbarDark}";
        if (key != _iconKey)
        {
            var old = _icon;
            _icon = TrayIconRenderer.Render(level);
            _tray.Icon = _icon;
            old?.Dispose();
            _iconKey = key;
        }

        // Підказка при наведенні — лише головне: коли вимкнуть / увімкнуть.
        var tip = status.State == PowerState.NoGroup
            ? "Натисніть, щоб вибрати свою чергу"
            : status.State == PowerState.Unknown && Service.FirstLoad
                ? "Отримуємо графік…"
                : UaText.StatusLine(status, now);
        _tray.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    // ---------- Сповіщення ----------

    private void WarnBeforeOutage()
    {
        if (Settings.NotifyMinutes <= 0) return;
        var now = Clock.Now;
        var status = CurrentStatus(now);
        if (status.State != PowerState.On || status.Next is not { } next) return;

        var left = next.Start - now;
        if (left <= TimeSpan.Zero || left > TimeSpan.FromMinutes(Settings.NotifyMinutes)) return;
        if (!_warned.Add(next.Start)) return;

        Notify($"Через {UaText.Duration(left)} вимкнуть світло",
            $"Черга {Settings.Group}: без світла з {next.Start:HH:mm} до {UaText.Hm(next.End, next.Start.Date)}",
            Levels.For(status, now), urgent: true);
    }

    /// <summary>Знімок відключень моєї черги по днях — щоб потім порівняти зі свіжим графіком.</summary>
    private Dictionary<DateTime, List<Interval>>? Signatures()
    {
        if (Service.LastSuccess == null) return null;
        var result = new Dictionary<DateTime, List<Interval>>();
        if (Settings.Group == "") return result;
        foreach (var (date, day) in Service.Days)
            if (day.Groups.TryGetValue(Settings.Group, out var list))
                result[date] = list.ToList();
        return result;
    }

    private void CheckScheduleChanges()
    {
        var fresh = Signatures();
        var old = _signatures;
        _signatures = fresh;
        if (fresh == null || !Settings.NotifyChanges || Settings.Group == "") return;

        if (DescribeChange(old, fresh, Settings.Group, Clock.Now) is { } msg)
            Notify(msg.Title, msg.Body, msg.Level);
    }

    /// <summary>
    /// Яке сповіщення показати після оновлення графіка (або null — нічого).
    /// Окремий метод без побічних ефектів — щоб його можна було перевірити самоперевіркою.
    /// </summary>
    public static (string Title, string Body, Level Level)? DescribeChange(
        Dictionary<DateTime, List<Interval>>? old, Dictionary<DateTime, List<Interval>> fresh, string group, DateTime now)
    {
        if (old == null) return null; // перше завантаження — порівнювати ні з чим

        var today = now.Date;
        // Порівнюємо лише те, що ще попереду: зміни в минулих годинах нікого не цікавлять.
        string Future(List<Interval> list, DateTime date) => UaText.Ranges(list.Where(i => i.End > now), date);

        foreach (var (date, list) in fresh.OrderBy(kv => kv.Key))
        {
            if (date < today) continue;
            bool isNew = !old.ContainsKey(date);
            string sig = Future(list, date);
            string oldSig = isNew ? "" : Future(old[date], date);
            if (!isNew && oldSig == sig) continue;
            string when = date == today ? "сьогодні" : date == today.AddDays(1) ? "завтра" : date.ToString("d MMMM", UaText.Uk);

            if (sig == "")
            {
                // Попереду відключень немає. Новий графік без відключень — сповіщати нема про що.
                // А от якщо майбутні відключення були і їх скасували — це варто знати.
                if (isNew || oldSig == "") continue;
                var body = date == today ? "до кінця дня без відключень" : "світло буде весь день";
                return ($"Скасували відключення на {when}", $"Черга {group}: {body}", Level.Ok);
            }

            string title = isNew ? $"З'явився графік на {when}" : $"Змінився графік на {when}";
            return (title, $"Черга {group}: без світла {sig}", Level.Soon); // одне сповіщення за раз
        }
        return null;
    }

    /// <summary>Сучасне сповіщення Windows; якщо не вийшло — старий спосіб через іконку.</summary>
    private void Notify(string title, string body, Level level, bool urgent = false)
    {
        if (_quiet) return; // тихе демо
        if (!Notifier.Show(title, body, level, urgent))
            _tray.ShowBalloonTip(10_000, title, body, level is Level.Ok or Level.None ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    private void OnNotificationClicked()
    {
        // Подія приходить не з головного потоку — перекидаємо у вікно.
        if (_popup.IsHandleCreated)
            _popup.BeginInvoke(() =>
            {
                var wa = Screen.PrimaryScreen!.WorkingArea;
                _popup.ShowNearCursor(PopupView.Main, new Point(wa.Right - 1, wa.Bottom - 1));
            });
    }

    // ---------- Налаштування ----------

    public void ChangeSettings(Action<Settings> change)
    {
        change(Settings);
        Settings.Save();
        if (!_demo) Autostart.Apply(Settings.Autostart);
        // _warned не чистимо: інакше після зміни налаштувань те саме попередження прийшло б удруге.
    }

    // ---------- Демо: Strum.exe --demo ----------

    /// <summary>
    /// Програє типовий день з вигаданим графіком: іконка, вікно і справжні сповіщення Windows.
    /// Використовує ту саму логіку, що й звичайна робота — тільки час "перемотується".
    /// </summary>
    private async Task RunDemoAsync()
    {
        var today = DateTime.Today;
        var corner = Screen.PrimaryScreen!.WorkingArea;
        var anchor = new Point(corner.Right - 1, corner.Bottom - 1);

        async Task Step(string time, PopupView view = PopupView.Main, Action? before = null, int seconds = 7)
        {
            Clock.Fixed = today + TimeSpan.Parse(time);
            before?.Invoke();
            UpdateTray();
            _popup.ShowNearCursor(view, anchor);
            await Task.Delay(seconds * 1000);
        }

        // Спершу є лише графік на сьогодні.
        Service.SetDays(new() { [today] = DemoData.Today(today) }, today.AddHours(11).AddMinutes(55));
        _signatures = Signatures();

        Notify("Демо «Струм»", "Зараз покажу, як програма поводиться протягом дня. Це вигаданий графік.", Level.Ok);
        await Step("12:00", seconds: 6);

        // 1) Львівобленерго опублікувало графік на завтра.
        await Step("17:40", before: () =>
        {
            Service.SetDays(new()
            {
                [today] = DemoData.Today(today),
                [today.AddDays(1)] = DemoData.Day(today.AddDays(1), ("4.1", "13:30", "17:00")),
            }, Clock.Now);
            CheckScheduleChanges();
        });

        // 2) За 30 хв до відключення — попередження (жовта іконка).
        await Step("18:35", before: WarnBeforeOutage);

        // 3) Зовсім скоро (помаранчева іконка).
        await Step("18:52", seconds: 5);

        // 4) Світла немає (червона порожня блискавка).
        await Step("19:30");

        // 5) Графік на завтра змінився.
        await Step("20:10", before: () =>
        {
            Service.SetDays(new()
            {
                [today] = DemoData.Today(today),
                [today.AddDays(1)] = DemoData.Day(today.AddDays(1), ("4.1", "10:00", "12:30"), ("4.1", "18:00", "20:00")),
            }, Clock.Now);
            CheckScheduleChanges();
        });

        // 6) Світло повернулось, але зник інтернет.
        await Step("21:15", before: () =>
        {
            Service.SimulateFailure();
            Notify("Не вдалося оновити", "Немає зв'язку з сайтом Львівобленерго. Показано збережений графік.", Level.Soon);
        });

        // 7) Налаштування.
        await Step("21:15", PopupView.Settings, seconds: 6);

        _popup.Hide();
        Notify("Демо завершено", "Справжня програма й далі працює біля годинника.", Level.Ok);
        await Task.Delay(4500);
        ExitThread();
    }

    /// <summary>Кнопка "Вийти": закриваємо програму вже після того, як вікно завершить обробку кліку.</summary>
    public void Exit()
    {
        _popup.Hide();
        _popup.BeginInvoke(ExitThread);
    }

    // ---------- Системні події ----------

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // зміна теми Windows (світла/темна) або акцентного кольору
        Theme.Reload();
        _iconKey = "";
        UpdateTray();
        _popup.UpdateView(false);
    }

    private async void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        // Після сну даємо Wi-Fi кілька секунд на підключення.
        await Task.Delay(TimeSpan.FromSeconds(8));
        await RefreshAsync();
    }

    protected override void ExitThreadCore()
    {
        Notifier.Clicked -= OnNotificationClicked;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _tick.Stop();
        _fetch.Stop();
        _update.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _icon?.Dispose();
        _popup.Dispose();
        base.ExitThreadCore();
    }
}
