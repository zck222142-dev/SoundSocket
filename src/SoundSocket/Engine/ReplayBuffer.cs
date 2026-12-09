using SoundSocket.Audio;

namespace SoundSocket.Engine;

/// <summary>
/// Instant replay: keeps the last N seconds of audio in memory (16-bit, to halve the memory),
/// always overwriting the oldest. Save writes what it has to a WAV file.
/// </summary>
public sealed class ReplayBuffer
{
    private readonly object _lock = new();
    private short[] _buf;
    private int _pos;      // where the next sample goes
    private int _filled;   // how many samples are valid (until the buffer has wrapped once)

    public ReplayBuffer(int seconds) => _buf = new short[Size(seconds)];

    public int Seconds => _buf.Length / (AudioFormat.SampleRate * AudioFormat.Channels);
    private static int Size(int seconds) => Math.Clamp(seconds, 1, 600) * AudioFormat.SampleRate * AudioFormat.Channels;

    /// <summary>Changes the length. Keeps the newest audio that still fits.</summary>
    public void Resize(int seconds)
    {
        lock (_lock)
        {
            int size = Size(seconds);
            if (size == _buf.Length) return;
            var keep = Snapshot();
            _buf = new short[size];
            int take = Math.Min(keep.Length, size);
            Array.Copy(keep, keep.Length - take, _buf, 0, take);
            _filled = take;
            _pos = take % size;
        }
    }

    public void Write(ReadOnlySpan<float> x)
    {
        lock (_lock)
        {
            var buf = _buf;
            int pos = _pos;
            foreach (var v in x)
            {
                float c = v > 1f ? 1f : v < -1f ? -1f : v;
                buf[pos] = (short)(c * 32767f);
                if (++pos == buf.Length) pos = 0;
            }
            _pos = pos;
            _filled = Math.Min(buf.Length, _filled + x.Length);
        }
    }

    /// <summary>Seconds of audio it has right now (less than Seconds until it has filled up).</summary>
    public double Available { get { lock (_lock) return _filled / (double)(AudioFormat.SampleRate * AudioFormat.Channels); } }

    /// <summary>A copy of the kept audio (oldest first) to edit and play while the replay keeps going.</summary>
    public short[] Grab() { lock (_lock) return Snapshot(); }

    /// <summary>The kept audio, oldest first.</summary>
    private short[] Snapshot()
    {
        var outp = new short[_filled];
        int start = (_pos - _filled + _buf.Length) % _buf.Length;
        int first = Math.Min(_filled, _buf.Length - start);
        Array.Copy(_buf, start, outp, 0, first);
        Array.Copy(_buf, 0, outp, first, _filled - first);
        return outp;
    }

    /// <summary>Writes the kept audio to a WAV file. Returns the seconds saved (0 = nothing yet).</summary>
    public double Save(string path)
    {
        short[] data;
        lock (_lock) data = Snapshot();
        if (data.Length == 0) return 0;
        using var w = new WavWriter(path, AudioFormat.SampleRate, AudioFormat.Channels);
        var chunk = new float[9600];
        for (int i = 0; i < data.Length; i += chunk.Length)
        {
            int n = Math.Min(chunk.Length, data.Length - i);
            for (int k = 0; k < n; k++) chunk[k] = data[i + k] / 32768f;
            w.Write(chunk.AsSpan(0, n));
        }
        return data.Length / (double)(AudioFormat.SampleRate * AudioFormat.Channels);
    }
}
