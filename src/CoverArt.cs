using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Linecast
{
    internal static class CoverArt
    {
        // Only direct public image paths can go to the preview or to Discord.
        internal static bool IsSpotify(string url)
        {
            return url != null && url.Length <= 256 &&
                Regex.IsMatch(url, @"\Ahttps://i\.scdn\.co/image/[a-zA-Z0-9_-]+\z");
        }

        // The cover ID stays the same across Deezer CDN hosts and image sizes.
        private static string DeezerId(string url)
        {
            if (url == null || url.Length > 256) return null;
            var match = Regex.Match(url,
                @"\Ahttps://(?:cdn-images|e-cdns-images)\.dzcdn\.net/images/cover/([a-zA-Z0-9_-]+)/[a-zA-Z0-9_-]+\.jpg\z");
            return match.Success ? match.Groups[1].Value : null;
        }

        public static bool IsAllowed(string url) { return IsSpotify(url) || DeezerId(url) != null; }

        internal sealed class SearchResult { public Record[] data { get; set; } }
        internal sealed class Artist { public string name { get; set; } }
        internal sealed class Album
        {
            public string title { get; set; }
            public string cover_big { get; set; }
            public string cover_xl { get; set; }
            public string cover_medium { get; set; }
        }
        internal sealed class Record
        {
            public string title { get; set; }
            public int duration { get; set; }
            public Artist artist { get; set; }
            public Album album { get; set; }
        }

        private static string Normalize(string value)
        {
            return Regex.Replace((value ?? "").ToLowerInvariant(), @"[^\p{L}\p{M}\p{N}]+", " ").Trim();
        }

        internal static string Select(Track track, string json)
        {
            if (track == null || track.Duration <= 0 || String.IsNullOrWhiteSpace(json)) return null;
            var result = new JavaScriptSerializer().Deserialize<SearchResult>(json);
            if (result == null || result.data == null) return null;
            string title = Normalize(track.Title), artist = Normalize(track.Artist), album = Normalize(track.Album);
            if (title.Length == 0 || artist.Length == 0) return null;
            string best = null, bestId = null;
            bool ambiguous = false;
            long closest = 2000; // Deezer gives whole seconds, Windows gives milliseconds.
            foreach (var record in result.data)
            {
                if (record == null || record.artist == null || record.album == null || record.duration <= 0) continue;
                long difference = Math.Abs(record.duration * 1000L - track.Duration);
                if (difference > closest || Normalize(record.title) != title ||
                    Normalize(record.artist.name) != artist ||
                    (album.Length != 0 && Normalize(record.album.title) != album)) continue;
                var art = record.album;
                foreach (string url in new[] { art.cover_big, art.cover_xl, art.cover_medium })
                {
                    string id = DeezerId(url);
                    if (id == null) continue;
                    if (best == null || difference < closest)
                    {
                        best = url;
                        bestId = id;
                        closest = difference;
                        ambiguous = false;
                    }
                    else if (id != bestId) ambiguous = true;
                    break;
                }
            }
            return ambiguous ? null : best;
        }

        private sealed class Entry { public string Url; public long Expires; }
        private static readonly Dictionary<string, Entry> Cache = new Dictionary<string, Entry>();
        private static long retryAt;

        public static async Task<string> ResolveAsync(Track track, HttpClient http, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (track == null) return null;
            // Account mode must never fall back to another service, even without artwork.
            if (track.FromAccount) return IsSpotify(track.CoverUrl) ? track.CoverUrl : null;
            if (IsAllowed(track.CoverUrl)) return track.CoverUrl;
            if (track.Duration <= 0 || String.IsNullOrWhiteSpace(track.Title) ||
                String.IsNullOrWhiteSpace(track.Artist) || track.Title.Length > 512 || track.Artist.Length > 512)
                return null;

            string key = track.Key;
            lock (Cache)
            {
                Entry cached;
                if (Cache.TryGetValue(key, out cached) && cached.Expires > Clock.Ms) return cached.Url;
                if (Clock.Ms < retryAt) return null;
            }
            if (http == null || http.DefaultRequestHeaders.Authorization != null) return null;

            try
            {
                // Windows supplies local thumbnails. Only send artist and title for catalog lookup.
                string uri = "https://api.deezer.com/search?q=" +
                    Uri.EscapeDataString(track.Artist + " " + track.Title) + "&limit=20";
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    using (var response = await http.GetAsync(uri, timeout.Token).ConfigureAwait(false))
                    {
                        cancel.ThrowIfCancellationRequested();
                        if ((int)response.StatusCode == 429)
                        {
                            lock (Cache) retryAt = Clock.Ms + 1000L * Network.RetrySeconds(response);
                            return null;
                        }
                        if (!response.IsSuccessStatusCode) return null;
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        string url = Select(track, body);
                        cancel.ThrowIfCancellationRequested();
                        lock (Cache)
                        {
                            if (Cache.Count >= 128 && !Cache.ContainsKey(key))
                                Cache.Remove(Cache.OrderBy(pair => pair.Value.Expires).First().Key);
                            Cache[key] = new Entry { Url = url, Expires = Clock.Ms + (url == null ? 60000 : 3600000) };
                        }
                        return url;
                    }
                }
            }
            catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); }
            catch (HttpRequestException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (FormatException) { }
            catch (OverflowException) { }
            return null;
        }
    }
}
