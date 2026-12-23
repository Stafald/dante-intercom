using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using DanteIntercom.Audio;
using DanteIntercom.Protocol;

namespace DanteIntercom.Server;

/// <summary>Подключённая панель оператора.</summary>
public sealed class Session
{
    public ushort Id;
    public string RoleId = "";
    public string ClientName = "";
    public string Version = "";
    public ControlConnection Conn;
    public volatile IPEndPoint Udp;
    public long LastMsgTick = Environment.TickCount64;
    public bool LoggedIn;
    public bool Hello;

    // Панель
    public int PanelRev;
    public List<KeyDef> Keys = new();
    public bool[] Talk = Array.Empty<bool>();
    public bool[] Listen = Array.Empty<bool>();
    public float[] Vol = Array.Empty<float>();
    public bool Reply;
    public int ReplyTarget = -1; // индекс эндпоинта

    // Индикация
    public string LastStatus = "";
    public HashSet<int> PrevHeard = new();
    public int LastCaller = -1;
    public long LastCallerTick;

    // Голос: вход
    public readonly FloatRing InRing = new(Net.SampleRate);
    public DriftCompensatedReader InReader;
    public uint LastSeq;
    public bool SeqInit;
    public float InPeak;

    // Голос: выход
    public readonly float[] OutAcc = new float[Net.FrameSamples];
    public int OutCount;
    public uint OutSeq;
    public bool OutActive;
    public readonly byte[] OutPacket = new byte[Net.AudioPacketSize];
}

/// <summary>
/// Матрица интеркома: принимает голос всех панелей и Dante-портов, собирает каждому участнику
/// персональный микс (без его собственного голоса) и рассылает обратно.
/// </summary>
public sealed class MatrixServer : IDisposable
{
    // ---------- Конфигурация и маршрутизация ----------
    private readonly object _lock = new();

    // ---- Закрепление ролей за компьютерами (роль назначает только матрица) ----
    public static string AssignFile => Path.Combine(AppSettings.Folder, "assignments.json");
    private readonly Dictionary<string, string> _assign = LoadAssign();

    private static Dictionary<string, string> LoadAssign()
    {
        try
        {
            if (File.Exists(AssignFile))
                return new Dictionary<string, string>(
                    System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(AssignFile)) ?? new(),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch { }
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Под _lock.</summary>
    private void SetAssign(string client, string roleId)
    {
        if (string.IsNullOrEmpty(client)) return;
        foreach (var k in _assign.Where(kv => kv.Value == roleId && !string.Equals(kv.Key, client, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
            _assign.Remove(k);
        if (roleId == null) _assign.Remove(client); else _assign[client] = roleId;
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.WriteAllText(AssignFile, System.Text.Json.JsonSerializer.Serialize(_assign));
        }
        catch { }
    }
    private ShowConfig _cfg;
    public ShowConfig Config { get { lock (_lock) return _cfg.Clone(); } }

    private sealed class Endpoint
    {
        public int Index;
        public string Id = "";
        public string Name = "";
        public RoleDef Role;
        public DantePortDef Dante;
        public int DanteIndex = -1;
    }

    private sealed class Route
    {
        public int E;
        public Endpoint[] Endpoints = Array.Empty<Endpoint>();
        public Session[] SessionByEp = Array.Empty<Session>();
        public float[] Gains = Array.Empty<float>(); // [приёмник * E + источник]
        public bool DanteActive;
    }

    private volatile Route _route = new();
    private Endpoint[] _eps = Array.Empty<Endpoint>();
    private readonly Dictionary<string, int> _epIndex = new();
    private readonly Dictionary<ushort, Session> _sessions = new();
    private readonly Session[] _sessionById = new Session[65536];
    private ushort _nextSessionId = 1;

    // ---------- Сеть ----------
    private TcpListener _tcp;
    private Socket _udp;
    private UdpClient _disc;
    private CancellationTokenSource _cts;

    // ---------- Звук ----------
    private readonly IDanteGateway _asioGateway = new DanteGateway(), _wdmGateway = new WdmGateway();
    private volatile IDanteGateway _gateway;
    private readonly object _mixLock = new();
    private Thread _clockThread;
    private volatile bool _gatewayClock;
    private float[][] _src = Array.Empty<float[]>();
    private bool[] _hasSrc = Array.Empty<bool>();
    private float[] _cur = Array.Empty<float>();
    private float[] _mix = new float[4096];
    private readonly float[] _voxGate = new float[ShowConfig.MaxDantePorts];
    private readonly long[] _voxUntil = new long[ShowConfig.MaxDantePorts];
    private readonly bool[] _voxActive = new bool[ShowConfig.MaxDantePorts];
    public readonly float[] DanteInPeak = new float[ShowConfig.MaxDantePorts];
    public readonly float[] DanteOutPeak = new float[ShowConfig.MaxDantePorts];
    private int _jitterSamples = 960;

    // ---------- Состояние ----------
    public bool Running { get; private set; }
    public volatile bool Active = true; // для резервного: обслуживает клиентов
    public string DanteStatus { get; private set; } = "выключен";
    public string LastError { get; private set; }
    public string ActiveServerHint { get; private set; } = "";
    private System.Threading.Timer _statusTimer;

    public event Action Changed;
    public event Action<string> Log;

    public MatrixServer(ShowConfig cfg)
    {
        _cfg = cfg;
        _gateway = _asioGateway;
        _asioGateway.Block = frames => MixBlock(frames, true);
        void OnFault(string msg)
        {
            DanteStatus = "ошибка: " + msg;
            Log?.Invoke("Dante: " + msg);
            _ = Task.Run(async () => { await Task.Delay(500); StopGateway(); await Task.Delay(2500); RestartGatewayIfNeeded(); });
        }
        _asioGateway.Fault += OnFault;
        _wdmGateway.Fault += OnFault;
    }

    // ===================== Запуск / остановка =====================

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var s = _cfg.Server;
        _jitterSamples = s.JitterMs * Net.SampleRate / 1000;
        Active = s.Role == ServerRole.Primary;

        _tcp = new TcpListener(IPAddress.Any, s.Port);
        _tcp.Start();
        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _udp.Bind(new IPEndPoint(IPAddress.Any, s.Port));
        try { _udp.ReceiveBufferSize = 1 << 20; _udp.SendBufferSize = 1 << 20; } catch { }
        try { _udp.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }
        _disc = new UdpClient();
        _disc.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _disc.Client.Bind(new IPEndPoint(IPAddress.Any, Net.DiscoveryPort(s.Port)));
        _disc.EnableBroadcast = true;

        Running = true;
        RebuildEndpoints();
        var ct = _cts.Token;
        _ = Task.Run(() => AcceptLoop(ct));
        new Thread(() => UdpLoop(ct)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "matrix-udp" }.Start();
        _ = Task.Run(() => DiscoveryLoop(ct));
        if (s.Role == ServerRole.Backup) _ = Task.Run(() => BackupLoop(ct));

        _clockThread = new Thread(() => ClockLoop(ct)) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "matrix-clock" };
        _clockThread.Start();
        _statusTimer = new System.Threading.Timer(_ => StatusTick(), null, 50, 50);

        RestartGatewayIfNeeded();
        Log?.Invoke($"Сервер запущен: порт {s.Port}, {(s.Role == ServerRole.Primary ? "основной" : "резервный")}. Адреса: {Net.LocalAddresses()}");
        Changed?.Invoke();
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        try { _cts?.Cancel(); } catch { }
        _statusTimer?.Dispose(); _statusTimer = null;
        StopGateway();
        try { _tcp?.Stop(); } catch { }
        try { _udp?.Close(); } catch { }
        try { _disc?.Close(); } catch { }
        Session[] all;
        lock (_lock) { all = _sessions.Values.ToArray(); _sessions.Clear(); Array.Clear(_sessionById); }
        foreach (var x in all) x.Conn.Close();
        _clockThread?.Join(500);
        RebuildRoute();
        Changed?.Invoke();
    }

    public void Dispose() => Stop();

    // ===================== Конфигурация =====================

    /// <summary>Применить новый профиль шоу «на лету».</summary>
    public void ApplyConfig(ShowConfig cfg)
    {
        cfg.Normalize();
        bool restartNet, restartDante;
        lock (_lock)
        {
            var old = _cfg;
            restartNet = old.Server.Port != cfg.Server.Port || old.Server.Role != cfg.Server.Role;
            restartDante = old.Server.DanteEnabled != cfg.Server.DanteEnabled || old.Server.AsioDriver != cfg.Server.AsioDriver || old.Server.DanteApi != cfg.Server.DanteApi ||
                           old.Server.DanteOnBackup != cfg.Server.DanteOnBackup ||
                           string.Join(";", old.DantePorts.Select(p => $"{p.Id}:{p.In}:{p.Out}")) !=
                           string.Join(";", cfg.DantePorts.Select(p => $"{p.Id}:{p.In}:{p.Out}"));
            cfg.Revision = old.Revision + 1;
            _cfg = cfg;
            _jitterSamples = cfg.Server.JitterMs * Net.SampleRate / 1000;
        }
        try { cfg.Save(); } catch (Exception ex) { Log?.Invoke("Не удалось сохранить профиль: " + ex.Message); }

        if (restartNet && Running) { Log?.Invoke("Порт или роль сервера изменились — перезапуск сервера."); Start(); return; }
        if (restartDante) { StopGateway(); }
        RebuildEndpoints();
        lock (_lock)
        {
            foreach (var s in _sessions.Values.Where(x => x.LoggedIn).ToArray())
            {
                if (!_cfg.Roles.Any(r => r.Id == s.RoleId))
                {
                    s.Conn.Send(new { t = "kicked", msg = "Ваша роль удалена из профиля шоу." });
                    s.Conn.Close();
                    continue;
                }
                SendPanel(s);
            }
        }
        if (restartDante) RestartGatewayIfNeeded();
        RebuildRoute();
        Changed?.Invoke();
    }

    private void RebuildEndpoints()
    {
        lock (_lock)
        {
            var list = new List<Endpoint>();
            foreach (var r in _cfg.Roles) list.Add(new Endpoint { Id = r.Id, Name = r.Name, Role = r });
            for (int i = 0; i < _cfg.DantePorts.Count; i++)
                list.Add(new Endpoint { Id = _cfg.DantePorts[i].Id, Name = _cfg.DantePorts[i].Name, Dante = _cfg.DantePorts[i], DanteIndex = i });
            for (int i = 0; i < list.Count; i++) list[i].Index = i;
            _eps = list.ToArray();
            _epIndex.Clear();
            foreach (var e in _eps) _epIndex[e.Id] = e.Index;
        }
        RebuildRoute();
    }

    // ===================== Маршрутизация =====================

    private sealed class Talkers
    {
        public HashSet<int>[] Direct;  // кому X говорит напрямую
        public HashSet<string>[] Conf; // в какие конференции говорит X
        public Dictionary<string, float>[] ListenConf; // какие конференции слушает приёмник и с какой громкостью
        public Session[] SessionByEp;
    }

    /// <summary>Кто кому сейчас говорит. withVox=true — учитывать VOX Dante-портов (для индикации).</summary>
    private Talkers ComputeTalkers(bool withVox, bool danteActive)
    {
        int E = _eps.Length;
        var t = new Talkers
        {
            Direct = new HashSet<int>[E], Conf = new HashSet<string>[E],
            ListenConf = new Dictionary<string, float>[E], SessionByEp = new Session[E],
        };
        for (int i = 0; i < E; i++) { t.Direct[i] = new(); t.Conf[i] = new(); t.ListenConf[i] = new(); }
        foreach (var s in _sessions.Values)
            if (s.LoggedIn && _epIndex.TryGetValue(s.RoleId, out var ei)) t.SessionByEp[ei] = s;

        void AddTarget(int x, string id)
        {
            switch (_cfg.KindOf(id))
            {
                case TargetKind.Role:
                case TargetKind.Dante:
                    if (_epIndex.TryGetValue(id, out var ti) && ti != x) t.Direct[x].Add(ti);
                    break;
                case TargetKind.Conference:
                    t.Conf[x].Add(id);
                    break;
                case TargetKind.Group:
                    var g = _cfg.Groups.First(gg => gg.Id == id);
                    foreach (var gt in g.Targets) if (_cfg.KindOf(gt) != TargetKind.Group) AddTarget(x, gt);
                    break;
            }
        }

        for (int x = 0; x < E; x++)
        {
            var ep = _eps[x];
            if (ep.Role != null)
            {
                var s = t.SessionByEp[x];
                if (s == null) continue;
                for (int k = 0; k < s.Keys.Count && k < s.Talk.Length; k++)
                {
                    if (s.Talk[k]) AddTarget(x, s.Keys[k].Target);
                    if (s.Listen[k] && _cfg.KindOf(s.Keys[k].Target) == TargetKind.Conference)
                    {
                        var id = s.Keys[k].Target;
                        t.ListenConf[x][id] = Math.Max(t.ListenConf[x].GetValueOrDefault(id), s.Vol[k]);
                    }
                }
                if (s.Reply && s.ReplyTarget >= 0 && s.ReplyTarget < E && s.ReplyTarget != x) t.Direct[x].Add(s.ReplyTarget);
            }
            else if (ep.Dante != null && danteActive)
            {
                foreach (var c in ep.Dante.ListenTo) t.ListenConf[x][c] = 1f;
                bool talking = !withVox || !ep.Dante.Vox || (ep.DanteIndex < _voxActive.Length && _voxActive[ep.DanteIndex]);
                if (ep.Dante.In > 0 && talking) foreach (var id in ep.Dante.TalkTo) AddTarget(x, id);
            }
        }
        return t;
    }

    /// <summary>Громкость, с которой приёмник r слышит источник x (0 — не слышит).</summary>
    private float GainFor(Talkers t, int r, int x)
    {
        if (r == x) return 0f;
        float g = 0f;
        if (t.Direct[x].Contains(r))
        {
            g = 1f;
            var s = t.SessionByEp[r];
            if (s != null)
                for (int k = 0; k < s.Keys.Count && k < s.Vol.Length; k++)
                    if (s.Keys[k].Target == _eps[x].Id) { g = s.Vol[k]; break; }
        }
        foreach (var c in t.Conf[x])
            if (t.ListenConf[r].TryGetValue(c, out var cg) && cg > g) g = cg;
        return g;
    }

    private void RebuildRoute()
    {
        lock (_lock)
        {
            bool danteActive = _gateway.Running;
            var t = ComputeTalkers(false, danteActive);
            int E = _eps.Length;
            var gains = new float[E * E];
            for (int r = 0; r < E; r++)
            {
                bool recv = (_eps[r].Role != null && t.SessionByEp[r] != null) || (_eps[r].Dante != null && danteActive && _eps[r].Dante.Out > 0);
                if (!recv) continue;
                for (int x = 0; x < E; x++) gains[r * E + x] = GainFor(t, r, x);
            }
            _route = new Route { E = E, Endpoints = _eps, SessionByEp = t.SessionByEp, Gains = gains, DanteActive = danteActive };
        }
    }

    // ===================== Звуковой цикл =====================

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint p);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint p);

    /// <summary>Часы матрицы, когда Dante-шлюз не работает: точный таймер, блоки по 5 мс.</summary>
    private void ClockLoop(CancellationToken ct)
    {
        try { timeBeginPeriod(1); } catch { }
        try
        {
            var sw = Stopwatch.StartNew();
            long produced = 0;
            bool wasGateway = false;
            while (!ct.IsCancellationRequested)
            {
                if (_gatewayClock) { wasGateway = true; Thread.Sleep(20); continue; }
                if (wasGateway) { sw.Restart(); produced = 0; wasGateway = false; }
                long due = sw.ElapsedTicks * Net.SampleRate / Stopwatch.Frequency - produced;
                if (due >= Net.FrameSamples)
                {
                    if (due > Net.SampleRate / 5) produced += due - Net.FrameSamples; // отстали (пауза ОС) — не догоняем
                    MixBlock(Net.FrameSamples, false);
                    produced += Net.FrameSamples;
                }
                else Thread.Sleep(1);
            }
        }
        finally { try { timeEndPeriod(1); } catch { } }
    }

    private void MixBlock(int frames, bool fromGateway)
    {
        if (fromGateway != _gatewayClock) return; // часы переключаются — пропускаем
        lock (_mixLock)
        {
            var route = _route;
            int E = route.E;
            if (_src.Length != E)
            {
                _src = Enumerable.Range(0, E).Select(_ => new float[4096]).ToArray();
                _hasSrc = new bool[E];
            }
            if (_cur.Length != E * E) _cur = new float[E * E];
            if (_mix.Length < frames) _mix = new float[frames * 2];
            for (int i = 0; i < E; i++) if (_src[i].Length < frames) _src[i] = new float[frames * 2];

            long now = Environment.TickCount64;
            var gw = _gateway;
            bool pull = !fromGateway && !gw.OwnsClock && gw.Running; // WDM: блоки тактирует таймер сервера
            if (pull) gw.BeginBlock(frames);
            var danteIn = fromGateway || pull ? gw.PortIn : null;
            var danteOut = fromGateway || pull ? gw.PortOut : null;

            // ---- Источники ----
            for (int s = 0; s < E; s++)
            {
                var ep = route.Endpoints[s];
                _hasSrc[s] = false;
                if (ep.Dante != null)
                {
                    int p = ep.DanteIndex;
                    if (danteIn == null || p < 0 || p >= danteIn.Length || ep.Dante.In <= 0) continue;
                    var src = _src[s];
                    var din = danteIn[p];
                    float g = DbToLin(ep.Dante.InputGainDb);
                    float thr = DbToLin(ep.Dante.VoxThresholdDb);
                    float peak = 0;
                    for (int i = 0; i < frames; i++)
                    {
                        float v = din[i] * g;
                        float a = Math.Abs(v);
                        if (a > peak) peak = a;
                        src[i] = v;
                    }
                    if (peak > DanteInPeak[p]) DanteInPeak[p] = peak;
                    if (peak > thr) _voxUntil[p] = now + 600;
                    bool open = !ep.Dante.Vox || now < _voxUntil[p];
                    _voxActive[p] = ep.Dante.Vox && open;
                    float gt = open ? 1f : 0f, gc = _voxGate[p];
                    if (gt != gc || gc < 1f)
                    {
                        float step = (gt - gc) / frames;
                        for (int i = 0; i < frames; i++) src[i] *= gc + step * (i + 1);
                    }
                    _voxGate[p] = gt;
                    _hasSrc[s] = gt > 0 || gc > 0;
                }
                else
                {
                    var sess = route.SessionByEp[s];
                    if (sess?.InReader == null) continue;
                    var span = _src[s].AsSpan(0, frames);
                    sess.InReader.Read(span);
                    float peak = 0;
                    for (int i = 0; i < frames; i++) { float a = Math.Abs(span[i]); if (a > peak) peak = a; }
                    if (peak > sess.InPeak) sess.InPeak = peak;
                    _hasSrc[s] = true;
                }
            }

            // ---- Приёмники ----
            for (int r = 0; r < E; r++)
            {
                var ep = route.Endpoints[r];
                Session rs = ep.Role != null ? route.SessionByEp[r] : null;
                bool danteRecv = ep.Dante != null && danteOut != null && ep.DanteIndex < danteOut.Length && ep.Dante.Out > 0;
                if (rs == null && !danteRecv) continue;

                var mix = _mix.AsSpan(0, frames);
                mix.Clear();
                bool any = false;
                int row = r * E;
                for (int s = 0; s < E; s++)
                {
                    float tg = route.Gains[row + s], cg = _cur[row + s];
                    if (!_hasSrc[s]) { _cur[row + s] = 0; continue; }
                    if (tg == 0f && cg == 0f) continue;
                    any = true;
                    var src = _src[s];
                    if (tg == cg) { for (int i = 0; i < frames; i++) mix[i] += src[i] * tg; }
                    else
                    {
                        float step = (tg - cg) / frames;
                        for (int i = 0; i < frames; i++) mix[i] += src[i] * (cg + step * (i + 1));
                    }
                    _cur[row + s] = tg;
                }
                if (any) SoftClip(mix);

                if (danteRecv)
                {
                    var o = danteOut[ep.DanteIndex];
                    float og = DbToLin(ep.Dante.OutputGainDb);
                    float peak = 0;
                    for (int i = 0; i < frames; i++) { float v = any ? mix[i] * og : 0f; o[i] = v; float a = Math.Abs(v); if (a > peak) peak = a; }
                    if (peak > DanteOutPeak[ep.DanteIndex]) DanteOutPeak[ep.DanteIndex] = peak;
                }
                else if (rs != null) PushOut(rs, mix, any);
            }

            // Dante-порты без приёмника (или неактивные) — тишина
            if (danteOut != null)
                for (int p = 0; p < danteOut.Length; p++)
                {
                    bool used = route.Endpoints.Any(e => e.DanteIndex == p && e.Dante.Out > 0);
                    if (!used) Array.Clear(danteOut[p], 0, Math.Min(frames, danteOut[p].Length));
                }
            if (pull) gw.EndBlock(frames);
        }
    }

    private static void SoftClip(Span<float> x)
    {
        for (int i = 0; i < x.Length; i++)
        {
            float a = Math.Abs(x[i]);
            if (a > 0.8f) x[i] = Math.Sign(x[i]) * (0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f));
        }
    }

    private void PushOut(Session s, Span<float> mix, bool any)
    {
        var udp = s.Udp;
        if (udp == null) return;
        if (!any)
        {
            if (s.OutActive && s.OutCount > 0)
            {
                Array.Clear(s.OutAcc, s.OutCount, Net.FrameSamples - s.OutCount);
                s.OutCount = Net.FrameSamples;
                SendOut(s, udp);
            }
            s.OutActive = false;
            s.OutCount = 0;
            return;
        }
        s.OutActive = true;
        int i = 0;
        while (i < mix.Length)
        {
            int n = Math.Min(Net.FrameSamples - s.OutCount, mix.Length - i);
            mix.Slice(i, n).CopyTo(s.OutAcc.AsSpan(s.OutCount));
            s.OutCount += n; i += n;
            if (s.OutCount == Net.FrameSamples) SendOut(s, udp);
        }
    }

    private void SendOut(Session s, IPEndPoint udp)
    {
        Net.WriteHeader(s.OutPacket, Net.PktAudioDown, s.Id, s.OutSeq++);
        Net.FloatToPcm(s.OutAcc, s.OutPacket.AsSpan(Net.HeaderSize));
        s.OutCount = 0;
        try { _udp.SendTo(s.OutPacket, udp); } catch { }
    }

    private static float DbToLin(float db) => MathF.Pow(10f, db / 20f);

    // ===================== Dante-шлюз =====================

    private void RestartGatewayIfNeeded()
    {
        ShowConfig cfg;
        lock (_lock) cfg = _cfg;
        var s = cfg.Server;
        bool want = Running && s.DanteEnabled && cfg.DantePorts.Count > 0 && (s.Role == ServerRole.Primary || (s.DanteOnBackup && Active));
        if (!want)
        {
            if (_gateway.Running) StopGateway();
            DanteStatus = s.DanteEnabled ? (cfg.DantePorts.Count == 0 ? "нет портов" : "ожидание (резерв)") : "выключен";
            Changed?.Invoke();
            return;
        }
        if (_gateway.Running) return;
        try
        {
            // ASIO требует STA-поток, а WASAPI (WDM) — MTA: его объекты используются из потоков захвата и вывода
            Exception err = null;
            var gw = s.DanteApi == DanteApi.Wdm ? _wdmGateway : _asioGateway;
            _gateway = gw;
            var th = new Thread(() => { try { gw.Start(s.AsioDriver, cfg.DantePorts); } catch (Exception ex) { err = ex; } });
            th.SetApartmentState(gw.OwnsClock ? ApartmentState.STA : ApartmentState.MTA);
            th.Start(); th.Join();
            if (err != null) throw err;
            _gatewayClock = gw.OwnsClock;
            DanteStatus = "работает: " + gw.Description;
            Log?.Invoke("Dante-шлюз запущен: " + gw.Description);
        }
        catch (Exception ex)
        {
            _gatewayClock = false;
            DanteStatus = "ошибка: " + ex.Message;
            Log?.Invoke("Dante-шлюз: " + ex.Message);
        }
        RebuildRoute();
        Changed?.Invoke();
    }

    private void StopGateway()
    {
        _gatewayClock = false;
        if (_gateway.Running)
        {
            var gw = _gateway;
            var th = new Thread(() => gw.Stop());
            th.SetApartmentState(gw.OwnsClock ? ApartmentState.STA : ApartmentState.MTA);
            th.Start(); th.Join();
        }
        RebuildRoute();
    }

    public void RestartGateway()
    {
        StopGateway();
        RestartGatewayIfNeeded();
    }

    // ===================== Управление (TCP) =====================

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _tcp.AcceptTcpClientAsync(ct); }
            catch { break; }
            var conn = new ControlConnection(c);
            Session s;
            lock (_lock)
            {
                ushort id = AllocSessionId();
                s = new Session { Id = id, Conn = conn };
                s.InReader = new DriftCompensatedReader(s.InRing, Net.SampleRate, Net.SampleRate, _jitterSamples);
                _sessions[id] = s;
                _sessionById[id] = s;
            }
            conn.Message += m => OnMessage(s, m);
            conn.Closed += () => OnClosed(s);
            conn.StartReading();
        }
    }

    private ushort AllocSessionId()
    {
        for (int i = 0; i < 65535; i++)
        {
            ushort id = _nextSessionId++;
            if (_nextSessionId == 0) _nextSessionId = 1;
            if (id != 0 && !_sessions.ContainsKey(id)) return id;
        }
        throw new InvalidOperationException("Нет свободных сессий");
    }

    private void OnClosed(Session s)
    {
        bool was;
        lock (_lock)
        {
            was = _sessions.Remove(s.Id);
            _sessionById[s.Id] = null;
        }
        if (was && s.LoggedIn) Log?.Invoke($"Отключился: {NameOfRole(s.RoleId)} ({s.ClientName})");
        RebuildRoute();
        Changed?.Invoke();
    }

    private string NameOfRole(string id) { lock (_lock) return _cfg.NameOf(id); }

    private void OnMessage(Session s, JsonNode m)
    {
        s.LastMsgTick = Environment.TickCount64;
        string t = (string)m["t"];
        switch (t)
        {
            case "ping":
                s.Conn.Send(new { t = "pong" });
                break;

            case "hello":
                s.ClientName = (string)m["client"] ?? "";
                s.Hello = true;
                s.Version = (string)m["version"] ?? "";
                if ((int?)m["proto"] != Net.ProtocolVersion)
                {
                    s.Conn.Send(new { t = "error", code = "proto", msg = "Версия протокола не совпадает — обновите программу." });
                    s.Conn.Close();
                    return;
                }
                if (!Active) { SendRedirect(s); return; }
                AutoLogin(s, (string)m["role"]);
                break;

            case "state":
                HandleState(s, m);
                break;

            case "getConfig":
                ShowConfig c;
                lock (_lock) c = _cfg;
                s.Conn.Send(new { t = "config", json = c.ToJson() });
                break;
        }
    }

    /// <summary>Панель ждёт, пока техдиректор назначит ей роль.</summary>
    private void SendWaiting(Session s)
    {
        lock (_lock) s.Conn.Send(new { t = "waiting", show = _cfg.ShowName, server = _cfg.Server.Name });
    }

    /// <summary>
    /// При подключении панель получает закреплённую за ней роль. Если закрепления нет (например, это резервный сервер
    /// или первый запуск после обновления), принимается последняя роль панели, но только если она никому не закреплена и свободна.
    /// </summary>
    private void AutoLogin(Session s, string hint)
    {
        string target = null; bool force = false;
        lock (_lock)
        {
            if (_assign.TryGetValue(s.ClientName, out var a)) target = a;
            else if (!string.IsNullOrEmpty(hint) && !_assign.ContainsValue(hint)) target = hint;
            if (target != null && _cfg.Roles.All(r => r.Id != target)) target = null;
            if (target != null)
            {
                var other = _sessions.Values.FirstOrDefault(x => x.LoggedIn && x.RoleId == target && x != s);
                if (other != null)
                {
                    // Своё же «зависшее» подключение после обрыва — забираем, чужое — ждём назначения.
                    if (string.Equals(other.ClientName, s.ClientName, StringComparison.OrdinalIgnoreCase)) force = true;
                    else target = null;
                }
            }
        }
        if (target == null || DoLogin(s, target, force, false) != null) SendWaiting(s);
    }

    /// <summary>Вход сессии в роль. Возвращает null, "norole" или "busy:имя ПК".</summary>
    private string DoLogin(Session s, string roleId, bool force, bool byMatrix)
    {
        Session old = null;
        string roleName;
        lock (_lock)
        {
            var role = _cfg.Roles.FirstOrDefault(r => r.Id == roleId);
            if (role == null) return "norole";
            roleName = role.Name;
            old = _sessions.Values.FirstOrDefault(x => x.LoggedIn && x.RoleId == roleId && x != s);
            if (old != null && !force) return "busy:" + old.ClientName;
            if (byMatrix || !_assign.ContainsKey(s.ClientName)) SetAssign(s.ClientName, roleId);
            s.RoleId = roleId;
            s.LoggedIn = true;
            s.LastCaller = -1;
            s.PrevHeard.Clear();
            if (byMatrix) s.Conn.Send(new { t = "assigned", msg = $"Техдиректор назначил этому компьютеру роль «{role.Name}»." });
            s.Conn.Send(new { t = "welcome", session = s.Id, udpPort = _cfg.Server.Port });
            SendPanel(s);
        }
        if (old != null)
        {
            bool same = string.Equals(old.ClientName, s.ClientName, StringComparison.OrdinalIgnoreCase);
            lock (_lock) { old.LoggedIn = false; old.RoleId = ""; }
            if (same) old.Conn.Close();
            else
            {
                old.Conn.Send(new { t = "kicked", msg = $"Техдиректор передал роль «{roleName}» другому компьютеру ({s.ClientName}). Ожидайте назначения роли." });
                SendWaiting(old);
            }
        }
        Log?.Invoke((byMatrix ? "Назначена роль: " : "Подключился: ") + $"{roleName} ({s.ClientName}, {s.Conn.Remote?.Address})");
        RebuildRoute();
        Changed?.Invoke();
        return null;
    }

    /// <summary>Сменить роль подключённого компьютера с матрицы. Возвращает текст ошибки или null.</summary>
    public string AssignRole(ushort sessionId, string roleId, bool force)
    {
        Session s;
        lock (_lock) _sessions.TryGetValue(sessionId, out s);
        if (s == null || !s.Hello) return "Компьютер уже отключился.";
        if (s.LoggedIn && s.RoleId == roleId) return null;
        var r = DoLogin(s, roleId, force, true);
        if (r == null) return null;
        if (r == "norole") return "Такой роли нет в профиле шоу (сначала нажмите «Применить»).";
        return r; // busy:имя
    }

    /// <summary>Освободить роль: компьютер остаётся на связи и ждёт нового назначения.</summary>
    public void ReleaseRole(ushort sessionId)
    {
        Session s;
        lock (_lock) _sessions.TryGetValue(sessionId, out s);
        if (s == null || !s.LoggedIn) return;
        string name = NameOfRole(s.RoleId);
        lock (_lock) { s.LoggedIn = false; s.RoleId = ""; SetAssign(s.ClientName, null); }
        s.Conn.Send(new { t = "released", msg = $"Техдиректор снял с этого компьютера роль «{name}». Ожидайте назначения роли." });
        RebuildRoute();
        SendWaiting(s);
        Log?.Invoke($"Роль освобождена: {name} ({s.ClientName})");
        Changed?.Invoke();
    }

    /// <summary>Отправить панель (кнопки) роли. Вызывать под _lock.</summary>
    private void SendPanel(Session s)
    {
        var role = _cfg.Roles.First(r => r.Id == s.RoleId);
        s.Keys = role.Keys.Select(k => new KeyDef { Target = k.Target, ListenDefault = k.ListenDefault }).ToList();
        int n = s.Keys.Count;
        s.Talk = new bool[n];
        s.Listen = s.Keys.Select(k => k.ListenDefault).ToArray();
        s.Vol = Enumerable.Repeat(1f, n).ToArray();
        s.Reply = false; s.ReplyTarget = -1;
        s.PanelRev = _cfg.Revision;
        s.LastStatus = "";
        var keys = new JsonArray();
        foreach (var k in s.Keys)
        {
            var kind = _cfg.KindOf(k.Target);
            keys.Add(new JsonObject
            {
                ["target"] = k.Target, ["name"] = _cfg.NameOf(k.Target), ["kind"] = kind.ToString(), ["listen"] = k.ListenDefault,
            });
        }
        s.Conn.Send(new JsonObject
        {
            ["t"] = "panel", ["rev"] = s.PanelRev, ["role"] = role.Id, ["roleName"] = role.Name, ["show"] = _cfg.ShowName, ["keys"] = keys,
        });
    }

    private void HandleState(Session s, JsonNode m)
    {
        lock (_lock)
        {
            if (!s.LoggedIn || (int?)m["rev"] != s.PanelRev) return;
            var talk = m["talk"]?.AsArray();
            var listen = m["listen"]?.AsArray();
            var vol = m["vol"]?.AsArray();
            int n = s.Keys.Count;
            for (int i = 0; i < n; i++)
            {
                if (talk != null && i < talk.Count) s.Talk[i] = (bool)talk[i];
                if (listen != null && i < listen.Count) s.Listen[i] = (bool)listen[i];
                if (vol != null && i < vol.Count) s.Vol[i] = Math.Clamp((float)vol[i], 0f, 2f);
            }
            bool reply = (bool?)m["reply"] ?? false;
            if (reply && !s.Reply) s.ReplyTarget = s.LastCaller; // цель ответа фиксируется в момент нажатия
            if (!reply) s.ReplyTarget = -1;
            s.Reply = reply;
        }
        RebuildRoute();
    }

    private void SendRedirect(Session s)
    {
        var hint = ActiveServerHint;
        if (!string.IsNullOrEmpty(hint)) s.Conn.Send(new { t = "redirect", host = hint });
        else s.Conn.Send(new { t = "error", code = "standby", msg = "Резервный сервер в ожидании." });
        s.Conn.Close();
    }

    // ===================== Индикация (20 Гц) =====================

    private void StatusTick()
    {
        try
        {
            long now = Environment.TickCount64;
            List<(Session s, JsonObject msg)> outMsgs = new();
            lock (_lock)
            {
                foreach (var s in _sessions.Values.ToArray())
                    if (now - s.LastMsgTick > 8000) { s.Conn.Close(); }

                var t = ComputeTalkers(true, _gateway.Running);
                int E = _eps.Length;
                // кто говорит в каждую конференцию
                var confTalkers = new Dictionary<string, List<int>>();
                for (int x = 0; x < E; x++)
                    foreach (var c in t.Conf[x])
                    {
                        if (!confTalkers.TryGetValue(c, out var l)) confTalkers[c] = l = new List<int>();
                        l.Add(x);
                    }

                foreach (var s in _sessions.Values)
                {
                    if (!s.LoggedIn || !_epIndex.TryGetValue(s.RoleId, out var me)) continue;
                    // кого я сейчас слышу — для «последнего вызвавшего»
                    var heard = new HashSet<int>();
                    for (int x = 0; x < E; x++) if (x != me && GainFor(t, me, x) > 0 || (x != me && t.Direct[x].Contains(me))) heard.Add(x);
                    foreach (var x in heard)
                        if (!s.PrevHeard.Contains(x)) { s.LastCaller = x; s.LastCallerTick = now; }
                    s.PrevHeard = heard;

                    var keys = new JsonArray();
                    foreach (var k in s.Keys)
                    {
                        bool inc = false, online = true;
                        string who = "";
                        switch (_cfg.KindOf(k.Target))
                        {
                            case TargetKind.Role:
                            case TargetKind.Dante:
                                if (_epIndex.TryGetValue(k.Target, out var y))
                                {
                                    inc = t.Direct[y].Contains(me);
                                    online = _eps[y].Role != null ? t.SessionByEp[y] != null : _gateway.Running;
                                }
                                break;
                            case TargetKind.Conference:
                                if (confTalkers.TryGetValue(k.Target, out var l))
                                {
                                    var others = l.Where(x => x != me).ToList();
                                    inc = others.Count > 0;
                                    who = string.Join(", ", others.Take(3).Select(x => _eps[x].Name));
                                }
                                break;
                        }
                        keys.Add(new JsonObject { ["in"] = inc, ["who"] = who, ["on"] = online });
                    }
                    JsonObject last = null;
                    if (s.LastCaller >= 0 && s.LastCaller < E)
                        last = new JsonObject
                        {
                            ["id"] = _eps[s.LastCaller].Id, ["name"] = _eps[s.LastCaller].Name,
                            ["ago"] = now - s.LastCallerTick, ["now"] = heard.Contains(s.LastCaller),
                        };
                    string replyTo = s.Reply && s.ReplyTarget >= 0 && s.ReplyTarget < E ? _eps[s.ReplyTarget].Name : "";
                    var msg = new JsonObject { ["t"] = "status", ["keys"] = keys, ["last"] = last, ["replyTo"] = replyTo };
                    // «ago» меняется постоянно — сравниваем без него, но шлём раз в секунду для обновления
                    var cmp = new JsonObject { ["keys"] = keys.DeepClone(), ["last"] = last == null ? null : (string)last["id"] + (bool)last["now"], ["r"] = replyTo }.ToJsonString();
                    if (cmp != s.LastStatus || now % 1000 < 50)
                    {
                        s.LastStatus = cmp;
                        outMsgs.Add((s, msg));
                    }
                }
            }
            foreach (var (s, msg) in outMsgs) s.Conn.Send(msg);
        }
        catch (Exception ex) { LastError = ex.Message; }
    }

    // ===================== Голос (UDP) =====================

    private void UdpLoop(CancellationToken ct)
    {
        var buf = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        var tmp = new float[Net.FrameSamples];
        while (!ct.IsCancellationRequested)
        {
            int n;
            EndPoint from = any;
            try { n = _udp.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
            catch { break; }
            if (!Net.ReadHeader(buf.AsSpan(0, n), out var type, out var sid, out var seq)) continue;
            var s = _sessionById[sid];
            if (s == null || !s.LoggedIn) continue;
            var ep = (IPEndPoint)from;
            if (s.Conn.Remote != null && !s.Conn.Remote.Address.Equals(ep.Address) && !IPAddress.IsLoopback(ep.Address)) continue;
            if (s.Udp == null || !s.Udp.Equals(ep)) s.Udp = new IPEndPoint(ep.Address, ep.Port);
            if (type != Net.PktAudioUp || n < Net.AudioPacketSize) continue;

            if (s.SeqInit)
            {
                int d = unchecked((int)(seq - s.LastSeq));
                if (d <= 0 && d > -1000) continue;  // дубль или опоздавший пакет
                if (d > 1 && d <= 8)               // потеря — вставляем тишину, чтобы не сбивать время
                {
                    Array.Clear(tmp);
                    for (int i = 0; i < d - 1; i++) s.InRing.Write(tmp);
                }
            }
            s.SeqInit = true;
            s.LastSeq = seq;
            Net.PcmToFloat(buf.AsSpan(Net.HeaderSize, Net.FrameSamples * 2), tmp);
            s.InRing.Write(tmp);
            s.InReader.NoteWriterBlock(Net.FrameSamples);
        }
    }

    // ===================== Поиск и резервирование =====================

    private async Task DiscoveryLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _disc.ReceiveAsync(ct); }
            catch { break; }
            if (Encoding.UTF8.GetString(r.Buffer) != Net.DiscoverRequest) continue;
            ShowConfig c;
            lock (_lock) c = _cfg;
            var reply = new JsonObject
            {
                ["t"] = "server", ["name"] = c.Server.Name, ["show"] = c.ShowName, ["port"] = c.Server.Port,
                ["role"] = c.Server.Role.ToString(), ["active"] = Active, ["version"] = Updater.CurrentVersion.ToString(),
            }.ToJsonString();
            var bytes = Encoding.UTF8.GetBytes(reply);
            try { await _disc.SendAsync(bytes, bytes.Length, r.RemoteEndPoint); } catch { }
        }
    }

    /// <summary>
    /// Резервный сервер: пока основной отвечает — ждёт и копирует с него профиль шоу.
    /// Основной пропал на 3 с — резерв становится активным. Основной вернулся — резерв отправляет клиентов обратно.
    /// </summary>
    private async Task BackupLoop(CancellationToken ct)
    {
        Active = false;
        long lastPrimarySeen = Environment.TickCount64;
        long lastSync = 0;
        ServerInfo primary = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                ShowConfig c;
                lock (_lock) c = _cfg;
                primary = await FindPrimary(c, ct);
                long now = Environment.TickCount64;
                if (primary != null)
                {
                    lastPrimarySeen = now;
                    ActiveServerHint = $"{primary.Address}:{primary.Port}";
                    if (Active)
                    {
                        Log?.Invoke("Основной сервер вернулся — переводим клиентов обратно.");
                        Active = false;
                        Session[] all;
                        lock (_lock) all = _sessions.Values.ToArray();
                        foreach (var s in all) { s.Conn.Send(new { t = "redirect", host = ActiveServerHint }); s.Conn.Close(); }
                        RestartGatewayIfNeeded();
                        Changed?.Invoke();
                    }
                    if (now - lastSync > 10000) { lastSync = now; await SyncConfigFrom(primary); }
                }
                else if (!Active && now - lastPrimarySeen > 3000)
                {
                    Log?.Invoke("Основной сервер не отвечает — резервный сервер принимает клиентов.");
                    Active = true;
                    ActiveServerHint = "";
                    RestartGatewayIfNeeded();
                    Changed?.Invoke();
                }
            }
            catch { }
            try { await Task.Delay(1000, ct); } catch { break; }
        }
    }

    private static async Task<ServerInfo> FindPrimary(ShowConfig c, CancellationToken ct)
    {
        var addr = c.Server.PrimaryAddress?.Trim();
        if (!string.IsNullOrEmpty(addr))
        {
            var (ip, port) = ParseHostPort(addr, c.Server.Port);
            if (ip == null) return null;
            try
            {
                using var conn = await ControlConnection.ConnectAsync(ip, port, 1000);
                return new ServerInfo("", "", ip, port, ServerRole.Primary, true, "");
            }
            catch { return null; }
        }
        var list = await Discovery.FindServersAsync(c.Server.Port, 600, ct);
        return list.FirstOrDefault(s => s.Role == ServerRole.Primary && s.Active);
    }

    private async Task SyncConfigFrom(ServerInfo primary)
    {
        try
        {
            using var conn = await ControlConnection.ConnectAsync(primary.Address, primary.Port, 1500);
            var tcs = new TaskCompletionSource<string>();
            conn.Message += m => { if ((string)m["t"] == "config") tcs.TrySetResult((string)m["json"]); };
            conn.StartReading();
            conn.Send(new { t = "getConfig" });
            var done = await Task.WhenAny(tcs.Task, Task.Delay(3000));
            if (done != tcs.Task) return;
            var remote = ShowConfig.FromJson(tcs.Task.Result);
            ShowConfig mine;
            lock (_lock) mine = _cfg;
            remote.Server = mine.Server; // свои сетевые настройки резерв оставляет
            remote.Revision = mine.Revision;
            if (remote.ToJson() == mine.ToJson()) return;
            Log?.Invoke("Профиль шоу обновлён с основного сервера.");
            ApplyConfig(remote);
        }
        catch { }
    }

    public static (IPAddress ip, int port) ParseHostPort(string s, int defPort)
    {
        s = s.Trim();
        int port = defPort;
        int colon = s.LastIndexOf(':');
        if (colon > 0 && int.TryParse(s[(colon + 1)..], out var p)) { port = p; s = s[..colon]; }
        if (IPAddress.TryParse(s, out var ip)) return (ip, port);
        try
        {
            var a = Dns.GetHostAddresses(s).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            return (a, port);
        }
        catch { return (null, port); }
    }

    // ===================== Для интерфейса матрицы =====================

    public sealed record OnlineInfo(ushort SessionId, string RoleId, string Role, string Client, string Address, string Version, string TalkingTo, float Level);

    public List<OnlineInfo> GetOnline()
    {
        var list = new List<OnlineInfo>();
        lock (_lock)
        {
            foreach (var s in _sessions.Values.Where(x => x.Hello)
                         .OrderBy(x => x.LoggedIn ? _cfg.Roles.FindIndex(r => r.Id == x.RoleId) : int.MaxValue).ThenBy(x => x.ClientName))
            {
                var talking = new List<string>();
                float lvl = 0;
                if (s.LoggedIn)
                {
                    for (int k = 0; k < s.Keys.Count && k < s.Talk.Length; k++) if (s.Talk[k]) talking.Add(_cfg.NameOf(s.Keys[k].Target));
                    if (s.Reply && s.ReplyTarget >= 0 && s.ReplyTarget < _eps.Length) talking.Add("↩ " + _eps[s.ReplyTarget].Name);
                    lvl = s.InPeak; s.InPeak = 0;
                }
                list.Add(new OnlineInfo(s.Id, s.LoggedIn ? s.RoleId : "", s.LoggedIn ? _cfg.NameOf(s.RoleId) : "— ждёт назначения роли —",
                    s.ClientName, s.Conn.Remote?.Address?.ToString() ?? "", s.Version, string.Join(", ", talking), lvl));
            }
        }
        return list;
    }

    public int OnlineCount { get { lock (_lock) return _sessions.Values.Count(x => x.LoggedIn); } }

    public bool GatewayRunning => _gateway.Running;
}
