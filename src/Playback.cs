using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Windows.Media.Control;
using Windows.Foundation;

namespace Linecast
{
    internal static class Clock
    {
        private static readonly Stopwatch Watch = Stopwatch.StartNew();
        public static long Ms { get { return Watch.ElapsedMilliseconds; } }
    }

    internal sealed class Track
    {
        public string Id, Title, Artist, Album, CoverUrl;
        public int Duration, Progress;
        public long Sample;
        public bool Playing, FromAccount;
        public string Key { get { return Id ?? (Artist + "\n" + Title + "\n" + Album + "\n" + Duration); } }
        public string Label { get { return Title + " — " + Artist; } }
        public string Link
        {
            get
            {
                return Id != null && Regex.IsMatch(Id, @"\A[A-Za-z0-9]{22}\z") ?
                    "https://open.spotify.com/track/" + Id : null;
            }
        }

        public int At(long now)
        {
            long p = Progress + (Playing ? Math.Max(0, now - Sample) : 0);
            return (int)Math.Max(0, Math.Min(Duration, p));
        }

        internal sealed class Named { public string name { get; set; } }
        internal sealed class ImageInfo { public string url { get; set; } }
        internal sealed class AlbumInfo
        {
            public string name { get; set; }
            public ImageInfo[] images { get; set; }
        }
        internal sealed class Song
        {
            public string type { get; set; }
            public string id { get; set; }
            public string name { get; set; }
            public int duration_ms { get; set; }
            public AlbumInfo album { get; set; }
            public Named[] artists { get; set; }
        }
        internal sealed class Now
        {
            public Song item { get; set; }
            public string currently_playing_type { get; set; }
            public int? progress_ms { get; set; }
            public bool is_playing { get; set; }
        }

        public static Track FromApi(string body, long sampledAt)
        {
            var now = new JavaScriptSerializer().Deserialize<Now>(body);
            var song = now == null ? null : now.item;
            if (song == null || song.type != "track" || now.currently_playing_type != "track" ||
                !now.progress_ms.HasValue || song.duration_ms <= 0 ||
                String.IsNullOrWhiteSpace(song.name) || song.artists == null ||
                song.artists.Length == 0 || song.artists[0] == null ||
                String.IsNullOrWhiteSpace(song.artists[0].name)) return null;
            // Spotify returns the largest album image first.
            var images = song.album == null ? null : song.album.images;
            return new Track {
                FromAccount = true, Id = song.id, Artist = song.artists[0].name, Title = song.name,
                Album = song.album == null ? "" : song.album.name ?? "",
                CoverUrl = images == null ? null : images.Where(i => i != null)
                    .Select(i => i.url).FirstOrDefault(CoverArt.IsSpotify),
                Duration = song.duration_ms, Playing = now.is_playing,
                Progress = now.progress_ms.Value, Sample = sampledAt
            };
        }
    }

    // Only read the timeline of the Spotify desktop app, never the active browser tab.
    internal sealed class DesktopPlayer
    {
        private GlobalSystemMediaTransportControlsSessionManager manager;

        public static bool IsSpotify(string source)
        {
            return String.Equals(source, "Spotify.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(source, "Spotify", StringComparison.OrdinalIgnoreCase) ||
                (source != null && (source.StartsWith("SpotifyAB.SpotifyMusic_", StringComparison.OrdinalIgnoreCase)
                || source.EndsWith(@"\Spotify.exe", StringComparison.OrdinalIgnoreCase)));
        }

        // Windows ships split .winmd files. This bridge also builds without the Windows SDK.
        private static async Task<T> ReadOperation<T>(IAsyncOperation<T> operation, CancellationToken cancel)
        {
            var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            operation.Completed = (op, state) => {
                try { source.TrySetResult(op.GetResults()); }
                catch (Exception e) { source.TrySetException(e); }
            };
            using (cancel.Register(() => source.TrySetCanceled()))
                return await source.Task;
        }

        public async Task<Track> ReadAsync(CancellationToken cancel)
        {
            if (manager == null)
                manager = await ReadOperation(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), cancel);
            var session = manager.GetSessions().Where(s => IsSpotify(s.SourceAppUserModelId))
                .OrderByDescending(s => s.GetPlaybackInfo().PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing).FirstOrDefault();
            if (session == null) return null;
            var meta = await ReadOperation(session.TryGetMediaPropertiesAsync(), cancel);
            if (meta == null || String.IsNullOrWhiteSpace(meta.Title) || String.IsNullOrWhiteSpace(meta.Artist)) return null;
            var status = session.GetPlaybackInfo().PlaybackStatus;
            bool playing = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (!playing && status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) return null;
            var timeline = session.GetTimelineProperties();
            double duration = (timeline.EndTime - timeline.StartTime).TotalMilliseconds;
            if (duration <= 0 || duration > Int32.MaxValue)
                throw new UserNotice("В Windows нет таймкодов. Выберите вход через аккаунт Spotify.");
            double progress = (timeline.Position - timeline.StartTime).TotalMilliseconds;
            if (playing && timeline.LastUpdatedTime.Year > 2000)
                progress += Math.Max(0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalMilliseconds);
            return new Track {
                Artist = meta.Artist, Title = meta.Title, Album = meta.AlbumTitle ?? "",
                Duration = (int)duration, Sample = Clock.Ms, Playing = playing,
                Progress = (int)Math.Min(duration, Math.Max(0, progress))
            };
        }
    }

    internal sealed class UserNotice : Exception
    {
        public readonly int WaitSeconds;
        public UserNotice(string message, int wait = 10) : base(message) { WaitSeconds = wait; }
    }
}
