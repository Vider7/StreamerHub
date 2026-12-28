using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace StreamerHub;

internal sealed class BackendHost : IAsyncDisposable
{
    private AppConfig _cfg = new();
    private ChatHub? _hub;
    private TwitchChatService? _twitch;
    private TwitchAvatarService? _avatars;
    private TikTokChatService? _tiktok;
    private TwitchStatsService? _stats;
    private MusicEngine? _music;
    private MpvPlayer? _mpv;
    private MpvPlayer? _mpvB;
    private string _mpvExe = "mpv";
    private string _mpvDevice = "";
    private MpvPlayer? _active;
    private MpvPlayer? _fading;
    private WebApplication? _app;
    private WebSocketHub? _ws;
    private UpdateService? _updater;
    private MediaKeys? _mediaKeys;

    private double _lastPos;
    private volatile bool _lastPaused;
    private string? _overlapId;
    private bool _overlapSetup;
    private MpvPlayer? _preloadPlayer;
    private string? _preloadId;
    private string? _preloadForId;
    private bool _preloadReady;
    private volatile bool _preloadLoaded;
    private DateTime _preloadAtUtc = DateTime.MinValue;
    private string? _afCorrectedFor;
    private DateTime _preloadFailAt = DateTime.MinValue;
    private string? _preloadFailKey;
    private DateTime _lastSeekNoticeUtc = DateTime.MinValue;
    private string? _resolvingId;
    private double _resumeSeek;
    private bool _resumePlaying = true;
    private DateTime _lastSnapshotUtc = DateTime.MinValue;
    // The song restored from LastPlayed on startup. Kept around briefly so a
    // cold stream URL that fails does not skip straight to a radio track.
    private string? _restoreId;
    private double _restorePos;
    private bool _restorePlaying = true;
    private DateTime _restoreAtUtc = DateTime.MinValue;
    private int _restoreAttempts;
    const int RestoreMaxAttempts = 2;

    // Per-run key for the native window only. Without it the dashboard is not
    // reachable from an ordinary browser, even on loopback.
    private const string UiCookie = "sh_ui";
    private string _uiKey = "";

    public string Url { get; private set; } = "";
    public int Port { get; private set; }
    public event Action? QuitRequested;
    public event Action? RestartRequested;

    public async Task StartAsync(string[] args)
    {
        AudioCache.Init();
        Log.Info("StreamerHub desktop host starting");

        _cfg = AppConfig.Load();
        Port = ResolvePort(args);
        _uiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Url = "http://127.0.0.1:" + Port + "/?k=" + _uiKey;

        var hub = new ChatHub();
        var resolver = new YoutubeResolver(_cfg.Music);
        var music = new MusicEngine(_cfg.Music, resolver);
        music.PersistRequested += () => _cfg.Save();

        var avatars = new TwitchAvatarService(_cfg);
        var twitch = new TwitchChatService(_cfg, hub, avatars);
        var tiktok = new TikTokChatService(_cfg, hub);
        var stats = new TwitchStatsService(_cfg);

        _mpvExe = MpvPlayer.Locate(_cfg.Music.MpvPath, "mpv");
        _mpvDevice = _cfg.Music.AudioDevice;
        var mpv = new MpvPlayer(_mpvExe, _mpvDevice);
        var af0 = MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, FadeSeed(), -1);
        var mpvOk = mpv.Start(_cfg.Music.DefaultVolume, af0);
        if (mpvOk && _cfg.Music.LoopOne) mpv.SetLoop(true);

        var ws = new WebSocketHub(_cfg, hub, music, mpv);
        var updater = new UpdateService(_cfg.Updater, m => ws.Broadcast(m));
        ws.Updater = updater;

        _hub = hub; _music = music; _avatars = avatars; _active = mpv; _mpv = mpv;
        _twitch = twitch; _tiktok = tiktok; _stats = stats; _ws = ws; _updater = updater;
        ws.ActivePlayer = () => _active;
        ws.PauseAll = p => { try { _active?.SetPause(p); _fading?.SetPause(p); } catch { } };
        ws.RetryCurrent = RetryCurrent;
        ws.RestartRequested = () => RestartRequested?.Invoke();
        ws.ConfigApplied = () =>
        {
            _twitch?.Stop(); _twitch?.Start();
            _tiktok?.Stop(); _tiktok?.Start();
            _stats?.Stop(); _stats?.Start();
            ws.PublishNotice("Settings saved");
            ws.Broadcast(ws.BuildInit());
        };

        updater.PauseRequested += () => { try { _active?.SetPause(true); _fading?.SetPause(true); } catch { } Thread.Sleep(600); };
        updater.QuitRequested += () => QuitRequested?.Invoke();

        WireMusic(hub, music, stats, mpv, ws, resolver);

        // Global media keys (play/pause, next, previous). Must be created on
        // the same thread that runs the WinForms message loop, because the
        // WM_HOTKEY messages are pumped there.
        try
        {
            _mediaKeys = new MediaKeys(
                TogglePause,
                () => music.Skip(),
                () => music.Prev(),
                () => SetPaused(false),
                () => SetPaused(true));
        }
        catch (Exception ex)
        {
            Log.Warn("media keys: could not register: " + ex.Message);
        }

        _app = BuildApp(Port, ws, music);
        twitch.Start(); tiktok.Start(); stats.Start();
        await _app.StartAsync();
        updater.Start();
        if (!_cfg.Music.AutoNextRadio) { _cfg.Music.AutoNextRadio = true; try { _cfg.Save(); } catch { } }
        RestoreLastPlayed(music, mpv);
        Log.Info("backend listening on http://127.0.0.1:" + Port);
    }

    public async Task StopAsync()
    {
        try { CaptureLastPlayed(); } catch { }
        try { _cfg.Save(); } catch { }
        try { if (_ws != null) await _ws.CloseAllAsync(); } catch { }
        try
        {
            if (_app != null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _app.StopAsync(cts.Token);
            }
        }
        catch { }
        try { if (_app != null) await _app.DisposeAsync(); } catch { }
        ShutdownServices();
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private int ResolvePort(string[] args)
    {
        var port = Math.Clamp(_cfg.Port, 1024, 65535);
        var arg = args.FirstOrDefault(a => a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase));
        if (arg != null && int.TryParse(arg.Split('=')[1], out var p)) port = Math.Clamp(p, 1024, 65535);
        var bind = IPAddress.Loopback;
        if (PortAvailable(port, bind)) { _cfg.Port = port; return port; }
        var fallback = FindFreePort(bind);
        Log.Warn($"port {port} unavailable, using {fallback}");
        _cfg.Port = fallback;
        return fallback;
    }

    private static bool PortAvailable(int port, IPAddress bind)
    {
        try { using var l = new TcpListener(bind, port); l.Start(); l.Stop(); return true; }
        catch { return false; }
    }

    private static int FindFreePort(IPAddress bind)
    {
        using var l = new TcpListener(bind, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return port;
    }

    private WebApplication BuildApp(int port, WebSocketHub ws, MusicEngine music)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppPaths.BaseDir,
            WebRootPath = Path.Combine(AppPaths.BaseDir, "wwwroot"),
        });
        builder.WebHost.UseUrls("http://127.0.0.1:" + port);
        var app = builder.Build();

        // The dashboard belongs to the embedded window. A browser on this PC
        // can still reach the OBS overlay and the local APIs, but typing the
        // address in Chrome/Opera no longer opens StreamerHub.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (IsUnlockedPath(path)) { await next(); return; }

            var key = ctx.Request.Query["k"].ToString();
            if (key.Length == 0 && ctx.Request.Cookies.TryGetValue(UiCookie, out var cookieKey))
                key = cookieKey ?? "";
            if (!KeysMatch(key, _uiKey)) { ctx.Response.StatusCode = 404; return; }
            if (!ctx.Request.Cookies.ContainsKey(UiCookie))
                ctx.Response.Cookies.Append(UiCookie, _uiKey, new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Path = "/",
                });
            await next();
        });

        app.UseWebSockets();
        app.Map("/ws", ws.Handle);
        app.MapGet("/api/health", () => Results.Ok(new { ok = true, name = _cfg.AppName }));
        app.MapGet("/api/stream/{id}", (HttpContext ctx, string id) => AudioStream.Handle(music, ctx, id));
        app.MapGet("/api/thumb/{id}", (HttpContext ctx, string id) => ThumbStream.Handle(ctx, id));
        app.MapGet("/api/translate", (HttpContext ctx, string? q, string? to) => Translate.Handle(ctx, q, to));
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                var path = ctx.Context.Request.Path.Value ?? "";
                ctx.Context.Response.Headers.CacheControl = path.StartsWith("/assets", StringComparison.OrdinalIgnoreCase)
                    ? "public, max-age=31536000, immutable" : "no-store";
            }
        });

        // Update artifacts live next to the exe, not inside wwwroot, so a
        // web build never wipes them. Served on this machine (and LAN when
        // allowed) so the updater can fetch its own feed without external
        // hosting; point Updater.Feed elsewhere to distribute from a server.
        var feedDir = Path.Combine(AppPaths.BaseDir, "feed");
        try { Directory.CreateDirectory(feedDir); } catch { }
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(feedDir),
            RequestPath = "/feed",
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-store",
        });
        return app;
    }

    // OBS needs the overlay, the dashboard and overlay need /ws, and the
    // updater needs /feed. Nothing else is open without the window key.
    private static bool IsUnlockedPath(string path) =>
        path.Equals("/ws", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/overlay.html", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/feed/", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/favicon.svg", StringComparison.OrdinalIgnoreCase);

    private static bool KeysMatch(string given, string expected)
    {
        if (given.Length != expected.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));
    }

    private void WireMusic(ChatHub hub, MusicEngine music, TwitchStatsService stats, MpvPlayer mpv, WebSocketHub ws, YoutubeResolver resolver)
    {
        var commands = new CommandEngine(_cfg.Music, music, hub, resolver);
        commands.PersistRequested += () => _cfg.Save();
        commands.VolumeChanged += v => { v = Math.Clamp(v, CommandEngine.VolumeMin, CommandEngine.VolumeMax); _cfg.Music.DefaultVolume = v; _cfg.Save(); (_active ?? mpv).SetVolume(v); ws.PublishMusic(); };
        commands.PauseChanged += p => { try { _active?.SetPause(p); _fading?.SetPause(p); } catch { } };
        commands.RequestsChanged += on => ws.Broadcast(new { type = "requests", on });
        hub.MessageAdded += entry => { if (entry.Role == ChatRole.Chat && entry.Platform.HasValue) commands.Handle(entry.Platform.Value, entry.Username, entry.Message, entry.IsMod, entry.IsBroadcaster); };
        hub.MessageAdded += ws.PublishChat;
        _avatars!.AvatarResolved += (platform, user, url) => hub.SetAvatar(platform, user, url);
        hub.AvatarChanged += ws.PublishAvatar;
        hub.StatsChanged += ws.PublishStats;
        hub.ActivityAdded += ws.PublishActivity;

        var prewarming = new HashSet<string>();
        music.StateChanged += () => { SyncMusic(ws, music); PrewarmNext(music, prewarming); };
        music.Notice += m => Log.Info("music: " + m);
        stats.Notice += m => Log.Info("stats: " + m);

        WirePlayer(mpv, hub, music, ws);
        _twitch!.ConnectionChanged += (ok, detail) => ws.SetConn(ChatPlatform.Twitch, ok, detail);
        _tiktok!.ConnectionChanged += (ok, detail) => ws.SetConn(ChatPlatform.TikTok, ok, detail);
        stats.ViewerCountChanged += ws.SetTwitchViewers;
    }

    private void WirePlayer(MpvPlayer p, ChatHub hub, MusicEngine music, WebSocketHub ws)
    {
        p.Ended += () => ActiveEnded(p, music); p.Failed += () => ActiveFailed(p, music); p.Retrying += () => ActiveRetrying(p);
        p.PositionChanged += () => SyncMpv(ws, music);
        p.Loaded += () => PreloadLoaded(p);
        p.SeekFailed += () => SeekNotice(p, ws);
    }

    // The second mpv only exists while a crossfade is being prepared or played,
    // so an idle session does not carry a duplicate decoder the whole time.
    private MpvPlayer? EnsureMpvB()
    {
        if (_mpvB is { Available: true }) return _mpvB;
        RetireMpvB();
        var p = new MpvPlayer(_mpvExe, _mpvDevice, "streamerhub-mpv-b");
        var af = MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, 0, -1);
        if (!p.Start(_cfg.Music.DefaultVolume, af, killStale: false))
        {
            p.Dispose();
            Log.Warn("mpv second player unavailable; crossfade falls back to hard cut");
            return null;
        }
        if (_cfg.Music.LoopOne) p.SetLoop(true);
        _mpvB = p;
        if (_ws != null) _ws.Mpv2 = p;
        if (_hub != null && _music != null) WirePlayer(p, _hub, _music, _ws!);
        return p;
    }

    private void RetireMpvB()
    {
        var old = _mpvB;
        if (old == null) return;
        _mpvB = null;
        if (_ws != null) _ws.Mpv2 = null;
        if (_preloadPlayer == old) { _preloadPlayer = null; _preloadId = null; _preloadForId = null; _preloadReady = false; _preloadLoaded = false; }
        _ = Task.Run(() => { try { old.Dispose(); } catch { } });
    }

    private void PrewarmNext(MusicEngine music, HashSet<string> prewarming)
    {
        var ids = new List<string>();
        var now = music.NowPlaying?.Result.Id;
        if (!string.IsNullOrEmpty(now) && !AudioStream.IsCached(now) && !AudioCache.TryGet(now, out _, out _)) ids.Add(now);
        foreach (var q in music.QueueSnapshot)
        {
            if (ids.Count >= 4) break;
            if (!AudioStream.IsCached(q.Result.Id) && !AudioCache.TryGet(q.Result.Id, out _, out _)
                && q.Result.Id != _active?.CurrentId && !ids.Contains(q.Result.Id)) ids.Add(q.Result.Id);
        }
        foreach (var id in ids)
        {
            lock (prewarming) { if (!prewarming.Add(id)) continue; }
            _ = Task.Run(async () => { try { await AudioStream.PrewarmAsync(music, id); } catch { } finally { lock (prewarming) prewarming.Remove(id); } });
        }
    }

    private void PreloadLoaded(MpvPlayer p) { if (p == _preloadPlayer && _preloadId != null && p.CurrentId == _preloadId) _preloadLoaded = true; }
    private void SeekNotice(MpvPlayer p, WebSocketHub ws)
    {
        if (p != _active) return;
        var now = DateTime.UtcNow;
        if (now - _lastSeekNoticeUtc < TimeSpan.FromSeconds(10)) return;
        _lastSeekNoticeUtc = now;
        ws.PublishNotice("Couldn't jump there - the song is still downloading");
    }

    private void AbortPreload()
    {
        var p = _preloadPlayer;
        _preloadPlayer = null; _preloadId = null; _preloadForId = null; _preloadReady = false; _preloadLoaded = false;
        if (p != null && p != _active && p.Available) { try { p.CurrentId = null; p.StopAudio(); } catch { } }
    }

    private void SyncMusic(WebSocketHub ws, MusicEngine music)
    {
        ws.PublishMusic();
        var active = _active;
        if (active == null || !active.Available) return;
        var now = music.NowPlaying;
        if (_restoreId != null && now != null && now.Result.Id != _restoreId) _restoreId = null;
        if (_overlapSetup) return;
        if (_preloadId != null)
        {
            var head = music.QueueSnapshot.FirstOrDefault();
            if (now == null || now.Result.Id != _preloadForId || head == null || head.Result.Id != _preloadId) AbortPreload();
        }
        if (now == null)
        {
            EndOverlap();
            if (active.CurrentId != null) { active.CurrentId = null; active.StopAudio(); }
            return;
        }
        // Manual skip with repeat-one can target the same track id; force a real reload.
        if (_fading == null && active.CurrentId == now.Result.Id && music.Position < 0.75 && active.Position > 1.5)
        {
            EndOverlap(); _afCorrectedFor = null;
            active.StopAudio();
            active.EnsureAudible();
            _lastPos = 0; _lastPaused = false;
            ws.Broadcast(new { type = "music-time", position = 0.0, playing = true });
            PlayResolved(now.Result.Id);
            return;
        }
        if (_fading != null && now.Result.Id == _overlapId) return;
        if (_preloadReady && _preloadPlayer is { } inc && _fading == null && now.Result.Id == _preloadId && inc.Available && inc.InTrack)
        {
            var old = active;
            _preloadPlayer = null; _preloadId = null; _preloadForId = null; _preloadReady = false;
            if (old != inc) { try { old.CurrentId = null; old.StopAudio(); old.FastPoll = false; } catch { } }
            _active = inc; _afCorrectedFor = now.Result.Id; inc.CurrentId = now.Result.Id;
            inc.EnsureAudible();
            inc.SetLoop(_cfg.Music.LoopOne); inc.SetVolume(_cfg.Music.DefaultVolume); inc.SetPause(false);
            Log.Info("crossfade adopt preloaded: " + now.Result.Id);
            return;
        }
        if (_fading != null || active.CurrentId != now.Result.Id)
        {
            var wasCrossfading = _fading != null;
            EndOverlap(); _afCorrectedFor = null;
            if (!wasCrossfading && active.CurrentId != null) active.StopAudio();
            active.CurrentId = now.Result.Id;
            active.EnsureAudible();
            _lastPos = 0; _lastPaused = false;
            ws.Broadcast(new { type = "music-time", position = 0.0, playing = true });
            PlayResolved(now.Result.Id);
        }
    }

    private void EndOverlap() { var f = _fading; if (f == null) return; _fading = null; _overlapId = null; try { f.StopAudio(); } catch { } }
    private double FadeSeed() => _cfg.Music.Crossfade ? Math.Clamp(_cfg.Music.CrossfadeSeconds <= 0 ? 4 : _cfg.Music.CrossfadeSeconds, 0.5, 12) : 0;
    private static double FadeSecs(AppConfig cfg) => Math.Clamp(cfg.Music.CrossfadeSeconds <= 0 ? 4 : cfg.Music.CrossfadeSeconds, 0.5, 12);
    private static double EffFade(AppConfig cfg, double durationSecs) { var f = FadeSecs(cfg); return durationSecs > 0 ? Math.Min(f, durationSecs / 2) : f; }

    private string AfForTrack(Track? t, bool fadeIn, double durationOverride = double.NaN, double fadeInLen = double.NaN)
    {
        var baseAf = MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, 0, -1);
        if (!_cfg.Music.Crossfade) return baseAf;
        var dur = !double.IsNaN(durationOverride) && durationOverride > 0 ? durationOverride : t?.Result.Duration ?? 0;
        var fade = EffFade(_cfg, dur);
        var inLen = !double.IsNaN(fadeInLen) && fadeInLen > 0 ? fadeInLen : fade;
        double start = dur > fade ? dur - fade : -1;
        if (!fadeIn && start < 0) return baseAf;
        return MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, fadeIn ? inLen : 0, start);
    }

    private bool OwnsCurrent(MpvPlayer p) => p == _active && p.CurrentId != null && p.CurrentId == _music?.NowPlaying?.Result.Id;
    private void ActiveEnded(MpvPlayer p, MusicEngine music) { if (p == _fading) { EndOverlap(); return; } if (!OwnsCurrent(p)) return; if (TryRestoreRetry(p, music)) return; EndOverlap(); music.OnClientEnded(); }
    private void ActiveFailed(MpvPlayer p, MusicEngine music) { if (p == _fading) { EndOverlap(); return; } if (!OwnsCurrent(p)) return; if (TryRestoreRetry(p, music)) return; EndOverlap(); music.OnClientFailed(); }
    private void ActiveRetrying(MpvPlayer p) { if (p == _fading) { EndOverlap(); return; } if (!OwnsCurrent(p)) return; RetryResolve(); }

    private void PlayResolved(string id)
    {
        if (_resolvingId == id) return;
        var active = _active; if (active == null) return;
        var track = _music?.NowPlaying;
        var af = track != null && track.Result.Id == id ? AfForTrack(track, fadeIn: false) : MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, 0, -1);
        _resolvingId = id;
        var resume = _resumeSeek > 0; var resumePos = _resumeSeek; var resumePlay = _resumePlaying;
        _resumeSeek = 0; _resumePlaying = true;
        try
        {
            if (active.CurrentId != id) return;
            var url = StreamUrl(id);
            if (resume) active.Resume(url, resumePos, resumePlay, af); else active.Play(url, af);
        }
        finally { _resolvingId = null; }
    }

    private void RetryResolve()
    {
        var active = _active; var id = active?.CurrentId;
        if (active == null || id == null || _resolvingId == id || active.CurrentId != id) return;
        _resumeSeek = 0; _resumePlaying = true;
        var track = _music?.NowPlaying;
        var af = track != null && track.Result.Id == id ? AfForTrack(track, fadeIn: false) : MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, 0, -1);
        active.RetryPlay(StreamUrl(id), af);
    }

    private string StreamUrl(string id) => "http://127.0.0.1:" + Port + "/api/stream/" + id;

    private void RetryCurrent()
    {
        var active = _active; var id = active?.CurrentId; if (active == null || id == null) return;
        var now = _music?.NowPlaying; if (now == null || now.Result.Id != id) return;
        AudioStream.ForgetUrl(id); _resolvingId = null;
        _ws?.PublishNotice("trying " + now.Result.Title + " again");
        RetryResolve();
    }

    private void SyncMpv(WebSocketHub ws, MusicEngine music)
    {
        var active = _active; var now = music.NowPlaying;
        if (now != null && active is { Available: true })
        {
            music.SetPosition(now.Result.Id, active.Position, !active.Paused);
            if (now.Result.Id == active.CurrentId) MaybeCorrectFadeOut(now, active);
        }
        if (active == null || !active.Available) return;
        MaybeFadeOut(music);
        if (_mpvB is { Available: true } b && _fading == null && _preloadPlayer != b && b != _active && !b.InTrack)
            RetireMpvB();
        if (Math.Abs(active.Position - _lastPos) < 0.5 && active.Paused == _lastPaused) return;
        _lastPos = active.Position; _lastPaused = active.Paused;
        ws.Broadcast(new { type = "music-time", position = _lastPos, playing = !_lastPaused });
        if ((DateTime.UtcNow - _lastSnapshotUtc).TotalSeconds > 5) { _lastSnapshotUtc = DateTime.UtcNow; try { CaptureLastPlayed(); _cfg.Save(); } catch { } }
    }

    private void MaybeCorrectFadeOut(Track now, MpvPlayer active)
    {
        if (!_cfg.Music.Crossfade || _fading != null) return;
        var id = now.Result.Id; if (_afCorrectedFor == id) return;
        var measured = active.Duration; if (measured <= 0) return;
        _afCorrectedFor = id;
        var meta = AfForTrack(now, false); var corrected = AfForTrack(now, false, measured);
        if (corrected == null || corrected == meta) return;
        try { active.SetAf(corrected ?? MpvPlayer.BuildAf(_cfg.Music.Equalizer, _cfg.Music.Loudness, 0, -1)); } catch { }
    }

    private void MaybeFadeOut(MusicEngine music)
    {
        var m = _active; if (m == null || !m.Available) return;
        var inZone = false;
        if (_cfg.Music.Crossfade && !_cfg.Music.LoopOne && _fading == null && !_overlapSetup)
        {
            var now = music.NowPlaying;
            if (now != null && !m.Paused && m.CurrentId == now.Result.Id)
            {
                var outDur = m.Duration > 0 ? m.Duration : now.Result.Duration;
                if (outDur > 0)
                {
                    var fade = EffFade(_cfg, outDur);
                    var remaining = outDur - m.Position;
                    if (remaining > 0)
                    {
                        inZone = remaining <= fade + 1.0;
                        if (remaining <= fade + 20.0) MaybePreload(music, now, m, fade, remaining);
                        else if (_preloadId != null) AbortPreload();
                        if (remaining <= fade) MaybeStartOverlap(music, m, fade, outDur);
                    }
                }
            }
        }
        try { m.FastPoll = inZone; } catch { }
    }

    private void MaybePreload(MusicEngine music, Track now, MpvPlayer m, double fade, double remaining)
    {
        if (_preloadId != null || remaining <= fade) return;
        var head = music.QueueSnapshot.FirstOrDefault(); if (head == null) return;
        var nextId = head.Result.Id; var key = now.Result.Id + "->" + nextId;
        if (key == _preloadFailKey && DateTime.UtcNow - _preloadFailAt < TimeSpan.FromSeconds(5)) return;
        if (!PreloadReady(nextId)) return;
        var incoming = m == _mpv ? EnsureMpvB() : _mpv; if (incoming == null || !incoming.Available) return;
        _preloadForId = now.Result.Id; _preloadId = nextId; _preloadPlayer = incoming; _preloadReady = false; _preloadLoaded = false; _preloadAtUtc = DateTime.UtcNow;
        incoming.CurrentId = nextId; incoming.SetLoop(false); incoming.SetVolume(_cfg.Music.DefaultVolume);
        incoming.LoadPaused(StreamUrl(nextId), AfForTrack(head, true, fadeInLen: fade));
        _ = WaitPreloadReadyAsync(nextId, incoming, head, fade);
    }

    private static bool PreloadReady(string id)
    {
        if (AudioCache.TryGet(id, out _, out _)) return true;
        if (AudioCache.TryGetActive(id, out var partial, out _) && AudioCache.IsPrefetching(id))
        { try { return new FileInfo(partial).Length >= 256 * 1024; } catch { return false; } }
        return false;
    }

    private async Task WaitPreloadReadyAsync(string nextId, MpvPlayer incoming, Track head, double fade)
    {
        try
        {
            var startDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (_preloadId == nextId && _preloadPlayer == incoming && !incoming.InTrack)
            {
                if (!incoming.Available || DateTime.UtcNow > startDeadline) { FailPreload(nextId); return; }
                await Task.Delay(50);
            }
            var readyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            while (_preloadId == nextId && _preloadPlayer == incoming)
            {
                if (!incoming.Available || !incoming.InTrack) { FailPreload(nextId); return; }
                if (_preloadLoaded && incoming.Duration > 0) break;
                if (DateTime.UtcNow > readyDeadline) break;
                await Task.Delay(50);
            }
            if (_preloadId != nextId || _preloadPlayer != incoming) return;
            var af = AfForTrack(head, true, incoming.Duration > 0 ? incoming.Duration : head.Result.Duration, fade);
            if (!string.IsNullOrWhiteSpace(af)) { try { incoming.SetAf(af); } catch { } }
            _preloadReady = true;
        }
        catch { }
    }

    private void FailPreload(string nextId)
    {
        Log.Warn("crossfade preload failed: " + nextId);
        _preloadFailKey = _preloadForId + "->" + nextId; _preloadFailAt = DateTime.UtcNow; AbortPreload();
    }

    private void MaybeStartOverlap(MusicEngine music, MpvPlayer m, double fade, double outDur)
    {
        if (_fading != null || _overlapSetup) return;
        var incoming = m == _mpv ? _mpvB : _mpv;
        _overlapSetup = true;
        try
        {
            if (incoming == null || !incoming.Available) { var cut = music.BeginOverlap(); if (cut != null) StartOverlap(cut); return; }
            if (_preloadId == null || !_preloadReady || _preloadPlayer != incoming || !incoming.InTrack) { AbortPreload(); return; }
            var next = music.BeginOverlap();
            if (next == null || next.Result.Id != _preloadId) { AbortPreload(); ReconcileAfterTrigger(music, m); return; }
            incoming.SetPause(false);
            _fading = m; _active = incoming; _overlapId = next.Result.Id; _afCorrectedFor = next.Result.Id;
            incoming.EnsureAudible();
            incoming.SetLoop(_cfg.Music.LoopOne); incoming.SetVolume(_cfg.Music.DefaultVolume);
            _preloadId = null; _preloadPlayer = null; _preloadForId = null; _preloadReady = false;
            try { m.FastPoll = false; incoming.FastPoll = false; } catch { }
        }
        catch { try { AbortPreload(); } catch { } }
        finally { _overlapSetup = false; }
    }

    private void ReconcileAfterTrigger(MusicEngine music, MpvPlayer m)
    {
        try
        {
            if (_fading != null || _active != m) return;
            var cur = music.NowPlaying; if (cur == null || m.CurrentId == cur.Result.Id) return;
            m.CurrentId = cur.Result.Id; _afCorrectedFor = null; PlayResolved(cur.Result.Id);
        }
        catch { }
    }

    private void StartOverlap(Track next)
    {
        var old = _active; var incoming = old == _mpv ? _mpvB : _mpv; var newId = next.Result.Id;
        if (old == null || incoming == null || !incoming.Available) { if (old != null) { old.CurrentId = newId; PlayResolved(newId); } return; }
        _fading = old; _active = incoming; _overlapId = newId;
        incoming.CurrentId = newId; incoming.SetLoop(_cfg.Music.LoopOne); incoming.SetVolume(_cfg.Music.DefaultVolume); incoming.EnsureAudible();
        incoming.Play(StreamUrl(newId), AfForTrack(next, true));
    }

    private void RestoreLastPlayed(MusicEngine music, MpvPlayer mpv)
    {
        var last = _cfg.Music.LastPlayed; if (last == null || string.IsNullOrEmpty(last.Id) || !mpv.Available) return;
        var pos = Math.Max(0, last.Position);
        if (last.Duration > 0 && pos >= last.Duration - 2) pos = 0; // finished track: start over instead of instant-end/skip
        _restoreId = last.Id;
        _restorePos = pos;
        _restorePlaying = last.Playing;
        _restoreAtUtc = DateTime.UtcNow;
        _restoreAttempts = 0;
        if (AudioCache.TryGet(last.Id, out _, out _))
        {
            StartRestored(music, last, pos);
            return;
        }
        // Resolve before handing mpv the stream so restore doesn't hit a cold
        // resolve on the critical path.
        _ = RestoreResolvedAsync(music, last, pos);
    }

    private async Task RestoreResolvedAsync(MusicEngine music, LastPlayedState last, double pos)
    {
        try { await AudioStream.PrewarmForcedAsync(music, last.Id); }
        catch (Exception ex) { Log.Warn("music: restore resolve failed: " + ex.Message); }
        if (_restoreId != last.Id) return; // something else started meanwhile
        StartRestored(music, last, pos);
    }

    private void StartRestored(MusicEngine music, LastPlayedState last, double pos)
    {
        if (_restoreId != last.Id) return;
        _resumeSeek = pos; _resumePlaying = last.Playing;
        Log.Info("music: restoring " + (last.Title.Length > 0 ? last.Title : last.Id) + " at " + pos.ToString("0.0") + "s");
        music.Resume(new TrackResult { Id = last.Id, Title = last.Title.Length > 0 ? last.Title : "resumed track", Channel = last.Channel ?? "", Duration = last.Duration }, pos, last.Playing);
    }

    // True when a failed/ended player belongs to the just-restored song and is
    // worth another pass instead of advancing the queue.
    private bool TryRestoreRetry(MpvPlayer p, MusicEngine music)
    {
        var id = _restoreId;
        if (id == null || p != _active || p.CurrentId != id) return false;
        var now = music.NowPlaying;
        if (now == null || now.Result.Id != id) return false;
        if (DateTime.UtcNow - _restoreAtUtc > TimeSpan.FromSeconds(45)) return false;
        if (_restoreAttempts >= RestoreMaxAttempts) return false;
        // A song that actually reached its end is not a failure.
        var dur = now.Result.Duration;
        if (dur > 0 && p.Position >= dur - 2) return false;
        if (dur <= 0 && p.Position > 10) return false;
        _restoreAttempts++;
        Log.Warn("music: restored song did not play, retrying (" + _restoreAttempts + "/" + RestoreMaxAttempts + ")");
        _ = RetryRestoredAsync(p, id);
        return true;
    }

    private async Task RetryRestoredAsync(MpvPlayer p, string id)
    {
        try
        {
            await Task.Delay(600);
            AudioStream.ForgetUrl(id);
            await AudioStream.PrewarmForcedAsync(_music!, id);
            var now = _music?.NowPlaying;
            if (now == null || now.Result.Id != id || p != _active || p.CurrentId != id) return;
            var af = AfForTrack(now, fadeIn: false);
            p.Resume(StreamUrl(id), _restorePos, _restorePlaying, af);
        }
        catch (Exception ex) { Log.Warn("music: restore retry failed: " + ex.Message); }
    }

    private void CaptureLastPlayed()
    {
        if (_music?.NowPlaying is not { } np) return;
        if (_active is not { Available: true } m) return;
        var pos = Math.Max(0, m.Position);
        // keep last good position if mpv transiently reports 0/unavailable
        var prev = _cfg.Music.LastPlayed;
        if (pos <= 0.5 && prev != null && prev.Id == np.Result.Id && prev.Position > 1)
            pos = prev.Position;
        _cfg.Music.LastPlayed = new LastPlayedState { Id = np.Result.Id, Title = np.Result.Title, Channel = np.Result.Channel, Duration = np.Result.Duration, Position = pos, Playing = !m.Paused };
    }

    private void SetPaused(bool paused)
    {
        var active = _active;
        if (active == null || active.CurrentId == null) return;
        try
        {
            active.SetPause(paused);
            _fading?.SetPause(paused);
            _lastPaused = paused;
        }
        catch (Exception ex)
        {
            Log.Warn("media keys: pause failed: " + ex.Message);
        }
    }

    private void TogglePause()
    {
        var active = _active;
        if (active == null || active.CurrentId == null) return;
        // _lastPaused mirrors what mpv last reported, so it stays the source
        // of truth for both the dashboard and the media keys.
        SetPaused(!_lastPaused);
    }

    private void ShutdownServices()
    {
        try { _mediaKeys?.Dispose(); } catch { }
        _mediaKeys = null;
        try { _twitch?.Stop(); } catch { }
        try { _avatars?.Dispose(); } catch { }
        try { _tiktok?.Stop(); } catch { }
        try { _stats?.Stop(); } catch { }
        try { _mpv?.Dispose(); } catch { }
        try { _mpvB?.Dispose(); } catch { }
        try { _updater?.Dispose(); } catch { }
    }

}
