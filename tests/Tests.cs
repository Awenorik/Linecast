using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Web;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Linecast
{
    internal static class Tests
    {
        private static int count;
        internal static void Check(bool success, string title)
        {
            if (!success) throw new Exception("Test failed: " + title);
            count++;
            Console.WriteLine("OK  " + title);
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                TestData();
                Loopback().GetAwaiter().GetResult();
                Services().GetAwaiter().GetResult();
                PersonalMode().GetAwaiter().GetResult();
                AllLinesMode().GetAwaiter().GetResult();
                Local().GetAwaiter().GetResult();
                FakeDiscord().GetAwaiter().GetResult();
                ArtworkTests.Run().GetAwaiter().GetResult();
                CoverAmbiguityTests.Run();
                Interface();
                Console.WriteLine("Passed {0} checks", count);
                return 0;
            }
            catch (Exception ex) { Console.WriteLine(ex.ToString()); return 1; }
        }

        private static async Task Loopback()
        {
            using (var deadline = new CancellationTokenSource(6000))
            using (var browser = new HttpClient(new HttpClientHandler { UseProxy = false }))
            {
                string state = null;
                var code = Login.GetCode("dummy", Login.RandomCode(), deadline.Token,
                    url => state = HttpUtility.ParseQueryString(new Uri(url).Query)["state"]);
                var denied = await browser.GetAsync(Login.Callback + "?state=wrong&code=malformed");
                Check((int)denied.StatusCode == 400 && !code.IsCompleted, "wrong state leaves listener ready");
                var accepted = await browser.GetAsync(Login.Callback + "?state=" + state + "&code=testonly");
                Check(accepted.IsSuccessStatusCode && await code == "testonly", "OAuth loopback redirect");
            }
        }

        private const string Playing = @"{""item"":{""id"":""aaaaaaaaaaaaaaaaaaaaaa"",""type"":""track"",""name"":""Сигнал"",""album"":{""name"":""Тест""},""artists"":[{""name"":""Исполнитель""}],""duration_ms"":145100},""currently_playing_type"":""track"",""is_playing"":true,""progress_ms"":12345}";
        private static void TestData()
        {
            var song = Track.FromApi(Playing, 100);
            Check(song.Title == "Сигнал" && song.Artist == "Исполнитель" && song.At(1100) == 13345, "Web API track and interpolation");
            Check(song.At(150000) == 145100 && song.Link.EndsWith(song.Id), "track boundary and link");
            song.Playing = false;
            Check(song.At(15000) == 12345, "pause");
            Check(Track.FromApi(Playing.Replace("track", "episode"), 0) == null &&
                Track.FromApi(@"{""item"":null}", 0) == null, "skip non-music playback");
            var lrc = new Lyrics("test", "[ar:test]\n[00:02.07][00:12.07]Один\n[00:04.2]Два\n[00:09.055]\n[00:20,01]<00:20.01>Три\n[offset:+70]");
            Check(lrc.At(1999) == null && lrc.At(2000) == "Один" && lrc.At(4130) == "Два", "LRC offset, precision, boundaries");
            Check(lrc.At(9000) == null && lrc.At(12000) == "Один" && lrc.At(19940) == "Три" && lrc.At(5000) == "Два", "silence, multiple stamps, enhanced LRC and seek back");
            Check(!new Lyrics("test", "plain lyrics").Available, "reject unsynced text");
            Check(DesktopPlayer.IsSpotify("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify")
                && DesktopPlayer.IsSpotify("Spotify.exe") && !DesktopPlayer.IsSpotify("Chrome.exe"), "local session filter");
            string clipped = Activity.Field(new String('Я', 62) + "🎶🎶🎶");
            Check(Encoding.UTF8.GetByteCount(clipped) <= 128 && !clipped.Contains("�") && clipped.EndsWith("…"), "Discord UTF-8 field length");
            Check(Login.ParseCallback("GET /callback?code=ok&state=s HTTP/1.1", "s") == "ok" &&
                Login.ParseCallback("GET /callback?code=ok&state=z HTTP/1.1", "s") == null &&
                Login.ParseCallback("GET /callback?error=access_denied&state=s HTTP/1.1", "s") == "", "OAuth callback state and refusal");
            string url = Login.AuthorizeUrl("client", "state", Login.RandomCode());
            Check(url.Contains("code_challenge_method=S256") && url.Contains("user-read-currently-playing") &&
                !url.Contains("client_secret") && url.Contains(Uri.EscapeDataString(Login.Callback)), "PKCE request");
            var settings = new Preferences { ClientId = "test" };
            settings.SetRefresh("dummy-test-token");
            Check(!settings.ProtectedRefresh.Contains("dummy-test-token") && settings.Refresh() == "dummy-test-token", "DPAPI token protection");
            settings.SetRefresh(null);
            Check(settings.Refresh() == null, "local sign out");
        }

        internal sealed class MockHttp : HttpMessageHandler
        {
            public readonly Queue<HttpResponseMessage> Responses = new Queue<HttpResponseMessage>();
            public readonly List<string> Calls = new List<string>();
            public void Add(int code, string content)
            {
                Responses.Enqueue(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(content) });
            }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            {
                Calls.Add(req.RequestUri.AbsoluteUri + " " + req.Headers.Authorization + " " +
                    (req.Content == null ? "" : await req.Content.ReadAsStringAsync()));
                return Responses.Dequeue();
            }
        }

        private sealed class ProfileStub : HttpMessageHandler
        {
            public byte[] Status = { 90, 13, 10, 5, 10, 3, 100, 110, 100, 18, 4, 10, 2, 79, 75 };
            public int Writes, Reads, Error;
            public bool Conflict, SlowDown, MalformedRateLimit;
            public string Failure;
            public byte[] Data { get { return new byte[] { 10, 2, 24, 42, 42, 0 }.Concat(Status).ToArray(); } }
            public string Text { get { return StatusSnapshot.Text(new StatusSnapshot(Data).Custom); } }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            {
                if (req.RequestUri.AbsoluteUri != "https://discord.com/api/v10/users/@me/settings-proto/1" ||
                    req.Headers.Authorization.ToString() != "dummy.test") Failure = "destination or auth";
                if (req.Method == HttpMethod.Get) Reads++;
                else if (req.Method.Method == "PATCH")
                {
                    Writes++;
                    var fields = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(await req.Content.ReadAsStringAsync());
                    var changed = Convert.FromBase64String((string)fields["settings"]);
                    if ((int)fields["required_data_version"] != 42 || changed[0] != 90 ||
                        changed[1] != changed.Length - 2 || !changed.Skip(2).Take(7).SequenceEqual(Status.Skip(2).Take(7)))
                        Failure = "lost settings or version";
                    if (!Conflict && Error == 0) Status = changed;
                }
                else Failure = "wrong method";
                var response = new HttpResponseMessage((HttpStatusCode)(Error == 0 ? 200 : Error)) {
                    Content = new StringContent(new JavaScriptSerializer().Serialize(new {
                        settings = Convert.ToBase64String(Data), out_of_date = Conflict, retry_after = 55
                    }))
                };
                if (Error == 429 && MalformedRateLimit)
                    response.Content = new StringContent("not JSON");
                if (SlowDown && req.Method.Method == "PATCH")
                {
                    response.Headers.Add("X-RateLimit-Remaining", "0");
                    response.Headers.Add("X-RateLimit-Reset-After", "17.5");
                }
                return response;
            }
        }

        private static async Task AllLinesMode()
        {
            long now = 0;
            var stub = new ProfileStub { SlowDown = true };
            Func<PersonalStatus> create = () => new PersonalStatus("dummy.test", new HttpClient(stub), () => now);
            var session = create();
            var song = new Lyrics("test", "[00:00]A\n[00:02]B\n[00:02]C\n[00:09.99]D\n[00:10]E\n[00:11]F\n[00:20]G");
            await session.UpdateAll("id", song, 0, true);
            Check(stub.Text == "A", "only the first cue is published");
            Check(song.At(2000) == "B" && song.At(2500) == "B", "preview does not concatenate simultaneous cues");
            now = 2000;
            await session.UpdateAll("id", song, (int)now, true);
            Check(stub.Writes == 1 && session.WaitSeconds == 16, "server cooldown overrides fast updates and shows countdown");
            now = 10000;
            await session.UpdateAll("id", song, (int)now, true);
            now = 17499;
            await session.UpdateAll("id", song, (int)now, true);
            Check(stub.Writes == 1 && stub.Reads == 1, "honor rate limit reset headers");
            stub.SlowDown = false;
            now = 17500;
            await session.UpdateAll("id", song, (int)now, true);
            Check(stub.Text == "F" && session.WaitSeconds == 0, "resume on current cue after cooldown, not the queued B");
            now = 19499;
            await session.UpdateAll("id", song, (int)now, true);
            Check(stub.Writes == 2 && stub.Reads == 2, "no early update after cooldown");
            now = 19500;
            await session.UpdateAll("id", song, (int)now, true);
            Check(stub.Text == "F" && stub.Writes == 2, "held current cue is not republished");
            now = 20000;
            await session.UpdateAll("id", song, (int)now, true);
            Check(stub.Text == "G" && stub.Writes == 3, "next current cue replaces F; historic cues are skipped");
            await session.Stop();

            now = 0;
            stub = new ProfileStub();
            session = create();
            await session.UpdateAll("same-time", song, 0, true);
            now = 2000;
            await session.UpdateAll("same-time", song, 2000, true);
            Check(stub.Text == "B", "first active simultaneous cue");
            now = 4000;
            await session.UpdateAll("same-time", song, 4000, true);
            Check(stub.Text == "C", "second simultaneously active cue still gets its own status");
            await session.Stop();

            now = 0;
            stub = new ProfileStub();
            session = create();
            var fast = new Lyrics("test", "[00:00]First\n[00:01.20]Second\n[00:05.50]Third\n[00:08.00]Fourth");
            await session.UpdateAll("fast", fast, 0, true);
            now = 1999;
            await session.UpdateAll("fast", fast, (int)now, true);
            Check(stub.Text == "First" && stub.Writes == 1, "fast cue held until minimum interval");
            now = 2000;
            await session.UpdateAll("fast", fast, (int)now, true);
            Check(stub.Text == "Second" && stub.Writes == 2, "next lyric sent at two seconds");
            now = 5499;
            await session.UpdateAll("fast", fast, (int)now, true);
            Check(stub.Reads == 2 && stub.Writes == 2, "no repeated writes and no early lyric during a long cue");
            now = 5500;
            await session.UpdateAll("fast", fast, (int)now, true);
            Check(stub.Text == "Third" && stub.Writes == 3, "follow lyric timestamps between timer boundaries");
            now = 8000;
            await session.UpdateAll("fast", fast, (int)now, true);
            Check(stub.Text == "Fourth" && stub.Writes == 4 && stub.Failure == null, "four separate lyric changes within eight seconds");
            await session.Stop();
            Check(stub.Text == "OK", "restore original status after fast updates");

            stub = new ProfileStub { Error = 429 };
            session = create();
            await session.UpdateAll("id", song, 0, true);
            now += 55001;
            stub.Error = 0;
            await session.UpdateAll("id", song, 55001, true);
            Check(stub.Text == "G", "429 resumes at current line instead of first line");
            now += 10001;
            await session.UpdateAll("id", song, 65002, true);
            Check(stub.Text == "G" && stub.Writes == 1, "no historic lines after delay");
            await session.Stop();

            var seq = new OrderedLyrics();
            seq.Follow("first", null, 0, true, 0);
            var first = seq.Follow("first", song, 3000, true, 3000);
            Check(first.Text == "B", "late lyric loading starts at current cue");
            var afterSeek = seq.Follow("first", song, 20000, true, 3100);
            Check(afterSeek.Text == "G", "forward seek resets pending line");
            seq.Confirm(first);
            Check(seq.Follow("first", song, 20001, true, 3101) == afterSeek, "ignore stale acknowledgement");
            Check(seq.Follow("first", song, 0, true, 3200).Text == "A", "restart and backward seek");
            var nextSong = new Lyrics("test", "[00:00]Next\n[00:10]Track");
            Check(seq.Follow("other", nextSong, 0, true, 3200).Text == "Next", "do not carry old lyrics into another song");
            Check(seq.Follow("other", nextSong, 100, false, 3300) == null &&
                seq.Follow("other", nextSong, 100, true, 5000).Text == "Next", "pause suspends pending lyrics");

            var longText = new string('Я', 127) + "🎶" + new string('Z', 142);
            var longSong = new Lyrics("test", "[00:00]" + longText + "\n[00:30]End");
            var full = new StringBuilder();
            for (int i = 0; i < 3; i++)
            {
                var part = seq.Follow("long", longSong, i * 2000, true, 6000 + i * 2000);
                Check(part.Text.Length <= 128 && !Char.IsHighSurrogate(part.Text.Last()), "safe ordered chunk " + i);
                full.Append(part.Text);
                seq.Confirm(part);
            }
            Check(full.ToString() == longText, "all long-line text survives splitting");
            Check(seq.Follow("long", longSong, 30000, true, 36000).Text == "End", "following line never joins last fragment");
            // Reproduce a live session at 1:45: the old pending cue must
            // be discarded even if its acknowledgement arrives late.
            var lateSong = new Lyrics("test", "[01:30]Old\n[01:40]Older\n[01:45]Current\n[01:49]Next");
            var pending = seq.Follow("late", lateSong, 90000, true, 60000);
            var active = seq.Follow("late", lateSong, 105000, true, 75000);
            Check(active.Text == "Current", "at 1:45 drop pending historic cue");
            seq.Confirm(pending);
            Check(seq.Follow("late", lateSong, 105010, true, 75010) == active, "ignore old async acknowledgement after catch-up");
            seq.Confirm(active);
            Check(seq.Follow("late", lateSong, 105020, true, 75020).Text == "Current", "retain confirmed current cue");
            Check(seq.Follow("late", lateSong, 109000, true, 79000).Text == "Next", "resume normal timing");
            var pair = new Lyrics("test", "[00:00]Первая строка\n[00:04]Вторая строка");
            var one = seq.Follow("pair", pair, 0, true, 40000);
            seq.Confirm(one);
            Check(seq.Follow("pair", pair, 3999, true, 43999).Text == "Первая строка" &&
                seq.Follow("pair", pair, 4000, true, 44000).Text == "Вторая строка", "individual lines at exact timestamps");
        }

        private static async Task PersonalMode()
        {
            long now = 0;
            var stub = new ProfileStub();
            var original = stub.Status;
            Func<PersonalStatus> create = () => new PersonalStatus("dummy.test", new HttpClient(stub), () => now);
            var session = create();
            await session.Update(null);
            Check(stub.Reads == 0, "no lookup without lyrics");
            await session.Update("Проверка");
            Check(stub.Text == "Проверка" && stub.Failure == null && stub.Writes == 1, "personal custom status payload preserves DND and data version");
            Check(StatusSnapshot.Expiry(new StatusSnapshot(stub.Data).Custom) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                "temporary personal status");
            now = 29999;
            await session.Update("Пропустить");
            Check(stub.Writes == 1 && stub.Reads == 1, "personal status pacing");
            now = 30000;
            await session.Update("Новая строка");
            Check(stub.Text == "Новая строка" && stub.Writes == 2, "latest personal status");
            await session.Update(null);
            Check(original.SequenceEqual(stub.Status), "restore prior text on pause");
            now += 31000;
            await session.Update("Снова");
            await session.Stop();
            Check(original.SequenceEqual(stub.Status) && stub.Failure == null, "restore on stop");
            stub = new ProfileStub();
            session = create();
            await session.Update("Line");
            stub.Status = original;
            now += 31000;
            await session.Update("Do not overwrite");
            await session.Stop();
            Check(stub.Writes == 1 && stub.Text == "OK", "manual edits take priority");
            stub = new ProfileStub { Error = 429 };
            session = create();
            await session.Update("test");
            now += 54000;
            await session.Update("retry");
            Check(stub.Reads == 1 && stub.Writes == 0, "personal status respects 429");
            stub.Error = 401;
            now += 2000;
            await session.Update("retry");
            now += 60000;
            await session.Update("stop");
            Check(stub.Reads == 2 && stub.Writes == 0, "invalid authorization stops attempts");
            await session.Stop();
            stub = new ProfileStub { Conflict = true };
            session = create();
            await session.Update("test");
            Check(session.Published == null && stub.Text == "OK", "concurrent edit is not treated as published");
            await session.Stop();
            stub = new ProfileStub { Status = new byte[] { 90, 0 } };
            session = create();
            await session.Update("test");
            await session.Stop();
            Check(stub.Text == null && stub.Status.Length == 2, "restore absent status");
            Check(PersonalStatus.Normalize(new string('x',126) + "🎶🎶").Length == 127, "personal status unicode limit");

            // A long cooldown can outlast the status TTL. An expired and absent
            // status is not a manual override; honour the wait and resume.
            now = 0;
            long wall = 1700000000000L;
            stub = new ProfileStub();
            session = new PersonalStatus("dummy.test", new HttpClient(stub), () => now, () => wall + now);
            await session.Update("One");
            now = 30000;
            stub.Error = 429;
            await session.Update("Two");
            now = 54999;
            await session.Update("Two");
            Check(stub.Reads == 2 && stub.Writes == 1, "cooldown: no early retry");
            now = 95000;
            stub.Error = 0;
            stub.Status = new StatusSnapshot(stub.Data).Patch(null);
            await session.Update("Two");
            Check(stub.Text == "Two" && stub.Writes == 2, "resume after our status expired during cooldown");
            await session.Stop();
            Check(stub.Text == "OK", "restore original after expiry recovery");

            now = 0;
            stub = new ProfileStub();
            session = new PersonalStatus("dummy.test", new HttpClient(stub), () => now, () => wall + now);
            await session.Update("One");
            stub.Status = new StatusSnapshot(stub.Data).Patch(null);
            now = 30000;
            await session.Update("Two");
            Check(stub.Text == null && stub.Writes == 1, "early manual clear stops automation");
            await session.Stop();

            now = 0;
            stub = new ProfileStub { Error = 429, MalformedRateLimit = true };
            session = create();
            await session.Update("One");
            now = 29999;
            await session.Update("One");
            Check(stub.Reads == 1, "malformed rate limit still respects fallback cooldown");
            now = 30000;
            stub.Error = 0;
            await session.Update("One");
            Check(stub.Text == "One", "malformed rate limit reply does not permanently disable updates");
            await session.Stop();
        }

        private static async Task Services()
        {
            var fake = new MockHttp();
            var http = new HttpClient(fake);
            string stored = null;
            var api = new Spotify(http, "id", "old", value => stored = value);
            fake.Add(200, @"{""access_token"":""one"",""refresh_token"":""new"",""expires_in"":3600}");
            fake.Add(401, "");
            fake.Add(200, @"{""access_token"":""two"",""expires_in"":3600}");
            fake.Add(200, Playing);
            var ct = CancellationToken.None;
            var song = await api.ReadAsync(ct);
            Check(song.Artist == "Исполнитель" && stored == "new" && fake.Calls[2].Contains("refresh_token=new") &&
                fake.Calls[3].Contains("Bearer two"), "OAuth refresh rotation and 401 retry");
            fake.Add(204, "");
            Check(await api.ReadAsync(ct) == null, "Spotify idle 204");
            fake.Add(429, "");
            fake.Responses.Peek().Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(53));
            try { await api.ReadAsync(ct); throw new Exception("expected 429"); }
            catch (UserNotice notice) { Check(notice.WaitSeconds == 53, "Spotify Retry-After"); }
            var lib = new LyricLibrary(http);
            Check(!(await lib.Find(song, true, ct)).Available, "offline lyrics mode");
            Check(!(await lib.Find(song, false, ct)).Available && fake.Calls.Count == 6, "account playback never contacts lyrics service");
            File.WriteAllText("build/" + song.Id + ".lrc", "[ar:local artist]\n[ti:local track]\n[00:00.01]локальный текст");
            var file = await lib.Find(song, false, ct, "build");
            var local = Activity.Create(song, file.At(200), 200, file.Caption);
            Check(local.Details == "локальный текст" && local.State == "local track — local artist" &&
                Activity.Create(song, null, 0, null) == null, "automatic local LRC matching and account activity");
            song.FromAccount = false;
            fake.Add(404, "");
            fake.Add(200, @"[{""trackName"":""Сигнал"",""artistName"":""Исполнитель"",""duration"":200,""syncedLyrics"":""[00:01]wrong""},{""trackName"":""Сигнал"",""artistName"":""Исполнитель"",""duration"":145,""syncedLyrics"":""[00:01]OK""}]");
            var lines = await lib.Find(song, false, ct);
            Check(lines.At(song.Progress) == "OK" && fake.Calls[6].Contains("duration=145") && !fake.Calls[7].Contains("Bearer"), "lyrics exact lookup and duration-matched fallback, no OAuth leak");
            Check(lines == await lib.Find(song, false, ct), "cache hit");
            lib.Add(song, new Lyrics("local", "[00:00.01]файл"));
            Check((await lib.Find(song, false, ct)).At(200) == "файл", "local file priority");
        }

        private static async Task Local()
        {
            using (var timeout = new CancellationTokenSource(5000))
            {
                try
                {
                    await new DesktopPlayer().ReadAsync(timeout.Token);
                    Check(true, "Windows Media session API available");
                }
                catch (UnauthorizedAccessException) { Console.WriteLine("SKIP Windows media: permission denied"); }
            }
        }

        private static async Task FakeDiscord()
        {
            string prefix = "linecast-test-" + Guid.NewGuid().ToString("N") + "-";
            using (var server = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                var ready = server.WaitForConnectionAsync();
                var rpc = new Discord("123456789012345678", prefix);
                var song = Track.FromApi(Playing, 0);
                rpc.Desired = Activity.Create(song, "Проверка", 12000, "Тест");
                Check(await Task.WhenAny(ready, Task.Delay(3500)) == ready, "test IPC connection");
                var hello = await Read(server);
                Check(hello.Op == 0 && hello.Body.Contains("123456789012345678"), "Discord handshake");
                await Packet.Send(server, 3, "{}");
                Check((await Read(server)).Op == 4, "Discord ping response");
                await Packet.Send(server, 1, @"{""evt"":""READY""}");
                var json = new JavaScriptSerializer();
                var set = await Read(server);
                Check(set.Op == 1 && set.Body.Contains("SET_ACTIVITY") && set.Body.Contains("Проверка") &&
                    set.Body.Contains(@"""type"":2") && set.Body.Contains(@"""status_display_type"":2"), "Listening activity with lyrics in status");
                string nonce = (string)json.Deserialize<Dictionary<string,object>>(set.Body)["nonce"];
                await Packet.Send(server, 1, json.Serialize(new { nonce = nonce, cmd = "SET_ACTIVITY" }));
                for (int i = 0; i < 80 && rpc.Confirmed == null; i++) await Task.Delay(25);
                Check(rpc.Confirmed != null && rpc.Confirmed.Details == "Проверка", "confirmed activity");
                rpc.Desired = Activity.Create(song, "Старая", 14000, "Тест");
                await Task.Delay(320);
                rpc.Desired = Activity.Create(song, "Новая", 16000, "Тест");
                var latest = await Read(server, 5500);
                Check(latest.Body.Contains("Новая") && !latest.Body.Contains("Старая"), "coalesce rapid updates");
                nonce = (string)json.Deserialize<Dictionary<string,object>>(latest.Body)["nonce"];
                await Packet.Send(server, 1, json.Serialize(new { nonce = nonce, cmd = "SET_ACTIVITY" }));
                rpc.Desired = null;
                var clear = await Read(server);
                Check(clear.Body.Contains(@"""activity"":null"), "clear on pause");
                await rpc.Stop();
            }
        }

        internal static async Task<Packet> Read(Stream stream, int timeout = 3300)
        {
            var read = Packet.Read(stream);
            if (await Task.WhenAny(read, Task.Delay(timeout)) != read) throw new Exception("test IPC timed out");
            return await read;
        }

        private static void Interface()
        {
            var app = new Application();
            string copied = null;
            var controller = new Controller(new Preferences { DiscordId = "222222222222222222" }, s => copied = s);
            var window = controller.View;
            var share = (RadioButton)window.FindName("ShareDiscord");
            var copy = (Button)window.FindName("CopyLine");
            Check(controller.DiscordApplicationId == "" && share.IsChecked == false && !copy.IsEnabled,
                "personal mode defaults to no IPC even with legacy ID");
            Render(window, "home");
            controller.ToggleDemo();
            Render(window, "demo");
            Check(((TextBlock)window.FindName("Current")).Text == "Город зажигает фонари", "offline demo");
            Check(copy.IsEnabled && copied == null, "clipboard untouched until user requests copy");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(copied == "Город зажигает фонари" && controller.DiscordApplicationId == "", "copy current lyric without RPC");
            controller.ToggleDemo();
            Check(!copy.IsEnabled, "copy disabled after playback ends");
            var auto = (CheckBox)window.FindName("AutoStatus");
            var entry = (PasswordBox)window.FindName("SessionToken");
            Check(auto.IsChecked == false && entry.Password == "", "personal automation opt-in only");
            auto.IsChecked = true;
            Check(((CheckBox)window.FindName("AllLines")).IsChecked == true, "ordered mode enabled with auto status");
            Render(window, "personal");
            entry.Password = "dummy.test";
            share.IsChecked = true;
            Check(entry.Password == "" && auto.IsChecked == false, "clear session input on RPC switch");
            Check(controller.DiscordApplicationId == "222222222222222222" &&
                ((FrameworkElement)window.FindName("DiscordSetup")).Visibility == Visibility.Visible &&
                ((FrameworkElement)window.FindName("DiscordPortal")).Visibility == Visibility.Visible,
                "RPC shows saved user ID and portal link");
            var rpcId = (TextBox)window.FindName("DiscordInput");
            rpcId.Text = "";
            Check(controller.DiscordApplicationId == "", "blank RPC ID is preview only");
            rpcId.Text = " 333333333333333333 ";
            Check(controller.DiscordApplicationId == "333333333333333333", "new user-entered RPC ID is authoritative");
            Check(new Preferences().DiscordId == null, "fresh settings have no default RPC ID");
            Check(!System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("DiscordApplication.txt"),
                "no embedded application ID");
            Render(window, "rpc");
            controller.ToggleDemo();
            Render(window, "rpc-demo");
            Check(((TextBlock)window.FindName("RpcArtworkPlaceholder")).Visibility == Visibility.Collapsed, "demo has RPC artwork");
            var cover = (CheckBox)window.FindName("ShowCover");
            cover.IsChecked = false;
            cover.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(((TextBlock)window.FindName("RpcArtworkPlaceholder")).Visibility == Visibility.Visible, "cover switch hides preview");
            cover.IsChecked = true;
            cover.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            controller.ToggleDemo();
            ((RadioButton)window.FindName("PersonalMode")).IsChecked = true;
            Check(controller.DiscordApplicationId == "", "return to personal mode without IPC");
            ((RadioButton)window.FindName("CloudMode")).IsChecked = true;
            Render(window, "account");
            Check(((FrameworkElement)window.FindName("AccountSetup")).Visibility == Visibility.Visible, "account panel");
            Check(((FrameworkElement)window.FindName("SearchOnline")).Visibility == Visibility.Collapsed &&
                ((FrameworkElement)window.FindName("FolderBox")).Visibility == Visibility.Visible, "account uses local files only");
            share.IsChecked = true;
            Render(window, "account-rpc");
            Render(window, "compact", 884, 600);
            ((RadioButton)window.FindName("LocalMode")).IsChecked = true;
            Check(((FrameworkElement)window.FindName("AccountBox")).Visibility == Visibility.Collapsed, "return to desktop mode");
            app.Shutdown();
        }

        private static void Render(Window window, string name, int width = 1040, int height = 782)
        {
            var panel = (FrameworkElement)window.Content;
            var size = new Size(width, height);
            panel.Measure(size);
            panel.Arrange(new Rect(size));
            panel.UpdateLayout();
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var canvas = bg.RenderOpen()) canvas.DrawRectangle(window.Background, null, new Rect(size));
            target.Render(bg);
            target.Render(panel);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(target));
            using (var output = File.Create("build/" + name + ".png")) png.Save(output);
            Check(((FrameworkElement)window.FindName("StartButton")).ActualHeight > 30, "layout " + name);
        }
    }
}
