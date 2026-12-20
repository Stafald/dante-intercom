using DanteIntercom.Audio;
using DanteIntercom.Client;
using NAudio.CoreAudioApi;

namespace DanteIntercom.UI;

public sealed class PanelSettingsForm : Form
{
    public AppSettings Result { get; }
    /// <summary>Режим, выбранный кнопкой «Сменить режим запуска» (null — не менялся).</summary>
    public string SavedMode { get; private set; }
    /// <summary>Перезапуститься сейчас в этом режиме.</summary>
    public string RelaunchMode { get; private set; }
    private readonly HotkeyRouter _router;
    private readonly Func<Task> _checkUpdates;

    private readonly PanelInfo _panel;
    private readonly List<string> _rowKeyIds = new();
    private readonly TextBox _server = new();
    private readonly TextBox _clientName = new() { MaxLength = 40 };
    private readonly ComboBox _mic = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _hp = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _buffer = new() { Minimum = 10, Maximum = 300 };

    private readonly DataGridView _grid = new();
    private readonly ComboBox _pttMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _tap = new() { Minimum = 100, Maximum = 1500, Increment = 50 };
    private readonly CheckBox _suppress = new() { AutoSize = true };
    private readonly Label _keyHint = new() { AutoSize = true, ForeColor = Color.DimGray };

    private readonly CheckBox _onTop = new() { AutoSize = true };
    private readonly CheckBox _autoUpd = new() { AutoSize = true };
    private readonly TextBox _token = new() { UseSystemPasswordChar = true, Width = 320 };

    private int _capturingRow = -1;
    private int RowReply => _rowKeyIds.Count;
    private int RowClear => _rowKeyIds.Count + 1;

    public PanelSettingsForm(AppSettings s, HotkeyRouter router, PanelInfo panel, Func<Task> checkUpdates)
    {
        Result = s;
        _panel = panel;
        if (panel != null) foreach (var k in panel.Keys) _rowKeyIds.Add(AppSettings.KeyId(panel.RoleId, k.Target));
        _router = router;
        _checkUpdates = checkUpdates;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Настройки панели — Dante Intercom";
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Size = new Size(760, 640);
        MinimumSize = new Size(680, 560);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildAudioTab());
        tabs.TabPages.Add(BuildKeysTab());
        tabs.TabPages.Add(BuildOtherTab());

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 48, Padding = new Padding(8) };
        var ok = new Button { Text = "Сохранить", Width = 110, Height = 30 };
        var cancel = new Button { Text = "Отмена", Width = 100, Height = 30, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) => { if (Commit()) { DialogResult = DialogResult.OK; Close(); } };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        CancelButton = cancel;

        Controls.Add(tabs);
        Controls.Add(buttons);
        LoadValues();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_capturingRow >= 0) _router.CancelCapture();
        base.OnFormClosed(e);
    }

    private static TableLayoutPanel Table()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(12) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return t;
    }

    private static void Row(TableLayoutPanel t, string label, Control c)
    {
        int r = t.RowCount++;
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, r);
        c.Margin = new Padding(3, 4, 3, 4);
        if (c is ComboBox or TextBox) c.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        t.Controls.Add(c, 1, r);
    }

    private static Control WithLabel(Control c, Label l)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        c.Width = 80;
        l.Margin = new Padding(8, 6, 0, 0);
        p.Controls.Add(c); p.Controls.Add(l);
        return p;
    }

    private TabPage BuildAudioTab()
    {
        var page = new TabPage("Звук и связь") { AutoScroll = true };
        var t = Table();
        var devRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        var refresh = new Button { Text = "Обновить список устройств", AutoSize = true };
        refresh.Click += (_, _) => FillDevices();
        devRow.Controls.Add(refresh);
        Row(t, "Микрофон:", _mic);
        Row(t, "Наушники:", _hp);
        Row(t, "", devRow);
        Row(t, "Буфер приёма, мс:", _buffer);
        var srvRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        _server.Width = 260;
        var pick = new Button { Text = "Выбрать…", AutoSize = true };
        pick.Click += (_, _) =>
        {
            using var f = new ServerPicker(_server.Text, Result.ServerPort);
            if (f.ShowDialog(this) != DialogResult.OK) return;
            _server.Text = f.Address;
            Result.ServerPort = f.Port;
        };
        srvRow.Controls.Add(_server); srvRow.Controls.Add(pick);
        Row(t, "Адрес матрицы (пусто — автопоиск):", srvRow);
        Row(t, "Имя этого компьютера:", _clientName);

        var hint = new Label
        {
            AutoSize = false, Dock = DockStyle.Top, Height = 110, Padding = new Padding(14, 4, 14, 4), ForeColor = Color.DimGray,
            Text = "Адрес матрицы: оставьте пустым — панель сама найдёт матрицу в этой подсети. " +
                   "Можно указать IP или имя ПК (например 192.168.1.10 или 192.168.1.10:7300).\n" +
                   "Имя компьютера видно техническому директору на матрице.\n" +
                   "Буфер: меньше — ниже задержка, больше — устойчивее к щелчкам при плохой сети.",
        };
        page.Controls.Add(hint);
        page.Controls.Add(t);
        return page;
    }

    private TabPage BuildKeysTab()
    {
        var page = new TabPage("Горячие клавиши");
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.BackgroundColor = SystemColors.Window;
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Num", HeaderText = "№", ReadOnly = true, FillWeight = 12 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Клавиша панели", FillWeight = 40, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Key", HeaderText = "Горячая клавиша", ReadOnly = true, FillWeight = 40 });
        _grid.Columns.Add(new DataGridViewButtonColumn { Name = "Assign", HeaderText = "", Text = "Назначить", UseColumnTextForButtonValue = true, FillWeight = 22 });
        _grid.Columns.Add(new DataGridViewButtonColumn { Name = "Clear", HeaderText = "", Text = "Очистить", UseColumnTextForButtonValue = true, FillWeight = 20 });
        _grid.CellContentClick += GridClick;

        var opts = Table();
        opts.Dock = DockStyle.Bottom;
        Row(opts, "Режим кнопок разговора:", _pttMode);
        Row(opts, "Короткое нажатие (фиксация), мс:", _tap);
        _suppress.Text = "Не передавать назначенные клавиши другим программам";
        Row(opts, "", _suppress);
        _keyHint.Text = "«Назначить» → нажмите клавишу или комбинацию (можно одиночный модификатор, например правый Ctrl, " +
                        "или боковые кнопки мыши). Esc — отмена, Backspace — очистить. Клавиши работают глобально, даже если окно не активно.";
        _keyHint.MaximumSize = new Size(680, 0);
        Row(opts, "", _keyHint);
        _pttMode.Items.AddRange(new object[]
        {
            "Авто: короткое нажатие — фиксация, удержание — пока держишь",
            "Только удержание (PTT)",
            "Только фиксация (вкл/выкл)",
        });

        page.Controls.Add(_grid);
        page.Controls.Add(opts);
        return page;
    }

    private TabPage BuildOtherTab()
    {
        var page = new TabPage("Окно и обновления") { AutoScroll = true };
        var t = Table();
        _onTop.Text = "Окно поверх всех окон";
        Row(t, "", _onTop);
        _autoUpd.Text = "Проверять обновления автоматически";
        Row(t, "", _autoUpd);
        Row(t, "Токен GitHub (для приватного репозитория):", _token);
        var check = new Button { Text = "Проверить обновления сейчас", AutoSize = true };
        check.Click += async (_, _) => { check.Enabled = false; try { await _checkUpdates(); } finally { check.Enabled = true; } };
        Row(t, $"Версия {Updater.CurrentVersion}", check);
        var openFolder = new Button { Text = "Открыть папку настроек", AutoSize = true };
        openFolder.Click += (_, _) =>
        {
            Directory.CreateDirectory(AppSettings.Folder);
            System.Diagnostics.Process.Start("explorer.exe", AppSettings.Folder);
        };
        Row(t, "", openFolder);
        var mode = new Button { Text = "Сменить режим запуска…", AutoSize = true };
        mode.Click += (_, _) =>
        {
            var relaunch = ModeChooser.Switch(this, "panel", out var saved);
            if (saved != null) { SavedMode = saved; Result.Mode = saved; }
            if (relaunch != null) { RelaunchMode = relaunch; DialogResult = DialogResult.Cancel; Close(); }
        };
        Row(t, "Режим: панель оператора", mode);
        page.Controls.Add(t);
        return page;
    }

    // ---------------- Значения ----------------

    private void FillDevices()
    {
        var s = Result;
        var micSel = (_mic.SelectedItem as DeviceInfo)?.Id ?? s.MicDeviceId;
        var hpSel = (_hp.SelectedItem as DeviceInfo)?.Id ?? s.HeadphonesDeviceId;
        FillCombo(_mic, AudioEngine.GetDevices(DataFlow.Capture), micSel);
        FillCombo(_hp, AudioEngine.GetDevices(DataFlow.Render), hpSel);
    }

    private static void FillCombo(ComboBox cb, List<DeviceInfo> devs, string selectedId)
    {
        cb.Items.Clear();
        cb.Items.Add(new DeviceInfo("", "По умолчанию (системное устройство связи)"));
        foreach (var d in devs) cb.Items.Add(d);
        int idx = 0;
        for (int i = 0; i < cb.Items.Count; i++)
            if (((DeviceInfo)cb.Items[i]).Id == selectedId) idx = i;
        if (idx == 0 && !string.IsNullOrEmpty(selectedId))
        {
            cb.Items.Add(new DeviceInfo(selectedId, "(сохранённое устройство не подключено)"));
            idx = cb.Items.Count - 1;
        }
        cb.SelectedIndex = idx;
    }

    private void LoadValues()
    {
        var s = Result;
        FillDevices();
        _buffer.Value = Math.Clamp(s.BufferMs, 10, 300);
        _server.Text = s.ServerAddress;
        _clientName.Text = s.ClientName;

        _grid.Rows.Clear();
        for (int i = 0; i < _rowKeyIds.Count; i++)
        {
            var k = _panel.Keys[i];
            _grid.Rows.Add((i + 1).ToString(), $"{k.Name} ({DanteIntercom.Protocol.ShowConfig.KindLabel(k.Kind)})", GetRowHotkey(i).ToString());
        }
        _grid.Rows.Add("↩", "Ответ (последнему вызвавшему)", s.ReplyHotkey.ToString());
        _grid.Rows.Add("✕", "Сбросить весь разговор", s.ClearAllHotkey.ToString());

        _pttMode.SelectedIndex = (int)s.PttMode;
        _tap.Value = s.TapThresholdMs;
        _suppress.Checked = s.SuppressHotkeys;
        _onTop.Checked = s.AlwaysOnTop;
        _autoUpd.Checked = s.CheckUpdates;
        _token.Text = s.GitHubToken;
    }

    private Hotkey GetRowHotkey(int row)
    {
        if (row == RowReply) return Result.ReplyHotkey;
        if (row == RowClear) return Result.ClearAllHotkey;
        return Result.KeyHotkeys.TryGetValue(_rowKeyIds[row], out var hk) && hk != null ? hk : Hotkey.None;
    }

    private void SetRowHotkey(int row, Hotkey hk)
    {
        if (row == RowReply) Result.ReplyHotkey = hk;
        else if (row == RowClear) Result.ClearAllHotkey = hk;
        else Result.KeyHotkeys[_rowKeyIds[row]] = hk;
        _grid.Rows[row].Cells["Key"].Value = hk.ToString();
    }

    private void GridClick(object sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0) return;
        var col = _grid.Columns[e.ColumnIndex].Name;
        if (col == "Clear")
        {
            if (_capturingRow >= 0) { _router.CancelCapture(); RestoreCaptureCell(); }
            SetRowHotkey(e.RowIndex, Hotkey.None);
        }
        else if (col == "Assign")
        {
            if (_capturingRow >= 0) { _router.CancelCapture(); RestoreCaptureCell(); }
            int row = e.RowIndex;
            _capturingRow = row;
            _grid.Rows[row].Cells["Key"].Value = "Нажмите клавишу… (Esc — отмена)";
            _grid.Rows[row].Cells["Key"].Style.BackColor = Color.LightYellow;
            _router.BeginCapture(hk => BeginInvoke(() => OnCaptured(row, hk)));
        }
    }

    private void RestoreCaptureCell()
    {
        if (_capturingRow < 0) return;
        _grid.Rows[_capturingRow].Cells["Key"].Value = GetRowHotkey(_capturingRow).ToString();
        _grid.Rows[_capturingRow].Cells["Key"].Style.BackColor = Color.Empty;
        _capturingRow = -1;
    }

    private void OnCaptured(int row, Hotkey hk)
    {
        if (_capturingRow != row) return;
        RestoreCaptureCell();
        if (hk == null) return; // отмена
        if (!hk.IsEmpty)
        {
            // одна клавиша — одно действие: снимаем её с другой строки
            for (int r = 0; r < _grid.Rows.Count; r++)
                if (r != row && GetRowHotkey(r).SameAs(hk)) SetRowHotkey(r, Hotkey.None);
        }
        SetRowHotkey(row, hk);
    }

    private bool Commit()
    {
        var s = Result;
        s.MicDeviceId = (_mic.SelectedItem as DeviceInfo)?.Id ?? "";
        s.HeadphonesDeviceId = (_hp.SelectedItem as DeviceInfo)?.Id ?? "";
        s.BufferMs = (int)_buffer.Value;
        s.ServerAddress = _server.Text.Trim();
        s.ClientName = string.IsNullOrWhiteSpace(_clientName.Text) ? Environment.MachineName : _clientName.Text.Trim();
        s.PttMode = (PttMode)Math.Max(0, _pttMode.SelectedIndex);
        s.TapThresholdMs = (int)_tap.Value;
        s.SuppressHotkeys = _suppress.Checked;
        s.AlwaysOnTop = _onTop.Checked;
        s.CheckUpdates = _autoUpd.Checked;
        s.GitHubToken = _token.Text.Trim();
        return true;
    }
}
