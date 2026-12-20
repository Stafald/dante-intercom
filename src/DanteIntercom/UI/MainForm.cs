using DanteIntercom.Audio;

namespace DanteIntercom.UI;

public sealed class MainForm : Form
{
    private const int N = AppSettings.ChannelCount;

    private AppSettings _s;
    private readonly AudioEngine _engine = new();
    private readonly GlobalInputHook _hook;
    private readonly HotkeyRouter _router;
    private readonly PttKey[] _ptt = new PttKey[N];
    private readonly PttKey _replyPtt = new();
    private int _replyTarget = -1;

    private readonly ChannelStrip[] _strips = new ChannelStrip[N];
    private readonly ReplyKey _reply = new();
    private readonly LevelFader _micFader = new(), _masterFader = new();
    private readonly Label _status = new(), _title = new(), _version = new();
    private readonly LinkLabel _updateLink = new();
    private readonly Button _btnSettings = new(), _btnClear = new(), _btnRestartAudio = new();

    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 33 };
    private readonly System.Windows.Forms.Timer _retryTimer = new() { Interval = 3000 };
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 1500 };
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 6 * 60 * 60 * 1000 };
    private readonly float[] _shownLevel = new float[N];
    private float _shownMic, _shownOut;
    private string _audioError;
    private Version _pendingUpdate;

    public MainForm()
    {
        _s = AppSettings.Load();
        Text = $"Dante Intercom {Updater.CurrentVersion}";
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9f);
        MinimumSize = new Size(900, 560);
        Size = new Size(1180, 680);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = false;
        try { Icon = Icon.ExtractAssociatedIcon(Updater.ExePath); } catch { }

        for (int i = 0; i < N; i++) { _ptt[i] = new PttKey(); int k = i; _ptt[i].Changed += () => OnTalkChanged(); }
        _replyPtt.Changed += () => { if (!_replyPtt.Active) _replyTarget = -1; OnTalkChanged(); };

        BuildUi();
        RestoreWindow();

        _hook = new GlobalInputHook();
        _router = new HotkeyRouter(_hook, () => _s);
        _router.ActionEvent += OnHotkeyAction;

        _engine.Fault += msg => BeginInvoke(() => OnAudioFault(msg));
        _uiTimer.Tick += (_, _) => UiTick();
        _retryTimer.Tick += (_, _) => { _retryTimer.Stop(); StartAudio(); };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _s.Save(); };
        _updateTimer.Tick += async (_, _) => await CheckUpdates(false);

        ApplySettings();
    }

    // ===================== Построение интерфейса =====================

    private void BuildUi()
    {
        // ---- Верхняя панель ----
        var top = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Theme.Panel, Padding = new Padding(12, 8, 12, 8) };
        _title.Text = "DANTE INTERCOM";
        _title.Font = new Font("Segoe UI Semibold", 14f);
        _title.ForeColor = Theme.Text;
        _title.AutoSize = true;
        _title.Location = new Point(12, 12);
        _status.AutoSize = false;
        _status.ForeColor = Theme.TextDim;
        _status.Location = new Point(210, 8);
        _status.Size = new Size(600, 36);
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        StyleButton(_btnSettings, "Настройки");
        _btnSettings.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _btnSettings.Click += (_, _) => OpenSettings();
        StyleButton(_btnRestartAudio, "Перезапуск звука");
        _btnRestartAudio.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _btnRestartAudio.Click += (_, _) => StartAudio();
        top.Controls.AddRange(new Control[] { _title, _status, _btnRestartAudio, _btnSettings });
        top.Resize += (_, _) =>
        {
            _btnSettings.SetBounds(top.Width - 12 - 110, 10, 110, 32);
            _btnRestartAudio.SetBounds(_btnSettings.Left - 8 - 140, 10, 140, 32);
            _status.Width = Math.Max(100, _btnRestartAudio.Left - 12 - _status.Left);
        };

        // ---- Нижняя строка состояния ----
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

        // ---- Нижняя панель управления ----
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 118, BackColor = Theme.Back, Padding = new Padding(8) };
        _reply.Down += ReplyDown;
        _reply.Up += () => _replyPtt.Release(_s.PttMode, _s.TapThresholdMs);
        StyleButton(_btnClear, "Сбросить\nразговор");
        _btnClear.Click += (_, _) => ClearAll();
        _btnClear.BackColor = Theme.PanelLight;

        _micFader.Caption = "Микрофон";
        _micFader.Min = -30; _micFader.Max = 30; _micFader.DefaultValue = 0;
        _micFader.Format = v => (v >= 0 ? "+" : "") + v.ToString("0.0") + " dB";
        _micFader.ValueChanged += v => { _s.MicGainDb = v; _engine.MicGain = DbToLin(v); SaveSoon(); };
        _masterFader.Caption = "Общая громкость";
        _masterFader.Min = 0; _masterFader.Max = 2; _masterFader.DefaultValue = 1;
        _masterFader.Format = ChannelStrip.VolumeText;
        _masterFader.ValueChanged += v => { _s.MasterVolume = v; _engine.MasterVolume = v; SaveSoon(); };

        bottom.Controls.AddRange(new Control[] { _reply, _btnClear, _micFader, _masterFader });
        bottom.Resize += (_, _) =>
        {
            int h = bottom.Height - 16;
            _reply.SetBounds(8, 8, 280, h);
            _btnClear.SetBounds(_reply.Right + 8, 8, 110, h);
            int rest = bottom.Width - (_btnClear.Right + 16) - 8;
            int fw = Math.Max(160, rest / 2 - 8);
            _micFader.SetBounds(_btnClear.Right + 16, 18, fw, 48);
            _masterFader.SetBounds(_micFader.Right + 16, 18, fw, 48);
        };

        // ---- Сетка каналов 5×2 ----
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 2, BackColor = Theme.Back, Padding = new Padding(6),
        };
        for (int c = 0; c < 5; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        for (int r = 0; r < 2; r++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (int i = 0; i < N; i++)
        {
            var st = new ChannelStrip(i) { Dock = DockStyle.Fill, Margin = new Padding(3) };
            st.TalkDown += k => _ptt[k].Press(_s.PttMode);
            st.TalkUp += k => _ptt[k].Release(_s.PttMode, _s.TapThresholdMs);
            st.ListenClick += ToggleListen;
            st.RenameRequest += Rename;
            st.VolumeChanged += (k, v) => { _s.Channels[k].Volume = v; _engine.Volume[k] = v; SaveSoon(); };
            _strips[i] = st;
            grid.Controls.Add(st, i % 5, i / 5);
        }

        Controls.Add(grid);
        Controls.Add(bottom);
        Controls.Add(bar);
        Controls.Add(top);
    }

    private static void StyleButton(Button b, string text)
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

    // ===================== Настройки =====================

    private void ApplySettings()
    {
        TopMost = _s.AlwaysOnTop;
        for (int i = 0; i < N; i++)
        {
            var c = _s.Channels[i];
            _engine.Listen[i] = c.Listen;
            _engine.Volume[i] = c.Volume;
            var st = _strips[i];
            st.ChannelName = c.Name;
            st.Listening = c.Listen;
            st.Volume = c.Volume;
            st.HotkeyText = c.Hotkey.IsEmpty ? "" : c.Hotkey.ToString();
            st.DvsText = _s.FirstInputChannel == _s.FirstOutputChannel
                ? $"DVS {_s.FirstInputChannel + i}"
                : $"DVS вх {_s.FirstInputChannel + i} / вых {_s.FirstOutputChannel + i}";
            st.Invalidate();
        }
        _engine.MasterVolume = _s.MasterVolume;
        _engine.MicGain = DbToLin(_s.MicGainDb);
        _engine.ActivityThreshold = DbToLin(_s.ActivityThresholdDb);
        _engine.ActivityHoldMs = _s.ActivityHoldMs;
        _micFader.Value = _s.MicGainDb;
        _masterFader.Value = _s.MasterVolume;
        _reply.HotkeyText = _s.ReplyHotkey.IsEmpty ? "" : _s.ReplyHotkey.ToString();
        _btnClear.Text = _s.ClearAllHotkey.IsEmpty ? "Сбросить\nразговор" : $"Сбросить\nразговор\n{_s.ClearAllHotkey}";
        _micFader.Invalidate(); _masterFader.Invalidate(); _reply.Invalidate();
    }

    private void OpenSettings()
    {
        using var f = new SettingsForm(_s.Clone(), _router, () => CheckUpdates(true));
        if (f.ShowDialog(this) != DialogResult.OK) return;
        var old = _s;
        _s = f.Result;
        _s.Normalize();
        _s.Save();
        ApplySettings();
        bool audioChanged = old.AsioDriver != _s.AsioDriver || old.SampleRate != _s.SampleRate ||
                            old.FirstInputChannel != _s.FirstInputChannel || old.FirstOutputChannel != _s.FirstOutputChannel ||
                            old.MicDeviceId != _s.MicDeviceId || old.HeadphonesDeviceId != _s.HeadphonesDeviceId ||
                            old.BufferMs != _s.BufferMs;
        if (audioChanged || !_engine.Running) StartAudio();
    }

    private void SaveSoon() { _saveTimer.Stop(); _saveTimer.Start(); }

    private static float DbToLin(float db) => MathF.Pow(10f, db / 20f);

    // ===================== Звук =====================

    private void StartAudio()
    {
        _retryTimer.Stop();
        try
        {
            _engine.Start(_s);
            _audioError = null;
            if (string.IsNullOrEmpty(_s.AsioDriver)) { _s.AsioDriver = _engine.AsioDriverName; SaveSoon(); }
        }
        catch (Exception ex)
        {
            _audioError = ex.Message;
            _retryTimer.Start(); // DVS могут перезапускать — пробуем снова сами
        }
        UpdateStatus();
    }

    private void OnAudioFault(string msg)
    {
        _engine.Stop();
        _audioError = msg + " Повторное подключение…";
        UpdateStatus();
        _retryTimer.Start();
    }

    private void UpdateStatus()
    {
        if (_audioError != null)
        {
            _status.ForeColor = Theme.Talk;
            _status.Text = "Нет звука: " + _audioError.Replace("\n", " ");
        }
        else if (_engine.Running)
        {
            _status.ForeColor = Theme.TextDim;
            _status.Text = $"ASIO: {_engine.AsioDriverName} · {_engine.AsioSampleRate} Гц · буфер {_engine.AsioBufferSize}\n" +
                           $"Микрофон: {_engine.MicDescription} · Наушники: {_engine.HeadphonesDescription}";
        }
        else
        {
            _status.ForeColor = Theme.TextDim;
            _status.Text = "Звук остановлен";
        }
    }

    // ===================== PTT / Ответ =====================

    private void OnHotkeyAction(HotkeyAction a, int index, bool down)
    {
        switch (a)
        {
            case HotkeyAction.Talk:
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
        if (!_replyPtt.Active)
        {
            int caller = _engine.LastCaller;
            if (caller < 0) { System.Media.SystemSounds.Beep.Play(); return; }
            _replyTarget = caller; // цель фиксируется в момент нажатия
        }
        _replyPtt.Press(_s.PttMode);
    }

    private void ClearAll()
    {
        foreach (var p in _ptt) p.Reset();
        _replyPtt.Reset();
        _replyTarget = -1;
        OnTalkChanged();
    }

    private void OnTalkChanged()
    {
        for (int i = 0; i < N; i++)
        {
            bool viaReply = _replyPtt.Active && _replyTarget == i;
            bool talk = _ptt[i].Active || viaReply;
            _engine.Talk[i] = talk;
            _strips[i].Talking = talk;
            _strips[i].Latched = _ptt[i].Latched || (viaReply && _replyPtt.Latched);
            _strips[i].Invalidate();
        }
        _reply.Active = _replyPtt.Active;
        _reply.Latched = _replyPtt.Latched;
        _reply.Invalidate();
    }

    private void ToggleListen(int i)
    {
        var c = _s.Channels[i];
        c.Listen = !c.Listen;
        _engine.Listen[i] = c.Listen;
        _strips[i].Listening = c.Listen;
        _strips[i].Invalidate();
        SaveSoon();
    }

    private void Rename(int i)
    {
        var name = InputBox.Show(this, "Название канала", $"Канал {i + 1} (DVS {_s.FirstInputChannel + i}):", _s.Channels[i].Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        _s.Channels[i].Name = name;
        _strips[i].ChannelName = name;
        _strips[i].Invalidate();
        SaveSoon();
    }

    // ===================== Таймер интерфейса =====================

    private void UiTick()
    {
        bool running = _engine.Running;
        int lastCaller = running ? _engine.LastCaller : -1;
        for (int i = 0; i < N; i++)
        {
            float p = running ? _engine.TakeInputPeak(i) : 0;
            _shownLevel[i] = Math.Max(p, _shownLevel[i] * 0.85f);
            bool inc = running && _engine.IsActive(i);
            var st = _strips[i];
            bool last = i == lastCaller;
            if (st.Incoming != inc || st.IsLastCaller != last || Math.Abs(st.Level - _shownLevel[i]) > 0.0005f)
            {
                st.Incoming = inc; st.IsLastCaller = last; st.Level = _shownLevel[i];
                st.Invalidate();
            }
        }
        _shownMic = Math.Max(running ? _engine.TakeMicPeak() : 0, _shownMic * 0.85f);
        _shownOut = Math.Max(running ? _engine.TakeOutputPeak() : 0, _shownOut * 0.85f);
        _micFader.Level = _shownMic; _micFader.Invalidate();
        _masterFader.Level = _shownOut; _masterFader.Invalidate();

        string target;
        bool has;
        if (_replyPtt.Active && _replyTarget >= 0)
        {
            target = "→ " + _s.Channels[_replyTarget].Name; has = true;
        }
        else if (lastCaller >= 0)
        {
            long ago = (Environment.TickCount64 - _engine.LastCallerTick) / 1000;
            string when = _engine.IsActive(lastCaller) ? "говорит сейчас" : ago < 60 ? $"{ago} с назад" : $"{ago / 60} мин назад";
            target = $"{lastCaller + 1} {_s.Channels[lastCaller].Name} · {when}"; has = true;
        }
        else { target = "нет вызовов"; has = false; }
        if (_reply.TargetText != target || _reply.HasTarget != has)
        {
            _reply.TargetText = target; _reply.HasTarget = has; _reply.Invalidate();
        }
    }

    // ===================== Обновления =====================

    private async Task CheckUpdates(bool interactive)
    {
        if (!interactive && !_s.CheckUpdates) return;
        var progress = new Progress<string>(m => { if (_pendingUpdate == null) _updateLink.Text = m; _updateLink.LinkArea = new LinkArea(0, 0); });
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
        _engine.Stop();
        if (!Updater.TryApplyPending(out var err))
        {
            MessageBox.Show(this, "Не удалось установить обновление: " + err, "Обновление", MessageBoxButtons.OK, MessageBoxIcon.Error);
            StartAudio();
            return;
        }
        Updater.Restart();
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
        _uiTimer.Stop(); _retryTimer.Stop(); _updateTimer.Stop();
        _hook.Dispose();
        _engine.Dispose();
        base.OnFormClosing(e);
    }
}
