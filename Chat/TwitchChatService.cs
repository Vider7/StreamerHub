using TwitchLib.Client;
using TwitchLib.Client.Enums;
using TwitchLib.Client.Events;
using TwitchLib.Client.Models;
using TwitchLib.Communication.Clients;
using TwitchLib.Communication.Models;

namespace StreamerHub;

public sealed class TwitchChatService : IDisposable
{
    readonly AppConfig _cfg;
    readonly ChatHub _hub;
    readonly TwitchAvatarService? _avatars;
    TwitchClient? _client;
    string _channel = "";
    string _username = "";
    CancellationTokenSource? _cts;
    int _generation;

    // Twitch normally delivers a PRIVMSG once. When a reconnect overlaps an
    // old session (or the library keeps a ghost socket alive) the same line
    // arrives two, three or four times. Remember recent message ids long
    // enough to collapse that and show each chat line once.
    readonly object _dedupeGate = new();
    readonly Dictionary<string, long> _seen = new();
    const int DedupeWindowMs = 5000;
    const int DedupeTextWindowMs = 1200;
    const int DedupeMaxEntries = 4000;

    public event Action<bool, string>? ConnectionChanged;

    public TwitchChatService(AppConfig cfg, ChatHub hub, TwitchAvatarService? avatars = null)
    {
        _cfg = cfg;
        _hub = hub;
        _avatars = avatars;
    }

    public void Start()
    {
        var channel = (_cfg.Twitch.Channel ?? "").Trim().ToLowerInvariant();
        if (channel.Length == 0)
        {
            ConnectionChanged?.Invoke(false, "no channel in config");
            return;
        }
        _channel = channel;
        _username = "justinfan" + Random.Shared.Next(10000, 99999);
        Log.Info($"twitch chat: connecting to #{channel} (anonymous read-only)");

        var gen = Interlocked.Increment(ref _generation);
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        _ = Task.Run(() => Supervisor(channel, gen, token));
    }

    async Task Supervisor(string channel, int gen, CancellationToken token)
    {
        var backoff = TimeSpan.FromSeconds(5);
        while (!token.IsCancellationRequested)
        {
            bool joined;
            try
            {
                joined = await RunClientAsync(channel, gen, token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Log.Warn("twitch chat: session failed (" + ex.Message + ")");
                joined = false;
            }

            if (token.IsCancellationRequested) return;

            // A session that reached the channel resets the backoff; failed
            // attempts grow it so a broken network does not hammer Twitch.
            backoff = joined
                ? TimeSpan.FromSeconds(5)
                : TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
            Log.Info($"twitch chat: reconnecting in {backoff.TotalSeconds:0}s");
            try { await Task.Delay(backoff, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    async Task<bool> RunClientAsync(string channel, int gen, CancellationToken token)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? reason = null;
        var joined = false;
        var alive = 1;

        void OnMessage(object? _, OnMessageReceivedArgs e)
        {
            if (gen != Volatile.Read(ref _generation) || Volatile.Read(ref alive) == 0) return;
            HandleMessage(e);
        }

        TwitchClient client;
        try
        {
            // TwitchLib reconnects on its own by default. Combined with our
            // supervisor that can leave a ghost session behind, and every
            // ghost re-publishes chat. One attempt only; we own the retries.
            var options = new ClientOptions
            {
                ReconnectionPolicy = new ReconnectionPolicy(3000, 3000, 1),
            };
            client = new TwitchClient(new WebSocketClient(options), ClientProtocol.WebSocket, null);
            client.Initialize(new ConnectionCredentials(_username, "SCHMOOPIIE"), channel);

            client.OnMessageReceived += OnMessage;
            client.OnConnected += (_, _) =>
            {
                connected.TrySetResult();
                if (gen == _generation) ConnectionChanged?.Invoke(true, "connected to #" + channel);
            };
            client.OnJoinedChannel += (_, _) => connected.TrySetResult();
            client.OnConnectionError += (_, e) =>
            {
                if (gen == _generation) reason = "join error: " + e.Error.Message;
                dropped.TrySetResult();
            };
            client.OnDisconnected += (_, _) =>
            {
                if (gen == _generation) reason ??= "disconnected";
                dropped.TrySetResult();
            };

            client.Connect();
            _client = client;
        }
        catch (Exception ex)
        {
            Log.Warn("twitch chat: connect failed (" + ex.Message + "), will retry");
            return false;
        }

        try
        {
            var first = await Task.WhenAny(connected.Task, dropped.Task)
                .WaitAsync(TimeSpan.FromSeconds(20), token);
            if (first == dropped.Task)
            {
                reason ??= "connect failed";
            }
            else
            {
                joined = true;
                // No artificial timeout: a healthy session stays up until
                // Twitch or the network actually drops it.
                await dropped.Task.WaitAsync(token);
            }
        }
        catch (TimeoutException)
        {
            reason = "connect timeout";
        }
        catch (OperationCanceledException)
        {
            return joined;
        }
        finally
        {
            // Silence this attempt before it is torn down so a late event
            // cannot publish the same message a second time.
            Volatile.Write(ref alive, 0);
            try { client.OnMessageReceived -= OnMessage; } catch { }
            try { client.Disconnect(); } catch { }
            if (ReferenceEquals(_client, client)) _client = null;
        }

        Log.Warn("twitch chat: connection lost (" + (reason ?? "closed") + ")");
        if (gen == _generation) ConnectionChanged?.Invoke(false, "reconnecting");
        return joined;
    }

    void HandleMessage(OnMessageReceivedArgs e)
    {
        var m = e.ChatMessage;
        if (string.IsNullOrEmpty(m.Username) || m.Message == null)
        {
            Log.Info("twitch chat dropped (no user or text)");
            return;
        }
        var login = m.Username.Trim().ToLowerInvariant();

        // Prefer Twitch's message id (unique per PRIVMSG). Fall back to
        // user + text with a much shorter window so real repeats still show.
        var key = string.IsNullOrEmpty(m.Id)
            ? "tx:" + login + "\u0001" + m.Message
            : "id:" + m.Id;
        if (SeenRecently(key)) return;

        var avatar = _avatars?.GetCached(login) ?? "";
        if (avatar.Length == 0) _avatars?.Request(login);
        _hub.Message(ChatPlatform.Twitch, m.Username, m.Message.Trim(),
            m.IsModerator || m.IsBroadcaster, m.IsBroadcaster,
            "", "", 0, avatar, ChatAvatars.TwitchProfileUrl(login));
    }

    bool SeenRecently(string key)
    {
        var window = key.StartsWith("tx:", StringComparison.Ordinal) ? DedupeTextWindowMs : DedupeWindowMs;
        var now = Environment.TickCount64;
        lock (_dedupeGate)
        {
            if (_seen.TryGetValue(key, out var at) && now - at < window) return true;
            _seen[key] = now;
            if (_seen.Count > DedupeMaxEntries)
            {
                var cutoff = now - DedupeWindowMs;
                foreach (var stale in _seen.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                    _seen.Remove(stale);
                // Pathological burst: forget everything rather than grow forever.
                if (_seen.Count > DedupeMaxEntries) _seen.Clear();
            }
            return false;
        }
    }

    public void Send(string text)
    {
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch { }
        var client = _client;
        if (client != null)
        {
            try { client.Disconnect(); } catch { }
            ConnectionChanged?.Invoke(false, "disconnected");
        }
        _client = null;
    }

    public void Dispose() => Stop();
}
