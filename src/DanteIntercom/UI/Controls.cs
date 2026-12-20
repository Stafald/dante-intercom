using System.Drawing.Drawing2D;

namespace DanteIntercom.UI;

public static class Theme
{
    public static readonly Color Back = Color.FromArgb(24, 25, 28);
    public static readonly Color Panel = Color.FromArgb(38, 40, 45);
    public static readonly Color PanelLight = Color.FromArgb(52, 55, 62);
    public static readonly Color Border = Color.FromArgb(70, 74, 82);
    public static readonly Color Text = Color.FromArgb(235, 236, 240);
    public static readonly Color TextDim = Color.FromArgb(150, 154, 164);
    public static readonly Color Talk = Color.FromArgb(226, 52, 52);
    public static readonly Color TalkDark = Color.FromArgb(90, 30, 30);
    public static readonly Color Listen = Color.FromArgb(40, 170, 80);
    public static readonly Color ListenDark = Color.FromArgb(30, 60, 40);
    public static readonly Color Incoming = Color.FromArgb(245, 180, 40);
    public static readonly Color Reply = Color.FromArgb(60, 130, 246);
    public static readonly Color ReplyDark = Color.FromArgb(30, 50, 90);

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        if (r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float rad)
    {
        using var p = Round(r, rad);
        using var b = new SolidBrush(c);
        g.FillPath(b, p);
    }

    public static void StrokeRound(Graphics g, Color c, float w, RectangleF r, float rad)
    {
        using var p = Round(r, rad);
        using var pen = new Pen(c, w);
        g.DrawPath(pen, p);
    }

    public static float MeterPos(float level)
    {
        if (level <= 0.00001f) return 0;
        float db = 20f * MathF.Log10(level);
        return Math.Clamp((db + 60f) / 60f, 0f, 1f);
    }

    public static void DrawMeter(Graphics g, RectangleF r, float level, Color? colorOverride = null)
    {
        FillRound(g, Color.FromArgb(18, 18, 20), r, 2);
        float pos = MeterPos(level);
        if (pos <= 0) return;
        var fill = new RectangleF(r.X, r.Y, r.Width * pos, r.Height);
        Color c = colorOverride ?? (pos > 0.95f ? Talk : pos > 0.8f ? Incoming : Listen);
        FillRound(g, c, fill, 2);
    }

    public static void Center(Graphics g, string text, Font f, Color c, RectangleF r)
    {
        TextRenderer.DrawText(g, text, f, Rectangle.Round(r), c,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    public static void Left(Graphics g, string text, Font f, Color c, RectangleF r)
    {
        TextRenderer.DrawText(g, text, f, Rectangle.Round(r), c,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    public static void Right(Graphics g, string text, Font f, Color c, RectangleF r)
    {
        TextRenderer.DrawText(g, text, f, Rectangle.Round(r), c,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }
}

/// <summary>Панель одного канала: имя, индикатор входящего, кнопка разговора, кнопка прослушивания, громкость.</summary>
public sealed class ChannelStrip : Control
{
    public int Index { get; }
    public string ChannelName { get; set; } = "";
    public string KindText { get; set; } = "";
    public string IncomingText { get; set; } = "";
    public bool ShowListen { get; set; } = true;
    public bool Offline { get; set; }
    public string HotkeyText { get; set; } = "";
    public bool Talking { get; set; }
    public bool Latched { get; set; }
    public bool Listening { get; set; } = true;
    public bool Incoming { get; set; }
    public bool IsLastCaller { get; set; }
    public float Level { get; set; }
    public float Volume { get; set; } = 1f;

    public event Action<int> TalkDown, TalkUp, ListenClick;
    public event Action<int, float> VolumeChanged;

    private RectangleF _hdr, _talk, _listen, _slider;
    private bool _talkMouse, _dragSlider;

    private readonly Font _fName, _fSmall, _fTalk, _fTalkSub;

    public ChannelStrip(int index)
    {
        Index = index;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        _fName = new Font("Segoe UI Semibold", 11f);
        _fSmall = new Font("Segoe UI", 8.5f);
        _fTalk = new Font("Segoe UI", 15f, FontStyle.Bold);
        _fTalkSub = new Font("Segoe UI", 8.5f);
        BackColor = Theme.Back;
        Cursor = Cursors.Hand;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _fName.Dispose(); _fSmall.Dispose(); _fTalk.Dispose(); _fTalkSub.Dispose(); }
        base.Dispose(disposing);
    }

    private void Layout2()
    {
        float pad = 8, w = Width - pad * 2;
        _hdr = new RectangleF(pad, pad, w, 50);
        float bottom = Height - pad;
        _slider = new RectangleF(pad, bottom - 26, w, 26);
        _listen = new RectangleF(pad, _slider.Top - 6 - 32, w, 32);
        _talk = new RectangleF(pad, _hdr.Bottom + 8, w, Math.Max(30, _listen.Top - 8 - (_hdr.Bottom + 8)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Layout2();
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Back);

        var frame = new RectangleF(2, 2, Width - 4, Height - 4);
        Theme.FillRound(g, Theme.Panel, frame, 8);
        if (IsLastCaller) Theme.StrokeRound(g, Theme.Reply, 2f, frame, 8);

        // --- Шапка: имя и индикатор входящего ---
        var hdrColor = Incoming ? Theme.Incoming : Theme.PanelLight;
        var hdrText = Incoming ? Color.Black : Theme.Text;
        var hdrDim = Incoming ? Color.FromArgb(60, 40, 0) : Theme.TextDim;
        Theme.FillRound(g, hdrColor, _hdr, 6);
        var nameR = new RectangleF(_hdr.X + 8, _hdr.Y + 3, _hdr.Width - 16, 24);
        Theme.Left(g, $"{Index + 1}  {ChannelName}", _fName, hdrText, nameR);
        var subR = new RectangleF(_hdr.X + 8, _hdr.Y + 26, _hdr.Width - 16, 14);
        string sub = Incoming ? (string.IsNullOrEmpty(IncomingText) ? "ГОВОРИТ" : "ГОВОРИТ: " + IncomingText)
                   : Offline ? KindText + " · не в сети" : KindText;
        var hk = TextRenderer.MeasureText(HotkeyText, _fSmall).Width;
        Theme.Left(g, sub, _fSmall, hdrDim, new RectangleF(subR.X, subR.Y, Math.Max(10, subR.Width - hk - 6), subR.Height));
        Theme.Right(g, HotkeyText, _fSmall, hdrDim, subR);
        var meterR = new RectangleF(_hdr.X + 6, _hdr.Bottom - 7, _hdr.Width - 12, 4);
        Theme.DrawMeter(g, meterR, Level);

        // --- Кнопка разговора ---
        Color tc = Talking ? Theme.Talk : Offline ? Color.FromArgb(55, 40, 40) : Theme.TalkDark;
        Theme.FillRound(g, tc, _talk, 8);
        if (Latched) Theme.StrokeRound(g, Color.White, 2.5f, RectangleF.Inflate(_talk, -3, -3), 6);
        var tMain = new RectangleF(_talk.X, _talk.Y + _talk.Height / 2 - 18, _talk.Width, 26);
        var tSub = new RectangleF(_talk.X, tMain.Bottom, _talk.Width, 16);
        Theme.Center(g, "ГОВОРИТЬ", _fTalk, Talking ? Color.White : Color.FromArgb(210, 150, 150), tMain);
        Theme.Center(g, Talking ? (Latched ? "зафиксировано" : "в эфире") : "нажми / удерживай", _fTalkSub,
            Talking ? Color.White : Color.FromArgb(170, 120, 120), tSub);

        // --- Кнопка прослушивания ---
        if (ShowListen)
        {
            Theme.FillRound(g, Listening ? Theme.Listen : Theme.ListenDark, _listen, 6);
            Theme.Center(g, Listening ? "СЛУШАЮ" : "НЕ СЛУШАЮ", _fSmall,
                Listening ? Color.White : Color.FromArgb(140, 170, 150), _listen);
        }
        else
        {
            Theme.StrokeRound(g, Theme.Border, 1f, _listen, 6);
            Theme.Center(g, "вызовы слышно всегда", _fSmall, Theme.TextDim, _listen);
        }

        // --- Громкость ---
        var track = new RectangleF(_slider.X, _slider.Y + 15, _slider.Width, 6);
        Theme.FillRound(g, Color.FromArgb(18, 18, 20), track, 3);
        float pos = Math.Clamp(Volume / 2f, 0, 1);
        Theme.FillRound(g, Listening || !ShowListen ? Theme.Listen : Theme.Border, new RectangleF(track.X, track.Y, track.Width * pos, track.Height), 3);
        float tx = track.X + track.Width * pos;
        using (var b = new SolidBrush(Theme.Text)) g.FillEllipse(b, tx - 6, track.Y - 4, 12, 12);
        Theme.Left(g, "Громкость", _fSmall, Theme.TextDim, new RectangleF(_slider.X, _slider.Y - 1, _slider.Width, 14));
        Theme.Right(g, VolumeText(Volume), _fSmall, Theme.TextDim, new RectangleF(_slider.X, _slider.Y - 1, _slider.Width, 14));
    }

    public static string VolumeText(float v)
    {
        if (v <= 0.0001f) return "−∞ dB";
        float db = 20f * MathF.Log10(v);
        return (db >= 0 ? "+" : "") + db.ToString("0.0") + " dB";
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Layout2();
        if (_talk.Contains(e.Location)) { _talkMouse = true; Capture = true; TalkDown?.Invoke(Index); }
        else if (_listen.Contains(e.Location)) { if (ShowListen) ListenClick?.Invoke(Index); }
        else if (_slider.Contains(e.Location)) { _dragSlider = true; Capture = true; SetVolFromX(e.X); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragSlider) SetVolFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_talkMouse) { _talkMouse = false; TalkUp?.Invoke(Index); }
        _dragSlider = false;
        Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_talkMouse && !Capture) { _talkMouse = false; TalkUp?.Invoke(Index); }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        Layout2();
        if (_slider.Contains(e.Location)) { Volume = 1f; VolumeChanged?.Invoke(Index, Volume); Invalidate(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Volume = Math.Clamp(Volume + (e.Delta > 0 ? 0.05f : -0.05f), 0f, 2f);
        VolumeChanged?.Invoke(Index, Volume);
        Invalidate();
    }

    private void SetVolFromX(int x)
    {
        float pos = Math.Clamp((x - _slider.X) / _slider.Width, 0, 1);
        Volume = pos * 2f;
        if (Math.Abs(Volume - 1f) < 0.04f) Volume = 1f; // «прилипание» к 0 dB
        VolumeChanged?.Invoke(Index, Volume);
        Invalidate();
    }
}

/// <summary>Большая кнопка «Ответ».</summary>
public sealed class ReplyKey : Control
{
    public bool Active { get; set; }
    public bool Latched { get; set; }
    public bool HasTarget { get; set; }
    public string TargetText { get; set; } = "нет вызовов";
    public string HotkeyText { get; set; } = "";
    public event Action Down, Up;
    private bool _mouse;
    private readonly Font _fMain = new("Segoe UI", 16f, FontStyle.Bold);
    private readonly Font _fSub = new("Segoe UI", 9f);

    public ReplyKey()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _fMain.Dispose(); _fSub.Dispose(); }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Back);
        var r = new RectangleF(2, 2, Width - 4, Height - 4);
        Theme.FillRound(g, Active ? Theme.Reply : Theme.ReplyDark, r, 8);
        if (Latched) Theme.StrokeRound(g, Color.White, 2.5f, RectangleF.Inflate(r, -3, -3), 6);
        Theme.Center(g, "ОТВЕТ", _fMain, Color.White, new RectangleF(r.X, r.Y + 6, r.Width, r.Height / 2 - 4));
        Theme.Center(g, TargetText, _fSub, HasTarget ? Color.White : Color.FromArgb(150, 170, 210),
            new RectangleF(r.X + 6, r.Y + r.Height / 2, r.Width - 12, 18));
        Theme.Center(g, HotkeyText, _fSub, Color.FromArgb(150, 170, 210),
            new RectangleF(r.X + 6, r.Y + r.Height / 2 + 18, r.Width - 12, 18));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _mouse = true; Capture = true; Down?.Invoke();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_mouse) { _mouse = false; Up?.Invoke(); }
        Capture = false;
    }
}

/// <summary>Горизонтальный регулятор с индикатором уровня (микрофон / общая громкость).</summary>
public sealed class LevelFader : Control
{
    public string Caption { get; set; } = "";
    public float Min { get; set; } = 0f;
    public float Max { get; set; } = 2f;
    public float Value { get; set; } = 1f;
    public float Level { get; set; }
    public Func<float, string> Format { get; set; } = v => v.ToString("0.0");
    public float DefaultValue { get; set; } = 1f;
    public event Action<float> ValueChanged;
    private bool _drag;
    private readonly Font _f = new("Segoe UI", 8.5f);

    public LevelFader()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _f.Dispose();
        base.Dispose(disposing);
    }

    private RectangleF Track => new(6, Height - 14, Width - 12, 6);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Back);
        Theme.Left(g, Caption, _f, Theme.TextDim, new RectangleF(6, 0, Width - 12, 16));
        Theme.Right(g, Format(Value), _f, Theme.Text, new RectangleF(6, 0, Width - 12, 16));
        Theme.DrawMeter(g, new RectangleF(6, 20, Width - 12, 8), Level);
        var t = Track;
        Theme.FillRound(g, Color.FromArgb(18, 18, 20), t, 3);
        float pos = Math.Clamp((Value - Min) / (Max - Min), 0, 1);
        Theme.FillRound(g, Theme.Reply, new RectangleF(t.X, t.Y, t.Width * pos, t.Height), 3);
        using var b = new SolidBrush(Theme.Text);
        g.FillEllipse(b, t.X + t.Width * pos - 6, t.Y - 4, 12, 12);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _drag = true; Capture = true; SetFromX(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag) SetFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _drag = false; Capture = false;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        Value = DefaultValue; ValueChanged?.Invoke(Value); Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Value = Math.Clamp(Value + (Max - Min) * (e.Delta > 0 ? 0.025f : -0.025f), Min, Max);
        ValueChanged?.Invoke(Value); Invalidate();
    }

    private void SetFromX(int x)
    {
        var t = Track;
        float pos = Math.Clamp((x - t.X) / t.Width, 0, 1);
        Value = Min + pos * (Max - Min);
        ValueChanged?.Invoke(Value); Invalidate();
    }
}

public static class InputBox
{
    public static string Show(IWin32Window owner, string title, string prompt, string value)
    {
        using var f = new Form
        {
            AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi, Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(360, 120), ShowInTaskbar = false,
            Font = new Font("Segoe UI", 9.5f),
        };
        var lbl = new Label { Text = prompt, Left = 12, Top = 12, Width = 336, AutoSize = false, Height = 20 };
        var tb = new TextBox { Text = value, Left = 12, Top = 36, Width = 336, MaxLength = 32 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 192, Top = 76, Width = 75 };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Left = 273, Top = 76, Width = 75 };
        f.Controls.AddRange(new Control[] { lbl, tb, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(owner) == DialogResult.OK ? tb.Text.Trim() : null;
    }
}
