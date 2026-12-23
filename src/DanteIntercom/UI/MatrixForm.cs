using System.Diagnostics;
using DanteIntercom.Audio;
using DanteIntercom.Protocol;
using DanteIntercom.Server;

namespace DanteIntercom.UI;

/// <summary>Окно матрицы (центрального сервера): профиль шоу, роли и клавиши, конференции, группы, Dante-шлюз.</summary>
public sealed class MatrixForm : Form
{
    private readonly AppSettings _s;
    private readonly MatrixServer _server;
    private ShowConfig _edit;
    private bool _dirty, _loading;

    private readonly Label _lblStatus = new(), _lblDante = new();
    private readonly Button _btnApply = new(), _btnRevert = new(), _btnExport = new(), _btnImport = new(), _btnPanel = new(), _btnSettings = new();
    private readonly LinkLabel _fwLink = new();
    private readonly LinkLabel _updateLink = new();
    private Version _pendingUpdate;

    // Онлайн
    private readonly DataGridView _online = Grid(true);
    // Роли
    private readonly ListBox _roles = new() { IntegralHeight = false };
    private readonly DataGridView _keys = Grid(false);
    private readonly DataGridViewComboBoxColumn _keyTargetCol = new() { Name = "Target", HeaderText = "Клавиша (куда говорит)", FillWeight = 70, FlatStyle = FlatStyle.Flat };
    // Конференции и группы
    private readonly ListBox _confs = new() { IntegralHeight = false };
    private readonly ListBox _groups = new() { IntegralHeight = false };
    private readonly CheckedListBox _groupTargets = new() { CheckOnClick = true, IntegralHeight = false };
    // Dante
    private readonly CheckBox _danteOn = new() { AutoSize = true, Text = "Включить Dante-шлюз (через Dante Virtual Soundcard)" };
    private readonly ComboBox _asio = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
    private readonly ComboBox _danteApi = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
    private readonly Label _wdmFound = new() { AutoSize = true, Margin = new Padding(3, 7, 12, 3) };
    private readonly Label _lblAsio = new() { Text = "ASIO-драйвер:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) };
    private readonly CheckBox _danteOnBackup = new() { AutoSize = true, Text = "Запускать шлюз и на резервном сервере (когда он активен)" };
    private readonly DataGridView _ports = Grid(false);
    private readonly CheckedListBox _portTalk = new() { CheckOnClick = true, IntegralHeight = false };
    private readonly CheckedListBox _portListen = new() { CheckOnClick = true, IntegralHeight = false };
    private readonly Button _btnRestartDante = new() { Text = "Перезапустить шлюз", AutoSize = true };
    // Сервер
    private readonly TextBox _showName = new(), _serverName = new(), _primaryAddr = new();
    private readonly NumericUpDown _port = new() { Minimum = 1025, Maximum = 65000 };
    private readonly NumericUpDown _jitter = new() { Minimum = 5, Maximum = 200 };
    private readonly ComboBox _srvRole = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    // Журнал
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 6 * 60 * 60 * 1000 };

    private sealed record Item(string Id, string Label) { public override string ToString() => Label; }

    public MatrixForm()
    {
        _s = AppSettings.Load();
        var cfg = ShowConfig.Load();
        _server = new MatrixServer(cfg);
        _server.Log += m => UiLog(m);
        _server.Changed += () => { if (IsHandleCreated) BeginInvoke(UpdateStatus); };

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"Dante Intercom — сервер {Updater.CurrentVersion}";
        Font = new Font("Segoe UI", 9.5f);
        Size = new Size(1150, 760);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Updater.ExePath); } catch { }

        BuildUi();
        _edit = _server.Config;
        LoadAll();
        _timer.Tick += (_, _) => Tick();
        _updateTimer.Tick += async (_, _) => await CheckUpdates(false);
    }

    // ===================== Построение =====================

    private static DataGridView Grid(bool readOnly)
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = SystemColors.Window,
            SelectionMode = readOnly ? DataGridViewSelectionMode.FullRowSelect : DataGridViewSelectionMode.CellSelect,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            ReadOnly = readOnly, MultiSelect = false, EditMode = DataGridViewEditMode.EditOnEnter,
        };
        g.DataError += (_, e) => { e.ThrowException = false; };
        return g;
    }

    private static Button Btn(string text, EventHandler click)
    {
        var b = new Button { Text = text, AutoSize = true, Margin = new Padding(3) };
        b.Click += click;
        return b;
    }

    private static FlowLayoutPanel Buttons(params Control[] c)
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true, Padding = new Padding(0, 4, 0, 0) };
        p.Controls.AddRange(c);
        return p;
    }

    private static Panel Titled(string title, Control body, params Control[] bottom)
    {
        var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        body.Dock = DockStyle.Fill;
        p.Controls.Add(body);
        if (bottom.Length > 0) p.Controls.Add(Buttons(bottom));
        p.Controls.Add(new Label { Text = title, Dock = DockStyle.Top, Height = 24, Font = new Font("Segoe UI Semibold", 10f) });
        return p;
    }

    private static SplitContainer Split(Control left, Control right, int leftWidth)
    {
        var sc = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        sc.Panel1.Controls.Add(left);
        sc.Panel2.Controls.Add(right);
        sc.HandleCreated += (_, _) => { try { sc.SplitterDistance = leftWidth; } catch { } };
        return sc;
    }

    private void BuildUi()
    {
        // ---- Верх: состояние и кнопки ----
        var top = new Panel { Dock = DockStyle.Top, Height = 92, Padding = new Padding(10, 6, 10, 6), BackColor = Color.FromArgb(38, 40, 45) };
        _lblStatus.ForeColor = Color.White; _lblStatus.AutoSize = false; _lblStatus.Font = new Font("Segoe UI Semibold", 10f);
        _lblStatus.SetBounds(10, 6, 800, 40);
        _lblDante.ForeColor = Color.FromArgb(180, 184, 194); _lblDante.AutoSize = false; _lblDante.SetBounds(10, 48, 800, 20);
        _updateLink.AutoSize = true; _updateLink.Location = new Point(10, 70);
        _updateLink.LinkColor = Color.FromArgb(120, 170, 255); _updateLink.ForeColor = Color.FromArgb(150, 154, 164);
        _updateLink.LinkClicked += (_, _) => RestartForUpdate();
        var right = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Color.Transparent };
        foreach (var (b, t) in new[] { (_btnPanel, "Открыть клиент на этом ПК"), (_btnSettings, "Настройки") })
        {
            b.Text = t; b.AutoSize = true; b.AutoSizeMode = AutoSizeMode.GrowAndShrink; b.MinimumSize = new Size(100, 32);
            b.Padding = new Padding(10, 0, 10, 0); b.Margin = new Padding(6, 0, 0, 0);
            b.FlatStyle = FlatStyle.Flat; b.ForeColor = Color.White; b.BackColor = Color.FromArgb(52, 55, 62);
            b.FlatAppearance.BorderColor = Color.FromArgb(70, 74, 82);
        }
        _btnPanel.Click += (_, _) => OpenPanel();
        _btnSettings.Click += async (_, _) => await OpenSettings();
        right.Controls.AddRange(new Control[] { _btnPanel, _btnSettings });
        _fwLink.AutoSize = true; _fwLink.Visible = false;
        _fwLink.LinkColor = Color.FromArgb(255, 170, 90); _fwLink.ForeColor = Color.FromArgb(255, 170, 90);
        _fwLink.Text = "Брандмауэр Windows может блокировать клиентов. Разрешить подключения";
        _fwLink.LinkArea = new LinkArea(_fwLink.Text.IndexOf("Разрешить", StringComparison.Ordinal), "Разрешить подключения".Length);
        _fwLink.LinkClicked += async (_, _) =>
        {
            var err = await Task.Run(MatrixSettingsForm.AddFirewallRule);
            if (err != null) MessageBox.Show(this, err, "Брандмауэр Windows", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            await CheckFirewall();
        };
        top.Controls.AddRange(new Control[] { _lblStatus, _lblDante, _updateLink, _fwLink, right });
        void LayoutTop()
        {
            _lblStatus.Width = _lblDante.Width = Math.Max(200, top.ClientSize.Width - right.Width - top.Padding.Horizontal - 20);
            _fwLink.Location = new Point(_updateLink.Visible && _updateLink.Text.Length > 0 ? _updateLink.Right + 20 : _updateLink.Left, _updateLink.Top);
        }
        top.Resize += (_, _) => LayoutTop();
        right.SizeChanged += (_, _) => LayoutTop();
        _updateLink.SizeChanged += (_, _) => LayoutTop();

        // ---- Низ: применить ----
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8, 6, 8, 6) };
        _btnApply.Text = "Применить"; _btnApply.Width = 130; _btnApply.Height = 32; _btnApply.Font = new Font("Segoe UI Semibold", 9.5f);
        _btnApply.Click += (_, _) => Apply();
        _btnRevert.Text = "Отменить изменения"; _btnRevert.AutoSize = true; _btnRevert.Height = 32;
        _btnRevert.Click += (_, _) => { _edit = _server.Config; LoadAll(); SetDirty(false); };
        _btnExport.Text = "Экспорт профиля…"; _btnExport.AutoSize = true; _btnExport.Height = 32; _btnExport.Click += (_, _) => Export();
        _btnImport.Text = "Импорт профиля…"; _btnImport.AutoSize = true; _btnImport.Height = 32; _btnImport.Click += (_, _) => Import();
        bottom.Controls.AddRange(new Control[] { _btnApply, _btnRevert, _btnImport, _btnExport });

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildOnlineTab());
        tabs.TabPages.Add(BuildRolesTab());
        tabs.TabPages.Add(BuildConfTab());
        tabs.TabPages.Add(BuildDanteTab());
        tabs.TabPages.Add(BuildServerTab());
        var logPage = new TabPage("Журнал");
        logPage.Controls.Add(_log);
        tabs.TabPages.Add(logPage);

        Controls.Add(tabs);
        Controls.Add(bottom);
        Controls.Add(top);
    }

    private TabPage BuildOnlineTab()
    {
        var page = new TabPage("Онлайн") { Padding = new Padding(6) };
        _online.Columns.Add("Role", "Роль");
        _online.Columns.Add("Client", "Компьютер");
        _online.Columns.Add("Addr", "Адрес");
        _online.Columns.Add("Ver", "Версия");
        _online.Columns.Add("Talk", "Говорит в");
        _online.Columns.Add("Lvl", "Микрофон");
        _online.Columns["Talk"].FillWeight = 180;
        _online.Columns["Ver"].FillWeight = 50;
        _online.Columns["Lvl"].FillWeight = 50;
        _online.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) AssignSelected(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Назначить роль…", null, (_, _) => AssignSelected());
        menu.Items.Add("Освободить роль", null, (_, _) => ReleaseSelected());
        _online.ContextMenuStrip = menu;
        _online.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0) _online.CurrentCell = _online.Rows[e.RowIndex].Cells[Math.Max(0, e.ColumnIndex)];
        };
        page.Controls.Add(_online);
        page.Controls.Add(Buttons(Btn("Назначить роль…", (_, _) => AssignSelected()), Btn("Освободить роль", (_, _) => ReleaseSelected())));
        page.Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = 40, ForeColor = Color.DimGray,
            Text = "Подключённые клиенты. Клиенты находят сервер в этой подсети сами. Выберите компьютер и нажмите «Назначить роль…», " +
                   "чтобы сменить ему роль (двойной щелчок или правая кнопка мыши — то же самое).",
        });
        return page;
    }

    private TabPage BuildRolesTab()
    {
        var page = new TabPage("Роли и клавиши");
        _roles.SelectedIndexChanged += (_, _) => { if (!_loading) LoadKeys(); };
        var left = Titled("Роли", _roles,
            Btn("Добавить", (_, _) => AddRole()), Btn("Переименовать", (_, _) => RenameRole()), Btn("Удалить", (_, _) => DeleteRole()),
            Btn("↑", (_, _) => MoveRole(-1)), Btn("↓", (_, _) => MoveRole(1)), Btn("Копировать клавиши из…", (_, _) => CopyKeys()));

        _keyTargetCol.DisplayMember = "Label";
        _keyTargetCol.ValueMember = "Id";
        _keys.Columns.Add(new DataGridViewTextBoxColumn { Name = "Num", HeaderText = "№", ReadOnly = true, FillWeight = 10 });
        _keys.Columns.Add(_keyTargetCol);
        _keys.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Listen", HeaderText = "Слушать по умолчанию (для конференций)", FillWeight = 30 });
        _keys.CurrentCellDirtyStateChanged += (_, _) => { if (_keys.IsCurrentCellDirty) _keys.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _keys.CellValueChanged += (_, e) => { if (!_loading && e.RowIndex >= 0) KeyEdited(e.RowIndex); };
        var rightP = Titled("Клавиши выбранной роли", _keys,
            Btn("Добавить клавишу", (_, _) => AddKey()), Btn("Удалить клавишу", (_, _) => DeleteKey()),
            Btn("↑", (_, _) => MoveKey(-1)), Btn("↓", (_, _) => MoveKey(1)));
        rightP.Controls.Add(new Label
        {
            Dock = DockStyle.Bottom, Height = 52, ForeColor = Color.DimGray,
            Text = "Роль — прямой вызов человека (его ответ слышен всегда). Конференция — общий канал: говорить и слушать. " +
                   "Группа — говорить сразу нескольким. Dante — внешнее устройство через шлюз. На клиенте клавиши не меняются — только горячие клавиши и громкость.",
        });
        page.Controls.Add(Split(left, rightP, 300));
        return page;
    }

    private TabPage BuildConfTab()
    {
        var page = new TabPage("Конференции и группы");
        var confP = Titled("Конференции (партийные линии)", _confs,
            Btn("Добавить", (_, _) => AddConf()), Btn("Переименовать", (_, _) => RenameConf()), Btn("Удалить", (_, _) => DeleteConf()));
        _groups.SelectedIndexChanged += (_, _) => { if (!_loading) LoadGroupTargets(); };
        var grpP = Titled("Группы (вызов нескольких сразу)", _groups,
            Btn("Добавить", (_, _) => AddGroup()), Btn("Переименовать", (_, _) => RenameGroup()), Btn("Удалить", (_, _) => DeleteGroup()));
        _groupTargets.ItemCheck += (_, e) => { if (!_loading) BeginInvoke(GroupTargetsEdited); };
        var tgtP = Titled("Кого вызывает выбранная группа", _groupTargets);
        var inner = Split(grpP, tgtP, 280);
        page.Controls.Add(Split(confP, inner, 300));
        return page;
    }

    private TabPage BuildDanteTab()
    {
        var page = new TabPage("Dante-шлюз");
        var head = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(8) };
        _danteOn.CheckedChanged += (_, _) => { if (!_loading) { _edit.Server.DanteEnabled = _danteOn.Checked; SetDirty(true); } };
        _danteOnBackup.CheckedChanged += (_, _) => { if (!_loading) { _edit.Server.DanteOnBackup = _danteOnBackup.Checked; SetDirty(true); } };
        _asio.SelectedIndexChanged += (_, _) => { if (!_loading && _asio.SelectedItem is string d) { _edit.Server.AsioDriver = d; SetDirty(true); } };
        _btnRestartDante.Click += (_, _) => _server.RestartGateway();
        var asioRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        asioRow.Controls.Add(_lblAsio);
        asioRow.Controls.Add(_asio);
        asioRow.Controls.Add(_wdmFound);
        asioRow.Controls.Add(Btn("Обновить", (_, _) => FillAsio()));
        asioRow.Controls.Add(_btnRestartDante);
        _danteApi.Items.AddRange(new object[] { "ASIO — до 64 каналов, меньше задержка", "WDM — каналы 1–16, устройства Windows" });
        _danteApi.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading) { _edit.Server.DanteApi = _danteApi.SelectedIndex == 1 ? DanteApi.Wdm : DanteApi.Asio; SetDirty(true); }
            FillAsio();
        };
        var apiRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        apiRow.Controls.Add(new Label { Text = "Подключение к DVS:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
        apiRow.Controls.Add(_danteApi);
        apiRow.Controls.Add(new Label { Text = "должно совпадать с Audio Interface в самом DVS", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(8, 7, 3, 3) });
        head.Controls.AddRange(new Control[] { _danteOn, apiRow, asioRow, _danteOnBackup });

        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Порт", FillWeight = 90, MaxInputLength = 32 });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "In", HeaderText = "Вход DVS", FillWeight = 40 });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "Out", HeaderText = "Выход DVS", FillWeight = 40 });
        _ports.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Vox", HeaderText = "VOX", FillWeight = 30 });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "Thr", HeaderText = "Порог VOX, dB", FillWeight = 45 });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "InG", HeaderText = "Усил. вх, dB", FillWeight = 45 });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "OutG", HeaderText = "Усил. вых, dB", FillWeight = 45 });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "LIn", HeaderText = "Уровень вх", FillWeight = 45, ReadOnly = true });
        _ports.Columns.Add(new DataGridViewTextBoxColumn { Name = "LOut", HeaderText = "Уровень вых", FillWeight = 45, ReadOnly = true });
        _ports.CurrentCellDirtyStateChanged += (_, _) => { if (_ports.IsCurrentCellDirty && _ports.CurrentCell is DataGridViewCheckBoxCell) _ports.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _ports.CellValueChanged += (_, e) => { if (!_loading && e.RowIndex >= 0) PortEdited(e.RowIndex); };
        _ports.SelectionChanged += (_, _) => { if (!_loading) LoadPortRouting(); };
        var portsP = Titled($"Порты шлюза (до {ShowConfig.MaxDantePorts}). Номера каналов DVS, 0 — не используется", _ports,
            Btn("Добавить порт", (_, _) => AddPort()), Btn("Удалить порт", (_, _) => DeletePort()));

        _portTalk.ItemCheck += (_, _) => { if (!_loading) BeginInvoke(PortRoutingEdited); };
        _portListen.ItemCheck += (_, _) => { if (!_loading) BeginInvoke(PortRoutingEdited); };
        var routing = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        routing.Panel1.Controls.Add(Titled("Вход порта (звук из Dante) идёт в:", _portTalk));
        routing.Panel2.Controls.Add(Titled("Выход порта (в Dante) — слушает конференции:", _portListen));

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(portsP);
        split.Panel2.Controls.Add(routing);
        split.HandleCreated += (_, _) => { try { split.SplitterDistance = 260; } catch { } };

        page.Controls.Add(split);
        page.Controls.Add(new Label
        {
            Dock = DockStyle.Bottom, Height = 56, ForeColor = Color.DimGray, Padding = new Padding(8, 0, 8, 0),
            Text = "Шлюз работает через Dante Virtual Soundcard на этом ПК (48 кГц). В Dante Controller подпишите каналы DVS на нужные устройства " +
                   "(например, внешний интерком, пульт, камерную связь). VOX — звук со входа пропускается в систему, только когда превышает порог. " +
                   "Прямой вызов порта с клиента работает и без VOX.",
        });
        page.Controls.Add(head);
        return page;
    }

    private TabPage BuildServerTab()
    {
        var page = new TabPage("Сервер") { AutoScroll = true };
        var t = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(12) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string label, Control c)
        {
            int r = t.RowCount++;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 3, 3) }, 0, r);
            c.Margin = new Padding(3, 4, 3, 4);
            if (c is TextBox or ComboBox) { c.Width = 360; }
            t.Controls.Add(c, 1, r);
        }
        _srvRole.Items.AddRange(new object[] { "Основной", "Резервный (горячий резерв)" });
        Row("Название шоу:", _showName);
        Row("Имя сервера:", _serverName);
        Row("Порт (TCP/UDP, + следующий UDP для поиска):", _port);
        Row("Джиттер-буфер приёма голоса, мс:", _jitter);
        Row("Роль сервера:", _srvRole);
        Row("Адрес основного сервера (для резервного):", _primaryAddr);
        _showName.TextChanged += (_, _) => { if (!_loading) { _edit.ShowName = _showName.Text.Trim(); SetDirty(true); } };
        _serverName.TextChanged += (_, _) => { if (!_loading) { _edit.Server.Name = _serverName.Text.Trim(); SetDirty(true); } };
        _port.ValueChanged += (_, _) => { if (!_loading) { _edit.Server.Port = (int)_port.Value; SetDirty(true); } };
        _jitter.ValueChanged += (_, _) => { if (!_loading) { _edit.Server.JitterMs = (int)_jitter.Value; SetDirty(true); } };
        _srvRole.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            _edit.Server.Role = _srvRole.SelectedIndex == 1 ? ServerRole.Backup : ServerRole.Primary;
            _primaryAddr.Enabled = _srvRole.SelectedIndex == 1;
            SetDirty(true);
        };
        _primaryAddr.TextChanged += (_, _) => { if (!_loading) { _edit.Server.PrimaryAddress = _primaryAddr.Text.Trim(); SetDirty(true); } };

        page.Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = 110, ForeColor = Color.DimGray, Padding = new Padding(14, 4, 14, 4),
            Text = "Обычно нужен один сервер — «Основной», настройки по умолчанию.\n" +
                   "Резерв (по желанию): запустите сервер на втором ПК, выберите «Резервный» и укажите адрес основного. " +
                   "Резервный сам забирает профиль шоу с основного, а если основной пропал на 3 секунды — принимает клиентов. " +
                   "Когда основной вернётся, клиенты перейдут обратно.\n" +
                   "Обновления, брандмауэр Windows и режим запуска — кнопка «Настройки» вверху окна.",
        });
        page.Controls.Add(t);
        return page;
    }

    // ===================== Загрузка значений =====================

    private List<Item> Targets(bool includeGroups, bool includeConfs, string exclude = null)
    {
        var l = new List<Item>();
        foreach (var c in includeConfs ? _edit.Conferences : new()) l.Add(new Item(c.Id, $"{c.Name}  · конференция"));
        foreach (var g in includeGroups ? _edit.Groups : new()) l.Add(new Item(g.Id, $"{g.Name}  · группа"));
        foreach (var r in _edit.Roles) if (r.Id != exclude) l.Add(new Item(r.Id, $"{r.Name}  · роль"));
        foreach (var p in _edit.DantePorts) if (p.Id != exclude) l.Add(new Item(p.Id, $"{p.Name}  · Dante"));
        return l;
    }

    private void LoadAll()
    {
        _loading = true;
        try
        {
            int ri = _roles.SelectedIndex, ci = _confs.SelectedIndex, gi = _groups.SelectedIndex;
            _roles.Items.Clear();
            foreach (var r in _edit.Roles) _roles.Items.Add(new Item(r.Id, $"{r.Name}   ({r.Keys.Count} кл.)"));
            if (_roles.Items.Count > 0) _roles.SelectedIndex = Math.Clamp(ri, 0, _roles.Items.Count - 1);
            _confs.Items.Clear();
            foreach (var c in _edit.Conferences) _confs.Items.Add(new Item(c.Id, c.Name));
            if (_confs.Items.Count > 0) _confs.SelectedIndex = Math.Clamp(ci, 0, _confs.Items.Count - 1);
            _groups.Items.Clear();
            foreach (var g in _edit.Groups) _groups.Items.Add(new Item(g.Id, $"{g.Name}   ({g.Targets.Count})"));
            if (_groups.Items.Count > 0) _groups.SelectedIndex = Math.Clamp(gi, 0, _groups.Items.Count - 1);

            _danteOn.Checked = _edit.Server.DanteEnabled;
            _danteOnBackup.Checked = _edit.Server.DanteOnBackup;
            _danteApi.SelectedIndex = _edit.Server.DanteApi == DanteApi.Wdm ? 1 : 0;
            FillAsio();
            int pi = _ports.CurrentCell?.RowIndex ?? 0;
            _ports.Rows.Clear();
            foreach (var p in _edit.DantePorts)
                _ports.Rows.Add(p.Name, p.In.ToString(), p.Out.ToString(), p.Vox, p.VoxThresholdDb.ToString("0"), p.InputGainDb.ToString("0.#"), p.OutputGainDb.ToString("0.#"), "", "");
            if (_ports.Rows.Count > 0) _ports.CurrentCell = _ports.Rows[Math.Clamp(pi, 0, _ports.Rows.Count - 1)].Cells[0];

            _showName.Text = _edit.ShowName;
            _serverName.Text = _edit.Server.Name;
            _port.Value = Math.Clamp(_edit.Server.Port, 1025, 65000);
            _jitter.Value = Math.Clamp(_edit.Server.JitterMs, 5, 200);
            _srvRole.SelectedIndex = _edit.Server.Role == ServerRole.Backup ? 1 : 0;
            _primaryAddr.Text = _edit.Server.PrimaryAddress;
            _primaryAddr.Enabled = _edit.Server.Role == ServerRole.Backup;
        }
        finally { _loading = false; }
        LoadKeys();
        LoadGroupTargets();
        LoadPortRouting();
    }

    private void FillAsio()
    {
        bool was = _loading; _loading = true;
        try
        {
            bool wdm = _edit.Server.DanteApi == DanteApi.Wdm;
            _lblAsio.Visible = _asio.Visible = !wdm;
            // при первом показе WinForms может переставить подпись после списка
            _lblAsio.Parent?.Controls.SetChildIndex(_lblAsio, 0);
            _asio.Parent?.Controls.SetChildIndex(_asio, 1);
            _wdmFound.Visible = wdm;
            if (wdm)
            {
                var ins = DanteWdm.Find(NAudio.CoreAudioApi.DataFlow.Capture);
                var outs = DanteWdm.Find(NAudio.CoreAudioApi.DataFlow.Render);
                bool ok = ins.Count > 0 || outs.Count > 0;
                _wdmFound.Text = ok ? $"Найдены каналы DVS: входы {DanteWdm.Describe(ins)}, выходы {DanteWdm.Describe(outs)}"
                                    : "Устройства DVS не найдены: запустите DVS в режиме WDM";
                _wdmFound.ForeColor = ok ? Color.ForestGreen : Color.Firebrick;
                return;
            }
            _asio.Items.Clear();
            string[] drivers;
            try { drivers = AudioEngine.GetAsioDrivers(); } catch { drivers = Array.Empty<string>(); }
            _asio.Items.AddRange(drivers);
            var cur = _edit.Server.AsioDriver;
            if (!string.IsNullOrEmpty(cur) && !drivers.Contains(cur)) _asio.Items.Insert(0, cur);
            var pick = string.IsNullOrEmpty(cur) ? AudioEngine.PickDanteDriver("") : cur;
            if (!string.IsNullOrEmpty(pick) && _asio.Items.Contains(pick)) _asio.SelectedItem = pick;
            else if (_asio.Items.Count > 0) _asio.SelectedIndex = 0;
        }
        finally { _loading = was; }
    }

    private RoleDef CurRole => _roles.SelectedIndex >= 0 && _roles.SelectedIndex < _edit.Roles.Count ? _edit.Roles[_roles.SelectedIndex] : null;
    private GroupDef CurGroup => _groups.SelectedIndex >= 0 && _groups.SelectedIndex < _edit.Groups.Count ? _edit.Groups[_groups.SelectedIndex] : null;
    private ConferenceDef CurConf => _confs.SelectedIndex >= 0 && _confs.SelectedIndex < _edit.Conferences.Count ? _edit.Conferences[_confs.SelectedIndex] : null;
    private int CurPortIndex => _ports.CurrentCell?.RowIndex ?? -1;
    private DantePortDef CurPort => CurPortIndex >= 0 && CurPortIndex < _edit.DantePorts.Count ? _edit.DantePorts[CurPortIndex] : null;

    private void LoadKeys()
    {
        _loading = true;
        try
        {
            int sel = _keys.CurrentCell?.RowIndex ?? 0;
            _keys.Rows.Clear();
            var role = CurRole;
            _keyTargetCol.DataSource = null;
            _keyTargetCol.DataSource = Targets(true, true, role?.Id);
            _keyTargetCol.DisplayMember = "Label";
            _keyTargetCol.ValueMember = "Id";
            if (role == null) return;
            for (int i = 0; i < role.Keys.Count; i++)
                _keys.Rows.Add((i + 1).ToString(), role.Keys[i].Target, role.Keys[i].ListenDefault);
            if (_keys.Rows.Count > 0) _keys.CurrentCell = _keys.Rows[Math.Clamp(sel, 0, _keys.Rows.Count - 1)].Cells[1];
        }
        finally { _loading = false; }
    }

    private void KeyEdited(int row)
    {
        var role = CurRole;
        if (role == null || row >= role.Keys.Count) return;
        var r = _keys.Rows[row];
        if (r.Cells["Target"].Value is string id && !string.IsNullOrEmpty(id)) role.Keys[row].Target = id;
        role.Keys[row].ListenDefault = r.Cells["Listen"].Value is true;
        SetDirty(true);
    }

    private void LoadGroupTargets()
    {
        _loading = true;
        try
        {
            _groupTargets.Items.Clear();
            var g = CurGroup;
            if (g == null) return;
            foreach (var it in Targets(false, false))
                _groupTargets.Items.Add(it, g.Targets.Contains(it.Id));
        }
        finally { _loading = false; }
    }

    private void GroupTargetsEdited()
    {
        var g = CurGroup;
        if (g == null) return;
        g.Targets = _groupTargets.CheckedItems.Cast<Item>().Select(i => i.Id).ToList();
        _groups.Items[_groups.SelectedIndex] = new Item(g.Id, $"{g.Name}   ({g.Targets.Count})");
        SetDirty(true);
    }

    private void LoadPortRouting()
    {
        _loading = true;
        try
        {
            _portTalk.Items.Clear();
            _portListen.Items.Clear();
            var p = CurPort;
            if (p == null) return;
            foreach (var it in Targets(true, true, p.Id)) _portTalk.Items.Add(it, p.TalkTo.Contains(it.Id));
            foreach (var c in _edit.Conferences) _portListen.Items.Add(new Item(c.Id, c.Name), p.ListenTo.Contains(c.Id));
        }
        finally { _loading = false; }
    }

    private void PortRoutingEdited()
    {
        var p = CurPort;
        if (p == null) return;
        p.TalkTo = _portTalk.CheckedItems.Cast<Item>().Select(i => i.Id).ToList();
        p.ListenTo = _portListen.CheckedItems.Cast<Item>().Select(i => i.Id).ToList();
        SetDirty(true);
    }

    private void PortEdited(int row)
    {
        if (row >= _edit.DantePorts.Count) return;
        var p = _edit.DantePorts[row];
        var r = _ports.Rows[row];
        static float F(object v, float def) => float.TryParse((v as string ?? "").Replace(',', '.'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : def;
        static int I(object v, int def) => int.TryParse(v as string ?? "", out var i) ? i : def;
        var name = (r.Cells["Name"].Value as string ?? "").Trim();
        if (!string.IsNullOrEmpty(name) && name != p.Name) { p.Name = name; }
        p.In = Math.Clamp(I(r.Cells["In"].Value, p.In), 0, 64);
        p.Out = Math.Clamp(I(r.Cells["Out"].Value, p.Out), 0, 64);
        p.Vox = r.Cells["Vox"].Value is true;
        p.VoxThresholdDb = Math.Clamp(F(r.Cells["Thr"].Value, p.VoxThresholdDb), -90, 0);
        p.InputGainDb = Math.Clamp(F(r.Cells["InG"].Value, p.InputGainDb), -40, 40);
        p.OutputGainDb = Math.Clamp(F(r.Cells["OutG"].Value, p.OutputGainDb), -40, 40);
        SetDirty(true);
    }

    // ===================== Редактирование =====================

    private string Ask(string title, string prompt, string value) => InputBox.Show(this, title, prompt, value);

    private void AddRole()
    {
        var name = Ask("Новая роль", "Название роли (например «Камера 5»):", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        _edit.Roles.Add(new RoleDef { Name = name });
        LoadAll();
        _roles.SelectedIndex = _edit.Roles.Count - 1;
        SetDirty(true);
    }

    private void RenameRole()
    {
        var r = CurRole; if (r == null) return;
        var name = Ask("Переименовать роль", "Название роли:", r.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        r.Name = name; LoadAll(); SetDirty(true);
    }

    private void DeleteRole()
    {
        var r = CurRole; if (r == null) return;
        if (MessageBox.Show(this, $"Удалить роль «{r.Name}»? Клавиши на неё пропадут у всех клиентов.", "Удаление", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _edit.Roles.Remove(r);
        _edit.Normalize();
        LoadAll(); SetDirty(true);
    }

    private void MoveRole(int d)
    {
        int i = _roles.SelectedIndex, j = i + d;
        if (i < 0 || j < 0 || j >= _edit.Roles.Count) return;
        (_edit.Roles[i], _edit.Roles[j]) = (_edit.Roles[j], _edit.Roles[i]);
        LoadAll(); _roles.SelectedIndex = j; SetDirty(true);
    }

    private void CopyKeys()
    {
        var r = CurRole; if (r == null) return;
        using var f = new Form { AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi, Text = "Копировать клавиши", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(320, 140), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false };
        var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Left = 12, Top = 36, Width = 296 };
        foreach (var x in _edit.Roles) if (x != r) cb.Items.Add(new Item(x.Id, x.Name));
        if (cb.Items.Count == 0) return;
        cb.SelectedIndex = 0;
        var ok = new Button { Text = "Копировать", DialogResult = DialogResult.OK, Left = 128, Top = 96, Width = 90 };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Left = 222, Top = 96, Width = 86 };
        f.Controls.AddRange(new Control[] { new Label { Text = $"Заменить клавиши «{r.Name}» клавишами роли:", Left = 12, Top = 12, Width = 296 }, cb, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog(this) != DialogResult.OK || cb.SelectedItem is not Item it) return;
        var src = _edit.Roles.First(x => x.Id == it.Id);
        r.Keys = src.Keys.Where(k => k.Target != r.Id).Select(k => new KeyDef { Target = k.Target == r.Id ? src.Id : k.Target, ListenDefault = k.ListenDefault }).ToList();
        LoadAll(); SetDirty(true);
    }

    private void AddKey()
    {
        var r = CurRole; if (r == null) return;
        var first = Targets(true, true, r.Id).FirstOrDefault(t => !r.Keys.Any(k => k.Target == t.Id)) ?? Targets(true, true, r.Id).FirstOrDefault();
        if (first == null) return;
        r.Keys.Add(new KeyDef { Target = first.Id, ListenDefault = true });
        LoadAll();
        if (_keys.Rows.Count > 0) _keys.CurrentCell = _keys.Rows[^1].Cells[1];
        SetDirty(true);
    }

    private void DeleteKey()
    {
        var r = CurRole; int i = _keys.CurrentCell?.RowIndex ?? -1;
        if (r == null || i < 0 || i >= r.Keys.Count) return;
        r.Keys.RemoveAt(i);
        LoadAll(); SetDirty(true);
    }

    private void MoveKey(int d)
    {
        var r = CurRole; int i = _keys.CurrentCell?.RowIndex ?? -1, j = i + d;
        if (r == null || i < 0 || j < 0 || j >= r.Keys.Count) return;
        (r.Keys[i], r.Keys[j]) = (r.Keys[j], r.Keys[i]);
        LoadAll();
        _keys.CurrentCell = _keys.Rows[j].Cells[1];
        SetDirty(true);
    }

    private void AddConf()
    {
        var name = Ask("Новая конференция", "Название конференции:", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        _edit.Conferences.Add(new ConferenceDef { Name = name });
        LoadAll(); _confs.SelectedIndex = _edit.Conferences.Count - 1; SetDirty(true);
    }

    private void RenameConf()
    {
        var c = CurConf; if (c == null) return;
        var name = Ask("Переименовать конференцию", "Название:", c.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        c.Name = name; LoadAll(); SetDirty(true);
    }

    private void DeleteConf()
    {
        var c = CurConf; if (c == null) return;
        if (MessageBox.Show(this, $"Удалить конференцию «{c.Name}»?", "Удаление", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _edit.Conferences.Remove(c); _edit.Normalize(); LoadAll(); SetDirty(true);
    }

    private void AddGroup()
    {
        var name = Ask("Новая группа", "Название группы (например «Все камеры»):", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        _edit.Groups.Add(new GroupDef { Name = name });
        LoadAll(); _groups.SelectedIndex = _edit.Groups.Count - 1; LoadGroupTargets(); SetDirty(true);
    }

    private void RenameGroup()
    {
        var g = CurGroup; if (g == null) return;
        var name = Ask("Переименовать группу", "Название:", g.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        g.Name = name; LoadAll(); SetDirty(true);
    }

    private void DeleteGroup()
    {
        var g = CurGroup; if (g == null) return;
        if (MessageBox.Show(this, $"Удалить группу «{g.Name}»?", "Удаление", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _edit.Groups.Remove(g); _edit.Normalize(); LoadAll(); SetDirty(true);
    }

    private void AddPort()
    {
        if (_edit.DantePorts.Count >= ShowConfig.MaxDantePorts)
        {
            MessageBox.Show(this, $"Максимум {ShowConfig.MaxDantePorts} портов.", "Dante-шлюз", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        int n = _edit.DantePorts.Count + 1;
        int ch = _edit.DantePorts.Select(p => Math.Max(p.In, p.Out)).DefaultIfEmpty(0).Max() + 1;
        _edit.DantePorts.Add(new DantePortDef { Name = $"Dante {n}", In = ch, Out = ch });
        LoadAll();
        _ports.CurrentCell = _ports.Rows[^1].Cells[0];
        LoadPortRouting();
        SetDirty(true);
    }

    private void DeletePort()
    {
        var p = CurPort; if (p == null) return;
        if (MessageBox.Show(this, $"Удалить порт «{p.Name}»?", "Удаление", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _edit.DantePorts.Remove(p); _edit.Normalize(); LoadAll(); SetDirty(true);
    }

    private void SetDirty(bool d)
    {
        _dirty = d;
        _btnApply.Enabled = d;
        _btnRevert.Enabled = d;
        _btnApply.Text = d ? "Применить •" : "Применить";
    }

    private void Apply()
    {
        _keys.EndEdit(); _ports.EndEdit();
        try
        {
            _server.ApplyConfig(_edit.Clone());
            _edit = _server.Config;
            LoadAll();
            SetDirty(false);
            UiLog("Профиль применён (ревизия " + _edit.Revision + ").");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось применить: " + ex.Message, "Сервер", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        UpdateStatus();
    }

    private void Export()
    {
        using var d = new SaveFileDialog { Filter = "Профиль шоу (*.json)|*.json", FileName = MakeFileName(_edit.ShowName) + ".json" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(d.FileName, _edit.ToJson()); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Экспорт", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private static string MakeFileName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return string.IsNullOrWhiteSpace(s) ? "show" : s;
    }

    private void Import()
    {
        using var d = new OpenFileDialog { Filter = "Профиль шоу (*.json)|*.json" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var c = ShowConfig.FromJson(File.ReadAllText(d.FileName));
            c.Server = _edit.Server; // сетевые настройки этого ПК не трогаем
            _edit = c;
            LoadAll();
            SetDirty(true);
        }
        catch (Exception ex) { MessageBox.Show(this, "Файл не подходит: " + ex.Message, "Импорт", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    // ===================== Состояние =====================

    private void UiLog(string m)
    {
        if (IsDisposed) return;
        void Add()
        {
            if (_log.TextLength > 200_000) _log.Text = _log.Text[^100_000..];
            _log.AppendText($"{DateTime.Now:HH:mm:ss}  {m}\r\n");
        }
        if (IsHandleCreated && InvokeRequired) { try { BeginInvoke(Add); } catch { } }
        else if (IsHandleCreated) Add();
    }

    private void UpdateStatus()
    {
        var cfg = _server.Config;
        string role = cfg.Server.Role == ServerRole.Primary ? "основной" : (_server.Active ? "резервный — АКТИВЕН" : "резервный — в ожидании");
        string run = _server.Running ? "работает" : "остановлен";
        int online = _server.OnlineCount;
        _lblStatus.Text = $"Шоу «{cfg.ShowName}» · сервер {run} ({role}) · клиентов онлайн: {online}\n" +
                          $"Адреса этого ПК: {Net.LocalAddresses()} · порт {cfg.Server.Port}";
        _lblDante.Text = "Dante-шлюз: " + _server.DanteStatus + (string.IsNullOrEmpty(_server.ActiveServerHint) ? "" : $" · активный сервер: {_server.ActiveServerHint}");
    }

    private void Tick()
    {
        // онлайн
        var list = _server.GetOnline();
        var selId = SelectedOnline()?.SessionId;
        int selCol = _online.CurrentCell?.ColumnIndex ?? 0;
        _online.SuspendLayout();
        while (_online.Rows.Count < list.Count) _online.Rows.Add();
        while (_online.Rows.Count > list.Count) _online.Rows.RemoveAt(_online.Rows.Count - 1);
        for (int i = 0; i < list.Count; i++)
        {
            var o = list[i];
            var r = _online.Rows[i];
            r.Tag = o;
            r.SetValues(o.Role, o.Client, o.Address, o.Version, o.TalkingTo, Db(o.Level));
            r.DefaultCellStyle.ForeColor = string.IsNullOrEmpty(o.RoleId) ? Color.DarkOrange : Color.Empty;
        }
        if (selId != null)
        {
            int idx = list.FindIndex(o => o.SessionId == selId);
            if (idx >= 0 && _online.CurrentCell?.RowIndex != idx) _online.CurrentCell = _online.Rows[idx].Cells[selCol];
        }
        _online.ResumeLayout();

        // уровни Dante
        for (int i = 0; i < _ports.Rows.Count && i < ShowConfig.MaxDantePorts; i++)
        {
            float a = Interlocked.Exchange(ref _server.DanteInPeak[i], 0f);
            float b = Interlocked.Exchange(ref _server.DanteOutPeak[i], 0f);
            bool was = _loading; _loading = true;
            try
            {
                _ports.Rows[i].Cells["LIn"].Value = _server.GatewayRunning ? Db(a) : "—";
                _ports.Rows[i].Cells["LOut"].Value = _server.GatewayRunning ? Db(b) : "—";
            }
            finally { _loading = was; }
        }
        UpdateStatus();
    }

    private MatrixServer.OnlineInfo SelectedOnline() =>
        _online.CurrentCell != null && _online.CurrentCell.RowIndex < _online.Rows.Count
            ? _online.Rows[_online.CurrentCell.RowIndex].Tag as MatrixServer.OnlineInfo : null;

    private void AssignSelected()
    {
        var o = SelectedOnline();
        if (o == null) { MessageBox.Show(this, "Выберите компьютер в списке.", "Назначить роль", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        var cfg = _server.Config;
        var online = _server.GetOnline();
        using var f = new Form
        {
            AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi, Text = "Назначить роль", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(400, 360), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
        };
        var lbl = new Label { Text = $"Компьютер: {o.Client} ({o.Address})\nСейчас: {o.Role}", Left = 12, Top = 10, Width = 376, Height = 40 };
        var lb = new ListBox { Left = 12, Top = 54, Width = 376, Height = 250, IntegralHeight = false };
        foreach (var r in cfg.Roles)
        {
            var by = online.FirstOrDefault(x => x.RoleId == r.Id && x.SessionId != o.SessionId);
            lb.Items.Add(new Item(r.Id, r.Id == o.RoleId ? $"{r.Name}   (текущая)" : by != null ? $"{r.Name}   (занято: {by.Client})" : r.Name));
        }
        int cur = cfg.Roles.FindIndex(r => r.Id == o.RoleId);
        lb.SelectedIndex = cfg.Roles.Count == 0 ? -1 : Math.Max(0, cur);
        var ok = new Button { Text = "Назначить", DialogResult = DialogResult.OK, Left = 196, Top = 316, Width = 95, Height = 30 };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Left = 297, Top = 316, Width = 91, Height = 30 };
        lb.DoubleClick += (_, _) => { f.DialogResult = DialogResult.OK; f.Close(); };
        f.Controls.AddRange(new Control[] { lbl, lb, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        if (f.ShowDialog(this) != DialogResult.OK || lb.SelectedItem is not Item it) return;

        var err = _server.AssignRole(o.SessionId, it.Id, false);
        if (err != null && err.StartsWith("busy:"))
        {
            var who = err[5..];
            if (MessageBox.Show(this, $"Роль «{cfg.NameOf(it.Id)}» сейчас занята ({who}).\nЗабрать её у {who}? Тот компьютер останется без роли до нового назначения.",
                    "Роль занята", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            err = _server.AssignRole(o.SessionId, it.Id, true);
        }
        if (err != null) MessageBox.Show(this, err, "Назначить роль", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Tick();
    }

    private void ReleaseSelected()
    {
        var o = SelectedOnline();
        if (o == null || string.IsNullOrEmpty(o.RoleId)) return;
        if (MessageBox.Show(this, $"Освободить роль «{o.Role}» у компьютера {o.Client}?\nОн останется на связи без роли, пока вы не назначите новую.",
                "Освободить роль", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _server.ReleaseRole(o.SessionId);
        Tick();
    }

    private static string Db(float v) => v <= 0.00003f ? "−∞" : (20 * MathF.Log10(v)).ToString("0") + " dB";

    // ===================== Прочее =====================

    private void OpenPanel()
    {
        try { Process.Start(new ProcessStartInfo(Updater.ExePath, "--panel") { UseShellExecute = false }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Клиент", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private async Task OpenSettings()
    {
        using var f = new MatrixSettingsForm(_s, () => CheckUpdates(true));
        f.ShowDialog(this);
        TopMost = _s.AlwaysOnTop;
        if (f.SwitchModeRequested) SwitchMode();
        await CheckFirewall();
    }

    private async Task CheckFirewall()
    {
        var ok = await Task.Run(MatrixSettingsForm.FirewallRuleExists);
        if (IsDisposed) return;
        _fwLink.Visible = ok == false;
        if (ok == false) UiLog("Нет правила брандмауэра Windows «Dante Intercom»: клиенты с других ПК могут не подключиться (Настройки → Брандмауэр).");
    }

    private async Task<string> CheckUpdates(bool interactive)
    {
        if (!interactive && !_s.CheckUpdates) return null;
        try
        {
            var v = await Updater.CheckAndDownloadAsync(_s.GitHubToken, null);
            if (v == null) return $"Установлена последняя версия ({Updater.CurrentVersion}).";
            {
                _pendingUpdate = v;
                var text = $"Загружено обновление {v}. Установить и перезапустить сервер (связь прервётся на несколько секунд)";
                _updateLink.Text = text;
                _updateLink.LinkArea = new LinkArea(text.IndexOf("Установить", StringComparison.Ordinal), "Установить и перезапустить сервер".Length);
                return $"Загружена версия {v}. Нажмите ссылку «Установить и перезапустить сервер» вверху окна.";
            }
        }
        catch (Exception ex) { UiLog("Обновления: " + ex.Message); return "Ошибка проверки: " + ex.Message; }
    }

    private void RestartForUpdate()
    {
        if (_pendingUpdate == null) return;
        if (MessageBox.Show(this, $"Установить версию {_pendingUpdate} и перезапустить сервер?\nВсе клиенты потеряют связь на несколько секунд и переподключатся сами.",
                "Обновление", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _server.Stop();
        if (!Updater.TryApplyPending(out var err))
        {
            MessageBox.Show(this, "Не удалось установить обновление: " + err, "Обновление", MessageBoxButtons.OK, MessageBoxIcon.Error);
            StartServer();
            return;
        }
        Updater.Restart("--matrix");
        _closingForUpdate = true;
        Close();
    }

    private bool _closingForUpdate;

    private void SwitchMode()
    {
        if (_dirty && MessageBox.Show(this, "Есть неприменённые изменения профиля. При перезапуске они будут потеряны. Продолжить?",
                "Режим запуска", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        var relaunch = ModeChooser.Switch(this, "matrix", out var saved);
        if (saved != null) _s.Mode = saved;
        if (relaunch == null) return;
        _server.Stop();
        ModeChooser.Relaunch(relaunch);
        _closingForUpdate = true;
        Close();
    }

    private void StartServer()
    {
        try { _server.Start(); }
        catch (Exception ex)
        {
            UiLog("Не удалось запустить сервер: " + ex.Message);
            MessageBox.Show(this, "Не удалось запустить сервер: " + ex.Message + "\nВозможно, порт занят другой программой — смените его на вкладке «Сервер».",
                "Сервер", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        UpdateStatus();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        SetDirty(false);
        TopMost = _s.AlwaysOnTop;
        StartServer();
        _ = CheckFirewall();
        _timer.Start();
        _updateTimer.Start();
        await Task.Delay(5000);
        await CheckUpdates(false);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closingForUpdate && e.CloseReason == CloseReason.UserClosing)
        {
            string q = _dirty ? "Есть неприменённые изменения — они будут потеряны.\n" : "";
            if (MessageBox.Show(this, q + "Закрыть сервер? Все клиенты потеряют связь.", "Сервер",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) { e.Cancel = true; return; }
        }
        _timer.Stop(); _updateTimer.Stop();
        _server.Dispose();
        base.OnFormClosing(e);
    }
}
