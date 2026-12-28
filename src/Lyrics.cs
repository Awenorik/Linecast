using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Linecast
{
    internal sealed class Lyrics
    {
        private static readonly Regex Stamp = new Regex(@"\[(\d{1,4}):([0-5]\d)(?:[.,:](\d{1,3}))?\]");
        private static readonly Regex Offset = new Regex(@"\[offset:\s*([+-]?\d{1,8})\s*\]", RegexOptions.IgnoreCase);
        private static readonly Regex Word = new Regex(@"<\d{1,4}:\d\d(?:[.:,]\d{1,3})?>");
        private readonly int[] times;
        private readonly string[] lines;
        public readonly string Source;
        public readonly string Caption;
        public bool Available { get { return times.Length > 0; } }

        public Lyrics(string source, string lrc = null)
        {
            Source = source;
            var rows = new SortedDictionary<int, List<string>>();
            if (!String.IsNullOrWhiteSpace(lrc))
            {
                var name = Regex.Match(lrc, @"(?im)^\[ti:([^\]\r\n]+)\]").Groups[1].Value.Trim();
                var artist = Regex.Match(lrc, @"(?im)^\[ar:([^\]\r\n]+)\]").Groups[1].Value.Trim();
                if (name.Length != 0) Caption = artist.Length == 0 ? name : name + " — " + artist;
                var shift = Offset.Match(lrc);
                // A positive LRC offset makes lines appear earlier.
                int offset = shift.Success ? Int32.Parse(shift.Groups[1].Value) : 0;
                foreach (string row in lrc.Split('\n', '\r'))
                {
                    var stamps = Stamp.Matches(row);
                    if (stamps.Count == 0) continue;
                    string value = Word.Replace(Stamp.Replace(row, ""), "").Trim();
                    foreach (Match stamp in stamps)
                    {
                        int t = Int32.Parse(stamp.Groups[1].Value) * 60000 +
                            Int32.Parse(stamp.Groups[2].Value) * 1000 +
                            Int32.Parse(stamp.Groups[3].Value.PadRight(3, '0')) - offset;
                        List<string> atTime;
                        if (!rows.TryGetValue(t, out atTime)) rows[t] = atTime = new List<string>();
                        if (value.Length > 0) atTime.Add(value);
                    }
                }
            }
            // Same-time cues must remain separate, in file order. An empty
            // timestamp still marks an instrumental break.
            times = rows.SelectMany(r => Enumerable.Repeat(r.Key, Math.Max(1, r.Value.Count))).ToArray();
            lines = rows.Values.SelectMany(parts => parts.DefaultIfEmpty("")).ToArray();
        }

        internal int IndexAt(int ms)
        {
            int i = Array.BinarySearch(times, ms);
            if (i < 0) i = ~i - 1;
            while (i > 0 && times[i - 1] == times[i]) i--;
            return i;
        }

        internal int Count { get { return lines.Length; } }
        internal int Start(int index) { return times[index]; }
        internal string Line(int index) { return lines[index]; }

        public string At(int ms)
        {
            int i = IndexAt(ms);
            return i < 0 || lines[i].Length == 0 ? null : lines[i];
        }
    }

    internal sealed class LyricLibrary
    {
        private readonly HttpClient http;
        private long retryAt;
        private readonly Dictionary<string, Lyrics> cache = new Dictionary<string, Lyrics>();
        private readonly Dictionary<string, Lyrics> files = new Dictionary<string, Lyrics>();

        public LyricLibrary(HttpClient client) { http = client; }

        public void Add(Track track, Lyrics lyrics) { files[track.Key] = lyrics; }
        public void Clear() { files.Clear(); cache.Clear(); }

        internal sealed class Record
        {
            public string trackName { get; set; }
            public string artistName { get; set; }
            public string albumName { get; set; }
            public double duration { get; set; }
            public string syncedLyrics { get; set; }
            public bool instrumental { get; set; }
        }

        private async Task<T> Lookup<T>(string query, CancellationToken cancel) where T : class
        {
            using (var response = await http.GetAsync("https://lrclib.net/api/" + query, cancel))
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if ((int)response.StatusCode == 429)
                {
                    retryAt = Clock.Ms + 1000L * Network.RetrySeconds(response);
                    throw new UserNotice("Лимит LRCLIB. Можно открыть LRC.");
                }
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync();
                cancel.ThrowIfCancellationRequested();
                return new JavaScriptSerializer().Deserialize<T>(body);
            }
        }

        private static bool Same(string a, string b)
        {
            return a != null && b != null && String.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        internal static Record Select(Record[] matches, Track song)
        {
            if (matches == null) return null;
            return matches.Where(r => r != null && Same(r.trackName, song.Title) && Same(r.artistName, song.Artist)
                && Math.Abs(r.duration * 1000 - song.Duration) <= 2000 && !String.IsNullOrWhiteSpace(r.syncedLyrics))
                .OrderByDescending(r => Same(r.albumName, song.Album))
                .ThenBy(r => Math.Abs(r.duration * 1000 - song.Duration)).FirstOrDefault();
        }

        internal static Lyrics ReadFile(string path)
        {
            if (new FileInfo(path).Length > 1024 * 1024)
                throw new UserNotice("Файл LRC должен быть меньше 1 МБ.");
            var manual = new Lyrics("Файл LRC", File.ReadAllText(path, new UTF8Encoding(false, true)));
            if (!manual.Available) throw new UserNotice("В файле нет таймкодов вида [00:12.50].");
            return manual;
        }

        private static Lyrics FromFolder(string folder, Track track)
        {
            if (String.IsNullOrEmpty(folder)) return null;
            if (!Directory.Exists(folder)) throw new UserNotice("Папка LRC недоступна");
            var invalid = Path.GetInvalidFileNameChars();
            var candidates = new[] { track.Id, track.Artist + " - " + track.Title,
                track.Title + " - " + track.Artist, track.Title };
            foreach (string value in candidates)
            {
                if (String.IsNullOrWhiteSpace(value)) continue;
                string safe = String.Concat(value.Select(c => invalid.Contains(c) ? '_' : c));
                if (safe.Length > 250) continue;
                string path = Path.Combine(folder, safe + ".lrc");
                if (File.Exists(path)) return ReadFile(path);
            }
            return null;
        }

        public async Task<Lyrics> Find(Track track, bool offline, CancellationToken cancel, string folder = null)
        {
            Lyrics result;
            if (files.TryGetValue(track.Key, out result)) return result;
            if (!String.IsNullOrEmpty(folder))
            {
                result = await Task.Run(() => FromFolder(folder, track), cancel);
                cancel.ThrowIfCancellationRequested();
                if (result != null) return result;
            }
            // Spotify Web API data must never be used to query a third-party lyrics service.
            if (track.FromAccount || offline) return new Lyrics("Выберите LRC для этой песни");
            if (cache.TryGetValue(track.Key, out result)) return result;
            if (Clock.Ms < retryAt) throw new UserNotice("Лимит LRCLIB. Можно открыть LRC.");
            string signature = "track_name=" + Uri.EscapeDataString(track.Title) +
                "&artist_name=" + Uri.EscapeDataString(track.Artist);
            Record record = null;
            if (!String.IsNullOrWhiteSpace(track.Album))
                record = await Lookup<Record>("get?" + signature + "&album_name=" + Uri.EscapeDataString(track.Album)
                    + "&duration=" + (int)Math.Round(track.Duration / 1000.0), cancel);
            if (record != null && Math.Abs(record.duration * 1000 - track.Duration) > 2500) record = null;
            if (record == null || (!record.instrumental && String.IsNullOrWhiteSpace(record.syncedLyrics)))
            {
                var found = Select(await Lookup<Record[]>("search?" + signature, cancel), track);
                if (found != null) record = found;
            }
            cancel.ThrowIfCancellationRequested();
            if (record == null) result = new Lyrics("Текст не найден");
            else if (record.instrumental) result = new Lyrics("Инструментальная версия");
            else
            {
                result = new Lyrics("LRCLIB", record.syncedLyrics);
                if (!result.Available) result = new Lyrics("Нет текста с таймкодами");
            }
            if (cache.Count >= 24) cache.Clear();
            cache[track.Key] = result;
            return result;
        }
    }
}
