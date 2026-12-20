using DanteIntercom.Client;
using DanteIntercom.Protocol;

namespace DanteIntercom.UI;

/// <summary>Панель оператора: клавиши роли, «Ответ», громкости. Клавиши задаются на матрице.</summary>
public sealed class PanelForm : Form
{
    private AppSettings _s;
    private readonly ClientAudio _audio = new();
    private ClientSession _session;
    private readonly GlobalInputHook _hook;
    private readonly HotkeyRouter _router;

    private PanelInfo _panel;
    private readonly List<PttKey> _ptt = new();
    private bool[] _listen = Array.Empty<bool>();
    private float[] _vol = Array.Empty<float>();
    private volatile Hotkey[] _hotkeys = Array.Empty<Hotkey>();
    private readonly PttKey _replyPtt = new();
    private StatusInfo _status;
    private volatile bool _talkActive;
    private int _tailFrames;
    private bool _stateDirty;

    private readonly List<ChannelStrip> _strips = new();
    private readonly TableLayoutPanel _grid = new();
    private readonly Label _empty = new();
    private readonly ReplyKey _reply = new();
    private readonly LevelFader _micFader = new(), _masterFader = new();
    private readonly Label _status1 = new(), _title = new(), _version = new();
    private readonly LinkLabel _updateLink = new();
    private readonly Button _btnSettings = new(), _btnClear = new(), _btnRole = new(), _btnServer = new();
    private string _notice;
    private long _noticeUntil;
    private RoleChooser _chooser;

    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 33 };
    private readonly System.Windows.Forms.Timer _audioRetry = new() { Interval = 3000 };
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 1500 };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 6 * 60 * 60 * 1000 };
    private float[] _shownLevel = Array.Empty<float>();
    private float _shownMic, _shownOut;
    private string _audioError, _netText = "Запуск…";
    private bool _connected;
    private Version _pendingUpdate;

    public PanelForm()
    {
        _s = AppSettings.Load();
        Text = $"Dante Intercom — панель {Updater.CurrentVersion}";
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9f);
        MinimumSize = new Size(760, 480);
        Size = new Size(1180, 680);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Updater.ExePath); } catch { }

        _replyPtt.Changed += OnTalkChanged;

        BuildUi();
        RestoreWindow();

        _hook = new GlobalInputHook();
        _router = new HotkeyRouter(_hook, () => _s, () => _hotkeys);
        _router.ActionEvent += (a, i, d) => { if (IsHandleCreated) BeginInvoke(() => OnHotkeyAction(a, i, d)); };

        _audio.Fault += msg => BeginInvoke(() => OnAudioFault(msg));
        _audio.FrameReady += OnMicFrame;
        _uiTimer.Tick += (_, _) => UiTick();
        _audioRetry.Tick += (_, _) => { _audioRetry.Stop(); StartAudio(); };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _s.Save(); };
        _updateTimer.Tick += async (_, _) => await CheckUpdates(false);

        ApplySettings();
        ShowPanel(null);
    }

    // ===================== Интерфейс =====================

    private void BuildUi()
    {
        var top = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Theme.Panel };
        _title.Text = "INTERCOM";
        _title.Font = new Font("Segoe UI Semibold", 14f);
        _title.ForeColor = Theme.Text;
        _title.AutoSize = true;
        _title.Location = new Point(12, 12);
        _status1.AutoSize = false;
        _status1.ForeColor = Theme.TextDim;
        _status1.Location = new Point(250, 8);
        _status1.Size = new Size(500, 36);
        _status1.TextAlign = ContentAlignment.MiddleLeft;
        StyleButton(_btnSettings, "Настройки");
        _btnSettings.Click += (_, _) => OpenSettings();
        StyleButton(_btnRole, "Сменить роль");
        _btnRole.Click += (_, _) => ChangeRole();
        StyleButton(_btnServer, "Сервер…");
        _btnServer.Click += (_, _) => PickServer();
        top.Controls.AddRange(new Control[] { _title, _status1, _btnServer, _btnRole, _btnSettings });
        top.Resize += (_, _) =>
        {
            _btnSettings.SetBounds(top.Width - 12 - 110, 10, 110, 32);
            _btnRole.SetBounds(_btnSettings.Left - 8 - 130, 10, 130, 32);
            _btnServer.SetBounds(_btnRole.Left - 8 - 100, 10, 100, 32);
            _status1.Left = Math.Max(_title.Right + 24, 200);
            _status1.Width = Math.Max(100, _btnServer.Left - 12 - _status1.Left);
        };

        var bar = new Panel { Dock = DockStyle.Bottom, Height = 24, BackColor = Theme.Panel };
        _version.AutoSize = true;
        _version.ForeColor = Theme.TextDim;
        _version.Location = new Point(12, 4);
        _version.Text = $"Версия {Updater.CurrentVersion}";
        _updateLink.AutoSize = true;
        _updateLink.Location = new Point(140, 4);
        _updateLink.LinkColor = Theme.Reply;
        _updateLink.ActiveLinkColor = Theme.Text;
        _updateLink.ForeColor = Theme.TextDim;
        _updateLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _updateLink.LinkClicked += (_, _) => RestartForUpdate();
        bar.Controls.AddRange(new Control[] { _version, _updateLink });

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 118, BackColor = Theme.Back };
        _reply.Down += ReplyDown;
        _reply.Up += () => _replyPtt.Release(_s.PttMode, _s.TapThresholdMs);
        StyleButton(_btnClear, "Сбросить\nразговор");
        _btnClear.Click += (_, _) => ClearAll();
        _btnClear.BackColor = Theme.PanelLight;

        _micFader.Caption = "Микрофон";
        _micFader.Min = -30; _micFader.Max = 30; _micFader.DefaultValue = 0;
        _micFader.Format = v => (v >= 0 ? "+" : "") + v.ToString("0.0") + " dB";
        _micFader.ValueChanged += v => { _s.MicGainDb = v; _audio.MicGain = DbToLin(v); SaveSoon(); };
        _masterFader.Caption = "Общая громкость";
        _masterFader.Min = 0; _masterFader.Max = 2; _masterFader.DefaultValue = 1;
        _masterFader.Format = ChannelStrip.VolumeText;
        _masterFader.ValueChanged += v => { _s.MasterVolume = v; _audio.MasterVolume = v; SaveSoon(); };

        bottom.Controls.AddRange(new Control[] { _reply, _btnClear, _micFader, _masterFader });
        bottom.Resize += (_, _) =>
        {
            int h = bottom.Height - 16;
            _reply.SetBounds(8, 8, 300, h);
            _btnClear.SetBounds(_reply.Right + 8, 8, 110, h);
            int rest = bottom.Width - (_btnClear.Right + 16) - 8;
            int fw = Math.Max(160, rest / 2 - 8);
            _micFader.SetBounds(_btnClear.Right + 16, 18, fw, 48);
            _masterFader.SetBounds(_micFader.Right + 16, 18, fw, 48);
        };

        _grid.Dock = DockStyle.Fill;
        _grid.BackColor = Theme.Back;
        _grid.Padding = new Padding(6);
        _empty.Dock = DockStyle.Fill;
        _empty.ForeColor = Theme.TextDim;
        _empty.Font = new Font("Segoe UI", 12f);
        _empty.TextAlign = ContentAlignment.MiddleCenter;

        Controls.Add(_grid);
        Controls.Add(_empty);
        Controls.Add(bottom);
        Controls.Add(bar);
        Controls.Add(top);
    }

    internal static void StyleButton(Button b, string text)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Theme.Border;
        b.FlatAppearance.MouseOverBackColor = Theme.PanelLight;
        b.BackColor = Theme.Panel;
        b.ForeColor = Theme.Text;
        b.Font = new Font("Segoe UI", 9f);
        b.Cursor = Cursors.Hand;
        b.TabStop = false;
    }

    /// <summary>Перестроить сетку клавиш под панель роли (null — нет роли).</summary>
    private void ShowPanel(PanelInfo p)
    {
        foreach (var k in _ptt) k.Reset();
        _replyPtt.Reset();
        _router.ResetHeld();
        _ptt.Clear();
        _panel = p;
        _status = null;

        _grid.SuspendLayout();
        foreach (var st in _strips) st.Dispose();
        _strips.Clear();
        _grid.Controls.Clear();
        _grid.ColumnStyles.Clear();
        _grid.RowStyles.Clear();

        int n = p?.Keys.Count ?? 0;
        _listen = new bool[n];
        _vol = new float[n];
        _shownLevel = new float[n];
        var hks = new Hotkey[n];
        if (n == 0)
        {
            _grid.Visible = false;
            _empty.Visible = true;
            _empty.Text = p == null ? (string.IsNullOrEmpty(_s.ServerAddress)
                    ? "Нет роли. Поиск матрицы в сети…\nЧтобы указать адрес вручную, нажмите «Сервер…» вверху."
                    : $"Нет роли. Подключение к {_s.ServerAddress}…\nСменить адрес — кнопка «Сервер…» вверху.") : "У этой роли нет клавиш. Их назначает технический директор на матрице.";
        }
        else
        {
            _grid.Visible = true;
            _empty.Visible = false;
            int rowsNeeded = (int)Math.Ceiling(n / 8.0);
            int cols = (int)Math.Ceiling(n / (double)rowsNeeded);
            int rows = (int)Math.Ceiling(n / (double)cols);
            _grid.ColumnCount = cols; _grid.RowCount = rows;
            for (int c = 0; c < cols; c++) _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
            for (int r = 0; r < rows; r++) _grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows));
            for (int i = 0; i < n; i++)
            {
                var key = p.Keys[i];
                string id = AppSettings.KeyId(p.RoleId, key.Target);
                _listen[i] = _s.KeyListen.TryGetValue(id, out var l) ? l : key.ListenDefault;
                _vol[i] = _s.KeyVolumes.TryGetValue(id, out var v) ? Math.Clamp(v, 0f, 2f) : 1f;
                hks[i] = _s.KeyHotkeys.TryGetValue(id, out var hk) && hk != null ? hk : Hotkey.None;
                var ptt = new PttKey();
                ptt.Changed += OnTalkChanged;
                _ptt.Add(ptt);
                var st = new ChannelStrip(i)
                {
                    Dock = DockStyle.Fill, Margin = new Padding(3),
                    ChannelName = key.Name, KindText = ShowConfig.KindLabel(key.Kind),
                    ShowListen = key.Kind == TargetKind.Conference,
                    Listening = _listen[i], Volume = _vol[i],
                    HotkeyText = hks[i].IsEmpty ? "" : hks[i].ToString(),
                };
                st.TalkDown += k => _ptt[k].Press(_s.PttMode);
                st.TalkUp += k => _ptt[k].Release(_s.PttMode, _s.TapThresholdMs);
                st.ListenClick += ToggleListen;
                st.VolumeChanged += (k, vv) => { _vol[k] = vv; _s.KeyVolumes[KeyIdOf(k)] = vv; SaveSoon(); MarkState(); };
                _strips.Add(st);
                _grid.Controls.Add(st, i % cols, i / cols);
            }
        }
        _hotkeys = hks;
        _grid.ResumeLayout();
        _title.Text = p == null ? "INTERCOM" : p.RoleName.ToUpperInvariant();
        _btnRole.Enabled = p != null;
        OnTalkChanged();
        UpdateStatus();
    }

    private string KeyIdOf(int i) => AppSettings.KeyId(_panel.RoleId, _panel.Keys[i].Target);

    // ===================== Настройки =====================

    private void ApplySettings()
    {
        TopMost = _s.AlwaysOnTop;
        _audio.MasterVolume = _s.MasterVolume;
        _audio.MicGain = DbToLin(_s.MicGainDb);
        _micFader.Value = _s.MicGainDb;
        _masterFader.Value = _s.MasterVolume;
        _reply.HotkeyText = _s.ReplyHotkey.IsEmpty ? "" : _s.ReplyHotkey.ToString();
        _btnClear.Text = _s.ClearAllHotkey.IsEmpty ? "Сбросить\nразговор" : $"Сбросить\nразговор\n{_s.ClearAllHotkey}";
        _micFader.Invalidate(); _masterFader.Invalidate(); _reply.Invalidate();
    }

    private void OpenSettings()
    {
        using var f = new PanelSettingsForm(_s.Clone(), _router, _panel, () => CheckUpdates(true));
        var res = f.ShowDialog(this);
        if (f.SavedMode != null) _s.Mode = f.SavedMode;
        if (f.RelaunchMode != null)
        {
            _session?.Dispose(); _session = null;
            _audio.Stop();
            ModeChooser.Relaunch(f.RelaunchMode);
            Close();
            return;
        }
        if (res != DialogResult.OK) return;
        var old = _s;
        _s = f.Result;
        _s.Normalize();
        _s.Save();
        ApplySettings();
        if (_panel != null)
        {
            var hks = new Hotkey[_panel.Keys.Count];
            for (int i = 0; i < hks.Length; i++)
            {
                hks[i] = _s.KeyHotkeys.TryGetValue(KeyIdOf(i), out var hk) && hk != null ? hk : Hotkey.None;
                _strips[i].HotkeyText = hks[i].IsEmpty ? "" : hks[i].ToString();
                _strips[i].Invalidate();
            }
            _hotkeys = hks;
        }
        if (old.MicDeviceId != _s.MicDeviceId || old.HeadphonesDeviceId != _s.HeadphonesDeviceId ||
            old.BufferMs != _s.BufferMs || !_audio.Running) StartAudio();
        if (old.ServerAddress != _s.ServerAddress || old.ServerPort != _s.ServerPort || old.ClientName != _s.ClientName)
            StartSession();
    }

    private void SaveSoon() { _saveTimer.Stop(); _saveTimer.Start(); }

    private static float DbToLin(float db) => MathF.Pow(10f, db / 20f);

    // ===================== Звук =====================

    private void StartAudio()
    {
        _audioRetry.Stop();
        try
        {
            _audio.Start(_s.MicDeviceId, _s.HeadphonesDeviceId, _s.BufferMs);
            _audioError = null;
        }
        catch (Exception ex)
        {
            _audioError = ex.Message;
            _audioRetry.Start();
        }
        UpdateStatus();
    }

    private void OnAudioFault(string msg)
    {
        _audio.Stop();
        _audioError = msg + " Повторное подключение…";
        UpdateStatus();
        _audioRetry.Start();
    }

    /// <summary>Кадр микрофона (поток захвата). Шлём только во время разговора + короткий «хвост».</summary>
    private void OnMicFrame(float[] frame)
    {
        var s = _session;
        if (s == null) return;
        if (_talkActive) { _tailFrames = 4; s.SendAudio(frame); }
        else if (_tailFrames > 0) { _tailFrames--; s.SendAudio(frame); }
    }

    // ===================== Связь с матрицей =====================

    private void StartSession()
    {
        _session?.Dispose();
        ShowPanel(null);
        var s = new ClientSession(_s.ClientName, _s.ServerAddress, _s.ServerPort, _s.LastRoleId);
        s.StateText += t => Ui(() => { _netText = t; UpdateStatus(); });
        s.ConnectedChanged += c => Ui(() =>
        {
            _connected = c;
            if (!c) { CloseChooser(); ShowPanel(null); }
            UpdateStatus();
        });
        s.Roles += (roles, show) => Ui(() => ShowChooser(roles, show));
        s.Panel += p => Ui(() =>
        {
            CloseChooser();
            _s.LastRoleId = p.RoleId; SaveSoon();
            ShowPanel(p);
            _stateDirty = true;
        });
        s.Status += st => Ui(() => ApplyStatus(st));
        s.Kicked += msg => Ui(() => { ShowPanel(null); ShowNotice(msg); });
        s.Error += (code, msg, m) => Ui(() => OnServerError(code, msg, m));
        s.Notice += msg => Ui(() => ShowNotice(msg));
        s.AudioReceived += (seq, buf, n) => _audio.OnRxPacket(seq, buf.AsSpan(Net.HeaderSize, Net.FrameSamples * 2));
        _session = s;
        s.Start();
    }

    private void Ui(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch { }
    }

    private void ShowChooser(List<RoleInfo> roles, string show)
    {
        ShowPanel(null);
        _netText = "Выберите роль";
        UpdateStatus();
        if (_chooser != null && !_chooser.IsDisposed) { _chooser.SetRoles(roles, show); return; }
        _chooser = new RoleChooser(roles, show, _s.LastRoleId);
        _chooser.Picked += r =>
        {
            if (r.Busy && MessageBox.Show(this, $"Роль «{r.Name}» уже занята ({r.By}).\nЗабрать её на этот компьютер?",
                    "Роль занята", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _session?.Login(r.Id, r.Busy);
        };
        _chooser.FormClosed += (_, _) => _chooser = null;
        _chooser.Show(this);
    }

    private void CloseChooser()
    {
        if (_chooser != null && !_chooser.IsDisposed) _chooser.Close();
        _chooser = null;
    }

    private void OnServerError(string code, string msg, System.Text.Json.Nodes.JsonNode m)
    {
        if (code == "busy")
        {
            string role = (string)m["role"], by = (string)m["by"];
            if (MessageBox.Show(this, $"{msg}\nЗабрать роль на этот компьютер?", "Роль занята",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                _session?.Login(role, true);
            return;
        }
        _netText = msg;
        UpdateStatus();
        if (code == "proto")
            MessageBox.Show(this, msg, "Dante Intercom", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void ShowNotice(string msg)
    {
        _notice = msg;
        _noticeUntil = Environment.TickCount64 + 15000;
        System.Media.SystemSounds.Asterisk.Play();
        UpdateStatus();
    }

    private void PickServer()
    {
        using var f = new ServerPicker(_s.ServerAddress, _s.ServerPort);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        if (f.Address == _s.ServerAddress && f.Port == _s.ServerPort && _connected) return;
        _s.ServerAddress = f.Address;
        _s.ServerPort = f.Port;
        _s.Save();
        ClearAll();
        StartSession();
    }

    private void ChangeRole()
    {
        ClearAll();
        _session?.ChangeRole();
    }

    private void ApplyStatus(StatusInfo st)
    {
        _status = st;
        if (_panel == null) return;
        for (int i = 0; i < _strips.Count && i < st.Keys.Length; i++)
        {
            var k = st.Keys[i];
            var strip = _strips[i];
            bool last = st.LastId != null && st.LastId == _panel.Keys[i].Target;
            if (strip.Incoming != k.In || strip.IncomingText != k.Who || strip.Offline != !k.Online || strip.IsLastCaller != last)
            {
                strip.Incoming = k.In; strip.IncomingText = k.Who; strip.Offline = !k.Online; strip.IsLastCaller = last;
                strip.Invalidate();
            }
        }
        UpdateReplyText();
    }

    private void UpdateStatus()
    {
        var lines = new List<string>();
        bool bad = false;
        bool notice = _notice != null && Environment.TickCount64 < _noticeUntil;
        if (notice) lines.Add(_notice);
        if (_audioError != null) { lines.Add("Нет звука: " + _audioError.Replace("\n", " ")); bad = true; }
        if (_panel != null)
            lines.Add($"{_panel.Show} · {_session?.ServerText}" + (_audio.Running ? $" · {_audio.MicDescription} → {_audio.HeadphonesDescription}" : ""));
        else
        {
            lines.Add(_netText);
            if (!_connected && _netText != "Выберите роль") bad = bad || _netText.StartsWith("Нет связи") || _netText.StartsWith("Связь");
        }
        if (lines.Count > 2) lines.RemoveRange(2, lines.Count - 2);
        _status1.ForeColor = bad ? Theme.Talk : notice ? Theme.Incoming : Theme.TextDim;
        _status1.Text = string.Join("\n", lines);
    }

    // ===================== PTT / Ответ =====================

    private void OnHotkeyAction(HotkeyAction a, int index, bool down)
    {
        switch (a)
        {
            case HotkeyAction.Talk:
                if (index < 0 || index >= _ptt.Count) return;
                if (down) _ptt[index].Press(_s.PttMode);
                else _ptt[index].Release(_s.PttMode, _s.TapThresholdMs);
                break;
            case HotkeyAction.Reply:
                if (down) ReplyDown();
                else _replyPtt.Release(_s.PttMode, _s.TapThresholdMs);
                break;
            case HotkeyAction.ClearAll:
                if (down) ClearAll();
                break;
        }
    }

    private void ReplyDown()
    {
        if (_panel == null) return;
        if (!_replyPtt.Active && (_status?.LastId == null))
        {
            System.Media.SystemSounds.Beep.Play();
            return;
        }
        _replyPtt.Press(_s.PttMode);
    }

    private void ClearAll()
    {
        foreach (var p in _ptt) p.Reset();
        _replyPtt.Reset();
        OnTalkChanged();
    }

    private void OnTalkChanged()
    {
        bool any = _replyPtt.Active;
        for (int i = 0; i < _strips.Count && i < _ptt.Count; i++)
        {
            bool talk = _ptt[i].Active;
            any |= talk;
            if (_strips[i].Talking != talk || _strips[i].Latched != _ptt[i].Latched)
            {
                _strips[i].Talking = talk;
                _strips[i].Latched = _ptt[i].Latched;
                _strips[i].Invalidate();
            }
        }
        _talkActive = any;
        _reply.Active = _replyPtt.Active;
        _reply.Latched = _replyPtt.Latched;
        _reply.Invalidate();
        MarkState();
    }

    private void MarkState()
    {
        _stateDirty = true;
        SendStateIfDirty();
    }

    private void SendStateIfDirty()
    {
        if (!_stateDirty || _panel == null || _session == null) return;
        _stateDirty = false;
        _session.SendState(_panel.Rev, _ptt.Select(p => p.Active).ToArray(), _listen.ToArray(), _vol.ToArray(), _replyPtt.Active);
    }

    private void ToggleListen(int i)
    {
        _listen[i] = !_listen[i];
        _strips[i].Listening = _listen[i];
        _strips[i].Invalidate();
        _s.KeyListen[KeyIdOf(i)] = _listen[i];
        SaveSoon();
        MarkState();
    }

    private void UpdateReplyText()
    {
        string target; bool has;
        var st = _status;
        if (_replyPtt.Active && !string.IsNullOrEmpty(st?.ReplyTo)) { target = "→ " + st.ReplyTo; has = true; }
        else if (st?.LastId != null)
        {
            long ago = st.Ago / 1000;
            string when = st.LastNow ? "говорит сейчас" : ago < 60 ? $"{ago} с назад" : $"{ago / 60} мин назад";
            target = $"{st.LastName} · {when}"; has = true;
        }
        else { target = "нет вызовов"; has = false; }
        if (_reply.TargetText != target || _reply.HasTarget != has)
        {
            _reply.TargetText = target; _reply.HasTarget = has; _reply.Invalidate();
        }
    }

    // ===================== Таймер интерфейса =====================

    private void UiTick()
    {
        bool running = _audio.Running;
        _shownMic = Math.Max(running ? _audio.TakeMicPeak() : 0, _shownMic * 0.85f);
        _shownOut = Math.Max(running ? _audio.TakeOutPeak() : 0, _shownOut * 0.85f);
        _micFader.Level = _shownMic; _micFader.Invalidate();
        _masterFader.Level = _shownOut; _masterFader.Invalidate();
        // уровень на клавишах: свой микрофон на тех, куда говорю
        for (int i = 0; i < _strips.Count; i++)
        {
            float target = _strips[i].Talking ? _shownMic : 0f;
            float lv = Math.Max(target, _shownLevel[i] * 0.85f);
            if (Math.Abs(lv - _shownLevel[i]) > 0.0005f) { _shownLevel[i] = lv; _strips[i].Level = lv; _strips[i].Invalidate(); }
        }
        SendStateIfDirty();
        if (_notice != null && Environment.TickCount64 >= _noticeUntil) { _notice = null; UpdateStatus(); }
    }

    // ===================== Обновления =====================

    private async Task CheckUpdates(bool interactive)
    {
        if (!interactive && !_s.CheckUpdates) return;
        var progress = new Progress<string>(m => { if (_pendingUpdate == null) { _updateLink.Text = m; _updateLink.LinkArea = new LinkArea(0, 0); } });
        try
        {
            var v = await Updater.CheckAndDownloadAsync(_s.GitHubToken, progress);
            if (v != null)
            {
                _pendingUpdate = v;
                var text = $"Обновление {v} загружено — установится при следующем запуске. Перезапустить сейчас";
                _updateLink.Text = text;
                _updateLink.LinkArea = new LinkArea(text.IndexOf("Перезапустить", StringComparison.Ordinal), "Перезапустить сейчас".Length);
            }
            if (interactive)
                MessageBox.Show(this, v != null ? $"Загружена версия {v}." : $"У вас последняя версия ({Updater.CurrentVersion}).",
                    "Обновления", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (_pendingUpdate == null) { _updateLink.Text = "Обновления: " + ex.Message; _updateLink.LinkArea = new LinkArea(0, 0); }
            if (interactive)
                MessageBox.Show(this, "Не удалось проверить обновления: " + ex.Message, "Обновления",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void RestartForUpdate()
    {
        if (_pendingUpdate == null) return;
        if (MessageBox.Show(this, $"Установить версию {_pendingUpdate} и перезапустить программу?\nСвязь прервётся на несколько секунд.",
                "Обновление", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _session?.Dispose(); _session = null;
        _audio.Stop();
        if (!Updater.TryApplyPending(out var err))
        {
            MessageBox.Show(this, "Не удалось установить обновление: " + err, "Обновление", MessageBoxButtons.OK, MessageBoxIcon.Error);
            StartAudio(); StartSession();
            return;
        }
        Updater.Restart("--panel");
        Close();
    }

    // ===================== Окно =====================

    private void RestoreWindow()
    {
        if (_s.WindowW > 0 && _s.WindowH > 0 && _s.WindowX != int.MinValue)
        {
            var r = new Rectangle(_s.WindowX, _s.WindowY, _s.WindowW, _s.WindowH);
            if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(r)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = r;
            }
        }
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (!_hook.IsInstalled)
            MessageBox.Show(this, "Не удалось включить глобальные горячие клавиши.", "Dante Intercom",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        StartAudio();
        StartSession();
        _uiTimer.Start();
        _updateTimer.Start();
        await Task.Delay(4000);
        await CheckUpdates(false);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (WindowState == FormWindowState.Normal)
        {
            _s.WindowX = Left; _s.WindowY = Top; _s.WindowW = Width; _s.WindowH = Height;
        }
        _s.Save();
        _uiTimer.Stop(); _audioRetry.Stop(); _updateTimer.Stop();
        _session?.Dispose();
        _hook.Dispose();
        _audio.Dispose();
        base.OnFormClosing(e);
    }
}

/// <summary>Выбор роли при подключении.</summary>
public sealed class RoleChooser : Form
{
    private readonly ListBox _list = new();
    private readonly Label _lbl = new();
    private readonly string _preferred;
    public event Action<RoleInfo> Picked;

    public RoleChooser(List<RoleInfo> roles, string show, string preferred)
    {
        _preferred = preferred;
        Text = "Выбор роли";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
        ClientSize = new Size(380, 400);
        Font = new Font("Segoe UI", 10f);
        _lbl.SetBounds(12, 10, 356, 40);
        _list.SetBounds(12, 52, 356, 290);
        _list.IntegralHeight = false;
        _list.DoubleClick += (_, _) => Pick();
        var ok = new Button { Text = "Войти", Left = 192, Top = 354, Width = 85, Height = 30 };
        ok.Click += (_, _) => Pick();
        var cancel = new Button { Text = "Позже", Left = 283, Top = 354, Width = 85, Height = 30, DialogResult = DialogResult.Cancel };
        cancel.Click += (_, _) => Close();
        Controls.AddRange(new Control[] { _lbl, _list, ok, cancel });
        AcceptButton = ok; CancelButton = cancel;
        SetRoles(roles, show);
    }

    public void SetRoles(List<RoleInfo> roles, string show)
    {
        var sel = (_list.SelectedItem as RoleInfo)?.Id ?? _preferred;
        _lbl.Text = $"Шоу: {show}\nКакую роль занимает этот компьютер?";
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in roles) _list.Items.Add(r);
        _list.EndUpdate();
        int idx = roles.FindIndex(r => r.Id == sel);
        if (idx < 0) idx = roles.FindIndex(r => !r.Busy);
        if (idx >= 0) _list.SelectedIndex = idx;
    }

    private void Pick()
    {
        if (_list.SelectedItem is RoleInfo r) Picked?.Invoke(r);
    }
}
