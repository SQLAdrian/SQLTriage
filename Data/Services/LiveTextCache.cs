/* In the name of God, the Merciful, the Compassionate */

// Lane live-sessions-timeline-lanes (step 2b of the Live Sessions timeline, 2026-11-21; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md, section 4.4 with critic rulings F10, S5,
// X5). One server's statement-text cache, owned by its LiveSessionSampler loop.
//
// INVARIANTS held here:
//  U2  a key's text is fetched once while the key stays cached: a key is "wanted" only while it has no entry; a NULL text
//      (the plan left the server's cache, row T4) and three failed fetches (rows T5, T16) are stored as fixed phrases and so
//      are never fetched again while cached.
//  U3  text lives in this object only: no member writes it anywhere, and nothing here logs. Dropped by Clear when the last
//      subscriber leaves (row T11).
//  T9  the estimate (2 x length + TextCacheEntryOverhead an entry) stays under LiveSampleMath.TextCacheByteCap; the least
//      recently SEEN key (Seen: in a sample) leaves first, never the one just stored.
// Tests: LiveSampleMathTests (T rows), LiveSampleRingBytesTests.T9_the_text_cache_estimate_is_within_25_percent_at_its_cap.

using System;
using System.Collections.Generic;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    internal sealed class LiveTextCache
    {
        /// <summary>Row T4: what a key whose handle came back with no text is stored as.</summary>
        public const string NoLongerCachedText = "text no longer cached on the server";

        public const string NotReadText = "text not read";

        /// <summary>A key whose fetch failed is tried again at the next tick, at most this many times in all.</summary>
        public const int MaxFailures = 3;

        private sealed class Entry
        {
            public Entry(string text, long seen) { Text = text; LastSeen = seen; }
            public string Text { get; }
            public long LastSeen { get; set; }
        }

        private readonly object _lock = new();
        private readonly Dictionary<LiveStatementKey, Entry> _entries = new();
        private readonly Dictionary<LiveStatementKey, int> _failures = new();
        private readonly long _cap;
        private long _bytes;
        private long _clock;

        public LiveTextCache(long capBytes = LiveSampleMath.TextCacheByteCap) { _cap = capBytes; }

        /// <summary>One entry's estimated bytes (T9).</summary>
        public static long BytesOf(string text) => 2L * text.Length + LiveSampleMath.TextCacheEntryOverhead;

        public long EstimatedBytes { get { lock (_lock) return _bytes; } }

        public int Count { get { lock (_lock) return _entries.Count; } }

        /// <summary>The text, a fixed phrase (T4, T5), or null while it is not read yet.</summary>
        public string? Get(LiveStatementKey key)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            lock (_lock) return _entries.TryGetValue(key, out var e) ? e.Text : null;
        }

        /// <summary>The keys of one sample: they become the most recently seen.</summary>
        public void Seen(IEnumerable<LiveStatementKey> keys)
        {
            lock (_lock)
            {
                _clock++;
                foreach (var k in keys)
                    if (_entries.TryGetValue(k, out var e)) e.LastSeen = _clock;
            }
        }

        /// <summary>Up to <paramref name="max"/> distinct keys of <paramref name="keys"/> with no entry yet, in order (T3).</summary>
        public List<LiveStatementKey> Wanted(IEnumerable<LiveStatementKey> keys, int max)
        {
            var wanted = new List<LiveStatementKey>();
            var seen = new HashSet<LiveStatementKey>();
            lock (_lock)
                foreach (var k in keys)
                {
                    if (wanted.Count >= max) break;
                    if (_entries.ContainsKey(k) || !seen.Add(k)) continue;
                    wanted.Add(k);
                }
            return wanted;
        }

        /// <summary>Stores a key's text (already cut and truncated by the caller, T10).</summary>
        public void Store(LiveStatementKey key, string text)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (text == null) throw new ArgumentNullException(nameof(text));
            lock (_lock)
            {
                _failures.Remove(key);
                Put(key, text);
            }
        }

        /// <summary>Row T4.</summary>
        public void StoreNoLongerCached(LiveStatementKey key) => Store(key, NoLongerCachedText);

        /// <summary>A failed fetch of <paramref name="key"/>: after <see cref="MaxFailures"/> it is stored as <see cref="NotReadText"/>.</summary>
        public void Fail(LiveStatementKey key)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            lock (_lock)
            {
                if (_entries.ContainsKey(key)) return;
                var n = (_failures.TryGetValue(key, out var f) ? f : 0) + 1;
                if (n >= MaxFailures) { _failures.Remove(key); Put(key, NotReadText); }
                else _failures[key] = n;
            }
        }

        /// <summary>How many times <paramref name="key"/> failed so far (for tests).</summary>
        internal int FailuresOf(LiveStatementKey key) { lock (_lock) return _failures.TryGetValue(key, out var f) ? f : 0; }

        /// <summary>Row T11: everything is dropped.</summary>
        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
                _failures.Clear();
                _bytes = 0;
            }
        }

        private void Put(LiveStatementKey key, string text)
        {
            if (_entries.TryGetValue(key, out var old)) _bytes -= BytesOf(old.Text);
            _entries[key] = new Entry(text, ++_clock);
            _bytes += BytesOf(text);
            while (_bytes > _cap && _entries.Count > 1)
            {
                LiveStatementKey? oldest = null;
                long min = long.MaxValue;
                foreach (var kv in _entries)
                    if (!ReferenceEquals(kv.Key, key) && !kv.Key.Equals(key) && kv.Value.LastSeen < min) { min = kv.Value.LastSeen; oldest = kv.Key; }
                if (oldest == null) break;
                _bytes -= BytesOf(_entries[oldest].Text);
                _entries.Remove(oldest);
            }
        }
    }
}
