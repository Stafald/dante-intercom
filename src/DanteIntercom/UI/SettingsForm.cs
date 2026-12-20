using DanteIntercom.Audio;
using NAudio.CoreAudioApi;

namespace DanteIntercom.UI;

public sealed class SettingsForm : Form
{
    public AppSettings Result { get; }
    private readonly HotkeyRouter _router;
    private readonly Func<Task> _checkUpdates;

    private readonly ComboBox _asio = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _rate = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _firstIn = new() { Minimum = 1, Maximum = 503 };
    private readonly NumericUpDown _firstOut = new() { Minimum = 1, Maximum = 503 };
    private readonly Label _inRange = new() { AutoSize = true }, _outRange = new() { AutoSize = true };
    private readonly ComboBox _mic = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _hp = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _buffer = new() { Minimum = 5, Maximum = 500 };

    private readonly DataGridView _grid = new();
    private readonly ComboBox _pttMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _tap = new() { Minimum = 100, Maximum = 1500, Increment = 50 };
    private readonly CheckBox _suppress = new() { AutoSize = true };
    private readonly Label _keyHint = new() { AutoSize = true, ForeColor = Color.DimGray };

    private readonly NumericUpDown _thr = new() { Minimum = -90, Maximum = -10, DecimalPlaces = 0 };
    private readonly NumericUpDown _hold = new() { Minimum = 100, Maximum = 5000, Increment = 100 };
    private readonly CheckBox _onTop = new() { AutoSize = true };
    private readonly CheckBox _autoUpd = new() { AutoSize = true };
    private readonly TextBox _token = new() { UseSystemPasswordChar = true, Width = 320 };

    private int _capturingRow = -1;
    private const int RowReply = AppSettings.ChannelCount, RowClear = AppSettings.ChannelCount + 1;

    public SettingsForm(AppSettings s, HotkeyRouter router, Func<Task> checkUpdates)
    {
        Result = s;
        _router = router;
        _checkUpdates = checkUpdates;
        Text = "Настройки — Dante Intercom";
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
        var page = new TabPage("Звук и Dante") { AutoScroll = true };
        var t = Table();
        var asioRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), Anchor = AnchorStyles.Left | AnchorStyles.Right };
        _asio.Width = 330;
        var refresh = new Button { Text = "Обновить", AutoSize = true };
        refresh.Click += (_, _) => FillDevices();
        asioRow.Controls.Add(_asio); asioRow.Controls.Add(refresh);
        Row(t, "ASIO-драйвер (Dante Virtual Soundcard):", asioRow);
        Row(t, "Частота дискретизации:", _rate);
        Row(t, "Первый входной канал DVS:", WithLabel(_firstIn, _inRange));
        Row(t, "Первый выходной канал DVS:", WithLabel(_firstOut, _outRange));
        Row(t, "Микрофон:", _mic);
        Row(t, "Наушники:", _hp);
        Row(t, "Буфер синхронизации, мс:", _buffer);
        _rate.Items.AddRange(new object[] { 44100, 48000, 88200, 96000 });
        _firstIn.ValueChanged += (_, _) => _inRange.Text = $"каналы {_firstIn.Value}–{_firstIn.Value + 9}";
        _firstOut.ValueChanged += (_, _) => _outRange.Text = $"каналы {_firstOut.Value}–{_firstOut.Value + 9}";

        var hint = new Label
        {
            AutoSize = false, Dock = DockStyle.Top, Height = 110, Padding = new Padding(14, 4, 14, 4), ForeColor = Color.DimGray,
            Text = "DVS должен работать в режиме ASIO, с числом каналов не меньше 20 (например, 32×32), и с той же частотой, что и сеть Dante.\n" +
                   "Входы DVS 11–20 — голос собеседников по каналам 1–10, выходы DVS 11–20 — ваш микрофон в каналы 1–10. " +
                   "Маршрутизация между ПК операторов делается в Dante Controller.\n" +
                   "Буфер: меньше — ниже задержка, больше — устойчивее к щелчкам.",
        };
        page.Controls.Add(hint);
        page.Controls.Add(t);
        return page;
    }

    private TabPage BuildKeysTab()
    {
        var page = new TabPage("Каналы и клавиши");
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.BackgroundColor = SystemColors.Window;
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Num", HeaderText = "№", ReadOnly = true, FillWeight = 12 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Название", FillWeight = 40, MaxInputLength = 32 });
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
        var page = new TabPage("Индикация и обновления") { AutoScroll = true };
        var t = Table();
        Row(t, "Порог «канал говорит», dBFS:", _thr);
        Row(t, "Удержание индикации, мс:", _hold);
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
        page.Controls.Add(t);
        return page;
    }

    // ---------------- Значения ----------------

    private void FillDevices()
    {
        var s = Result;
        _asio.Items.Clear();
        var drivers = AudioEngine.GetAsioDrivers();
        _asio.Items.AddRange(drivers);
        var pick = AudioEngine.PickDanteDriver(s.AsioDriver);
        if (!string.IsNullOrEmpty(s.AsioDriver) && !drivers.Contains(s.AsioDriver))
        {
            _asio.Items.Insert(0, s.AsioDriver + " (не найден)");
            _asio.SelectedIndex = 0;
        }
        else if (!string.IsNullOrEmpty(pick)) _asio.SelectedItem = pick;
        else if (_asio.Items.Count > 0) _asio.SelectedIndex = 0;

        FillCombo(_mic, AudioEngine.GetDevices(DataFlow.Capture), s.MicDeviceId);
        FillCombo(_hp, AudioEngine.GetDevices(DataFlow.Render), s.HeadphonesDeviceId);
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
        _rate.SelectedItem = s.SampleRate;
        if (_rate.SelectedIndex < 0) { _rate.Items.Add(s.SampleRate); _rate.SelectedItem = s.SampleRate; }
        _firstIn.Value = s.FirstInputChannel;
        _firstOut.Value = s.FirstOutputChannel;
        _inRange.Text = $"каналы {_firstIn.Value}–{_firstIn.Value + 9}";
        _outRange.Text = $"каналы {_firstOut.Value}–{_firstOut.Value + 9}";
        _buffer.Value = s.BufferMs;

        _grid.Rows.Clear();
        for (int i = 0; i < AppSettings.ChannelCount; i++)
            _grid.Rows.Add((i + 1).ToString(), s.Channels[i].Name, s.Channels[i].Hotkey.ToString());
        _grid.Rows.Add("↩", "Ответ (последнему вызвавшему)", s.ReplyHotkey.ToString());
        _grid.Rows.Add("✕", "Сбросить весь разговор", s.ClearAllHotkey.ToString());
        _grid.Rows[RowReply].Cells["Name"].ReadOnly = true;
        _grid.Rows[RowClear].Cells["Name"].ReadOnly = true;

        _pttMode.SelectedIndex = (int)s.PttMode;
        _tap.Value = s.TapThresholdMs;
        _suppress.Checked = s.SuppressHotkeys;
        _thr.Value = (decimal)Math.Clamp(s.ActivityThresholdDb, -90, -10);
        _hold.Value = s.ActivityHoldMs;
        _onTop.Checked = s.AlwaysOnTop;
        _autoUpd.Checked = s.CheckUpdates;
        _token.Text = s.GitHubToken;
    }

    private Hotkey GetRowHotkey(int row) => row switch
    {
        RowReply => Result.ReplyHotkey,
        RowClear => Result.ClearAllHotkey,
        _ => Result.Channels[row].Hotkey,
    };

    private void SetRowHotkey(int row, Hotkey hk)
    {
        if (row == RowReply) Result.ReplyHotkey = hk;
        else if (row == RowClear) Result.ClearAllHotkey = hk;
        else Result.Channels[row].Hotkey = hk;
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
        if (_asio.SelectedItem is string drv) s.AsioDriver = drv.EndsWith(" (не найден)") ? s.AsioDriver : drv;
        if (_rate.SelectedItem is int rate) s.SampleRate = rate;
        s.FirstInputChannel = (int)_firstIn.Value;
        s.FirstOutputChannel = (int)_firstOut.Value;
        s.MicDeviceId = (_mic.SelectedItem as DeviceInfo)?.Id ?? "";
        s.HeadphonesDeviceId = (_hp.SelectedItem as DeviceInfo)?.Id ?? "";
        s.BufferMs = (int)_buffer.Value;

        _grid.EndEdit();
        for (int i = 0; i < AppSettings.ChannelCount; i++)
        {
            var name = (_grid.Rows[i].Cells["Name"].Value as string ?? "").Trim();
            s.Channels[i].Name = string.IsNullOrEmpty(name) ? $"Канал {i + 1}" : name;
        }
        s.PttMode = (PttMode)Math.Max(0, _pttMode.SelectedIndex);
        s.TapThresholdMs = (int)_tap.Value;
        s.SuppressHotkeys = _suppress.Checked;
        s.ActivityThresholdDb = (float)_thr.Value;
        s.ActivityHoldMs = (int)_hold.Value;
        s.AlwaysOnTop = _onTop.Checked;
        s.CheckUpdates = _autoUpd.Checked;
        s.GitHubToken = _token.Text.Trim();
        return true;
    }
}
