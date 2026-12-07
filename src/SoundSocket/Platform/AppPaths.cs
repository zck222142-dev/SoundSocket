namespace SoundSocket.Platform;

public static class AppPaths
{
    /// <summary>Windows: %APPDATA%\SoundSocket. Linux: ~/.config/soundsocket.</summary>
    public static string ConfigDir
    {
        get
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(baseDir))
                baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(baseDir, OperatingSystem.IsWindows() ? "SoundSocket" : "soundsocket");
        }
    }

    public static string DefaultRecordingsDir
    {
        get
        {
            var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (string.IsNullOrEmpty(music))
                music = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music");
            return Path.Combine(music, "SoundSocket");
        }
    }

    /// <summary>The folder the app is installed in (where SoundSocket.exe lives).</summary>
    public static string InstallDir => AppContext.BaseDirectory;

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(InstallDir, OperatingSystem.IsWindows() ? "SoundSocket.exe" : "SoundSocket");
}

public static class Log
{
    private static readonly object Lock = new();
    private static string? _file;

    public static string FilePath => _file ??= Path.Combine(AppPaths.ConfigDir, "soundsocket.log");

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERROR", msg);

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {msg}";
        lock (Lock)
        {
            try { Console.WriteLine(line); } catch { }
            try
            {
                Directory.CreateDirectory(AppPaths.ConfigDir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 2_000_000) File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch { }
        }
    }
}
