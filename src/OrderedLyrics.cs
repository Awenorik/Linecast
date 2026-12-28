using System;

namespace Linecast
{
    // Keep an index into the timed text instead of queuing one item per UI tick.
    // Advancing the index requires confirmation of the exact outstanding entry.
    internal sealed class OrderedLyrics
    {
        // A floor between different lyrics, not a timer that republishes a held line.
        internal const int MinUpdateMs = 2000;
        internal sealed class Entry
        {
            public string Text;
            public int NextRow, NextOffset;
        }

        private string trackKey;
        private Lyrics source;
        private int row, offset, anchor, previousPosition;
        private long previousTick;
        private bool advancing;
        private Entry waiting, shown;

        public int BehindMs { get; private set; }

        public Entry Follow(string key, Lyrics lyrics, int ms, bool playing, long now)
        {
            long expected = previousPosition + (advancing ? now - previousTick : 0);
            bool restart = key != trackKey || key == null || Math.Abs(ms - expected) > 1800 ||
                (ms < 1200 && previousPosition > ms + 1000);
            if (restart || source != lyrics)
            {
                if (restart || source != null) anchor = ms;
                source = lyrics;
                row = source == null ? 0 : Math.Max(0, source.IndexAt(anchor));
                offset = 0;
                waiting = shown = null;
                trackKey = key;
            }
            advancing = playing;
            previousPosition = ms;
            previousTick = now;
            BehindMs = 0;
            if (!playing || source == null) return null;
            // Do not drain an old queue after a server cooldown. The playback
            // position is authoritative; drop unsent entries of expired cues.
            // Alternate lines sharing the present timestamp may still be sent.
            int current = source.IndexAt(ms);
            if (current >= 0 && row < current)
            {
                row = current;
                offset = 0;
                waiting = shown = null;
            }
            while (row < source.Count && source.Line(row).Length == 0) row++;
            if (row >= source.Count || source.Start(row) > ms)
                return source.At(ms) == null ? null : shown;
            BehindMs = 0; // A held current cue is not queue lag.
            if (waiting == null) waiting = CurrentEntry();
            return waiting;
        }

        private Entry CurrentEntry()
        {
            // Read only the active cue; its remaining fragments are sent
            // only while that same cue remains current.
            string text = source.Line(row);
            int take = text.Length - offset;
            if (take > 128)
            {
                take = Char.IsHighSurrogate(text[offset + 127]) ? 127 : 128;
                int space = text.LastIndexOf(' ', offset + take - 1, take);
                if (space > offset + 64) take = space - offset;
            }
            int next = offset + take;
            while (next < text.Length && Char.IsWhiteSpace(text[next])) next++;
            return new Entry {
                Text = text.Substring(offset, take),
                NextRow = next == text.Length ? row + 1 : row,
                NextOffset = next == text.Length ? 0 : next
            };
        }

        public void Confirm(Entry sent)
        {
            if (sent == null || sent != waiting) return;
            row = sent.NextRow;
            offset = sent.NextOffset;
            shown = sent;
            waiting = null;
        }
    }
}
