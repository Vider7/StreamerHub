using System.Text.RegularExpressions;

namespace StreamerHub;

public sealed class MusicEngine
{
    readonly MusicConfig _cfg;
    readonly YoutubeResolver _resolver;

    readonly List<Track> _queue = new();
    readonly List<Track> _liked = new();
    readonly List<Track> _history = new();
    readonly List<Track> _blocked = new();
    readonly List<Track> _redo = new();
    int _generation;
    DateTime _lastStartUtc = DateTime.MinValue;
    bool _delayedStartPending;
    bool _radioBusy;
    bool _radioQueued;
    string? _radioEarlyFor;

    public Track? NowPlaying { get; private set; }
    public double Position { get; private set; }
    public bool Playing { get; private set; }

    public event Action? StateChanged;
    public event Action<string>? Notice;
    public Action? PersistRequested;

    public MusicEngine(MusicConfig cfg, YoutubeResolver resolver)
    {
        _cfg = cfg;
        _resolver = resolver;
        foreach (var s in _cfg.Queue)
        {
            if (string.IsNullOrEmpty(s.Id)) continue;
            var platform = s.Platform.ToLowerInvariant() switch
            {
                "twitch" => (ChatPlatform?)ChatPlatform.Twitch,
                "tiktok" => ChatPlatform.TikTok,
                _ => null,
            };
            _queue.Add(new Track
            {
                Result = new TrackResult { Id = s.Id, Title = s.Title, Channel = s.Channel, Duration = s.Duration },
                RequestedBy = s.RequestedBy,
                RequestedPlatform = platform,
            });
        }
        foreach (var s in _cfg.Liked)
        {
            if (string.IsNullOrEmpty(s.Id)) continue;
            _liked.Add(new Track
            {
                Result = new TrackResult { Id = s.Id, Title = s.Title, Channel = s.Channel, Duration = s.Duration },
                RequestedBy = "liked",
            });
        }
        foreach (var s in _cfg.Blocked)
        {
            if (string.IsNullOrEmpty(s.Id)) continue;
            _blocked.Add(new Track
            {
                Result = new TrackResult { Id = s.Id, Title = s.Title, Channel = s.Channel, Duration = s.Duration },
                RequestedBy = "blocked",
            });
        }
        StateChanged += SaveQueue;
    }

    void SaveQueue()
    {
        List<QueuedTrackState> snapshot;
        lock (_queue)
        {
            snapshot = _queue.Select(t => new QueuedTrackState
            {
                Id = t.Result.Id,
                Title = t.Result.Title,
                Channel = t.Result.Channel,
                Duration = t.Result.Duration,
                RequestedBy = t.RequestedBy,
                Platform = t.RequestedPlatform?.ToString().ToLowerInvariant() ?? "",
            }).ToList();
        }
        _cfg.Queue = snapshot;
        PersistRequested?.Invoke();
    }

    public IReadOnlyList<Track> QueueSnapshot
    {
        get { lock (_queue) return _queue.ToArray(); }
    }

    public int QueueCount
    {
        get { lock (_queue) return _queue.Count; }
    }

    public IReadOnlyList<Track> LikedSnapshot
    {
        get { lock (_liked) return _liked.ToArray(); }
    }

    public IReadOnlyList<Track> HistorySnapshot
    {
        get { lock (_history) return _history.TakeLast(15).Reverse().ToArray(); }
    }

    public IReadOnlyList<Track> BlockedSnapshot
    {
        get { lock (_blocked) return _blocked.ToArray(); }
    }

    public bool IsLiked(string id)
    {
        lock (_liked) return _liked.Any(t => t.Result.Id == id);
    }

    public bool IsBlocked(string id)
    {
        lock (_blocked) return _blocked.Any(t => t.Result.Id == id);
    }

    public void Block(TrackResult result)
    {
        var already = false;
        lock (_blocked)
        {
            if (_blocked.Any(t => t.Result.Id == result.Id))
            {
                already = true;
            }
            else
            {
                _blocked.Add(new Track { Result = result, RequestedBy = "blocked" });
                _cfg.Blocked = _blocked.Select(t => new BlockedTrackState
                {
                    Id = t.Result.Id,
                    Title = t.Result.Title,
                    Channel = t.Result.Channel,
                    Duration = t.Result.Duration,
                }).ToList();
            }
        }
        if (already)
        {
            StateChanged?.Invoke();
            PersistRequested?.Invoke();
            return;
        }
        lock (_queue) _queue.RemoveAll(t => t.Result.Id == result.Id);
        lock (_history) _history.RemoveAll(t => t.Result.Id == result.Id);
        if (NowPlaying?.Result.Id == result.Id) Skip();
        Notice?.Invoke("blocked: " + (string.IsNullOrEmpty(result.Title) ? result.Id : result.Title));
        StateChanged?.Invoke();
        PersistRequested?.Invoke();
        PrefetchNext();
    }

    public void Unblock(string id)
    {
        lock (_blocked)
        {
            var existing = _blocked.FirstOrDefault(t => t.Result.Id == id);
            if (existing == null) return;
            _blocked.Remove(existing);
            _cfg.Blocked = _blocked.Select(t => new BlockedTrackState
            {
                Id = t.Result.Id,
                Title = t.Result.Title,
                Channel = t.Result.Channel,
                Duration = t.Result.Duration,
            }).ToList();
        }
        StateChanged?.Invoke();
        PersistRequested?.Invoke();
    }

    public bool ToggleLike(TrackResult result)
    {
        bool liked;
        lock (_liked)
        {
            var existing = _liked.FirstOrDefault(t => t.Result.Id == result.Id);
            if (existing != null)
            {
                _liked.Remove(existing);
                liked = false;
            }
            else
            {
                _liked.Add(new Track { Result = result, RequestedBy = "liked" });
                liked = true;
            }
            _cfg.Liked = _liked.Select(t => new LikedTrackState
            {
                Id = t.Result.Id,
                Title = t.Result.Title,
                Channel = t.Result.Channel,
                Duration = t.Result.Duration,
            }).ToList();
        }
        StateChanged?.Invoke();
        PersistRequested?.Invoke();
        return liked;
    }

    // Track ids reach the filesystem (precache/<id>.bin) and shell out to
    // external processes, so anything but a plain id never enters the engine.
    static bool ValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // Has this song already been asked for? Checks the queue, what is playing
    // and recent history, so a viewer cannot stack the same track five times.
    // Matches on id first, then on the normalized title, so a different upload
    // of the same song ("Remix", "Acoustic", "(Official Video)") still counts
    // as a duplicate rather than a fresh request.
    public string? DuplicateOf(TrackResult result)
    {
        var norm = NormalizeTitle(result.Title);
        lock (_queue)
        {
            if (NowPlaying != null && SameTrack(NowPlaying.Result, result, norm))
                return "it is playing right now";
            for (var i = 0; i < _queue.Count; i++)
                if (SameTrack(_queue[i].Result, result, norm))
                    return "it is already in the queue at #" + (i + 1);
            // Recent history: catch "spam the same song every few minutes".
            foreach (var h in _history.TakeLast(10))
                if (SameTrack(h.Result, result, norm))
                    return "it just played";
        }
        return null;
    }

    static bool SameTrack(TrackResult have, TrackResult want, string wantNorm)
    {
        if (have.Id == want.Id) return true;
        if (wantNorm.Length == 0) return false;
        return NormalizeTitle(have.Title) == wantNorm;
    }

    // Resolve-checked entry points for dashboard play/queue. A search result
    // can be an age-gated upload that will never play, and queueing it leaves
    // the song on screen in silence. So: confirm it resolves, and if not, look
    // up the title and swap in a version that does.
    // Returns the track actually used, or null when nothing playable was found.
    public async Task<(TrackResult? Track, string Note)> VerifyPlayableAsync(TrackResult result)
    {
        if (!ValidId(result.Id) || IsBlocked(result.Id)) return (null, "that one is blocked");
        string? url = null;
        try { url = await _resolver.ResolveAudioUrlAsync(result.Id); }
        catch { }
        if (!string.IsNullOrEmpty(url)) return (result, "");
        if (IsBlocked(result.Id)) return (null, "that one is blocked");
        if (result.Duration > _cfg.MaxTrackMinutes * 60.0) return (null, "over the length limit");
        var where = result.Channel;
        if (string.IsNullOrWhiteSpace(where)) where = result.Title;
        List<TrackResult> hits;
        try { hits = await _resolver.SearchAsync(result.Title + " " + where); }
        catch { hits = new List<TrackResult>(); }
        // Skip the dead one we came from, and anything blocked or over-length.
        var pool = hits.Where(h => h.Id != result.Id && !IsBlocked(h.Id)
            && h.Duration > 0 && h.Duration <= _cfg.MaxTrackMinutes * 60.0).ToList();
        if (pool.Count == 0) return (null, "couldn't find a playable version");
        var pick = await _resolver.PickPlayableAsync(pool, 3);
        if (pick.Track == null) return (null, "couldn't find a playable version");
        Log.Info("swapped unplayable " + result.Id + " for " + pick.Track.Id + ": " + pick.Track.Title);
        return (pick.Track, "using another version, the first one will not play");
    }

    public string Request(TrackResult result, string by, ChatPlatform? platform)
    {
        if (!ValidId(result.Id))
        {
            return "invalid track id";
        }
        if (IsBlocked(result.Id))
        {
            return "that song is blocked";
        }
        if (result.Duration <= 0)
        {
            return "live or unknown-length streams are not supported";
        }
        if (result.Duration > _cfg.MaxTrackMinutes * 60.0)
        {
            return "track is longer than " + _cfg.MaxTrackMinutes + " minutes";
        }
        var dupe = DuplicateOf(result);
        if (dupe != null)
        {
            return "already got it - " + dupe;
        }
        bool started = false;
        lock (_queue)
        {
            if (_queue.Count >= _cfg.MaxQueueLength)
            {
                return "queue is full (" + _cfg.MaxQueueLength + ")";
            }
            _queue.Add(new Track { Result = result, RequestedBy = by, RequestedPlatform = platform });
            started = NowPlaying == null;
        }
        StateChanged?.Invoke();
        BeginOrNext();
        PrefetchNext();
        // Resolve + warm cache immediately so playback/search->queue feels instant.
        _ = Task.Run(async () =>
        {
            try { await _resolver.ResolveAudioUrlAsync(result.Id); } catch { }
            try { await AudioStream.PrewarmAsync(this, result.Id); } catch { }
            try { AudioCache.PrefetchMany(this, NowPlaying?.Result.Id ?? "", QueueSnapshot.Take(2).Select(t => t.Result.Id).ToList()); } catch { }
        });
        return (started ? "playing: " : "queued at #" + QueueCount + ": ") + result.Title;
    }

    public async Task<List<TrackResult>> SearchAsync(string query, CancellationToken ct = default)
        => await _resolver.SearchAsync(query, ct);

public async Task<string?> ResolveAudioUrlAsync(string id)
   => await _resolver.ResolveAudioUrlAsync(id);

void BeginOrNext()
    {
        Track? next;
        var delay = TimeSpan.Zero;
        lock (_queue)
        {
            if (NowPlaying != null || _queue.Count == 0) return;
            // Breathing room between any two songs starting back to back.
            // This used to be enforced when a request was accepted, which
            // meant a second viewer asking at the same time was refused
            // outright. Spacing playback instead loses nobody's request.
            {
                var since = (DateTime.UtcNow - _lastStartUtc).TotalSeconds;
                if (_cfg.GlobalCooldownSeconds > 0 && since < _cfg.GlobalCooldownSeconds - 0.2)
                    delay = TimeSpan.FromSeconds(_cfg.GlobalCooldownSeconds - since);
            }
            next = _queue[0];
            if (delay <= TimeSpan.Zero) _queue.RemoveAt(0);
        }
        if (delay > TimeSpan.Zero)
        {
            ScheduleStart(next, delay);
            return;
        }
        _lastStartUtc = DateTime.UtcNow;
        SetNowPlaying(next);
    }

    // Delays a queued track so the gap between songs is respected. The track
    // stays at the head of the queue so skip/duration ordering still works.
    void ScheduleStart(Track next, TimeSpan delay)
    {
        lock (_queue)
        {
            if (_delayedStartPending) return;
            _delayedStartPending = true;
        }
        Notice?.Invoke("next song in " + ((int)delay.TotalSeconds) + "s");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay);
                Track? toStart;
                lock (_queue)
                {
                    _delayedStartPending = false;
                    if (NowPlaying != null || _queue.Count == 0) return;
                    // The delayed track may have been removed or skipped
                    // while we waited. Starting whatever is at the head is
                    // correct; bailing out here left the queue stuck with
                    // nothing playing.
                    if (_queue[0].Result.Id != next.Result.Id)
                        Log.Info("delayed track changed, starting the queue head instead");
                    toStart = _queue[0];
                    _queue.RemoveAt(0);
                }
                _lastStartUtc = DateTime.UtcNow;
                SetNowPlaying(toStart);
            }
            catch (Exception ex)
            {
                lock (_queue) _delayedStartPending = false;
                Log.Warn("delayed start failed: " + ex.Message);
                // Never leave the queue stranded because of a failed timer.
                try { BeginOrNext(); } catch { }
            }
        });
    }

    public void SetPosition(string id, double seconds, bool playing)
    {
        lock (_queue)
        {
            if (NowPlaying == null || NowPlaying.Result.Id != id) return;
            var d = NowPlaying.Result.Duration;
            Position = d > 0 ? Math.Clamp(seconds, 0, d + 30) : Math.Max(0, seconds);
            Playing = playing;
        }
    }

    void SetNowPlaying(Track track, double position = 0, bool playing = true)
    {
        _autoAdvanceBlocked = false;
        _failStreak = 0;
        NowPlaying = track;
        Position = Math.Max(0, position);
        Playing = playing;
        // Set here as well as in BeginOrNext so a resumed track counts as a
        // start, and the gap still applies to whatever plays after it.
        _lastStartUtc = DateTime.UtcNow;
        _generation++;
        _radioEarlyFor = null;
        _cfg.LastPlayed = ToLastPlayed(track, Position, Playing);
        RefreshRadioForCurrent();
        StateChanged?.Invoke();
        Notice?.Invoke("playing: " + track.Title + (track.RequestedBy.Length > 0 ? " (by " + track.RequestedBy + ")" : ""));
        PrefetchNext();
    }

    public Track? BeginOverlap()
    {
        Track? next;
        lock (_queue)
        {
            if (NowPlaying == null || (_queue.Count == 0 && _redo.Count == 0)) return null;
            _history.Add(NowPlaying);
            if (_history.Count > 30) _history.RemoveAt(0);
            if (_redo.Count > 0)
            {
                next = _redo[^1];
                _redo.RemoveAt(_redo.Count - 1);
            }
            else
            {
                next = _queue[0];
                _queue.RemoveAt(0);
            }
            NowPlaying = next;
            Position = 0;
            Playing = true;
            _generation++;
            _radioEarlyFor = null;
            _cfg.LastPlayed = ToLastPlayed(next, 0, true);
        }
        RefreshRadioForCurrent();
        StateChanged?.Invoke();
        Notice?.Invoke("playing: " + next.Result.Title + (next.RequestedBy.Length > 0 ? " (by " + next.RequestedBy + ")" : ""));
        PrefetchNext();
        return next;
    }

    // Radio picks are tied to the song they were chosen for. Manual play,
    // going back, or jumping into the queue can leave a pick from an older
    // song at the front; drop those so the next song follows what is playing.
    // User-requested tracks are never touched.
    void RefreshRadioForCurrent()
    {
        string? cur;
        var dropped = 0;
        lock (_queue)
        {
            cur = NowPlaying?.Result.Id;
            if (cur != null)
            {
                for (var i = _queue.Count - 1; i >= 0; i--)
                {
                    var t = _queue[i];
                    if (!string.Equals(t.RequestedBy, "radio", StringComparison.OrdinalIgnoreCase)) continue;
                    if (t.RadioAnchor != null && string.Equals(t.RadioAnchor, cur, StringComparison.Ordinal)) continue;
                    _queue.RemoveAt(i);
                    dropped++;
                }
                if (_radioPool.Count > 0 && _radioPoolAnchor != null && !string.Equals(_radioPoolAnchor, cur, StringComparison.Ordinal))
                {
                    _radioPool.Clear();
                    _radioPoolAnchor = null;
                }
            }
        }
        if (dropped > 0)
            Log.Info("radio: dropped " + dropped + " queued pick(s) chosen for a different song; rebuilding for " + cur);
    }

    void PrefetchNext()
    {
        string? cur;
        List<string> upcoming;
        lock (_queue)
        {
            cur = NowPlaying?.Result.Id;
            // Download the current track (if it isn't cached yet) so a manual
            // play/skip can start from the growing local file instead of waiting
            // on a cold resolve + upstream open. Keep only one upcoming full
            // download to avoid splitting bandwidth on rapid skips.
            upcoming = _queue.Take(1).Select(t => t.Result.Id).ToList();
        }
        var wanted = new List<string>();
        if (!string.IsNullOrEmpty(cur) && !AudioCache.TryGet(cur, out _, out _)) wanted.Add(cur);
        foreach (var id in upcoming)
            if (!wanted.Contains(id)) wanted.Add(id);
        if (wanted.Count > 0 || !string.IsNullOrEmpty(cur))
        {
            AudioCache.PrefetchMany(this, cur ?? "", wanted);
        }
        if (upcoming.Count == 0 && cur != null) StartRadioEarlyFill();
    }

    static LastPlayedState ToLastPlayed(Track track, double position, bool playing) => new()
    {
        Id = track.Result.Id,
        Title = track.Result.Title,
        Channel = track.Result.Channel,
        Duration = track.Result.Duration,
        Position = position,
        Playing = playing,
    };

    public void PlayNow(TrackResult result)
    {
        if (!ValidId(result.Id) || IsBlocked(result.Id)) return;
        lock (_queue)
        {
            _generation++;
            // Keep the queue intact so a manual play doesn't wipe what's lined up.
            // Push current into history so Prev can return to it.
            if (NowPlaying != null)
            {
                _history.Add(NowPlaying);
                if (_history.Count > 30) _history.RemoveAt(0);
            }
            _redo.Clear();
        }
        SetNowPlaying(new Track { Result = result, RequestedBy = "you", RequestedPlatform = null });
    }

    public void Resume(TrackResult result, double position = 0, bool playing = true)
    {
        if (!ValidId(result.Id) || IsBlocked(result.Id)) return;
        SetNowPlaying(new Track { Result = result, RequestedBy = "you", RequestedPlatform = null }, position, playing);
    }

    public void OnClientEnded()
    {
        EndCurrent();
    }

// Consecutive load failures. A single hiccup should move on to the next
    // song, but when the player itself is broken every track fails the same
    // way, and skipping straight through the queue turns one fault into a
    // flood. After a few in a row, wait instead.
    const int FailStreakLimit = 3;
    static readonly TimeSpan FailStreakPause = TimeSpan.FromSeconds(8);
    int _failStreak;
    DateTime _failResumeAt = DateTime.MinValue;
    bool _autoAdvanceBlocked;

    public void OnClientFailed()
    {
        if (NowPlaying == null) return;
        var t = NowPlaying;
        _failStreak++;
        if (_failStreak >= FailStreakLimit)
        {
            _autoAdvanceBlocked = true;
            _failResumeAt = DateTime.UtcNow.Add(FailStreakPause);
            Log.Warn("music: " + FailStreakLimit + " tracks failed in a row; stopping auto-skip. last=" + t.Result.Id + " title=" + t.Title);
            lock (_queue)
            {
                NowPlaying = null;
                Position = 0;
                Playing = false;
                _generation++;
            }
            _cfg.LastPlayed = null;
            Notice?.Invoke("playback failed for multiple tracks. Auto-skip stopped - check logs/connection, then retry.");
            StateChanged?.Invoke();
            return;
        }
        EndCurrent();
        Notice?.Invoke("could not load, moving on: " + t.Title);
    }

    async Task ResumeAfterFailuresAsync()
    {
        try
        {
            var wait = _failResumeAt - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
            Log.Info("music: retrying after the load-failure pause");
            StartRadioFill();
        }
        catch (Exception ex)
        {
            Log.Warn("music: could not resume after failures: " + ex.Message);
        }
    }

    void EndCurrent()
    {
        Track? next = null;
        Track? repeat = null;
        lock (_queue)
        {
            if (NowPlaying == null) return;
            if (_autoAdvanceBlocked) return;
            _history.Add(NowPlaying);
            if (_history.Count > 30) _history.RemoveAt(0);

            // Natural end: repeat-one restarts current track when queue is empty.
            if (_cfg.LoopOne && _redo.Count == 0 && _queue.Count == 0)
            {
                repeat = NowPlaying;
            }
            else
            {
                NowPlaying = null;
                Position = 0;
                Playing = false;
                _generation++;
                // If we came here via Prev, return to the interrupted track first,
                // then continue with the real queue.
                if (_redo.Count > 0)
                {
                    next = _redo[^1];
                    _redo.RemoveAt(_redo.Count - 1);
                }
                else if (_queue.Count > 0)
                {
                    next = _queue[0];
                    _queue.RemoveAt(0);
                }
            }
        }

        if (repeat != null)
        {
            SetNowPlaying(repeat);
            return;
        }

        if (next != null)
        {
            SetNowPlaying(next);
        }
        else
        {
            _cfg.LastPlayed = null;
            StateChanged?.Invoke();
            StartRadioFill();
        }
    }

    public void Skip()
    {
        _autoAdvanceBlocked = false;
        _failStreak = 0;
        Track? next = null;
        Track? repeat = null;
        lock (_queue)
        {
            if (_redo.Count > 0)
            {
                if (NowPlaying != null)
                {
                    _history.Add(NowPlaying);
                    if (_history.Count > 30) _history.RemoveAt(0);
                }
                next = _redo[^1];
                _redo.RemoveAt(_redo.Count - 1);
            }
            else
            {
                if (NowPlaying != null)
                {
                    _history.Add(NowPlaying);
                    if (_history.Count > 30) _history.RemoveAt(0);
                }

                // Repeat-one means "keep replaying this track", but manual skip should
                // still advance when another track exists. If nothing is queued, restart it.
                if (_cfg.LoopOne && NowPlaying != null && _queue.Count == 0)
                {
                    repeat = NowPlaying;
                }
                else
                {
                    NowPlaying = null;
                    Position = 0;
                    Playing = false;
                    _generation++;
                    if (_queue.Count > 0)
                    {
                        next = _queue[0];
                        _queue.RemoveAt(0);
                    }
                }
            }
        }

        if (repeat != null)
        {
            // Force a real reload/restart even though the track id is unchanged.
            SetNowPlaying(repeat);
            return;
        }

        if (next != null)
        {
            SetNowPlaying(next);
        }
        else
        {
            _cfg.LastPlayed = null;
            _radioEarlyFor = null;
            lock (_queue) { _radioPool.Clear(); _radioPoolAnchor = null; }
            StateChanged?.Invoke();
            StartRadioFill();
        }
    }

    public void Stop()
    {
        lock (_queue)
        {
            _generation++;
            NowPlaying = null;
            Position = 0;
            Playing = false;
            _redo.Clear();
            _cfg.LastPlayed = null;
        }
        StateChanged?.Invoke();
        PrefetchNext();
    }

    public void Prev()
    {
        Track? prev = null;
        lock (_queue)
        {
            if (_history.Count == 0 && NowPlaying == null) return;
            if (_history.Count == 0) return;
            var cur = NowPlaying;
            prev = _history[^1];
            _history.RemoveAt(_history.Count - 1);
            if (cur != null) _redo.Add(cur);
        }
        if (prev != null)
        {
            SetNowPlaying(prev);
        }
    }

    public string? RemoveAt(int index)
    {
        string? removed = null;
        var removedRadio = false;
        var shouldRefill = false;
        lock (_queue)
        {
            if (index >= 0 && index < _queue.Count)
            {
                var t = _queue[index];
                removed = t.Title;
                removedRadio = string.Equals(t.RequestedBy, "radio", StringComparison.OrdinalIgnoreCase);
                _queue.RemoveAt(index);
                shouldRefill = _queue.Count == 0;
                if (shouldRefill)
                {
                    // Allow immediate refill for the same currently playing track.
                    _radioEarlyFor = null;
                }
            }
        }
        StateChanged?.Invoke();
        PrefetchNext();
        if (removedRadio || shouldRefill)
        {
            if (NowPlaying != null) StartRadioEarlyFill();
            else StartRadioFill();
        }
        return removed;
    }

    public void ClearQueue()
    {
        lock (_queue)
        {
            if (_queue.Count == 0) return;
            _queue.Clear();
            _radioEarlyFor = null;
            _radioPool.Clear();
            _radioPoolAnchor = null;
        }
        StateChanged?.Invoke();
        PrefetchNext();
        if (NowPlaying != null) StartRadioEarlyFill();
        else StartRadioFill();
    }

    // Jump a queued song straight to now-playing: the interrupted track goes
    // back to history (so Prev can bring it back), the pick plays now.
    public string? PlayAt(int index)
    {
        Track? pick = null;
        lock (_queue)
        {
            if (index < 0 || index >= _queue.Count) return null;
            pick = _queue[index];
            _queue.RemoveAt(index);
            if (NowPlaying != null)
            {
                _history.Add(NowPlaying);
                if (_history.Count > 30) _history.RemoveAt(0);
            }
        }
        if (pick == null) return null;
        SetNowPlaying(pick);
        return pick.Result.Title;
    }

    public void Move(int from, int to)
    {
        lock (_queue)
        {
            if (from < 0 || from >= _queue.Count || to < 0 || to >= _queue.Count || from == to) return;
            var track = _queue[from];
            _queue.RemoveAt(from);
            _queue.Insert(to, track);
        }
        StateChanged?.Invoke();
        PrefetchNext();
    }

    void StartRadioFill()
    {
        if (!_cfg.AutoNextRadio || _cfg.LoopOne) return;
        lock (_queue)
        {
            if (_radioBusy)
            {
                _radioQueued = true;
                return;
            }
            _radioBusy = true;
        }
        _ = Task.Run(FillRadioAsync);
    }

    void StartRadioEarlyFill()
    {
        string? cur;
        lock (_queue)
        {
            cur = NowPlaying?.Result.Id;
            if (cur == null || !_cfg.AutoNextRadio || _cfg.LoopOne || _queue.Count > 0) return;
            if (_radioEarlyFor == cur && !_radioBusy) return;
            if (_radioBusy) { _radioQueued = true; return; }
            _radioEarlyFor = cur;
            _radioBusy = true;
        }
        _ = Task.Run(() => FillRadioEarlyAsync(cur));
    }

    async Task FillRadioEarlyAsync(string currentId)
    {
        try
        {
            var pick = TryPopRadioPool(currentId);
            if (pick == null)
            {
                var found = await FetchRadioMixAsync(currentId);
                // Empty means the mix timed out or failed. PickRadioTrack
                // would clear the pool and set the anchor even with nothing
                // to give, so only replace the pool on a real result set.
                if (found.Count == 0) return;
                pick = PickRadioTrack(found, currentId);
            }
            if (pick == null) return;
            lock (_queue)
            {
                if (NowPlaying?.Result.Id != currentId) return;
                if (_queue.Any(q => q.Result.Id == pick.Result.Id)) return;
                _queue.Add(pick);
            }
            StateChanged?.Invoke();
            BeginOrNext();
            PrefetchNext();
            Log.Info("radio queued early: " + pick.Result.Title);
        }
        catch (Exception ex)
        {
            Log.Warn("radio early fill failed: " + ex.Message);
            lock(_queue){ if(_radioEarlyFor==currentId) _radioEarlyFor=null; }
        }
        finally
        {
            bool again;
            string? retryFor = null;
            lock (_queue)
            {
                _radioBusy = false;
                again = _radioQueued;
                _radioQueued = false;
                var now = NowPlaying?.Result.Id;
                // The song changed while this mix was loading. Don't leave the
                // old mix queued: start over for the song actually playing.
                if (_cfg.AutoNextRadio && !_cfg.LoopOne && now != null && !string.Equals(now, currentId, StringComparison.Ordinal)
                    && _queue.Count == 0 && _radioEarlyFor != now)
                {
                    _radioEarlyFor = now;
                    _radioBusy = true;
                    retryFor = now;
                    again = false;
                }
            }
            if (again) StartRadioFill();
            else if (retryFor != null) _ = Task.Run(() => FillRadioEarlyAsync(retryFor));
            else { lock (_queue) { if (_cfg.AutoNextRadio && !_cfg.LoopOne && NowPlaying?.Result.Id == currentId && _queue.Count == 0) _radioEarlyFor = null; } }
        }
    }

    // Radio mix fetch, hard-capped. A radio fill is background work: if YouTube
    // is slow the right answer is "keep using the pool", not a 20s stall on
    // every advance. Below interactive resolves and searches in priority, and
    // bounded so a hung fetch cannot hold the queue hostage.
    static readonly TimeSpan RadioMixTimeout = TimeSpan.FromSeconds(8);
    static readonly SemaphoreSlim RadioMixGate = new(1, 1);

    async Task<List<TrackResult>> FetchRadioMixAsync(string anchor)
    {
        if (!await RadioMixGate.WaitAsync(RadioMixTimeout))
        {
            Log.Warn("radio mix for " + anchor + ": another mix still running after "
                + (int)RadioMixTimeout.TotalSeconds + "s, skipping (pool kept)");
            return new List<TrackResult>();
        }
        try
        {
            var task = _resolver.SearchRelatedAsync(anchor);
            var done = await Task.WhenAny(task, Task.Delay(RadioMixTimeout));
            if (done != task)
            {
                // Abandoned, not cancelled: in-flight resolve work finishes on its
                // own and gets logged, we just stop waiting on it.
                Log.Warn("radio mix for " + anchor + ": timed out after "
                    + (int)RadioMixTimeout.TotalSeconds + "s, keeping current pool");
                return new List<TrackResult>();
            }
            return await task;
        }
        catch (Exception ex)
        {
            Log.Warn("radio mix for " + anchor + " failed: " + ex.GetType().Name + ": " + ex.Message);
            return new List<TrackResult>();
        }
        finally
        {
            RadioMixGate.Release();
        }
    }

    // Leftover candidates from the last related-mix fetch (YouTube returns
    // up to 30, radio plays one). Popping these first means most radio
    // transitions cost zero extra resolve runs. The pool belongs to the anchor it
    // was fetched for: play something else yourself and it goes stale, so a
    // mismatched anchor drops it and fetches fresh instead of queuing the
    // old genre forever.
    readonly List<TrackResult> _radioPool = new();
    string? _radioPoolAnchor;

    Track? TryPopRadioPool(string anchor)
    {
        List<TrackResult> pool;
        lock (_queue)
        {
            if (_radioPool.Count == 0) return null;
            if (_radioPoolAnchor != null && _radioPoolAnchor != anchor)
            {
                Log.Info("radio pool is for another song; fetching fresh for the new one");
                _radioPool.Clear();
                _radioPoolAnchor = null;
                return null;
            }
            pool = _radioPool.ToList();
            _radioPool.Clear();
        }
        var pick = PickRadioTrack(pool, anchor);
        if (pick == null) return null;
        Log.Info("radio pooled: " + pick.Result.Title);
        return pick;
    }

    Track? PickRadioTrack(List<TrackResult> found, string anchor)
    {
        List<string> seenTitles;
        HashSet<string> used;
        HashSet<string> recentChannels;
        Track? anchorTrack;
        lock (_queue)
        {
            seenTitles = new List<string>();
            foreach (var h in _history.TakeLast(10)) seenTitles.Add(NormalizeTitle(h.Result.Title));
            foreach (var q in _queue) seenTitles.Add(NormalizeTitle(q.Result.Title));
            seenTitles.RemoveAll(s => s.Length == 0);
            used = new HashSet<string>();
            foreach (var h in _history) used.Add(h.Result.Id);
            foreach (var q in _queue) used.Add(q.Result.Id);
            recentChannels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in _history.TakeLast(2))
                if (!string.IsNullOrWhiteSpace(h.Result.Channel)) recentChannels.Add(h.Result.Channel.Trim());
            if (NowPlaying != null && !string.IsNullOrWhiteSpace(NowPlaying.Result.Channel))
                recentChannels.Add(NowPlaying.Result.Channel.Trim());
            anchorTrack = NowPlaying?.Result.Id == anchor
                ? NowPlaying
                : _history.LastOrDefault(h => h.Result.Id == anchor);
        }
        var anchorTitle = NormalizeTitle(anchorTrack?.Result.Title);
        var anchorChannel = (anchorTrack?.Result.Channel ?? "").Trim();
        var anchorWords = new HashSet<string>(
            anchorTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3),
            StringComparer.OrdinalIgnoreCase);

        static bool SameChannel(string? a, string b) =>
            b.Length > 0 && string.Equals((a ?? "").Trim(), b, StringComparison.OrdinalIgnoreCase);

        var sameChannelStreak = 0;
        if (anchorChannel.Length > 0)
        {
            if (NowPlaying != null && SameChannel(NowPlaying.Result.Channel, anchorChannel)) sameChannelStreak++;
            for (var i = _history.Count - 1; i >= 0 && sameChannelStreak < 8; i--)
            {
                if (SameChannel(_history[i].Result.Channel, anchorChannel)) sameChannelStreak++;
                else break;
            }
        }

        // YouTube's related mix is ordered by closeness. Keep that as the
        // baseline, but boost title/artist matches so a mix can't drift into
        // an unrelated popular artist after a few tracks.
        int Score((TrackResult R, int Rank) e)
        {
            var score = 40 - e.Rank;
            var sameChannel = SameChannel(e.R.Channel, anchorChannel);
            if (sameChannel) score += 25;
            if (anchorWords.Count > 0)
                score += NormalizeTitle(e.R.Title).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Count(w => w.Length >= 3 && anchorWords.Contains(w)) * 12;
            if (recentChannels.Contains((e.R.Channel ?? "").Trim())) score -= 8;
            // After one same-artist radio pick, strongly prefer variety.
            if (sameChannel && sameChannelStreak >= 1) score -= 35 * sameChannelStreak;
            return score;
        }

        var eligible = new List<(TrackResult R, int Rank)>();
        var rank = 0;
        foreach (var r in found)
        {
            rank++;
            if (r.Duration <= 0 || r.Duration > _cfg.MaxTrackMinutes * 60.0) continue;
            var rn = NormalizeTitle(r.Title);
            if (rn.Length == 0) continue;
            var dup = seenTitles.Any(t => t == rn || t.Contains(rn, StringComparison.Ordinal) || rn.Contains(t, StringComparison.Ordinal));
            if (r.Id == anchor || used.Contains(r.Id) || dup || IsBlocked(r.Id)) continue;
            eligible.Add((r, rank));
        }
        if (eligible.Count == 0) return null;
        // Keep results close to the current track/artist. If the mix drifts,
        // prefer same-channel or title-word overlap instead of random genre jumps.
        var close = eligible.Where(e =>
        {
            var sameChannel = SameChannel(e.R.Channel, anchorChannel);
            if (sameChannel) return true;
            if (anchorWords.Count == 0) return false;
            var words = NormalizeTitle(e.R.Title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return words.Any(w => w.Length >= 3 && anchorWords.Contains(w));
        }).ToList();
        var basePool = close.Count > 0 ? close : eligible;
        // Don't let radio lock onto one artist/channel for long runs.
        if (sameChannelStreak >= 1)
        {
            var varied = basePool.Where(e => !SameChannel(e.R.Channel, anchorChannel)).ToList();
            if (varied.Count > 0) basePool = varied;
        }
        var ranked = basePool
            .OrderByDescending(Score)
            .ThenBy(e => recentChannels.Contains((e.R.Channel ?? "").Trim()) ? 1 : 0)
            .ThenBy(e => e.Rank)
            .ToList();
        // Pick randomly from the top related slice so radio feels varied but stays on-genre.
        var top = ranked.Take(Math.Min(12, ranked.Count)).ToList();
        var winner = top[Random.Shared.Next(top.Count)].R;
        // Stash the runners-up for THIS song. When a different song starts,
        // the pool is stale and a fresh mix is fetched instead.
        lock (_queue)
        {
            _radioPool.Clear();
            _radioPoolAnchor = anchor;
            var rest = ranked.Where(e => e.R.Id != winner.Id)
                .Take(30)
                .OrderBy(_ => Random.Shared.Next())
                .ToList();
            foreach (var e in rest) _radioPool.Add(e.R);
        }
        return new Track { Result = winner, RequestedBy = "radio", RequestedPlatform = null, RadioAnchor = anchor };
    }

    async Task FillRadioAsync()
    {
        string? anchor = null;
        lock (_queue)
        {
            if (_queue.Count > 0 || NowPlaying != null)
            {
                _radioBusy = false;
                return;
            }
            anchor = _history.Count > 0 ? _history[^1].Result.Id : null;
        }
        if (string.IsNullOrEmpty(anchor))
        {
            lock (_queue) _radioBusy = false;
            return;
        }
        try
        {
            var pick = TryPopRadioPool(anchor);
            if (pick == null)
            {
                var found = await FetchRadioMixAsync(anchor);
                if (found.Count == 0)
                {
                    Notice?.Invoke("radio: could not load new suggestions, will retry");
                    bool again;
                    lock (_queue) { _radioBusy = false; again = _radioQueued; _radioQueued = false; }
                    if (again) _ = Task.Run(FillRadioAsync);
                    else _ = Task.Run(async () => { await Task.Delay(4000); try { StartRadioFill(); } catch { } });
                    return;
                }
                pick = PickRadioTrack(found, anchor);
                if (pick == null)
                {
                    // Bad/stale pool anchor or all filtered out: reset and retry with fresh mix.
                    lock (_queue) { _radioPool.Clear(); _radioPoolAnchor = null; }
                    found = await FetchRadioMixAsync(anchor);
                    pick = PickRadioTrack(found, anchor);
                }
            }
            var added = false;
            if (pick != null)
            {
                lock (_queue)
                {
                    if (NowPlaying == null && !_queue.Any(q => q.Result.Id == pick.Result.Id))
                    {
                        _queue.Add(pick);
                        added = true;
                    }
                }
            }
            if (added)
            {
                StateChanged?.Invoke();
                BeginOrNext();
                PrefetchNext();
                _ = Task.Run(async () => { try { await _resolver.ResolveAudioUrlAsync(pick!.Result.Id); await AudioStream.PrewarmAsync(this, pick!.Result.Id); } catch { } });
                Notice?.Invoke("radio next");
            }
            else if (pick == null)
            {
                Notice?.Invoke("radio: no similar songs found, music stopped");
            }
            else
            {
                StateChanged?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("radio fill failed: " + ex.Message);
            Notice?.Invoke("radio: could not load more songs");
        }
        finally
        {
            bool again;
            lock (_queue)
            {
                _radioBusy = false;
                again = _radioQueued;
                _radioQueued = false;
            }
            if (again) _ = Task.Run(FillRadioAsync);
            else if (NowPlaying == null && QueueCount == 0 && _cfg.AutoNextRadio && !_cfg.LoopOne)
                _ = Task.Run(async () => { await Task.Delay(1500); try { StartRadioFill(); } catch { } });
        }
    }

    static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrEmpty(title)) return "";
        var s = title.ToLowerInvariant();
        s = Regex.Replace(s, @"[\(\{\[].*?[\)\}\]]", " ");
        s = Regex.Replace(s, @"\b(slowed|reverb|sped up|nightcore|8d|extended|remix|cover|clean|lyrics|1 hour|loop)\b", " ");
        s = Regex.Replace(s, @"[^a-z0-9]+", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
