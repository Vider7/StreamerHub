namespace StreamerHub;

public sealed class CommandEngine
{
    // Chat volume bounds, in one place so the validation, the clamp and the
    // UI hint cannot drift apart. Low enough that a mod cannot deafen the
    // stream, high enough to actually turn it down.
    public const int VolumeMin = 5;
    public const int VolumeMax = 100;
    public static readonly string VolumeUsage = "usage: !volume " + VolumeMin + "-" + VolumeMax;

    readonly MusicConfig _cfg;
    readonly MusicEngine _player;
    readonly ChatHub _hub;
    readonly YoutubeResolver _resolver;

    readonly object _gate = new();
    readonly Dictionary<string, DateTime> _lastRequest = new();
    readonly HashSet<string> _inflight = new();

    public CommandEngine(MusicConfig cfg, MusicEngine player, ChatHub hub, YoutubeResolver resolver)
    {
        _cfg = cfg;
        _player = player;
        _hub = hub;
        _resolver = resolver;
    }

    public Action? PersistRequested;
    public Action<int>? VolumeChanged;
    public Action<bool>? PauseChanged;
    public Action<bool>? RequestsChanged;

    public void Handle(ChatPlatform platform, string username, string message, bool isMod = false, bool isBroadcaster = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var m = message.Trim();
        var parts = m.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        if (verb.Length < 2 || verb[0] != '!') return;

        var isStaff = isMod;

        if (verb == "!volume" || verb == "!requests" || verb == "!play" || verb == "!pause" || verb == "!pq")
        {
            if (!isStaff)
            {
                Reply(platform, "that command is mods only");
                return;
            }
            if (verb == "!pq")
            {
                if (!_cfg.ModTransport) { Reply(platform, "!pq is turned off"); return; }
                if (parts.Length < 2 || !int.TryParse(parts[1].Trim(), out var n) || n < 1)
                {
                    Reply(platform, "usage: !pq <#>");
                    return;
                }
                var played = _player.PlayQueueIndex(n - 1);
                Reply(platform, played == null ? "no song at #" + n : "playing #" + n + ": " + played);
                return;
            }
            if (verb == "!volume")
            {
                if (!_cfg.ModVolume) { Reply(platform, "!volume is turned off"); return; }
                if (parts.Length < 2 || !int.TryParse(parts[1].Trim(), out var v) || v < VolumeMin || v > VolumeMax)
                {
                    Reply(platform, VolumeUsage);
                    return;
                }
                VolumeChanged?.Invoke(v);
                Reply(platform, "volume set to " + v);
                return;
            }
            if (verb == "!requests")
            {
                if (!_cfg.ModRequests) { Reply(platform, "!requests is turned off"); return; }
                var arg = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : "";
                if (arg != "on" && arg != "off")
                {
                    Reply(platform, "usage: !requests on/off");
                    return;
                }
                var on = arg == "on";
                _cfg.RequestsOpen = on;
                PersistRequested?.Invoke();
                RequestsChanged?.Invoke(on);
                Reply(platform, "requests " + (on ? "opened" : "closed"));
                return;
            }
            if (!_cfg.ModTransport) { Reply(platform, verb + " is turned off"); return; }
            PauseChanged?.Invoke(verb == "!pause");
            Reply(platform, verb == "!pause" ? "paused" : "playing");
            return;
        }

        if (verb == "!skip" || verb == "!revoke" || verb == "!dq")
        {
            if (!isStaff)
            {
                Reply(platform, "that command is mods only");
                return;
            }
            if (!_cfg.ModSkip) { Reply(platform, verb + " is turned off"); return; }
            if (verb == "!dq")
            {
                if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
                {
                    Reply(platform, "usage: " + verb + " <#> or <#,#,#>");
                    return;
                }
                var nums = new List<int>();
                foreach (var piece in parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(piece, out var v))
                    {
                        var idx = v - 1;
                        if (idx >= 0 && !nums.Contains(idx)) nums.Add(idx);
                    }
                }
                if (nums.Count == 0)
                {
                    Reply(platform, "no valid queue numbers, usage: " + verb + " <#,#,#>");
                    return;
                }
                var removedParts = new List<string>();
                foreach (var idx in nums.OrderByDescending(x => x))
                {
                    var title = _player.RemoveAt(idx);
                    if (title != null) removedParts.Add(title);
                }
                if (removedParts.Count == 0)
                {
                    Reply(platform, "nothing was removed - check the queue numbers");
                    return;
                }
                Reply(platform, "removed " + removedParts.Count + ": " + string.Join(" | ", removedParts));
                return;
            }
            if (verb == "!skip")
            {
                if (_player.NowPlaying == null)
                {
                    Reply(platform, "nothing is playing to skip");
                    return;
                }
                _player.Skip();
                Reply(platform, "skipped by " + username);
            }
            else
            {
                var current = _player.NowPlaying;
                if (current == null)
                {
                    Reply(platform, "nothing is playing to revoke");
                    return;
                }
                _player.Block(current.Result);
                Reply(platform, "blocked: " + current.Result.Title + " - it won't play again");
            }
            return;
        }

        if (verb != _cfg.Command.ToLowerInvariant()) return;

        if (!_cfg.RequestsOpen)
        {
            Log.Info($"!sr closed, ignoring request from {username} [{platform}]");
            return;
        }

        var query = parts.Length > 1 ? parts[1].Trim() : "";
        if (query.Length == 0)
        {
            Log.Info($"!sr usage from {username} [{platform}] (no query)");
            Reply(platform, _cfg.Command + " <song name> to add a track");
            return;
        }
        if (LooksLikeLink(query))
        {
            Log.Info($"!sr link rejected from {username} [{platform}]");
            Reply(platform, "links aren't allowed, send the song name instead");
            return;
        }

        var now = DateTime.Now;
        lock (_gate)
        {
            if (_lastRequest.TryGetValue(username, out var last))
            {
                var wait = _cfg.RateLimitSeconds - (now - last).TotalSeconds;
                if (wait > 0)
                {
                    Log.Info($"!sr rate-limited: {username} [{platform}]");
                    Reply(platform, "wait " + Math.Ceiling(wait) + "s before the next request");
                    return;
                }
            }
            if (_inflight.Contains(username))
            {
                Log.Info($"!sr inflight dup: {username} [{platform}]");
                Reply(platform, "already searching a request for you");
                return;
            }
            // No global cooldown here on purpose. Two people asking at the
            // same time used to mean the second was silently refused, which
            // is the opposite of fair. Requests queue instead and are worked
            // through a small pool, so the wait happens after they have been
            // heard rather than by throwing their request away. The gap
            // between songs is applied at playback in MusicEngine.
            if (_pending.Count >= MaxPending)
            {
                Log.Info($"!sr queue full: {username} [{platform}]");
                Reply(platform, "too many requests coming in, try again in a moment");
                return;
            }
            _lastRequest[username] = now;
            _inflight.Add(username);
            if (query.Length > _cfg.MaxQueryLength) query = query.Substring(0, _cfg.MaxQueryLength);
            _pending.Enqueue(new Pending(username, query, platform));
            Log.Info($"!sr queued to search: {username} [{platform}] query=\"{query}\" depth={_pending.Count}");
        }
        Pump();
    }

    // Small fixed pool of searchers. Bounded so a burst of requests cannot
    // run resolver work each, but wide enough that two people asking
    // together both get served rather than one winning a coin flip.
    const int MaxWorkers = 3;
    const int MaxPending = 12;
    // How many search results to resolve before giving up on a request. Three
    // covers the common case (age-gated top hit, playable second) without
    // spending many resolves on a nonsense query.
    const int MaxCandidatesToTry = 3;
    static readonly SemaphoreSlim WorkerGate = new(MaxWorkers, MaxWorkers);
    readonly Queue<Pending> _pending = new();

    sealed record Pending(string Username, string Query, ChatPlatform Platform);

    static bool _pumping;

    void Pump()
    {
        lock (_gate)
        {
            if (_pumping) return;
            _pumping = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    Pending job;
                    lock (_gate)
                    {
                        // Clearing the flag here, while still holding the
                        // lock, is what stops a request arriving in the gap
                        // between an empty queue and shutdown from finding
                        // the pump already "running" and never being picked
                        // up. A caller that loses the race re-enters Pump.
                        if (_pending.Count == 0)
                        {
                            _pumping = false;
                            return;
                        }
                        job = _pending.Dequeue();
                    }
                    await WorkerGate.WaitAsync();
                    try { await RunRequestAsync(job); }
                    catch (Exception ex) { Log.Warn("request failed: " + ex.Message); }
                    finally { WorkerGate.Release(); }
                }
            }
            catch (Exception ex)
            {
                lock (_gate) _pumping = false;
                Log.Warn("request pump stopped: " + ex.Message);
            }
        });
    }

    async Task RunRequestAsync(Pending job)
    {
        var username = job.Username;
        var platform = job.Platform;
        try
        {
            var query = job.Query;
            var results = await _resolver.SearchAsync(query);
            // Verify before queueing. A top result that will not resolve (an
            // age-gated upload, typically) would otherwise sit in the queue
            // and get skipped the moment it started, wasting the viewer's
            // whole wait.
            var pick = await _resolver.PickPlayableAsync(results, MaxCandidatesToTry);
            if (pick.Track == null)
            {
                Log.Warn($"!sr no playable result for: \"{query}\" from {username} (tried {pick.Tried})");
                Reply(platform, pick.Skipped.Count > 0
                    ? "couldn't find a playable version of that one, sorry"
                    : "no playable result for that, try a clearer title");
                return;
            }
            var notice = _player.Request(pick.Track, username, platform);
            Log.Info($"!sr queued for {username}: {pick.Track.Title}" +
                (pick.Skipped.Count > 0 ? $" (skipped {pick.Skipped.Count} unavailable)" : ""));
            // Say when the version played is not the top search hit, so the
            // difference is not a surprise.
            if (pick.Skipped.Count > 0 && !notice.StartsWith("already got it"))
                notice += " (picked another version, the first one will not play)";
            Reply(platform, notice);
        }
        catch (Exception ex)
        {
            Log.Warn("request failed: " + ex.Message);
            Reply(platform, "something went wrong while searching");
        }
        finally
        {
            lock (_gate) _inflight.Remove(username);
        }
    }

    void Reply(ChatPlatform platform, string text)
    {
        if (text.Length == 0) return;
        _hub.Bot(text);
    }

    static bool LooksLikeLink(string s)
    {
        var t = s.Trim();
        if (t.IndexOf("://", StringComparison.Ordinal) >= 0) return true;
        var lower = t.ToLowerInvariant();
        return lower.Contains("youtube.com/") || lower.Contains("youtu.be/") || lower.Contains("watch?v=");
    }
}