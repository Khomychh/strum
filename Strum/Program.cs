namespace Strum;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Службовий режим для перевірки дизайну: Strum.exe --render <папка>
        if (args.Length == 2 && args[0] == "--render")
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Preview.Run(args[1]);
            return;
        }

        // Самоперевірка: Strum.exe --selftest <файл>
        if (args.Length == 2 && args[0] == "--selftest")
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            SelfTest.Run(args[1]);
            return;
        }

        // Демо-режим: Strum.exe --demo [--quiet] (може працювати поруч зі звичайною копією).
        // --quiet — без сповіщень.
        if (args.Length >= 1 && args[0] == "--demo")
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Notifier.Init();
            Application.Run(new TrayApp(demo: true, quiet: args.Contains("--quiet")));
            return;
        }

        // Встановлення оновлення (програма запускає це сама, див. Updater.cs).
        if (args.Length == 3 && args[0] == Updater.ApplyArg && int.TryParse(args[2], out int oldPid))
        {
            Updater.Apply(args[1], oldPid);
            return;
        }

#if UPDATE_CRASH // лише для перевірки: зламана версія, після якої має повернутися попередня
        Environment.Exit(1);
#endif

        // Дозволяємо лише одну копію програми.
        using var mutex = new Mutex(true, $@"Local\{Settings.AppId}.Lviv.SingleInstance", out bool isFirst);
        if (!isFirst) return;

        if (args.Contains(Updater.AfterUpdateArg)) Updater.ExitOnEarlyErrors();

        // Щоб після перезавантаження Windows не питала знову «Запустити цей файл?».
        WebMark.Remove();

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Notifier.Init();
        Application.Run(new TrayApp());
    }
}
