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
    /// <summary>First-order low/high cut (used to build 6, 18 dB/oct slopes).</summary>
    public const string LowPass1 = "lowpass1", HighPass1 = "highpass1";

    private double _b0 = 1, _b1, _b2, _a1, _a2;
    private double _z1L, _z2L, _z1R, _z2R;

    public void Set(string type, double freq, double q, double gainDb, double fs = AudioFormat.SampleRate)
    {
        freq = Math.Clamp(freq, 10, fs * 0.45);
        q = Math.Clamp(q, 0.1, 40);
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
            case EqBandTypes.Notch:
                b0 = 1; b1 = -2 * cos; b2 = 1;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case EqBandTypes.BandPass: // 0 dB at the center
                b0 = alpha; b1 = 0; b2 = -alpha;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case LowPass1:
            case HighPass1:
            {
                // First-order (6 dB/oct) sections, bilinear transform.
                double k = Math.Tan(w0 / 2);
                if (type == LowPass1) { b0 = k; b1 = k; } else { b0 = 1; b1 = -1; }
                b2 = 0; a0 = k + 1; a1 = k - 1; a2 = 0;
                break;
            }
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
        // If the filter ever blew up (NaN/infinity), reset it instead of staying broken.
        if (!double.IsFinite(_z1L + _z2L + _z1R + _z2R))
        {
            _z1L = _z2L = _z1R = _z2R = 0;
            x.Clear();
        }
    }

    /// <summary>Filters only the left (0) or right (1) channel; the other is left alone.</summary>
    public void ProcessChannel(Span<float> x, int ch)
    {
        double b0 = _b0, b1 = _b1, b2 = _b2, a1 = _a1, a2 = _a2;
        double z1 = ch == 0 ? _z1L : _z1R, z2 = ch == 0 ? _z2L : _z2R;
        for (int i = ch; i < x.Length; i += 2)
        {
            double input = x[i];
            double output = b0 * input + z1;
            z1 = b1 * input - a1 * output + z2;
            z2 = b2 * input - a2 * output;
            x[i] = (float)output;
        }
        if (Math.Abs(z1) < 1e-20) z1 = 0;
        if (Math.Abs(z2) < 1e-20) z2 = 0;
        if (!double.IsFinite(z1 + z2)) { z1 = z2 = 0; for (int i = ch; i < x.Length; i += 2) x[i] = 0; }
        if (ch == 0) { _z1L = z1; _z2L = z2; } else { _z1R = z1; _z2R = z2; }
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

/// <summary>
/// A short delay line (lookahead): the gate/compressor decides from the "live" sound while
/// the sound you hear comes a few milliseconds later, so it can react before a word starts.
/// </summary>
internal sealed class Lookahead
{
    private readonly float[] _buf = new float[(int)(0.011 * AudioFormat.SampleRate) * 2];
    private int _pos, _frames;

    public int Frames => _frames;

    public void Set(double ms)
    {
        int f = (int)Math.Round(Math.Clamp(ms, 0, 10) * 0.001 * AudioFormat.SampleRate);
        if (f != _frames) { Array.Clear(_buf); _pos = 0; _frames = f; }
    }

    /// <summary>Puts in one frame, gives back the frame from Frames ago.</summary>
    public void Swap(ref float l, ref float r)
    {
        if (_frames == 0) return;
        int len = _frames * 2;
        float ol = _buf[_pos], or = _buf[_pos + 1];
        _buf[_pos] = l; _buf[_pos + 1] = r;
        _pos += 2;
        if (_pos >= len) _pos = 0;
        l = ol; r = or;
    }
}

/// <summary>Noise gate: mutes audio that's quieter than the threshold (e.g. keyboard, fan noise).</summary>
public sealed class NoiseGate
{
    private float _openThr, _closeThr, _floor, _attack, _release, _envRelease;
    private int _holdSamples, _holdLeft;
    private float _env, _gain;
    private bool _open;
    // Expert
    private readonly Biquad _lowCut = new(), _highCut = new();
    private bool _useLowCut, _useHighCut;
    private readonly Lookahead _look = new();
    private float[] _detect = new float[1024];
    private float _meterPeak;

    public NoiseGate() => Update(new GateConfig());

    public void Update(GateConfig c)
    {
        bool x = c.Expert;
        _openThr = Db.ToGain(c.ThresholdDb);
        _closeThr = Db.ToGain(c.ThresholdDb - (x ? c.HysteresisDb : 4)); // hysteresis so it doesn't chatter
        _floor = c.RangeDb <= -80 ? 0f : Db.ToGain(c.RangeDb);
        _attack = Db.TimeCoef(Math.Max(0.1, c.AttackMs));
        _release = Db.TimeCoef(Math.Max(1, c.ReleaseMs));
        _envRelease = Db.TimeCoef(10);
        _holdSamples = (int)(Math.Max(0, c.HoldMs) * 0.001 * AudioFormat.SampleRate);
        _useLowCut = x && c.SidechainLowCutHz > 0;
        _useHighCut = x && c.SidechainHighCutHz > 0;
        if (_useLowCut) _lowCut.Set(EqBandTypes.HighPass, c.SidechainLowCutHz, 0.707, 0);
        if (_useHighCut) _highCut.Set(EqBandTypes.LowPass, c.SidechainHighCutHz, 0.707, 0);
        _look.Set(x ? c.LookaheadMs : 0);
    }

    public bool IsOpen => _open;

    /// <summary>For the expert view: loudest level since last asked (dB), and whether it's open.</summary>
    public (float InDb, bool Open, float GainDb) ReadMeter()
    {
        float p = _meterPeak;
        _meterPeak = 0;
        return ((float)Db.FromGain(p), _open, (float)Db.FromGain(_gain));
    }

    public void Process(Span<float> x)
    {
        // What the gate listens to: the sound, optionally with bass/hiss filtered out.
        ReadOnlySpan<float> det = x;
        if (_useLowCut || _useHighCut)
        {
            if (_detect.Length < x.Length) _detect = new float[x.Length];
            var d = _detect.AsSpan(0, x.Length);
            x.CopyTo(d);
            if (_useLowCut) _lowCut.Process(d);
            if (_useHighCut) _highCut.Process(d);
            det = d;
        }

        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = Math.Max(Math.Abs(det[i]), Math.Abs(det[i + 1]));
            if (level > _meterPeak) _meterPeak = level;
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

            float l = x[i], r = x[i + 1];
            _look.Swap(ref l, ref r);
            x[i] = l * _gain;
            x[i + 1] = r * _gain;
        }
    }
}

/// <summary>Compressor: turns down loud parts so the volume is more even.</summary>
public sealed class Compressor
{
    private double _thrDb, _ratio, _makeup, _knee, _mix = 1;
    private float _attack, _release;
    private float _env;
    private bool _rms;
    // Expert
    private readonly Biquad _scFilter = new();
    private bool _useSc;
    private readonly Lookahead _look = new();
    private float[] _detect = new float[1024];
    private float _meterIn;
    private double _meterGr;

    public Compressor() => Update(new CompressorConfig());

    public void Update(CompressorConfig c)
    {
        bool x = c.Expert;
        _thrDb = c.ThresholdDb;
        _ratio = Math.Max(1, c.Ratio);
        _knee = x ? Math.Max(0, c.KneeDb) : 0;
        _rms = x && c.Detection == CompressorDetection.Rms;
        _mix = x ? Math.Clamp(c.Mix, 0, 1) : 1;
        // Auto makeup: brings back about half of what's taken off at full level.
        _makeup = c.MakeupDb + (x && c.AutoMakeup ? -_thrDb * (1 - 1 / _ratio) / 2 : 0);
        _attack = Db.TimeCoef(Math.Max(0.1, c.AttackMs));
        _release = Db.TimeCoef(Math.Max(1, c.ReleaseMs));
        _useSc = x && c.SidechainLowCutHz > 0;
        if (_useSc) _scFilter.Set(EqBandTypes.HighPass, c.SidechainLowCutHz, 0.707, 0);
        _look.Set(x ? c.LookaheadMs : 0);
    }

    /// <summary>How much it turns down at a given input level (dB). Soft knee if set.</summary>
    internal static double GainReduction(double inDb, double thrDb, double ratio, double knee)
    {
        double slope = 1 - 1 / Math.Max(1, ratio);
        double over = inDb - thrDb;
        if (knee <= 0) return over > 0 ? over * slope : 0;
        if (2 * over < -knee) return 0;
        if (2 * over > knee) return over * slope;
        double t = over + knee / 2;
        return slope * t * t / (2 * knee);
    }

    /// <summary>For the expert view: loudest input since last asked, and the most it turned down (dB).</summary>
    public (float InDb, float GrDb) ReadMeter()
    {
        var r = ((float)Db.FromGain(_meterIn), (float)_meterGr);
        _meterIn = 0;
        _meterGr = 0;
        return r;
    }

    public void Process(Span<float> x)
    {
        ReadOnlySpan<float> det = x;
        if (_useSc)
        {
            if (_detect.Length < x.Length) _detect = new float[x.Length];
            var d = _detect.AsSpan(0, x.Length);
            x.CopyTo(d);
            _scFilter.Process(d);
            det = d;
        }
        float dryAmt = (float)(1 - _mix);
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = Math.Max(Math.Abs(det[i]), Math.Abs(det[i + 1]));
            if (level > _meterIn) _meterIn = level;
            double envDb;
            if (_rms)
            {
                float sq = 0.5f * (det[i] * det[i] + det[i + 1] * det[i + 1]);
                float coef = sq > _env ? _attack : _release;
                _env = sq + (_env - sq) * coef;
                envDb = 10 * Math.Log10(_env + 1e-20);
            }
            else
            {
                float coef = level > _env ? _attack : _release;
                _env = level + (_env - level) * coef;
                envDb = Db.FromGain(_env);
            }

            double grDb = GainReduction(envDb, _thrDb, _ratio, _knee);
            if (grDb > _meterGr) _meterGr = grDb;
            float g = (float)Math.Pow(10, (_makeup - grDb) / 20.0);

            float l = x[i], r = x[i + 1];
            _look.Swap(ref l, ref r);
            float k = (float)_mix * g + dryAmt;
            x[i] = l * k;
            x[i + 1] = r * k;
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

/// <summary>Fast Fourier transform (radix-2). Splits sound into frequencies and back.</summary>
public static class Fft
{
    /// <summary>In-place. Length must be a power of 2. Inverse also divides by the length.</summary>
    public static void Transform(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            int half = len / 2;
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int j = 0; j < half; j++)
                {
                    int a = i + j, b = a + half;
                    double vr = re[b] * cr - im[b] * ci, vi = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - vr; im[b] = im[a] - vi;
                    re[a] += vr; im[a] += vi;
                    double t = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = t;
                }
            }
        }
        if (inverse)
            for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
    }
}

/// <summary>
/// Noise suppression by spectral subtraction: it keeps learning what the steady background noise
/// (fans, hiss, hum) sounds like in each frequency, and turns those frequencies down when only noise
/// is there. Adds about 5 ms of delay.
/// </summary>
public sealed class NoiseSuppressor
{
    private const int N = 512, H = 256, Bins = N / 2 + 1;
    private const double NoiseBias = 2.5; // the minimum-tracker reads low; this corrects it

    private readonly double[] _win = new double[N];
    private readonly float[] _histL = new float[N], _histR = new float[N];
    private readonly float[] _hopL = new float[H], _hopR = new float[H];
    private readonly float[] _outL = new float[H], _outR = new float[H];
    private readonly double[] _olaL = new double[N], _olaR = new double[N];
    private readonly double[] _reL = new double[N], _imL = new double[N], _reR = new double[N], _imR = new double[N];
    private readonly double[] _fast = new double[Bins], _slow = new double[Bins], _noise = new double[Bins], _gain = new double[Bins];
    private readonly double _rise;
    private double _amount = 1, _floor = 0.1;
    private int _pos;
    private bool _started;

    public NoiseSuppressor()
    {
        for (int n = 0; n < N; n++) _win[n] = Math.Sqrt(0.5 * (1 - Math.Cos(2 * Math.PI * n / N)));
        // The noise estimate may creep up 3 dB per second (so it follows a fan speeding up).
        _rise = Math.Pow(10, 0.3 / (AudioFormat.SampleRate / (double)H));
        Array.Fill(_gain, 1.0);
        Update(new DenoiseConfig());
    }

    /// <summary>Delay this effect adds, in samples per channel.</summary>
    public const int Latency = H;

    public void Update(DenoiseConfig c)
    {
        _amount = Math.Clamp(c.Amount, 0, 3);
        _floor = Db.ToGain(Math.Clamp(c.ReductionDb, -60, 0));
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            _hopL[_pos] = x[i];
            _hopR[_pos] = x[i + 1];
            x[i] = _outL[_pos];
            x[i + 1] = _outR[_pos];
            if (++_pos == H) { _pos = 0; Frame(); }
        }
    }

    private void Frame()
    {
        Array.Copy(_histL, H, _histL, 0, N - H); Array.Copy(_hopL, 0, _histL, N - H, H);
        Array.Copy(_histR, H, _histR, 0, N - H); Array.Copy(_hopR, 0, _histR, N - H, H);
        for (int n = 0; n < N; n++)
        {
            _reL[n] = _histL[n] * _win[n]; _imL[n] = 0;
            _reR[n] = _histR[n] * _win[n]; _imR[n] = 0;
        }
        Fft.Transform(_reL, _imL, false);
        Fft.Transform(_reR, _imR, false);

        for (int k = 0; k < Bins; k++)
        {
            double mr = (_reL[k] + _reR[k]) * 0.5, mi = (_imL[k] + _imR[k]) * 0.5;
            double p = mr * mr + mi * mi;
            if (!_started) { _fast[k] = _slow[k] = _noise[k] = p; }
            _fast[k] = 0.6 * _fast[k] + 0.4 * p;    // what's there right now
            _slow[k] = 0.92 * _slow[k] + 0.08 * p;  // steadier view, for learning the noise
            _noise[k] = _slow[k] < _noise[k] ? _slow[k] : _noise[k] * _rise;
            if (_noise[k] < 1e-14) _noise[k] = 1e-14;

            double g = 1 - _amount * Math.Sqrt(NoiseBias * _noise[k] / (_fast[k] + 1e-20));
            g = Math.Clamp(g, _floor, 1);
            // open instantly (don't cut words), close smoothly (avoids "watery" artifacts)
            _gain[k] = g > _gain[k] ? g : 0.65 * _gain[k] + 0.35 * g;

            double gk = _gain[k];
            _reL[k] *= gk; _imL[k] *= gk; _reR[k] *= gk; _imR[k] *= gk;
            if (k > 0 && k < N / 2)
            {
                int m = N - k;
                _reL[m] *= gk; _imL[m] *= gk; _reR[m] *= gk; _imR[m] *= gk;
            }
        }
        _started = true;

        Fft.Transform(_reL, _imL, true);
        Fft.Transform(_reR, _imR, true);
        for (int n = 0; n < N; n++)
        {
            _olaL[n] += _reL[n] * _win[n];
            _olaR[n] += _reR[n] * _win[n];
        }
        for (int n = 0; n < H; n++)
        {
            _outL[n] = (float)_olaL[n];
            _outR[n] = (float)_olaR[n];
        }
        Array.Copy(_olaL, H, _olaL, 0, N - H); Array.Clear(_olaL, N - H, H);
        Array.Copy(_olaR, H, _olaR, 0, N - H); Array.Clear(_olaR, N - H, H);
    }
}

/// <summary>Ducker: turns its main input down while the trigger (side) input is loud.</summary>
public sealed class Ducker
{
    private float _thr, _duck, _attack, _release, _envRelease;
    private int _holdSamples, _holdLeft;
    private float _env, _gain = 1;
    private float[] _side = [];
    private int _sideLen;

    public Ducker() => Update(new DuckerConfig());

    public void Update(DuckerConfig c)
    {
        _thr = Db.ToGain(c.ThresholdDb);
        _duck = Db.ToGain(Math.Min(0, c.AmountDb));
        _attack = Db.TimeCoef(Math.Max(1, c.AttackMs));
        _release = Db.TimeCoef(Math.Max(1, c.ReleaseMs));
        _envRelease = Db.TimeCoef(20);
        _holdSamples = (int)(Math.Max(0, c.HoldMs) * 0.001 * AudioFormat.SampleRate);
    }

    public bool IsDucking => _gain < 0.99f;

    /// <summary>Gives the trigger audio for the next Process call.</summary>
    public void SetSidechain(ReadOnlySpan<float> side)
    {
        if (_side.Length < side.Length) _side = new float[side.Length * 2];
        side.CopyTo(_side);
        _sideLen = side.Length;
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = i + 1 < _sideLen ? Math.Max(Math.Abs(_side[i]), Math.Abs(_side[i + 1])) : 0f;
            _env = level > _env ? level : _env * _envRelease + level * (1 - _envRelease);

            if (_env >= _thr) _holdLeft = _holdSamples;
            else if (_holdLeft > 0) _holdLeft--;

            float target = (_env >= _thr || _holdLeft > 0) ? _duck : 1f;
            float coef = target < _gain ? _attack : _release;
            _gain = target + (_gain - target) * coef;

            x[i] *= _gain;
            x[i + 1] *= _gain;
        }
        _sideLen = 0; // trigger audio is used once
    }
}

/// <summary>Stereo tools: mono, use one side only, swap, width and pan.</summary>
public sealed class StereoTool
{
    private string _mode = StereoModes.Stereo;
    private float _width = 1, _panL = 1, _panR = 1;

    public void Update(StereoConfig c)
    {
        _mode = c.Mode ?? StereoModes.Stereo;
        _width = (float)Math.Clamp(c.Width, 0, 2);
        float pan = (float)Math.Clamp(c.Pan, -1, 1);
        _panL = Math.Min(1f, 1f - pan);
        _panR = Math.Min(1f, 1f + pan);
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float l = x[i], r = x[i + 1];
            switch (_mode)
            {
                case StereoModes.Mono: l = r = (l + r) * 0.5f; break;
                case StereoModes.LeftOnly: r = l; break;
                case StereoModes.RightOnly: l = r; break;
                case StereoModes.Swap: (l, r) = (r, l); break;
            }
            if (_width != 1f)
            {
                float mid = (l + r) * 0.5f, sideS = (l - r) * 0.5f * _width;
                l = mid + sideS;
                r = mid - sideS;
            }
            x[i] = l * _panL;
            x[i + 1] = r * _panR;
        }
    }
}

/// <summary>Delay / echo. With "delay only" it's a plain delay for lining audio up with video.</summary>
public sealed class Delay
{
    private const int MaxMs = 2000;
    private readonly float[] _bufL = new float[AudioFormat.SampleRate * MaxMs / 1000 + 1];
    private readonly float[] _bufR = new float[AudioFormat.SampleRate * MaxMs / 1000 + 1];
    private int _write, _delay = AudioFormat.SampleRate * 300 / 1000;
    private float _feedback = 0.35f, _mix = 0.35f;
    private bool _delayOnly;

    public void Update(DelayConfig c)
    {
        _delay = Math.Clamp((int)(c.TimeMs * 0.001 * AudioFormat.SampleRate), 1, _bufL.Length - 1);
        _feedback = (float)Math.Clamp(c.Feedback, 0, 0.95);
        _mix = (float)Math.Clamp(c.Mix, 0, 1);
        _delayOnly = c.DelayOnly;
    }

    public void Process(Span<float> x)
    {
        int size = _bufL.Length;
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            int read = _write - _delay;
            if (read < 0) read += size;
            float dl = _bufL[read], dr = _bufR[read];
            float inL = x[i], inR = x[i + 1];

            if (_delayOnly)
            {
                _bufL[_write] = inL;
                _bufR[_write] = inR;
                x[i] = dl;
                x[i + 1] = dr;
            }
            else
            {
                float wl = inL + dl * _feedback, wr = inR + dr * _feedback;
                // flush tiny leftovers of the echo tail (they make the CPU very slow)
                _bufL[_write] = wl is > -1e-20f and < 1e-20f ? 0 : wl;
                _bufR[_write] = wr is > -1e-20f and < 1e-20f ? 0 : wr;
                x[i] = inL + dl * _mix;
                x[i + 1] = inR + dr * _mix;
            }
            if (++_write == size) _write = 0;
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
    private readonly NoiseSuppressor? _denoise;
    // AI engine for the Noise suppression pedal (made once its model has loaded).
    private AiDenoiser? _ai;
    private string _engine = NoiseEngines.Basic;
    private double _aiReductionDb = -60;
    private string? _aiProblem;
    private readonly Ducker? _ducker;
    private readonly EchoCanceller? _echo;
    private readonly StereoTool? _stereo;
    private readonly Delay? _delay;
    private readonly Reverb? _reverb;
    private readonly DeEsser? _deesser;
    private readonly PitchShifter? _pitch;
    private readonly Leveler? _leveler;
    private readonly Modulation? _modulation;
    private readonly Distortion? _distortion;
    private readonly GainPedal? _gain;
    private readonly SpectrumTap? _spectrum;
    private readonly SmoothGain? _switch;
    private readonly SmoothGain? _fader;
    private readonly SpectrumTap? _eqBefore, _eqAfter;

    public PedalProcessor(string type)
    {
        _type = type;
        switch (type)
        {
            case NodeTypes.Gate: _gate = new NoiseGate(); break;
            case NodeTypes.Eq: _eq = new Equalizer(); _eqBefore = new SpectrumTap(); _eqAfter = new SpectrumTap(); break;
            case NodeTypes.Compressor: _comp = new Compressor(); break;
            case NodeTypes.Limiter: _limiter = new Limiter(); break;
            case NodeTypes.Denoise: _denoise = new NoiseSuppressor(); break;
            case NodeTypes.Ducker: _ducker = new Ducker(); break;
            case NodeTypes.EchoCancel: _echo = new EchoCanceller(); break;
            case NodeTypes.Stereo: _stereo = new StereoTool(); break;
            case NodeTypes.Delay: _delay = new Delay(); break;
            case NodeTypes.Reverb: _reverb = new Reverb(); break;
            case NodeTypes.DeEsser: _deesser = new DeEsser(); break;
            case NodeTypes.Pitch: _pitch = new PitchShifter(); break;
            case NodeTypes.Leveler: _leveler = new Leveler(); break;
            case NodeTypes.Modulation: _modulation = new Modulation(); break;
            case NodeTypes.Distortion: _distortion = new Distortion(); break;
            case NodeTypes.Gain: _gain = new GainPedal(); break;
            case NodeTypes.Spectrum: _spectrum = new SpectrumTap(); break;
            case NodeTypes.Switch: _switch = new SmoothGain(); break;
            case NodeTypes.Fader: _fader = new SmoothGain(); break;
        }
    }

    public string Type => _type;

    private FxConfig? _pending;

    /// <summary>
    /// New settings. They're picked up by the audio thread at the start of its next block, so a
    /// filter is never changed halfway through processing (which could break it until a restart).
    /// </summary>
    public void Update(FxConfig cfg) => Volatile.Write(ref _pending, cfg);

    private void ApplyPending()
    {
        var cfg = Interlocked.Exchange(ref _pending, null);
        if (cfg == null) return;
        _gate?.Update(cfg.Gate);
        _eq?.Update(cfg.Eq);
        _comp?.Update(cfg.Compressor);
        _limiter?.Update(cfg.Limiter);
        _denoise?.Update(cfg.Denoise);
        if (_denoise != null)
        {
            // Switching engine (also from one AI model to the other) drops the running AI.
            if (cfg.Denoise.Engine != _engine) { _ai = null; _aiProblem = null; }
            _engine = cfg.Denoise.Engine;
            _aiReductionDb = cfg.Denoise.AiReductionDb;
            _ai?.SetMaxReduction(_aiReductionDb);
        }
        _ducker?.Update(cfg.Ducker);
        _echo?.Update(cfg.Echo);
        _stereo?.Update(cfg.Stereo);
        _delay?.Update(cfg.Delay);
        _reverb?.Update(cfg.Reverb);
        _deesser?.Update(cfg.DeEsser);
        _pitch?.Update(cfg.Pitch);
        _leveler?.Update(cfg.Leveler);
        _modulation?.Update(cfg.Modulation);
        _distortion?.Update(cfg.Distortion);
        _gain?.Update(cfg.Gain);
        _switch?.UpdateSwitch(cfg.Switch);
        _fader?.UpdateFader(cfg.Fader);
    }

    /// <summary>Spectrum analyzer pedals: the current picture (dB per band). Null for other pedals.</summary>
    public float[]? ReadSpectrum() => _spectrum?.Read();

    /// <summary>EQ pedals: the sound's frequencies before and after the EQ, and each band's current gain.</summary>
    public (float[] Before, float[] After, double[] Gains)? ReadEqView(int bands)
    {
        if (_eq == null || _eqBefore == null || _eqAfter == null) return null;
        return (_eqBefore.Read(bands, 20, 20000), _eqAfter.Read(bands, 20, 20000), _eq.CurrentGains());
    }

    /// <summary>Compressor and gate: live level for the expert view. Null for other pedals.</summary>
    public object? ReadMeter()
    {
        if (_comp != null) { var (i, g) = _comp.ReadMeter(); return new { inDb = i, grDb = g }; }
        if (_gate != null) { var (i, o, g) = _gate.ReadMeter(); return new { inDb = i, open = o, gainDb = g }; }
        if (_echo != null) { var (e, d, h) = _echo.ReadMeter(); return new { erleDb = e, delayMs = d, hearing = h }; }
        if (_denoise != null)
            return new
            {
                engine = _engine,
                running = _ai != null ? _engine : NoiseEngines.Basic,
                loading = NoiseEngines.IsAi(_engine) && _ai == null && _aiProblem == null,
                problem = _aiProblem,
                reductionDb = _ai?.LastReductionDb,
            };
        return null;
    }

    /// <summary>Picks up the AI model once it has loaded (it loads in the background; Basic runs meanwhile).</summary>
    private void StartAi()
    {
        var net = AiModels.Get(AiModels.FileFor(_engine), out var problem);
        if (problem != null) { _aiProblem = problem; return; }
        if (net == null) return; // still loading
        try { _ai = new AiDenoiser(net); _ai.SetMaxReduction(_aiReductionDb); }
        catch (Exception e) { _aiProblem = e.Message; }
    }

    /// <summary>Ducker only: the trigger audio for the next block.</summary>
    public void SetSidechain(ReadOnlySpan<float> side)
    {
        _ducker?.SetSidechain(side);
        _echo?.SetSidechain(side);
    }

    public void Process(Span<float> x)
    {
        ApplyPending();
        _echo?.Process(x);
        _gate?.Process(x);
        _eqBefore?.Process(x);
        _eq?.Process(x);
        _eqAfter?.Process(x);
        _comp?.Process(x);
        _limiter?.Process(x);
        if (_denoise != null)
        {
            if (NoiseEngines.IsAi(_engine) && _ai == null && _aiProblem == null) StartAi();
            if (_ai != null) _ai.Process(x); else _denoise.Process(x);
        }
        _ducker?.Process(x);
        _stereo?.Process(x);
        _delay?.Process(x);
        _reverb?.Process(x);
        _deesser?.Process(x);
        _pitch?.Process(x);
        _leveler?.Process(x);
        _modulation?.Process(x);
        _distortion?.Process(x);
        _gain?.Process(x);
        _spectrum?.Process(x);
        _switch?.Process(x);
        _fader?.Process(x);
    }
}

/// <summary>
/// Changes the sample rate of stereo audio (e.g. a 44.1 kHz mic to SoundSocket's 48 kHz).
/// Linear interpolation: simple and fine for voice. Keeps its place between calls.
/// </summary>
public sealed class StereoResampler
{
    private readonly double _step; // input frames per output frame
    private double _pos;           // position in the input, relative to _prev
    private float _prevL, _prevR;
    private float[] _out = new float[4096];

    public StereoResampler(int inRate, int outRate)
    {
        _step = (double)inRate / outRate;
        IsPassThrough = inRate == outRate;
    }

    public bool IsPassThrough { get; }

    /// <summary>Converts a block. The returned span is only valid until the next call.</summary>
    public ReadOnlySpan<float> Process(ReadOnlySpan<float> input)
    {
        if (IsPassThrough) return input;
        int inFrames = input.Length / 2;
        int maxOut = (int)(inFrames / _step) + 2;
        if (_out.Length < maxOut * 2) _out = new float[maxOut * 4];

        int o = 0;
        // _pos runs from 0 (= previous last sample) up to inFrames (= this block's last sample).
        while (_pos < inFrames)
        {
            int i = (int)_pos;           // index of the sample before the point (-1 = _prev)
            double frac = _pos - i;
            float l0 = i == 0 ? _prevL : input[(i - 1) * 2], r0 = i == 0 ? _prevR : input[(i - 1) * 2 + 1];
            float l1 = input[i * 2], r1 = input[i * 2 + 1];
            _out[o * 2] = (float)(l0 + (l1 - l0) * frac);
            _out[o * 2 + 1] = (float)(r0 + (r1 - r0) * frac);
            o++;
            _pos += _step;
        }
        _pos -= inFrames;
        if (inFrames > 0)
        {
            _prevL = input[(inFrames - 1) * 2];
            _prevR = input[(inFrames - 1) * 2 + 1];
        }
        return _out.AsSpan(0, o * 2);
    }
}
