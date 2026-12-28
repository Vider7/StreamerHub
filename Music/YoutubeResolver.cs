using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;
using YoutubeExplode.Playlists;

namespace StreamerHub;

public sealed class YoutubeResolver
{
    readonly MusicConfig _cfg;
    static readonly HttpClient YtHttp = CreateHttp();
    readonly YoutubeClient _yt = new(YtHttp);

    static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false
        };
        var http = new HttpClient(handler);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return http;
    }

    readonly ConcurrentDictionary<string, (DateTime At, Task<List<TrackResult>> Task)> _searchCache = new();
    const int SearchCacheTtlSeconds = 300;
    const int SearchCacheMax = 96;

    public sealed class PickResult
    {
        public TrackResult? Track;
        public List<string> Skipped = new();
        public int Tried;
    }

    public YoutubeResolver(MusicConfig cfg)
    {
        _cfg = cfg;
        FastResolveEnabled = true;
        FastPathState = "ok";
        FastPathDetail = "using YoutubeExplode in-process resolver";
        Log.Info("youtube resolver: YoutubeExplode in-process");
    }

    public static string LocateTool(string configured, string fallback) => configured;
    static bool CommandOnPath(string name) => false;

    public bool ToolFound => true;
    public static bool FastResolveEnabled { get; set; } = true;
    public static string FastPathState { get; private set; } = "ok";
    public static string FastPathDetail { get; private set; } = "using YoutubeExplode in-process resolver";
    static readonly ConcurrentDictionary<string, string> LastSource = new();
    public static string SourceFor(string id) => LastSource.TryGetValue(id, out var s) ? s : "yt-explode";

    readonly ConcurrentDictionary<string, Task<string?>> _resolveInflight = new();
    static readonly ConcurrentDictionary<string, (string Url, DateTime At)> _urlCache = new();
    static readonly TimeSpan UrlCacheTtl = TimeSpan.FromHours(4);

    static bool TryCachedUrl(string id, out string url)
    {
        url = "";
        if (!_urlCache.TryGetValue(id, out var e)) return false;
        if (DateTime.UtcNow - e.At >= UrlCacheTtl)
        {
            _urlCache.TryRemove(id, out _);
            return false;
        }
        url = e.Url;
        return true;
    }

    static void RememberUrl(string id, string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        _urlCache[id] = (url, DateTime.UtcNow);
        if (_urlCache.Count > 128) foreach (var k in _urlCache.Keys.Take(32)) _urlCache.TryRemove(k, out _);
        LastSource[id] = "yt-explode";
        if (LastSource.Count > 128) foreach (var k in LastSource.Keys.Take(32)) LastSource.TryRemove(k, out _);
    }

    public static void ForgetResolvedUrl(string id)
    {
        _urlCache.TryRemove(id, out _);
        LastSource.TryRemove(id, out _);
    }

    public static void NoteFastPathFailure(string id, string why)
    {
        Log.Warn("resolve playback failure for " + id + ": " + why);
    }

    public static bool FastPathTripped() => false;
    public void InvalidateUrl(string id) { LastSource.TryRemove(id, out _); }

    static readonly ConcurrentDictionary<string, DateTime> _unplayable = new();
    static readonly TimeSpan UnplayableTtl = TimeSpan.FromHours(1);

    public static bool IsUnplayable(string id)
    {
        if (!_unplayable.TryGetValue(id, out var at)) return false;
        if (DateTime.UtcNow - at > UnplayableTtl) { _unplayable.TryRemove(id, out _); return false; }
        return true;
    }

    static void NoteUnplayable(string id)
    {
        _unplayable.TryAdd(id, DateTime.UtcNow);
        if (_unplayable.Count > 128) foreach (var k in _unplayable.Keys.Take(32)) _unplayable.TryRemove(k, out _);
    }

    static bool IsPermanentFailure(Exception ex)
    {
        var s = (ex.Message ?? "").ToLowerInvariant();
        return s.Contains("private video")
            || s.Contains("video unavailable")
            || s.Contains("this video is unavailable")
            || s.Contains("removed by the uploader")
            || s.Contains("has been removed")
            || ex.GetType().Name.Contains("VideoUnavailable", StringComparison.OrdinalIgnoreCase)
            || ex.GetType().Name.Contains("VideoUnplayable", StringComparison.OrdinalIgnoreCase)
            || ex.GetType().Name.Contains("VideoRequiresPurchase", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<TrackResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        var key = query.Trim().ToLowerInvariant();
        if (key.Length == 0) return new List<TrackResult>();
        if (ct.CanBeCanceled) return await RunSearchAsync(query, ct);
        if (_searchCache.TryGetValue(key, out var entry)
            && DateTime.UtcNow - entry.At < TimeSpan.FromSeconds(SearchCacheTtlSeconds))
        {
            return await entry.Task;
        }
        var fresh = _searchCache.GetOrAdd(key, _ => (DateTime.UtcNow, RunSearchAsync(query, CancellationToken.None)));
        if (_searchCache.Count > SearchCacheMax)
        {
            foreach (var k in _searchCache.Keys.Take(32)) _searchCache.TryRemove(k, out _);
        }
        try
        {
            var results = await fresh.Task;
            if (results.Count == 0)
                _searchCache.TryRemove(new KeyValuePair<string, (DateTime, Task<List<TrackResult>>)>(key, fresh));
            return results;
        }
        catch
        {
            _searchCache.TryRemove(new KeyValuePair<string, (DateTime, Task<List<TrackResult>>)>(key, fresh));
            throw;
        }
    }

    public async Task<PickResult> PickPlayableAsync(List<TrackResult> results, int maxTries, CancellationToken ct = default)
    {
        var tried = 0;
        var skipped = new List<string>();
        foreach (var r in results)
        {
            if (tried >= maxTries) break;
            if (string.IsNullOrWhiteSpace(r.Id)) continue;
            tried++;
            string? url = null;
            try { url = await ResolveAudioUrlAsync(r.Id, ct); }
            catch (Exception ex) { Log.Info("pick: resolve threw for " + r.Id + ": " + ex.GetType().Name + ": " + ex.Message); }
            if (!string.IsNullOrEmpty(url)) return new PickResult { Track = r, Skipped = skipped, Tried = tried };
            Log.Info("pick: " + r.Id + " would not resolve (" + r.Title + "), trying the next result");
            skipped.Add(r.Id);
        }
        return new PickResult { Track = null, Skipped = skipped, Tried = tried };
    }

    async Task<List<TrackResult>> RunSearchAsync(string query, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var list = new List<TrackResult>();
        try
        {
            int n = 0;
            await foreach (var v in _yt.Search.GetVideosAsync(query, ct))
            {
                if (++n > 15) break;
                var id = v.Id.Value;
                if (string.IsNullOrWhiteSpace(id)) continue;
                list.Add(new TrackResult
                {
                    Id = id,
                    Title = v.Title ?? "(untitled)",
                    Channel = v.Author.ChannelTitle ?? "",
                    Duration = v.Duration?.TotalSeconds ?? 0,
                });
            }
            Log.Info("search '" + query.Trim() + "' gave " + list.Count + " results in " + sw.ElapsedMilliseconds + "ms (YoutubeExplode)");
            FastPathState = "ok";
            FastPathDetail = "search ok in " + sw.ElapsedMilliseconds + "ms via YoutubeExplode";
            return list;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn("search failed for '" + query.Trim() + "': " + ex.GetType().Name + ": " + ex.Message);
            FastPathState = "fallback";
            FastPathDetail = "search failed: " + ex.GetType().Name;
            return list;
        }
    }

    public Task<string?> ResolveAudioUrlAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return Task.FromResult<string?>(null);
        if (!ct.CanBeCanceled && TryCachedUrl(id, out var cached))
            return Task.FromResult<string?>(cached);
        if (ct.CanBeCanceled)
            return ResolveAudioUrlCoreAsync(id, ct);
        var task = _resolveInflight.GetOrAdd(id, key => ResolveAudioUrlCoreAsync(key, CancellationToken.None));
        task.ContinueWith(_ => _resolveInflight.TryRemove(new KeyValuePair<string, Task<string?>>(id, task)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    async Task<string?> ResolveAudioUrlCoreAsync(string id, CancellationToken ct)
    {
        if (TryCachedUrl(id, out var cached)) return cached;
        var url = await ResolveAudioUrlUncachedAsync(id, ct);
        RememberUrl(id, url);
        return url;
    }

    async Task<string?> ResolveAudioUrlUncachedAsync(string id, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var url = await ResolveWithYoutubeExplodeAsync(id, ct);
                if (!string.IsNullOrEmpty(url))
                {
                    LastSource[id] = "yt-explode";
                    FastPathState = "ok";
                    FastPathDetail = "last resolve ok in " + sw.ElapsedMilliseconds + "ms via YoutubeExplode";
                    Log.Info("resolve " + id + " ok in " + sw.ElapsedMilliseconds + "ms (YoutubeExplode)" + (attempt > 1 ? " (attempt " + attempt + ")" : ""));
                    return url;
                }
                last = null;
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                last = ex;
                Log.Warn("resolve YoutubeExplode attempt " + attempt + "/3 failed for " + id + " in " + sw.ElapsedMilliseconds + "ms: " + ex.GetType().Name + ": " + ex.Message);
                if (IsPermanentFailure(ex))
                {
                    _unplayable.TryAdd(id, DateTime.UtcNow);
                    break;
                }
                if (attempt < 3)
                {
                    try { await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), ct); } catch (OperationCanceledException) { throw; }
                }
            }
        }

        if (last != null)
        {
            Log.Warn("resolve detail " + id + ": " + last);
            FastPathState = "failing";
            FastPathDetail = "resolve failed: " + last.GetType().Name + " - " + last.Message;
            return null;
        }

        FastPathState = "failing";
        FastPathDetail = "resolve failed: no audio stream";
        Log.Warn("resolve failed for " + id + " in " + sw.ElapsedMilliseconds + "ms: no audio stream");
        return null;
    }

    async Task<string?> ResolveWithYoutubeExplodeAsync(string id, CancellationToken ct)
    {
        // Fresh client per attempt avoids stale internal state; shared HttpClient keeps browser headers.
        var yt = new YoutubeClient(YtHttp);
        var manifest = await yt.Videos.Streams.GetManifestAsync(new VideoId(id), ct);
        IAudioStreamInfo? best = manifest.GetAudioOnlyStreams()
            .OrderByDescending(s => s.Bitrate.BitsPerSecond)
            .ThenByDescending(s => AudioCodecScore(s.AudioCodec))
            .ThenByDescending(s => s.Container == Container.WebM)
            .FirstOrDefault();
        if (best == null)
        {
            best = manifest.GetMuxedStreams()
                .OrderByDescending(s => s.Bitrate.BitsPerSecond)
                .ThenByDescending(s => AudioCodecScore(s.AudioCodec))
                .ThenByDescending(s => s.Container == Container.WebM)
                .FirstOrDefault();
        }
        var url = best?.Url;
        if (best == null || string.IsNullOrEmpty(url))
        {
            Log.Warn("resolve no audio stream for " + id + " (YoutubeExplode)");
            return null;
        }
        Log.Info("resolve " + id + " picked " + best.Bitrate + " " + (best.AudioCodec ?? "?") + " " + best.Container);
        return url;
    }

    static int AudioCodecScore(string? codec)
    {
        var c = (codec ?? "").ToLowerInvariant();
        if (c.Contains("opus")) return 3;
        if (c.Contains("mp4a") || c.Contains("aac")) return 2;
        if (c.Contains("vorbis")) return 1;
        return 0;
    }

    public async Task<List<TrackResult>> SearchRelatedAsync(string videoId, CancellationToken ct = default)
    {
        var pool = new List<TrackResult>();
        if (string.IsNullOrWhiteSpace(videoId)) return pool;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { videoId };
        try
        {
            // Best source: YouTube's own radio mix for this track.
            try
            {
                int n = 0;
                await foreach (var v in _yt.Playlists.GetVideosAsync(new PlaylistId("RD" + videoId), ct))
                {
                    if (++n > 30) break;
                    var id = v.Id.Value;
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                    pool.Add(new TrackResult { Id = id, Title = v.Title ?? "(untitled)", Channel = v.Author.ChannelTitle ?? "", Duration = v.Duration?.TotalSeconds ?? 0 });
                }
                if (pool.Count > 0)
                {
                    Log.Info("radio mix for " + videoId + " gave " + pool.Count + " results (YoutubeExplode RD playlist)");
                    return pool;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn("radio RD playlist failed for " + videoId + ": " + ex.Message);
            }

            // Fallback: artist/author search (no raw title matching).
            var video = await _yt.Videos.GetAsync(new VideoId(videoId), ct);
            var author = CleanAuthor(video.Author.ChannelTitle ?? "");
            var title = (video.Title ?? "").Trim();
            var artist = GuessArtist(title);

            async Task AddQuery(string q, int take)
            {
                if (string.IsNullOrWhiteSpace(q)) return;
                int n = 0;
                await foreach (var v in _yt.Search.GetVideosAsync(q, ct))
                {
                    if (++n > take) break;
                    var id = v.Id.Value;
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                    pool.Add(new TrackResult { Id = id, Title = v.Title ?? "(untitled)", Channel = v.Author.ChannelTitle ?? "", Duration = v.Duration?.TotalSeconds ?? 0 });
                }
            }

            var primary = artist.Length > 0 ? artist : author;
            if (primary.Length > 0)
                await AddQuery(primary + " official audio", 20);
            if (author.Length > 0 && !SameText(author, primary))
                await AddQuery(author + " official audio", 15);
            if (artist.Length > 0 && !SameText(artist, primary))
                await AddQuery(artist + " official audio", 15);
            if (pool.Count == 0 && primary.Length > 0)
                await AddQuery(primary + " music", 15);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn("radio search failed for " + videoId + ": " + ex.Message);
        }
        return pool;
    }

    static string GuessArtist(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var t = title.Trim();
        var dash = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) return CleanName(t[..dash]);
        var by = t.IndexOf(" by ", StringComparison.OrdinalIgnoreCase);
        if (by > 0) return CleanName(t[(by + 4)..]);
        return "";
    }

    static string GuessSongTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var t = title.Trim();
        var dash = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) t = t[(dash + 3)..];
        var by = t.IndexOf(" by ", StringComparison.OrdinalIgnoreCase);
        if (by > 0) t = t[..by];
        t = CleanName(t);
        // Avoid tiny/generic titles that produce unrelated results ("irony", "love").
        return t.Length < 4 ? "" : t;
    }

    static string CleanAuthor(string s)
    {
        s = CleanName(s);
        if (s.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) s = s[..^8].Trim();
        if (s.EndsWith("VEVO", StringComparison.OrdinalIgnoreCase) && s.Length > 4) s = s[..^4].TrimEnd('-', ' ');
        return s;
    }

    static string CleanName(string t)
    {
        if (string.IsNullOrWhiteSpace(t)) return "";
        t = t.Replace("(Official Video)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(Official Music Video)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(Official Audio)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("[Official Video]", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(Lyrics)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(Lyric Video)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(Audio)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("\"", "").Replace("'", "").Trim();
        // Drop bracketed junk.
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s*[\(\[][^)\]]*(official|lyrics?|audio|video|visualizer|remaster(ed)?|hd|4k)[^)\]]*[\)\]]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
        return t.Length > 80 ? t[..80].Trim() : t;
    }

    static bool SameText(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
