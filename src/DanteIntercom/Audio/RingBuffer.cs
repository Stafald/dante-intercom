namespace DanteIntercom.Audio;

/// <summary>Кольцевой буфер float без блокировок: один писатель, один читатель.</summary>
public sealed class FloatRing
{
    private readonly float[] _buf;
    private readonly int _mask;
    private long _write, _read;

    public FloatRing(int minCapacity)
    {
        int cap = 1;
        while (cap < minCapacity) cap <<= 1;
        _buf = new float[cap];
        _mask = cap - 1;
    }

    public int Capacity => _buf.Length;
    public int Count => (int)(Volatile.Read(ref _write) - Volatile.Read(ref _read));

    /// <summary>Пишет сэмплы; лишнее (при переполнении) отбрасывается.</summary>
    public void Write(ReadOnlySpan<float> data)
    {
        long w = _write;
        int free = _buf.Length - (int)(w - Volatile.Read(ref _read));
        int n = Math.Min(free, data.Length);
        for (int i = 0; i < n; i++) _buf[(int)((w + i) & _mask)] = data[i];
        Volatile.Write(ref _write, w + n);
    }

    public bool TryRead(out float v)
    {
        long r = _read;
        if (r >= Volatile.Read(ref _write)) { v = 0; return false; }
        v = _buf[(int)(r & _mask)];
        Volatile.Write(ref _read, r + 1);
        return true;
    }

    /// <summary>Пропустить n сэмплов (вызывается только читателем).</summary>
    public void Skip(int n)
    {
        long r = _read;
        long avail = Volatile.Read(ref _write) - r;
        Volatile.Write(ref _read, r + Math.Min(n, avail));
    }
}

/// <summary>
/// Читатель с адаптивным ресемплингом: переводит частоту источника в частоту приёмника и
/// компенсирует дрейф тактовых генераторов (ASIO/Dante и звуковая карта Windows идут от разных часов),
/// удерживая заполнение буфера около целевого значения.
/// </summary>
public sealed class DriftCompensatedReader
{
    private readonly FloatRing _ring;
    private readonly double _nominalStep;
    private readonly int _baseTarget;
    private double _frac;
    private float _prev, _cur;
    private bool _buffering = true;
    private double _avgLevel;
    private int _maxBlockIn;

    public int Underruns { get; private set; }

    public DriftCompensatedReader(FloatRing ring, int srcRate, int dstRate, int targetSamples)
    {
        _ring = ring;
        _nominalStep = (double)srcRate / dstRate;
        _baseTarget = Math.Max(64, targetSamples);
        _avgLevel = _baseTarget;
    }

    /// <summary>Писатель сообщает размер своего блока, чтобы цель буфера была не меньше реального джиттера.</summary>
    public void NoteWriterBlock(int samples)
    {
        if (samples > _maxBlockIn) _maxBlockIn = samples;
    }

    private int Target(int outBlock)
    {
        int byBlocks = (int)((_maxBlockIn + outBlock * _nominalStep) * 1.25);
        return Math.Max(_baseTarget, byBlocks);
    }

    public void Read(Span<float> dst)
    {
        int target = Target(dst.Length);
        int level = _ring.Count;

        if (_buffering)
        {
            if (level < target) { dst.Clear(); return; }
            // уровень набран — выравниваем к цели и стартуем
            if (level > target) _ring.Skip(level - target);
            _buffering = false;
            _avgLevel = target;
            _frac = 1.0;
        }
        else if (level > target * 4 + dst.Length * 2)
        {
            // сильное переполнение (например, после зависания) — сбрасываем задержку
            _ring.Skip(level - target);
            _avgLevel = target;
        }

        _avgLevel += (_ring.Count - _avgLevel) * 0.05;
        double err = (_avgLevel - target) / target;
        double corr = Math.Clamp(err * 0.004, -0.004, 0.004);
        double step = _nominalStep * (1.0 + corr);

        for (int i = 0; i < dst.Length; i++)
        {
            while (_frac >= 1.0)
            {
                _prev = _cur;
                if (!_ring.TryRead(out _cur))
                {
                    // опустошение — плавно в тишину и снова набираем буфер
                    Underruns++;
                    _buffering = true;
                    float last = _prev;
                    for (int j = i; j < dst.Length; j++)
                    {
                        last *= 0.95f;
                        dst[j] = last;
                    }
                    _cur = 0; _prev = 0;
                    return;
                }
                _frac -= 1.0;
            }
            dst[i] = (float)(_prev + (_cur - _prev) * _frac);
            _frac += step;
        }
    }
}
