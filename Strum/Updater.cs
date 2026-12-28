using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Strum;

/// <summary>
/// Тихе оновлення з GitHub Releases.
/// 1) Програма знаходить новішу версію, завантажує її в %APPDATA%\Strum\update і перевіряє контрольну суму.
/// 2) У спокійний момент запускає завантажений файл у режимі --apply-update і закривається.
/// 3) Той файл ставить себе на місце старого .exe і запускає його.
///    Якщо нова версія одразу падає — повертає стару.
/// </summary>
public sealed class Updater
{
#if UPDATE_TEST // лише для перевірки на своєму комп'ютері; у звичайну збірку не потрапляє
    private const string Url = "http://localhost:8765/latest.json";
#else
    private const string Url = "https://api.github.com/repos/Khomychh/strum/releases/latest";
#endif
    private const string AssetName = "Strum.exe";
    public const string ApplyArg = "--apply-update";
    public const string AfterUpdateArg = "--after-update";

    /// <summary>Скільки разів пробувати встановити ту саму версію.</summary>
    private const int MaxAttempts = 3;

    private static readonly string Dir = Path.Combine(Settings.DataDir, "update");
    private static readonly string NewExe = Path.Combine(Dir, "Strum.exe");
    private static readonly string BackupExe = Path.Combine(Dir, "Strum.old.exe");
    private static readonly string AttemptsPath = Path.Combine(Settings.DataDir, "update-attempts.json");
    private static readonly string LogPath = Path.Combine(Settings.DataDir, "update.log");

    public static Version Current { get; } = Short(typeof(Updater).Assembly.GetName().Version!);

    /// <summary>Версія, яка вже завантажена, перевірена і чекає на встановлення.</summary>
    public Version? Ready { get; private set; }

    private bool _checking;

    public sealed record Release(Version Version, string Url, long Size, string Sha256);

    private sealed record Attempts(string Version, int Count);

    // ---------- Перевірка і завантаження ----------

    /// <summary>false — GitHub недоступний (наприклад, Wi-Fi ще не підключився), варто скоро спробувати знову.</summary>
    public async Task<bool> CheckAsync()
    {
        if (_checking || Ready != null) return true;
        // Запуск із Visual Studio (поруч лежить Strum.dll) не оновлюємо.
        if (Environment.ProcessPath is not { } exe || File.Exists(Path.Combine(AppContext.BaseDirectory, "Strum.dll"))) return true;

        _checking = true;
        bool reached = false;
        try
        {
            Cleanup();

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Strum/{Current}");

            var json = await http.GetStringAsync(Url);
            reached = true;
            var release = ParseRelease(json);
            if (release == null || release.Version <= Current) return true;
            if (AttemptCount(release.Version) >= MaxAttempts) return true;
            if (!CanWriteNextTo(exe))
            {
                Log($"є версія {release.Version}, але в папку програми не можна записувати: {Path.GetDirectoryName(exe)}");
                return true;
            }

            Directory.CreateDirectory(Dir);
            await DownloadAsync(http, release);
            SaveAttempts(release.Version, AttemptCount(release.Version) + 1);

            // Якщо версію в релізі вказали неправильно, програма оновлювалась би безкінечно.
            var info = FileVersionInfo.GetVersionInfo(NewExe);
            var actual = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            if (actual != release.Version)
                throw new InvalidDataException($"у релізі вказано версію {release.Version}, а у файлі — {actual}");

            Ready = release.Version;
            Log($"версію {release.Version} завантажено, чекає на встановлення");
        }
        catch (Exception ex)
        {
            Log($"не вдалося перевірити або завантажити: {ex.GetType().Name}: {ex.Message}");
            Cleanup();
        }
        finally
        {
            _checking = false;
        }
        return reached;
    }

    /// <summary>Розбирає відповідь GitHub. null — немає файлу програми, контрольної суми або зрозумілої версії.</summary>
    public static Release? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // Назви бувають різні: "1.0.1", "v1.0.0", "v.1.0.2".
        var m = Regex.Match(root.GetProperty("tag_name").GetString() ?? "", @"^v?\.?(\d{1,5})\.(\d{1,5})\.(\d{1,5})$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var version = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AssetName) continue;
            const string prefix = "sha256:";
            var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "";
            if (!digest.StartsWith(prefix)) return null;
            return new Release(version, asset.GetProperty("browser_download_url").GetString()!,
                asset.GetProperty("size").GetInt64(), digest[prefix.Length..]);
        }
        return null;
    }

    private static async Task DownloadAsync(HttpClient http, Release release)
    {
        // Timeout у HttpClient не діє на читання тіла в потоковому режимі — обмежуємо самі.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var response = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();

        await using (var file = File.Create(NewExe))
            await response.Content.CopyToAsync(file, cts.Token);

        await using var check = File.OpenRead(NewExe);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, cts.Token));
        if (check.Length != release.Size || !hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("файл завантажився пошкодженим");
    }

    // ---------- Встановлення ----------

    /// <summary>
    /// Запускає встановлення. true — програмі треба негайно закритися.
    /// Чекаємо, доки нова версія подасть сигнал, що справді запустилася: якщо файл непрацездатний
    /// або його заблокував антивірус, стара програма просто працює далі.
    /// </summary>
    public async Task<bool> StartInstallAsync()
    {
        if (Ready is not { } version || Environment.ProcessPath is not { } exe) return false;
        try
        {
            using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, SignalName(Environment.ProcessId));
            var start = new ProcessStartInfo(NewExe) { UseShellExecute = false, WorkingDirectory = Dir };
            start.ArgumentList.Add(ApplyArg);
            start.ArgumentList.Add(exe);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            using var helper = Process.Start(start)!;

            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(60) && !helper.HasExited)
            {
                if (signal.WaitOne(0)) return true;
                await Task.Delay(200);
            }
            try { helper.Kill(); } catch { }
            Log($"версія {version} не запускається — лишаємо поточну");
        }
        catch (Exception ex)
        {
            Log($"не вдалося почати встановлення: {ex.Message}");
        }
        Ready = null; // наступна перевірка спробує ще раз (не більше MaxAttempts)
        return false;
    }

    private static string SignalName(int pid) => $@"Local\{Settings.AppId}.Update.{pid}";

    /// <summary>Працює вже нова версія, запущена з папки update: замінює старий .exe собою.</summary>
    public static void Apply(string target, int oldPid)
    {
        try
        {
            // Спершу беремо стару програму «на облік», а тоді дозволяємо їй закритися.
            using var old = Process.GetProcessById(oldPid);
            _ = old.SafeHandle;
            if (EventWaitHandle.TryOpenExisting(SignalName(oldPid), out var signal))
                using (signal) signal.Set();

            if (!old.WaitForExit(30_000))
            {
                Log("стара версія не закрилася вчасно — закриваємо примусово");
                old.Kill();
                old.WaitForExit(5_000);
            }
        }
        catch (Exception ex) { Log($"стара версія вже закрита: {ex.Message}"); }

        bool replaced = false;
        try
        {
            File.Copy(target, BackupExe, overwrite: true);
            Replace(Environment.ProcessPath!, target);
            replaced = true;
            Log($"встановлено версію {Current}");
        }
        catch (Exception ex)
        {
            Log($"не вдалося замінити файл: {ex.Message}");
        }

        // У будь-якому разі програма має знову запуститися — нова або стара.
        if (StartAndWatch(target) || !replaced) return;

        // Спробу вже пораховано під час завантаження, тож безкінечного кола не буде.
        try
        {
            Replace(BackupExe, target);
            Log($"версія {Current} не запустилася — повернуто попередню");
        }
        catch (Exception ex)
        {
            Log($"не вдалося повернути попередню версію, запускаємо запасну копію: {ex.Message}");
            target = BackupExe;
        }
        try { using var app = Start(target); }
        catch (Exception ex) { Log($"не вдалося запустити: {ex.Message}"); }
    }

    /// <summary>
    /// Скільки стежити за щойно встановленою версією. Має бути менше, ніж час до першої перевірки оновлень
    /// (60 с, TrayApp) — та перевірка прибирає запасну копію.
    /// </summary>
    private const int WatchMs = 45_000;

    private static Process Start(string exe, params string[] args) =>
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) })!;

    /// <summary>true — програма працює (або користувач сам її закрив).</summary>
    private static bool StartAndWatch(string exe)
    {
        try
        {
            using var app = Start(exe, AfterUpdateArg);
            return !app.WaitForExit(WatchMs) || app.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log($"не вдалося запустити: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Перший запуск після оновлення: помилка у вікні зазвичай лише показує діалог, і програма ніби «працює».
    /// Тут замість діалогу закриваємось з кодом помилки, щоб повернулася попередня версія.
    /// </summary>
    public static void ExitOnEarlyErrors()
    {
        var uptime = Stopwatch.StartNew();
        Application.ThreadException += (_, e) =>
        {
            Log($"помилка в програмі: {e.Exception}");
            if (uptime.ElapsedMilliseconds < WatchMs) Environment.Exit(1);
            using var dialog = new ThreadExceptionDialog(e.Exception); // далі — як звичайно у Windows Forms
            if (dialog.ShowDialog() == DialogResult.Abort) Application.Exit();
        };
    }

    /// <summary>Спершу копіюємо поруч, а тоді підміняємо одним рухом — щоб .exe ніколи не лишився недописаним.</summary>
    private static void Replace(string source, string target)
    {
        var temp = target + ".tmp";
        try
        {
            File.Copy(source, temp, overwrite: true);
            for (int i = 1; ; i++)
            {
                try { File.Move(temp, target, overwrite: true); return; }
                // Антивірус може ненадовго притримати файл.
                catch (Exception ex) when (i < 10 && (ex is IOException or UnauthorizedAccessException)) { Thread.Sleep(1000); }
            }
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    // ---------- Допоміжне ----------

    private static Version Short(Version v) => new(v.Major, v.Minor, v.Build);

    private static bool CanWriteNextTo(string exe)
    {
        try
        {
            using var f = new FileStream(exe + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Прибирає завантажене минулого разу (два файли по ~55 МБ).</summary>
    private static void Cleanup()
    {
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true); } catch { }
    }

    private static int AttemptCount(Version version)
    {
        try
        {
            if (File.Exists(AttemptsPath) && JsonSerializer.Deserialize<Attempts>(File.ReadAllText(AttemptsPath)) is { } a &&
                a.Version == version.ToString()) return a.Count;
        }
        catch { }
        return 0;
    }

    private static void SaveAttempts(Version version, int count)
    {
        Directory.CreateDirectory(Settings.DataDir);
        File.WriteAllText(AttemptsPath, JsonSerializer.Serialize(new Attempts(version.ToString(), count)));
    }

    private static void Log(string text)
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDir);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 200_000) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
        }
        catch { }
    }
}
