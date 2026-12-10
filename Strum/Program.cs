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

        // Дозволяємо лише одну копію програми.
        using var mutex = new Mutex(true, @"Local\Strum.Lviv.SingleInstance", out bool isFirst);
        if (!isFirst) return;

        // Щоб після перезавантаження Windows не питала знову «Запустити цей файл?».
        WebMark.Remove();

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Notifier.Init();
        Application.Run(new TrayApp());
    }
}
