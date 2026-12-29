using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Linecast
{
    internal sealed class Activity
    {
        public readonly string Details, State, Key, TrackUrl;
        public readonly long Start, End;
        public string CoverUrl { get; private set; }
        private readonly string coverText;

        public static Activity Create(Track track, string line, int position, string caption, string coverUrl = null)
        {
            if (coverUrl != null && !CoverArt.IsAllowed(coverUrl)) coverUrl = null;
            if (track.FromAccount && line == null && coverUrl == null) return null;
            return new Activity(track, line, position, caption, coverUrl);
        }

        private Activity(Track track, string line, int position, string caption, string coverUrl)
        {
            Details = Field(line ?? track.Title);
            State = Field(line == null ? track.Artist : track.FromAccount ? caption ?? "Текст песни" : track.Label);
            Key = track.Key;
            TrackUrl = track.Link;
            CoverUrl = coverUrl;
            if (coverUrl != null)
                coverText = Field(String.IsNullOrWhiteSpace(track.Album) ? track.Label : track.Album);
            Start = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - position / 1000;
            End = Start + (track.Duration + 999L) / 1000;
        }

        internal Activity WithoutCover()
        {
            var copy = (Activity)MemberwiseClone();
            copy.CoverUrl = null;
            return copy;
        }

        public bool SameAs(Activity other)
        {
            return other != null && other.Key == Key && other.Details == Details &&
                other.State == State && other.TrackUrl == TrackUrl && other.CoverUrl == CoverUrl &&
                (CoverUrl == null || other.coverText == coverText) && Math.Abs(other.Start - Start) <= 1;
        }

        internal static string Field(string text)
        {
            text = Regex.Replace(text ?? "", @"[\s\p{Cc}]+", " ").Trim();
            if (text.Length < 2) text = "♪ " + text;
            if (Encoding.UTF8.GetByteCount(text) <= 128) return text;
            var parts = StringInfo.GetTextElementEnumerator(text);
            var result = new StringBuilder();
            int bytes = 0;
            while (parts.MoveNext())
            {
                string element = parts.GetTextElement();
                bytes += Encoding.UTF8.GetByteCount(element);
                if (bytes > 125) break;
                result.Append(element);
            }
            return result.Append("…").ToString();
        }

        public object Payload()
        {
            var data = new Dictionary<string, object> {
                {"type", 2}, {"status_display_type", 2}, {"details", Details}, {"state", State},
                {"timestamps", new { start = Start, end = End }}
            };
            if (TrackUrl != null) data.Add("state_url", TrackUrl);
            if (CoverUrl != null)
            {
                var assets = new Dictionary<string, object> {
                    {"large_image", CoverUrl}, {"large_text", coverText}
                };
                if (TrackUrl != null) assets.Add("large_url", TrackUrl);
                data.Add("assets", assets);
            }
            return data;
        }
    }

    internal sealed class Packet
    {
        public int Op;
        public string Body;

        public static async Task Send(Stream stream, int op, string body)
        {
            byte[] data = Encoding.UTF8.GetBytes(body);
            byte[] packet = new byte[8 + data.Length];
            BitConverter.GetBytes(op).CopyTo(packet, 0);
            BitConverter.GetBytes(data.Length).CopyTo(packet, 4);
            data.CopyTo(packet, 8);
            var writing = stream.WriteAsync(packet, 0, packet.Length);
            if (await Task.WhenAny(writing, Task.Delay(2500)) != writing)
                throw new IOException("Discord IPC write timeout");
            await writing;
        }

        private static async Task<byte[]> Exactly(Stream stream, int count)
        {
            if (count < 0 || count > 1024 * 1024) throw new InvalidDataException("Discord IPC size");
            byte[] data = new byte[count];
            for (int used = 0; used < count;)
            {
                int n = await stream.ReadAsync(data, used, count - used);
                if (n == 0) throw new EndOfStreamException();
                used += n;
            }
            return data;
        }

        public static async Task<Packet> Read(Stream stream)
        {
            byte[] header = await Exactly(stream, 8);
            byte[] data = await Exactly(stream, BitConverter.ToInt32(header, 4));
            return new Packet { Op = BitConverter.ToInt32(header, 0), Body = Encoding.UTF8.GetString(data) };
        }
    }

    // One writer and one pending read per connection. Only the most recent line is kept.
    internal sealed class Discord
    {
        private const int Interval = 4200;
        private readonly string id;
        private readonly string pipePrefix;
        private readonly int pid = Process.GetCurrentProcess().Id;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Task worker;
        private string rejectedCover;
        private volatile NamedPipeClientStream connected;
        public volatile Activity Desired;
        public volatile Activity Confirmed;
        public volatile string Status = "Подключение к Discord…";

        public Discord(string id, string pipePrefix = "discord-ipc-")
        {
            this.id = id;
            this.pipePrefix = pipePrefix;
            worker = Task.Run((Func<Task>)Run);
        }

        public async Task Stop()
        {
            Desired = null;
            stop.Cancel();
            if (await Task.WhenAny(worker, Task.Delay(1400)) != worker)
            {
                var pipe = connected;
                if (pipe != null) pipe.Dispose();
            }
        }

        private NamedPipeClientStream FindPipe()
        {
            for (int i = 0; i < 10 && !stop.IsCancellationRequested; i++)
            {
                var pipe = new NamedPipeClientStream(".", pipePrefix + i, PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try { pipe.Connect(65); return pipe; }
                catch (TimeoutException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                pipe.Dispose();
            }
            return null;
        }

        private async Task Run()
        {
            while (!stop.IsCancellationRequested)
            {
                int retry = 4;
                try
                {
                    using (var pipe = FindPipe())
                    {
                        if (pipe == null) Status = "Запустите Discord для Windows";
                        else
                        {
                            connected = pipe;
                            await Session(pipe);
                        }
                    }
                }
                catch (UserNotice notice) { Status = notice.Message; retry = notice.WaitSeconds; }
                catch (Exception) { Status = "Нет связи с Discord. Повтор через 4 с."; }
                finally { connected = null; Confirmed = null; }
                try { await Task.Delay(retry * 1000, stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }

        private async Task<string> Set(Stream pipe, Activity value)
        {
            string nonce = Guid.NewGuid().ToString("N");
            await Packet.Send(pipe, 1, json.Serialize(new {
                cmd = "SET_ACTIVITY", args = new { pid = pid, activity = value == null ? null : value.Payload() }, nonce = nonce
            }));
            return nonce;
        }

        private static bool InvalidActivity(Dictionary<string, object> frame)
        {
            object raw, code, message;
            if (!frame.TryGetValue("data", out raw)) return false;
            var data = raw as Dictionary<string, object>;
            if (data == null) return false;
            data.TryGetValue("code", out code);
            data.TryGetValue("message", out message);
            string reason = message as string ?? "";
            return Object.Equals(code, 4000) || Object.Equals(code, 50035) ||
                reason.IndexOf("large_image", StringComparison.OrdinalIgnoreCase) >= 0 ||
                reason.IndexOf("assets", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private async Task Session(Stream pipe)
        {
            await Packet.Send(pipe, 0, json.Serialize(new { v = 1, client_id = id }));
            var incoming = Packet.Read(pipe);
            bool ready = false;
            string pending = null;
            Activity sent = null, rejected = null;
            long deadline = Clock.Ms + 5000, next = 0;
            while (!stop.IsCancellationRequested)
            {
                if (incoming.IsCompleted)
                {
                    var packet = await incoming;
                    if (packet.Op == 2)
                        throw new UserNotice(ready ? "Discord закрыл подключение" : "Проверьте Application ID Discord.", 10);
                    if (packet.Op == 3) await Packet.Send(pipe, 4, packet.Body);
                    if (packet.Op == 1)
                    {
                        var frame = json.Deserialize<Dictionary<string, object>>(packet.Body);
                        object evt, nonce;
                        frame.TryGetValue("evt", out evt);
                        frame.TryGetValue("nonce", out nonce);
                        bool reply = pending != null && (nonce as string) == pending;
                        if ((string)evt == "ERROR")
                        {
                            if (!reply || sent == null || !InvalidActivity(frame))
                                throw new UserNotice("Discord отклонил запрос. Проверьте ID.", 20);

                            // Keep the connection and the last confirmed state. Retry only
                            // the latest lyric without this image, respecting the RPC interval.
                            if (sent.CoverUrl != null)
                            {
                                rejectedCover = sent.CoverUrl;
                                Status = "Discord отклонил обложку";
                            }
                            else
                            {
                                rejected = sent;
                                Status = "Discord отклонил активность";
                            }
                            pending = null;
                            sent = Confirmed;
                        }
                        else if ((string)evt == "READY")
                        {
                            ready = true;
                            Status = "Discord подключён";
                        }
                        else if (reply)
                        {
                            pending = null;
                            Confirmed = sent;
                            var current = Desired;
                            bool noCover = sent != null && sent.CoverUrl == null && current != null &&
                                rejectedCover != null && rejectedCover == current.CoverUrl;
                            Status = sent == null ? "Discord подключён" :
                                noCover ? "Отправлено без обложки" : "Активность отправлена";
                        }
                    }
                    incoming = Packet.Read(pipe);
                }

                long now = Clock.Ms;
                if ((!ready || pending != null) && now > deadline) throw new IOException("Discord IPC timeout");
                var target = Desired;
                if (target != null && rejectedCover != null && target.CoverUrl == rejectedCover)
                    target = target.WithoutCover();
                if (target != null && target.SameAs(rejected)) target = null;
                else rejected = null;
                // Clear a paused or ended track immediately. Never queue obsolete lyrics.
                if (ready && pending == null &&
                    (target == null ? sent != null : now >= next && !target.SameAs(sent)))
                {
                    pending = await Set(pipe, target);
                    sent = target;
                    deadline = now + 5000;
                    next = now + Interval;
                }
                await Task.WhenAny(incoming, Task.Delay(120, stop.Token));
            }
            if (ready && sent != null)
            {
                await Set(pipe, null);
                await Task.WhenAny(incoming, Task.Delay(350));
            }
        }
    }
}
