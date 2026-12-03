/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// XeRingCoverage, the one rule for "can this ring_buffer target be fully seen" (lane bundle-xe-ring-buffer-panels, I-1, I-3,
    /// F12). Fixture headers are the shapes measured on 2026-10-26: system_health on OLD2017 read truncated="1"
    /// totalEventsProcessed="15949" eventCount="2589" (b01-fields-OLD2017.out); the critic's 20,000-event capture read
    /// truncated="1" totalEventsProcessed="20002" eventCount="5000" (critic p14).
    /// </summary>
    public sealed class XeRingCoverageTests
    {
        private const string Truncated = "<RingBufferTarget truncated=\"1\" processingTime=\"4836\" totalEventsProcessed=\"15949\" eventCount=\"2589\" droppedCount=\"0\" memoryUsed=\"4192681\"></RingBufferTarget>";
        private const string WrappedOnly = "<RingBufferTarget truncated=\"0\" totalEventsProcessed=\"20002\" eventCount=\"5000\" droppedCount=\"0\"></RingBufferTarget>";
        private const string Clean = "<RingBufferTarget truncated=\"0\" totalEventsProcessed=\"2004\" eventCount=\"2004\" droppedCount=\"0\"><event name=\"x\" /></RingBufferTarget>";

        [Fact]
        public void A_truncated_ring_hides_its_newest_events()
        {
            var h = XeRingCoverage.Parse(Truncated)!;
            Assert.True(h.Truncated);
            Assert.True(h.Blind);
            Assert.Equal(CannotSeeText.RingBufferFullNewestHidden, XeRingCoverage.CannotSeeSentence(h));
        }

        [Fact]
        public void A_wrapped_ring_lost_its_oldest_events()
        {
            var h = XeRingCoverage.Parse(WrappedOnly)!;
            Assert.False(h.Truncated);
            Assert.True(h.Wrapped);
            Assert.Equal(CannotSeeText.RingBufferWrappedOldestLost, XeRingCoverage.CannotSeeSentence(h));
        }

        [Fact]
        public void A_clean_ring_is_fully_seen_and_a_non_ring_document_is_not_judged()
        {
            Assert.Null(XeRingCoverage.CannotSeeSentence(XeRingCoverage.Parse(Clean)));
            Assert.Null(XeRingCoverage.Parse("<HistogramTarget truncated=\"0\" />"));
            Assert.Null(XeRingCoverage.Parse(null));
            Assert.Null(XeRingCoverage.FromValues(null, null, null));
            Assert.True(XeRingCoverage.FromValues(0, 5000, 20002)!.Wrapped);
        }
    }

    /// <summary>
    /// BlockingForensicsService's ring fallback (lane bundle-xe-ring-buffer-panels M3 #5): it reads the RingBufferTarget header
    /// and returns the cannot-see sentence instead of silently missing the newest deadlocks.
    /// </summary>
    public sealed class BlockingForensicsRingCoverageTests
    {
        [Fact]
        public void The_fallback_names_a_truncated_or_wrapped_ring_and_is_silent_on_a_clean_one()
        {
            Assert.Equal(CannotSeeText.RingBufferFullNewestHidden, BlockingForensicsService.CoverageOf(XeRingCoverage.FromValues(1, 2589, 15949)));
            Assert.Equal(CannotSeeText.RingBufferWrappedOldestLost, BlockingForensicsService.CoverageOf(XeRingCoverage.FromValues(0, 5000, 20002)));
            Assert.Null(BlockingForensicsService.CoverageOf(XeRingCoverage.FromValues(0, 12, 12)));
        }

        [Fact]
        public void An_all_null_ring_header_is_not_reachable_never_a_bare_zero()
        {
            // B3-2: no ring target (system_health stopped): @td is NULL, the header row is NULL, NULL, NULL.
            var header = XeRingCoverage.FromValues(null, null, null);
            Assert.Null(header);
            var sentence = BlockingForensicsService.CoverageOf(header);
            Assert.Equal(CannotSeeText.Describe(CannotSeeState.NotReachable, "the system_health ring buffer"), sentence);
            Assert.StartsWith("Cannot see - the system_health ring buffer could not be opened.", sentence);
        }

        [Fact]
        public void The_fallback_sql_reads_the_three_header_attributes_first()
        {
            // TRIPWIRE over characters (CLAUDE.md rule 2b): the reader maps result set 1 columns 0-2 to these three attributes.
            var sql = BlockingForensicsService.DeadlockRingBufferSql;
            var i1 = sql.IndexOf("RingBufferTarget/@truncated", StringComparison.Ordinal);
            var i2 = sql.IndexOf("RingBufferTarget/@eventCount", StringComparison.Ordinal);
            var i3 = sql.IndexOf("RingBufferTarget/@totalEventsProcessed", StringComparison.Ordinal);
            var rows = sql.IndexOf("xml_deadlock_report", StringComparison.Ordinal);
            Assert.True(i1 > 0 && i2 > i1 && i3 > i2 && rows > i3, "header attributes must be selected in order before the rows");
            Assert.NotNull(AlertQueryCensusSource.Parse(sql, out var errors));
            Assert.Empty(errors);
        }
    }
}
