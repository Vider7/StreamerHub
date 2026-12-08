using System.IO;
using System.Text.Json;

namespace StreamerHub;

// Last window position/size/maximized state, kept per user in LocalAppData so
// app updates and a read-only install folder never touch it.
internal sealed class WindowPlacement
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamerHub");
    static string FilePath => Path.Combine(Dir, "window.json");

    public static WindowPlacement? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var p = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(FilePath));
            if (p == null || p.Width <= 0 || p.Height <= 0) return null;
            return p;
        }
        catch (Exception e)
        {
            Log.Warn("window placement load failed: " + e.Message);
            return null;
        }
    }

    public static void Save(Rectangle bounds, bool maximized)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(new WindowPlacement
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                Maximized = maximized,
            });
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e)
        {
            Log.Warn("window placement save failed: " + e.Message);
        }
    }
}
