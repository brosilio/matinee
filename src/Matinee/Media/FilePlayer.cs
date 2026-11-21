using System.Diagnostics;
using System.Globalization;
using Httpgrl;

namespace Matinee.Media;

/// <summary>
/// Plays a video file or http(s) URL as the stream: ffmpeg reads it in real time (<c>-re</c>), re-encodes it into
/// what every viewer can play (H.264 without B-frames, a keyframe a second, AAC 48 kHz stereo) and writes FLV on
/// stdout, which goes through an <see cref="IngestSession"/> exactly like an RTMP publisher's tags.
///
/// One instance is one ffmpeg run from one position: pausing and seeking stop it and start another.
/// </summary>
internal sealed class FilePlayer
{
    private const int MaxLoggedLines = 20;

    private readonly Process _process;
    private readonly ILogger _log;
    private readonly string _input, _shown;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _output, _stderr, _done;
    private readonly Action<FilePlayer, string?> _exited;
    private long _lastTsMs = -1;
    private double _durationS = double.NaN;
    private string? _lastError;
    private Task? _stopTask;

    public double StartS { get; }
    public int Pid { get; }
    /// <summary>Where playback is in the input (seconds), from the timestamps ffmpeg has written.</summary>
    public double PositionS => StartS + Math.Max(0, Interlocked.Read(ref _lastTsMs)) / 1000.0;
    /// <summary>The input's duration, once ffmpeg has said (NaN for a live input, or until it has).</summary>
    public double DurationS => Volatile.Read(ref _durationS);
    public bool Started => Interlocked.Read(ref _lastTsMs) >= 0;

    private FilePlayer(Process p, string input, string shown, double startS, Action<MediaFrame> append, ILogger log,
        Action<FilePlayer, string?> exited)
    {
        _process = p;
        _input = input;
        _shown = shown;
        _log = log;
        _exited = exited;
        StartS = startS;
        Pid = p.Id;
        var ingest = new IngestSession(append, log);
        _output = ReadOutputAsync(ingest);
        _stderr = ReadStderrAsync();
        _done = FinishAsync();
    }

    /// <summary>
    /// Start ffmpeg on <paramref name="input"/> (a value from <see cref="Resolve"/>) at <paramref name="startS"/>.
    /// <paramref name="exited"/> runs once if ffmpeg ends by itself: with null at the end of the input, or an error.
    /// </summary>
    public static FilePlayer Start(string input, string shown, double startS, PlaySettings s, Action<MediaFrame> append,
        ILogger log, Action<FilePlayer, string?> exited)
    {
        var psi = new ProcessStartInfo
        {
            FileName = s.Ffmpeg,
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in Args(input, startS, s)) psi.ArgumentList.Add(a);
        var p = new Process { StartInfo = psi };
        try
        {
            if (!p.Start()) throw new InvalidOperationException("ffmpeg did not start");
        }
        catch
        {
            p.Dispose();
            throw;
        }
        var player = new FilePlayer(p, input, shown, startS, append, log, exited);
        log.Info("play: ffmpeg started", new("input", shown), new("at", Math.Round(startS, 1)), new("pid", (long)player.Pid));
        return player;
    }

    /// <summary>Is this an http(s) URL (rather than a path)?</summary>
    internal static bool IsUrl(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && !string.IsNullOrEmpty(u.Host);

    /// <summary>
    /// Check what an admin asked to play, against this box's settings. URLs: http(s) only. Paths: inside
    /// <see cref="PlaySettings.Root"/> (absolute, or relative to it), and the file must exist. Returns the input for
    /// ffmpeg (paths as <c>file:</c>, so no part of a name is read as an ffmpeg protocol), or null and an error.
    /// </summary>
    internal static string? Resolve(string? request, PlaySettings s, out string error)
    {
        error = "";
        request = request?.Trim();
        if (string.IsNullOrEmpty(request)) { error = "nothing to play"; return null; }
        if (request.Length > 4096 || request.Any(char.IsControl)) { error = "that doesn't look like a URL or a path"; return null; }
        if (IsUrl(request)) return request;
        if (Uri.TryCreate(request, UriKind.Absolute, out var u) && u.Scheme.Length > 1 && !Path.IsPathRooted(request))
        {
            error = $"only http:// and https:// URLs can be played (not {u.Scheme}:)";
            return null;
        }
        if (s.Root is null) { error = "local files can't be played here (no play_root); give an http(s) URL"; return null; }
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.Root));
        string full = Path.GetFullPath(Path.IsPathRooted(request) ? request : Path.Combine(root, request));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            error = "that file is outside play_root";
            return null;
        }
        if (!File.Exists(full)) { error = "no such file under play_root"; return null; }
        return "file:" + full;
    }

    /// <summary>A short name for what's playing: the file name without its extension.</summary>
    internal static string TitleOf(string input)
    {
        string path = input.StartsWith("file:", StringComparison.Ordinal) ? input[5..]
            : Uri.TryCreate(input, UriKind.Absolute, out var u) ? Uri.UnescapeDataString(u.AbsolutePath) : input;
        string name = Path.GetFileNameWithoutExtension(path.TrimEnd('/'));
        if (name.Length == 0 && Uri.TryCreate(input, UriKind.Absolute, out var h)) name = h.Host;
        return name.Length > 120 ? name[..120] : name;
    }

    internal static IEnumerable<string> Args(string input, double startS, PlaySettings s)
    {
        bool url = !input.StartsWith("file:", StringComparison.Ordinal);
        List<string> a = ["-hide_banner", "-loglevel", "level+info", "-nostats", "-nostdin"];
        if (s.Encoder == AdaptEncoder.Vaapi) a.AddRange(["-vaapi_device", s.VaapiDevice]);
        a.Add("-re");
        if (startS > 0) a.AddRange(["-ss", startS.ToString("0.###", CultureInfo.InvariantCulture)]);
        if (url)
        {
            // crypto: AES-128 HLS. A horrible network is the design case: ride out drops rather than end the movie.
            a.AddRange([
                "-protocol_whitelist", "http,https,tcp,tls,crypto",
                "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1",
                "-reconnect_delay_max", "10", "-rw_timeout", "20000000",
            ]);
        }
        else a.AddRange(["-protocol_whitelist", "file"]);
        a.AddRange(["-i", input, "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn"]);
        if (s.Encoder == AdaptEncoder.Vaapi)
        {
            a.AddRange([
                "-vf", $"format=nv12,hwupload,scale_vaapi=w=-2:h=min(ih\\,{s.Height})",
                "-c:v", "h264_vaapi", "-rc_mode", "VBR", "-bf", "0",
            ]);
        }
        else
        {
            a.AddRange([
                "-vf", $"scale=-2:min(ih\\,{s.Height}),format=yuv420p",
                "-c:v", "libx264", "-preset", s.Preset, "-profile:v", "high", "-bf", "0",
            ]);
        }
        a.AddRange([
            "-b:v", $"{s.Kbps}k", "-maxrate", $"{s.Kbps}k", "-bufsize", $"{s.Kbps * 2}k",
            // A keyframe a second: viewers tune in quickly, and HLS segments are a second long.
            "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-c:a", "aac", "-b:a", $"{s.AudioKbps}k", "-ar", "48000", "-ac", "2",
            "-flvflags", "no_duration_filesize",
        ]);
        a.AddRange(s.ExtraArgs);
        a.AddRange(["-f", "flv", "pipe:1"]);
        return a;
    }

    /// <summary>"  Duration: 01:23:45.67, start: ..." (ffmpeg's input summary) in seconds; NaN for "N/A".</summary>
    internal static double ParseDuration(string line)
    {
        int i = line.IndexOf("Duration: ", StringComparison.Ordinal);
        if (i < 0) return double.NaN;
        var d = line.AsSpan(i + 10);
        int comma = d.IndexOf(',');
        if (comma >= 0) d = d[..comma];
        var parts = d.ToString().Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m)
            || !double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double sec))
            return double.NaN;
        return h * 3600 + m * 60 + sec;
    }

    private async Task ReadOutputAsync(IngestSession ingest)
    {
        var ct = _stop.Token;
        try
        {
            var reader = new Flv.Reader(_process.StandardOutput.BaseStream);
            while (await reader.NextAsync(ct).ConfigureAwait(false) is { } tag)
            {
                if (tag.Type == Flv.TagVideo) ingest.OnVideo(tag.Timestamp, tag.Body);
                else ingest.OnAudio(tag.Timestamp, tag.Body);
                if (tag.Timestamp > Interlocked.Read(ref _lastTsMs)) Interlocked.Exchange(ref _lastTsMs, tag.Timestamp);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested) _lastError ??= e.Message;
        }
    }

    private async Task ReadStderrAsync()
    {
        int logged = 0;
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } raw)
            {
                // "-loglevel level+info" prefixes every line with its level: "[info] ...", "[h264 @ 0x..] [error] ...".
                string line = raw.Replace(_input, _shown, StringComparison.Ordinal);
                if (line.Contains("[info]", StringComparison.Ordinal))
                {
                    if (double.IsNaN(DurationS) && line.Contains("Duration: ", StringComparison.Ordinal))
                        Volatile.Write(ref _durationS, ParseDuration(line));
                    continue;
                }
                bool error = line.Contains("[error]", StringComparison.Ordinal) || line.Contains("[fatal]", StringComparison.Ordinal);
                if (error) _lastError = Clean(line);
                if (logged++ < MaxLoggedLines) _log.Warn("play: ffmpeg", new LogField("line", line));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>"[in#0 @ 0x55..] [error] Error opening input: No such file" → "Error opening input: No such file".</summary>
    private static string Clean(string line)
    {
        int i = line.LastIndexOf("] ", StringComparison.Ordinal);
        string s = (i >= 0 ? line[(i + 2)..] : line).Trim();
        return s.Length > 300 ? s[..300] : s;
    }

    private async Task FinishAsync()
    {
        try { await _process.WaitForExitAsync().ConfigureAwait(false); } catch (InvalidOperationException) { }
        try { await _output.ConfigureAwait(false); } catch (Exception) { }
        try { await _stderr.ConfigureAwait(false); } catch (Exception) { }
        if (_stop.IsCancellationRequested) return;   // stopped on purpose: no callback
        int code = _process.ExitCode;
        string? error = code == 0 && Started ? null
            : _lastError ?? (code == 0 ? "ffmpeg produced nothing to play" : $"ffmpeg exited with code {code}");
        _log.Info("play: ffmpeg finished", new("input", _shown), new("exit_code", (long)code), new("error", error));
        _exited(this, error);
    }

    public Task StopAsync()
    {
        lock (_stop) return _stopTask ??= StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        _stop.Cancel();
        try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        try { await _done.ConfigureAwait(false); } catch (Exception) { }
        _log.Info("play: ffmpeg stopped", new("input", _shown), new("pid", (long)Pid));
        _process.Dispose();
    }
}
