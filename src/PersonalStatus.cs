using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Linecast
{
    // Narrow wire-format adapter for PreloadedUserSettings. Only field 11 is ever
    // sent back. Preserve its other fields byte-for-byte, including unknown fields.
    internal sealed class StatusSnapshot
    {
        private readonly byte[] settings;
        public readonly byte[] Custom;
        public readonly uint Version;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private static ulong ReadNumber(Stream input)
        {
            ulong n = 0;
            for (int shift = 0; shift <= 63; shift += 7)
            {
                int b = input.ReadByte();
                if (b < 0 || (shift == 63 && b > 1)) throw new InvalidDataException();
                n |= (ulong)(b & 127) << shift;
                if (b < 128) return n;
            }
            throw new InvalidDataException();
        }

        private static void WriteNumber(Stream output, int value)
        {
            while (value >= 128)
            {
                output.WriteByte((byte)((value & 127) | 128));
                value >>= 7;
            }
            output.WriteByte((byte)value);
        }

        private static void WriteBytes(Stream output, int field, byte[] bytes)
        {
            output.WriteByte((byte)(field * 8 + 2));
            WriteNumber(output, bytes.Length);
            output.Write(bytes, 0, bytes.Length);
        }

        private static byte[] Field(byte[] message, int field, int wire, Stream others = null)
        {
            byte[] result = null;
            using (var input = new MemoryStream(message, false))
            {
                while (input.Position < input.Length)
                {
                    int start = (int)input.Position;
                    ulong tag = ReadNumber(input);
                    if (tag < 8 || tag > UInt32.MaxValue) throw new InvalidDataException();
                    int type = (int)(tag & 7);
                    int length;
                    switch (type)
                    {
                        case 0: length = -1; break;
                        case 1: length = 8; break;
                        case 2: length = checked((int)ReadNumber(input)); break;
                        case 5: length = 4; break;
                        default: throw new InvalidDataException();
                    }
                    int offset = (int)input.Position;
                    if (length == -1) ReadNumber(input);
                    else
                    {
                        if (length > input.Length - offset) throw new InvalidDataException();
                        input.Position += length;
                    }
                    if ((tag >> 3) == (ulong)field)
                    {
                        if (type != wire || result != null) throw new InvalidDataException();
                        result = new byte[input.Position - offset];
                        Buffer.BlockCopy(message, offset, result, 0, result.Length);
                    }
                    else if (others != null) others.Write(message, start, (int)input.Position - start);
                }
            }
            return result;
        }

        public StatusSnapshot(byte[] data)
        {
            byte[] versions = Field(data, 1, 2);
            byte[] version = versions == null ? null : Field(versions, 3, 0);
            if (version == null) throw new InvalidDataException();
            using (var input = new MemoryStream(version)) Version = checked((uint)ReadNumber(input));
            settings = Field(data, 11, 2) ?? new byte[0];
            Custom = Field(settings, 2, 2);
        }

        public byte[] Patch(byte[] custom)
        {
            using (var inner = new MemoryStream())
            using (var outer = new MemoryStream())
            {
                Field(settings, 2, 2, inner);
                if (custom != null) WriteBytes(inner, 2, custom);
                WriteBytes(outer, 11, inner.ToArray());
                return outer.ToArray();
            }
        }

        public static string Text(byte[] custom)
        {
            if (custom == null) return null;
            var value = Field(custom, 1, 2);
            return value == null ? "" : Utf8.GetString(value);
        }

        public static byte[] ReturnedStatus(string response)
        {
            if (String.IsNullOrEmpty(response)) return null;
            var group = Field(Convert.FromBase64String(response), 11, 2);
            return group == null ? null : Field(group, 2, 2);
        }

        public static long Expiry(byte[] custom)
        {
            var bytes = custom == null ? null : Field(custom, 4, 1);
            return bytes == null ? 0 : BitConverter.ToInt64(bytes, 0);
        }

        public static byte[] Line(string text, long now)
        {
            using (var output = new MemoryStream())
            {
                WriteBytes(output, 1, Utf8.GetBytes(text));
                output.WriteByte(33); // expires_at_ms (fixed64)
                output.Write(BitConverter.GetBytes(now + 90000), 0, 8);
                output.WriteByte(41); // created_at_ms (fixed64)
                output.Write(BitConverter.GetBytes(now), 0, 8);
                return output.ToArray();
            }
        }
    }

    // Both modes have a single in-flight operation on the dispatcher.
    internal sealed class PersonalStatus
    {
        private const string Endpoint = "https://discord.com/api/v10/users/@me/settings-proto/1";
        private readonly HttpClient client;
        private readonly Func<long> clock, utcClock;
        private readonly OrderedLyrics order = new OrderedLyrics();
        private OrderedLyrics.Entry selected;
        private bool ordered;
        public int BehindMs { get { return order.BehindMs; } }
        private string token, desired, lastLine;
        private byte[] original, applied;
        private long nextUpdate, backoff, renewAt;
        private bool stopped, disabled;
        private Task pending;
        public string Notice { get; private set; }
        public string Published { get { return lastLine; } }
        public int WaitSeconds
        {
            get
            {
                if (disabled || stopped || desired == lastLine) return 0;
                return (int)Math.Ceiling(Math.Max(0L, backoff - clock()) / 1000d);
            }
        }

        public PersonalStatus(string value, HttpClient testClient = null, Func<long> testClock = null, Func<long> testUtcClock = null)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Any(c => c < 33 || c > 126))
                throw new ArgumentException("Неверный формат токена.");
            token = value;
            clock = testClock ?? (() => Clock.Ms);
            utcClock = testUtcClock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            client = testClient ?? Network.NewClient();
            client.Timeout = TimeSpan.FromSeconds(6);
            client.MaxResponseContentBufferSize = 6 * 1024 * 1024;
            Notice = "Ожидаю строку песни.";
        }

        internal sealed class Reply
        {
            public string settings { get; set; }
            public bool out_of_date { get; set; }
            public double retry_after { get; set; }
        }

        private async Task<Reply> Request(object patch)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = 6 * 1024 * 1024 };
            using (var req = new HttpRequestMessage(patch == null ? HttpMethod.Get : new HttpMethod("PATCH"), Endpoint))
            {
                req.Headers.Add("Authorization", token);
                if (patch != null) req.Content = new StringContent(json.Serialize(patch), Encoding.UTF8, "application/json");
                using (var response = await client.SendAsync(req))
                {
                    int code = (int)response.StatusCode;
                    System.Collections.Generic.IEnumerable<string> left, reset;
                    double secondsToReset;
                    if (response.Headers.TryGetValues("X-RateLimit-Remaining", out left) && left.FirstOrDefault() == "0" &&
                        response.Headers.TryGetValues("X-RateLimit-Reset-After", out reset) &&
                        Double.TryParse(reset.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out secondsToReset) &&
                        secondsToReset > 0 && secondsToReset <= 86400)
                        backoff = Math.Max(backoff, clock() + (long)Math.Ceiling(secondsToReset * 1000));
                    if (code == 429)
                    {
                        int seconds = Math.Max(30, Network.RetrySeconds(response));
                        backoff = Math.Max(backoff, clock() + seconds * 1000L);
                        Reply body = null;
                        try { body = json.Deserialize<Reply>(await response.Content.ReadAsStringAsync()); }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                        if (body != null && body.retry_after > seconds && !Double.IsInfinity(body.retry_after))
                            backoff = Math.Max(backoff, clock() + (long)Math.Ceiling(body.retry_after * 1000));
                        throw new UserNotice("Лимит Discord. Ожидаю разрешённого времени.");
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        if (code < 500) disabled = true;
                        throw new UserNotice("Discord вернул " + code + (disabled ?
                            ". Автообновление остановлено." : ". Повтор через 30 с."));
                    }
                    var result = json.Deserialize<Reply>(await response.Content.ReadAsStringAsync());
                    if (result == null) throw new InvalidDataException();
                    return result;
                }
            }
        }

        internal static string Normalize(string line)
        {
            if (String.IsNullOrWhiteSpace(line)) return null;
            line = line.Trim();
            if (line.Length <= 128) return line;
            int cut = Char.IsHighSurrogate(line[126]) ? 126 : 127;
            return line.Substring(0, cut) + "…";
        }

        public Task Update(string line)
        {
            ordered = false;
            selected = null;
            return Schedule(line);
        }

        public Task UpdateAll(string key, Lyrics lyrics, int position, bool playing)
        {
            if (stopped || disabled) return Task.CompletedTask;
            ordered = true;
            selected = order.Follow(key, lyrics != null && lyrics.Available ? lyrics : null,
                position, playing, clock());
            return Schedule(selected == null ? null : selected.Text);
        }

        private Task Schedule(string line)
        {
            if (stopped || disabled) return Task.CompletedTask;
            desired = Normalize(line);
            if (pending != null && !pending.IsCompleted) return pending;
            long now = clock();
            if (now < backoff) return Task.CompletedTask;
            if (desired != null && lastLine == desired && now < renewAt)
            {
                // Identical consecutive refrains are already visible.
                order.Confirm(selected);
                return Task.CompletedTask;
            }
            if (desired == null ? applied == null : now < nextUpdate) return Task.CompletedTask;
            pending = Apply();
            return pending;
        }

        private async Task Apply()
        {
            try
            {
                Notice = "Проверяю статус в Discord…";
                var response = await Request(null);
                if (clock() < backoff) { Notice = "Ожидаю сброса лимита Discord."; return; }
                var snapshot = new StatusSnapshot(Convert.FromBase64String(response.settings));
                string text = desired;
                var sending = selected;
                if (applied != null && (snapshot.Custom == null || !snapshot.Custom.SequenceEqual(applied)))
                {
                    // Discord may remove our temporary status while a rate limit is active.
                    // Never treat another non-empty status or an early removal as our expiry.
                    long ownExpiry = StatusSnapshot.Expiry(applied);
                    bool expiredAndAbsent = snapshot.Custom == null && ownExpiry > 0 && ownExpiry <= utcClock();
                    if (!expiredAndAbsent)
                    {
                        disabled = true;
                        applied = null;
                        lastLine = null;
                        Notice = "Статус изменён вне Linecast. Автообновление остановлено.";
                        return;
                    }
                    if (text == null)
                    {
                        original = applied = null;
                        lastLine = null;
                        Notice = "Временный статус истёк.";
                        return;
                    }
                }
                if (applied == null && text == null) { Notice = "Ожидаю строку песни."; return; }
                if (applied == null) original = snapshot.Custom;
                long now = utcClock();
                long expiry = StatusSnapshot.Expiry(original);
                byte[] restore = expiry > 0 && expiry <= now ? null : original;
                byte[] value = text == null ? restore : StatusSnapshot.Line(text, now);
                nextUpdate = clock() + (ordered ? OrderedLyrics.MinUpdateMs : 30000);
                var result = await Request(new {
                    settings = Convert.ToBase64String(snapshot.Patch(value)),
                    required_data_version = snapshot.Version
                });
                if (result.out_of_date)
                {
                    backoff = clock() + 30000;
                    Notice = "Настройки изменились. Запись отменена.";
                    return;
                }
                if (text == null)
                {
                    original = applied = null;
                    lastLine = null;
                    Notice = "Прежний статус восстановлен.";
                }
                else
                {
                    applied = value;
                    // Prefer the server's canonical encoding for the next comparison.
                    byte[] returned = StatusSnapshot.ReturnedStatus(result.settings);
                    if (returned != null && StatusSnapshot.Text(returned) == text) applied = returned;
                    lastLine = text;
                    order.Confirm(sending);
                    renewAt = clock() + 50000;
                    Notice = ordered ? "Текст отправлен в личный статус." : "Строка отправлена в личный статус.";
                }
            }
            catch (UserNotice problem) { Notice = problem.Message; backoff = Math.Max(backoff, clock() + 30000); }
            catch (HttpRequestException) { Retry(); }
            catch (TaskCanceledException) { Retry(); }
            catch (Exception)
            {
                disabled = true;
                Notice = "Неизвестный ответ Discord. Автообновление остановлено.";
            }
        }

        private void Retry()
        {
            Notice = "Ошибка связи с Discord. Повтор через 30 с.";
            backoff = clock() + 30000;
        }

        public async Task<string> Stop()
        {
            stopped = true;
            desired = null;
            selected = null;
            try
            {
                if (pending != null) await pending;
                if (applied != null && !disabled && clock() >= backoff) await Apply();
                return applied == null ? null : "Не удалось восстановить личный статус. Проверьте его в Discord.";
            }
            finally { token = null; original = applied = null; client.Dispose(); }
        }
    }
}
