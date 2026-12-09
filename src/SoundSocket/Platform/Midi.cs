using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SoundSocket.Platform;

/// <summary>
/// MIDI controllers (knobs, faders, pads). Windows: Windows' own MIDI functions (winmm).
/// Linux: the kernel's raw MIDI devices (/dev/snd/midiC*D*). Messages arrive as (status, data1, data2).
/// </summary>
public static class MidiInputs
{
    public static List<string> List()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WinMidi.List();
            if (OperatingSystem.IsLinux()) return LinuxMidi.List();
        }
        catch (Exception e) { Log.Warn($"Listing MIDI devices: {e.Message}"); }
        return [];
    }

    /// <summary>Opens a controller by name (null = the first one). Returns null if there's none.</summary>
    public static IDisposable? Open(string? name, Action<int, int, int> onMessage, out string? opened)
    {
        opened = null;
        var list = List();
        if (list.Count == 0) return null;
        int index = string.IsNullOrEmpty(name) ? 0 : list.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        opened = list[index];
        if (OperatingSystem.IsWindows()) return WinMidi.Open(index, onMessage);
        if (OperatingSystem.IsLinux()) return LinuxMidi.Open(index, onMessage);
        return null;
    }
}

/// <summary>Turns a raw MIDI byte stream into messages (handles "running status", skips SysEx/clock).</summary>
public sealed class MidiParser
{
    private readonly Action<int, int, int> _emit;
    private int _status, _need, _count;
    private readonly int[] _data = new int[2];

    public MidiParser(Action<int, int, int> emit) => _emit = emit;

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b >= 0xF8) continue;                     // clock, start/stop: ignore
            if (b >= 0xF0) { _status = 0; continue; }    // SysEx and other system messages: ignore
            if ((b & 0x80) != 0)
            {
                _status = b;
                _count = 0;
                _need = (b & 0xF0) is 0xC0 or 0xD0 ? 1 : 2;
                continue;
            }
            if (_status == 0) continue;
            _data[_count++] = b;
            if (_count == _need)
            {
                _emit(_status, _data[0], _need == 2 ? _data[1] : 0);
                _count = 0; // running status: the next data bytes reuse the same status
            }
        }
    }
}

[SupportedOSPlatform("windows")]
internal static class WinMidi
{
    public static List<string> List()
    {
        var list = new List<string>();
        uint n = midiInGetNumDevs();
        for (uint i = 0; i < n; i++)
        {
            var caps = new MIDIINCAPSW();
            list.Add(midiInGetDevCapsW((UIntPtr)i, ref caps, (uint)Marshal.SizeOf<MIDIINCAPSW>()) == 0 ? caps.szPname : $"MIDI device {i + 1}");
        }
        return list;
    }

    public static IDisposable Open(int index, Action<int, int, int> onMessage) => new Input((uint)index, onMessage);

    private sealed class Input : IDisposable
    {
        private IntPtr _h;
        private readonly MidiInProc _proc; // kept alive while open
        private readonly BlockingCollection<int> _queue = new();
        private readonly Thread _worker;

        public Input(uint id, Action<int, int, int> onMessage)
        {
            _proc = Callback;
            int r = midiInOpen(out _h, id, _proc, IntPtr.Zero, 0x30000 /* CALLBACK_FUNCTION */);
            if (r != 0) throw new InvalidOperationException(r == 4 ? "the controller is being used by another app" : $"couldn't open it (error {r})");
            // Windows calls us on its own thread and we must return fast: handle messages on ours.
            _worker = new Thread(() =>
            {
                foreach (var m in _queue.GetConsumingEnumerable())
                    try { onMessage(m & 0xFF, (m >> 8) & 0x7F, (m >> 16) & 0x7F); }
                    catch (Exception e) { Log.Warn($"MIDI: {e.Message}"); }
            }) { IsBackground = true, Name = "SoundSocket MIDI" };
            _worker.Start();
            midiInStart(_h);
        }

        private void Callback(IntPtr h, uint msg, IntPtr inst, IntPtr p1, IntPtr p2)
        {
            if (msg == 0x3C3 /* MIM_DATA */ && !_queue.IsAddingCompleted)
                try { _queue.Add((int)(p1.ToInt64() & 0xFFFFFF)); } catch { }
        }

        public void Dispose()
        {
            if (_h != IntPtr.Zero)
            {
                midiInStop(_h);
                midiInReset(_h);
                midiInClose(_h);
                _h = IntPtr.Zero;
            }
            _queue.CompleteAdding();
            _worker.Join(500);
        }
    }

    private delegate void MidiInProc(IntPtr h, uint msg, IntPtr inst, IntPtr p1, IntPtr p2);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MIDIINCAPSW
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int midiInGetDevCapsW(UIntPtr id, ref MIDIINCAPSW caps, uint size);
    [DllImport("winmm.dll")] private static extern int midiInOpen(out IntPtr h, uint id, MidiInProc cb, IntPtr inst, uint flags);
    [DllImport("winmm.dll")] private static extern int midiInStart(IntPtr h);
    [DllImport("winmm.dll")] private static extern int midiInStop(IntPtr h);
    [DllImport("winmm.dll")] private static extern int midiInReset(IntPtr h);
    [DllImport("winmm.dll")] private static extern int midiInClose(IntPtr h);
}

[SupportedOSPlatform("linux")]
internal static class LinuxMidi
{
    private static List<(string Name, string Path)> Devices()
    {
        var list = new List<(string, string)>();
        if (!Directory.Exists("/dev/snd")) return list;
        foreach (var path in Directory.GetFiles("/dev/snd", "midiC*D*").OrderBy(p => p, StringComparer.Ordinal))
        {
            var file = Path.GetFileName(path); // midiC1D0
            int d = file.IndexOf('D');
            string card = file[5..d], dev = file[(d + 1)..];
            string name = $"MIDI {card}:{dev}";
            try
            {
                var id = File.ReadAllText($"/proc/asound/card{card}/id").Trim();
                if (id.Length > 0) name = dev == "0" ? id : $"{id} ({dev})";
            }
            catch { }
            list.Add((name, path));
        }
        return list;
    }

    public static List<string> List() => Devices().Select(d => d.Name).ToList();

    public static IDisposable Open(int index, Action<int, int, int> onMessage)
    {
        var (_, path) = Devices()[index];
        // Non-blocking, so the reader can wake up every 0.2 s and notice it should stop. A plain
        // blocking read can't be interrupted: closing the file then waits for the next MIDI byte,
        // and the device stays busy (reopening it fails) until you touch a knob.
        int fd = open(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0) throw new IOException($"Couldn't open {path} (error {Marshal.GetLastPInvokeError()}).");
        return new Input(fd, onMessage);
    }

    private sealed class Input : IDisposable
    {
        private volatile bool _run = true;
        private readonly Thread _thread;

        public Input(int fd, Action<int, int, int> onMessage)
        {
            var parser = new MidiParser((s, a, b) =>
            {
                try { onMessage(s, a, b); } catch (Exception e) { Log.Warn($"MIDI: {e.Message}"); }
            });
            _thread = new Thread(() =>
            {
                var buf = new byte[256];
                try
                {
                    var pfd = new PollFd { fd = fd, events = POLLIN };
                    while (_run)
                    {
                        pfd.revents = 0;
                        int r = poll(ref pfd, 1, 200);
                        if (r == 0) continue;                       // nothing yet: check _run again
                        if (r < 0) { if (Marshal.GetLastPInvokeError() == EINTR) continue; break; }
                        if ((pfd.revents & (POLLERR | POLLHUP | POLLNVAL)) != 0 && (pfd.revents & POLLIN) == 0) break; // unplugged
                        int n;
                        unsafe { fixed (byte* b = buf) n = (int)read(fd, b, (nint)buf.Length); }
                        if (n > 0) parser.Feed(buf.AsSpan(0, n));
                        else if (n == 0) break; // unplugged
                        else if (Marshal.GetLastPInvokeError() is not (EAGAIN or EINTR)) break;
                    }
                }
                catch { /* unplugged */ }
                finally { close(fd); }
            }) { IsBackground = true, Name = "SoundSocket MIDI" };
            _thread.Start();
        }

        public void Dispose()
        {
            _run = false;
            if (Thread.CurrentThread != _thread) _thread.Join(1000); // the device is free again once this returns
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int fd; public short events; public short revents; }

    private const int O_RDONLY = 0, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;
    private const short POLLIN = 1, POLLERR = 8, POLLHUP = 16, POLLNVAL = 32;
    private const int EINTR = 4, EAGAIN = 11;

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int poll(ref PollFd fds, uint nfds, int timeout);
    [DllImport("libc", SetLastError = true)] private static extern unsafe nint read(int fd, byte* buf, nint count);
    [DllImport("libc")] private static extern int close(int fd);
}
