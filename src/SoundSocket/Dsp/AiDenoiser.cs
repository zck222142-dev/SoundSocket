using SoundSocket.Audio;
using SoundSocket.Platform;
using SoundSocket.Settings;

namespace SoundSocket.Dsp;

/// <summary>
/// The AI noise removal engines for the Noise suppression pedal. The model (e.g. Microsoft's NSNet2)
/// listens to 20 ms of sound at a time, 100 times a second, and says for each of 513 frequency bands
/// how much of it is voice (keep) and how much is noise (turn down).
/// </summary>
public static class AiModels
{
    public const string Nsnet2File = "nsnet2-20ms-48k-baseline.onnx";
    public const string Ssns1File = "ssns-1.onnx";
    public const string Ssns2File = "ssns-2.onnx";

    /// <summary>The model file for an AI engine.</summary>
    public static string FileFor(string engine) => engine switch
    {
        NoiseEngines.Ssns1 => Ssns1File,
        NoiseEngines.Ssns2 => Ssns2File,
        _ => Nsnet2File,
    };

    private static readonly object Lock = new();
    private static readonly Dictionary<string, Task<MaskNet>> Loading = [];

    public static string ModelPath(string file) => Path.Combine(AppContext.BaseDirectory, "Models", file);

    /// <summary>
    /// The model, once it's loaded (null until then). Loading starts on first ask and runs in the
    /// background, so the audio never waits for the 25 MB file. All pedals share one copy.
    /// </summary>
    public static MaskNet? Get(string file, out string? problem)
    {
        Task<MaskNet> t;
        lock (Lock)
        {
            if (!Loading.TryGetValue(file, out t!))
            {
                t = Task.Run(() =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var net = MaskNet.Load(ModelPath(file));
                    Log.Info($"AI noise model {file}: {net.Parameters / 1e6:0.0}M numbers, loaded in {sw.ElapsedMilliseconds} ms");
                    return net;
                });
                Loading[file] = t;
            }
        }
        if (t.IsCompletedSuccessfully) { problem = null; return t.Result; }
        problem = t.IsFaulted
            ? $"The AI noise model couldn't be loaded ({t.Exception?.GetBaseException().Message}). Using Basic instead."
            : null;
        if (t.IsFaulted) Log.Warn(problem!);
        return null;
    }
}

/// <summary>
/// Runs a 48 kHz mask model on live stereo audio. Both channels get the same gains (worked out from
/// their mix), so the stereo picture stays put. Adds 30 ms of delay (measured on the real build).
/// </summary>
public sealed class AiDenoiser
{
    private const int N = 960, H = 480, NFft = 1024, Bins = NFft / 2 + 1;

    /// <summary>Delay this effect adds, in samples per channel.</summary>
    public const int Latency = N + H;

    private readonly MaskNet _net;
    private readonly MaskNet.State _state;
    private readonly double[] _win = new double[N];
    private readonly float[] _histL = new float[N], _histR = new float[N];
    private readonly float[] _hopL = new float[H], _hopR = new float[H];
    private readonly float[] _outL = new float[H], _outR = new float[H];
    private readonly double[] _olaL = new double[N], _olaR = new double[N];
    private readonly double[] _re = new double[NFft], _im = new double[NFft];
    private readonly float[] _feat = new float[Bins], _gain = new float[Bins];
    private float _floor = 0.001f;
    private int _pos;
    private int _silentFrames;

    public AiDenoiser(MaskNet net)
    {
        if (net.InputSize != Bins || net.OutputSize != Bins)
            throw new InvalidDataException($"The model takes {net.InputSize} bands; 48 kHz needs {Bins}.");
        _net = net;
        _state = net.CreateState();
        // Square root of a Hann window (periodic), used both ways: together they add up to exactly 1.
        for (int n = 0; n < N; n++) _win[n] = Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * n / N));
    }

    /// <summary>The most it will turn noise down by (dB, negative).</summary>
    public void SetMaxReduction(double db) => _floor = (float)Math.Pow(10, Math.Clamp(db, -80, 0) / 20);

    /// <summary>What it's doing right now: how much it turned the sound down on average (dB).</summary>
    public double? LastReductionDb { get; private set; }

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

        // Both channels in one FFT: left in the real part, right in the imaginary part.
        for (int n = 0; n < N; n++) { _re[n] = _histL[n] * _win[n]; _im[n] = _histR[n] * _win[n]; }
        Array.Clear(_re, N, NFft - N); Array.Clear(_im, N, NFft - N);
        Fft.Transform(_re, _im, false);

        // Split them apart and make the model's input: loudness (log power) of the mix in each band.
        // NSNet2 was trained on one channel, so it gets the mid (average) of left and right.
        double peak = 0;
        for (int k = 0; k < Bins; k++)
        {
            int m = (NFft - k) & (NFft - 1);
            double lr = 0.5 * (_re[k] + _re[m]), li = 0.5 * (_im[k] - _im[m]);  // left
            double rr = 0.5 * (_im[k] + _im[m]), ri = 0.5 * (_re[m] - _re[k]);  // right
            double mr = 0.5 * (lr + rr), mi = 0.5 * (li + ri);
            double p = mr * mr + mi * mi;
            if (p > peak) peak = p;
            _feat[k] = (float)Math.Log10(Math.Max(p, 1e-12));
        }

        // Digital silence: nothing to clean, and the model has nothing to learn from.
        if (peak < 1e-14) { _silentFrames++; Array.Fill(_gain, 1f); LastReductionDb = null; }
        else
        {
            _silentFrames = 0;
            _net.Run(_state, _feat, _gain);
            for (int k = 0; k < Bins; k++)
            {
                float g = _gain[k];
                if (!float.IsFinite(g)) { _state.Reset(); Array.Fill(_gain, 1f); break; } // never let a bad number through
                _gain[k] = g < _floor ? _floor : g > 1 ? 1 : g;
            }
        }
        if (_silentFrames > 50) _state.Reset(); // after half a second of silence, start fresh

        // Apply the same gain to both channels. The gains are real and symmetric, so one inverse FFT
        // still gives left (real part) and right (imaginary part).
        double sum = 0;
        for (int k = 0; k < Bins; k++)
        {
            double g = _gain[k];
            sum += g;
            _re[k] *= g; _im[k] *= g;
            if (k > 0 && k < NFft / 2) { int m = NFft - k; _re[m] *= g; _im[m] *= g; }
        }
        if (_silentFrames == 0) LastReductionDb = 20 * Math.Log10(Math.Max(sum / Bins, 1e-6));
        Fft.Transform(_re, _im, true);

        for (int n = 0; n < N; n++)
        {
            _olaL[n] += _re[n] * _win[n];
            _olaR[n] += _im[n] * _win[n];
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
