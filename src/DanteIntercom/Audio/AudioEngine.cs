using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DanteIntercom.Audio;

public sealed record DeviceInfo(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Звуковой движок интеркома.
/// ASIO (Dante Virtual Soundcard): 10 входов (голос собеседников) и 10 выходов (наш микрофон в выбранные каналы).
/// WASAPI: микрофон и наушники пользователя.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int N = AppSettings.ChannelCount;

    // ---- Состояние, которое меняет UI (чтение в аудиопотоке) ----
    public readonly bool[] Talk = new bool[N];
    public readonly bool[] Listen = new bool[N];
    public readonly float[] Volume = new float[N];
    public volatile float MasterVolume = 1f;
    public volatile float MicGain = 1f;
    public volatile float ActivityThreshold = 0.0056f; // -45 dBFS
    public volatile int ActivityHoldMs = 700;

    // ---- Индикация (пишет аудиопоток, читает UI) ----
    private readonly float[] _inPeak = new float[N];
    private readonly long[] _lastActive = new long[N];
    private float _micPeak, _outPeak;
    private volatile int _lastCaller = -1;
    private long _lastCallerTick;

    public int LastCaller => _lastCaller;
    public long LastCallerTick => Interlocked.Read(ref _lastCallerTick);

    // ---- Устройства ----
    private AsioOut _asio;
    private WasapiCapture _mic;
    private WasapiOut _hp;
    private FloatRing _micRing, _hpRing;
    private DriftCompensatedReader _micReader, _hpReader;
    private WaveFormat _micFormat;

    private float[] _inBuf = Array.Empty<float>();
    private float[] _mixBuf = Array.Empty<float>();
    private float[] _micMono = Array.Empty<float>();
    private float[] _capMono = Array.Empty<float>();
    private readonly float[] _talkGain = new float[N];
    private readonly float[] _listenGain = new float[N];
    private float _rampStep;

    public bool Running { get; private set; }
    public int AsioSampleRate { get; private set; }
    public int AsioBufferSize { get; private set; }
    public string AsioDriverName { get; private set; } = "";
    public string MicDescription { get; private set; } = "";
    public string HeadphonesDescription { get; private set; } = "";
    public int MicUnderruns => _micReader?.Underruns ?? 0;
    public int HeadphoneUnderruns => _hpReader?.Underruns ?? 0;

    /// <summary>Ошибка устройства во время работы (вызывается из чужого потока).</summary>
    public event Action<string> Fault;

    public AudioEngine()
    {
        for (int i = 0; i < N; i++) { Listen[i] = true; Volume[i] = 1f; }
    }

    // ================== Перечисление устройств ==================

    public static string[] GetAsioDrivers()
    {
        try { return AsioOut.GetDriverNames(); } catch { return Array.Empty<string>(); }
    }

    public static string PickDanteDriver(string preferred)
    {
        var drivers = GetAsioDrivers();
        if (!string.IsNullOrEmpty(preferred) && drivers.Contains(preferred)) return preferred;
        return drivers.FirstOrDefault(d => d.Contains("Dante", StringComparison.OrdinalIgnoreCase))
               ?? drivers.FirstOrDefault(d => d.Contains("DVS", StringComparison.OrdinalIgnoreCase))
               ?? "";
    }

    public static List<DeviceInfo> GetDevices(DataFlow flow)
    {
        var list = new List<DeviceInfo>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try { list.Add(new DeviceInfo(d.ID, d.FriendlyName)); } catch { }
            }
        }
        catch { }
        return list;
    }

    private static MMDevice ResolveDevice(MMDeviceEnumerator en, DataFlow flow, string id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            try
            {
                var d = en.GetDevice(id);
                if (d.State == DeviceState.Active) return d;
            }
            catch { }
        }
        try { return en.GetDefaultAudioEndpoint(flow, Role.Communications); }
        catch { return en.GetDefaultAudioEndpoint(flow, Role.Console); }
    }

    // ================== Запуск / остановка ==================

    /// <summary>Запуск. Вызывать с UI-потока (ASIO требует STA). Бросает исключение с понятным текстом.</summary>
    public void Start(AppSettings s)
    {
        Stop();
        try
        {
            StartInternal(s);
            Running = true;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private void StartInternal(AppSettings s)
    {
        // ---------- ASIO / DVS ----------
        var driver = PickDanteDriver(s.AsioDriver);
        if (string.IsNullOrEmpty(driver))
            throw new InvalidOperationException(
                "ASIO-драйвер Dante Virtual Soundcard не найден.\n" +
                "Запустите DVS и переключите его в режим ASIO (Dante Virtual Soundcard → Settings → Audio Interface: ASIO).");

        try { _asio = new AsioOut(driver); }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Не удалось открыть ASIO-драйвер «{driver}»: {ex.Message}\n" +
                "Проверьте, что DVS запущен и драйвер не занят другой программой.", ex);
        }
        AsioDriverName = driver;

        int needIn = s.FirstInputChannel - 1 + N;
        int needOut = s.FirstOutputChannel - 1 + N;
        if (_asio.DriverInputChannelCount < needIn || _asio.DriverOutputChannelCount < needOut)
            throw new InvalidOperationException(
                $"В драйвере «{driver}» {_asio.DriverInputChannelCount} вх. / {_asio.DriverOutputChannelCount} вых. каналов, " +
                $"а нужно минимум {needIn} / {needOut} (каналы {s.FirstInputChannel}–{s.FirstInputChannel + N - 1}).\n" +
                "Увеличьте число каналов в настройках Dante Virtual Soundcard (например, 32x32).");

        if (!_asio.IsSampleRateSupported(s.SampleRate))
            throw new InvalidOperationException(
                $"ASIO-драйвер не поддерживает частоту {s.SampleRate} Гц. Проверьте частоту DVS в Dante Controller.");

        AsioSampleRate = s.SampleRate;
        _rampStep = 1f / (0.006f * AsioSampleRate); // плавное включение/выключение ~6 мс

        // ---------- Микрофон ----------
        using var en = new MMDeviceEnumerator();
        var micDev = ResolveDevice(en, DataFlow.Capture, s.MicDeviceId)
                     ?? throw new InvalidOperationException("Микрофон не найден.");
        _mic = new WasapiCapture(micDev, true, 10);
        _micFormat = _mic.WaveFormat is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : _mic.WaveFormat;
        MicDescription = $"{micDev.FriendlyName} ({_micFormat.SampleRate} Гц, {_micFormat.Channels} кан.)";
        _micRing = new FloatRing(_micFormat.SampleRate * 2);
        _micReader = new DriftCompensatedReader(_micRing, _micFormat.SampleRate, AsioSampleRate,
            s.BufferMs * _micFormat.SampleRate / 1000);
        _mic.DataAvailable += OnMicData;
        _mic.RecordingStopped += (_, e) => { if (e.Exception != null) Fault?.Invoke("Микрофон: " + e.Exception.Message); };

        // ---------- Наушники ----------
        var hpDev = ResolveDevice(en, DataFlow.Render, s.HeadphonesDeviceId)
                    ?? throw new InvalidOperationException("Устройство вывода (наушники) не найдено.");
        var mix = hpDev.AudioClient.MixFormat;
        int hpRate = mix.SampleRate, hpCh = Math.Max(1, mix.Channels);
        HeadphonesDescription = $"{hpDev.FriendlyName} ({hpRate} Гц, {hpCh} кан.)";
        _hpRing = new FloatRing(AsioSampleRate * 2);
        _hpReader = new DriftCompensatedReader(_hpRing, AsioSampleRate, hpRate, s.BufferMs * AsioSampleRate / 1000);
        _hp = new WasapiOut(hpDev, AudioClientShareMode.Shared, true, 20);
        _hp.Init(new HeadphoneProvider(this, hpRate, hpCh));
        _hp.PlaybackStopped += (_, e) => { if (e.Exception != null) Fault?.Invoke("Наушники: " + e.Exception.Message); };

        // ---------- Связываем ASIO ----------
        _asio.AutoStop = false;
        _asio.InputChannelOffset = s.FirstInputChannel - 1;
        _asio.ChannelOffset = s.FirstOutputChannel - 1;
        _asio.InitRecordAndPlayback(new AsioOutputProvider(this, AsioSampleRate), N, AsioSampleRate);
        AsioBufferSize = _asio.FramesPerBuffer;
        _asio.AudioAvailable += OnAsioAudio;
        _asio.PlaybackStopped += (_, e) => { if (e.Exception != null) Fault?.Invoke("ASIO: " + e.Exception.Message); };
        _asio.DriverResetRequest += (_, _) => Fault?.Invoke("ASIO-драйвер запросил перезапуск (изменились настройки DVS).");

        _mic.StartRecording();
        _hp.Play();
        _asio.Play();
    }

    public void Stop()
    {
        Running = false;
        try { _asio?.Stop(); } catch { }
        try { _asio?.Dispose(); } catch { }
        _asio = null;
        try { _mic?.StopRecording(); } catch { }
        try { _mic?.Dispose(); } catch { }
        _mic = null;
        try { _hp?.Stop(); } catch { }
        try { _hp?.Dispose(); } catch { }
        _hp = null;
        Array.Clear(_talkGain);
        Array.Clear(_listenGain);
    }

    public void Dispose() => Stop();

    // ================== Индикация ==================

    /// <summary>Пиковый уровень входа канала с момента прошлого вызова (0..1).</summary>
    public float TakeInputPeak(int ch) => Interlocked.Exchange(ref _inPeak[ch], 0f);
    public float TakeMicPeak() => Interlocked.Exchange(ref _micPeak, 0f);
    public float TakeOutputPeak() => Interlocked.Exchange(ref _outPeak, 0f);

    /// <summary>Кто-то сейчас говорит в этот канал.</summary>
    public bool IsActive(int ch) =>
        Environment.TickCount64 - Interlocked.Read(ref _lastActive[ch]) < ActivityHoldMs;

    public long LastActiveTick(int ch) => Interlocked.Read(ref _lastActive[ch]);

    private static void MaxInto(ref float target, float v)
    {
        float cur = Volatile.Read(ref target);
        while (v > cur)
        {
            float prev = Interlocked.CompareExchange(ref target, v, cur);
            if (prev == cur) break;
            cur = prev;
        }
    }

    // ================== Аудиопотоки ==================

    private void OnMicData(object sender, WaveInEventArgs e)
    {
        var f = _micFormat;
        int ch = f.Channels;
        int bytesPerSample = f.BitsPerSample / 8;
        int frames = e.BytesRecorded / (bytesPerSample * ch);
        if (frames <= 0) return;
        if (_capMono.Length < frames) _capMono = new float[frames * 2];

        var src = e.Buffer.AsSpan(0, e.BytesRecorded);
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat;
        float inv = 1f / ch;
        float peak = 0f, g = MicGain;
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++)
            {
                int o = (i * ch + c) * bytesPerSample;
                float v;
                if (isFloat && bytesPerSample == 4) v = MemoryMarshal.Read<float>(src.Slice(o, 4));
                else if (bytesPerSample == 2) v = MemoryMarshal.Read<short>(src.Slice(o, 2)) / 32768f;
                else if (bytesPerSample == 3) v = ((src[o] << 8 | src[o + 1] << 16 | src[o + 2] << 24) >> 8) / 8388608f;
                else if (bytesPerSample == 4) v = MemoryMarshal.Read<int>(src.Slice(o, 4)) / 2147483648f;
                else v = 0;
                sum += v;
            }
            float m = sum * inv;
            _capMono[i] = m;
            float a = Math.Abs(m * g);
            if (a > peak) peak = a;
        }
        _micRing.Write(_capMono.AsSpan(0, frames));
        _micReader.NoteWriterBlock(frames);
        MaxInto(ref _micPeak, peak);
    }

    /// <summary>ASIO: пришли 10 входных каналов из Dante.</summary>
    private void OnAsioAudio(object sender, AsioAudioAvailableEventArgs e)
    {
        int frames = e.SamplesPerBuffer;
        int need = frames * N;
        if (_inBuf.Length < need) _inBuf = new float[need];
        if (_mixBuf.Length < frames) _mixBuf = new float[frames];
        e.GetAsInterleavedSamples(_inBuf);

        long now = Environment.TickCount64;
        float thr = ActivityThreshold;
        float master = MasterVolume;
        Array.Clear(_mixBuf, 0, frames);

        for (int k = 0; k < N; k++)
        {
            float peak = 0f;
            float gain = _listenGain[k];
            float target = Listen[k] ? Volume[k] * master : 0f;
            float step = _rampStep * Math.Max(1f, Math.Abs(target - gain));
            for (int i = 0; i < frames; i++)
            {
                float v = _inBuf[i * N + k];
                float a = v < 0 ? -v : v;
                if (a > peak) peak = a;
                if (gain != target)
                {
                    if (gain < target) gain = Math.Min(target, gain + step);
                    else gain = Math.Max(target, gain - step);
                }
                if (gain > 0f) _mixBuf[i] += v * gain;
            }
            _listenGain[k] = gain;
            MaxInto(ref _inPeak[k], peak);

            if (peak > thr)
            {
                long last = Interlocked.Read(ref _lastActive[k]);
                if (now - last >= ActivityHoldMs)
                {
                    // новый вызов в этом канале — запоминаем для кнопки «Ответ»
                    _lastCaller = k;
                    Interlocked.Exchange(ref _lastCallerTick, now);
                }
                Interlocked.Exchange(ref _lastActive[k], now);
            }
        }

        float outPeak = 0f;
        for (int i = 0; i < frames; i++)
        {
            float x = _mixBuf[i];
            // мягкое ограничение, чтобы несколько одновременных каналов не клиповали
            float ax = Math.Abs(x);
            if (ax > 0.8f) x = Math.Sign(x) * (0.8f + 0.2f * MathF.Tanh((ax - 0.8f) / 0.2f));
            _mixBuf[i] = x;
            if (ax > outPeak) outPeak = ax;
        }
        MaxInto(ref _outPeak, outPeak);
        _hpRing.Write(_mixBuf.AsSpan(0, frames));
        _hpReader.NoteWriterBlock(frames);
    }

    /// <summary>ASIO: заполняем 10 выходных каналов (вызывается сразу после OnAsioAudio в том же цикле драйвера).</summary>
    private void FillAsioOutput(Span<float> interleaved)
    {
        int frames = interleaved.Length / N;
        if (_micMono.Length < frames) _micMono = new float[frames];
        var mic = _micMono.AsSpan(0, frames);
        _micReader.Read(mic);
        float g = MicGain;

        for (int k = 0; k < N; k++)
        {
            float gain = _talkGain[k];
            float target = Talk[k] ? 1f : 0f;
            for (int i = 0; i < frames; i++)
            {
                if (gain != target)
                    gain = gain < target ? Math.Min(1f, gain + _rampStep) : Math.Max(0f, gain - _rampStep);
                float v = mic[i] * g * gain;
                interleaved[i * N + k] = Math.Clamp(v, -1f, 1f);
            }
            _talkGain[k] = gain;
        }
    }

    private void FillHeadphones(Span<float> mono) => _hpReader.Read(mono);

    // ================== Провайдеры NAudio ==================

    private sealed class AsioOutputProvider : IWaveProvider
    {
        private readonly AudioEngine _e;
        public WaveFormat WaveFormat { get; }
        public AsioOutputProvider(AudioEngine e, int rate)
        {
            _e = e;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, N);
        }
        public int Read(byte[] buffer, int offset, int count)
        {
            var span = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
            try { _e.FillAsioOutput(span); }
            catch { span.Clear(); }
            return count;
        }
    }

    private sealed class HeadphoneProvider : ISampleProvider
    {
        private readonly AudioEngine _e;
        private readonly int _ch;
        private float[] _mono = Array.Empty<float>();
        public WaveFormat WaveFormat { get; }
        public HeadphoneProvider(AudioEngine e, int rate, int ch)
        {
            _e = e; _ch = ch;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, ch);
        }
        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _ch;
            if (_mono.Length < frames) _mono = new float[frames];
            var m = _mono.AsSpan(0, frames);
            try { _e.FillHeadphones(m); }
            catch { m.Clear(); }
            for (int i = 0; i < frames; i++)
            {
                float v = m[i];
                int b = offset + i * _ch;
                for (int c = 0; c < _ch; c++) buffer[b + c] = v;
            }
            for (int i = frames * _ch; i < count; i++) buffer[offset + i] = 0;
            return count;
        }
    }
}
