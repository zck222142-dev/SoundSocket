using SoundSocket.Audio;
using SoundSocket.Settings;

namespace SoundSocket.Dsp;

// More effect pedals. All written from the standard audio math.

/// <summary>
/// Reverb: makes it sound like a room or hall. A classic design: 8 "comb" echoes in parallel, then
/// 4 "all-pass" diffusers in a row, per side. The right side is slightly detuned for stereo.
/// </summary>
public sealed class Reverb
{
    private static readonly int[] CombBase = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllPassBase = [556, 441, 341, 225];
    private const int StereoSpread = 23;

    private sealed class Comb
    {
        private readonly float[] _buf;
        private int _i;
        private float _store;
        public float Feedback, Damp;
        public Comb(int size) => _buf = new float[size];
        public float Process(float x)
        {
            float y = _buf[_i];
            _store = y * (1 - Damp) + _store * Damp;  // gentle low-pass inside the loop
            _buf[_i] = x + _store * Feedback;
            if (++_i == _buf.Length) _i = 0;
            return y;
        }
    }

    private sealed class AllPass
    {
        private readonly float[] _buf;
        private int _i;
        public AllPass(int size) => _buf = new float[size];
        public float Process(float x)
        {
            float b = _buf[_i];
            float y = -x + b;
            _buf[_i] = x + b * 0.5f;
            if (++_i == _buf.Length) _i = 0;
            return y;
        }
    }

    private readonly Comb[] _combL, _combR;
    private readonly AllPass[] _apL, _apR;
    private float _wet1, _wet2;

    public Reverb()
    {
        double scale = AudioFormat.SampleRate / 44100.0; // the classic lengths are for 44.1 kHz
        _combL = CombBase.Select(n => new Comb((int)(n * scale))).ToArray();
        _combR = CombBase.Select(n => new Comb((int)((n + StereoSpread) * scale))).ToArray();
        _apL = AllPassBase.Select(n => new AllPass((int)(n * scale))).ToArray();
        _apR = AllPassBase.Select(n => new AllPass((int)((n + StereoSpread) * scale))).ToArray();
        Update(new ReverbConfig());
    }

    public void Update(ReverbConfig c)
    {
        float fb = (float)(Math.Clamp(c.RoomSize, 0, 1) * 0.28 + 0.7);
        float damp = (float)(Math.Clamp(c.Damping, 0, 1) * 0.4);
        foreach (var cb in _combL.Concat(_combR)) { cb.Feedback = fb; cb.Damp = damp; }
        float wet = (float)Math.Clamp(c.Mix, 0, 1) * 3f;
        float width = (float)Math.Clamp(c.Width, 0, 1);
        _wet1 = wet * (width / 2 + 0.5f);
        _wet2 = wet * ((1 - width) / 2);
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            // the tiny constant keeps the echo tails away from "denormal" numbers, which are very slow for the CPU
            float input = (x[i] + x[i + 1]) * 0.015f + 1e-18f;
            float l = 0, r = 0;
            for (int k = 0; k < _combL.Length; k++) { l += _combL[k].Process(input); r += _combR[k].Process(input); }
            for (int k = 0; k < _apL.Length; k++) { l = _apL[k].Process(l); r = _apR[k].Process(r); }
            x[i] += l * _wet1 + r * _wet2;
            x[i + 1] += r * _wet1 + l * _wet2;
        }
    }
}

/// <summary>De-esser: turns the voice down for a moment when harsh "sss" sounds are loud.</summary>
public sealed class DeEsser
{
    private readonly Biquad _detect = new();
    private float _thr, _floor, _env, _gain = 1;
    private readonly float _attack = Db.TimeCoef(1), _release = Db.TimeCoef(60);
    private float[] _side = new float[4096];

    public DeEsser() => Update(new DeEsserConfig());

    public void Update(DeEsserConfig c)
    {
        _detect.Set(EqBandTypes.HighPass, Math.Clamp(c.FreqHz, 2000, 16000), 0.707, 0);
        _thr = Db.ToGain(c.ThresholdDb);
        _floor = Db.ToGain(Math.Clamp(c.AmountDb, -40, 0));
    }

    public void Process(Span<float> x)
    {
        if (_side.Length < x.Length) _side = new float[x.Length * 2];
        var s = _side.AsSpan(0, x.Length);
        x.CopyTo(s);
        _detect.Process(s); // only the "sss" range
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float level = Math.Max(Math.Abs(s[i]), Math.Abs(s[i + 1]));
            _env = level > _env ? level : _env * _release + level * (1 - _release);
            // turn down by how far over the threshold it is, but never below the floor
            float target = _env > _thr ? Math.Max(_floor, _thr / _env) : 1f;
            float coef = target < _gain ? _attack : _release;
            _gain = target + (_gain - target) * coef;
            x[i] *= _gain;
            x[i + 1] *= _gain;
        }
    }
}

/// <summary>
/// Pitch shifter / voice changer: two read heads sweep through a short delay and cross-fade,
/// which raises or lowers pitch without changing speed. "Robot" adds ring modulation.
/// </summary>
public sealed class PitchShifter
{
    private const int Window = 2048; // ~43 ms
    private readonly float[] _bufL = new float[Window * 2], _bufR = new float[Window * 2];
    private int _write;
    private double _d; // delay of head 1, in samples
    private double _ratio = 1;
    private float _mix = 1;
    private bool _robot;
    private double _robotPhase;

    public void Update(PitchConfig c)
    {
        _ratio = Math.Pow(2, Math.Clamp(c.Semitones, -24, 24) / 12.0);
        _mix = (float)Math.Clamp(c.Mix, 0, 1);
        _robot = c.Robot;
    }

    public void Process(Span<float> x)
    {
        int size = _bufL.Length;
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float inL = x[i], inR = x[i + 1];
            _bufL[_write] = inL;
            _bufR[_write] = inR;

            float outL = inL, outR = inR;
            if (_ratio != 1)
            {
                // head delays change by (1 - ratio) per sample, wrapping around the window
                _d += 1 - _ratio;
                if (_d < 0) _d += Window;
                if (_d >= Window) _d -= Window;
                double d2 = _d + Window / 2.0;
                if (d2 >= Window) d2 -= Window;
                // triangle cross-fade: each head is loudest in the middle of its sweep
                float g1 = (float)(1 - Math.Abs(2 * _d / Window - 1));
                float g2 = 1 - g1;
                outL = g1 * Read(_bufL, _d) + g2 * Read(_bufL, d2);
                outR = g1 * Read(_bufR, _d) + g2 * Read(_bufR, d2);
            }
            if (_robot)
            {
                float carrier = (float)Math.Sin(_robotPhase);
                _robotPhase += 2 * Math.PI * 70 / AudioFormat.SampleRate;
                if (_robotPhase > 2 * Math.PI) _robotPhase -= 2 * Math.PI;
                outL *= carrier * 1.4f;
                outR *= carrier * 1.4f;
            }
            x[i] = inL + (outL - inL) * _mix;
            x[i + 1] = inR + (outR - inR) * _mix;
            if (++_write == size) _write = 0;
        }

        float Read(float[] buf, double delay)
        {
            double pos = _write - delay;
            if (pos < 0) pos += size;
            int a = (int)pos;
            int b = a + 1 == size ? 0 : a + 1;
            float frac = (float)(pos - a);
            return buf[a] + (buf[b] - buf[a]) * frac;
        }
    }
}

/// <summary>
/// Leveler (auto-gain): slowly turns quiet audio up and loud audio down toward a target level.
/// Doesn't boost silence, so background noise isn't pumped up.
/// </summary>
public sealed class Leveler
{
    private float _targetDb = -18, _maxBoostDb = 12;
    private float _speedCoef;
    private readonly float _rmsCoef = Db.TimeCoef(300);
    private double _ms = 1e-6; // mean square
    private float _gainDb;

    public Leveler() => Update(new LevelerConfig());

    public float CurrentGainDb => _gainDb;

    public void Update(LevelerConfig c)
    {
        _targetDb = (float)Math.Clamp(c.TargetDb, -40, 0);
        _maxBoostDb = (float)Math.Clamp(c.MaxBoostDb, 0, 30);
        _speedCoef = Db.TimeCoef(Math.Clamp(c.SpeedMs, 50, 10000));
    }

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            double p = (x[i] * x[i] + x[i + 1] * x[i + 1]) * 0.5;
            _ms = _ms * _rmsCoef + p * (1 - _rmsCoef);
            float levelDb = (float)(10 * Math.Log10(_ms + 1e-12));
            if (levelDb > -55) // only adjust when there's real sound
            {
                float want = Math.Clamp(_targetDb - levelDb, -18, _maxBoostDb);
                _gainDb = want + (_gainDb - want) * _speedCoef;
            }
            float g = (float)Math.Pow(10, _gainDb / 20);
            x[i] *= g;
            x[i + 1] *= g;
        }
    }
}

/// <summary>Chorus, flanger and phaser: the classic "swirly" pedals, driven by a slow wave (LFO).</summary>
public sealed class Modulation
{
    private const int MaxDelay = 2400; // 50 ms
    private readonly float[] _bufL = new float[MaxDelay], _bufR = new float[MaxDelay];
    private int _write;
    private double _phase;
    private string _mode = ModulationModes.Chorus;
    private double _rate = 0.8, _depth = 0.5;
    private float _mix = 0.5f, _feedback = 0.3f;
    private float _fbL, _fbR;
    // phaser: 6 all-pass stages per side
    private readonly float[] _apStateL = new float[6], _apStateR = new float[6];

    public void Update(ModulationConfig c)
    {
        _mode = c.Mode ?? ModulationModes.Chorus;
        _rate = Math.Clamp(c.RateHz, 0.02, 10);
        _depth = Math.Clamp(c.Depth, 0, 1);
        _mix = (float)Math.Clamp(c.Mix, 0, 1);
        _feedback = (float)Math.Clamp(c.Feedback, 0, 0.9);
    }

    public void Process(Span<float> x)
    {
        double step = 2 * Math.PI * _rate / AudioFormat.SampleRate;
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            float inL = x[i], inR = x[i + 1];
            double lfoL = Math.Sin(_phase), lfoR = Math.Sin(_phase + Math.PI / 2); // 90° apart for stereo
            _phase += step;
            if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;

            float wetL, wetR;
            if (_mode == ModulationModes.Phaser)
            {
                float fb = _feedback * 0.8f;
                float pl = Phase(inL + _fbL * fb, lfoL, _apStateL);
                float pr = Phase(inR + _fbR * fb, lfoR, _apStateR);
                _fbL = pl; _fbR = pr;
                // feedback makes it ring up to 1/(1-fb) louder: scale back so it never gets louder
                wetL = pl * (1 - fb);
                wetR = pr * (1 - fb);
            }
            else
            {
                bool flanger = _mode == ModulationModes.Flanger;
                double baseMs = flanger ? 1.0 : 15.0, swingMs = flanger ? 4.0 : 7.0;
                double dL = (baseMs + swingMs * _depth * (lfoL + 1) / 2) * AudioFormat.SampleRate / 1000;
                double dR = (baseMs + swingMs * _depth * (lfoR + 1) / 2) * AudioFormat.SampleRate / 1000;
                float dl = Read(_bufL, dL), dr = Read(_bufR, dR);
                float fb = flanger ? _feedback : 0f;
                float wl = inL + dl * fb, wr = inR + dr * fb;
                _bufL[_write] = wl is > -1e-20f and < 1e-20f ? 0 : wl;
                _bufR[_write] = wr is > -1e-20f and < 1e-20f ? 0 : wr;
                if (++_write == MaxDelay) _write = 0;
                wetL = dl * (1 - fb); // same idea: keep the peak level in check
                wetR = dr * (1 - fb);
            }
            x[i] = inL * (1 - _mix * 0.5f) + wetL * _mix;
            x[i + 1] = inR * (1 - _mix * 0.5f) + wetR * _mix;
        }
    }

    private float Read(float[] buf, double delay)
    {
        double pos = _write - delay;
        if (pos < 0) pos += MaxDelay;
        int a = (int)pos;
        int b = a + 1 == MaxDelay ? 0 : a + 1;
        float frac = (float)(pos - a);
        return buf[a] + (buf[b] - buf[a]) * frac;
    }

    private float Phase(float x, double lfo, float[] state)
    {
        // sweep the all-pass corner between ~200 Hz and ~2 kHz (exponentially)
        double f = 200 * Math.Pow(10, (lfo + 1) / 2 * _depth);
        double t = Math.Tan(Math.PI * f / AudioFormat.SampleRate);
        float a = (float)((t - 1) / (t + 1));
        for (int s = 0; s < state.Length; s++)
        {
            float y = a * x + state[s];
            float st = x - a * y;
            state[s] = st is > -1e-20f and < 1e-20f ? 0 : st; // flush denormals
            x = y;
        }
        return x;
    }
}

/// <summary>Distortion: overdrive, fuzz, bitcrusher and "radio" voice.</summary>
public sealed class Distortion
{
    private string _mode = DistortionModes.Overdrive;
    private float _drive = 4, _level = 0.5f, _mix = 1;
    private int _bits = 8, _down = 4, _count;
    private float _holdL, _holdR;
    private readonly Biquad _tone = new();
    private readonly Biquad _radioLow = new(), _radioHigh = new();
    private float[] _dry = new float[4096];

    public Distortion() => Update(new DistortionConfig());

    public void Update(DistortionConfig c)
    {
        _mode = c.Mode ?? DistortionModes.Overdrive;
        _drive = Db.ToGain(Math.Clamp(c.DriveDb, 0, 40));
        _level = Db.ToGain(Math.Clamp(c.LevelDb, -40, 12));
        _mix = (float)Math.Clamp(c.Mix, 0, 1);
        _bits = Math.Clamp(c.Bits, 2, 16);
        _down = Math.Clamp(c.Downsample, 1, 32);
        _tone.Set(EqBandTypes.LowPass, Math.Clamp(c.ToneHz, 500, 20000), 0.707, 0);
        _radioLow.Set(EqBandTypes.HighPass, 400, 0.9, 0);
        _radioHigh.Set(EqBandTypes.LowPass, 3000, 0.9, 0);
    }

    public void Process(Span<float> x)
    {
        if (_dry.Length < x.Length) _dry = new float[x.Length * 2];
        var dry = _dry.AsSpan(0, x.Length);
        x.CopyTo(dry);

        if (_mode == DistortionModes.Radio) { _radioLow.Process(x); _radioHigh.Process(x); }

        float steps = (1 << (_bits - 1)) - 1;
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            if (_mode == DistortionModes.Bitcrush)
            {
                if (_count++ % _down == 0)
                {
                    _holdL = MathF.Round(x[i] * steps) / steps;
                    _holdR = MathF.Round(x[i + 1] * steps) / steps;
                }
                x[i] = _holdL;
                x[i + 1] = _holdR;
            }
            else
            {
                x[i] = Shape(x[i] * _drive);
                x[i + 1] = Shape(x[i + 1] * _drive);
            }
        }
        if (_mode != DistortionModes.Bitcrush) _tone.Process(x);
        for (int i = 0; i < x.Length; i++) x[i] = dry[i] + (x[i] * _level - dry[i]) * _mix;
    }

    private float Shape(float v) => _mode switch
    {
        DistortionModes.Fuzz => Math.Clamp(v > 0 ? v : v * 0.6f, -0.7f, 0.9f), // hard, a bit lopsided
        _ => MathF.Tanh(v),                                                      // smooth overdrive
    };
}

/// <summary>Gain / mixer pedal: a volume knob (wire several things in to mix them).</summary>
public sealed class GainPedal
{
    private float _gain = 1;

    public void Update(GainConfig c)
    {
        _gain = Db.ToGain(Math.Clamp(c.GainDb, -60, 24)) * (c.InvertPhase ? -1 : 1);
    }

    public void Process(Span<float> x)
    {
        if (_gain == 1f) return;
        for (int i = 0; i < x.Length; i++) x[i] *= _gain;
    }
}

/// <summary>Spectrum analyzer: passes audio through and keeps the latest samples for the picture.</summary>
public sealed class SpectrumTap
{
    public const int Size = 4096;
    public const int Bands = 40;
    private readonly float[] _ring = new float[Size];
    private int _pos;

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            _ring[_pos] = (x[i] + x[i + 1]) * 0.5f;
            if (++_pos == Size) _pos = 0;
        }
    }

    /// <summary>Levels (dB) in 40 bands from 30 Hz to 18 kHz. Called from the web thread.</summary>
    public float[] Read() => Read(Bands, 30, 18000);

    /// <summary>Levels (dB) in any number of bands spaced evenly (by octave) between two frequencies.</summary>
    public float[] Read(int bandCount, double loHz, double hiHz)
    {
        int Bands = bandCount;
        int n = Size;
        var re = new double[n];
        var im = new double[n];
        int start = _pos;
        for (int i = 0; i < n; i++)
        {
            double w = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (n - 1))); // Hann window
            re[i] = _ring[(start + i) % n] * w;
        }
        Fft.Transform(re, im, false);

        var bands = new float[Bands];
        double lo = Math.Log(loHz), hi = Math.Log(hiHz);
        for (int b = 0; b < Bands; b++)
        {
            double f1 = Math.Exp(lo + (hi - lo) * b / Bands), f2 = Math.Exp(lo + (hi - lo) * (b + 1) / Bands);
            int k1 = Math.Max(1, (int)(f1 * n / AudioFormat.SampleRate));
            int k2 = Math.Max(k1 + 1, (int)(f2 * n / AudioFormat.SampleRate));
            double peak = 0;
            for (int k = k1; k < k2 && k < n / 2; k++) peak = Math.Max(peak, re[k] * re[k] + im[k] * im[k]);
            // scale so a full-level sine reads about 0 dB
            bands[b] = (float)(10 * Math.Log10(peak + 1e-20) - 20 * Math.Log10(n / 4.0));
        }
        return bands;
    }
}

/// <summary>
/// Switch and Slider pedals: a volume that glides smoothly to its target (so switching never clicks).
/// Switch: target is 100% or 0%. Slider: target is the fader level (with a natural-feeling curve).
/// </summary>
public sealed class SmoothGain
{
    private float _target = 1, _current = 1, _coef;

    public void UpdateSwitch(SwitchConfig c)
    {
        _target = c.On || c.Mode == SwitchModes.FlipFlop ? 1f : 0f; // flip/flop: the wires switch, not the pedal
        _coef = Db.TimeCoef(Math.Clamp(c.FadeMs, 1, 2000) / 4); // ~fully there after FadeMs
    }

    public void UpdateFader(FaderConfig c)
    {
        double level = Math.Clamp(c.Level, 0, 1);
        // Squared curve: the fader feels even to the ear (half way ≈ -12 dB, not -6 dB).
        _target = (float)(level * level);
        _coef = Db.TimeCoef(Math.Clamp(c.GlideMs, 1, 5000) / 4);
    }

    public float Current => _current;

    public void Process(Span<float> x)
    {
        if (_current == _target)
        {
            if (_target == 1f) return;
            if (_target == 0f) { x.Clear(); return; }
            for (int i = 0; i < x.Length; i++) x[i] *= _target;
            return;
        }
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            _current = _target + (_current - _target) * _coef;
            if (Math.Abs(_current - _target) < 1e-4f) _current = _target;
            x[i] *= _current;
            x[i + 1] *= _current;
        }
    }
}
