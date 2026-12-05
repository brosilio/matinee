using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Httpgrl;
using Matinee.Media;
using Matinee.Room;

namespace Matinee.Hosting;

/// <summary>
/// Admin logins: random bearer tokens, kept in memory (a restart logs everyone out), expiring after
/// <see cref="IdleMs"/> without use. Changing <c>admin_password</c> logs everyone out.
/// </summary>
internal sealed class AdminSessions
{
    internal const double IdleMs = 12 * 3600_000;
    private const int MaxSessions = 32;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, double> _tokens = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _failures = new(1, 1);
    private byte[]? _password;   // digest of the password the tokens were issued under

    /// <summary>A new token for the right password, or null (after a delay, one failure at a time).</summary>
    public async Task<string?> LoginAsync(string? configured, string? given, CancellationToken ct)
    {
        if (configured is not null && given is not null && Same(configured, given))
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            lock (_lock)
            {
                Sync(configured);
                if (_tokens.Count >= MaxSessions)
                {
                    string oldest = _tokens.MinBy(kv => kv.Value).Key;
                    _tokens.Remove(oldest);
                }
                _tokens[token] = Clock.NowMs + IdleMs;
            }
            return token;
        }
        // Wrong: wait, one guess at a time across all clients, so guessing runs at about one try a second.
        await _failures.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Delay(1000, ct).ConfigureAwait(false); }
        finally { _failures.Release(); }
        return null;
    }

    public bool Check(string? configured, string? token)
    {
        if (configured is null || token is null) return false;
        lock (_lock)
        {
            Sync(configured);
            double now = Clock.NowMs;
            if (!_tokens.TryGetValue(token, out var until)) return false;
            if (until < now) { _tokens.Remove(token); return false; }
            _tokens[token] = now + IdleMs;
            return true;
        }
    }

    public void Logout(string token)
    {
        lock (_lock) _tokens.Remove(token);
    }

    private void Sync(string configured)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        if (_password is not null && CryptographicOperations.FixedTimeEquals(_password, digest)) return;
        _tokens.Clear();
        _password = digest;
    }

    internal static bool Same(string a, string b)
    {
        Span<byte> x = stackalloc byte[32], y = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(a), x);
        SHA256.HashData(Encoding.UTF8.GetBytes(b), y);
        return CryptographicOperations.FixedTimeEquals(x, y);
    }
}

/// <summary>
/// The admin API (<c>matinee_admin</c>): JSON over HTTP, for <c>web/admin/</c> or for curl.
/// <code>
/// POST login     {"password":".."}                 → {"token":".."}; then "Authorization: Bearer &lt;token&gt;"
/// POST logout
/// GET  state                                        → the room, the viewers, the player, the source
/// POST play      {"url":"..","at":seconds?,"title":".."?}
/// POST pause | resume | stop
/// POST seek      {"at":seconds}
/// POST kick      {"id":viewerId,"reason":".."?}
/// POST say       {"text":".."}                     a notice in chat
/// POST room      {"mode":"live"|"sync"?,"delay":ms?} or {"reset":true}
/// </code>
/// Errors are <c>{"error":".."}</c> with a 4xx status. CORS is open: the token, not the origin, is the credential.
/// </summary>
internal static class AdminApi
{
    private const int MaxBody = 16 * 1024;

    private struct Body
    {
        public string? Password, Url, Title, Text, Reason, Mode;
        public double At, Id, Delay;
        public bool HasAt, HasId, HasDelay, Reset;
    }

    public static async ValueTask<HandlerResult> HandleAsync(HttpContext ctx, Engine engine)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.Set("Access-Control-Allow-Origin", "*");
        res.Headers.Set("Cache-Control", "no-store");
        if (req.Method == "OPTIONS")
        {
            res.Headers.Set("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
            res.Headers.Set("Access-Control-Allow-Headers", "Authorization, Content-Type");
            res.Headers.Set("Access-Control-Max-Age", "600");
            return HandlerResult.WithStatus(204);
        }

        string op = req.Path.TrimEnd('/');
        op = op[(op.LastIndexOf('/') + 1)..];
        string? password = engine.Settings.AdminPassword;
        if (password is null) return await Error(ctx, 404, "admin is off (no admin_password)").ConfigureAwait(false);

        bool get = req.IsGetOrHead;
        if (!get && !ReferenceEquals(req.Method, HttpMethods.Post)) return await Error(ctx, 405, "GET or POST").ConfigureAwait(false);
        Body b = default;
        if (!get)
        {
            var raw = await ReadBodyAsync(ctx).ConfigureAwait(false);
            if (raw is null) return await Error(ctx, 413, "request too large").ConfigureAwait(false);
            if (raw.Length > 0 && !TryParse(raw, out b)) return await Error(ctx, 400, "expected a JSON object").ConfigureAwait(false);
        }

        if (op == "login")
        {
            if (get) return await Error(ctx, 405, "POST").ConfigureAwait(false);
            var token = await engine.Admin.LoginAsync(password, b.Password, ctx.Aborted).ConfigureAwait(false);
            if (token is null)
            {
                ctx.Log.Warn("admin: bad password", new LogField("remote", ctx.Connection.RemoteAddress));
                return await Error(ctx, 403, "wrong password").ConfigureAwait(false);
            }
            ctx.Log.Info("admin: logged in", new LogField("remote", ctx.Connection.RemoteAddress));
            return await Json(ctx, 200, w => w.WriteString("token"u8, token)).ConfigureAwait(false);
        }

        string? bearer = req.Headers.Get("Authorization") is { } h && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? h[7..].Trim() : null;
        if (!engine.Admin.Check(password, bearer))
        {
            res.Headers.Set("WWW-Authenticate", "Bearer");
            return await Error(ctx, 401, "log in first").ConfigureAwait(false);
        }

        if (get)
        {
            return op == "state"
                ? await Json(ctx, 200, w => WriteState(w, engine)).ConfigureAwait(false)
                : await Error(ctx, 404, "no such thing").ConfigureAwait(false);
        }

        string? err;
        switch (op)
        {
            case "logout":
                engine.Admin.Logout(bearer!);
                err = null;
                break;
            case "play" or "pause" or "resume" or "seek" or "stop":
                if (op == "seek" && !b.HasAt) { err = "seek needs \"at\" (seconds)"; break; }
                err = await engine.PlayAsync(new PlayCommand(op, b.Url, b.At, b.Title)).ConfigureAwait(false);
                ctx.Log.Info("admin: " + op, new("remote", ctx.Connection.RemoteAddress), new("error", err));
                break;
            case "kick":
                err = !b.HasId ? "kick needs \"id\""
                    : engine.Room.Remove((int)b.Id, Clip(b.Reason, 200)) ? null : "no such viewer";
                if (err is null) ctx.Log.Info("admin: removed a viewer", new LogField("id", (long)b.Id));
                break;
            case "say":
            {
                var text = Clip(b.Text?.Trim(), 300);
                if (string.IsNullOrEmpty(text) || text.Any(char.IsControl)) { err = "say needs \"text\" (one line)"; break; }
                engine.Room.Notice(text);
                err = null;
                break;
            }
            case "room":
            {
                var o = engine.CurrentOverrides;
                if (b.Reset) o = default;
                if (b.Mode is not null)
                {
                    o = b.Mode switch
                    {
                        "live" => o with { Mode = StreamMode.Live },
                        "sync" => o with { Mode = StreamMode.Sync },
                        _ => o,
                    };
                    if (b.Mode is not ("live" or "sync")) { err = "mode is \"live\" or \"sync\""; break; }
                }
                if (b.HasDelay)
                {
                    if (b.Delay is < 100 or > 60_000) { err = "delay is 100 to 60000 ms"; break; }
                    o = o with { DelayMs = (int)b.Delay };
                }
                err = await engine.OverrideAsync(o).ConfigureAwait(false);
                break;
            }
            default:
                return await Error(ctx, 404, "no such thing").ConfigureAwait(false);
        }
        return err is null
            ? await Json(ctx, 200, w => w.WriteBoolean("ok"u8, true)).ConfigureAwait(false)
            : await Error(ctx, 409, err).ConfigureAwait(false);
    }

    private static string? Clip(string? s, int n) => s is null ? null : s.Length > n ? s[..n] : s;

    private static void WriteState(Utf8JsonWriter w, Engine engine)
    {
        var s = engine.Settings;
        var o = engine.CurrentOverrides;
        double now = Clock.NowMs;
        var (live, _, _) = engine.Room.LiveState();
        w.WriteString("version"u8, typeof(Engine).Assembly.GetName().Version?.ToString() ?? "");
        w.WriteNumber("uptime"u8, Math.Round((DateTimeOffset.UtcNow - engine.StartedAt).TotalSeconds));
        w.WriteBoolean("live"u8, live);
        w.WriteString("source"u8, engine.Source);
        if (engine.PublisherRemote is { } pub) w.WriteString("publisher"u8, pub); else w.WriteNull("publisher"u8);
        if (engine.Uplink is { } up)
        {
            w.WriteStartObject("uplink"u8);
            w.WriteString("url"u8, up.Url);
            w.WriteBoolean("connected"u8, up.Connected);
            w.WriteEndObject();
        }
        else w.WriteNull("uplink"u8);

        w.WriteStartObject("room"u8);
        w.WriteString("mode"u8, s.Mode == StreamMode.Sync ? "sync" : "live");
        w.WriteNumber("delay"u8, s.DelayMs);
        w.WriteNumber("maxDelay"u8, s.MaxDelayMs);
        w.WriteNumber("maxViewers"u8, s.MaxViewers);
        w.WriteBoolean("password"u8, s.Password is not null);
        w.WriteBoolean("overridden"u8, o.Any);
        w.WriteBoolean("adapt"u8, s.Adapt.Enabled);
        w.WriteBoolean("hls"u8, s.Hls.Enabled);
        w.WriteEndObject();

        w.WriteStartObject("player"u8);
        engine.Player.Write(w);
        w.WriteEndObject();

        w.WriteStartArray("streams"u8);
        foreach (var l in engine.Room.RenditionLabels()) w.WriteStringValue(l);
        w.WriteEndArray();

        w.WriteStartArray("viewers"u8);
        foreach (var v in engine.Room.Viewers())
        {
            w.WriteStartObject();
            w.WriteNumber("id"u8, v.Id);
            w.WriteString("nick"u8, v.Nick);
            w.WriteString("remote"u8, v.Remote);
            w.WriteNumber("for"u8, Math.Round((now - v.JoinedAt) / 1000));
            w.WriteString("stream"u8, v.Stream);
            w.WriteNumber("sent"u8, v.Sent);
            w.WriteNumber("dropped"u8, v.Dropped);
            if (double.IsFinite(v.AheadMs)) w.WriteNumber("ahead"u8, Math.Round(v.AheadMs)); else w.WriteNull("ahead"u8);
            w.WriteNumber("gaps"u8, v.AudioGaps);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// <summary>The request body, or null if it's too big.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.ContentLength > MaxBody) return null;
        if (!req.HasBody) return [];
        var buf = new byte[MaxBody + 1];
        int n = 0;
        while (n < buf.Length)
        {
            int r = await req.Body.ReadAsync(buf.AsMemory(n), ctx.Aborted).ConfigureAwait(false);
            if (r == 0) break;
            n += r;
        }
        return n > MaxBody ? null : buf[..n];
    }

    private static bool TryParse(ReadOnlySpan<byte> json, out Body b)
    {
        b = default;
        try
        {
            var r = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 4 });
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return false;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.EndObject) return true;
                if (r.TokenType != JsonTokenType.PropertyName) return false;
                var name = r.ValueSpan;
                if (!r.Read()) return false;
                if (r.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) { r.Skip(); continue; }
                string? str = r.TokenType == JsonTokenType.String ? r.GetString() : null;
                bool num = r.TokenType == JsonTokenType.Number && r.TryGetDouble(out _) && double.IsFinite(r.GetDouble());
                double d = num ? r.GetDouble() : 0;
                // A number may come as a string from a form ("90"): accept that too.
                if (!num && str is not null && double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var ds) && double.IsFinite(ds))
                {
                    num = true;
                    d = ds;
                }
                if (name.SequenceEqual("password"u8)) b.Password = str;
                else if (name.SequenceEqual("url"u8)) b.Url = str;
                else if (name.SequenceEqual("title"u8)) b.Title = str;
                else if (name.SequenceEqual("text"u8)) b.Text = str;
                else if (name.SequenceEqual("reason"u8)) b.Reason = str;
                else if (name.SequenceEqual("mode"u8)) b.Mode = str;
                else if (name.SequenceEqual("at"u8)) { b.At = d; b.HasAt = num; }
                else if (name.SequenceEqual("id"u8)) { b.Id = d; b.HasId = num; }
                else if (name.SequenceEqual("delay"u8)) { b.Delay = d; b.HasDelay = num; }
                else if (name.SequenceEqual("reset"u8)) b.Reset = r.TokenType == JsonTokenType.True;
            }
            return false;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static ValueTask<HandlerResult> Error(HttpContext ctx, int status, string message) =>
        Json(ctx, status, w => w.WriteString("error"u8, message));

    private static async ValueTask<HandlerResult> Json(HttpContext ctx, int status, Action<Utf8JsonWriter> body)
    {
        var buf = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        ctx.Response.Status = status;
        ctx.Response.Headers.Set("Content-Type", "application/json; charset=utf-8");
        ctx.Response.ContentLength = buf.WrittenCount;
        if (!ctx.Request.IsHead) await ctx.Response.WriteAsync(buf.WrittenMemory).ConfigureAwait(false);
        return HandlerResult.Done;
    }
}
