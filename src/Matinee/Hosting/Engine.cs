using System.Security.Cryptography;
using System.Text;
using Httpgrl;
using Matinee.Media;
using Matinee.Room;
using Matinee.Rtmp;

namespace Matinee.Hosting;

/// <summary>
/// Everything that outlives an httpgrl configuration reload: the room (viewers, chat, media buffer) and the
/// RTMP ingest. The httpgrl module is rebuilt on every reload and just points WebSocket requests here.
/// </summary>
public sealed class Engine : IRtmpHandler, IAsyncDisposable
{
    private readonly ILogger _log;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _lifetime = new(1, 1);
    private RtmpServer? _rtmp;
    private RtmpSession? _publisher;
    private IngestSession? _ingest;
    private FfmpegRelay? _relay;
    private UplinkClient? _uplink;
    private Hls? _hls;

    /// <summary>HLS output, when enabled.</summary>
    internal Hls? Hls => _hls;
    private readonly HashSet<Task> _relayCleanups = [];
    private bool _disposed;

    public Room.Room Room { get; }
    /// <summary>The settings in force: the configuration's, with any admin overrides on top.</summary>
    public StreamSettings Settings { get; private set; }
    /// <summary>The settings as configured (before admin overrides).</summary>
    private StreamSettings _configured;
    private Overrides _overrides;
    private readonly LocalPlayback _local;

    /// <summary>Admin logins (they survive reloads).</summary>
    internal AdminSessions Admin { get; } = new();
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Runtime changes an admin made to the room, kept across configuration reloads until reset.</summary>
    public readonly record struct Overrides(StreamMode? Mode, int? DelayMs)
    {
        public bool Any => Mode is not null || DelayMs is not null;
        public StreamSettings On(StreamSettings s) => s with { Mode = Mode ?? s.Mode, DelayMs = DelayMs ?? s.DelayMs };
    }

    public Engine(StreamSettings settings, ILogger log)
    {
        _log = log;
        Settings = _configured = settings;
        Room = new Room.Room(settings, log);
        _local = new LocalPlayback(Room, () => Settings.Play, TakeOver, log);
    }

    public Overrides CurrentOverrides => _overrides;

    /// <summary>Change (or, with null, clear) the admin overrides. Returns null, or why not.</summary>
    public async Task<string?> OverrideAsync(Overrides o)
    {
        await _lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var s = o.On(_configured);
            if (s.DelayMs > s.MaxDelayMs) return $"delay can't exceed max_delay ({s.MaxDelayMs} ms)";
            _overrides = o;
            Settings = s;
            Room.Apply(s);
            _log.Info("admin: room settings", new("mode", s.Mode.ToString()), new("delay_ms", (long)s.DelayMs));
            return null;
        }
        finally { _lifetime.Release(); }
    }

    // ---- Playback ----

    /// <summary>The player: here, or (on a cloud instance) the home instance's.</summary>
    public PlayerState Player => _uplink is { } u ? u.Player : LocalPlayer;

    /// <summary>This box's player, with what feeds the stream here.</summary>
    internal PlayerState LocalPlayer => _local.State with { Source = LocalSource };

    internal int LocalPlayerVersion => _local.Version;

    /// <summary>
    /// Play, pause, seek...: here, or forwarded to home when this is an uplinked cloud instance (home's answer then
    /// arrives in <see cref="Player"/>). Returns null, or why it couldn't be done.
    /// </summary>
    public Task<string?> PlayAsync(PlayCommand c) => _uplink is { } u ? Task.FromResult(u.Play(c)) : LocalPlayAsync(c);

    internal Task<string?> LocalPlayAsync(PlayCommand c) => _local.CommandAsync(c);

    /// <summary>What feeds this box: <c>uplink</c>, <c>file</c>, <c>rtmp</c> or <c>none</c>.</summary>
    public string Source => _uplink is not null ? "uplink" : LocalSource;

    private string LocalSource
    {
        get
        {
            if (_local.Active) return "file";
            lock (_lock) return _publisher is not null ? "rtmp" : "none";
        }
    }

    /// <summary>The RTMP publisher's address, if one is publishing.</summary>
    public string? PublisherRemote { get { lock (_lock) return _publisher?.Remote; } }

    /// <summary>Cloud side: the uplink URL (without secrets) and whether it's connected; null when not uplinked.</summary>
    public (string Url, bool Connected)? Uplink => _uplink is { } u ? (u.RedactedUrl, u.Connected) : null;

    /// <summary>A file starts playing: the RTMP publisher, if any, gives up the stream.</summary>
    private void TakeOver()
    {
        RtmpSession? previous;
        FfmpegRelay? relay;
        lock (_lock)
        {
            previous = _publisher;
            relay = _relay;
            _publisher = null;
            _ingest = null;
            _relay = null;
        }
        if (relay is not null) QueueRelayCleanup(relay, graceful: false);
        if (previous is not null)
        {
            _log.Info("ingest: a file is playing; disconnecting the publisher", new LogField("remote", previous.Remote));
            previous.Abort?.Invoke();
        }
    }

    public System.Net.IPEndPoint? IngestEndPoint => _rtmp?.EndPoint;

    /// <summary>Apply settings: at startup, and after each successful reload.</summary>
    public async Task ApplyAsync(StreamSettings configured)
    {
        await _lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _configured = configured;
            var s = _overrides.On(configured);
            if (s.DelayMs > s.MaxDelayMs)
            {
                _log.Warn("admin: the configured max_delay is below the delay override; dropping the override");
                _overrides = _overrides with { DelayMs = null };
                s = _overrides.On(configured);
            }
            var old = Settings;
            bool proxyChanged = old.ProxyPass != s.ProxyPass || old.ProxyFfmpeg != s.ProxyFfmpeg ||
                !old.ProxyArgs.AsSpan().SequenceEqual(s.ProxyArgs);
            Settings = s;
            Room.Apply(s);
            if (old.Play.Enabled && !s.Play.Enabled) await _local.DisabledAsync().ConfigureAwait(false);
            if (s.Hls.Enabled && _hls is null) _hls = new Hls(Room, s.Hls, _log);
            else if (!s.Hls.Enabled && _hls is not null) { await _hls.DisposeAsync().ConfigureAwait(false); _hls = null; }
            if (_hls is not null) _hls.Settings = s.Hls;
            if (old.UplinkPull != s.UplinkPull || old.UplinkPullKey != s.UplinkPullKey || (_uplink is null && s.UplinkPull is not null))
            {
                if (_uplink is not null) await _uplink.DisposeAsync().ConfigureAwait(false);
                _uplink = null;
                Room.RemoteEncoders = null;
                if (s.UplinkPull is not null)
                {
                    _uplink = new UplinkClient(Room, s.UplinkPull, s.UplinkPullKey ?? "", _log);
                    Room.RemoteEncoders = _uplink.Request;
                    _uplink.Start();
                }
            }
            if (_rtmp is null || !Equals(old.IngestListen, s.IngestListen))
            {
                if (_rtmp is not null) await _rtmp.DisposeAsync().ConfigureAwait(false);
                _rtmp = null;
                if (s.IngestListen is not null)
                {
                    _rtmp = new RtmpServer(s.IngestListen, this, _log);
                    _rtmp.Start();
                }
            }
            else if (proxyChanged)
            {
                RtmpSession? publisher;
                lock (_lock) publisher = _publisher;
                if (publisher is not null)
                {
                    _log.Info("proxy: settings changed; reconnecting the publisher");
                    publisher.Abort?.Invoke();
                }
            }
        }
        finally { _lifetime.Release(); }
    }

    // ---- IRtmpHandler ----

    public bool OnPublish(RtmpSession session, string app, string streamName)
    {
        if (!KeyMatches(streamName)) return false;
        if (_local.Active)
        {
            _log.Info("ingest: refusing the publisher while a file is playing", new LogField("remote", session.Remote));
            return false;
        }
        FfmpegRelay? relay = null;
        if (Settings.ProxyPass is not null)
        {
            try { relay = FfmpegRelay.Start(Settings, _log, () => session.Abort?.Invoke()); }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _log.Error("proxy: cannot start ffmpeg", new LogField("error", e.Message));
                return false;
            }
        }
        RtmpSession? previous;
        FfmpegRelay? previousRelay;
        lock (_lock)
        {
            if (_local.Active)   // a file started playing just now
            {
                if (relay is not null) QueueRelayCleanup(relay, graceful: false);
                return false;
            }
            previous = _publisher;
            previousRelay = _relay;
            _publisher = session;
            _ingest = new IngestSession(Room.Append, _log);
            _relay = relay;
        }
        if (previousRelay is not null) QueueRelayCleanup(previousRelay, graceful: false);
        if (previous is not null)
        {
            _log.Info("ingest: new publisher replaces the old one", new("old", previous.Remote), new("new", session.Remote));
            previous.Abort?.Invoke();
        }
        Room.StreamStarted();
        return true;
    }

    public void OnVideo(RtmpSession session, uint timestamp, ReadOnlySpan<byte> body)
    {
        var (ingest, relay) = Current(session);
        ingest?.OnVideo(timestamp, body);
        relay?.WriteVideo(timestamp, body);
    }

    public void OnAudio(RtmpSession session, uint timestamp, ReadOnlySpan<byte> body)
    {
        var (ingest, relay) = Current(session);
        ingest?.OnAudio(timestamp, body);
        relay?.WriteAudio(timestamp, body);
    }

    public void OnUnpublish(RtmpSession session)
    {
        FfmpegRelay? relay;
        lock (_lock)
        {
            if (_publisher != session) return;   // replaced: the new one is live
            _publisher = null;
            _ingest = null;
            relay = _relay;
            _relay = null;
        }
        if (relay is not null) QueueRelayCleanup(relay, graceful: true);
        _log.Info("ingest: publisher left", new LogField("remote", session.Remote));
        Room.StreamEnded();
    }

    private (IngestSession? Ingest, FfmpegRelay? Relay) Current(RtmpSession session)
    {
        lock (_lock) return _publisher == session ? (_ingest, _relay) : (null, null);
    }

    private void QueueRelayCleanup(FfmpegRelay relay, bool graceful)
    {
        Task task;
        lock (_lock)
        {
            task = relay.StopAsync(graceful);
            _relayCleanups.Add(task);
            _ = task.ContinueWith(static (t, state) =>
            {
                var engine = (Engine)state!;
                lock (engine._lock) engine._relayCleanups.Remove(t);
            }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private bool KeyMatches(string given)
    {
        var want = Settings.IngestKey;
        if (want is null) return false;
        Span<byte> a = stackalloc byte[32], b = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(want), a);
        SHA256.HashData(Encoding.UTF8.GetBytes(given), b);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            var rtmp = _rtmp;
            _rtmp = null;
            if (rtmp is not null) await rtmp.DisposeAsync().ConfigureAwait(false);
            if (_uplink is not null) await _uplink.DisposeAsync().ConfigureAwait(false);
            _uplink = null;
            if (_hls is not null) await _hls.DisposeAsync().ConfigureAwait(false);
            _hls = null;
            await _local.DisposeAsync().ConfigureAwait(false);
            Task[] relayCleanups;
            lock (_lock) relayCleanups = [.. _relayCleanups];
            if (relayCleanups.Length > 0) await Task.WhenAll(relayCleanups).ConfigureAwait(false);
            await Room.DisposeAsync().ConfigureAwait(false);
        }
        finally { _lifetime.Release(); }
    }
}
