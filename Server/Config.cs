using System.IO;
using System.Text.Json;

namespace StreamerHub;

public sealed class TwitchConfig
{
    public string Channel { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public int PollViewersSeconds { get; set; } = 45;
}

public sealed class TikTokConfig
{
    public string Username { get; set; } = "";
    public string CustomSigningServer { get; set; } = "";
    public string SigningServerApiKey { get; set; } = "";
}

public sealed class MusicConfig
{
    public string Command { get; set; } = "!sr";
    public string YtDlpPath { get; set; } = "";
    public string YtDlpCookiesFile { get; set; } = "";
    public string YoutubeApiKey { get; set; } = "";
    public int DefaultVolume { get; set; } = 25;
    public int MaxTrackMinutes { get; set; } = 10;
    public int MaxQueueLength { get; set; } = 20;
    public int MaxQueryLength { get; set; } = 100;
    public int RateLimitSeconds { get; set; } = 15;
    public int GlobalCooldownSeconds { get; set; } = 5;
    public bool AutoNextRadio { get; set; } = true;
    public bool LoopOne { get; set; }
    public bool RequestsOpen { get; set; } = true;
    // Which chat mod commands are live. All default on; the streamer turns
    // off whatever they don't want mods touching.
    public bool ModVolume { get; set; } = true;
    public bool ModRequests { get; set; } = true;
    public bool ModTransport { get; set; } = true;
    public bool ModSkip { get; set; } = true;
    public string MpvPath { get; set; } = "";
    public string AudioDevice { get; set; } = "";
    public double[] Equalizer { get; set; } = new double[EqBands];
    public bool Loudness { get; set; } = true;
    public bool Crossfade { get; set; } = true;
    public double CrossfadeSeconds { get; set; } = 4;
    public LastPlayedState? LastPlayed { get; set; }
    public List<QueuedTrackState> Queue { get; set; } = new();
    public List<LikedTrackState> Liked { get; set; } = new();
    public List<BlockedTrackState> Blocked { get; set; } = new();

    public const int EqBands = 10;
}

public sealed class LastPlayedState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Channel { get; set; } = "";
    public double Duration { get; set; }
    public double Position { get; set; }
    public bool Playing { get; set; } = true;
}

public sealed class LikedTrackState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Channel { get; set; } = "";
    public double Duration { get; set; }
}

public sealed class BlockedTrackState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Channel { get; set; } = "";
    public double Duration { get; set; }
}

public sealed class QueuedTrackState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Channel { get; set; } = "";
    public double Duration { get; set; }
    public string RequestedBy { get; set; } = "";
    public string Platform { get; set; } = "";
}

public sealed class UpdaterConfig
{
    public bool Enabled { get; set; } = true;
    public string Feed { get; set; } = "";
    public double AutoCheckHours { get; set; } = 2.0;
}

public sealed class AppConfig
{
    public string AppName { get; set; } = "StreamerHub";
    public string Layout { get; set; } = "CSM";
    public int Port { get; set; } = 51324;
    // Shared display state: the dashboards converge on these (the PC leads,
    // remotes follow). Persisted so a restart does not reset everyone to neutral.
    public string Theme { get; set; } = "amber";
    public string? ThemeColor { get; set; }
    public string CbMode { get; set; } = "off";
    // False = dashboard on this PC only. True = also open it to your local
    // network (phone on the same Wi-Fi); the app opens the firewall port
    // itself on startup (needs admin once - it tells you in the log if so).
    public bool AllowNetwork { get; set; }
    public bool AutoOpenBrowser { get; set; } = true;
    // Set after the first-run tab opens, so restarts stay tab-free.
    public bool BrowserOpened { get; set; }
    public TwitchConfig Twitch { get; set; } = new();
    public TikTokConfig TikTok { get; set; } = new();
    public MusicConfig Music { get; set; } = new();
    public UpdaterConfig Updater { get; set; } = new();

    public static AppConfig Load()
    {
        var path = Path.Combine(AppPaths.BaseDir, "Config.json");
        if (!File.Exists(path))
        {
            var fresh = new AppConfig();
            fresh.Save();
            return fresh;
        }
        try
        {
            var result = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOpts) ?? new AppConfig();
            if (result.Updater == null) result.Updater = new UpdaterConfig();
            return result;
        }
        catch (Exception e)
        {
            Log.Error("config parse failed: " + e.Message);
            return new AppConfig();
        }
    }

    public void Save()
    {
        lock (SaveGate)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    File.WriteAllText(Path.Combine(AppPaths.BaseDir, "Config.json"), JsonSerializer.Serialize(this, JsonOpts));
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 2)
                {
                    Thread.Sleep(120);
                }
                catch (Exception e)
                {
                    Log.Warn("config save failed: " + e.Message);
                    return;
                }
            }
        }
    }

    static readonly object SaveGate = new();
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
}
