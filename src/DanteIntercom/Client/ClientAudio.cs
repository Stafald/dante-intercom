using System.Runtime.InteropServices;
using DanteIntercom.Audio;
using DanteIntercom.Protocol;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DanteIntercom.Client;

/// <summary>Потоковый линейный ресемплер (push): частота устройства → 48 кГц сети.</summary>
public sealed class StreamResampler
{
    private readonly double _step;
    private double _pos;
    private float _prev;
    private bool _first = true;

    public StreamResampler(int inRate, int outRate) { _step = (double)inRate / outRate; }

    public void Process(ReadOnlySpan<float> input, List<float> output)
    {
        if (Math.Abs(_step - 1.0) < 1e-9) { foreach (var v in input) output.Add(v); return; }
        foreach (var x in input)
        {
            if (_first) { _prev = x; _first = false; _pos = 0; }
            // выдаём все выходные отсчёты, попадающие между _prev (t=0) и x (t=1)
            while (_pos < 1.0)
            {
                output.Add((float)(_prev + (x - _prev) * _pos));
                _pos += _step;
            }
            _pos -= 1.0;
            _prev = x;
        }
    }
}

/// <summary>Звук панели: микрофон (WASAPI) → кадры 5 мс для сети; сеть → джиттер-буфер → наушники (WASAPI).</summary>
public sealed class ClientAudio : IDisposable
{
    private WasapiCapture _mic;
    private WasapiOut _hp;
    private WaveFormat _micFormat;
    private StreamResampler _micResampler;
    private readonly List<float> _resampled = new(4096);
    private readonly float[] _frame = new float[Net.FrameSamples];
    private int _frameFill;
    private float[] _capMono = Array.Empty<float>();

    private FloatRing _rxRing;
    private DriftCompensatedReader _rxReader;
    private uint _rxLastSeq;
    private bool _rxSeqInit;
    private readonly float[] _rxTmp = new float[Net.FrameSamples];
    private readonly object _rxLock = new();

    public volatile float MicGain = 1f;
    public volatile float MasterVolume = 1f;
    private float _micPeak, _outPeak;

    /// <summary>Готов кадр микрофона 5 мс / 48 кГц (вызывается в потоке захвата).</summary>
    public event Action<float[]> FrameReady;
    public event Action<string> Fault;

    public bool Running { get; private set; }
    public string MicDescription { get; private set; } = "";
    public string HeadphonesDescription { get; private set; } = "";

    public static List<DeviceInfo> GetDevices(DataFlow flow) => AudioEngine.GetDevices(flow);

    private static MMDevice Resolve(MMDeviceEnumerator en, DataFlow flow, string id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            try { var d = en.GetDevice(id); if (d.State == DeviceState.Active) return d; } catch { }
        }
        try { return en.GetDefaultAudioEndpoint(flow, Role.Communications); }
        catch { return en.GetDefaultAudioEndpoint(flow, Role.Console); }
    }

    public void Start(string micId, string hpId, int bufferMs)
    {
        Stop();
        try
        {
            using var en = new MMDeviceEnumerator();
            var micDev = Resolve(en, DataFlow.Capture, micId) ?? throw new InvalidOperationException("Микрофон не найден.");
            _mic = new WasapiCapture(micDev, true, 10);
            _micFormat = _mic.WaveFormat is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : _mic.WaveFormat;
            _micResampler = new StreamResampler(_micFormat.SampleRate, Net.SampleRate);
            MicDescription = micDev.FriendlyName;
            _mic.DataAvailable += OnMic;
            _mic.RecordingStopped += (_, e) => { if (e.Exception != null) Fault?.Invoke("Микрофон: " + e.Exception.Message); };

            var hpDev = Resolve(en, DataFlow.Render, hpId) ?? throw new InvalidOperationException("Наушники не найдены.");
            var mix = hpDev.AudioClient.MixFormat;
            HeadphonesDescription = hpDev.FriendlyName;
            lock (_rxLock)
            {
                _rxRing = new FloatRing(Net.SampleRate * 2);
                _rxReader = new DriftCompensatedReader(_rxRing, Net.SampleRate, mix.SampleRate, bufferMs * Net.SampleRate / 1000);
                _rxSeqInit = false;
            }
            _hp = new WasapiOut(hpDev, AudioClientShareMode.Shared, true, 20);
            _hp.Init(new HpProvider(this, mix.SampleRate, Math.Max(1, mix.Channels)));
            _hp.PlaybackStopped += (_, e) => { if (e.Exception != null) Fault?.Invoke("Наушники: " + e.Exception.Message); };

            _mic.StartRecording();
            _hp.Play();
            Running = true;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        Running = false;
        try { _mic?.StopRecording(); } catch { }
        try { _mic?.Dispose(); } catch { }
        _mic = null;
        try { _hp?.Stop(); } catch { }
        try { _hp?.Dispose(); } catch { }
        _hp = null;
    }

    public void Dispose() => Stop();

    public float TakeMicPeak() => Interlocked.Exchange(ref _micPeak, 0f);
    public float TakeOutPeak() => Interlocked.Exchange(ref _outPeak, 0f);

    private void OnMic(object sender, WaveInEventArgs e)
    {
        var f = _micFormat;
        int ch = f.Channels, bps = f.BitsPerSample / 8;
        int frames = e.BytesRecorded / (bps * ch);
        if (frames <= 0) return;
        if (_capMono.Length < frames) _capMono = new float[frames * 2];
        var src = e.Buffer.AsSpan(0, e.BytesRecorded);
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat;
        float g = MicGain, peak = 0, inv = 1f / ch;
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++)
            {
                int o = (i * ch + c) * bps;
                float v;
                if (isFloat && bps == 4) v = MemoryMarshal.Read<float>(src.Slice(o, 4));
                else if (bps == 2) v = MemoryMarshal.Read<short>(src.Slice(o, 2)) / 32768f;
                else if (bps == 3) v = ((src[o] << 8 | src[o + 1] << 16 | src[o + 2] << 24) >> 8) / 8388608f;
                else if (bps == 4) v = MemoryMarshal.Read<int>(src.Slice(o, 4)) / 2147483648f;
                else v = 0;
                sum += v;
            }
            float m = sum * inv * g;
            _capMono[i] = m;
            float a = Math.Abs(m);
            if (a > peak) peak = a;
        }
        if (peak > _micPeak) _micPeak = peak;

        _resampled.Clear();
        _micResampler.Process(_capMono.AsSpan(0, frames), _resampled);
        foreach (var v in _resampled)
        {
            _frame[_frameFill++] = v;
            if (_frameFill == Net.FrameSamples)
            {
                _frameFill = 0;
                FrameReady?.Invoke(_frame);
            }
        }
    }

    /// <summary>Пакет микса от матрицы (вызывается из сетевого потока).</summary>
    public void OnRxPacket(uint seq, ReadOnlySpan<byte> pcm)
    {
        lock (_rxLock)
        {
            if (_rxRing == null) return;
            if (_rxSeqInit)
            {
                int d = unchecked((int)(seq - _rxLastSeq));
                if (d <= 0 && d > -1000) return;
                if (d > 1 && d <= 8)
                {
                    Array.Clear(_rxTmp);
                    for (int i = 0; i < d - 1; i++) _rxRing.Write(_rxTmp);
                }
            }
            _rxSeqInit = true;
            _rxLastSeq = seq;
            Net.PcmToFloat(pcm, _rxTmp);
            _rxRing.Write(_rxTmp);
            _rxReader.NoteWriterBlock(Net.FrameSamples);
        }
    }

    private void FillHp(Span<float> mono)
    {
        var r = _rxReader;
        if (r == null) { mono.Clear(); return; }
        r.Read(mono);
        float g = MasterVolume, peak = 0;
        for (int i = 0; i < mono.Length; i++)
        {
            float v = mono[i] * g;
            float a = Math.Abs(v);
            if (a > 0.95f) v = Math.Sign(v) * (0.95f + 0.05f * MathF.Tanh((a - 0.95f) / 0.05f));
            mono[i] = v;
            if (a > peak) peak = a;
        }
        if (peak > _outPeak) _outPeak = peak;
    }

    private sealed class HpProvider : ISampleProvider
    {
        private readonly ClientAudio _a;
        private readonly int _ch;
        private float[] _mono = Array.Empty<float>();
        public WaveFormat WaveFormat { get; }
        public HpProvider(ClientAudio a, int rate, int ch) { _a = a; _ch = ch; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, ch); }
        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _ch;
            if (_mono.Length < frames) _mono = new float[frames];
            var m = _mono.AsSpan(0, frames);
            try { _a.FillHp(m); } catch { m.Clear(); }
            for (int i = 0; i < frames; i++)
            {
                int b = offset + i * _ch;
                for (int c = 0; c < _ch; c++) buffer[b + c] = m[i];
            }
            for (int i = frames * _ch; i < count; i++) buffer[offset + i] = 0;
            return count;
        }
    }
}
