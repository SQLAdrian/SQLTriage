/* In the name of God, the Merciful, the Compassionate */

// Lane resource-history-capture (2026-11-20; meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step1-resource-history-capture.md,
// sections 4 and 5). The app-side shredder of SQL Server's own per-minute CPU records (sys.dm_os_ring_buffers,
// RING_BUFFER_SCHEDULER_MONITOR). The server sends the record as TEXT; no XML method runs on the monitored server (R4).
//
// INVARIANTS held here (R1-R3): a stored figure is the figure the server sent (no clamp, no average); a record that cannot
// be read is skipped, never zeroed; a ring record is stored once (R3). INSIDE ONE SQL SERVER RUN a record is recognised by
// its OWN ring timestamp: it is new only when that timestamp is above the stored mark (cpu_ring_mark: the run last read and
// the highest timestamp it saw), so a server clock stepped forward or back never stores a record twice (C13, C14, C10).
// ONE LIMIT, accepted and on the record (gate re-check N1): the mark is the LAST WRITE's highest timestamp. When two
// processes share one store and the older read commits second, the mark moves back, and the next read can store the
// records between the two marks a second time (after a clock step, or when a record's second flips). The desktop defers
// to the service, so it takes a race of milliseconds. A mark that only rises was NOT chosen: it would drop records for
// as long as a VM reverted to a memory snapshot runs below its old mark.
// When the run is not known (no run id, C16), has changed (a restart, C15) or has no mark yet (C17), the fallback is the
// 30 s rule: new only when its second is more than 30 s after the newest one already stored for that server (C4, C7).
// Fixtures: CpuRingRecordTests (real record texts captured from `.`, OLD2017 and NEW2022) and CpuHistoryStoreTests.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace SQLTriage.Data.Services
{
    /// <summary>One stored CPU minute: the record's own second (UTC), SQL Server's share and the machine's idle share, as
    /// the server sent them, and the record's own ring timestamp (<see cref="RingMs"/>, ms since the machine started; the
    /// mark compares it, never stored per row). <see cref="IdlePct"/> is null when the server is Linux (C11) or the record
    /// carried none.</summary>
    internal readonly record struct CpuSample(DateTime SampleUtc, int SqlPct, int? IdlePct, long RingMs);

    /// <summary>A server's stored mark (table cpu_ring_mark): the SQL Server run last read (sqlserver_start_time and
    /// sqlserver_start_time_ms_ticks) and the highest ring timestamp that read saw.</summary>
    internal sealed record CpuRingMark(string RunId, long RingMs);

    /// <summary>What one read's ring rows shred to: the samples oldest first, and how many rows were skipped (C8, C9).</summary>
    internal sealed record CpuShred(IReadOnlyList<CpuSample> Samples, int Skipped);

    internal static class CpuRingRecord
    {
        /// <summary>C4/C7/C10: a record is new only when its second is MORE than this after the newest one already stored
        /// (and after the last one accepted in the same read). Records are 60,051 to 60,371 ms apart (brief section 3).</summary>
        internal static readonly TimeSpan NewAfter = TimeSpan.FromSeconds(30);

        private static readonly XmlReaderSettings ReaderSettings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        /// <summary>
        /// Reads ProcessUtilization (SQL Server's CPU %) and SystemIdle (the machine's idle %) from one record's text.
        /// False when the text is null, does not parse, has no SystemHealth element, or has no whole-number
        /// ProcessUtilization (C8). <paramref name="idlePct"/> is null when SystemHealth carries no SystemIdle.
        /// </summary>
        internal static bool TryParse(string? recordText, out int sqlPct, out int? idlePct)
        {
            sqlPct = 0;
            idlePct = null;
            if (string.IsNullOrWhiteSpace(recordText)) return false;
            XElement root;
            try
            {
                using var reader = XmlReader.Create(new StringReader(recordText), ReaderSettings);
                root = XElement.Load(reader);
            }
            catch (XmlException)
            {
                return false;
            }
            var health = root.DescendantsAndSelf("SystemHealth").FirstOrDefault();
            if (health is null || !TryInt(health.Element("ProcessUtilization"), out var process)) return false;
            sqlPct = process;
            idlePct = TryInt(health.Element("SystemIdle"), out var idle) ? idle : null;
            return true;
        }

        private static bool TryInt(XElement? e, out int value)
        {
            value = 0;
            return e is not null && int.TryParse(e.Value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Shreds one read's ring rows (C5): each record's second = the batch's UTC now minus (ms_ticks - timestamp) ms, cut
        /// to the second. A row whose timestamp is later than ms_ticks (C9) or whose text does not read (C8) is skipped and
        /// counted. On Linux (C11) the idle figure is dropped. The result is oldest first.
        /// </summary>
        internal static CpuShred Shred(DateTime batchUtcNow, long msTicks, bool isLinux, IEnumerable<(long Timestamp, string? Record)> rows)
        {
            var now = DateTime.SpecifyKind(batchUtcNow, DateTimeKind.Utc);
            var samples = new List<CpuSample>();
            var skipped = 0;
            foreach (var (timestamp, record) in rows)
            {
                if (timestamp > msTicks || timestamp < 0) { skipped++; continue; }
                if (!TryParse(record, out var sql, out var idle)) { skipped++; continue; }
                var at = now.AddMilliseconds(-(msTicks - timestamp));
                var second = new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                samples.Add(new CpuSample(second, sql, isLinux ? null : idle, timestamp));
            }
            return new CpuShred(samples.OrderBy(s => s.SampleUtc).ToList(), skipped);
        }

        /// <summary>
        /// From samples oldest first, the ones to store (R3). THE MARK (C13, C14, C10, C12): when <paramref name="mark"/>
        /// exists, <paramref name="runId"/> is not empty and the mark's run equals it (ordinal), a sample is new when its
        /// <see cref="CpuSample.RingMs"/> is above the mark's and above the last one accepted here; the 30 s rule is not
        /// applied. Otherwise THE 30 s RULE (C4, C7, C15, C16, C17): each more than <see cref="NewAfter"/> after
        /// <paramref name="newestStored"/> and after the last one accepted here. The mark and the newest second are read
        /// from the store in the write's own transaction (R6). Guards: CpuHistoryStoreTests (C13 to C18 and the C4, C10,
        /// C12 rows) and CpuRingRecordTests.
        /// </summary>
        internal static List<CpuSample> SelectNew(IEnumerable<CpuSample> oldestFirst, DateTime? newestStored,
            CpuRingMark? mark = null, string? runId = null)
        {
            var accepted = new List<CpuSample>();
            if (mark is not null && !string.IsNullOrEmpty(runId) && string.Equals(mark.RunId, runId, StringComparison.Ordinal))
            {
                var lastMs = mark.RingMs;
                foreach (var s in oldestFirst)
                {
                    if (s.RingMs <= lastMs) continue;
                    accepted.Add(s);
                    lastMs = s.RingMs;
                }
                return accepted;
            }
            var last = newestStored;
            foreach (var s in oldestFirst)
            {
                if (last is { } l && s.SampleUtc - l <= NewAfter) continue;
                accepted.Add(s);
                last = s.SampleUtc;
            }
            return accepted;
        }

        /// <summary>The stored key of a sample's second: yyyy-MM-ddTHH:mm:ssZ (fixed width, so keys sort as times).</summary>
        internal static string SecondKey(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH':'mm':'ss'Z'", CultureInfo.InvariantCulture);

        /// <summary>The stored key of a sample's hour: yyyy-MM-ddTHH:00:00Z.</summary>
        internal static string HourKey(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH':00:00Z'", CultureInfo.InvariantCulture);

        /// <summary>The stored key of a sample's UTC day: yyyy-MM-dd.</summary>
        internal static string DayKey(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        internal static DateTime ParseKey(string key) =>
            DateTime.Parse(key, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    }
}
