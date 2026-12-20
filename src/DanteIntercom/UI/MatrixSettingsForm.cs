using System.Diagnostics;

namespace DanteIntercom.UI;

/// <summary>Настройки программы на ПК матрицы (не профиля шоу): обновления, окно, брандмауэр, режим запуска.</summary>
public sealed class MatrixSettingsForm : Form
{
    public const string FirewallRuleName = "Dante Intercom";

    private readonly AppSettings _s;
    private readonly Func<Task<string>> _checkUpdates;
    private readonly CheckBox _autoUpd = new() { AutoSize = true, Text = "Проверять обновления автоматически (установка — только по вашей команде)" };
    private readonly CheckBox _onTop = new() { AutoSize = true, Text = "Окно матрицы поверх всех окон" };
    private readonly TextBox _token = new() { Width = 360, UseSystemPasswordChar = true };
    private readonly Label _updStatus = new() { AutoSize = true, ForeColor = Color.DimGray };
    private readonly Label _fwStatus = new() { AutoSize = true };

    /// <summary>Пользователь попросил сменить режим запуска.</summary>
    public bool SwitchModeRequested { get; private set; }

    public MatrixSettingsForm(AppSettings s, Func<Task<string>> checkUpdates)
    {
        _s = s;
        _checkUpdates = checkUpdates;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Настройки программы — матрица";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };

        // ---- Обновления ----
        var check = Btn("Проверить обновления сейчас");
        check.Click += async (_, _) =>
        {
            check.Enabled = false; _updStatus.Text = "Проверка…";
            try { _updStatus.Text = await _checkUpdates(); }
            finally { check.Enabled = true; }
        };
        root.Controls.Add(Group("Обновления",
            new Label { AutoSize = true, Text = $"Установлена версия {Updater.CurrentVersion}." },
            _autoUpd,
            Line(new Label { AutoSize = true, Text = "Токен GitHub (нужен только для приватного репозитория):", Margin = new Padding(3, 7, 3, 3) }),
            _token,
            Line(check, _updStatus),
            Hint("Найденное обновление скачивается в фоне. Ссылка «Установить и перезапустить матрицу» появится вверху окна; " +
                 "панели потеряют связь на несколько секунд и переподключатся сами.")));

        // ---- Брандмауэр ----
        var fwBtn = Btn("Разрешить подключения панелей…");
        fwBtn.Click += async (_, _) =>
        {
            fwBtn.Enabled = false;
            try
            {
                var err = await Task.Run(AddFirewallRule);
                if (err != null) MessageBox.Show(this, err, "Брандмауэр Windows", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                await RefreshFirewall();
            }
            finally { fwBtn.Enabled = true; }
        };
        root.Controls.Add(Group("Брандмауэр Windows",
            Hint("Матрица принимает подключения панелей по сети. Брандмауэр Windows по умолчанию может их блокировать, и тогда панели " +
                 "не найдут матрицу. Кнопка добавляет разрешающее правило для этой программы (один раз на этом ПК, Windows попросит права администратора)."),
            _fwStatus,
            fwBtn));

        // ---- Окно и запуск ----
        var folder = Btn("Открыть папку настроек");
        folder.Click += (_, _) => { Directory.CreateDirectory(AppSettings.Folder); Process.Start("explorer.exe", AppSettings.Folder); };
        var mode = Btn("Сменить режим запуска…");
        mode.Click += (_, _) => { SwitchModeRequested = true; Save(); DialogResult = DialogResult.OK; Close(); };
        root.Controls.Add(Group("Окно и запуск",
            _onTop,
            new Label { AutoSize = true, Text = "Режим запуска: матрица (сервер).", Margin = new Padding(3, 8, 3, 3) },
            Line(mode, folder)));

        // ---- Кнопки ----
        var ok = Btn("Сохранить"); ok.DialogResult = DialogResult.OK;
        var cancel = Btn("Отмена"); cancel.DialogResult = DialogResult.Cancel;
        ok.Click += (_, _) => Save();
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, 8, 0, 0) };
        buttons.Controls.Add(cancel); buttons.Controls.Add(ok);
        root.Controls.Add(buttons);
        AcceptButton = ok; CancelButton = cancel;
        Controls.Add(root);

        _autoUpd.Checked = s.CheckUpdates;
        _onTop.Checked = s.AlwaysOnTop;
        _token.Text = s.GitHubToken ?? "";
        Shown += async (_, _) =>
        {
            // Растягиваем группы по самой широкой, чтобы колонка выглядела ровно.
            int w = root.Controls.OfType<GroupBox>().Max(g => g.Width);
            foreach (var g in root.Controls.OfType<GroupBox>()) g.MinimumSize = new Size(w, 0);
            buttons.MinimumSize = new Size(w, 0);
            await RefreshFirewall();
        };
    }

    private void Save()
    {
        _s.CheckUpdates = _autoUpd.Checked;
        _s.AlwaysOnTop = _onTop.Checked;
        _s.GitHubToken = _token.Text.Trim();
        _s.Save();
    }

    private async Task RefreshFirewall()
    {
        _fwStatus.ForeColor = Color.DimGray;
        _fwStatus.Text = "Проверка правила…";
        bool? ok = await Task.Run(FirewallRuleExists);
        _fwStatus.Text = ok switch
        {
            true => "Правило «Dante Intercom» есть — подключения разрешены.",
            false => "Правила нет — панели с других ПК могут не подключиться.",
            _ => "Не удалось проверить правило.",
        };
        _fwStatus.ForeColor = ok switch { true => Color.ForestGreen, false => Color.Firebrick, _ => Color.DimGray };
    }

    public static bool? FirewallRuleExists()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{FirewallRuleName}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(10000)) return null;
            return p.ExitCode == 0;
        }
        catch { return null; }
    }

    /// <summary>Добавляет правило (с запросом прав администратора). Возвращает текст ошибки или null.</summary>
    public static string AddFirewallRule()
    {
        var exe = Updater.ExePath;
        var cmd = $"/c netsh advfirewall firewall delete rule name=\"{FirewallRuleName}\" & " +
                  $"netsh advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow program=\"{exe}\" enable=yes profile=any";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", cmd) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return "Не удалось запустить netsh.";
            p.WaitForExit(15000);
            return p.ExitCode == 0 ? null : "netsh завершился с кодом " + p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception) { return "Права администратора не выданы — правило не добавлено."; }
        catch (Exception ex) { return ex.Message; }
    }

    private static Button Btn(string text) =>
        new() { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(90, 30), Padding = new Padding(8, 0, 8, 0), Margin = new Padding(3) };

    private static Label Hint(string text) =>
        new() { Text = text, AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = Color.DimGray, Margin = new Padding(3, 4, 3, 6) };

    private static FlowLayoutPanel Line(params Control[] c)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var x in c) { if (x is Label l) l.Margin = new Padding(6, 9, 3, 3); p.Controls.Add(x); }
        return p;
    }

    private static GroupBox Group(string title, params Control[] c)
    {
        var g = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10, 6, 10, 8), Margin = new Padding(0, 0, 0, 10) };
        var f = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        f.Controls.AddRange(c);
        g.Controls.Add(f);
        return g;
    }
}
