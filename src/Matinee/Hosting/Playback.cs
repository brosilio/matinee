using System.Globalization;
using System.Text.Json;
using Httpgrl;
using Matinee.Media;

namespace Matinee.Hosting;

/// <summary>A playback request: <c>play</c> (Url, At, Title), <c>pause</c>, <c>resume</c>, <c>seek</c> (At), <c>stop</c>.</summary>
public readonly record struct PlayCommand(string Op, string? Url = null, double At = 0, string? Title = null)
{
    public static bool IsOp(string? op) => op is "play" or "pause" or "resume" or "seek" or "stop";
}

/// <summary>
/// What the player is doing, for the admin API and the uplink. State: <c>off</c> (playback isn't enabled),
/// <c>idle</c>, <c>starting</c>, <c>playing</c>, <c>paused</c>, <c>ended</c>, <c>failed</c>, or (on a cloud instance)
/// <c>unreachable</c>. Error is the last thing that went wrong: a request that was refused, or playback failing.
/// Source is what feeds the box the player runs on: <c>file</c>, <c>rtmp</c> or <c>none</c>.
/// </summary>
public sealed record PlayerState(string State, string? Title = null, double Pos = 0, double Dur = double.NaN,
    string? Error = null, string Source = "none", string Where = "here")
{
    public void Write(Utf8JsonWriter w)
    {
        w.WriteString("state"u8, State);
        if (Title is null) w.WriteNull("title"u8); else w.WriteString("title"u8, Title);
        w.WriteNumber("pos"u8, Math.Round(Pos, 1));
        if (double.IsFinite(Dur)) w.WriteNumber("dur"u8, Math.Round(Dur, 1)); else w.WriteNull("dur"u8);
        if (Error is null) w.WriteNull("error"u8); else w.WriteString("error"u8, Error);
        w.WriteString("source"u8, Source);
        w.WriteString("where"u8, Where);
    }

    /// <summary>"1:02:03" or "2:03".</summary>
    public static string Clock(double s)
    {
        if (!double.IsFinite(s) || s < 0) s = 0;
        var t = TimeSpan.FromSeconds(Math.Floor(s));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}:{t.Seconds:00}");
    }
}

/// <summary>
/// Plays files and URLs on this box (see <see cref="FilePlayer"/>), as the stream's source. While it holds the
/// stream (starting, playing or paused), RTMP publishers are refused, so an OBS that keeps retrying doesn't cut
/// the movie off; stop playback and OBS gets back in on its next try.
///
/// Pausing ends the stream (viewers see "paused") and remembers the position; resuming starts ffmpeg there again.
/// Seeking restarts ffmpeg at the new position.
/// </summary>
internal sealed class LocalPlayback(Room.Room room, Func<PlaySettings> settings, Action takeOver, ILogger log) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private FilePlayer? _player;
    private string? _input, _shown, _title, _error;
    private string _state = "idle";
    private double _pos, _dur = double.NaN;
    private int _version;
    private bool _disposed;

    /// <summary>Changes whenever the state does (not with the position): the uplink pushes a fresh state then.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Playback holds the stream: RTMP publishers are refused.</summary>
    public bool Active { get { lock (_lock) return _state is "starting" or "playing" or "paused"; } }

    public PlayerState State
    {
        get
        {
            if (!settings().Enabled) return new PlayerState("off", Error: "playback is off (play on)");
            lock (_lock)
            {
                var p = _player;
                string state = _state == "starting" && p is { Started: true } ? "playing" : _state;
                double pos = p?.PositionS ?? _pos;
                double dur = p is not null && double.IsFinite(p.DurationS) ? p.DurationS : _dur;
                return new PlayerState(state, _title, pos, dur, _error);
            }
        }
    }

    /// <summary>Carry out <paramref name="c"/>. Returns null, or why it couldn't be done.</summary>
    public async Task<string?> CommandAsync(PlayCommand c)
    {
        var s = settings();
        if (!s.Enabled) return "playback is off here (play on)";
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return "shutting down";
            string? err = c.Op switch
            {
                "play" => await PlayAsync(c, s).ConfigureAwait(false),
                "pause" => await PauseAsync().ConfigureAwait(false),
                "resume" => Resume(s),
                "seek" => await SeekAsync(c.At, s).ConfigureAwait(false),
                "stop" => await StopAsync("stopped").ConfigureAwait(false),
                _ => "unknown command",
            };
            lock (_lock) _error = err;
            Changed();
            return err;
        }
        finally { _gate.Release(); }
    }

    private async Task<string?> PlayAsync(PlayCommand c, PlaySettings s)
    {
        var input = FilePlayer.Resolve(c.Url, s, out var why);
        if (input is null) return why;
        if (!double.IsFinite(c.At) || c.At < 0) return "the start position must be zero or more seconds";
        string title = string.IsNullOrWhiteSpace(c.Title) ? FilePlayer.TitleOf(input) : Clip(c.Title.Trim(), 120);
        bool wasLive = await StopPlayerAsync().ConfigureAwait(false);
        lock (_lock)
        {
            _input = input;
            _shown = Shown(input);
            _title = title.Length > 0 ? title : "a video";
            _dur = double.NaN;
            _pos = c.At;
        }
        if (wasLive) room.StreamEnded("");
        return Start(c.At, s, c.At > 0 ? $"now playing: {_title} (from {PlayerState.Clock(c.At)})" : $"now playing: {_title}");
    }

    private async Task<string?> PauseAsync()
    {
        if (_state is not ("starting" or "playing")) return "nothing is playing";
        var p = _player!;
        await p.StopAsync().ConfigureAwait(false);
        lock (_lock)
        {
            _pos = p.PositionS;
            if (double.IsFinite(p.DurationS)) _dur = p.DurationS;
            _player = null;
            _state = "paused";
        }
        room.StreamEnded($"paused at {PlayerState.Clock(_pos)}");
        return null;
    }

    private string? Resume(PlaySettings s)
    {
        if (_state is not ("paused" or "ended" or "failed") || _input is null) return "nothing to resume";
        // Paused, or failed part-way (a dead network outlasting ffmpeg's reconnects): carry on from there.
        double at = _state == "ended" ? 0 : _pos;
        return Start(at, s, at > 0 ? $"resuming {_title} at {PlayerState.Clock(at)}" : $"playing {_title} again");
    }

    private async Task<string?> SeekAsync(double at, PlaySettings s)
    {
        if (!double.IsFinite(at) || at < 0) return "the position must be zero or more seconds";
        double dur;
        lock (_lock) dur = _player is not null && double.IsFinite(_player.DurationS) ? _player.DurationS : _dur;
        if (double.IsFinite(dur) && at >= dur) return $"that's past the end ({PlayerState.Clock(dur)})";
        switch (_state)
        {
            case "paused":
                lock (_lock) _pos = at;
                return null;
            case "starting" or "playing":
                await StopPlayerAsync().ConfigureAwait(false);
                room.StreamEnded("");
                return Start(at, s, $"jumped to {PlayerState.Clock(at)}");
            default:
                return "nothing is playing";
        }
    }

    private async Task<string?> StopAsync(string what)
    {
        if (_state is not ("starting" or "playing" or "paused")) return "nothing is playing";
        bool wasLive = await StopPlayerAsync().ConfigureAwait(false);
        lock (_lock) _state = "idle";
        string note = $"{what} {_title}";
        if (wasLive) room.StreamEnded(note); else room.Notice(note);
        return null;
    }

    /// <summary>Start ffmpeg at <paramref name="at"/> (state must be settled, under the gate).</summary>
    private string? Start(double at, PlaySettings s, string note)
    {
        FilePlayer p;
        try { p = FilePlayer.Start(_input!, _shown!, at, s, room.Append, log, OnExited); }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.Error("play: cannot start ffmpeg", new("ffmpeg", s.Ffmpeg), new("error", e.Message));
            lock (_lock) { _state = "failed"; _pos = at; }
            return $"cannot start ffmpeg ({s.Ffmpeg}): {e.Message}";
        }
        lock (_lock)
        {
            _player = p;
            _state = "starting";
        }
        // Now that we're active (new publishers are refused), the RTMP publisher, if any, gives up the stream.
        takeOver();
        room.StreamStarted(note);
        return null;
    }

    /// <summary>Stop the running ffmpeg, if any. True if the stream was live because of it.</summary>
    private async Task<bool> StopPlayerAsync()
    {
        FilePlayer? p;
        lock (_lock)
        {
            p = _player;
            _player = null;
            if (p is not null) { _pos = p.PositionS; if (double.IsFinite(p.DurationS)) _dur = p.DurationS; }
        }
        if (p is null) return false;
        await p.StopAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>ffmpeg ended by itself: the end of the input, or an error.</summary>
    private void OnExited(FilePlayer p, string? error) => _ = Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_player, p)) return;   // already replaced or stopped
                _player = null;
                _pos = error is null ? 0 : p.PositionS;
                if (double.IsFinite(p.DurationS)) _dur = p.DurationS;
                _state = error is null ? "ended" : "failed";
                _error = error;
            }
            await p.StopAsync().ConfigureAwait(false);
            Changed();
            room.StreamEnded(error is null ? $"finished playing {_title}" : $"couldn't play {_title}: {error}");
        }
        finally { _gate.Release(); }
    });

    private void Changed() => Interlocked.Increment(ref _version);

    /// <summary>The input as it may appear in logs: no query string (signed URLs carry secrets there).</summary>
    private static string Shown(string input) =>
        Uri.TryCreate(input, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
            ? $"{u.Scheme}://{u.Authority}{u.AbsolutePath}"
            : input;

    private static string Clip(string s, int n) => s.Length > n ? s[..n] : s;

    /// <summary>Playback was switched off by a reload: stop.</summary>
    public async Task DisabledAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state is "starting" or "playing" or "paused")
            {
                await StopAsync("playback was switched off; stopped").ConfigureAwait(false);
                Changed();
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await StopPlayerAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
