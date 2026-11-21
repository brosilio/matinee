using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Matinee.Hosting;
using Matinee.Media;
using static Matinee.Tests.EndToEndTests;

namespace Matinee.Tests;

/// <summary>The admin API, and playing files as the stream (here, and at home through an uplink).</summary>
internal static class AdminTests
{
    private const string AdminLocation = "location /admin/api/ { matinee_admin; }";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static async Task<(int Status, JsonElement Body)> Api(Rig rig, string op, string? json = null, string? token = null)
    {
        using var req = new HttpRequestMessage(json is null ? HttpMethod.Get : HttpMethod.Post,
            $"http://127.0.0.1:{rig.HttpPort}/admin/api/{op}");
        if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await Http.SendAsync(req);
        var body = await res.Content.ReadAsByteArrayAsync();
        return ((int)res.StatusCode, body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone());
    }

    private static async Task<string> Login(Rig rig)
    {
        var (status, body) = await Api(rig, "login", """{"password":"admin-pass-123"}""");
        T.Eq(200, status);
        return body.GetProperty("token").GetString()!;
    }

    private static async Task Ok(Rig rig, string op, string json, string token)
    {
        var (status, body) = await Api(rig, op, json, token);
        if (status != 200) throw new Exception($"{op}: {status} {body}");
    }

    private static async Task Until(Func<bool> cond, int ms = 8000, string what = "condition")
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException($"timed out waiting for {what}");
            await Task.Delay(20);
        }
    }

    private static async Task<JsonElement> UntilState(Rig rig, string token, Func<JsonElement, bool> cond, string what)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var (_, s) = await Api(rig, "state", token: token);
            if (cond(s)) return s;
            if (sw.ElapsedMilliseconds > 8000) throw new TimeoutException($"timed out waiting for {what}; last state {s}");
            await Task.Delay(50);
        }
    }

    private static string Player(JsonElement s) => s.GetProperty("player").GetProperty("state").GetString()!;

    /// <summary>A short clip with B-frames and mono 44.1 kHz audio: nothing a viewer could play as it is.</summary>
    private static string MakeClip(string dir, string name, int seconds)
    {
        string path = Path.Combine(dir, name);
        var (code, _, err) = HlsTests.Run("ffmpeg", "-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", $"testsrc2=s=320x180:r=25:d={seconds}", "-f", "lavfi", "-i", $"sine=d={seconds}",
            "-c:v", "libx264", "-preset", "ultrafast", "-bf", "2", "-c:a", "aac", "-shortest", path);
        if (code != 0) throw new Exception("making the test clip failed: " + err);
        return path;
    }

    private static string PlayConf(string root) => $$"""
        play on;
        play_root {{root}};
        play_preset ultrafast;
        play_height 180;
        play_bitrate 300k;
        """;

    public static void Register()
    {
        T.Add("play: paths stay inside play_root; URLs are http(s) only", () =>
        {
            var root = Directory.CreateTempSubdirectory("matinee-play-").FullName;
            try
            {
                File.WriteAllText(Path.Combine(root, "movie.mkv"), "");
                Directory.CreateDirectory(Path.Combine(root, "sub"));
                File.WriteAllText(Path.Combine(root, "sub", "a b.mp4"), "");
                var s = new PlaySettings { Enabled = true, Root = root };
                T.Eq("https://example.com/x.mp4?sig=1", FilePlayer.Resolve(" https://example.com/x.mp4?sig=1 ", s, out _));
                T.Eq("file:" + Path.Combine(root, "movie.mkv"), FilePlayer.Resolve("movie.mkv", s, out _));
                T.Eq("file:" + Path.Combine(root, "sub", "a b.mp4"), FilePlayer.Resolve(Path.Combine(root, "sub", "a b.mp4"), s, out _));
                T.Eq(null, FilePlayer.Resolve("../../etc/passwd", s, out var e1));
                T.True(e1.Contains("outside"));
                T.Eq(null, FilePlayer.Resolve("/etc/passwd", s, out _));
                T.Eq(null, FilePlayer.Resolve(root, s, out _));                 // the root itself isn't a file
                T.Eq(null, FilePlayer.Resolve("concat:/etc/passwd|x", s, out var e2));
                T.True(e2.Contains("http"));
                T.Eq(null, FilePlayer.Resolve("file:///etc/passwd", s, out _));
                T.Eq(null, FilePlayer.Resolve("ftp://example.com/x.mp4", s, out _));
                T.Eq(null, FilePlayer.Resolve("nope.mkv", s, out var e3));
                T.True(e3.Contains("no such file"));
                T.Eq(null, FilePlayer.Resolve("movie.mkv", s with { Root = null }, out var e4));
                T.True(e4.Contains("play_root"));
            }
            finally { Directory.Delete(root, true); }
        });

        T.Add("play: titles, durations and ffmpeg arguments", () =>
        {
            T.Eq("Night of the Living Dead", FilePlayer.TitleOf("https://archive.example/dl/Night%20of%20the%20Living%20Dead.mp4?x=1"));
            T.Eq("movie", FilePlayer.TitleOf("file:/srv/movies/movie.mkv"));
            T.Eq(5025.67, FilePlayer.ParseDuration("[info]   Duration: 01:23:45.67, start: 0.000000, bitrate: 885 kb/s"));
            T.True(double.IsNaN(FilePlayer.ParseDuration("[info]   Duration: N/A, start: 0.000000, bitrate: N/A")));
            T.Eq("1:02:03", PlayerState.Clock(3723.9));
            T.Eq("2:03", PlayerState.Clock(123));

            var s = new PlaySettings { Kbps = 4000, Height = 720 };
            var local = FilePlayer.Args("file:/m/a.mkv", 90.5, s).ToList();
            T.Eq("90.5", local[local.IndexOf("-ss") + 1]);
            T.Eq("file", local[local.IndexOf("-protocol_whitelist") + 1]);
            T.True(local.IndexOf("-ss") < local.IndexOf("-i"));          // input seeking: fast
            T.Eq("4000k", local[local.IndexOf("-b:v") + 1]);
            T.Eq("0", local[local.IndexOf("-bf") + 1]);
            var url = FilePlayer.Args("https://e.x/a.mp4", 0, s with { Encoder = AdaptEncoder.Vaapi }).ToList();
            T.False(url.Contains("-ss"));
            T.True(url.Contains("-reconnect"));
            T.Eq("http,https,tcp,tls,crypto", url[url.IndexOf("-protocol_whitelist") + 1]);
            T.Eq("h264_vaapi", url[url.IndexOf("-c:v") + 1]);
            T.True(url.IndexOf("-vaapi_device") < url.IndexOf("-i"));
        });

        T.Add("admin: login, state, say, kick, room settings", async () =>
        {
            await using var rig = await StartRawAsync("""
                password "pw";
                admin_password "admin-pass-123";
                """, AdminLocation);
            var (status, _) = await Api(rig, "login", """{"password":"wrong"}""");
            T.Eq(403, status);
            (status, _) = await Api(rig, "state");
            T.Eq(401, status);
            (status, _) = await Api(rig, "state", token: "not-a-token");
            T.Eq(401, status);
            string token = await Login(rig);

            using var alice = await Join(rig, "alice", "tok-alice-123456789");
            using var bob = await Join(rig, "bob", "tok-bob-1234567890");
            (status, var state) = await Api(rig, "state", token: token);
            T.Eq(200, status);
            T.Eq("none", state.GetProperty("source").GetString());
            T.Eq("off", Player(state));
            var viewers = state.GetProperty("viewers").EnumerateArray().ToList();
            T.Eq(2, viewers.Count);
            int bobId = viewers.First(v => v.GetProperty("nick").GetString() == "bob").GetProperty("id").GetInt32();

            await Ok(rig, "say", """{"text":"intermission: 10 minutes"}""", token);
            await NextJson(alice, "line", l => l.GetProperty("x").GetString() == "intermission: 10 minutes" && l.GetProperty("k").GetString() == "sys");

            await Ok(rig, "kick", $$"""{"id":{{bobId}},"reason":"spoilers"}""", token);
            var err = await NextJson(bob, "error");
            T.Eq("kicked", err.GetProperty("code").GetString());
            T.True(err.GetProperty("x").GetString()!.Contains("spoilers"));
            await NextJson(alice, "line", l => l.GetProperty("x").GetString() == "@bob was removed by an admin");
            (status, _) = await Api(rig, "kick", $$"""{"id":{{bobId}}}""", token);
            T.Eq(409, status);

            await Ok(rig, "room", """{"mode":"sync","delay":3000}""", token);
            T.Eq(Matinee.Room.StreamMode.Sync, rig.Engine.Settings.Mode);
            T.Eq(3000, rig.Engine.Settings.DelayMs);
            (status, _) = await Api(rig, "room", """{"delay":9000}""", token);   // over max_delay
            T.Eq(409, status);
            await Ok(rig, "room", """{"reset":true}""", token);
            T.Eq(Matinee.Room.StreamMode.Live, rig.Engine.Settings.Mode);

            (status, _) = await Api(rig, "play", """{"url":"https://example.com/a.mp4"}""", token);
            T.Eq(409, status);                                                    // play is off

            await Ok(rig, "logout", "{}", token);
            (status, _) = await Api(rig, "state", token: token);
            T.Eq(401, status);
        });

        T.Add("play: a file becomes the stream; pause, seek, resume, stop (real ffmpeg; skipped without it)", async () =>
        {
            if (!HlsTests.HaveTool("ffmpeg")) { Console.WriteLine("       (ffmpeg not found: skipped)"); return; }
            var root = Directory.CreateTempSubdirectory("matinee-play-").FullName;
            try
            {
                MakeClip(root, "clip.mp4", 20);
                await using var rig = await StartRawAsync($$"""
                    ingest_listen 127.0.0.1:0;
                    ingest_key "sekrit";
                    password "pw";
                    admin_password "admin-pass-123";
                    {{PlayConf(root)}}
                    """, AdminLocation);
                string token = await Login(rig);
                using var viewer = await Join(rig, "alice", "tok-alice-123456789");

                var (status, body) = await Api(rig, "play", """{"url":"../clip.mp4"}""", token);
                T.Eq(409, status);
                T.True(body.GetProperty("error").GetString()!.Contains("outside"));

                await Ok(rig, "play", """{"url":"clip.mp4"}""", token);
                await NextJson(viewer, "line", l => l.GetProperty("x").GetString() == "now playing: clip");
                var kinds = new List<byte>();
                while (!(kinds.Contains(3) && kinds.Contains(1) && kinds.Contains(4))) kinds.Add((await NextBinary(viewer))[0]);
                var state = await UntilState(rig, token, s => Player(s) == "playing", "playing");
                T.Eq("file", state.GetProperty("source").GetString());
                T.Eq(20.0, state.GetProperty("player").GetProperty("dur").GetDouble());

                // OBS can't take the stream from a playing file.
                bool refused = false;
                try { using var pub = await RtmpPublisher.ConnectAsync(rig.Ingest, "live", "sekrit"); }
                catch (Exception) { refused = true; }
                T.True(refused);

                await Ok(rig, "pause", "{}", token);
                T.False(rig.Engine.Room.Live);
                state = await UntilState(rig, token, s => Player(s) == "paused", "paused");
                T.True(state.GetProperty("player").GetProperty("pos").GetDouble() > 0);
                await Ok(rig, "seek", """{"at":12}""", token);
                await Ok(rig, "resume", "{}", token);
                await NextJson(viewer, "line", l => l.GetProperty("x").GetString() == "resuming clip at 0:12");
                T.True(rig.Engine.Room.Live);
                state = await UntilState(rig, token, s => Player(s) == "playing", "playing again");
                T.True(state.GetProperty("player").GetProperty("pos").GetDouble() >= 12);

                await Ok(rig, "stop", "{}", token);
                T.False(rig.Engine.Room.Live);
                T.Eq("idle", Player((await Api(rig, "state", token: token)).Body));
                using var obs = await RtmpPublisher.ConnectAsync(rig.Ingest, "live", "sekrit");   // OBS is welcome again
            }
            finally { Directory.Delete(root, true); }
        });

        T.Add("play: the end of the file ends the stream (real ffmpeg; skipped without it)", async () =>
        {
            if (!HlsTests.HaveTool("ffmpeg")) { Console.WriteLine("       (ffmpeg not found: skipped)"); return; }
            var root = Directory.CreateTempSubdirectory("matinee-play-").FullName;
            try
            {
                MakeClip(root, "short.mp4", 2);
                await using var rig = await StartRawAsync($$"""
                    password "pw";
                    admin_password "admin-pass-123";
                    {{PlayConf(root)}}
                    """, AdminLocation);
                string token = await Login(rig);
                using var viewer = await Join(rig, "alice", "tok-alice-123456789");
                await Ok(rig, "play", """{"url":"short.mp4","title":"The Short"}""", token);
                await NextJson(viewer, "line", l => l.GetProperty("x").GetString() == "finished playing The Short");
                T.False(rig.Engine.Room.Live);
                T.Eq("ended", Player(await UntilState(rig, token, s => Player(s) == "ended", "ended")));
            }
            finally { Directory.Delete(root, true); }
        });

        T.Add("play: a cloud admin plays a file at home, through the uplink (real ffmpeg; skipped without it)", async () =>
        {
            if (!HlsTests.HaveTool("ffmpeg")) { Console.WriteLine("       (ffmpeg not found: skipped)"); return; }
            var root = Directory.CreateTempSubdirectory("matinee-play-").FullName;
            try
            {
                MakeClip(root, "clip.mp4", 20);
                await using var home = await StartRawAsync($$"""
                    uplink_key "homekey";
                    {{PlayConf(root)}}
                    """, "location = /uplink { matinee_uplink; }");
                await using var cloud = await StartRawAsync($$"""
                    uplink_pull ws://127.0.0.1:{{home.HttpPort}}/uplink "homekey";
                    password "pw";
                    admin_password "admin-pass-123";
                    """, AdminLocation);
                string token = await Login(cloud);
                await UntilState(cloud, token, s => Player(s) == "idle", "home to connect");
                using var viewer = await Join(cloud, "alice", "tok-alice-123456789");

                await Ok(cloud, "play", """{"url":"clip.mp4","at":5}""", token);
                await NextJson(viewer, "line", l => l.GetProperty("x").GetString() == "now playing: clip (from 0:05)");
                var kinds = new List<byte>();
                while (!(kinds.Contains(3) && kinds.Contains(1))) kinds.Add((await NextBinary(viewer))[0]);
                var state = await UntilState(cloud, token, s => Player(s) == "playing", "home to play");
                T.Eq("home", state.GetProperty("player").GetProperty("where").GetString());
                T.Eq("uplink", state.GetProperty("source").GetString());
                T.Eq("file", state.GetProperty("player").GetProperty("source").GetString());

                // Home's refusals come back as the player's error.
                await Ok(cloud, "play", """{"url":"/etc/passwd"}""", token);
                state = await UntilState(cloud, token, s => s.GetProperty("player").GetProperty("error").ValueKind == JsonValueKind.String, "home's refusal");
                T.True(state.GetProperty("player").GetProperty("error").GetString()!.Contains("outside"));
                T.Eq("playing", Player(state));                                    // the movie carries on

                await Ok(cloud, "pause", "{}", token);
                await NextJson(viewer, "line", l => l.GetProperty("x").GetString()!.StartsWith("paused at 0:0", StringComparison.Ordinal));
                await Until(() => !cloud.Engine.Room.Live, what: "the cloud to follow the pause");
                await Ok(cloud, "stop", "{}", token);
                await UntilState(cloud, token, s => Player(s) == "idle", "home to stop");
            }
            finally { Directory.Delete(root, true); }
        });
    }
}
