using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;

namespace Linecast
{
    internal sealed class Preferences
    {
        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Linecast");
        private static readonly string FileName = Path.Combine(Folder, "preferences.json");
        public string DiscordId { get; set; }
        public bool PublishActivity { get; set; }
        public bool HideCover { get; set; }
        public string ClientId { get; set; }
        public string ProtectedRefresh { get; set; }
        public bool UseAccount { get; set; }
        public int Offset { get; set; }
        public bool LocalOnly { get; set; }
        public string LyricsFolder { get; set; }

        public static Preferences Load()
        {
            if (!File.Exists(FileName)) return new Preferences();
            return new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(FileName)) ?? new Preferences();
        }

        public void Save()
        {
            Directory.CreateDirectory(Folder);
            var temp = FileName + ".tmp";
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this));
            if (File.Exists(FileName)) File.Replace(temp, FileName, null);
            else File.Move(temp, FileName);
        }

        public string Refresh()
        {
            if (String.IsNullOrEmpty(ProtectedRefresh)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedRefresh),
                Encoding.UTF8.GetBytes(ClientId), DataProtectionScope.CurrentUser));
        }

        public void SetRefresh(string value)
        {
            ProtectedRefresh = String.IsNullOrEmpty(value) ? null : Convert.ToBase64String(
                ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(ClientId),
                    DataProtectionScope.CurrentUser));
        }
    }

    internal static class Network
    {
        public static HttpClient NewClient()
        {
            var client = new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });
            client.Timeout = TimeSpan.FromSeconds(12);
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Linecast/0.0.3 (Windows; personal desktop client)");
            return client;
        }

        public static int RetrySeconds(HttpResponseMessage response)
        {
            var retry = response.Headers.RetryAfter;
            if (retry == null) return 30;
            double seconds = retry.Delta.HasValue ? retry.Delta.Value.TotalSeconds :
                retry.Date.HasValue ? (retry.Date.Value - DateTimeOffset.UtcNow).TotalSeconds : 30;
            return (int)Math.Min(86400, Math.Max(1, Math.Ceiling(seconds)));
        }

        public static void Open(string url)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
    }

    internal static class Login
    {
        private const int Port = 43821;
        public const string Callback = "http://127.0.0.1:43821/callback";

        private static string Url64(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
        }

        public static string RandomCode()
        {
            var bytes = new byte[48];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Url64(bytes);
        }

        public static string AuthorizeUrl(string client, string state, string verifier)
        {
            string challenge;
            using (var sha = SHA256.Create()) challenge = Url64(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            return "https://accounts.spotify.com/authorize?response_type=code&client_id=" +
                Uri.EscapeDataString(client) + "&redirect_uri=" + Uri.EscapeDataString(Callback) +
                "&scope=user-read-currently-playing&state=" + state +
                "&code_challenge_method=S256&code_challenge=" + challenge;
        }

        internal static string ParseCallback(string request, string state)
        {
            var parts = request.Split(' ');
            if (parts.Length != 3 || parts[0] != "GET" ||
                !parts[1].StartsWith("/callback?", StringComparison.Ordinal)) return null;
            var query = HttpUtility.ParseQueryString(parts[1].Substring("/callback?".Length));
            if (query["state"] != state) return null;
            if (!String.IsNullOrEmpty(query["error"])) return "";
            return String.IsNullOrWhiteSpace(query["code"]) ? null : query["code"];
        }

        // A short-lived loopback listener needs no HTTP.sys reservations or admin privileges.
        public static async Task<string> GetCode(string client, string verifier, CancellationToken cancel, Action<string> open)
        {
            string state = RandomCode();
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.ExclusiveAddressUse = true;
            try { listener.Start(4); }
            catch (SocketException) { throw new UserNotice("Порт 43821 занят. Закройте второй экземпляр программы."); }
            try
            {
                open(AuthorizeUrl(client, state, verifier));
                using (cancel.Register(listener.Stop))
                {
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        using (var socket = await listener.AcceptTcpClientAsync())
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                        using (timeout.Token.Register(socket.Close))
                        {
                            timeout.CancelAfter(3000);
                            string code = null;
                            try
                            {
                                var stream = socket.GetStream();
                                var buffer = new byte[16384];
                                int used = 0;
                                while (used < buffer.Length)
                                {
                                    int n = await stream.ReadAsync(buffer, used, buffer.Length - used, timeout.Token);
                                    if (n == 0) break;
                                    used += n;
                                    string headers = Encoding.ASCII.GetString(buffer, 0, used);
                                    if (!headers.Contains("\r\n\r\n")) continue;
                                    code = ParseCallback(headers.Split('\r')[0], state);
                                    break;
                                }
                                string result = code == null ? "Неверный запрос." :
                                    code == "" ? "Вход отменён." : "Вернитесь в Linecast для завершения входа.";
                                byte[] page = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8>" +
                                    "<title>Linecast</title><body style='background:#14151b;color:#f5f5ff;" +
                                    "padding:10%;font:22px Segoe UI,sans-serif'><h2>Linecast</h2>" + result + "</body>");
                                var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + (code == null ? "400 Bad Request" : "200 OK") +
                                    "\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n" +
                                    "Referrer-Policy: no-referrer\r\nConnection: close\r\nContent-Length: " + page.Length + "\r\n\r\n");
                                await stream.WriteAsync(head, 0, head.Length, timeout.Token);
                                await stream.WriteAsync(page, 0, page.Length, timeout.Token);
                            }
                            catch (IOException) { }
                            catch (OperationCanceledException) { }
                            catch (ObjectDisposedException) { }
                            cancel.ThrowIfCancellationRequested();
                            if (code == "") throw new UserNotice("Вход в Spotify отменён.");
                            if (code != null) return code;
                        }
                    }
                }
            }
            finally { listener.Stop(); }
        }
    }

    internal sealed class Spotify
    {
        private readonly HttpClient http;
        private readonly string client;
        private readonly Action<string> remember;
        private string access, refresh;
        private long expires;

        public Spotify(HttpClient http, string client, string refresh, Action<string> remember)
        {
            this.http = http;
            this.client = client;
            this.refresh = refresh;
            this.remember = remember;
        }

        internal sealed class Tokens
        {
            public string access_token { get; set; }
            public string refresh_token { get; set; }
            public int expires_in { get; set; }
        }

        public async Task Connect(CancellationToken cancel)
        {
            var verifier = Login.RandomCode();
            var code = await Login.GetCode(client, verifier, cancel, Network.Open);
            await RequestToken(new Dictionary<string, string> {
                {"grant_type","authorization_code"}, {"code",code},
                {"redirect_uri",Login.Callback}, {"code_verifier",verifier}
            }, cancel);
        }

        private async Task RequestToken(Dictionary<string,string> form, CancellationToken cancel)
        {
            form.Add("client_id", client);
            using (var data = new FormUrlEncodedContent(form))
            using (var response = await http.PostAsync("https://accounts.spotify.com/api/token", data, cancel))
            {
                var body = await response.Content.ReadAsStringAsync();
                cancel.ThrowIfCancellationRequested();
                CheckLimit(response);
                if (response.StatusCode == HttpStatusCode.BadRequest && body.Contains("invalid_grant"))
                {
                    remember(null);
                    throw new UserNotice("Доступ истёк. Войдите в Spotify заново.");
                }
                if (!response.IsSuccessStatusCode)
                    throw new UserNotice("Ошибка входа Spotify (" + (int)response.StatusCode + "). Проверьте Client ID и Redirect URI.");
                var token = new JavaScriptSerializer().Deserialize<Tokens>(body);
                if (token == null || String.IsNullOrEmpty(token.access_token))
                    throw new UserNotice("Spotify не вернул токен доступа.");
                if (!String.IsNullOrEmpty(token.refresh_token))
                {
                    refresh = token.refresh_token;
                    remember(refresh);
                }
                if (String.IsNullOrEmpty(refresh)) throw new UserNotice("Не удалось сохранить вход. Войдите ещё раз.");
                access = token.access_token;
                expires = Clock.Ms + Math.Max(1L, token.expires_in - 60L) * 1000;
            }
        }

        private static void CheckLimit(HttpResponseMessage response)
        {
            if ((int)response.StatusCode != 429) return;
            int seconds = Network.RetrySeconds(response);
            throw new UserNotice("Лимит Spotify. Повтор через " + seconds + " с.", seconds);
        }

        public async Task<Track> ReadAsync(CancellationToken cancel)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (String.IsNullOrEmpty(refresh)) throw new UserNotice("Войдите в Spotify.");
                if (access == null || Clock.Ms >= expires)
                    await RequestToken(new Dictionary<string, string> {
                        {"grant_type","refresh_token"}, {"refresh_token",refresh}
                    }, cancel);
                using (var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/currently-playing"))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                    long sent = Clock.Ms;
                    using (var response = await http.SendAsync(req, cancel))
                    {
                        long sample = (sent + Clock.Ms) / 2;
                        if (response.StatusCode == HttpStatusCode.NoContent) return null;
                        if (response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            access = null;
                            continue;
                        }
                        CheckLimit(response);
                        if (response.StatusCode == HttpStatusCode.Forbidden)
                            throw new UserNotice("Нет доступа к Spotify API. Проверьте Premium и доступ к приложению.", 60);
                        if (!response.IsSuccessStatusCode)
                            throw new UserNotice("Spotify вернул ошибку " + (int)response.StatusCode + ". Повтор через 10 с.");
                        return Track.FromApi(await response.Content.ReadAsStringAsync(), sample);
                    }
                }
            }
            remember(null);
            throw new UserNotice("Войдите в Spotify заново.");
        }
    }
}
