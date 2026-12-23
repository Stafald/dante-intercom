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

        // --matrix и --panel — прежние имена ключей, старые ярлыки продолжают работать
        bool wantServer = args.Contains("--server") || args.Contains("--matrix");
        bool wantClient = !wantServer && (args.Contains("--client") || args.Contains("--panel"));

        bool afterUpdate = args.Contains("--updated");
        if (afterUpdate) Updater.CleanupAfterUpdate();

        // Обновление, скачанное в прошлый раз, ставим при запуске — до того как открыт звук.
        if (!afterUpdate && Updater.TryApplyPending(out _))
        {
            var pass = wantServer ? "--server" : wantClient ? "--client" : "";
            Updater.Restart(("--updated " + pass).Trim());
            return;
        }

        var settings = AppSettings.Load();
        string mode = wantServer ? "matrix" : wantClient ? "panel" : settings.Mode;
        if (mode != "panel" && mode != "matrix")
        {
            mode = ModeChooser.Ask();
            if (mode == null) return;
            settings.Mode = mode;
            settings.ModeExplicit = true;
            settings.Save();
        }

        using var mutex = new Mutex(true, mode == "matrix" ? @"Local\DanteIntercom.Matrix" : @"Local\DanteIntercom.Panel", out bool created);
        if (!created && !mutex.WaitOne(afterUpdate ? 8000 : 0))
        {
            MessageBox.Show(mode == "matrix" ? "Сервер уже запущен на этом компьютере." : "Клиент уже запущен на этом компьютере.",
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
public static class ModeChooser
{
    public static string Ask(string current = null)
    {
        using var f = new Form
        {
            Text = "Dante Intercom", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(520, 260), Font = new Font("Segoe UI", 10f),
        };
        string result = null;
        var lbl = new Label { Text = current == null ? "Что запускаем на этом компьютере?" :
            $"Сейчас: {(current == "matrix" ? "сервер" : "клиент")}. Что запускать на этом компьютере?", Left = 20, Top = 16, Width = 480, Height = 24, Font = new Font("Segoe UI Semibold", 11f) };
        var panel = new Button { Left = 20, Top = 52, Width = 480, Height = 70, TextAlign = ContentAlignment.MiddleLeft,
            Text = "  Клиент\n  Микрофон и наушники, клавиши разговора. Для всех рабочих мест." };
        var matrix = new Button { Left = 20, Top = 132, Width = 480, Height = 70, TextAlign = ContentAlignment.MiddleLeft,
            Text = "  Сервер\n  Один ПК на всю систему: роли, конференции, Dante-шлюз. Для техдиректора." };
        panel.Click += (_, _) => { result = "panel"; f.Close(); };
        matrix.Click += (_, _) => { result = "matrix"; f.Close(); };
        var hint = new Label { Left = 20, Top = 212, Width = 480, Height = 40, ForeColor = Color.DimGray,
            Text = "Выбор запоминается. Сменить можно в настройках программы кнопкой «Сменить режим запуска»." };
        f.Controls.AddRange(new Control[] { lbl, panel, matrix, hint });
        f.ShowDialog();
        return result;
    }

    public static string Label(string mode) => mode == "matrix" ? "Сервер" : "Клиент";

    /// <summary>
    /// Кнопка «Сменить режим запуска»: сохраняет выбор и спрашивает про перезапуск.
    /// Возвращает новый режим, если нужно перезапуститься в нём сейчас; иначе null.
    /// </summary>
    public static string Switch(IWin32Window owner, string current, out string saved)
    {
        saved = null;
        var mode = Ask(current);
        if (mode == null) return null;
        var s = AppSettings.Load();
        s.Mode = mode;
        s.ModeExplicit = true;
        s.Save();
        saved = mode;
        if (mode == current)
        {
            MessageBox.Show(owner, $"Режим запуска: {Label(mode)}. Ничего не изменилось.", "Режим запуска",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }
        string warn = current == "matrix" ? "\nСервер остановится — все клиенты потеряют связь." : "";
        var r = MessageBox.Show(owner, $"Теперь программа будет запускаться как «{Label(mode)}».\nПерезапустить её сейчас?{warn}",
            "Режим запуска", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        return r == DialogResult.Yes ? mode : null;
    }

    public static void Relaunch(string mode)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Updater.ExePath, "--" + mode) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось перезапустить программу: " + ex.Message, "Режим запуска", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
