namespace StreamerHub;

public static class Log
{
    static readonly object Gate = new();
    static readonly Dictionary<string, long> Seen = new(StringComparer.Ordinal);
    static string _dir = "";
    const long MaxBytes = 512 * 1024;
    const int DedupeSeconds = 5;

    public static string Dir => _dir;

    public static void Init(string baseDir)
    {
        _dir = Path.Combine(baseDir, "logs");
        try { Directory.CreateDirectory(_dir); } catch { }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR", msg);

    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                if (_dir.Length == 0) Init(AppPaths.BaseDir);
                var now = DateTime.UtcNow.Ticks;
                var key = level + "\n" + msg;
                if (Seen.TryGetValue(key, out var last) && now - last < DedupeSeconds * TimeSpan.TicksPerSecond) return;
                Seen[key] = now;
                if (Seen.Count > 256)
                {
                    var cutoff = now - DedupeSeconds * TimeSpan.TicksPerSecond;
                    List<string>? stale = null;
                    foreach (var kv in Seen)
                    {
                        if (kv.Value < cutoff) (stale ??= new List<string>()).Add(kv.Key);
                    }
                    if (stale != null) foreach (var k in stale) Seen.Remove(k);
                    if (Seen.Count > 256) Seen.Clear();
                }

                var file = Path.Combine(_dir, "app.log");
                File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss} {level} {msg}{Environment.NewLine}");
                Rotate(file);
            }
        }
        catch { }
    }

    static void Rotate(string file)
    {
        try
        {
            var fi = new FileInfo(file);
            if (!fi.Exists || fi.Length <= MaxBytes) return;
            var old = file + ".1";
            if (File.Exists(old)) File.Delete(old);
            File.Move(file, old);
        }
        catch { }
    }
}