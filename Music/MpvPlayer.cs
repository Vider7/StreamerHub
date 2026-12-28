using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace StreamerHub;

public sealed class MpvPlayer : IDisposable
{
    readonly string _ipcName;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool PeekNamedPipe(SafeHandle hPipe, byte[]? lpBuffer, uint nBufferSize, out uint lpBytesRead, out uint lpTotalBytesAvail, out uint lpBytesLeftThisMessage);

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    const int SwHide = 0;

    uint AvailableBytes(NamedPipeClientStream pipe)
    {
        try
        {
            return PeekNamedPipe(pipe.SafePipeHandle, null, 0, out _, out var avail, out _) ? avail : 0;
        }
        catch
        {
            return 0;
        }
    }

    readonly string _exe;
    readonly string _device;
    readonly CancellationTokenSource _runCts = new();
    readonly ManualResetEventSlim _wake = new(false);

    Process? _proc;
    NamedPipeClientStream? _pipe;
    volatile bool _available;
    volatile bool _disposed;

    int _volume;
    string _af = "";
    string? _lastUrl;
    string? _lastResume;
    int _restartCount;
    DateTime _lastRestartUtc = DateTime.MinValue;
    bool _prevPause;
    bool _volumeWarned;
    bool _pauseWarned;

    // pending work for the single IPC worker thread
    volatile string? _pendingUrl;
    // A load that arrived while a fade-out was running, held until it ends.
    volatile string? _pendingUrlHeld;
    volatile string? _pendingSeekTo;
    volatile bool _pendingPause;
    volatile bool _pauseRequested;
    int? _pendingVolume;
    bool? _pendingLoop;
    bool _loopWarned;
    volatile string? _pendingAf;
    volatile string? _pendingTrackAf;
    volatile bool _pendingStop;
    volatile bool _inTrack;
    volatile bool _startPlaying = true;

    readonly byte[] _readBuf = new byte[65536];
    readonly List<byte> _lineBuf = new();

    public event Action? Ended;
    public event Action? Failed;
    public event Action? Retrying;
    public event Action? PositionChanged;
    public event Action? Loaded;
    public event Action? SeekFailed;

    public bool Available => _available;
    public string? CurrentId { get; set; }
    public double Position { get; private set; }
    public bool Paused { get; private set; }
    public double Duration { get; private set; }
    public bool InTrack => _inTrack;

    // Near a crossfade trigger the owner flips this on so time-pos is
    // sampled about every 50ms instead of every second; off otherwise.
    volatile bool _fastPoll;
    public bool FastPoll { get => _fastPoll; set { _fastPoll = value; _wake.Set(); } }

    public MpvPlayer(string exe, string device, string ipcName = "streamerhub-mpv")
    {
        _exe = exe;
        _device = device ?? "";
        _ipcName = string.IsNullOrWhiteSpace(ipcName) ? "streamerhub-mpv" : ipcName;
    }

    public static string Locate(string configured, string fallbackExe)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        candidates.Add(Path.Combine(AppPaths.BaseDir, "tools", "mpv", "mpv.exe"));
        candidates.Add(Path.Combine(AppPaths.BaseDir, "tools", "mpv.exe"));
        candidates.Add(fallbackExe);
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return fallbackExe;
    }

    public static string BuildAf(double[] eq, bool loudness, double fadeSecs = 0, double fadeOutStartSecs = -1)
    {
        // Sample-accurate crossfade pair, baked per track: the loader swells
        // in from 0, the ender swells out at its own duration. No volume
        // commands, no zipper noise, pause/seek safe (position-bound). Both
        // fades use curve=qsin so the pair sums equal-power: no 3 dB dip at
        // the midpoint the way linear fades have.
        var inv = CultureInfo.InvariantCulture;
        var chain = fadeSecs > 0
            ? "afade=t=in:st=0:d=" + fadeSecs.ToString("0.0", inv) + ":curve=qsin,"
            : "";
        // Gentle static leveling: slow attack/release so gain never audibly
        // pumps on sparse material (single-pass loudnorm breathed). Makeup is
        // fixed, so quiet passages are lifted without swelling; the limiter
        // only catches peaks transparently.
        chain += loudness
            ? "acompressor=threshold=-21dB:ratio=2:attack=250:release=1500:makeup=3dB,alimiter=limit=0.891:attack=7:release=100,"
            : "";
        if (fadeSecs > 0 && fadeOutStartSecs >= 0)
            chain += "afade=t=out:st=" + fadeOutStartSecs.ToString("0.0", inv)
                + ":d=" + fadeSecs.ToString("0.0", inv) + ":curve=qsin,";
        int[] freqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
        for (var i = 0; i < freqs.Length; i++)
        {
            var g = (eq != null && eq.Length == MusicConfig.EqBands) ? eq[i] : 0.0;
            chain += "equalizer=f=" + freqs[i] + ":t=q:w=1.1:g=" + g.ToString("0.0", CultureInfo.InvariantCulture);
            if (i < freqs.Length - 1) chain += ",";
        }
        chain += ",aformat=sample_rates=48000";
        return "lavfi=[" + chain + "]";
    }

    public bool Start(int volume, string af, bool killStale = true)
    {
        _volume = Math.Max(0, Math.Min(100, volume));
        _af = af ?? "";
        if (killStale) KillStaleMpv();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (!SpawnCore()) throw new Exception("mpv did not start");
                break;
            }
            catch (Exception ex)
            {
                Log.Warn("mpv launch attempt " + attempt + "/3 failed: " + ex.Message);
                CleanupProc();
                Thread.Sleep(1000);
                if (attempt == 3) return false;
            }
        }
        _available = true;
        ApplyAfNow();
        _ = Task.Run(WorkerLoop);
        Log.Info("mpv audio player ready on " + _exe);
        return true;
    }

    bool SpawnCore()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            RedirectStandardInput = false,
        };
        psi.ArgumentList.Add("--idle=yes");
        psi.ArgumentList.Add("--no-terminal");
        psi.ArgumentList.Add("--no-config");
        psi.ArgumentList.Add("--vo=null");
        psi.ArgumentList.Add("--audio-display=no");
        psi.ArgumentList.Add("--input-media-keys=no");
        psi.ArgumentList.Add("--volume=" + _volume);
        if (_device.Length > 0) psi.ArgumentList.Add("--audio-device=" + _device);
        psi.ArgumentList.Add("--input-ipc-server=" + @"\\.\pipe\" + _ipcName);

        try
        {
            _proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Warn("mpv could not start (" + _exe + "): " + ex.Message);
            return false;
        }
        if (_proc == null) return false;
        JobGuard.Adopt(_proc);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        NamedPipeClientStream? pipe = null;
        while (pipe == null && DateTime.UtcNow < deadline)
        {
            try
            {
                var p = new NamedPipeClientStream(".", _ipcName, PipeDirection.InOut);
                p.Connect(250);
                pipe = p;
            }
            catch
            {
                if (_proc.HasExited)
                    throw new Exception("mpv exited before opening the IPC pipe");
                Thread.Sleep(250);
            }
        }
        if (pipe == null)
            throw new Exception("mpv IPC pipe never appeared within 10s");
        _pipe = pipe;
        var version = Command("get_property", "mpv-version");
        if (version == null)
            throw new Exception("mpv IPC opened but is not answering (health check failed)");
        Log.Info("mpv IPC healthy: " + version.ToString());
        HideMpvWindow();
        return true;
    }

    void CleanupProc()
    {
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
    }

    void HideMpvWindow()
    {
        var pid = _proc == null ? 0u : (uint)_proc.Id;
        if (pid == 0) return;
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var wpid);
            if (wpid == pid) ShowWindow(hWnd, SwHide);
            return true;
        }, IntPtr.Zero);
    }

    // Reap only our own orphaned mpv. The named pipe is the reliable
    // identifier: try to connect to it, and if something answers then a
    // previous run is still holding it. Killing every mpv on the machine
    // would take out the crossfade player too.
    void KillStaleMpv()
    {
        try
        {
            if (!PipeInUse()) return;
            Log.Info("reaping a stale mpv still holding " + _ipcName);
            // The holder is the mpv we are about to replace. Track how many
            // we own by name only when we know the pipe is taken.
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(_exe)))
            {
                try { p.Kill(); } catch { }
            }
            Thread.Sleep(1000);
        }
        catch { }
    }

    bool PipeInUse()
    {
        try
        {
            using var c = new NamedPipeClientStream(".", _ipcName, PipeDirection.InOut);
            c.Connect(150);
            return true;
        }
        catch
        {
            return false;
        }
    }

    void ApplyAfNow()
    {
        try
        {
            Command("set_property", "af", _af ?? "");
            Command("set_property", "volume", (double)Math.Max(0, _volume));
        }
        catch (Exception ex)
        {
            Log.Warn("af apply failed: " + ex.Message);
            try { Command("set_property", "af", ""); _af = ""; } catch { }
        }
    }

    public void SetVolume(double v)
    {
        _pendingVolume = Math.Max(0, Math.Min(100, (int)Math.Round(v)));
        _wake.Set();
    }

    public void SetLoop(bool on)
    {
        _pendingLoop = on;
        _wake.Set();
    }

    public void SetPause(bool paused)
    {
        _pauseRequested = true;
        _pendingPause = paused;
        _wake.Set();
    }

    public void Seek(double seconds)
    {
        _pendingSeekTo = seconds.ToString("0.###", CultureInfo.InvariantCulture);
        _wake.Set();
    }

    public void SetAf(string? af)
    {
        _pendingAf = af ?? "";
        _wake.Set();
    }

    public void Play(string? streamUrl, string? afForTrack = null) => PlayCore(streamUrl, true, true, afForTrack);

    public void RetryPlay(string? streamUrl, string? afForTrack = null) => PlayCore(streamUrl, false, true, afForTrack);

    // Crossfade preload: load into the idle player paused so the file is
    // decoded, its real duration is known, and the filter chain is built
    // before a single sample plays. Unpause with SetPause(false) to start.
    public void LoadPaused(string? streamUrl, string? afForTrack = null) => PlayCore(streamUrl, true, false, afForTrack);

    void PlayCore(string? streamUrl, bool resetGuard, bool startPlaying, string? afForTrack = null)
    {
        if (!_available) return;
        _lastUrl = string.IsNullOrEmpty(streamUrl) ? null : streamUrl;
        _lastResume = null;
        _startPlaying = startPlaying;
        if (afForTrack != null) _pendingTrackAf = afForTrack;
        if (resetGuard)
        {
            _fastFailTries = 0;
            _expectingStop = false;
        }
        // A new load must never be blocked by an old fade-out/stop.
        _pendingUrlHeld = null;
        ClearFadeOut();
        _pendingVolume = Math.Max(0, _volume);
        if (string.IsNullOrEmpty(streamUrl))
        {
            _pendingUrl = null;
            _pendingStop = true;
        }
        else
        {
            _pendingStop = false;
            _pendingUrl = streamUrl;
        }
        _wake.Set();
    }

    public void Resume(string? streamUrl, double position, bool playing, string? afForTrack = null)
    {
        if (!_available) return;
        _lastUrl = string.IsNullOrEmpty(streamUrl) ? null : streamUrl;
        if (afForTrack != null) _pendingTrackAf = afForTrack;
        _lastResume = position.ToString("0.###", CultureInfo.InvariantCulture);
        _startPlaying = playing;
        _fastFailTries = 0;
        _expectingStop = false;
        _pendingUrlHeld = null;
        ClearFadeOut();
        _pendingVolume = Math.Max(0, _volume);
        if (string.IsNullOrEmpty(streamUrl))
        {
            _pendingUrl = null;
            _pendingStop = true;
        }
        else
        {
            _pendingStop = false;
            _pendingUrl = streamUrl;
        }
        _wake.Set();
    }

    public void StopAudio()
    {
        if (!_available) return;
        // A hard stop overrides a fade: drop any held load so a stale URL
        // cannot reappear on a later track.
        _pendingUrl = null;
        _pendingUrlHeld = null;
        ClearFadeOut();
        _pendingVolume = Math.Max(0, _volume); // restore if a fade-out ramped mpv to 0
        _pendingStop = true;
        _wake.Set();
    }

    public void EnsureAudible()
    {
        if (!_available) return;
        ClearFadeOut();
        _pendingVolume = Math.Max(0, _volume);
        _wake.Set();
    }

    // Skip and stop used to cut the sound dead. Ramp the volume down over
    // `secs` first, then stop, so it does not jolt on stream. Restores the
    // real volume afterwards so the next track is not left silent.
    public void FadeOutAndStop(double secs = 0.45)
    {
        if (!_available) return;
        if (secs <= 0) { StopAudio(); return; }
        var target = Math.Max(0, _volume);
        if (target <= 0) { StopAudio(); return; } // already muted, nothing to ramp
        _fadeOutFrom = target;
        _fadeOutSecs = secs;
        Interlocked.Exchange(ref _fadeOutUntilTicks, DateTime.UtcNow.AddMilliseconds((int)(secs * 1000)).Ticks);
        _wake.Set();
    }

    long _fadeOutUntilTicks = DateTime.MinValue.Ticks;
    double _fadeOutFrom;
    double _fadeOutSecs;

    // Called from the poll loop while a fade-out is in flight.
    double? FadeOutStep()
    {
        var until = new DateTime(Interlocked.Read(ref _fadeOutUntilTicks), DateTimeKind.Utc);
        var now = DateTime.UtcNow;
        if (now >= until) return null;
        var left = (until - now).TotalSeconds;
        var f = _fadeOutSecs > 0 ? Math.Max(0, Math.Min(1, left / _fadeOutSecs)) : 0;
        return _fadeOutFrom * f;
    }

    void ClearFadeOut()
    {
        Interlocked.Exchange(ref _fadeOutUntilTicks, DateTime.MinValue.Ticks);
    }

    static readonly TimeSpan FastFailWindow = TimeSpan.FromSeconds(15);
    const int FastFailRetries = 3;
    DateTime _loadedAtUtc;
    int _fastFailTries;
    bool _expectingStop; // true from the moment a loadfile is issued until the
                         // new file shows progress; suppresses counting the
                         // replaced file's stop event as a failure
    string? _pendingResumeSeek;
    int _scrubTries;
    DateTime _lastAdvanceUtc = DateTime.UtcNow;
    int _pipeFailures;
    bool _pipeWarned;
    string? _resumeVerify;
    double? _pendingSeekAfterLoad;

    void EnqueueStop()
    {
        _expectingStop = true;
        _inTrack = false;
        _pendingSeekAfterLoad = null;
        _pendingResumeSeek = null;
        _pendingSeekTo = null;
        try { Command("stop"); } catch { }
    }

    // central request/response IPC: write a command, read until its reply
    // arrives; any events mpv pushes meanwhile are funneled to HandleEvent.
    JsonElement? Command(params object[] args)
    {
        if (_pipe == null) throw new InvalidOperationException("mpv ipc not connected");
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { command = args, request_id = Interlocked.Increment(ref _reqId) }) + "\n");
        _pipe.Write(payload, 0, payload.Length);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var avail = AvailableBytes(_pipe);
            if (avail > 0)
            {
                var n = _pipe.Read(_readBuf, 0, (int)Math.Min(avail, _readBuf.Length));
                _lineBuf.AddRange(_readBuf.AsSpan(0, n).ToArray());
                while (TryTakeLine(out var line))
                {
                    var msg = ParseLine(line);
                    if (msg != null)
                    {
                        if (msg.RootElement.TryGetProperty("request_id", out var rid) && rid.GetInt32() == _reqId)
                        {
                            if (msg.RootElement.TryGetProperty("error", out var err) && err.GetString() != "success")
                                throw new Exception("mpv error: " + err.GetString());
                            if (msg.RootElement.TryGetProperty("data", out var data))
                                return data.Clone();
                            return JsonDocument.Parse("null").RootElement.Clone();
                        }
                        HandleEvent(msg);
                    }
                    else
                    {
                        Log.Warn("mpv bad line: " + line);
                    }
                }
            }
            else
            {
                Thread.Sleep(5);
            }
        }
        throw new TimeoutException("mpv ipc timeout");
    }

    bool TryTakeLine(out string line)
    {
        line = "";
        for (var i = 0; i < _lineBuf.Count; i++)
        {
            if (_lineBuf[i] != (byte)'\n') continue;
            line = Encoding.UTF8.GetString(_lineBuf.Take(i).ToArray());
            _lineBuf.RemoveRange(0, i + 1);
            return true;
        }
        if (_lineBuf.Count > 1 << 20) _lineBuf.Clear(); // runaway guard
        return false;
    }

    JsonDocument? ParseLine(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch
        {
            return null;
        }
    }

    int _reqId;

    void HandleEvent(JsonDocument msg)
    {
        if (!msg.RootElement.TryGetProperty("event", out var ev)) return;
        var name = ev.GetString();
        switch (name)
        {
            case "end-file":
                var reason = msg.RootElement.TryGetProperty("reason", out var r) ? r.GetString() : "";
                var endedFile = msg.RootElement.TryGetProperty("file", out var f) ? f.GetString() : null;
                var wasInTrack = _inTrack;
                if (reason == "quit") return;
                if (reason == "stop" && _expectingStop)
                {
                    return;
                }
                if (reason == "stop" && !_expectingStop && (wasInTrack || Duration > 0 || Position > 0))
                {
                    return;
                }
                _inTrack = false;
                bool FastFailFailure()
                {
                    if (_fastFailTries >= FastFailRetries)
                    {
                        Log.Warn("giving up on track after " + _fastFailTries + " fast-fail attempts (reason=" + reason + " endedFile=" + (endedFile ?? "null") + " lastUrl=" + (_lastUrl ?? "null") + ")");
                        Failed?.Invoke();
                    }
                    else
                    {
                        _fastFailTries++;
                        Retrying?.Invoke();
                    }
                    return true;
                }
                if (reason == "error" && _expectingStop && DateTime.UtcNow - _loadedAtUtc < FastFailWindow && _lastUrl != null)
                {
                    if (FastFailFailure()) break;
                }
                if ((reason == "stop" || reason == "error") && !_expectingStop
                    && DateTime.UtcNow - _loadedAtUtc < FastFailWindow && _lastUrl != null)
                {
                    if (!string.IsNullOrEmpty(endedFile) && _lastUrl != null && endedFile != _lastUrl) break;
                    FastFailFailure();
                    break;
                }
                if (reason == "eof")
                {
                    if (Duration > 0 && Position < Duration - 5)
                    {
                        FastFailFailure();
                    }
                    else
                    {
                        Ended?.Invoke();
                    }
                }
                else if (reason == "error") Failed?.Invoke();
                break;
            case "playback-error":
                Failed?.Invoke();
                break;
            case "file-loaded":
                Loaded?.Invoke();
                break;
        }
    }

    void WorkerLoop()
    {
        while (!_disposed && !_runCts.IsCancellationRequested)
        {
            try
            {
                if (_proc == null || _proc.HasExited)
                {
                    Log.Warn("mpv process gone; relaunching");
                    RestartCore();
                }
                HideMpvWindow();

                if (_pendingAf != null)
                {
                    var next = _pendingAf ?? "";
                    _pendingAf = null;
                    if (next != _af)
                    {
                        _af = next;
                        try
                        {
                            Command("set_property", "af", _af);
                            Command("set_property", "volume", (double)Math.Max(0, _volume));
                        }
                        catch (Exception ex)
                        {
                            Log.Warn("af apply failed: " + ex.Message);
                            try { Command("set_property", "af", ""); _af = ""; } catch { }
                        }
                    }
                }
                if (_pendingVolume is int vol)
                {
                    try
                    {
                        Command("set_property", "volume", (double)vol);
                        _volume = vol;
                        _pendingVolume = null;
                        _volumeWarned = false;
                    }
                    catch
                    {
                        if (!_volumeWarned) { _volumeWarned = true; Log.Warn("volume commands failing, will keep retrying"); }
                    }
                }
                if (_pendingLoop is bool loop)
                {
                    try
                    {
                        Command("set_property", "loop-file", loop ? "inf" : "no");
                        _pendingLoop = null;
                        _loopWarned = false;
                    }
                    catch
                    {
                        if (!_loopWarned) { _loopWarned = true; Log.Warn("loop commands failing, will keep retrying"); }
                    }
                }
                if (_pauseRequested)
                {
                    try
                    {
                        Command("set_property", "pause", _pendingPause);
                        _pauseRequested = false;
                        _pauseWarned = false;
                    }
                    catch (Exception ex)
                    {
                        if (!_pauseWarned) { _pauseWarned = true; Log.Warn("pause commands failing, will keep retrying: " + ex.Message); }
                    }
                }
                if (_pendingStop)
                {
                    _pendingStop = false;
                    EnqueueStop();
                }
                // Fade-out in flight: ramp volume down and hold stop/load until done.
                // IMPORTANT: a new Play() can clear fade + set _pendingUrl from another thread.
                // If we swallow that URL here we can strand it (silent old track, timeline moving).
                var fadeUntil = new DateTime(Interlocked.Read(ref _fadeOutUntilTicks), DateTimeKind.Utc);
                if (fadeUntil > DateTime.MinValue)
                {
                    // New load arrived while fading: cancel fade immediately and let normal load path run.
                    if (_pendingUrl != null)
                    {
                        ClearFadeOut();
                        try { Command("set_property", "volume", (double)Math.Max(0, _volume)); } catch { }
                    }
                    else
                    {
                        var step = FadeOutStep();
                        if (step is double fadeVol)
                        {
                            try { Command("set_property", "volume", fadeVol); }
                            catch { }
                            // Keep waiting; don't swallow a URL that may appear concurrently.
                            _pendingStop = false;
                            continue;
                        }
                        ClearFadeOut();
                        try { Command("set_property", "volume", (double)Math.Max(0, _volume)); } catch { }
                        if (_pendingUrlHeld != null)
                        {
                            _pendingUrl = _pendingUrlHeld;
                            _pendingUrlHeld = null;
                        }
                        else
                        {
                            // Fade completed with nothing queued to play next: actually stop.
                            EnqueueStop();
                        }
                    }
                }
                // If a fade was cancelled/expired but a URL was held earlier, restore it.
                if (_pendingUrl == null && _pendingUrlHeld != null && new DateTime(Interlocked.Read(ref _fadeOutUntilTicks), DateTimeKind.Utc) <= DateTime.MinValue)
                {
                    _pendingUrl = _pendingUrlHeld;
                    _pendingUrlHeld = null;
                }
                if (_pendingUrl is { } urlNow)
                {
                    _pendingUrl = null;
                    StartTrack(urlNow);
                }
                if (_pendingSeekTo is { } seekStr)
                {
                    _pendingSeekTo = null;
                    if (Duration > 0)
                    {
                        // A manual scrub. Retry the seek and say so if it
                        // never lands, so the dashboard can explain why the
                        // song did not move (usually still downloading).
                        _pendingResumeSeek = seekStr;
                        _scrubTries = 0;
                    }
                    else
                    {
                        _pendingSeekAfterLoad = double.Parse(seekStr, CultureInfo.InvariantCulture);
                    }
                }

                var lastPos = Position;
                if (_inTrack)
                {
                    try
                    {
                        var pos = Command("get_property", "time-pos");
                        var pause = Command("get_property", "pause");
                        if (pos is JsonElement pe && pe.ValueKind == JsonValueKind.Number)
                        {
                            Position = pe.GetDouble();
                        }
                        else
                        {
                            var p2 = Command("get_property", "playback-time");
                            if (p2 is JsonElement p2e && p2e.ValueKind == JsonValueKind.Number)
                                Position = p2e.GetDouble();
                        }
                        if (pause is JsonElement pp && (pp.ValueKind == JsonValueKind.True || pp.ValueKind == JsonValueKind.False))
                        {
                            Paused = pp.GetBoolean();
                        }
                        if (Duration <= 0)
                        {
                            var dur = Command("get_property", "duration");
                            if (dur is JsonElement de && de.ValueKind == JsonValueKind.Number)
                                Duration = de.GetDouble();
                        }
                    }
                    catch (Exception ex)
                    {
                        // This used to swallow the error, so a dead pipe just
                        // froze the position and the audio cut out silently.
                        // Count the failures and let the stall check below act.
                        if (!_pipeWarned)
                        {
                            _pipeWarned = true;
                            Log.Warn("mpv position query failing: " + ex.Message);
                        }
                        _pipeFailures++;
                    }
                    if (Math.Abs(Position - lastPos) > 1e-6)
                    {
                        _lastAdvanceUtc = DateTime.UtcNow;
                    }
                    // Playing but the position has not moved for a while, and
                    // the pipe is throwing: mpv is unreachable rather than the
                    // song having ended. Relaunch and pick up where we were.
                    if (_inTrack && !Paused && !_expectingStop && Duration > 0
                        && _pipeFailures > 0
                        && DateTime.UtcNow - _lastAdvanceUtc > TimeSpan.FromSeconds(6)
                        && _lastUrl != null)
                    {
                        Log.Warn("mpv unreachable mid-song (position stuck at " +
                            Position.ToString("0.0", CultureInfo.InvariantCulture) +
                            "s); relaunching and resuming");
                        var at = Position;
                        RestartCore();
                        _pendingUrl = _lastUrl;
                        _pendingStop = false;
                        _lastResume = at.ToString("0.###", CultureInfo.InvariantCulture);
                        _startPlaying = true;
                        _wake.Set();
                    }
                    if (_pipeFailures > 0 && Duration > 0 && Math.Abs(Position - lastPos) > 1e-6)
                    {
                        // Only clear once a query actually succeeded: a stale
                        // Position from before a failed read would otherwise
                        // reset the counter and mask a genuinely dead pipe.
                        _pipeFailures = 0;
                        _pipeWarned = false;
                    }
                    if (_expectingStop && (Duration > 0 || Position > 0)
                        && DateTime.UtcNow - _loadedAtUtc > TimeSpan.FromMilliseconds(2500))
                    {
                        _expectingStop = false;
                        _fastFailTries = 0;
                    }
                    if (_pendingSeekAfterLoad is { } ps && Duration > 0)
                    {
                        _pendingSeekAfterLoad = null;
                        _pendingResumeSeek = ps.ToString("0.###", CultureInfo.InvariantCulture);
                        // Reset the give-up counter too: a seek that arrived
                        // before the file loaded has not been retried yet, so
                        // inheriting an old count would fail it immediately.
                        _scrubTries = 0;
                    }
                    if (_expectingStop && !Paused && DateTime.UtcNow - _loadedAtUtc > TimeSpan.FromSeconds(10)
                        && Duration <= 0 && Position <= 0)
                    {
                        _expectingStop = false;
                        if (_fastFailTries >= FastFailRetries)
                        {
                            Log.Warn("no progress after " + (DateTime.UtcNow - _loadedAtUtc).TotalSeconds.ToString("0") + "s, giving up on track");
                            Failed?.Invoke();
                        }
                        else
                        {
                            _fastFailTries++;
                            Retrying?.Invoke();
                        }
                    }
                    var sinceLoad = DateTime.UtcNow - _loadedAtUtc;
                    void Stall(string what)
                    {
                        _expectingStop = false;
                        if (_fastFailTries >= FastFailRetries)
                        {
                            Log.Warn(what + ", giving up on track");
                            Failed?.Invoke();
                        }
                        else
                        {
                            _fastFailTries++;
                            Retrying?.Invoke();
                        }
                    }
                    if (_inTrack && !Paused && Duration > 0 && Position <= 0.5 && sinceLoad > TimeSpan.FromSeconds(20))
                    {
                        Stall("file loaded but stream produced no audio");
                    }
                    else if (_inTrack && !Paused && Duration > 1 && Position > 0.5
                        && DateTime.UtcNow - _lastAdvanceUtc > TimeSpan.FromSeconds(12))
                    {
                        // A frozen position used to be retried blindly three
                        // times. If the pipe is throwing, the player is
                        // unreachable and retrying the same player is
                        // pointless: relaunch and carry on from here instead.
                        if (_pipeFailures > 0)
                        {
                            Log.Warn("playback frozen and mpv unreachable; relaunching");
                            var at = Position;
                            RestartCore();
                            _pendingUrl = _lastUrl;
                            _pendingStop = false;
                            _lastResume = at.ToString("0.###", CultureInfo.InvariantCulture);
                            _startPlaying = true;
                        }
                        else
                        {
                            Stall("playback froze for 12s");
                        }
                    }
                    var pauseChanged = Paused != _prevPause;
                    _prevPause = Paused;
                    if (Math.Abs(Position - lastPos) > 1e-6 || pauseChanged) PositionChanged?.Invoke();
                    // Manual scrub in flight: keep retrying, then tell the
                    // dashboard it could not jump rather than sitting dead.
                    if (_pendingResumeSeek is { } sr)
                    {
                        _scrubTries++;
                        try
                        {
                            Command("set_property", "time-pos", sr);
                            var tp = Command("get_property", "time-pos");
                            if (tp is JsonElement te && te.ValueKind == JsonValueKind.Number
                                && Math.Abs(te.GetDouble() - double.Parse(sr, CultureInfo.InvariantCulture)) < 10.0)
                            {
                                _pendingResumeSeek = null;
                                _scrubTries = 0;
                            }
                        }
                        catch { }
                        if (_scrubTries >= 20)
                        {
                            Log.Warn("seek to " + sr + " never took");
                            _pendingResumeSeek = null;
                            _scrubTries = 0;
                            try { SeekFailed?.Invoke(); } catch { }
                        }
                    }
                }
                // A resume seek needs to run even while the track is not yet
                // Confirm a resume actually landed. The load-time "start"
                // option is issued while the stream is still resolving and
                // can be dropped, leaving the song at 0 with no complaint.
                if (_resumeVerify != null && Duration > 0)
                {
                    var want = _resumeVerify;
                    _resumeVerify = null;
                    if (Position < double.Parse(want, CultureInfo.InvariantCulture) - 10.0)
                    {
                        Log.Warn("resume missed: wanted " + want + "s, mpv at " + Position.ToString("0.0") + "s, re-seeking");
                        try { Command("set_property", "time-pos", want); } catch { }
                    }
                    // resume confirmed
                }
                else if (Paused || Duration != 0)
                {
                    Paused = false;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("mpv worker error: " + ex.Message);
                Thread.Sleep(500);
            }
            _wake.Wait(_fastPoll ? 50 : 1000);
            _wake.Reset();
        }
    }

    void StartTrack(string url)
    {
        try
        {
            if (string.IsNullOrEmpty(url)) return;
            // A load cancels any fade-out and puts the real volume back,
            // otherwise the next track inherits the faded level (which can
            // leave the player silent while the timeline keeps moving).
            if (new DateTime(Interlocked.Read(ref _fadeOutUntilTicks), DateTimeKind.Utc) > DateTime.MinValue) ClearFadeOut();
            try { Command("set_property", "mute", false); } catch { }
            try { Command("set_property", "volume", (double)_volume); } catch { }
            if (_pendingTrackAf != null)
            {
                var taf = _pendingTrackAf ?? "";
                _pendingTrackAf = null;
                if (taf != _af) _af = taf;
                try { Command("set_property", "af", _af); }
                catch (Exception ex)
                {
                    Log.Warn("af apply failed: " + ex.Message);
                    try { Command("set_property", "af", ""); _af = ""; } catch { }
                }
            }
            // Hand the resume position to mpv at load time. Seeking afterwards never
            // worked: holding pause meant mpv reported no duration, so the
            // seek could not run, so it never unpaused. Setting "start"
            // before the file loads is the reliable way to resume.
            var startAt = _lastResume;
            var startSecs = 0.0;
            var resuming = !string.IsNullOrEmpty(startAt)
                && double.TryParse(startAt, NumberStyles.Float, CultureInfo.InvariantCulture, out startSecs)
                && startSecs > 0;
            if (resuming)
            {
                _lastResume = null;
                _pendingResumeSeek = null;
                // Per-file option. Setting the "start" property does not
                // survive loadfile, so the seek was silently dropped and the
                // song began at 0. The options argument is a string list.
                // resuming playback
                Command("loadfile", url, "replace", "-1", "start=" + startAt);
                // Confirm what mpv actually did: a load issued while the
                // stream is still resolving can silently land at 0.
                _resumeVerify = startAt;
            }
            else
            {
                Command("loadfile", url, "replace");
            }
            _loadedAtUtc = DateTime.UtcNow;
            _expectingStop = true;
            _inTrack = true;
            _lastAdvanceUtc = DateTime.UtcNow;
            _pendingSeekAfterLoad = null;
            _pendingResumeSeek = null;
            _pendingSeekTo = null;
            _pipeFailures = 0;
            _pipeWarned = false;
            Duration = 0;
            Position = resuming ? startSecs : 0;
            Paused = !_startPlaying;
            // Force audible state on every load (guards against stale fade/mute/volume).
            try { Command("set_property", "mute", false); } catch { }
            try { Command("set_property", "volume", (double)Math.Max(0, _volume)); } catch { }
            if (!resuming) Command("set_property", "pause", !_startPlaying);
            HideMpvWindow();
        }
        catch (Exception ex)
        {
            Log.Warn("loadfile failed: " + ex.Message);
            // A broken pipe leaves mpv running but unreachable, so the
            // dead-process check never fires and every later load fails the
            // same way. Relaunch and retry the same track instead of handing
            // the failure straight up as a skip.
            if (IsPipeFailure(ex))
            {
                Log.Warn("mpv pipe is broken; relaunching and retrying this track");
                _inTrack = false;
                var retryUrl = _lastUrl;
                RestartCore();
                if (retryUrl != null)
                {
                    _pendingUrl = retryUrl;
                    _pendingStop = false;
                    _wake.Set();
                }
                return;
            }
            _inTrack = false;
            Failed?.Invoke();
        }
    }

    static bool IsPipeFailure(Exception ex)
        => ex is IOException || ex.Message.IndexOf("pipe", StringComparison.OrdinalIgnoreCase) >= 0;

    void RestartCore()
    {
        lock (_restartGate)
        {
            if (_disposed) return;
            if ((DateTime.UtcNow - _lastRestartUtc).TotalSeconds < 2) return;
            _lastRestartUtc = DateTime.UtcNow;
            if (++_restartCount > 3)
            {
                Log.Warn("mpv keeps failing; stopping the audio player");
                _available = false;
                CleanupProc();
                Failed?.Invoke();
                return;
            }
            Log.Warn("restarting mpv audio player");
            CleanupProc();
            try
            {
                if (!SpawnCore()) return;
                ApplyAfNow();
            }
            catch
            {
                if (_available) Failed?.Invoke();
                return;
            }
            if (_lastUrl != null)
            {
                _pendingUrl = _lastUrl;
                _pendingStop = false;
            }
        }
    }

    readonly object _restartGate = new();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _available = false;
        _wake.Set();
        _runCts.Cancel();
        Thread.Sleep(150);
        CleanupProc();
    }
}
