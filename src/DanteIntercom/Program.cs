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
            var pass = args.Contains("--matrix") ? "--matrix" : args.Contains("--panel") ? "--panel" : "";
            Updater.Restart(("--updated " + pass).Trim());
            return;
        }

        var settings = AppSettings.Load();
        string mode = args.Contains("--matrix") ? "matrix" : args.Contains("--panel") ? "panel" : settings.Mode;
        if (mode != "panel" && mode != "matrix")
        {
            mode = ModeChooser.Ask();
            if (mode == null) return;
            settings.Mode = mode;
            settings.Save();
        }

        using var mutex = new Mutex(true, mode == "matrix" ? @"Local\DanteIntercom.Matrix" : @"Local\DanteIntercom.Panel", out bool created);
        if (!created && !mutex.WaitOne(afterUpdate ? 8000 : 0))
        {
            MessageBox.Show(mode == "matrix" ? "Матрица уже запущена на этом компьютере." : "Панель уже запущена на этом компьютере.",
                "Dante Intercom", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);

        Application.Run(mode == "matrix" ? new MatrixForm() : new PanelForm());
        try { mutex.ReleaseMutex(); } catch { }
    }
}

/// <summary>Первый запуск: кем будет этот компьютер.</summary>
internal static class ModeChooser
{
    public static string Ask()
    {
        using var f = new Form
        {
            Text = "Dante Intercom", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(520, 260), Font = new Font("Segoe UI", 10f),
        };
        string result = null;
        var lbl = new Label { Text = "Что запускаем на этом компьютере?", Left = 20, Top = 16, Width = 480, Height = 24, Font = new Font("Segoe UI Semibold", 11f) };
        var panel = new Button { Left = 20, Top = 52, Width = 480, Height = 70, TextAlign = ContentAlignment.MiddleLeft,
            Text = "  Панель оператора\n  Микрофон и наушники, клавиши разговора. Для всех рабочих мест." };
        var matrix = new Button { Left = 20, Top = 132, Width = 480, Height = 70, TextAlign = ContentAlignment.MiddleLeft,
            Text = "  Матрица (сервер)\n  Один ПК на всю систему: роли, конференции, Dante-шлюз. Для техдиректора." };
        panel.Click += (_, _) => { result = "panel"; f.Close(); };
        matrix.Click += (_, _) => { result = "matrix"; f.Close(); };
        var hint = new Label { Left = 20, Top = 212, Width = 480, Height = 40, ForeColor = Color.DimGray,
            Text = "Выбор запоминается. Сменить можно ярлыком с ключом --panel или --matrix, или в папке настроек." };
        f.Controls.AddRange(new Control[] { lbl, panel, matrix, hint });
        f.ShowDialog();
        return result;
    }
}
