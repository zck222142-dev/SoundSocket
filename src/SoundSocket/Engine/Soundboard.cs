using System.Collections.Concurrent;
using System.Diagnostics;
using SoundSocket.Audio;
using SoundSocket.Platform;

namespace SoundSocket.Engine;

/// <summary>
/// Your soundboard clips, saved as 48 kHz .wav files in the "sounds" folder.
/// The window converts whatever you pick (MP3, OGG, M4A, WAV…) to WAV before uploading.
/// </summary>
public static class SoundStore
{
    public const long MaxBytes = 30_000_000; // ~2.5 minutes of stereo 16-bit 48 kHz

    public static string Dir => Path.Combine(AppPaths.ConfigDir, "sounds");

    private static readonly ConcurrentDictionary<string, float[]> Cache = new();

    /// <summary>Checks and saves an uploaded WAV. Returns the file name and length in seconds.</summary>
    public static (string File, double Seconds) Save(byte[] wav)
    {
        if (wav.Length > MaxBytes) throw new InvalidOperationException("That sound is too long (about 2½ minutes max).");
        var samples = Decode(wav); // throws if it isn't a WAV we understand
        Directory.CreateDirectory(Dir);
        var file = Guid.NewGuid().ToString("n")[..12] + ".wav";
        File.WriteAllBytes(Path.Combine(Dir, file), wav);
        Cache[file] = samples;
        return (file, samples.Length / 2.0 / AudioFormat.SampleRate);
    }

    /// <summary>Interleaved stereo 48 kHz samples, loaded once and kept in memory.</summary>
    public static float[]? Load(string file)
    {
        if (string.IsNullOrEmpty(file) || file.Contains('/') || file.Contains('\\') || file.Contains("..")) return null;
        return Cache.GetOrAdd(file, f =>
        {
            try { return Decode(File.ReadAllBytes(Path.Combine(Dir, f))); }
            catch (Exception e) { Log.Warn($"Couldn't load sound {f}: {e.Message}"); return []; }
        }) is { Length: > 0 } s ? s : null;
    }

    /// <summary>Removes sound files no clip uses anymore.</summary>
    public static void CleanUp(IEnumerable<string> inUse)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            var keep = new HashSet<string>(inUse, StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.GetFiles(Dir, "*.wav"))
            {
                var name = Path.GetFileName(path);
                if (keep.Contains(name)) continue;
                try { File.Delete(path); Cache.TryRemove(name, out _); } catch { }
            }
        }
        catch { }
    }

    /// <summary>Reads 16-bit PCM or 32-bit float WAV (mono or stereo, 48 kHz) into stereo floats.</summary>
    internal static float[] Decode(byte[] b)
    {
        if (b.Length < 44 || b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F' || b[8] != 'W' || b[9] != 'A')
            throw new InvalidOperationException("Not a WAV file.");
        int pos = 12, format = 0, channels = 0, rate = 0, bits = 0;
        int dataStart = -1, dataLen = 0;
        while (pos + 8 <= b.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
            int size = BitConverter.ToInt32(b, pos + 4);
            int body = pos + 8;
            if (size < 0 || body + size > b.Length) size = b.Length - body;
            if (id == "fmt ")
            {
                format = BitConverter.ToUInt16(b, body);
                channels = BitConverter.ToUInt16(b, body + 2);
                rate = BitConverter.ToInt32(b, body + 4);
                bits = BitConverter.ToUInt16(b, body + 14);
                if (format == 0xFFFE && size >= 26) format = BitConverter.ToUInt16(b, body + 24); // extensible: real format inside
            }
            else if (id == "data") { dataStart = body; dataLen = size; break; }
            pos = body + size + (size & 1);
        }
        if (dataStart < 0 || channels is < 1 or > 2) throw new InvalidOperationException("Unsupported WAV layout.");
        if (rate != AudioFormat.SampleRate) throw new InvalidOperationException($"Sound must be {AudioFormat.SampleRate} Hz.");

        int bytesPer = bits / 8;
        if (!((format == 1 && bits == 16) || (format == 3 && bits == 32))) throw new InvalidOperationException("Unsupported WAV format.");
        int frames = dataLen / (bytesPer * channels);
        var outp = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < 2; c++)
            {
                int ch = Math.Min(c, channels - 1);
                int at = dataStart + (f * channels + ch) * bytesPer;
                outp[f * 2 + c] = format == 1 ? BitConverter.ToInt16(b, at) / 32768f : BitConverter.ToSingle(b, at);
            }
        }
        return outp;
    }
}

/// <summary>
/// A Soundboard node's audio: plays clips when you press their buttons or hotkeys.
/// Runs on its own clock, like a microphone does.
/// </summary>
internal sealed class SoundboardStream : IAudioStream
{
    private sealed class Voice
    {
        public required float[] Data;
        public required float Gain;
        public int Pos;
        public string Clip = "";
    }

    private readonly CaptureCallback _callback;
    private readonly ConcurrentQueue<Action<List<Voice>>> _commands = new();
    private Thread? _thread;
    private volatile bool _run;

    public event Action<Exception>? Faulted;

    public SoundboardStream(CaptureCallback callback) => _callback = callback;

    /// <summary>Plays a clip from the start (pressing again restarts it).</summary>
    public void Play(string clipId, float[] data, float gain) => _commands.Enqueue(voices =>
    {
        voices.RemoveAll(v => v.Clip == clipId);
        voices.Add(new Voice { Data = data, Gain = gain, Clip = clipId });
    });

    public void StopAll() => _commands.Enqueue(v => v.Clear());

    public void Start()
    {
        _run = true;
        _thread = new Thread(Pump) { IsBackground = true, Name = "SoundSocket soundboard", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Pump()
    {
        const int chunk = 480; // 10 ms
        var buf = new float[chunk * 2];
        var voices = new List<Voice>();
        var clock = Stopwatch.StartNew();
        long done = 0;
        try
        {
            while (_run)
            {
                Thread.Sleep(2);
                while (_commands.TryDequeue(out var cmd)) cmd(voices);
                long due = (long)(clock.Elapsed.TotalSeconds * AudioFormat.SampleRate) - done;
                if (due > AudioFormat.SampleRate) { done += due - AudioFormat.SampleRate; due = AudioFormat.SampleRate; }
                while (due >= chunk && _run)
                {
                    Array.Clear(buf);
                    for (int v = voices.Count - 1; v >= 0; v--)
                    {
                        var voice = voices[v];
                        int n = Math.Min(buf.Length, voice.Data.Length - voice.Pos);
                        for (int i = 0; i < n; i++) buf[i] += voice.Data[voice.Pos + i] * voice.Gain;
                        voice.Pos += n;
                        if (voice.Pos >= voice.Data.Length) voices.RemoveAt(v);
                    }
                    _callback(buf);
                    done += chunk;
                    due -= chunk;
                }
            }
        }
        catch (Exception e)
        {
            if (_run) Faulted?.Invoke(e);
        }
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(1000);
    }
}
