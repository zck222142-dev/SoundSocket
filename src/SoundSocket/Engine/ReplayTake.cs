using SoundSocket.Audio;

namespace SoundSocket.Engine;

/// <summary>How a grabbed replay is trimmed and shaped before it's played or saved.</summary>
public sealed class ReplayEdit
{
    /// <summary>Where it starts, in seconds from the start of the grab.</summary>
    public double Start { get; set; }
    /// <summary>Where it ends, in seconds. 0 or less = the very end.</summary>
    public double End { get; set; }
    public double GainDb { get; set; }
    public double FadeInMs { get; set; }
    public double FadeOutMs { get; set; }

    /// <summary>Puts every value in a safe range for a take this long.</summary>
    public ReplayEdit Clamped(double seconds)
    {
        static double Ok(double v, double lo, double hi) => double.IsFinite(v) ? Math.Clamp(v, lo, hi) : lo;
        double end = End <= 0 || !double.IsFinite(End) ? seconds : Math.Min(End, seconds);
        double start = Ok(Start, 0, Math.Max(0, end - 0.05));
        end = Math.Max(end, Math.Min(seconds, start + 0.05)); // at least 50 ms
        double len = (end - start) * 1000;
        double fin = Ok(FadeInMs, 0, len), fout = Ok(FadeOutMs, 0, len);
        if (fin + fout > len) { double k = len / (fin + fout); fin *= k; fout *= k; }
        return new ReplayEdit { Start = start, End = end, GainDb = Ok(GainDb, -60, 24), FadeInMs = fin, FadeOutMs = fout };
    }
}

/// <summary>
/// A copy of an Instant replay's audio, taken when you press Grab (or play it without grabbing first).
/// The replay keeps recording; this copy stays put so you can trim it, play it out and save it.
/// </summary>
public sealed class ReplayTake
{
    private const int Ch = AudioFormat.Channels;
    private const int Rate = AudioFormat.SampleRate;

    /// <summary>Interleaved stereo 16-bit (half the memory of floats).</summary>
    public short[] Data { get; }
    public DateTime GrabbedAt { get; } = DateTime.Now;
    public ReplayEdit Edit { get; set; } = new();
    /// <summary>Bumped on every grab, so the window knows to redraw the waveform.</summary>
    public int Version { get; init; }

    public ReplayTake(short[] data) => Data = data;

    public double Seconds => Data.Length / (double)(Rate * Ch);

    /// <summary>The trimmed part with volume and fades applied, ready to play (interleaved stereo floats).</summary>
    public float[] Render(ReplayEdit? edit = null)
    {
        var e = (edit ?? Edit).Clamped(Seconds);
        int a = (int)(e.Start * Rate), b = (int)(e.End * Rate);
        a = Math.Clamp(a, 0, Data.Length / Ch); b = Math.Clamp(b, a, Data.Length / Ch);
        int frames = b - a;
        var outp = new float[frames * Ch];
        float gain = (float)Math.Pow(10, e.GainDb / 20);
        int fin = (int)(e.FadeInMs / 1000 * Rate), fout = (int)(e.FadeOutMs / 1000 * Rate);
        for (int f = 0; f < frames; f++)
        {
            float g = gain;
            if (f < fin) g *= Curve(f / (float)fin);
            int fromEnd = frames - 1 - f;
            if (fromEnd < fout) g *= Curve(fromEnd / (float)fout);
            for (int c = 0; c < Ch; c++)
            {
                float v = Data[(a + f) * Ch + c] / 32768f * g;
                outp[f * Ch + c] = v > 1f ? 1f : v < -1f ? -1f : v;
            }
        }
        return outp;
    }

    // An equal-power style fade: sounds smoother than a straight line.
    private static float Curve(float x) => (float)Math.Sin(x * Math.PI / 2);

    /// <summary>Waveform picture: for each of <paramref name="count"/> slices, the loudest peak (0..1).</summary>
    public float[] Peaks(int count)
    {
        count = Math.Clamp(count, 10, 4000);
        var p = new float[count];
        int frames = Data.Length / Ch;
        if (frames == 0) return p;
        for (int i = 0; i < count; i++)
        {
            int a = (int)((long)frames * i / count), b = Math.Max(a + 1, (int)((long)frames * (i + 1) / count));
            int peak = 0;
            for (int f = a; f < b && f < frames; f++)
                for (int c = 0; c < Ch; c++) { int v = Math.Abs((int)Data[f * Ch + c]); if (v > peak) peak = v; }
            p[i] = peak / 32768f;
        }
        return p;
    }

    /// <summary>The loudest sample between start and end (0..1), for "Make it louder" (normalize).</summary>
    public float PeakBetween(double start, double end)
    {
        int frames = Data.Length / Ch;
        int a = Math.Clamp((int)(start * Rate), 0, frames), b = Math.Clamp(end <= 0 ? frames : (int)(end * Rate), a, frames);
        int peak = 0;
        for (int i = a * Ch; i < b * Ch; i++) { int v = Math.Abs((int)Data[i]); if (v > peak) peak = v; }
        return peak / 32768f;
    }

    /// <summary>A 16-bit stereo 48 kHz WAV file in memory.</summary>
    public static byte[] ToWav(float[] samples)
    {
        int dataBytes = samples.Length * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)Ch); w.Write(Rate); w.Write(Rate * Ch * 2); w.Write((short)(Ch * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write(dataBytes);
        foreach (var v in samples) w.Write((short)Math.Round(Math.Clamp(v, -1f, 1f) * 32767f));
        w.Flush();
        return ms.ToArray();
    }
}
