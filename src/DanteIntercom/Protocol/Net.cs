using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DanteIntercom.Protocol;

/// <summary>
/// Сетевой протокол Dante Intercom (одна подсеть).
///  • TCP {port}      — управление: JSON по строкам (вход, панель, кнопки, индикация).
///  • UDP {port}      — голос: PCM 16 бит, 48 кГц, моно, кадры по 5 мс (240 сэмплов).
///  • UDP {port}+1    — поиск сервера: клиент рассылает broadcast, матрица отвечает unicast.
/// </summary>
public static class Net
{
    public const int DefaultPort = 7300;
    public const int ProtocolVersion = 1;
    public const int SampleRate = 48000;
    public const int FrameSamples = 240; // 5 мс
    public const int HeaderSize = 12;
    public const int AudioPacketSize = HeaderSize + FrameSamples * 2;
    public const ushort Magic = 0x4944; // "DI"

    public const byte PktAudioUp = 1;   // клиент → матрица: голос микрофона
    public const byte PktAudioDown = 2; // матрица → клиент: персональный микс
    public const byte PktHello = 3;     // клиент → матрица: «я здесь» (сообщает UDP-адрес)

    public const string DiscoverRequest = "DANTE-INTERCOM-DISCOVER";

    public static int DiscoveryPort(int port) => port + 1;

    // ---------- Голосовые пакеты ----------
    // [0..1] magic, [2] version, [3] type, [4..5] session, [6..7] reserved, [8..11] seq, далее PCM int16 LE

    public static void WriteHeader(Span<byte> b, byte type, ushort session, uint seq)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(b, Magic);
        b[2] = ProtocolVersion;
        b[3] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(4), session);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(6), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(8), seq);
    }

    public static bool ReadHeader(ReadOnlySpan<byte> b, out byte type, out ushort session, out uint seq)
    {
        type = 0; session = 0; seq = 0;
        if (b.Length < HeaderSize) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(b) != Magic || b[2] != ProtocolVersion) return false;
        type = b[3];
        session = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(4));
        seq = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(8));
        return true;
    }

    public static void FloatToPcm(ReadOnlySpan<float> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i++)
        {
            float v = Math.Clamp(src[i], -1f, 1f);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2), (short)(v * 32767f));
        }
    }

    public static void PcmToFloat(ReadOnlySpan<byte> src, Span<float> dst)
    {
        int n = Math.Min(dst.Length, src.Length / 2);
        for (int i = 0; i < n; i++)
            dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2)) / 32768f;
    }

    /// <summary>Широковещательные адреса всех активных IPv4-интерфейсов (+ 255.255.255.255).</summary>
    public static List<IPAddress> BroadcastAddresses()
    {
        var list = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    var a = new IPAddress(bc);
                    if (!list.Contains(a)) list.Add(a);
                }
            }
        }
        catch { }
        list.Add(IPAddress.Loopback);
        return list;
    }

    public static string LocalAddresses()
    {
        try
        {
            return string.Join(", ", NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()));
        }
        catch { return ""; }
    }
}

/// <summary>Ответ матрицы на поиск.</summary>
public sealed record ServerInfo(string Name, string Show, IPAddress Address, int Port, ServerRole Role, bool Active, string Version)
{
    public override string ToString() => $"{Name} ({Address}:{Port}, {(Role == ServerRole.Primary ? "основной" : "резервный")}{(Active ? "" : ", ожидание")})";
}

public static class Discovery
{
    /// <summary>Рассылает запрос поиска и собирает ответы матриц в течение timeout.</summary>
    public static async Task<List<ServerInfo>> FindServersAsync(int port, int timeoutMs = 700, CancellationToken ct = default)
    {
        var result = new List<ServerInfo>();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        var req = Encoding.UTF8.GetBytes(Net.DiscoverRequest);
        foreach (var bc in Net.BroadcastAddresses())
        {
            try { await udp.SendAsync(req, req.Length, new IPEndPoint(bc, Net.DiscoveryPort(port))); } catch { }
        }
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) break;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(left);
            try
            {
                var r = await udp.ReceiveAsync(cts.Token);
                var info = Parse(r.Buffer, r.RemoteEndPoint.Address);
                if (info != null && !result.Any(x => x.Address.Equals(info.Address) && x.Port == info.Port)) result.Add(info);
            }
            catch (OperationCanceledException) { break; }
            catch { break; }
        }
        // localhost и адрес интерфейса — один и тот же сервер; оставляем не-loopback
        if (result.Count > 1) result.RemoveAll(s => IPAddress.IsLoopback(s.Address) && result.Any(o => !IPAddress.IsLoopback(o.Address) && o.Name == s.Name && o.Port == s.Port));
        return result;
    }

    public static ServerInfo Parse(byte[] data, IPAddress from)
    {
        try
        {
            var n = JsonNode.Parse(Encoding.UTF8.GetString(data));
            if ((string)n["t"] != "server") return null;
            return new ServerInfo((string)n["name"], (string)n["show"], from, (int)n["port"],
                (string)n["role"] == "Backup" ? ServerRole.Backup : ServerRole.Primary,
                (bool)n["active"], (string)n["version"]);
        }
        catch { return null; }
    }

    /// <summary>Выбор сервера: активный основной, иначе активный резервный.</summary>
    public static ServerInfo PickBest(IEnumerable<ServerInfo> servers) =>
        servers.Where(s => s.Active).OrderBy(s => s.Role == ServerRole.Primary ? 0 : 1).FirstOrDefault();
}

/// <summary>TCP-соединение управления: JSON-сообщения, по одному на строку.</summary>
public sealed class ControlConnection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly object _writeLock = new();
    private volatile bool _closed;

    public IPEndPoint Remote { get; }
    public event Action<JsonNode> Message;
    public event Action Closed;

    public ControlConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        _reader = new StreamReader(_stream, new UTF8Encoding(false));
        Remote = tcp.Client.RemoteEndPoint as IPEndPoint;
    }

    public static async Task<ControlConnection> ConnectAsync(IPAddress addr, int port, int timeoutMs = 2000)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await tcp.ConnectAsync(addr, port, cts.Token); }
        catch { tcp.Dispose(); throw; }
        return new ControlConnection(tcp);
    }

    public void StartReading()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_closed)
                {
                    var line = await _reader.ReadLineAsync();
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    JsonNode n;
                    try { n = JsonNode.Parse(line); } catch { continue; }
                    if (n != null) Message?.Invoke(n);
                }
            }
            catch { }
            Close();
        });
    }

    public bool Send(object msg)
    {
        if (_closed) return false;
        try
        {
            var bytes = msg is JsonNode jn ? Encoding.UTF8.GetBytes(jn.ToJsonString()) : JsonSerializer.SerializeToUtf8Bytes(msg);
            lock (_writeLock)
            {
                _stream.Write(bytes, 0, bytes.Length);
                _stream.WriteByte((byte)'\n');
                _stream.Flush();
            }
            return true;
        }
        catch
        {
            Close();
            return false;
        }
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try { _tcp.Close(); } catch { }
        Closed?.Invoke();
    }

    public void Dispose() => Close();
}
