using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Strum;

/// <summary>
/// Сучасні сповіщення Windows 10/11 (як у справжніх програм) з назвою та іконкою «Струм».
/// Програмі не потрібна інсталяція: досить зареєструвати її ім'я в реєстрі користувача.
/// </summary>
public static class Notifier
{
    private const string Aumid = Settings.AppId + ".Lviv.Svitlo";
    private static readonly string IconsDir = Path.Combine(Settings.DataDir, "icons");
    private static bool _ready;

    /// <summary>Користувач натиснув на сповіщення.</summary>
    public static event Action? Clicked;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>Викликати один раз на старті, до показу будь-яких вікон.</summary>
    public static void Init()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(Aumid);

            Directory.CreateDirectory(IconsDir);
            var appIcon = Path.Combine(IconsDir, "app.png");
            using (var b = TrayIconRenderer.RenderAppIcon(256)) b.Save(appIcon, ImageFormat.Png);
            foreach (var level in Enum.GetValues<Level>())
                using (var b = TrayIconRenderer.RenderAppIcon(128, level)) b.Save(IconPath(level), ImageFormat.Png);

            using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{Aumid}");
            key.SetValue("DisplayName", "Струм");
            key.SetValue("IconUri", appIcon);
            key.SetValue("IconBackgroundColor", "FF1A1D24");
            _ready = true;
        }
        catch (Exception ex)
        {
            _ready = false;
            Log($"INIT FAIL: {ex.Message}");
        }
    }

    /// <summary>Короткий журнал сповіщень (%APPDATA%\Strum\notifications.log) — щоб розуміти, якщо щось не показалось.</summary>
    private static void Log(string line)
    {
        try { File.AppendAllText(Path.Combine(Settings.DataDir, "notifications.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}"); }
        catch { }
    }

    /// <summary>
    /// Термінові сповіщення (з червоним "!") є у Windows 11 22H2+. Вони можуть проходити крізь "Не турбувати",
    /// якщо користувач дозволив це в Параметри → Система → Сповіщення → Струм.
    /// </summary>
    private static bool UrgentSupported => Environment.OSVersion.Version.Build >= 22546;

    private static string IconPath(Level level) => Path.Combine(IconsDir, $"bolt-{level}.png");

    /// <summary>Показати сповіщення. Повертає false, якщо не вдалося (тоді покажемо старим способом).</summary>
    public static bool Show(string title, string body, Level level, bool urgent = false)
    {
        if (!_ready) return false;
        try
        {
            var logo = new Uri(IconPath(level)).AbsoluteUri;
            var xml = new XmlDocument();
            xml.LoadXml(
                (urgent && UrgentSupported ? "<toast scenario=\"urgent\">" : "<toast>") +
                "<visual><binding template=\"ToastGeneric\">" +
                $"<text>{SecurityElement.Escape(title)}</text>" +
                $"<text>{SecurityElement.Escape(body)}</text>" +
                $"<image placement=\"appLogoOverride\" src=\"{SecurityElement.Escape(logo)}\"/>" +
                "</binding></visual></toast>");
            var toast = new ToastNotification(xml);
            toast.Activated += (_, _) => Clicked?.Invoke();
            ToastNotificationManager.CreateToastNotifier(Aumid).Show(toast);
            Log($"OK: {title}");
            return true;
        }
        catch (Exception ex)
        {
            Log($"FAIL: {title}: {ex.Message}");
            return false;
        }
    }
}
