using SoundSocket.Audio;
using SoundSocket.Settings;

namespace SoundSocket.Dsp;

/// <summary>
/// The Equalizer pedal. Basic mode: a list of bands (bell, shelves, 12 dB/oct cuts).
/// Expert mode adds steeper cuts (6–48 dB/oct), notch and band-pass bands, bands that only
/// change the left/right/mid/side, dynamic bands (only act when that range gets loud),
/// solo (listen to one band) and an output gain.
/// </summary>
public sealed class Equalizer
{
    private const int Chunk = 64; // frames between updates of dynamic bands (~1.3 ms)

    private sealed class Band
    {
        public EqBand Cfg = new();
        public Biquad[] Sections = [];
        public string[] Types = [];
        public double[] Qs = [];
        public bool On, Dynamic;
        public int Mode; // 0 stereo, 1 left, 2 right, 3 mid, 4 side
        public readonly Biquad Detect = new();
        public float Env;
        public double Amount;            // dynamic: 0 = no change, 1 = the band's full gain
        public double AppliedDb = double.NaN;
        public float Attack, Release;
    }

    private Band[] _bands = [];
    private Biquad[] _solo = [];
    private float _out = 1;
    private float[] _scratch = new float[Chunk * 2];
    private float[] _dry = new float[Chunk * 2];

    public void Update(EqConfig cfg)
    {
        bool expert = cfg.Expert;
        var list = cfg.Bands;
        if (_bands.Length != list.Count)
        {
            var nb = new Band[list.Count];
            for (int i = 0; i < nb.Length; i++) nb[i] = i < _bands.Length ? _bands[i] : new Band();
            _bands = nb;
        }
        var solo = new List<Biquad>();
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            var band = _bands[i];
            int slope = expert && EqBandTypes.IsCut(b.Type) ? b.Slope : 12;
            Layout(b.Type, slope, b.Q, out var types, out var qs);
            if (band.Sections.Length != types.Length)
            {
                var secs = new Biquad[types.Length];
                for (int k = 0; k < secs.Length; k++) secs[k] = k < band.Sections.Length ? band.Sections[k] : new Biquad();
                band.Sections = secs;
            }
            band.Types = types;
            band.Qs = qs;
            band.Cfg = b;
            band.Dynamic = expert && b.Dynamic && HasGain(b.Type);
            band.Mode = expert ? Array.IndexOf(EqChannels.All, b.Channel) : 0;
            if (band.Mode < 0) band.Mode = 0;
            double chunkRate = AudioFormat.SampleRate / (double)Chunk;
            band.Attack = Db.TimeCoef(b.AttackMs, chunkRate);
            band.Release = Db.TimeCoef(b.ReleaseMs, chunkRate);
            band.Detect.Set(EqBandTypes.BandPass, b.Freq, Math.Max(0.5, Math.Min(b.Q, 8)), 0);
            band.On = b.Enabled && (!HasGain(b.Type) || Math.Abs(b.GainDb) > 0.01);
            if (band.Dynamic) band.AppliedDb = double.NaN; // set while running
            else SetGain(band, b.GainDb);

            if (expert && b.Enabled && b.Solo)
            {
                var f = new Biquad();
                f.Set(EqBandTypes.BandPass, b.Freq, EqBandTypes.IsCut(b.Type) ? 0.7 : Math.Max(0.3, b.Q), 0);
                solo.Add(f);
            }
        }
        _solo = solo.ToArray();
        _out = expert ? Db.ToGain(cfg.OutputDb) : 1f;
    }

    private static bool HasGain(string type) => type is EqBandTypes.Peak or EqBandTypes.LowShelf or EqBandTypes.HighShelf;

    /// <summary>
    /// The filter sections for a band. Cuts steeper than 12 dB/oct are Butterworth cascades
    /// (with a first-order section for 6 and 18); the band's Q sets the resonance of the last one.
    /// </summary>
    internal static void Layout(string type, int slope, double q, out string[] types, out double[] qs)
    {
        if (!EqBandTypes.IsCut(type)) { types = [type]; qs = [q]; return; }
        int order = Math.Clamp(slope / 6, 1, 8);
        var t = new List<string>();
        var qq = new List<double>();
        if (order % 2 == 1)
        {
            t.Add(type == EqBandTypes.HighPass ? Biquad.HighPass1 : Biquad.LowPass1);
            qq.Add(0.707);
        }
        int pairs = order / 2;
        for (int k = 1; k <= pairs; k++)
        {
            double angle = order % 2 == 0 ? (2 * k - 1) * Math.PI / (2 * order) : k * Math.PI / order;
            t.Add(type);
            qq.Add(1 / (2 * Math.Cos(angle)));
        }
        if (pairs > 0) qq[^1] *= q / 0.7071; // resonance on the sharpest section
        types = t.ToArray();
        qs = qq.ToArray();
    }

    private static void SetGain(Band band, double gainDb)
    {
        for (int k = 0; k < band.Sections.Length; k++)
            band.Sections[k].Set(band.Types[k], band.Cfg.Freq, band.Qs[k], gainDb);
        band.AppliedDb = gainDb;
    }

    /// <summary>The gain each band is using right now (dynamic bands move). For the editor.</summary>
    public double[] CurrentGains()
    {
        var bands = _bands;
        var g = new double[bands.Length];
        for (int i = 0; i < bands.Length; i++)
            g[i] = bands[i].Dynamic ? (double.IsNaN(bands[i].AppliedDb) ? 0 : bands[i].AppliedDb) : bands[i].Cfg.GainDb;
        return g;
    }

    public void Process(Span<float> x)
    {
        bool any = _solo.Length > 0 || _out != 1f;
        foreach (var b in _bands) if (b.On) { any = true; break; }
        if (!any) return;
        for (int off = 0; off < x.Length; off += Chunk * 2)
            ProcessChunk(x.Slice(off, Math.Min(Chunk * 2, x.Length - off)));
    }

    private void ProcessChunk(Span<float> c)
    {
        if (_solo.Length > 0)
        {
            // Solo: hear only the soloed bands' frequencies.
            var dry = _dry.AsSpan(0, c.Length);
            var tmp = _scratch.AsSpan(0, c.Length);
            c.CopyTo(dry);
            c.Clear();
            foreach (var f in _solo)
            {
                dry.CopyTo(tmp);
                f.Process(tmp);
                for (int i = 0; i < c.Length; i++) c[i] += tmp[i];
            }
        }
        else
        {
            foreach (var band in _bands)
            {
                if (!band.On) continue;
                if (band.Dynamic) UpdateDynamic(band, c);
                Apply(band, c);
            }
        }
        if (_out != 1f) for (int i = 0; i < c.Length; i++) c[i] *= _out;
    }

    private void UpdateDynamic(Band band, Span<float> c)
    {
        var tmp = _scratch.AsSpan(0, c.Length);
        c.CopyTo(tmp);
        band.Detect.Process(tmp);
        float level = 0;
        foreach (var v in tmp) level = Math.Max(level, Math.Abs(v));
        band.Env = Math.Max(level, band.Env * 0.85f);
        double over = Db.FromGain(band.Env) - band.Cfg.ThresholdDb;
        double target = Math.Clamp(over / 10.0, 0, 1); // full gain once 10 dB over the threshold
        double coef = target > band.Amount ? band.Attack : band.Release;
        band.Amount = target + (band.Amount - target) * coef;
        double g = band.Cfg.GainDb * band.Amount;
        if (double.IsNaN(band.AppliedDb) || Math.Abs(g - band.AppliedDb) > 0.05) SetGain(band, g);
    }

    private static void Apply(Band band, Span<float> c)
    {
        switch (band.Mode)
        {
            case 1: foreach (var s in band.Sections) s.ProcessChannel(c, 0); break;
            case 2: foreach (var s in band.Sections) s.ProcessChannel(c, 1); break;
            case 3:
            case 4:
                ToMidSide(c);
                foreach (var s in band.Sections) s.ProcessChannel(c, band.Mode == 3 ? 0 : 1);
                FromMidSide(c);
                break;
            default: foreach (var s in band.Sections) s.Process(c); break;
        }
    }

    private static void ToMidSide(Span<float> c)
    {
        for (int i = 0; i + 1 < c.Length; i += 2)
        {
            float l = c[i], r = c[i + 1];
            c[i] = (l + r) * 0.5f;
            c[i + 1] = (l - r) * 0.5f;
        }
    }

    private static void FromMidSide(Span<float> c)
    {
        for (int i = 0; i + 1 < c.Length; i += 2)
        {
            float m = c[i], s = c[i + 1];
            c[i] = m + s;
            c[i + 1] = m - s;
        }
    }
}
