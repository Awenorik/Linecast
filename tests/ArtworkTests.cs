using System;
using System.IO.Pipes;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;
using Fields = System.Collections.Generic.Dictionary<string, object>;

namespace Linecast
{
    internal static class ArtworkTests
    {
        private const string SpotifyImage = "https://i.scdn.co/image/ab67616d0000b2730123456789abcdef01234567";
        private const string DesktopImage = "https://cdn-images.dzcdn.net/images/cover/0123456789abcdef0123456789abcdef/500x500-000000-80-0-0.jpg";
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        private static Track Account(params string[] urls)
        {
            return Track.FromApi(Json.Serialize(new {
                item = new {
                    type = "track", id = "aaaaaaaaaaaaaaaaaaaaaa", name = "Сигнал", duration_ms = 180000,
                    artists = new[] { new { name = "Маяк" } },
                    album = new { name = "Орбита", images = Array.ConvertAll(urls, url => new { url }) }
                },
                currently_playing_type = "track", progress_ms = 5000, is_playing = true
            }), 0);
        }

        private static object Result(int seconds, string image, string title = "Сигнал",
            string artist = "Маяк", string album = "Орбита")
        {
            return new { title, artist = new { name = artist }, duration = seconds, album = new { title = album, cover_big = image } };
        }

        public static async Task Run()
        {
            var other = SpotifyImage.Replace("ab67616d", "ab67616e");
            var song = Account("file:///C:/test.png", SpotifyImage, other);
            Tests.Check(song.CoverUrl == SpotifyImage, "first valid Spotify album image");
            Tests.Check(!CoverArt.IsAllowed("file:///C:/test.png") &&
                !CoverArt.IsAllowed(SpotifyImage.Replace("https://", "http://")) &&
                !CoverArt.IsAllowed(SpotifyImage.Replace("i.scdn.co", "i.scdn.co.example.org")) &&
                !CoverArt.IsAllowed(DesktopImage.Replace("cdn-images.dzcdn.net", "localhost")),
                "cover URLs reject file, HTTP, lookalike domains and loopback");

            var fake = new Tests.MockHttp();
            using (var http = new HttpClient(fake))
            {
                var ct = CancellationToken.None;
                Tests.Check(await CoverArt.ResolveAsync(song, http, ct) == SpotifyImage &&
                    await CoverArt.ResolveAsync(Account(DesktopImage), http, ct) == null &&
                    await CoverArt.ResolveAsync(Account(), http, ct) == null && fake.Calls.Count == 0,
                    "account playback never falls back to another catalogue");

                var desktop = new Track { Title = song.Title, Artist = song.Artist, Album = song.Album, Duration = song.Duration };
                var wrong = DesktopImage.Replace("01234567", "12345678");
                var mismatches = new[] {
                    Result(180, wrong, artist: "Другой"), Result(180, wrong, title: "Сигнал Live"),
                    Result(180, wrong, album: "Сборник"), Result(195, wrong),
                    Result(180, "https://example.org/cover.jpg")
                };
                Tests.Check(CoverArt.Select(desktop, Json.Serialize(new { data = mismatches })) == null,
                    "skip wrong artist, version, album, duration and unknown image host");
                fake.Add(200, Json.Serialize(new { data = new[] {
                    Result(182, wrong), Result(180, DesktopImage, title: "СИГНАЛ")
                }}));
                Tests.Check(await CoverArt.ResolveAsync(desktop, http, ct) == DesktopImage &&
                    await CoverArt.ResolveAsync(desktop, http, ct) == DesktopImage && fake.Calls.Count == 1,
                    "closest matching desktop cover is cached");
                string query = HttpUtility.UrlDecode(fake.Calls[0]);
                Tests.Check(query.StartsWith("https://api.deezer.com/") && query.Contains(song.Title) &&
                    query.Contains(song.Artist) && !query.Contains(song.Album) && !query.Contains("Bearer"),
                    "desktop lookup sends only public title and artist metadata");
                desktop.Title = "Другой трек";
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "mock");
                Tests.Check(await CoverArt.ResolveAsync(desktop, http, ct) == null && fake.Calls.Count == 1,
                    "an authenticated client cannot be reused for third-party cover lookup");
                http.DefaultRequestHeaders.Authorization = null;
                try
                {
                    await CoverArt.ResolveAsync(desktop, http, new CancellationToken(true));
                    throw new Exception("Stale artwork lookup was not cancelled.");
                }
                catch (OperationCanceledException) { Tests.Check(fake.Calls.Count == 1, "cancelled track skips lookup"); }
                fake.Add(200, "bad JSON");
                Tests.Check(await CoverArt.ResolveAsync(desktop, http, ct) == null && fake.Calls.Count == 2,
                    "invalid catalogue response leaves the activity without a cover");
            }

            var art = Activity.Create(song, null, 5000, null, SpotifyImage);
            Tests.Check(art != null && art.Details == song.Title && art.State == song.Artist,
                "account artwork works before lyrics are available");
            var lyric = Activity.Create(song, "Проверка", 5000, "Тест", SpotifyImage);
            Tests.Check(!lyric.SameAs(Activity.Create(song, "Проверка", 5000, "Тест", other)),
                "new cover changes RPC activity even when the line stays the same");
            var invalid = Activity.Create(song, "Проверка", 5000, "Тест", "file:///C:/test.png");
            Tests.Check(!Json.Deserialize<Fields>(Json.Serialize(invalid.Payload())).ContainsKey("assets"),
                "RPC never publishes a local image path");
            await PreviewImage();
            await RejectedImage(song, lyric);
        }

        private static HttpResponseMessage ImageResponse(byte[] bytes, int code = 200, string type = "image/png")
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return new HttpResponseMessage((System.Net.HttpStatusCode)code) { Content = content };
        }

        private static async Task PreviewImage()
        {
            // A 1x1 PNG is enough to exercise the WPF decoder and preview scaling.
            byte[] png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            var fake = new Tests.MockHttp();
            using (var http = new HttpClient(fake) { MaxResponseContentBufferSize = 2 * 1024 * 1024 })
            {
                var ct = CancellationToken.None;
                Tests.Check(await CoverImageLoader.LoadAsync("https://example.org/art.png", http, ct) == null &&
                    fake.Calls.Count == 0, "preview skips untrusted URLs before sending a request");
                fake.Responses.Enqueue(ImageResponse(png));
                var bitmap = await CoverImageLoader.LoadAsync(SpotifyImage, http, ct);
                Tests.Check(bitmap != null && bitmap.PixelWidth == 320 && bitmap.IsFrozen,
                    "decoded preview is resized and frozen after closing the response");
                fake.Responses.Enqueue(ImageResponse(png, 404));
                Tests.Check(await CoverImageLoader.LoadAsync(SpotifyImage, http, ct) == null,
                    "preview ignores HTTP errors even with a valid image body");
                fake.Responses.Enqueue(ImageResponse(png, type: "text/plain"));
                Tests.Check(await CoverImageLoader.LoadAsync(SpotifyImage, http, ct) == null,
                    "preview rejects a non-image content type");
                fake.Responses.Enqueue(ImageResponse(new byte[] { 1, 2, 3 }));
                Tests.Check(await CoverImageLoader.LoadAsync(DesktopImage, http, ct) == null,
                    "corrupt image bytes do not break preview");
                fake.Responses.Enqueue(ImageResponse(png));
                try
                {
                    await CoverImageLoader.LoadAsync(DesktopImage, http, new CancellationToken(true));
                    throw new Exception("Stale preview request was not cancelled.");
                }
                catch (OperationCanceledException) { Tests.Check(true, "preview propagates track cancellation"); }
            }
        }

        private static async Task RejectedImage(Track song, Activity lyric)
        {
            string prefix = "linecast-art-test-" + Guid.NewGuid().ToString("N") + "-";
            using (var server = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                const string appId = "222222222222222222";
                var ready = server.WaitForConnectionAsync();
                var rpc = new Discord(appId, prefix) { Desired = lyric };
                if (await Task.WhenAny(ready, Task.Delay(3500)) != ready)
                    throw new TimeoutException("Test artwork pipe connection timed out.");
                await ready;
                var hello = await Tests.Read(server);
                Tests.Check(hello.Op == 0 && (string)Json.Deserialize<Fields>(hello.Body)["client_id"] == appId,
                    "handshake uses selected application ID");
                await Packet.Send(server, 1, @"{""evt"":""READY""}");
                var request = Json.Deserialize<Fields>((await Tests.Read(server)).Body);
                var activity = (Fields)((Fields)request["args"])["activity"];
                var assets = (Fields)activity["assets"];
                Tests.Check((string)request["cmd"] == "SET_ACTIVITY" &&
                    (string)assets["large_image"] == SpotifyImage && (string)assets["large_text"] == song.Album &&
                    (string)assets["large_url"] == song.Link && (string)activity["state_url"] == song.Link,
                    "RPC sends album artwork and Spotify track links");
                await Packet.Send(server, 1, Json.Serialize(new {
                    cmd = "SET_ACTIVITY", evt = "ERROR", nonce = request["nonce"], data = new { code = 4000 }
                }));
                var retry = Json.Deserialize<Fields>((await Tests.Read(server, 6000)).Body);
                var plain = (Fields)((Fields)retry["args"])["activity"];
                Tests.Check((string)retry["nonce"] != (string)request["nonce"] && !plain.ContainsKey("assets") &&
                    (string)plain["details"] == lyric.Details && (string)plain["state"] == lyric.State &&
                    rpc.Confirmed == null, "rejected cover retries text without falsely acknowledging the image");
                await Packet.Send(server, 1, Json.Serialize(new { cmd = "SET_ACTIVITY", nonce = retry["nonce"] }));
                for (int i = 0; i < 80 && rpc.Confirmed == null; i++) await Task.Delay(25);
                Tests.Check(rpc.Confirmed != null && rpc.Confirmed.CoverUrl == null && rpc.Confirmed.Details == lyric.Details,
                    "confirmed preview reflects text-only fallback");
                await rpc.Stop();
            }
        }
    }
}
