using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace StreamerHub;

public sealed class WebSocketHub
{
    readonly AppConfig _cfg;
    readonly ChatHub _hub;
    readonly MusicEngine _music;
    readonly MpvPlayer _mpv;
    readonly ConcurrentDictionary<WebSocket, bool> _clients = new();
    readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _sendLocks = new();
    int _musicDirty;
    readonly System.Threading.Timer _musicFlush;

    public string TwitchDetail { get; private set; } = "off";
    public bool TwitchConnected { get; private set; }
    public string TikTokDetail { get; private set; } = "off";
    public bool TikTokConnected { get; private set; }
    public long TwitchViewers { get; private set; } = -1;
    string _theme;
    string? _themeColor;
    static readonly HashSet<string> ThemeIds = new(StringComparer.OrdinalIgnoreCase)
        { "amber", "rose", "mint", "violet", "blue", "rgb" };
    // Colorblind mode follows the same sync as theme: the dashboard sets it,
    // the server holds it, and the stream overlay applies it so viewers see
    // deficiency-safe colors.
    string _cbMode = "off";
    static readonly HashSet<string> CbModeIds = new(StringComparer.OrdinalIgnoreCase)
        { "off", "protan", "deutan", "tritan" };

    static string? NormalizeHex(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().TrimStart('#');
        if (s.Length == 3 && s.All(Uri.IsHexDigit)) s = string.Concat(s.SelectMany(c => new[] { c, c }));
        if (s.Length != 6 || !s.All(Uri.IsHexDigit)) return null;
        return "#" + s.ToLowerInvariant();
    }

    // Update/restart are destructive. Only accept them from loopback.
    static bool IsLoopback(string remote) =>
        IPAddress.TryParse(remote, out var ip) && IPAddress.IsLoopback(ip);

    public Action? ConfigApplied;
    public Action? RestartRequested;
    public UpdateService? Updater { get; set; }

    // Confirm a dashboard-chosen track can actually play, swapping in another
    // version when it cannot. Returns null and explains itself on failure so
    // the caller just stops.
    async Task<TrackResult?> VerifyThen(MusicEngine music, TrackResult wanted, string verb)
    {
        var (track, note) = await music.VerifyPlayableAsync(wanted);
        if (track == null)
        {
            Log.Info(verb + " refused for " + wanted.Id + ": " + note);
            Broadcast(new { type = "tracknote", id = wanted.Id, ok = false, text = note });
            Broadcast(new { type = "notice", text = wanted.Title + " - " + note });
            return null;
        }
        // Targeted at the row that was clicked, so the list can say what
        // happened on that button instead of a generic toast somewhere else.
        Broadcast(new { type = "tracknote", id = wanted.Id, ok = true, text = note });
        if (note.Length > 0) Broadcast(new { type = "notice", text = wanted.Title + " - " + note });
        return track;
    }
    public Func<MpvPlayer?>? ActivePlayer;
    public Action<bool>? PauseAll;
    // Set by Program: re-resolves the current song from scratch. Separate
    // from ActivePlayer because a retry needs to drop the cached URL first.
    public Action? RetryCurrent;



    public WebSocketHub(AppConfig cfg, ChatHub hub, MusicEngine music, MpvPlayer mpv)
    {
        _cfg = cfg;
        _hub = hub;
        _music = music;
        _mpv = mpv;
        // "custom" is a real saved theme (the picker stores Theme=custom +
        // ThemeColor=hex): it must survive a restart instead of falling back
        // to amber and throwing the saved color away.
        _theme = (cfg.Theme ?? "").ToLowerInvariant();
        if (_theme != "custom" && !ThemeIds.Contains(_theme)) _theme = "amber";
        _themeColor = _theme == "custom" ? NormalizeHex(cfg.ThemeColor) : null;
        if (_theme == "custom" && _themeColor == null) _theme = "amber";
        // Read CbMode once: it is declared nullable, and the compiler cannot
        // prove it is non-null on the true branch of the ternary below.
        var cb = (cfg.CbMode ?? "").Trim().ToLowerInvariant();
        _cbMode = CbModeIds.Contains(cb) ? cb : "off";
        _musicFlush = new System.Threading.Timer(_ => FlushMusic(), null, 0, 60);
    }

    void FlushMusic()
    {
        if (Interlocked.Exchange(ref _musicDirty, 0) == 0) return;
        Broadcast(new { type = "music", music = MusicDto() });
    }

    // Quit path: browsers hold /ws open, and Kestrel waits on open
    // connections during shutdown (up to ~30s). Closing them first makes
    // quit actually quit, so a relaunch right after doesn't hit a stale
    // single-instance lock with no server behind it.
    public async Task CloseAllAsync()
    {
        // The close handshake waits on the client, and a dead one (a phone
        // asleep in a drawer) never answers. Cap the whole sweep so Quit can
        // never hang behind a stale connection.
        var tasks = new List<Task>();
        foreach (var ws in _clients.Keys)
            tasks.Add(CloseOneAsync(ws));
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(2000));
    }

    static async Task CloseOneAsync(WebSocket ws)
    {
        try
        {
            if (ws.State != WebSocketState.Open) return;
            await Task.WhenAny(
                ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "server stopping", CancellationToken.None),
                Task.Delay(1500));
        }
        catch { }
    }

    public async Task Handle(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        _clients[ws] = true;
        _sendLocks.TryAdd(ws, new SemaphoreSlim(1, 1));
        var remote = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        await SendTo(ws, BuildInit());

        var buffer = new byte[16384];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) { ms.SetLength(0); continue; }
                ms.Write(buffer, 0, result.Count);
                if (ms.Length > 256 * 1024) { ms.SetLength(0); continue; }
                if (!result.EndOfMessage) continue;
                var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ms.SetLength(0);
                try { await HandleClientMessage(ws, json, remote); }
                catch (Exception ex) { Log.Warn("ws message: " + ex.Message); }
            }
        }
        catch { }
        _clients.TryRemove(ws, out _);
        CancelSearch(ws);
        if (_sendLocks.TryRemove(ws, out var gate)) gate.Dispose();
        try { ws.Dispose(); } catch { }
    }

    async Task HandleClientMessage(WebSocket ws, string json, string remote)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var type = doc.RootElement.GetProperty("type").GetString();

            switch (type)
            {
                case "search":
                {
                    var q = doc.RootElement.GetProperty("q").GetString() ?? "";
                    _ = _execSearch(ws, q);
                    break;
                }
                case "ping":
                {
                    var t = doc.RootElement.GetProperty("t").GetInt64();
                    await SendTo(ws, new { type = "pong", t });
                    break;
                }
                case "theme":
                {
                    // Sync marker: stale clients (pre-convergence bundles) replay
                    // saved themes on every reconnect and would keep yanking the
                    // house back. They don't send v, so they can't flip it.
                    if (!doc.RootElement.TryGetProperty("v", out var vv) || vv.ValueKind != JsonValueKind.Number || vv.GetInt32() != 2)
                    {
                        // ignore legacy unsynced client
                        break;
                    }
                    var id = doc.RootElement.TryGetProperty("id", out var tid) ? (tid.GetString() ?? "") : "";
                    if (id.Equals("custom", StringComparison.OrdinalIgnoreCase)
                        && doc.RootElement.TryGetProperty("color", out var col)
                        && NormalizeHex(col.GetString()) is string hex)
                    {
                        _theme = "custom";
                        _themeColor = hex;
                        _cfg.Theme = _theme;
                        _cfg.ThemeColor = hex;
                        _cfg.Save();
                        // custom theme applied
                        Broadcast(new { type = "theme", id = _theme, color = hex });
                    }
                    else if (ThemeIds.Contains(id))
                    {
                        _theme = id.ToLowerInvariant();
                        _themeColor = null;
                        _cfg.Theme = _theme;
                        _cfg.ThemeColor = null;
                        _cfg.Save();
                        // theme applied
                        Broadcast(new { type = "theme", id = _theme });
                    }
                    break;
                }
                case "cbmode":
                {
                    if (!doc.RootElement.TryGetProperty("v", out var vv) || vv.ValueKind != JsonValueKind.Number || vv.GetInt32() != 2)
                    {
                        // ignore legacy unsynced client
                        break;
                    }
                    var id = doc.RootElement.TryGetProperty("id", out var cid) ? (cid.GetString() ?? "") : "";
                    if (CbModeIds.Contains(id))
                    {
                        _cbMode = id.ToLowerInvariant();
                        _cfg.CbMode = _cbMode;
                        _cfg.Save();
                        // cb mode applied
                        Broadcast(new { type = "cbmode", id = _cbMode });
                    }
                    break;
                }
                case "play":
                {
                    // Verify before switching: a search result can be an
                    // age-gated upload that will never play.
                    var wanted = ToResult(doc.RootElement, 0);
                    var settled = await VerifyThen(_music, wanted, "playing");
                    if (settled != null) _music.PlayNow(settled);
                    break;
                }
                case "queue":
                {
                    var wanted = ToResult(doc.RootElement, 0);
                    var settled = await VerifyThen(_music, wanted, "queued");
                    if (settled == null) break;
                    var order = _music.Request(settled, "you", null);
                    Broadcast(new { type = "notice", text = order });
                    break;
                }
                case "skip":
                    _music.Skip();
                    PublishMusic();
                    break;
                case "retry":
                    RetryCurrent?.Invoke();
                    break;
                case "stop":
                    _music.Stop();
                    PublishMusic();
                    break;
                case "prev":
                    _music.Prev();
                    PublishMusic();
                    break;
                case "pause":
                {
                    var paused = doc.RootElement.GetProperty("paused").GetBoolean();
                    if (PauseAll != null) PauseAll(paused);
                    else ActivePlayer?.Invoke()?.SetPause(paused);
                    break;
                }
                case "seek":
                {
                    var position = doc.RootElement.GetProperty("position").GetDouble();
                    ActivePlayer?.Invoke()?.Seek(position);
                    break;
                }
                case "replay":
                {
                    var player = ActivePlayer?.Invoke() ?? _mpv;
                    player.Seek(0);
                    player.SetPause(false);
                    break;
                }
                case "loop":
                {
                    var on = doc.RootElement.GetProperty("on").GetBoolean();
                    _cfg.Music.LoopOne = on;
                    _cfg.Save();
                    _mpv.SetLoop(on);
                    Mpv2?.SetLoop(on);
                    Broadcast(new { type = "loop", on });
                    break;
                }
                case "remove":
                {
                    var i = doc.RootElement.GetProperty("index").GetInt32();
                    _music.RemoveAt(i);
                    break;
                }
                case "move":
                {
                    var from = doc.RootElement.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : -1;
                    var to = doc.RootElement.TryGetProperty("to", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : -1;
                    _music.Move(from, to);
                    break;
                }
                case "clearqueue":
                    _music.ClearQueue();
                    break;
                case "playat":
                {
                    var i = doc.RootElement.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : -1;
                    _music.PlayAt(i);
                    break;
                }
                case "volume":
                {
                    var v = doc.RootElement.GetProperty("value").GetInt32();
                    v = Math.Clamp(v, 0, 100);
                    _cfg.Music.DefaultVolume = v;
                    _cfg.Music.DefaultVolume = v;
                    _cfg.Save();
                    (ActivePlayer?.Invoke() ?? _mpv).SetVolume(v);
                    PublishMusic();
                    break;
                }
                case "like":
                    _music.ToggleLike(ToResult(doc.RootElement, 0));
                    PublishMusic();
                    break;
                case "block":
                    _music.Block(ToResult(doc.RootElement, 0));
                    break;
                case "unblock":
                    _music.Unblock(doc.RootElement.GetProperty("id").GetString() ?? "");
                    break;
                case "eq":
                {
                    var bands = ReadDoubles(doc.RootElement, "bands");
                    if (bands != null && bands.Length == MusicConfig.EqBands)
                    {
                        _cfg.Music.Equalizer = bands;
                        _cfg.Save();
                        SetAfAll(AfNow());
                        PublishMusic();
                    }
                    break;
                }
                case "loudness":
                {
                    _cfg.Music.Loudness = doc.RootElement.GetProperty("on").GetBoolean();
                    _cfg.Save();
                    SetAfAll(AfNow());
                    PublishMusic();
                    break;
                }
                case "crossfade":
                {
                    _cfg.Music.Crossfade = doc.RootElement.GetProperty("on").GetBoolean();
                    _cfg.Save();
                    SetAfAll(AfNow());
                    Broadcast(new { type = "crossfade", on = _cfg.Music.Crossfade, crossfadeSeconds = _cfg.Music.CrossfadeSeconds });
                    break;
                }
                case "chat-clear":
                    _hub.ClearMessages();
                    Broadcast(new { type = "chat-clear" });
                    Broadcast(new { type = "notice", text = "Chat cleared on your pages" });
                    break;
                case "activity-clear":
                    _hub.ClearActivity();
                    Broadcast(new { type = "activity-clear" });
                    break;
                case "radio":
                {
                    var on = doc.RootElement.GetProperty("on").GetBoolean();
                    _cfg.Music.AutoNextRadio = on;
                    _cfg.Save();
                    Broadcast(new { type = "radio", on });
                    break;
                }
                case "requests":
                {
                    var on = doc.RootElement.GetProperty("on").GetBoolean();
                    _cfg.Music.RequestsOpen = on;
                    _cfg.Save();
                    Broadcast(new { type = "requests", on });
                    break;
                }
                case "restart":
                {
                    if (!IsLoopback(remote))
                    {
                        Broadcast(new { type = "notice", text = "Update/restart is only available from this PC" });
                        break;
                    }
                    Log.Info("restart requested from dashboard");
                    Broadcast(new { type = "notice", text = "Restarting..." });
                    RestartRequested?.Invoke();
                    break;
                }
                case "layout":
                {
                    var order = doc.RootElement.GetProperty("order").GetString() ?? "CSM";
                    if (order.Length == 3)
                    {
                        _cfg.Layout = order;
                        _cfg.Save();
                        Broadcast(new { type = "layout", order });
                    }
                    break;
                }
                case "config":
                {
                    ApplyConfig(doc.RootElement);
                    await SendTo(ws, new { type = "config", ok = true });
                    break;
                }
                case "logs":
                {
                    var action = doc.RootElement.TryGetProperty("action", out var act) ? act.GetString() : "";
                    if (action == "download")
                    {
                        if (!IsLoopback(remote))
                        {
                            await SendTo(ws, new { type = "notice", text = "Log download is only available from this PC" });
                            break;
                        }
                        await SaveLogsToDownloads(ws);
                        break;
                    }
                    await SendTo(ws, BuildLogs(action == "clear"));
                    break;
                }
                case "update":
                {
                    if (!IsLoopback(remote))
                    {
                        Broadcast(new { type = "notice", text = "Update/restart is only available from this PC" });
                        break;
                    }
                    if (Updater == null) break;
                    var action = doc.RootElement.TryGetProperty("action", out var ua) ? (ua.GetString() ?? "") : "";
                    if (action == "check") Updater.CheckNow();
                    else if (action == "apply")
                    {
                        if (!Updater.Ready)
                        {
                            Broadcast(new { type = "update", current = UpdateService.ReadCurrentVersion(), status = "error", latest = Updater.LatestVersion, ready = false });
                            Broadcast(new { type = "notice", text = "No update is ready to install" });
                            break;
                        }
                        Broadcast(new { type = "notice", text = "Installing update v" + Updater.LatestVersion + ", restarting..." });
                        var code = Updater.ApplyNow();
                        if (code != 0)
                        {
                            Broadcast(new { type = "update", current = UpdateService.ReadCurrentVersion(), status = "error", latest = Updater.LatestVersion, ready = Updater.Ready });
                            Broadcast(new { type = "notice", text = "Update could not be applied, check logs/app.log" });
                        }
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("ws message failed: " + ex.Message);
        }
    }

    // One in-flight dashboard search per socket: typing supersedes the
    // previous query, so cancel its run instead of stacking work
    // that fight prefetch for CPU. Only the latest query answers.
    readonly ConcurrentDictionary<WebSocket, CancellationTokenSource> _searchCts = new();

    void CancelSearch(WebSocket ws)
    {
        if (_searchCts.TryRemove(ws, out var old))
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    async Task _execSearch(WebSocket ws, string q)
    {
        CancelSearch(ws);
        if (string.IsNullOrWhiteSpace(q))
        {
            await SendTo(ws, new { type = "search", q = "", results = Array.Empty<object>() });
            return;
        }
        var cts = new CancellationTokenSource();
        _searchCts[ws] = cts;
        var ct = cts.Token;
        var sw = Stopwatch.StartNew();
        try
        {
            var results = await _music.SearchAsync(q, ct);
            if (ct.IsCancellationRequested) return;
            if (!_searchCts.TryGetValue(ws, out var cur) || cur != cts) return;
            await SendTo(ws, new { type = "search", q, results = results.Select(r => new
            {
                id = r.Id, title = r.Title, channel = r.Channel, duration = r.Duration, durationLabel = r.DurationLabel,
            }) });
            // search result returned to client
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer search
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            Log.Warn("search failed: " + ex.Message);
            await SendTo(ws, new { type = "search", q, results = Array.Empty<object>() });
        }
        finally
        {
            if (_searchCts.TryGetValue(ws, out var cur2) && cur2 == cts) _searchCts.TryRemove(ws, out _);
            try { cts.Dispose(); } catch { }
        }
    }

    void ApplyConfig(JsonElement root)
    {
        if (root.TryGetProperty("twitchChannel", out var tc) && tc.ValueKind == JsonValueKind.String)
            _cfg.Twitch.Channel = (tc.GetString() ?? "").Trim();
        if (root.TryGetProperty("tiktokUser", out var tu) && tu.ValueKind == JsonValueKind.String)
            _cfg.TikTok.Username = (tu.GetString() ?? "").Trim();
        if (root.TryGetProperty("twitchClientId", out var cid) && cid.ValueKind == JsonValueKind.String)
            _cfg.Twitch.ClientId = (cid.GetString() ?? "").Trim();
        if (root.TryGetProperty("twitchClientSecret", out var csec) && csec.ValueKind == JsonValueKind.String)
            _cfg.Twitch.ClientSecret = (csec.GetString() ?? "").Trim();
        if (root.TryGetProperty("musicCommand", out var cmd) && cmd.ValueKind == JsonValueKind.String)
            _cfg.Music.Command = (cmd.GetString() ?? "!sr").Trim();
        _cfg.Music.Command = ClampText(root, "musicCommand", _cfg.Music.Command, "!sr", 20);
        _cfg.Music.MaxTrackMinutes = ClampInt(root, "maxTrackMinutes", _cfg.Music.MaxTrackMinutes, 1, 60);
        _cfg.Music.MaxQueueLength = ClampInt(root, "maxQueueLength", _cfg.Music.MaxQueueLength, 1, 100);
        _cfg.Music.MaxQueryLength = ClampInt(root, "maxQueryLength", _cfg.Music.MaxQueryLength, 1, 200);
        _cfg.Music.RateLimitSeconds = ClampInt(root, "rateLimitSeconds", _cfg.Music.RateLimitSeconds, 0, 300);
        _cfg.Music.GlobalCooldownSeconds = ClampInt(root, "globalCooldownSeconds", _cfg.Music.GlobalCooldownSeconds, 0, 300);
        _cfg.Music.DefaultVolume = ClampInt(root, "defaultVolume", _cfg.Music.DefaultVolume, 0, 100);
        if (root.TryGetProperty("autoNextRadio", out var radio) && (radio.ValueKind == JsonValueKind.True || radio.ValueKind == JsonValueKind.False))
            _cfg.Music.AutoNextRadio = radio.GetBoolean();
        if (root.TryGetProperty("modVolume", out var mv) && (mv.ValueKind == JsonValueKind.True || mv.ValueKind == JsonValueKind.False))
            _cfg.Music.ModVolume = mv.GetBoolean();
        if (root.TryGetProperty("modRequests", out var mr) && (mr.ValueKind == JsonValueKind.True || mr.ValueKind == JsonValueKind.False))
            _cfg.Music.ModRequests = mr.GetBoolean();
        if (root.TryGetProperty("modTransport", out var mt) && (mt.ValueKind == JsonValueKind.True || mt.ValueKind == JsonValueKind.False))
            _cfg.Music.ModTransport = mt.GetBoolean();
        if (root.TryGetProperty("modSkip", out var ms) && (ms.ValueKind == JsonValueKind.True || ms.ValueKind == JsonValueKind.False))
            _cfg.Music.ModSkip = ms.GetBoolean();
        if (root.TryGetProperty("youtubeApiKey", out var yk) && yk.ValueKind == JsonValueKind.String)
        {
            var key = (yk.GetString() ?? "").Trim();
            if (key.Length > 0) _cfg.Music.YoutubeApiKey = key.Length > 200 ? key.Substring(0, 200) : key;
        }
        if (root.TryGetProperty("audioDevice", out var ad) && ad.ValueKind == JsonValueKind.String)
            _cfg.Music.AudioDevice = ClampText(root, "audioDevice", _cfg.Music.AudioDevice, "", 200);
        _cfg.Music.CrossfadeSeconds = ClampDouble(root, "crossfadeSeconds", _cfg.Music.CrossfadeSeconds, 0.5, 12);
        _cfg.Port = ClampInt(root, "port", _cfg.Port, 1024, 65535);
        if (root.TryGetProperty("requestsOpen", out var req) && (req.ValueKind == JsonValueKind.True || req.ValueKind == JsonValueKind.False))
            _cfg.Music.RequestsOpen = req.GetBoolean();
        _cfg.Save();
        ConfigApplied?.Invoke();
    }

    static string ClampText(JsonElement root, string name, string current, string fallback, int maxLen)
    {
        if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
        {
            var s = (v.GetString() ?? "").Trim();
            if (s.Length == 0) return fallback;
            return s.Length > maxLen ? s.Substring(0, maxLen) : s;
        }
        return current;
    }

    static int ClampInt(JsonElement root, string name, int current, int min, int max)
    {
        if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
            return Math.Clamp(v.GetInt32(), min, max);
        return current;
    }

    static double ClampDouble(JsonElement root, string name, double current, double min, double max)
    {
        if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
            return Math.Clamp(v.GetDouble(), min, max);
        return current;
    }

    async Task SaveLogsToDownloads(WebSocket ws)
    {
        try
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            var name = "StreamerHub-log-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".txt";
            var path = Path.Combine(downloads, name);
            var src = Path.Combine(AppPaths.BaseDir, "logs", "app.log");
            var content = File.Exists(src)
                ? await File.ReadAllTextAsync(src)
                : "No logs yet.\n";
            await File.WriteAllTextAsync(path, content);
            Log.Info("log saved to " + path);
            Broadcast(new { type = "notice", text = "Log saved to Downloads\\" + name });
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warn("open log folder failed: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("save log failed: " + ex.Message);
            await SendTo(ws, new { type = "notice", text = "Could not save log: " + ex.Message });
        }
    }

    object BuildLogs(bool clear)
    {
        if (clear)
        {
            try
            {
                var f = Path.Combine(AppPaths.BaseDir, "logs", "app.log");
                if (File.Exists(f)) File.Delete(f);
                return new { type = "logs", lines = Array.Empty<string>(), error = (string?)null };
            }
            catch (Exception ex)
            {
                return new { type = "logs", lines = Array.Empty<string>(), error = ex.Message };
            }
        }
        var tail = new List<string>();
        try
        {
            var f = Path.Combine(AppPaths.BaseDir, "logs", "app.log");
            if (File.Exists(f))
            {
                tail = File.ReadLines(f).ToList();
                if (tail.Count > 300) tail = tail.GetRange(tail.Count - 300, 300);
                tail.Reverse();
            }
        }
        catch { }
        return new { type = "logs", lines = tail, error = (string?)null };
    }

    string AfNow()
    {
        // Global chain carries fade-in only; fade-out is baked per track at load.
        var fade = _cfg.Music.Crossfade
            ? Math.Clamp(_cfg.Music.CrossfadeSeconds <= 0 ? 4 : _cfg.Music.CrossfadeSeconds, 0.5, 12)
            : 0;
        return MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, fade, -1);
    }

    public MpvPlayer? Mpv2 { get; set; }

    void SetAfAll(string af)
    {
        _mpv.SetAf(af);
        Mpv2?.SetAf(af);
    }

    static double[]? ReadDoubles(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        using var e = el.EnumerateArray();
        var list = new List<double>();
        while (e.MoveNext())
        {
            if (e.Current.ValueKind == JsonValueKind.Number) list.Add(e.Current.GetDouble());
            else return null;
        }
        return list.ToArray();
    }

    static TrackResult ToResult(JsonElement el, double durationFallback)
    {
        double d = el.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number
            ? du.GetDouble() : durationFallback;
        return new TrackResult
        {
            Id = el.GetProperty("id").GetString() ?? "",
            Title = el.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "",
            Channel = el.TryGetProperty("channel", out var ch) ? ch.GetString() ?? "" : "",
            Duration = d,
        };
    }

    public object BuildInit() => new
    {
        type = "init",
        theme = _theme,
        themeColor = _themeColor,
        cbmode = _cbMode,
        app = new
        {
            name = _cfg.AppName,
            layout = _cfg.Layout,
            command = _cfg.Music.Command,
            maxTrackMinutes = _cfg.Music.MaxTrackMinutes,
            maxQueueLength = _cfg.Music.MaxQueueLength,
            maxQueryLength = _cfg.Music.MaxQueryLength,
            rateLimitSeconds = _cfg.Music.RateLimitSeconds,
            globalCooldownSeconds = _cfg.Music.GlobalCooldownSeconds,
            autoNextRadio = _cfg.Music.AutoNextRadio,
            requestsOpen = _cfg.Music.RequestsOpen,
            modVolume = _cfg.Music.ModVolume,
            modRequests = _cfg.Music.ModRequests,
            modTransport = _cfg.Music.ModTransport,
            modSkip = _cfg.Music.ModSkip,
            fastPath = YoutubeResolver.FastPathState,
            fastPathDetail = YoutubeResolver.FastPathDetail,
            crossfadeSeconds = _cfg.Music.CrossfadeSeconds,
            audioDevice = _cfg.Music.AudioDevice,
            port = _cfg.Port,
            loopOne = _cfg.Music.LoopOne,
            defaultVolume = _cfg.Music.DefaultVolume,
            tiktokUser = _cfg.TikTok.Username,
            twitchChannel = _cfg.Twitch.Channel,
            volume = _cfg.Music.DefaultVolume,
        },
        setup = new
        {
            required = string.IsNullOrWhiteSpace(_cfg.Twitch.Channel) && string.IsNullOrWhiteSpace(_cfg.TikTok.Username),
        },
        account = new
        {
            twitchChannel = _cfg.Twitch.Channel,
            tiktokUser = _cfg.TikTok.Username,
        },
        conn = new
        {
            twitch = new { ok = TwitchConnected, detail = TwitchDetail },
            tiktok = new { ok = TikTokConnected, detail = TikTokDetail },
        },
        twitchViewers = TwitchViewers,
        chat = BuildChatInit(),
        activity = BuildActivityInit(),
        stats = StatsDto(),
        music = MusicDto(),
        update = new
        {
            current = UpdateService.ReadCurrentVersion(),
            status = Updater?.Status ?? "idle",
            latest = Updater?.LatestVersion ?? "",
            ready = Updater?.Ready ?? false,
        },
    };

    IEnumerable<object> BuildChatInit()
    {
        var s = _hub.Snapshot();
        return s.Skip(Math.Max(0, s.Count - 200)).Select(ChatDto);
    }

    IEnumerable<object> BuildActivityInit()
    {
        var s = _hub.ActivitySnapshot();
        return s.Skip(Math.Max(0, s.Count - 100)).Select(ActivityDto);
    }

    public void Broadcast(object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        foreach (var ws in _clients.Keys)
            if (ws.State == WebSocketState.Open)
                _ = SendSerializedAsync(ws, bytes);
    }

    public void PublishChat(ChatEntry e) => Broadcast(new { type = "chat", entry = ChatDto(e) });

    public void PublishStats() => Broadcast(new { type = "stats", stats = StatsDto() });

    public void PublishMusic() => Interlocked.Exchange(ref _musicDirty, 1);

    public void PublishActivity(ActivityEntry a) => Broadcast(new { type = "activity", text = a.Text, color = a.ColorHex, kind = a.Kind });

    public void PublishNotice(string text) => Broadcast(new { type = "notice", text });

    public void SetConn(ChatPlatform platform, bool ok, string detail)
    {
        if (platform == ChatPlatform.Twitch)
        {
            TwitchConnected = ok;
            TwitchDetail = detail;
        }
        else
        {
            TikTokConnected = ok;
            TikTokDetail = detail;
        }
        Broadcast(new
        {
            type = "conn",
            twitch = new { ok = TwitchConnected, detail = TwitchDetail },
            tiktok = new { ok = TikTokConnected, detail = TikTokDetail },
        });
    }

    public void SetTwitchViewers(long value)
    {
        TwitchViewers = value;
        Broadcast(new { type = "twitch-viewers", value });
    }

    async Task SendTo(WebSocket ws, object payload)
    {
        if (ws.State != WebSocketState.Open) return;
        await SendSerializedAsync(ws, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
    }

    async Task SendSerializedAsync(WebSocket ws, byte[] bytes)
    {
        var gate = _sendLocks.GetOrAdd(ws, _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync();
            try
            {
                if (ws.State != WebSocketState.Open) return;
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { gate.Release(); }
        }
        catch
        {
            _clients.TryRemove(ws, out _);
        }
    }

    static object ChatDto(ChatEntry e) => new
    {
        time = e.Time.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant().Replace(" ", ""),
        role = e.Role.ToString().ToLowerInvariant(),
        platform = e.Platform?.ToString().ToLowerInvariant(),
        user = e.Username,
        msg = e.Message,
        color = e.ColorHex,
        tag = e.Tag,
        isMod = e.IsMod,
        isBroad = e.IsBroadcaster,
        fanclubBadge = e.FanclubBadge,
        fanclubName = e.FanclubName,
        fanclubLevel = e.FanclubLevel,
        avatar = e.AvatarUrl,
        avatarFb = e.AvatarFallback,
        profileUrl = e.ProfileUrl,
        emotes = e.Emotes.Select(x => new { id = x.Id, uuid = x.Uuid, img = x.Image }),
    };

    public void PublishAvatar(ChatPlatform platform, string user, string avatarUrl) => Broadcast(new
    {
        type = "chat-avatar",
        platform = platform.ToString().ToLowerInvariant(),
        user,
        avatar = avatarUrl,
    });

    static object ActivityDto(ActivityEntry e) => new
    {
        time = e.Time.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant().Replace(" ", ""),
        kind = e.Kind,
        text = e.Text,
        color = e.ColorHex,
    };

    public object StatsDto()
    {
        var perMin = _hub.MessagesPerMinute();
        return new
        {
            total = _hub.TotalMessages,
            twitch = _hub.TwitchMessages,
            tiktok = _hub.TikTokMessages,
            twitchPerMin = perMin.Twitch,
            tiktokPerMin = perMin.TikTok,
            twitchViewers = TwitchViewers,
            viewers = _hub.ViewersTikTok,
            peakViewers = _hub.PeakViewers,
            likes = _hub.Liked,
            totalLikes = _hub.TotalLikes,
            gifts = _hub.Gifts,
            giftValue = _hub.GiftValue,
            follows = _hub.Follows,
            shares = _hub.Shares,
            joins = _hub.Joins,
        };
    }

    public object MusicDto()
    {
        lock (_music)
        {
            var dto = new
            {
                now = NowDto(_music.NowPlaying),
                queue = _music.QueueSnapshot.Select(NowDto),
                liked = _music.LikedSnapshot.Select(NowDto),
                history = _music.HistorySnapshot.Select(NowDto),
                blocked = _music.BlockedSnapshot.Select(NowDto),
                volume = _cfg.Music.DefaultVolume,
                command = _cfg.Music.Command,
                maxTrackMinutes = _cfg.Music.MaxTrackMinutes,
                position = _music.Position,
                playing = _music.Playing,
                radio = _cfg.Music.AutoNextRadio,
                requests = _cfg.Music.RequestsOpen,
crossfade = _cfg.Music.Crossfade,
        crossfadeSeconds = _cfg.Music.CrossfadeSeconds,
        loop = _cfg.Music.LoopOne,
                eq = _cfg.Music.Equalizer,
                loudness = _cfg.Music.Loudness,
            };
            return dto;
        }
    }

    static object? NowDto(Track? t)
    {
        if (t == null) return null;
        return new
        {
            id = t.Result.Id,
            title = t.Title,
            channel = t.Result.Channel,
            duration = t.Result.Duration,
            durationLabel = t.DurationLabel,
            by = t.RequestedBy,
            platform = t.RequestedPlatform?.ToString().ToLowerInvariant(),
        };
    }
}

