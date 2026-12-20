using DanteIntercom.UI;

namespace DanteIntercom;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool afterUpdate = args.Contains("--updated");
        if (afterUpdate) Updater.CleanupAfterUpdate();

        // Обновление, скачанное в прошлый раз, ставим при запуске — до того как открыт звук.
        if (!afterUpdate && Updater.TryApplyPending(out _))
        {
            Updater.Restart();
            return;
        }

        using var mutex = new Mutex(true, @"Local\DanteIntercom.SingleInstance", out bool created);
        if (!created && !mutex.WaitOne(afterUpdate ? 8000 : 0))
        {
            MessageBox.Show("Dante Intercom уже запущен.", "Dante Intercom",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);

        Application.Run(new MainForm());
        try { mutex.ReleaseMutex(); } catch { }
    }
}
