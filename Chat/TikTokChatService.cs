using System.Collections.Concurrent;
using TikTokLiveSharp.Client;
using TikTokLiveSharp.Client.Config;
using TikTokLiveSharp.Debugging;
using TikTokLiveSharp.Events;

namespace StreamerHub;

public sealed class TikTokChatService : IDisposable
{
    readonly AppConfig _cfg;
    readonly ChatHub _hub;
    TikTokLiveClient? _client;
    CancellationTokenSource? _cts;
    int _generation;
    readonly ConcurrentDictionary<(string User, long GiftId), long> _streakTally = new();
    // First-seen joiners, reset per session (Start). Rejoins are skipped so
    // the counter and feed only care about new people.
    readonly HashSet<string> _seenJoiners = new(StringComparer.OrdinalIgnoreCase);

    public event Action<bool, string>? ConnectionChanged;

    public TikTokChatService(AppConfig cfg, ChatHub hub)
    {
        _cfg = cfg;
        _hub = hub;
    }

    public void Start()
    {
        var username = (_cfg.TikTok.Username ?? "").Trim();
        if (username.StartsWith("@")) username = username.Substring(1);
        if (username.Length == 0)
        {
            ConnectionChanged?.Invoke(false, "no username in config");
            return;
        }
        Log.Info($"tiktok: connecting to @{username}");

        lock (_seenJoiners) _seenJoiners.Clear();
        var gen = Interlocked.Increment(ref _generation);
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => Supervisor(username, gen, token));
    }

    async Task Supervisor(string username, int gen, CancellationToken token)
    {
        var delay = TimeSpan.Zero;
        while (!token.IsCancellationRequested)
        {
            if (delay > TimeSpan.Zero)
            {
                Log.Info($"tiktok: reconnecting in {delay.TotalSeconds:0}s");
                try { await Task.Delay(delay, token); }
                catch (OperationCanceledException) { return; }
            }
            try
            {
                await RunClientAsync(username, gen, token);
                delay = TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn("tiktok: connection lost (" + ex.Message + "), will retry");
                delay = delay <= TimeSpan.Zero
                    ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }

    async Task RunClientAsync(string username, int gen, CancellationToken token)
    {
        var c = new TikTokLiveClient(
            uniqueID: username,
            logDebug: false,
            logLevel: LogLevel.Error | LogLevel.Warning,
            customSigningServer: NullIfEmpty(_cfg.TikTok.CustomSigningServer),
            signingServerApiKey: NullIfEmpty(_cfg.TikTok.SigningServerApiKey));

        c.OnConnected += (_, _) =>
        {
            if (gen != _generation) return;
            ConnectionChanged?.Invoke(true, "connected to @" + username);
        };
        c.OnDisconnected += (_, _) =>
        {
            if (gen != _generation) return;
            ConnectionChanged?.Invoke(false, "disconnected");
        };
        c.OnChatMessage += (_, e) =>
        {
            var user = e.Sender?.UniqueId ?? "?";
            var msg = e.Message;
            var isMod = e.UserIdentity?.IsModeratorOfHost == true;
            var isBroad = e.UserIdentity?.IsHost == true;
            var (badge, club, level) = Fanclub(e.Sender);
            if (e.UserIdentity?.IsSubscriberOfHost == true && badge.Length == 0)
                Log.Info($"tiktok fanclub: {user} is subscribed but sent no usable badge");
            var emotes = EmoteList(e.Emotes);
            if (emotes.Count > 0)
                Log.Info($"tiktok emote: {user} text=[{msg}] ids=[{string.Join(",", emotes.Select(x => x.Id))}]");
            if (string.IsNullOrWhiteSpace(msg) && emotes.Count == 0)
            {
                Log.Info($"tiktok chat dropped (no text, no sticker): {user}");
                return;
            }
            if (!string.IsNullOrWhiteSpace(msg) || emotes.Count > 0)
            {
                var avatar = ChatAvatars.TikTokAvatar(e.Sender);
                var fallback = ChatAvatars.TikTokAvatarFallback(user);
                if (avatar.Length == 0) avatar = fallback;
                else if (fallback == avatar) fallback = "";
                _hub.Message(ChatPlatform.TikTok, user, (msg ?? "").Trim(), isMod, isBroad, badge, club, level,
                    avatar, ChatAvatars.TikTokProfileUrl(user), emotes, fallback);
            }
        };
        c.OnEmoteChat += (_, e) =>
        {
            var user = e.User?.UniqueId ?? "?";
            var isMod = e.UserIdentity?.IsModeratorOfHost == true;
            var isBroad = e.UserIdentity?.IsHost == true;
            var (badge, club, level) = Fanclub(e.User);
            var emotes = EmoteList(e.Emotes);
            Log.Info($"tiktok emote-only: {user} ids=[{string.Join(",", emotes.Select(x => x.Id))}]");
            var avatarOnly = ChatAvatars.TikTokAvatar(e.User);
            var fallbackOnly = ChatAvatars.TikTokAvatarFallback(user);
            if (avatarOnly.Length == 0) avatarOnly = fallbackOnly;
            else if (fallbackOnly == avatarOnly) fallbackOnly = "";
            _hub.Message(ChatPlatform.TikTok, user, "", isMod, isBroad, badge, club, level,
                avatarOnly, ChatAvatars.TikTokProfileUrl(user), emotes, fallbackOnly);
        };
        c.OnGiftMessage += (t, e) =>
        {
            try
            {
                var name = e.User?.UniqueId ?? "?";
                var gift = e.Gift?.Name ?? "gift";
                var giftId = e.GiftId != 0 ? e.GiftId : (e.Gift?.Id ?? 0);
                var cost = (long)(e.Gift?.DiamondCost ?? 0);
                // TikTokLiveSharp versions expose different counters; use the largest sane one.
                var streak = Math.Max(e.RepeatCount, e.Amount);
                if (streak <= 0) streak = 1;

                // Some gifts are streakable and emit intermediate frames; count only final frame for streakables.
                var streakable = e.Gift?.Type == 1; // TikTokLiveSharp gift type 1 = streakable
                if (streakable && !e.StreakEnd)
                {
                    // Keep latest seen count but don't count yet.
                    _streakTally[(name, giftId)] = Math.Max(_streakTally.TryGetValue((name, giftId), out var seen) ? seen : 0L, streak);
                    return;
                }

                var key = (name, giftId);
                var last = _streakTally.TryGetValue(key, out var prev) ? prev : 0L;
                if (streak < last && streak <= 1)
                {
                    last = 0;
                    _streakTally.TryRemove(key, out _);
                }

                var delta = streak > last ? (streak - last) : (last == 0 ? streak : 0);
                if (delta <= 0 && streakable && e.StreakEnd)
                {
                    // End frame can repeat last total; if never counted, count the total once.
                    delta = streak;
                }
                if (delta <= 0) { if (e.StreakEnd) _streakTally.TryRemove(key, out _); return; }

                var diamonds = cost * delta;
                _streakTally[key] = streak;
                _hub.AddStat(0, delta, diamonds, 0, 0, 0);
                _hub.Activity($"{name} sent {streak}x {gift}" + (diamonds > 0 ? $" ({diamonds} diamonds)" : ""), "#FF9F1C", "gift");
                Log.Info($"tiktok gift: {name} {gift} id={giftId} streak={streak} delta={delta} cost={cost} diamonds={diamonds} streakable={streakable} streakEnd={e.StreakEnd}");
                if (e.StreakEnd || !streakable) _streakTally.TryRemove(key, out _);
            }
            catch (Exception ex)
            {
                Log.Warn("tiktok gift parse failed: " + ex.Message);
            }
        };
        c.OnFollow += (_, e) =>
        {
            var name = e.User?.UniqueId ?? "?";
            _hub.AddStat(0, 0, 0, 1, 0, 0);
            _hub.Activity($"{name} followed", "#A06BFF", "follow");
        };
        c.OnShare += (_, e) =>
        {
            var name = e.User?.UniqueId ?? "?";
            _hub.AddStat(0, 0, 0, 0, 1, 0);
            _hub.Activity($"{name} shared the live", "#E0A25E", "share");
        };
        c.OnLike += (_, e) =>
        {
            if (e.Total > 0) _hub.SetTotalLikes(e.Total);
            else _hub.AddStat(1, 0, 0, 0, 0, 0);
        };
        c.OnSubscribe += (_, e) =>
        {
            var name = e.User?.UniqueId ?? "?";
            _hub.Activity($"{name} subscribed", "#C89BD9", "subscribe");
        };
        c.OnJoin += (_, e) =>
        {
            var id = (e.User?.UniqueId ?? "").Trim();
            if (id.Length == 0)
            {
                _hub.AddStat(0, 0, 0, 0, 0, 1);
                return;
            }
            lock (_seenJoiners)
            {
                if (!_seenJoiners.Add(id)) return; // rejoin, skip
            }
            _hub.AddStat(0, 0, 0, 0, 0, 1);
            _hub.Activity($"{id} joined", "#A3C9AE", "join");
        };
        c.OnRoomUpdate += (_, e) =>
        {
            _hub.ViewerCount((int)e.NumberOfViewers);
        };
        c.OnLiveEnded += (_, _) =>
        {
            if (gen != _generation) return;
            ConnectionChanged?.Invoke(false, "live ended");
        };

        _client = c;
        Log.Info("tiktok: connected, waiting for a live");
        await Task.Run(() => c.Run(token), token);
    }

    static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    static (string Badge, string Club, int Level) Fanclub(TikTokLiveSharp.Events.Objects.User? sender)
    {
        try
        {
            if (sender == null) return ("", "", 0);
            // 1. Dedicated fanclub block.
            var info = sender.FansClub_Info;
            if (info != null)
            {
                var img = FirstUrl(info.Badge);
                if (img != null)
                {
                    var data = sender.Fans_Club?.Data;
                    return (img, data?.ClubName ?? "", data != null ? data.Level : (int)info.FansLevel);
                }
            }
            // 2. Live subscription badge (super fans).
            var sub = sender.Subscribe_Info;
            if (sub != null && sub.IsSubscribedToAnchor)
            {
                var img = FirstUrl(sub.Badge?.OriginImg) ?? FirstUrl(sub.Badge?.PreviewImg);
                if (img != null) return (img, "", 0);
            }
            // 3. Legacy fanclub data with per-level icons.
            {
                var data = sender.Fans_Club?.Data;
                if (data != null)
                {
                    var icons = data.Badge?.Icons;
                    TikTokLiveSharp.Events.Objects.Picture? pic = null;
                    if (icons != null && icons.Count > 0)
                    {
                        if (data.Level > 0 && icons.TryGetValue(data.Level, out var exact)) pic = exact;
                        else pic = icons.Values.FirstOrDefault();
                    }
                    var url = FirstUrl(pic);
                    if (url != null) return (url, data.ClubName ?? "", data.Level);
                }
            }
            // 4. Display badges shipped with the message (last resort).
            if (sender.Badges != null)
            {
                foreach (var b in sender.Badges)
                {
                    if (b == null) continue;
                    var img = FirstUrl(b.Image?.Image) ?? FirstUrl(b.Combine?.Icon);
                    if (img == null) continue;
                    var name = b.Combine?.String ?? b.Combine?.Text?.DefaultPattern ?? "";
                    return (img, name, 0);
                }
            }
            return ("", "", 0);
        }
        catch { return ("", "", 0); }
    }

    static string? FirstUrl(TikTokLiveSharp.Events.Objects.Picture? pic) =>
        ChatAvatars.FirstPictureUrl(pic);

    static List<ChatEmote> EmoteList(System.Collections.Generic.IReadOnlyList<TikTokLiveSharp.Events.Objects.Emote>? emotes)
    {
        var list = new List<ChatEmote>();
        try
        {
            if (emotes == null) return list;
            foreach (var em in emotes)
            {
                if (em == null) continue;
                var img = ChatAvatars.FirstPictureUrl(em.Image);
                if (string.IsNullOrEmpty(img)) continue;
                list.Add(new ChatEmote { Id = em.Id ?? "", Uuid = em.Uuid ?? "", Image = img });
                if (list.Count >= 10) break;
            }
        }
        catch { }
        return list;
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        try { _cts?.Cancel(); } catch { }
        try { if (_client != null) { var _ = _client.Stop(); } } catch { }
        if (_client != null) ConnectionChanged?.Invoke(false, "disconnected");
        _client = null;
    }

    public void Dispose() => Stop();
}
