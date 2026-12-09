using SoundSocket.Audio;
using SoundSocket.Settings;

namespace SoundSocket.Dsp;

/// <summary>
/// Echo canceller: removes the sound of your speakers from your mic.
///
/// The main input is the mic. The second input ("speakers") gets a copy of what's being sent
/// to the speakers. The pedal learns how that sound comes back into the mic (the room's echo,
/// including the delay) and subtracts it.
///
/// How it works:
///  1. An adaptive filter learns the echo. It's split into blocks of 256 samples (5.3 ms) and done
///     with FFTs ("partitioned frequency-domain adaptive filter"), so it can cover up to 500 ms.
///  2. Two copies of the filter: a "learner" that adapts all the time, and the one you hear, which
///     only copies the learner when the learner is clearly better. When you and a friend talk at
///     the same time the learner gets confused, but what you hear isn't affected; if the learner
///     goes badly wrong it's reset from the good copy.
///  3. A clean-up stage turns down whatever echo is left in each frequency band, by how much
///     echo is expected there (Suppression).
/// Output is mono (mics are mono). Delay: about 11 ms.
/// </summary>
public sealed class EchoCanceller
{
    private const int N = 256, M = 2 * N, Bins = N + 1;

    private int _parts;                               // filter length in blocks
    private double[][] _xr = [], _xi = [];            // speaker spectra, newest at _head
    private int _head;
    private double[][] _fgR = [], _fgI = [], _bgR = [], _bgI = []; // the filter you hear, and the learner
    private readonly double[] _xTime = new double[M];
    private readonly double[] _re = new double[M], _im = new double[M];
    private readonly double[] _yr = new double[Bins], _yi = new double[Bins];
    private readonly double[] _px = new double[Bins];  // speaker power per band (for step size)

    private readonly float[] _mic = new float[N], _ref = new float[N];
    private int _fill;
    private float[] _side = [];
    private int _sideLen;

    // clean-up stage (50% overlapping frames of 512 with a sqrt-Hann window)
    private readonly double[] _win = new double[M];
    private readonly double[] _eHist = new double[M], _yHist = new double[M];
    private readonly double[] _ola = new double[N];
    private readonly double[] _gain = new double[Bins];
    private readonly float[] _out = new float[N];
    private int _outPos;
    private double _ratioAvg = 1;
    private double _leak = 1;   // leftover echo ÷ echo; 1 = hasn't learned the room yet
    private double _strength = 0.5, _floor = 0.1;
    private readonly double[] _yfgBlock = new double[N], _efgBlock = new double[N];
    private readonly double[] _er = new double[M], _ei = new double[M], _ur = new double[M], _ui = new double[M];

    private double _sfg = 1e-9, _sbg = 1e-9;          // recent error energy of each filter
    private int _constrain;                           // which blocks get their filter tidied next
    private double _micPow, _errPow;                  // for "echo removed" (dB)
    private volatile float _erleDb, _delayMs;
    private volatile bool _hearing;                   // speakers playing right now
    private int _configuredMs = -1;

    public EchoCanceller()
    {
        for (int n = 0; n < M; n++) _win[n] = Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * n / M));
        Array.Fill(_gain, 1.0);
        Update(new EchoConfig());
    }

    public void Update(EchoConfig c)
    {
        _strength = Math.Clamp(c.Suppression, 0, 1);
        _floor = Db.ToGain(-30 * _strength); // strongest: leftovers can be turned down by 30 dB
        if (c.MaxDelayMs != _configuredMs) Resize(c.MaxDelayMs);
    }

    private void Resize(int ms)
    {
        _configuredMs = ms;
        _parts = Math.Max(4, (int)Math.Ceiling(ms * 0.001 * AudioFormat.SampleRate / N));
        double[][] Make() => Enumerable.Range(0, _parts).Select(_ => new double[Bins]).ToArray();
        _xr = Make(); _xi = Make();
        _fgR = Make(); _fgI = Make(); _bgR = Make(); _bgI = Make();
        _head = 0;
        _sfg = _sbg = 1e-9;
    }

    /// <summary>The speakers' sound for the next Process call (same length).</summary>
    public void SetSidechain(ReadOnlySpan<float> side)
    {
        if (_side.Length < side.Length) _side = new float[side.Length * 2];
        side.CopyTo(_side);
        _sideLen = side.Length;
    }

    /// <summary>For the pedal's display.</summary>
    public (float ErleDb, float DelayMs, bool Hearing) ReadMeter() => (_erleDb, _delayMs, _hearing);

    public void Process(Span<float> x)
    {
        for (int i = 0; i + 1 < x.Length; i += 2)
        {
            _mic[_fill] = 0.5f * (x[i] + x[i + 1]);
            _ref[_fill] = i + 1 < _sideLen ? 0.5f * (_side[i] + _side[i + 1]) : 0f;
            float y = _out[_fill];
            x[i] = y;
            x[i + 1] = y;
            if (++_fill == N)
            {
                _fill = 0;
                ProcessBlock();
            }
        }
        _sideLen = 0; // used up: if no new speaker sound comes, treat it as silence
    }

    private void ProcessBlock()
    {
        // 1. Newest speaker spectrum: FFT of the last two blocks (overlap-save).
        Array.Copy(_xTime, N, _xTime, 0, N);
        double refPow = 0, micPow = 0;
        for (int n = 0; n < N; n++) { _xTime[N + n] = _ref[n]; refPow += _ref[n] * _ref[n]; micPow += _mic[n] * _mic[n]; }
        refPow /= N; micPow /= N;
        Array.Copy(_xTime, _re, M);
        Array.Clear(_im);
        Fft.Transform(_re, _im, false);
        _head = (_head + 1) % _parts;
        var hr = _xr[_head]; var hi = _xi[_head];
        bool hearing = refPow > 1e-8; // speakers playing (about -80 dB)
        _hearing = hearing;
        double pxMean = 0;
        for (int k = 0; k < Bins; k++)
        {
            hr[k] = _re[k]; hi[k] = _im[k];
            // Speaker loudness per band. Not updated during silence: otherwise it fades away, and the
            // first sound after a pause would make the filter jump wildly.
            if (hearing) _px[k] = 0.85 * _px[k] + 0.15 * (_re[k] * _re[k] + _im[k] * _im[k]);
            pxMean += _px[k];
        }
        pxMean /= Bins;

        // 2. What each filter thinks the echo is, and what's left after removing it.
        Estimate(_fgR, _fgI, _yfgBlock);
        var ybg = _ur; // reuse: time-domain learner estimate in _ur[0..N)
        Estimate(_bgR, _bgI, ybg);
        double efgPow = 0, ebgPow = 0;
        for (int n = 0; n < N; n++)
        {
            _efgBlock[n] = _mic[n] - _yfgBlock[n];
            efgPow += _efgBlock[n] * _efgBlock[n];
            double eb = _mic[n] - ybg[n];
            _er[N + n] = eb; // learner's error, for its update
            ebgPow += eb * eb;
        }

        // Talking at the same time? Then what's left is much louder than the usual leftover echo.
        // (Only once it has learned the room; before that everything looks like that.)
        // Only judged when there's an echo estimate to compare with (a silent or gated mic, or a
        // filter that hasn't learned anything yet, would otherwise look like "no echo left at all").
        double yPow = SumSq(_yfgBlock);
        bool hasEstimate = yPow > 1e-7 * N;
        double ratio = hasEstimate ? efgPow / yPow : 1;
        bool bothTalking = hearing && hasEstimate && _leak < 0.3 && ratio > 8 * _leak;

        // 3. The learner adapts (only while the speakers are playing; very slowly while you both talk,
        //    so it doesn't start learning your voice as if it were echo).
        if (hearing)
        {
            Array.Clear(_er, 0, N);
            Array.Clear(_ei);
            Fft.Transform(_er, _ei, false);
            double mu = bothTalking ? 0.04 : 0.8;
            // Step size per band: big where the speakers are quiet, small where loud ("normalized").
            // max(...) with this block's own power stops a sudden loud start from making it jump;
            // the small extra term keeps nearly-silent bands from getting huge steps.
            var step = _yr; // reuse as scratch (Estimate is done for this block)
            for (int k = 0; k < Bins; k++)
            {
                double now = hr[k] * hr[k] + hi[k] * hi[k];
                step[k] = mu / (_parts * Math.Max(_px[k], now) + 0.01 * _parts * pxMean + 1e-9);
            }
            for (int p = 0; p < _parts; p++)
            {
                int xi = (_head - p + _parts) % _parts;
                var xr = _xr[xi]; var xim = _xi[xi]; var wr = _bgR[p]; var wi = _bgI[p];
                for (int k = 0; k < Bins; k++)
                {
                    // W += step × conj(X) × E
                    wr[k] += step[k] * (xr[k] * _er[k] + xim[k] * _ei[k]);
                    wi[k] += step[k] * (xr[k] * _ei[k] - xim[k] * _er[k]);
                }
            }
            // Keep two blocks' filters "causal" per round (doing all every time costs too much).
            for (int c = 0; c < 2; c++) { Constrain(_bgR[_constrain], _bgI[_constrain]); _constrain = (_constrain + 1) % _parts; }
        }

        // 4. The filter you hear takes the learner's work only when it's clearly better;
        //    a learner that went wrong (e.g. both people talking) is reset from the good one.
        _sfg = 0.8 * _sfg + efgPow;
        _sbg = 0.8 * _sbg + ebgPow;
        if (hearing && !bothTalking && _sbg < 0.7 * _sfg)
        {
            Copy(_bgR, _fgR); Copy(_bgI, _fgI);
            _sfg = _sbg;
        }
        else if (_sbg > 6 * _sfg + 1e-7)
        {
            Copy(_fgR, _bgR); Copy(_fgI, _bgI);
            _sbg = _sfg;
        }

        // How much echo is removed, and the echo's delay (for the display).
        if (hearing)
        {
            _micPow = 0.95 * _micPow + 0.05 * micPow;
            _errPow = 0.95 * _errPow + 0.05 * efgPow / N;
            _erleDb = (float)Math.Clamp(10 * Math.Log10((_micPow + 1e-12) / (_errPow + 1e-12)), 0, 60);
            if ((_constrain & 15) == 0) _delayMs = (float)(PeakBlock() * N * 1000.0 / AudioFormat.SampleRate);
            // Leftover echo estimate: follows the (smoothed) ratio down, rises only slowly, so talking
            // over them doesn't raise it much and one odd block doesn't drop it.
            if (hasEstimate)
            {
                _ratioAvg = 0.8 * _ratioAvg + 0.2 * ratio;
                _leak = Math.Clamp(Math.Min(_leak * 1.002, _ratioAvg), 0.002, 1);
            }
        }

        // 5. Clean-up stage → output.
        PostFilter();
    }

    private static double SumSq(double[] a) { double s = 0; foreach (var v in a) s += v * v; return s; }

    /// <summary>Time-domain echo estimate (N samples) from a filter and the speaker history.</summary>
    private void Estimate(double[][] wR, double[][] wI, double[] outp)
    {
        Array.Clear(_yr); Array.Clear(_yi);
        for (int p = 0; p < _parts; p++)
        {
            int xi = (_head - p + _parts) % _parts;
            var xr = _xr[xi]; var xim = _xi[xi]; var wr = wR[p]; var wi = wI[p];
            for (int k = 0; k < Bins; k++)
            {
                _yr[k] += wr[k] * xr[k] - wi[k] * xim[k];
                _yi[k] += wr[k] * xim[k] + wi[k] * xr[k];
            }
        }
        for (int k = 0; k < Bins; k++) { _re[k] = _yr[k]; _im[k] = _yi[k]; }
        for (int k = Bins; k < M; k++) { _re[k] = _yr[M - k]; _im[k] = -_yi[M - k]; } // mirror (real signal)
        Fft.Transform(_re, _im, true);
        for (int n = 0; n < N; n++) outp[n] = _re[N + n];
    }

    /// <summary>Makes one block's filter causal: its impulse response may only use the first half.</summary>
    private void Constrain(double[] wr, double[] wi)
    {
        for (int k = 0; k < Bins; k++) { _re[k] = wr[k]; _im[k] = wi[k]; }
        for (int k = Bins; k < M; k++) { _re[k] = wr[M - k]; _im[k] = -wi[M - k]; }
        Fft.Transform(_re, _im, true);
        for (int n = N; n < M; n++) _re[n] = 0;
        Array.Clear(_im);
        Fft.Transform(_re, _im, false);
        for (int k = 0; k < Bins; k++) { wr[k] = _re[k]; wi[k] = _im[k]; }
    }

    private static void Copy(double[][] from, double[][] to)
    {
        for (int p = 0; p < from.Length; p++) Array.Copy(from[p], to[p], from[p].Length);
    }

    private int PeakBlock()
    {
        int best = 0; double bestE = -1;
        for (int p = 0; p < _parts; p++)
        {
            double e = 0;
            for (int k = 0; k < Bins; k++) e += _fgR[p][k] * _fgR[p][k] + _fgI[p][k] * _fgI[p][k];
            if (e > bestE) { bestE = e; best = p; }
        }
        return best;
    }

    /// <summary>Turns down leftover echo per band, then overlap-adds to the output.</summary>
    private void PostFilter()
    {
        Array.Copy(_eHist, N, _eHist, 0, N);
        Array.Copy(_yHist, N, _yHist, 0, N);
        Array.Copy(_efgBlock, 0, _eHist, N, N);
        Array.Copy(_yfgBlock, 0, _yHist, N, N);
        for (int n = 0; n < M; n++)
        {
            _er[n] = _eHist[n] * _win[n]; _ei[n] = 0;
            _ur[n] = _yHist[n] * _win[n]; _ui[n] = 0;
        }
        Fft.Transform(_er, _ei, false);
        if (_strength > 0 && _hearing)
            Fft.Transform(_ur, _ui, false);
        for (int k = 0; k < Bins; k++)
        {
            double g = 1;
            if (_strength > 0 && _hearing)
            {
                double echo = (_ur[k] * _ur[k] + _ui[k] * _ui[k]) * _leak * (1 + 3 * _strength);
                double err = _er[k] * _er[k] + _ei[k] * _ei[k] + 1e-12;
                g = Math.Max(_floor, 1 - echo / err);
            }
            // turn down fast, come back a little slower (fewer "watery" sounds)
            _gain[k] = g < _gain[k] ? g : 0.6 * _gain[k] + 0.4 * g;
            _er[k] *= _gain[k]; _ei[k] *= _gain[k];
        }
        for (int k = Bins; k < M; k++) { _er[k] = _er[M - k]; _ei[k] = -_ei[M - k]; }
        Fft.Transform(_er, _ei, true);
        for (int n = 0; n < N; n++)
        {
            _out[n] = (float)(_ola[n] + _er[n] * _win[n]);
            _ola[n] = _er[N + n] * _win[N + n];
        }
        _outPos = 0;
    }
}
