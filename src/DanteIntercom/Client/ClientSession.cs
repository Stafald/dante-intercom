using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using DanteIntercom.Protocol;

namespace DanteIntercom.Client;

public sealed record RoleInfo(string Id, string Name, bool Busy, string By)
{
    public override string ToString() => Busy ? $"{Name}   (занято: {By})" : Name;
}

public sealed class PanelKey
{
    public string Target = "";
    public string Name = "";
    public TargetKind Kind;
    public bool ListenDefault;
}

public sealed class PanelInfo
{
    public int Rev;
    public string RoleId = "", RoleName = "", Show = "";
    public List<PanelKey> Keys = new();
}

public sealed class KeyStatus
{
    public bool In;
    public string Who = "";
    public bool Online = true;
}

public sealed class StatusInfo
{
    public KeyStatus[] Keys = Array.Empty<KeyStatus>();
    public string LastId, LastName;
    public long Ago;
    public bool LastNow;
    public string ReplyTo = "";
}

/// <summary>Подключение панели к матрице: поиск, вход в роль, обмен состоянием и голосом, переподключение.</summary>
public sealed class ClientSession : IDisposable
{
    public event Action<string> StateText;
    public event Action<List<RoleInfo>, string> Roles;
    public event Action<PanelInfo> Panel;
    public event Action<StatusInfo> Status;
    public event Action<string, string, JsonNode> Error;
    public event Action<string> Kicked;
    /// <summary>Сообщение от матрицы (роль назначена / освобождена техдиректором).</summary>
    public event Action<string> Notice;
    public event Action<bool> ConnectedChanged;
    public event Action<uint, byte[], int> AudioReceived;

    private readonly string _clientName;
    private readonly int _port;
    private string _manual;
    private volatile string _autoRole;
    private string _redirect;
    private CancellationTokenSource _cts;
    private volatile ControlConnection _conn;
    private Socket _udp;
    private volatile IPEndPoint _udpServer;
    private volatile ushort _session;
    private uint _txSeq;
    private readonly byte[] _txPacket = new byte[Net.AudioPacketSize];
    private readonly byte[] _helloPacket = new byte[Net.HeaderSize];
    private readonly object _txLock = new();

    public bool Connected => _conn != null;
    public bool LoggedIn => _session != 0;
    public string ServerText { get; private set; } = "";

    public ClientSession(string clientName, string manualAddress, int port, string autoRole)
    {
        _clientName = clientName;
        _manual = manualAddress?.Trim() ?? "";
        _port = port;
        _autoRole = autoRole;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => Loop(ct));
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _conn?.Close();
        try { _udp?.Close(); } catch { }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IPAddress addr = null; int port = _port; string name = "";
            try
            {
                if (!string.IsNullOrEmpty(_redirect))
                {
                    (addr, port) = Server.MatrixServer.ParseHostPort(_redirect, _port);
                    name = _redirect;
                    _redirect = null;
                }
                else if (!string.IsNullOrEmpty(_manual))
                {
                    StateText?.Invoke($"Подключение к {_manual}…");
                    (addr, port) = Server.MatrixServer.ParseHostPort(_manual, _port);
                    name = _manual;
                }
                else
                {
                    StateText?.Invoke("Поиск матрицы в сети…");
                    var list = await Discovery.FindServersAsync(_port, 800, ct);
                    var best = Discovery.PickBest(list);
                    if (best != null) { addr = best.Address; port = best.Port; name = $"{best.Name} ({best.Address})"; }
                }
            }
            catch { }

            if (addr == null)
            {
                StateText?.Invoke(string.IsNullOrEmpty(_manual) ? "Матрица не найдена. Повторный поиск…" : $"Нет связи с {_manual}. Повтор…");
                try { await Task.Delay(1500, ct); } catch { break; }
                continue;
            }

            try { await RunConnection(addr, port, name, ct); }
            catch { }
            _session = 0;
            _udpServer = null;
            if (_conn != null) { _conn = null; }
            ConnectedChanged?.Invoke(false);
            if (ct.IsCancellationRequested) break;
            StateText?.Invoke("Связь с матрицей потеряна. Переподключение…");
            try { await Task.Delay(700, ct); } catch { break; }
        }
    }

    private async Task RunConnection(IPAddress addr, int port, string name, CancellationToken ct)
    {
        StateText?.Invoke($"Подключение к {name}…");
        var conn = await ControlConnection.ConnectAsync(addr, port, 2000);
        var closed = new TaskCompletionSource();
        long lastMsg = Environment.TickCount64;
        conn.Closed += () => closed.TrySetResult();
        conn.Message += m => { lastMsg = Environment.TickCount64; OnMessage(conn, addr, m); };

        _udp?.Close();
        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _udp.Bind(new IPEndPoint(IPAddress.Any, 0));
        try { _udp.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }
        var udp = _udp;
        new Thread(() => RxLoop(udp)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "panel-udp" }.Start();

        _conn = conn;
        ServerText = name;
        conn.StartReading();
        conn.Send(new { t = "hello", proto = Net.ProtocolVersion, client = _clientName, version = Updater.CurrentVersion.ToString() });
        ConnectedChanged?.Invoke(true);

        while (!closed.Task.IsCompleted && !ct.IsCancellationRequested)
        {
            await Task.WhenAny(closed.Task, Task.Delay(1000, ct));
            if (closed.Task.IsCompleted) break;
            conn.Send(new { t = "ping" });
            SendHello();
            if (Environment.TickCount64 - lastMsg > 6000) { conn.Close(); break; }
        }
        conn.Close();
        try { udp.Close(); } catch { }
    }

    private void OnMessage(ControlConnection conn, IPAddress addr, JsonNode m)
    {
        switch ((string)m["t"])
        {
            case "roles":
                {
                    var roles = m["roles"].AsArray().Select(r => new RoleInfo((string)r["id"], (string)r["name"], (bool)r["busy"], (string)r["by"])).ToList();
                    var show = (string)m["show"] ?? "";
                    var auto = _autoRole;
                    var mine = roles.FirstOrDefault(r => r.Id == auto);
                    if (mine != null && (!mine.Busy || mine.By == _clientName))
                        conn.Send(new { t = "login", role = auto, force = mine.Busy });
                    else
                        Roles?.Invoke(roles, show);
                    break;
                }
            case "welcome":
                _session = (ushort)(int)m["session"];
                _udpServer = new IPEndPoint(addr, (int)m["udpPort"]);
                SendHello();
                break;
            case "panel":
                {
                    var p = new PanelInfo
                    {
                        Rev = (int)m["rev"], RoleId = (string)m["role"], RoleName = (string)m["roleName"], Show = (string)m["show"],
                        Keys = m["keys"].AsArray().Select(k => new PanelKey
                        {
                            Target = (string)k["target"], Name = (string)k["name"],
                            Kind = Enum.TryParse<TargetKind>((string)k["kind"], out var kk) ? kk : TargetKind.None,
                            ListenDefault = (bool)k["listen"],
                        }).ToList(),
                    };
                    _autoRole = p.RoleId;
                    StateText?.Invoke($"На связи: {ServerText}");
                    Panel?.Invoke(p);
                    break;
                }
            case "status":
                {
                    var st = new StatusInfo
                    {
                        Keys = m["keys"].AsArray().Select(k => new KeyStatus { In = (bool)k["in"], Who = (string)k["who"] ?? "", Online = (bool)k["on"] }).ToArray(),
                        ReplyTo = (string)m["replyTo"] ?? "",
                    };
                    var last = m["last"];
                    if (last != null)
                    {
                        st.LastId = (string)last["id"]; st.LastName = (string)last["name"];
                        st.Ago = (long)last["ago"]; st.LastNow = (bool)last["now"];
                    }
                    Status?.Invoke(st);
                    break;
                }
            case "redirect":
                _redirect = (string)m["host"];
                conn.Close();
                break;
            case "assigned":
                Notice?.Invoke((string)m["msg"]);
                break;
            case "released":
                _autoRole = null;
                _session = 0;
                Notice?.Invoke((string)m["msg"]);
                break;
            case "kicked":
                _autoRole = null;
                Kicked?.Invoke((string)m["msg"]);
                break;
            case "error":
                Error?.Invoke((string)m["code"], (string)m["msg"], m);
                break;
        }
    }

    public void Login(string roleId, bool force)
    {
        _autoRole = roleId;
        _conn?.Send(new { t = "login", role = roleId, force });
    }

    public void ChangeRole()
    {
        _autoRole = null;
        _session = 0;
        _conn?.Send(new { t = "logout" });
    }

    public void SendState(int rev, bool[] talk, bool[] listen, float[] vol, bool reply)
    {
        _conn?.Send(new { t = "state", rev, talk, listen, vol, reply });
    }

    private void SendHello()
    {
        var ep = _udpServer; var s = _session;
        if (ep == null || s == 0) return;
        Net.WriteHeader(_helloPacket, Net.PktHello, s, 0);
        try { _udp?.SendTo(_helloPacket, ep); } catch { }
    }

    /// <summary>Отправить кадр микрофона (вызывается из потока захвата, только во время разговора).</summary>
    public void SendAudio(float[] frame)
    {
        var ep = _udpServer; var s = _session;
        if (ep == null || s == 0) return;
        lock (_txLock)
        {
            Net.WriteHeader(_txPacket, Net.PktAudioUp, s, _txSeq++);
            Net.FloatToPcm(frame, _txPacket.AsSpan(Net.HeaderSize));
            try { _udp?.SendTo(_txPacket, ep); } catch { }
        }
    }

    private void RxLoop(Socket udp)
    {
        var buf = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            int n;
            EndPoint from = any;
            try { n = udp.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (udp.SafeHandle.IsClosed) break; continue; }
            catch { break; }
            if (!Net.ReadHeader(buf.AsSpan(0, n), out var type, out var sid, out var seq)) continue;
            if (type != Net.PktAudioDown || sid != _session || n < Net.AudioPacketSize) continue;
            AudioReceived?.Invoke(seq, buf, n);
        }
    }
}
