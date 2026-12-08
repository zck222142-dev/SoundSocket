using System.Text;

namespace SoundSocket.Engine;

/// <summary>Writes 16-bit stereo PCM .wav files (plays everywhere).</summary>
public sealed class WavWriter : IDisposable
{
    private readonly FileStream _fs;
    private readonly BinaryWriter _bw;
    private readonly int _channels;
    private long _dataBytes;
    private byte[] _scratch = new byte[8192];
    private bool _disposed;
    private long _sinceHeader;

    /// <summary>WAV files can't be bigger than 4 GB; start a new file before this.</summary>
    public const long MaxDataBytes = 3_900_000_000;
    public long DataBytes => _dataBytes;

    public string Path { get; }

    public WavWriter(string path, int sampleRate, int channels)
    {
        Path = path;
        _channels = channels;
        _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _bw = new BinaryWriter(_fs);
        int blockAlign = channels * 2;
        _bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        _bw.Write(0);                       // file size - 8 (filled in later)
        _bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        _bw.Write(Encoding.ASCII.GetBytes("fmt "));
        _bw.Write(16);                      // fmt chunk size
        _bw.Write((short)1);                // PCM
        _bw.Write((short)channels);
        _bw.Write(sampleRate);
        _bw.Write(sampleRate * blockAlign); // bytes per second
        _bw.Write((short)blockAlign);
        _bw.Write((short)16);               // bits per sample
        _bw.Write(Encoding.ASCII.GetBytes("data"));
        _bw.Write(0);                       // data size (filled in later)
    }

    public TimeSpan Duration => TimeSpan.FromSeconds(_dataBytes / 2.0 / _channels / Audio.AudioFormat.SampleRate);

    public void Write(ReadOnlySpan<float> samples)
    {
        int bytes = samples.Length * 2;
        if (_scratch.Length < bytes) _scratch = new byte[bytes];
        for (int i = 0; i < samples.Length; i++)
        {
            float f = Math.Clamp(samples[i], -1f, 1f);
            short s = (short)Math.Round(f * 32767f);
            _scratch[i * 2] = (byte)s;
            _scratch[i * 2 + 1] = (byte)(s >> 8);
        }
        _bw.Write(_scratch, 0, bytes);
        _dataBytes += bytes;
        // Every ~2 seconds, fill in the real length so the file plays even if the PC crashes.
        _sinceHeader += bytes;
        if (_sinceHeader >= 2 * 48000 * 2 * _channels)
        {
            _sinceHeader = 0;
            WriteSizes();
        }
    }

    private void WriteSizes()
    {
        _bw.Flush();
        long pos = _fs.Position;
        uint data = (uint)Math.Min(_dataBytes, uint.MaxValue - 36);
        _fs.Seek(4, SeekOrigin.Begin);
        _bw.Write(36 + data);
        _fs.Seek(40, SeekOrigin.Begin);
        _bw.Write(data);
        _bw.Flush();
        _fs.Seek(pos, SeekOrigin.Begin);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            WriteSizes();
        }
        finally
        {
            _bw.Dispose();
            _fs.Dispose();
        }
    }
}
