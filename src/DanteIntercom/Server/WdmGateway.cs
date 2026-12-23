using System.Runtime.InteropServices;
using DanteIntercom.Audio;
using DanteIntercom.Protocol;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DanteIntercom.Server;

/// <summary>
/// Dante-шлюз через WDM: DVS показывает Windows стереопары («DVS Receive 1-2», «DVS Transmit 1-2», …), каждая — отдельное
/// устройство со своим циклом. Поэтому часами остаётся таймер сервера, а каждый канал идёт через кольцевой буфер
/// с компенсацией дрейфа.
/// </summary>
public sealed class WdmGateway : IDanteGateway
{
    private const int DeviceBufferMs = 20;

    private sealed class Ch
    {
        public FloatRing Ring;
        public DriftCompensatedReader Reader;
        public int Port;          // индекс порта шлюза
        public int Index;         // канал внутри устройства
        public float[] Tmp = Array.Empty<float>();
    }

    private readonly List<IDisposable> _devices = new();
    private volatile Ch[] _in = Array.Empty<Ch>(), _out = Array.Empty<Ch>();
    private int _generation;
    private int _faulted;

    public float[][] PortIn { get; private set; } = Array.Empty<float[]>();
    public float[][] PortOut { get; private set; } = Array.Empty<float[]>();
    public bool OwnsClock => false;
    public Action<int> Block { get; set; }
    public event Action<string> Fault;
    public bool Running { get; private set; }
    public string Description { get; private set; } = "";

    public void Start(string driver, IReadOnlyList<DantePortDef> ports)
    {
        Stop();
        int gen = Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _faulted, 0);
        var capture = DanteWdm.Find(DataFlow.Capture);
        var render = DanteWdm.Find(DataFlow.Render);
        if (capture.Count == 0 && render.Count == 0)
            throw new InvalidOperationException("Устройства DVS в Windows не найдены. Запустите Dante Virtual Soundcard в режиме WDM.");

        PortIn = ports.Select(_ => new float[4096]).ToArray();
        PortOut = ports.Select(_ => new float[4096]).ToArray();
        var missing = new List<string>();
        var ins = new List<Ch>();
        var outs = new List<Ch>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var (dev, chans) in Assign(ports.Select(p => p.In).ToArray(), capture, "вход", missing))
            {
                OpenCapture(en, dev, chans, gen);
                ins.AddRange(chans);
            }
            foreach (var (dev, chans) in Assign(ports.Select(p => p.Out).ToArray(), render, "выход", missing))
            {
                OpenRender(en, dev, chans, gen);
                outs.AddRange(chans);
            }
        }
        catch (Exception ex)
        {
            Stop();
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException(ex.Message, ex);
        }
        if (_devices.Count == 0)
        {
            Stop();
            throw new InvalidOperationException(missing.Count == 0
                ? "У портов не заданы каналы DVS."
                : $"В Windows нет устройств DVS для каналов: {string.Join(", ", missing)}. В режиме WDM доступны каналы 1–16.");
        }
        _in = ins.ToArray();
        _out = outs.ToArray();
        Description = $"WDM, открыто устройств DVS: {_devices.Count}" +
                      (missing.Count == 0 ? "" : $" · НЕТ устройств для каналов: {string.Join(", ", missing)}");
        Running = true;
    }

    /// <summary>Раскладывает каналы портов по устройствам Windows.</summary>
    private static List<(DanteWdmDevice Dev, List<Ch> Chans)> Assign(int[] portChannels, List<DanteWdmDevice> devs, string what, List<string> missing)
    {
        var res = new List<(DanteWdmDevice Dev, List<Ch> Chans)>();
        for (int p = 0; p < portChannels.Length; p++)
        {
            int c = portChannels[p];
            if (c <= 0) continue;
            var dev = devs.FirstOrDefault(d => c >= d.First && c <= d.Last);
            if (dev == null) { missing.Add($"{what} {c}"); continue; }
            int i = res.FindIndex(x => x.Dev == dev);
            if (i < 0) { res.Add((dev, new List<Ch>())); i = res.Count - 1; }
            res[i].Chans.Add(new Ch { Port = p, Index = c - dev.First });
        }
        return res;
    }

    private void OpenCapture(MMDeviceEnumerator en, DanteWdmDevice d, List<Ch> chans, int gen)
    {
        WasapiCapture cap = null;
        try
        {
            cap = new WasapiCapture(en.GetDevice(d.Id), true, DeviceBufferMs);
            var f = cap.WaveFormat is WaveFormatExtensible ext ? ext.ToStandardWaveFormat() : cap.WaveFormat;
            foreach (var c in chans)
            {
                c.Ring = new FloatRing(f.SampleRate);
                c.Reader = new DriftCompensatedReader(c.Ring, f.SampleRate, Net.SampleRate, f.SampleRate / 100);
            }
            cap.DataAvailable += (_, e) => OnCapture(e, f, chans);
            cap.RecordingStopped += (_, e) => { if (e.Exception != null) OnFault(gen, d.Name, e.Exception); };
            _devices.Add(cap);
            cap.StartRecording();
        }
        catch (Exception ex)
        {
            if (cap != null && !_devices.Contains(cap)) cap.Dispose();
            throw OpenError(d.Name, ex, true);
        }
    }

    private void OpenRender(MMDeviceEnumerator en, DanteWdmDevice d, List<Ch> chans, int gen)
    {
        WasapiOut wo = null;
        try
        {
            var dev = en.GetDevice(d.Id);
            var mix = dev.AudioClient.MixFormat;
            foreach (var c in chans)
            {
                c.Ring = new FloatRing(Net.SampleRate);
                c.Reader = new DriftCompensatedReader(c.Ring, Net.SampleRate, mix.SampleRate, Net.SampleRate / 100);
                c.Reader.NoteWriterBlock(Net.FrameSamples);
            }
            wo = new WasapiOut(dev, AudioClientShareMode.Shared, true, DeviceBufferMs);
            wo.PlaybackStopped += (_, e) => { if (e.Exception != null) OnFault(gen, d.Name, e.Exception); };
            _devices.Add(wo);
            wo.Init(new RenderProvider(chans, mix.SampleRate, Math.Max(1, mix.Channels)));
            wo.Play();
        }
        catch (Exception ex)
        {
            if (wo != null && !_devices.Contains(wo)) wo.Dispose();
            throw OpenError(d.Name, ex, false);
        }
    }

    private static InvalidOperationException OpenError(string name, Exception ex, bool capture)
    {
        string hint = ex.HResult switch
        {
            unchecked((int)0x80070005) when capture => "нет доступа. Разрешите классическим приложениям доступ к микрофону: Параметры Windows → Конфиденциальность → Микрофон",
            unchecked((int)0x8889000A) => "устройство занято другой программой в монопольном режиме",
            _ => ex.Message,
        };
        return new InvalidOperationException($"Не удалось открыть «{name}»: {hint}", ex);
    }

    /// <summary>При остановке DVS падают сразу все пары — сообщаем один раз на запуск.</summary>
    private void OnFault(int gen, string name, Exception ex)
    {
        if (gen != Volatile.Read(ref _generation) || Interlocked.Exchange(ref _faulted, 1) != 0) return;
        Fault?.Invoke($"«{name}»: {ex.Message}");
    }

    private static void OnCapture(WaveInEventArgs e, WaveFormat f, List<Ch> chans)
    {
        int bps = f.BitsPerSample / 8, frames = e.BytesRecorded / f.BlockAlign;
        if (frames <= 0) return;
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat;
        var src = e.Buffer.AsSpan(0, e.BytesRecorded);
        foreach (var c in chans)
        {
            if (c.Index >= f.Channels) continue;
            if (c.Tmp.Length < frames) c.Tmp = new float[frames * 2];
            for (int i = 0; i < frames; i++) c.Tmp[i] = Sample(src, i * f.BlockAlign + c.Index * bps, bps, isFloat);
            c.Reader.NoteWriterBlock(frames);
            c.Ring.Write(c.Tmp.AsSpan(0, frames));
        }
    }

    private static float Sample(ReadOnlySpan<byte> s, int o, int bps, bool isFloat) => bps switch
    {
        4 when isFloat => MemoryMarshal.Read<float>(s.Slice(o, 4)),
        2 => MemoryMarshal.Read<short>(s.Slice(o, 2)) / 32768f,
        3 => ((s[o] << 8 | s[o + 1] << 16 | s[o + 2] << 24) >> 8) / 8388608f,
        4 => MemoryMarshal.Read<int>(s.Slice(o, 4)) / 2147483648f,
        _ => 0f,
    };

    /// <summary>Перед микшированием блока: забрать звук из Dante в PortIn.</summary>
    public void BeginBlock(int frames)
    {
        var pi = PortIn;
        foreach (var c in _in)
            if (c.Port < pi.Length) c.Reader.Read(pi[c.Port].AsSpan(0, frames));
    }

    /// <summary>После микширования блока: отдать PortOut в Dante.</summary>
    public void EndBlock(int frames)
    {
        var po = PortOut;
        foreach (var c in _out)
            if (c.Port < po.Length) c.Ring.Write(po[c.Port].AsSpan(0, frames));
    }

    public void Stop()
    {
        Running = false;
        Interlocked.Increment(ref _generation);
        _in = Array.Empty<Ch>();
        _out = Array.Empty<Ch>();
        foreach (var d in _devices)
        {
            try { if (d is WasapiCapture c) c.StopRecording(); else if (d is WasapiOut o) o.Stop(); } catch { }
            try { d.Dispose(); } catch { }
        }
        _devices.Clear();
    }

    public void Dispose() => Stop();

    private sealed class RenderProvider : ISampleProvider
    {
        private readonly List<Ch> _chans;
        private readonly int _ch;
        public WaveFormat WaveFormat { get; }

        public RenderProvider(List<Ch> chans, int rate, int ch)
        {
            _chans = chans; _ch = ch;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, ch);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            // не Array.Clear: NAudio передаёт сюда байтовый массив под видом float[], и очистилась бы лишь четверть
            for (int i = 0; i < count; i++) buffer[offset + i] = 0f;
            int frames = count / _ch;
            foreach (var c in _chans)
            {
                if (c.Index >= _ch) continue;
                if (c.Tmp.Length < frames) c.Tmp = new float[frames * 2];
                c.Reader.Read(c.Tmp.AsSpan(0, frames));
                // += : два порта могут выходить в один канал
                for (int i = 0; i < frames; i++) buffer[offset + i * _ch + c.Index] += Math.Clamp(c.Tmp[i], -1f, 1f);
            }
            return count;
        }
    }
}
