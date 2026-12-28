using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace StreamerHub;

public sealed class TwitchStatsService : IDisposable
{
    readonly AppConfig _cfg;
    HttpClient? _http;
    string? _appToken;
    DateTime _appTokenAt;
    volatile bool _stop;

    HttpClient Http => _http ?? throw new ObjectDisposedException("TwitchStatsService");

    public event Action<long>? ViewerCountChanged;
    public event Action<string>? Notice;

    public TwitchStatsService(AppConfig cfg)
    {
        _cfg = cfg;
    }

    public void Start()
    {
        _stop = false;
        _http = new HttpClient();
        var channel = (_cfg.Twitch.Channel ?? "").Trim();
        var clientId = (_cfg.Twitch.ClientId ?? "").Trim();
        var secret = (_cfg.Twitch.ClientSecret ?? "").Trim();

        if (channel.Length == 0)
        {
            // Lots of people only fill in the TikTok handle under Settings > Chat.
            // If it also looks like a Twitch login, use it for viewer count rather
            // than leaving the stat permanently off.
            var tiktok = (_cfg.TikTok.Username ?? "").Trim().TrimStart('@');
            if (IsTwitchLogin(tiktok))
            {
                channel = tiktok;
                Log.Info("twitch stats: no twitch channel set, using tiktok username '" + channel + "'");
                Notice?.Invoke("Viewer count: using " + channel + " (set a twitch channel in settings to change)");
            }
            else
            {
                Notice?.Invoke("Viewer count off: set a Twitch channel in Settings > Chat");
                return;
            }
        }
        if (clientId.Length == 0 || secret.Length == 0)
        {
            // No Twitch account/2FA needed: use a public viewer-count lookup.
            Log.Info("twitch stats: polling public viewer count for " + channel + " (no credentials needed)");
        }
        else
        {
            Log.Info("twitch stats: polling viewer count for " + channel + " (Twitch API)");
        }

        _ = Task.Run(async () =>
        {
            while (!_stop)
            {
                try
                {
                    var viewers = await GetViewersAsync(channel, clientId, secret);
                    ViewerCountChanged?.Invoke(viewers);
                }
                catch (ObjectDisposedException)
                {
                    if (_stop) return;
                }
                catch (Exception ex)
                {
                    Notice?.Invoke("Viewer poll: " + ex.Message);
                }
                await Task.Delay(Math.Max(10, _cfg.Twitch.PollViewersSeconds) * 1000);
            }
        });
    }

    static bool IsTwitchLogin(string s) =>
        s.Length is >= 4 and <= 25 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    async Task<long> GetViewersAsync(string channel, string clientId, string secret)
    {
        // Credentials are optional. With them we use the official Helix API;
        // without them a public lookup gives the same number for a public channel.
        if (clientId.Length > 0 && secret.Length > 0) return await PollViewersAsync(channel, clientId);
        return await PollViewersPublicAsync(channel);
    }

    async Task<long> PollViewersPublicAsync(string channel)
    {
        // Primary: decapi plain text ("<number>" when live, "<channel> is offline" when not).
        Exception? last = null;
        try
        {
            var url = "https://decapi.me/twitch/viewercount/" + Uri.EscapeDataString(channel);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "StreamerHub/2.0");
            req.Headers.TryAddWithoutValidation("Accept", "text/plain,*/*");
            using var resp = await Http.SendAsync(req);
            var body = (await resp.Content.ReadAsStringAsync()).Trim();
            if (resp.IsSuccessStatusCode)
            {
                if (long.TryParse(body, out var viewers)) return viewers;
                if (body.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("not found", StringComparison.OrdinalIgnoreCase))
                    return -1;
                last = new Exception("decapi unexpected body: " + Short(body));
                Log.Warn("twitch viewers: " + last.Message);
            }
            else
            {
                last = new Exception("decapi " + (int)resp.StatusCode + ": " + Short(body));
                Log.Warn("twitch viewers: " + last.Message);
            }
        }
        catch (Exception ex)
        {
            last = ex;
            Log.Warn("twitch viewers: decapi failed: " + ex.Message);
        }

        // Fallback: public Twitch GQL (no user credentials). Only trust definitive results.
        try
        {
            return await PollViewersGqlAsync(channel);
        }
        catch (Exception ex)
        {
            Log.Warn("twitch viewers: gql failed: " + ex.Message);
            throw last ?? ex;
        }
    }

    async Task<long> PollViewersGqlAsync(string channel)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql");
        req.Headers.TryAddWithoutValidation("Client-Id", "kimne78kx3ncx6brgo4mv6wki5h1ko");
        req.Headers.TryAddWithoutValidation("User-Agent", "StreamerHub/2.0");
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        var payload = "{\"query\":\"query($login:String!){user(login:$login){stream{viewersCount}}}\",\"variables\":{\"login\":" + JsonSerializer.Serialize(channel) + "}}";
        req.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception("public viewer lookup " + (int)resp.StatusCode + ": " + Short(body));

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new Exception("public viewer lookup: bad response");
        if (!data.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.Object || !user.EnumerateObject().Any())
            throw new Exception("public viewer lookup: incomplete gql response");
        if (!user.TryGetProperty("stream", out var stream) || stream.ValueKind == JsonValueKind.Null)
            return -1; // offline
        if (stream.ValueKind == JsonValueKind.Object &&
            stream.TryGetProperty("viewersCount", out var vc) && vc.ValueKind == JsonValueKind.Number)
            return vc.GetInt64();
        throw new Exception("public viewer lookup: missing viewersCount");
    }

    async Task<long> PollViewersAsync(string channel, string clientId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            "https://api.twitch.tv/helix/streams?user_login=" + Uri.EscapeDataString(channel));
        req.Headers.Add("Client-Id", clientId);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(clientId));
        using var resp = await Http.SendAsync(req);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _appToken = null;
        }
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync();
            throw new Exception("twitch api " + (int)resp.StatusCode + ": " + Short(body));
        }
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0) return -1;
        return data[0].GetProperty("viewer_count").GetInt64();
    }

    async Task<string> GetTokenAsync(string clientId)
    {
        if (_appToken != null && DateTime.UtcNow - _appTokenAt < TimeSpan.FromMinutes(50))
            return _appToken;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = (_cfg.Twitch.ClientSecret ?? "").Trim(),
            ["grant_type"] = "client_credentials",
        });
        using var resp = await Http.PostAsync("https://id.twitch.tv/oauth2/token", form);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        _appToken = doc.RootElement.GetProperty("access_token").GetString();
        _appTokenAt = DateTime.UtcNow;
        return _appToken!;
    }

    public void Stop()
    {
        _stop = true;
        try { _http?.Dispose(); } catch { }
        _http = null;
    }

    static string Short(string s) =>
        string.IsNullOrEmpty(s) ? "(empty)" : (s.Length <= 160 ? s : s[..160]);

    public void Dispose() => Stop();
}