namespace SoundSocket.Engine;

/// <summary>
/// Lock-free buffer for one writer thread and one reader thread.
/// The writer is a capture device, the reader is an output device.
/// </summary>
public sealed class RingBuffer
{
    private readonly float[] _buf;
    private readonly int _mask;
    private long _write; // only changed by the writer
    private long _read;  // only changed by the reader

    public RingBuffer(int minCapacity)
    {
        int size = 1;
        while (size < minCapacity) size <<= 1;
        _buf = new float[size];
        _mask = size - 1;
    }

    public int Capacity => _buf.Length;

    public int Count => (int)(Volatile.Read(ref _write) - Volatile.Read(ref _read));

    /// <summary>Writes as much as fits. Returns how many samples were written.</summary>
    public int Write(ReadOnlySpan<float> data)
    {
        long w = _write;
        long r = Volatile.Read(ref _read);
        int free = _buf.Length - (int)(w - r);
        int n = Math.Min(free, data.Length);
        if (n <= 0) return 0;

        int start = (int)(w & _mask);
        int first = Math.Min(n, _buf.Length - start);
        data[..first].CopyTo(_buf.AsSpan(start, first));
        if (n > first) data.Slice(first, n - first).CopyTo(_buf.AsSpan(0, n - first));

        Volatile.Write(ref _write, w + n);
        return n;
    }

    /// <summary>Reads up to dest.Length samples. Returns how many were read.</summary>
    public int Read(Span<float> dest)
    {
        long r = _read;
        long w = Volatile.Read(ref _write);
        int avail = (int)(w - r);
        int n = Math.Min(avail, dest.Length);
        if (n <= 0) return 0;

        int start = (int)(r & _mask);
        int first = Math.Min(n, _buf.Length - start);
        _buf.AsSpan(start, first).CopyTo(dest);
        if (n > first) _buf.AsSpan(0, n - first).CopyTo(dest[first..]);

        Volatile.Write(ref _read, r + n);
        return n;
    }

    /// <summary>Throws away samples (reader side only).</summary>
    public void Skip(int count)
    {
        long r = _read;
        long w = Volatile.Read(ref _write);
        int n = Math.Min(count, (int)(w - r));
        if (n > 0) Volatile.Write(ref _read, r + n);
    }
}
