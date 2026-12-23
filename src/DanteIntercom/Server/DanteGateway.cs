using System.Runtime.InteropServices;
using DanteIntercom.Protocol;
using NAudio.Wave;

namespace DanteIntercom.Server;

/// <summary>Общий вид шлюза: ASIO (драйвер сам тактирует микшер) или WDM (тактирует таймер сервера).</summary>
public interface IDanteGateway : IDisposable
{
    float[][] PortIn { get; }
    float[][] PortOut { get; }
    /// <summary>true — шлюз сам вызывает Block на каждый буфер; false — сервер вызывает BeginBlock/EndBlock.</summary>
    bool OwnsClock { get; }
    Action<int> Block { get; set; }
    event Action<string> Fault;
    bool Running { get; }
    string Description { get; }
    void Start(string driver, IReadOnlyList<DantePortDef> ports);
    void BeginBlock(int frames);
    void EndBlock(int frames);
    void Stop();
}

/// <summary>
/// Dante-шлюз сервера: до 16 портов через ASIO-драйвер Dante Virtual Soundcard.
/// Цикл ASIO является главными часами сервера, пока шлюз работает (звук синхронен сети Dante).
/// </summary>
public sealed class DanteGateway : IDanteGateway
{
    private AsioOut _asio;
    private int _inOffset, _inCount, _outOffset, _outCount;
    private int[] _portIn = Array.Empty<int>(), _portOut = Array.Empty<int>();
    private float[] _inter = Array.Empty<float>();
    public float[][] PortIn { get; private set; } = Array.Empty<float[]>();
    public float[][] PortOut { get; private set; } = Array.Empty<float[]>();

    /// <summary>Вызывается в потоке драйвера на каждый буфер: (кадров). Должен заполнить PortOut.</summary>
    public Action<int> Block { get; set; }
    public bool OwnsClock => true;
    public string Description => $"ASIO, {DriverName}, буфер {BufferSize}";
    public void BeginBlock(int frames) { }
    public void EndBlock(int frames) { }
    public event Action<string> Fault;

    public bool Running { get; private set; }
    public string DriverName { get; private set; } = "";
    public int BufferSize { get; private set; }

    public void Start(string preferredDriver, IReadOnlyList<DantePortDef> ports)
    {
        Stop();
        var driver = Audio.AudioEngine.PickDanteDriver(preferredDriver);
        if (string.IsNullOrEmpty(driver))
            throw new InvalidOperationException("ASIO-драйвер Dante Virtual Soundcard не найден. Запустите DVS в режиме ASIO или выберите подключение WDM.");

        int n = ports.Count;
        _portIn = ports.Select(p => p.In).ToArray();
        _portOut = ports.Select(p => p.Out).ToArray();
        var ins = _portIn.Where(c => c > 0).ToList();
        var outs = _portOut.Where(c => c > 0).ToList();
        _inOffset = ins.Count > 0 ? ins.Min() - 1 : 0;
        _inCount = ins.Count > 0 ? ins.Max() - _inOffset : 1;
        _outOffset = outs.Count > 0 ? outs.Min() - 1 : 0;
        _outCount = outs.Count > 0 ? outs.Max() - _outOffset : 1;

        try { _asio = new AsioOut(driver); }
        catch (Exception ex) { throw new InvalidOperationException($"Не удалось открыть «{driver}»: {ex.Message}", ex); }
        DriverName = driver;

        if (_asio.DriverInputChannelCount < _inOffset + _inCount || _asio.DriverOutputChannelCount < _outOffset + _outCount)
        {
            var msg = $"В DVS {_asio.DriverInputChannelCount}×{_asio.DriverOutputChannelCount} каналов, а порты используют каналы до " +
                      $"{_inOffset + _inCount} (вх) / {_outOffset + _outCount} (вых). Увеличьте число каналов DVS.";
            Stop();
            throw new InvalidOperationException(msg);
        }
        if (!_asio.IsSampleRateSupported(Net.SampleRate))
        {
            Stop();
            throw new InvalidOperationException("DVS должен работать на 48 кГц.");
        }

        PortIn = Enumerable.Range(0, n).Select(_ => new float[4096]).ToArray();
        PortOut = Enumerable.Range(0, n).Select(_ => new float[4096]).ToArray();

        _asio.AutoStop = false;
        _asio.InputChannelOffset = _inOffset;
        _asio.ChannelOffset = _outOffset;
        _asio.InitRecordAndPlayback(new OutProvider(this, _outCount), _inCount, Net.SampleRate);
        BufferSize = _asio.FramesPerBuffer;
        _asio.AudioAvailable += OnAudio;
        _asio.PlaybackStopped += (_, e) => { if (e.Exception != null) Fault?.Invoke("ASIO: " + e.Exception.Message); };
        _asio.DriverResetRequest += (_, _) => Fault?.Invoke("DVS запросил перезапуск драйвера.");
        _asio.Play();
        Running = true;
    }

    private void OnAudio(object sender, AsioAudioAvailableEventArgs e)
    {
        int frames = e.SamplesPerBuffer;
        if (_inter.Length < frames * _inCount) _inter = new float[frames * _inCount];
        e.GetAsInterleavedSamples(_inter);
        for (int p = 0; p < _portIn.Length; p++)
        {
            var dst = PortIn[p];
            if (dst.Length < frames) PortIn[p] = dst = new float[frames * 2];
            if (PortOut[p].Length < frames) PortOut[p] = new float[frames * 2];
            int ch = _portIn[p] - 1 - _inOffset;
            if (_portIn[p] <= 0 || ch < 0 || ch >= _inCount) { Array.Clear(dst, 0, frames); continue; }
            for (int i = 0; i < frames; i++) dst[i] = _inter[i * _inCount + ch];
        }
        try { Block?.Invoke(frames); }
        catch { foreach (var o in PortOut) Array.Clear(o); }
    }

    private void FillOut(Span<float> inter)
    {
        int frames = inter.Length / _outCount;
        inter.Clear();
        for (int p = 0; p < _portOut.Length; p++)
        {
            int ch = _portOut[p] - 1 - _outOffset;
            if (_portOut[p] <= 0 || ch < 0 || ch >= _outCount) continue;
            var src = PortOut[p];
            int n = Math.Min(frames, src.Length);
            for (int i = 0; i < n; i++) inter[i * _outCount + ch] += Math.Clamp(src[i], -1f, 1f);
        }
    }

    public void Stop()
    {
        Running = false;
        try { _asio?.Stop(); } catch { }
        try { _asio?.Dispose(); } catch { }
        _asio = null;
    }

    public void Dispose() => Stop();

    private sealed class OutProvider : IWaveProvider
    {
        private readonly DanteGateway _g;
        public WaveFormat WaveFormat { get; }
        public OutProvider(DanteGateway g, int ch) { _g = g; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Net.SampleRate, ch); }
        public int Read(byte[] buffer, int offset, int count)
        {
            var span = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
            try { _g.FillOut(span); } catch { span.Clear(); }
            return count;
        }
    }
}
