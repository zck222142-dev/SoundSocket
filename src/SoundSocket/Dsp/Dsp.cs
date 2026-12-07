using SoundSocket.Audio;
using SoundSocket.Settings;

namespace SoundSocket.Dsp;

public static class Db
{
    public static float ToGain(double db) => (float)Math.Pow(10, db / 20.0);
    public static double FromGain(double gain) => gain <= 1e-9 ? -180 : 20 * Math.Log10(gain);

    /// <summary>Smoothing coefficient for a one-pole filter with the given time constant.</summary>
    public static float TimeCoef(double ms, double sampleRate = AudioFormat.SampleRate) =>
        ms <= 0 ? 0f : (float)Math.Exp(-1.0 / (ms * 0.001 * sampleRate));
}

/// <summary>
/// Stereo biquad filter. Formulas from Robert Bristow-Johnson's "Audio EQ Cookbook"
/// (we read the paper and wrote our own code).
/// </summary>
public sealed class Biquad
{
    private double _b0 = 1, _b1, _b2, _a1, _a2;
    private double _z1L, _z2L, _z1R, _z2R;

    public void Set(string type, double freq, double q, double gainDb, double fs = AudioFormat.SampleRate)
    {
        freq = Math.Clamp(freq, 10, fs * 0.45);
        q = Math.Clamp(q, 0.1, 20);
        double a = Math.Pow(10, gainDb / 40.0);
        double w0 = 2 * Math.PI * freq / fs;
        double cos = Math.Cos(w0), sin = Math.Sin(w0);
        double alpha = sin / (2 * q);
        double sqA2alpha = 2 * Math.Sqrt(a) * alpha;
        double b0, b1, b2, a0, a1, a2;

        switch (type)
        {
            case EqBandTypes.LowShelf:
                b0 = a * ((a + 1) - (a - 1) * cos + sqA2alpha);
                b1 = 2 * a * ((a - 1) - (a + 1) * cos);
                b2 = a * ((a + 1) - (a - 1) * cos - sqA2alpha);
                a0 = (a + 1) + (a - 1) * cos + sqA2alpha;
                a1 = -2 * ((a - 1) + (a + 1) * cos);
                a2 = (a + 1) + (a - 1) * cos - sqA2alpha;
                break;
            case EqBandTypes.HighShelf:
                b0 = a * ((a + 1) + (a - 1) * cos + sqA2alpha);
                b1 = -2 * a * ((a - 1) + (a + 1) * cos);
                b2 = a * ((a + 1) + (a - 1) * cos - sqA2alpha);
                a0 = (a + 1) - (a - 1) * cos + sqA2alpha;
                a1 = 2 * ((a - 1) - (a + 1) * cos);
                a2 = (a + 1) - (a - 1) * cos - sqA2alpha;
                break;
            case EqBandTypes.LowPass:
                b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case EqBandTypes.HighPass:
                b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            default: // peak
                b0 = 1 + alpha * a; b1 = -2 * cos; b2 = 1 - alpha * a;
                a0 = 1 + alpha / a; a1 = -2 * cos; a2 = 1 - alpha / a;
                break;
        }
        _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
    }

    public void Process(Span<float> x)
    {
        double b0 = _b0, b1 = _b1, b2 = _b2, a1 = _a1, a2 = _a2;
        double z1L = _z1L, z2L = _z2L, z1R = _z1R, z2R = _z2R;
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            double inL = x[i];
            double outL = b0 * inL + z1L;
            z1L = b1 * inL - a1 * outL + z2L;
            z2L = b2 * inL - a2 * outL;
            x[i] = (float)outL;

            double inR = x[i + 1];
            double outR = b0 * inR + z1R;
            z1R = b1 * inR - a1 * outR + z2R;
            z2R = b2 * inR - a2 * outR;
            x[i + 1] = (float)outR;
        }
        // Flush tiny numbers so the CPU doesn't slow down on denormals.
        _z1L = Math.Abs(z1L) < 1e-20 ? 0 : z1L; _z2L = Math.Abs(z2L) < 1e-20 ? 0 : z2L;
        _z1R = Math.Abs(z1R) < 1e-20 ? 0 : z1R; _z2R = Math.Abs(z2R) < 1e-20 ? 0 : z2R;
    }

    /// <summary>Gain of the filter at a frequency (used by tests and the EQ curve).</summary>
    public double MagnitudeAt(double freq, double fs = AudioFormat.SampleRate)
    {
        double w = 2 * Math.PI * freq / fs;
        var z1 = System.Numerics.Complex.FromPolarCoordinates(1, -w);
        var z2 = z1 * z1;
        var num = _b0 + _b1 * z1 + _b2 * z2;
        var den = 1 + _a1 * z1 + _a2 * z2;
        return (num / den).Magnitude;
    }
}

public sealed class Equalizer
{
    private Biquad[] _filters = [];
    private bool[] _on = [];
    private int _count;

    public void Update(EqConfig cfg)
    {
        var bands = cfg.Bands;
        if (_filters.Length < bands.Count)
        {
            var f = new Biquad[bands.Count];
            for (int i = 0; i < f.Length; i++) f[i] = i < _filters.Length ? _filters[i] : new Biquad();
            var on = new bool[bands.Count];
            _on = on; _filters = f;
        }
        for (int i = 0; i < bands.Count; i++)
        {
            var b = bands[i];
            _filters[i].Set(b.Type, b.Freq, b.Q, b.GainDb);
            // Peak/shelf at 0 dB does nothing, so skip it to save CPU.
            bool needsWork = b.Type is EqBandTypes.HighPass or EqBandTypes.LowPass || Math.Abs(b.GainDb) > 0.01;
            _on[i] = b.Enabled && needsWork;
        }
        _count = bands.Count;
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i < _count; i++)
            if (_on[i]) _filters[i].Process(x);
    }
}

/// <summary>Noise gate: mutes audio that's quieter than the threshold (e.g. keyboard, fan noise).</summary>
public sealed class NoiseGate
{
    private float _openThr, _closeThr, _floor, _attack, _release, _envRelease;
    private int _holdSamples, _holdLeft;
    private float _env, _gain;
    private bool _open;

    public NoiseGate() => Update(new GateConfig());

    public void Update(GateConfig c)
    {
        _openThr = Db.ToGain(c.ThresholdDb);
        _closeThr = Db.ToGain(c.ThresholdDb - 4); // a little hysteresis so it doesn't chatter
        _floor = c.RangeDb <= -80 ? 0f : Db.ToGain(c.RangeDb);
        _attack = Db.TimeCoef(Math.Max(0.1, c.AttackMs));
        _release = Db.TimeCoef(Math.Max(1, c.ReleaseMs));
        _envRelease = Db.TimeCoef(10);
        _holdSamples = (int)(Math.Max(0, c.HoldMs) * 0.001 * AudioFormat.SampleRate);
    }

    public bool IsOpen => _open;

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = Math.Max(Math.Abs(x[i]), Math.Abs(x[i + 1]));
            _env = level > _env ? level : _env * _envRelease + level * (1 - _envRelease);

            if (_env >= _openThr) { _open = true; _holdLeft = _holdSamples; }
            else if (_env < _closeThr)
            {
                if (_holdLeft > 0) _holdLeft--;
                else _open = false;
            }

            float target = _open ? 1f : _floor;
            float coef = target > _gain ? _attack : _release;
            _gain = target + (_gain - target) * coef;

            x[i] *= _gain;
            x[i + 1] *= _gain;
        }
    }
}

/// <summary>Compressor: turns down loud parts so the volume is more even.</summary>
public sealed class Compressor
{
    private double _thrDb, _ratio, _makeup;
    private float _attack, _release;
    private float _env;

    public Compressor() => Update(new CompressorConfig());

    public void Update(CompressorConfig c)
    {
        _thrDb = c.ThresholdDb;
        _ratio = Math.Max(1, c.Ratio);
        _makeup = c.MakeupDb;
        _attack = Db.TimeCoef(Math.Max(0.1, c.AttackMs));
        _release = Db.TimeCoef(Math.Max(1, c.ReleaseMs));
    }

    public void Process(Span<float> x)
    {
        double slope = 1 - 1 / _ratio;
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = Math.Max(Math.Abs(x[i]), Math.Abs(x[i + 1]));
            float coef = level > _env ? _attack : _release;
            _env = level + (_env - level) * coef;

            double envDb = Db.FromGain(_env);
            double over = envDb - _thrDb;
            double grDb = over > 0 ? over * slope : 0;
            float g = (float)Math.Pow(10, (_makeup - grDb) / 20.0);

            x[i] *= g;
            x[i + 1] *= g;
        }
    }
}

/// <summary>Limiter: a brick wall. Nothing gets louder than the ceiling, so no clipping.</summary>
public sealed class Limiter
{
    private float _ceiling = 0.89f, _release;
    private float _env;

    public Limiter() => Update(new LimiterConfig());

    public void Update(LimiterConfig c)
    {
        _ceiling = Db.ToGain(Math.Min(0, c.CeilingDb));
        _release = Db.TimeCoef(Math.Max(1, c.ReleaseMs));
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = Math.Max(Math.Abs(x[i]), Math.Abs(x[i + 1]));
            _env = level > _env ? level : _env * _release + level * (1 - _release);
            float g = _env > _ceiling ? _ceiling / _env : 1f;
            x[i] = Math.Clamp(x[i] * g, -_ceiling, _ceiling);
            x[i + 1] = Math.Clamp(x[i + 1] * g, -_ceiling, _ceiling);
        }
    }
}

/// <summary>One effect pedal. Which effect it runs depends on the node type.</summary>
public sealed class PedalProcessor
{
    private readonly string _type;
    private readonly NoiseGate? _gate;
    private readonly Equalizer? _eq;
    private readonly Compressor? _comp;
    private readonly Limiter? _limiter;

    public PedalProcessor(string type)
    {
        _type = type;
        switch (type)
        {
            case NodeTypes.Gate: _gate = new NoiseGate(); break;
            case NodeTypes.Eq: _eq = new Equalizer(); break;
            case NodeTypes.Compressor: _comp = new Compressor(); break;
            case NodeTypes.Limiter: _limiter = new Limiter(); break;
        }
    }

    public string Type => _type;

    public void Update(FxConfig cfg)
    {
        _gate?.Update(cfg.Gate);
        _eq?.Update(cfg.Eq);
        _comp?.Update(cfg.Compressor);
        _limiter?.Update(cfg.Limiter);
    }

    public void Process(Span<float> x)
    {
        _gate?.Process(x);
        _eq?.Process(x);
        _comp?.Process(x);
        _limiter?.Process(x);
    }
}
