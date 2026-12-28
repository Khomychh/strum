using System.Text.Json;
using Microsoft.Win32;

namespace Strum;

public sealed class Settings
{
    public string Group { get; set; } = "";
    /// <summary>За скільки хвилин попереджати про відключення (0 — не попереджати).</summary>
    public int NotifyMinutes { get; set; } = 30;
    public bool NotifyChanges { get; set; } = true;
    public bool Autostart { get; set; } = true;
    public bool FirstRunDone { get; set; }

#if UPDATE_TEST // тестова збірка живе окремо і не чіпає справжню програму
    public const string AppId = "StrumTest";
#else
    public const string AppId = "Strum";
#endif

    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppId);

    private static string FilePath => Path.Combine(DataDir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    /// <summary>У демо налаштування не зберігаються, щоб не зіпсувати справжні.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReadOnly { get; init; }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>Автозапуск через HKCU\...\Run — не потребує прав адміністратора.</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = Settings.AppId;

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled && Environment.ProcessPath is { } exe)
                key.SetValue(Name, $"\"{exe}\"");
            else
                key.DeleteValue(Name, throwOnMissingValue: false);
        }
        catch { }
    }
}

/// <summary>
/// Файл, отриманий з інтернету, Windows позначає прихованою позначкою (потік Zone.Identifier)
/// і питає підтвердження при кожному запуску — зокрема при автозапуску після перезавантаження.
/// Користувач уже раз погодився запустити програму, тож знімаємо позначку зі свого .exe.
/// </summary>
public static class WebMark
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool DeleteFileW(string path);

    public static void Remove()
    {
        try
        {
            if (Environment.ProcessPath is { } exe)
                DeleteFileW(exe + ":Zone.Identifier"); // якщо позначки немає — просто нічого не станеться
        }
        catch { }
    }
}

/// <summary>Windows 11 ховає нові іконки під стрілку "^". Показуємо іконку на панелі, якщо користувач ще сам не вирішував.</summary>
public static class TrayPromotion
{
    public static void TryPromote()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root == null) return;
            foreach (var name in root.GetSubKeyNames())
            {
                using var sub = root.OpenSubKey(name, writable: true);
                if (sub?.GetValue("ExecutablePath") is string path &&
                    string.Equals(path, exe, StringComparison.OrdinalIgnoreCase) &&
                    sub.GetValue("IsPromoted") == null)
                {
                    sub.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                }
            }
        }
        catch { }
    }
}
