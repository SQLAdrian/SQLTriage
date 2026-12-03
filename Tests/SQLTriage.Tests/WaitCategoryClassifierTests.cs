/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public class WaitCategoryClassifierTests
    {
        // ── Null / empty input ──────────────────────────────────────────

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Classify_NullOrEmpty_ReturnsOther(string? waitType)
        {
            Assert.Equal(WaitCategory.Other, WaitCategoryClassifier.Classify(waitType!));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void IsIdleBenign_NullOrEmpty_ReturnsFalse(string? waitType)
        {
            Assert.False(WaitCategoryClassifier.IsIdleBenign(waitType!));
        }

        // ── Idle / benign waits ─────────────────────────────────────────

        [Theory]
        [InlineData("CHECKPOINT_QUEUE")]
        [InlineData("LAZYWRITER_SLEEP")]
        [InlineData("XE_DISPATCHER_WAIT")]
        [InlineData("REQUEST_FOR_DEADLOCK_SEARCH")]
        [InlineData("SQLTRACE_WAIT_ENTRIES")]
        [InlineData("WAITFOR")]
        public void Classify_KnownBenign_ReturnsIdleBenign(string waitType)
        {
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("CHECKPOINT_QUEUE")]
        [InlineData("LAZYWRITER_SLEEP")]
        [InlineData("WAITFOR")]
        [InlineData("XE_FILE_TARGET_TVF")]   // added 2026-09-27, lane live-pain-now (REV §3 H2)
        [InlineData("XE_LIVE_TARGET_TVF")]
        [InlineData("PREEMPTIVE_XE_DISPATCHER")]   // added 2026-10-12, lane live-wait-stats (corpus list, ruling R1)
        public void IsIdleBenign_KnownBenign_ReturnsTrue(string waitType)
        {
            Assert.True(WaitCategoryClassifier.IsIdleBenign(waitType));
        }

        // Lane live-pain-now, stage D (2026-09-28): PVS_PREALLOCATE read 613 to 1,010 ms/s on the idle default
        // instance and is on the published ignore lists; PVS_CLEANUP_LOCK is a real wait and must stay non-idle.
        // Lane live-wait-stats (2026-10-12): the one SQL rendering of the canonical list. Every name, once,
        // N-prefixed, ordinal order, nothing else; the column is the caller's.
        [Fact]
        public void IdleWaitsNotInSql_renders_exactly_the_set()
        {
            var sql = WaitCategoryClassifier.IdleWaitsNotInSql("w.wait_type");
            Assert.StartsWith("w.wait_type NOT IN (N'", sql);
            Assert.EndsWith("')", sql);
            var inner = sql.Substring("w.wait_type NOT IN (".Length, sql.Length - "w.wait_type NOT IN (".Length - 1);
            var names = inner.Split(',').Select(s => { Assert.StartsWith("N'", s); Assert.EndsWith("'", s); return s[2..^1]; }).ToList();
            Assert.Equal(WaitCategoryClassifier.BenignWaitTypes.OrderBy(n => n, StringComparer.Ordinal), names);
            Assert.Equal(94, names.Count);
            Assert.Equal("wait_type NOT IN (N'", WaitCategoryClassifier.IdleWaitsNotInSql().Substring(0, 20));
            Assert.Throws<ArgumentException>(() => WaitCategoryClassifier.IdleWaitsNotInSql(" "));
        }

        [Fact]
        public void PVS_PREALLOCATE_is_idle_and_PVS_CLEANUP_LOCK_is_not()
        {
            Assert.True(WaitCategoryClassifier.IsIdleBenign("PVS_PREALLOCATE"));
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("PVS_PREALLOCATE"));
            Assert.False(WaitCategoryClassifier.IsIdleBenign("PVS_CLEANUP_LOCK"));
            Assert.NotEqual(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("PVS_CLEANUP_LOCK"));
        }

        [Fact]
        public void IsIdleBenign_IsCaseInsensitive()
        {
            Assert.True(WaitCategoryClassifier.IsIdleBenign("checkpoint_queue"));
            Assert.True(WaitCategoryClassifier.IsIdleBenign("Checkpoint_Queue"));
        }

        // ── Prefix-matched categories ───────────────────────────────────

        [Theory]
        [InlineData("PAGEIOLATCH_SH")]
        [InlineData("PAGEIOLATCH_EX")]
        [InlineData("PAGEIOLATCH_UP")]
        public void Classify_PageIoLatch_ReturnsIo(string waitType)
        {
            Assert.Equal(WaitCategory.Io, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("PAGELATCH_SH")]
        [InlineData("PAGELATCH_EX")]
        [InlineData("PAGELATCH_UP")]
        public void Classify_PageLatch_ReturnsBuffer(string waitType)
        {
            // PAGELATCH_* (no IO) is in-memory buffer contention, distinct from PAGEIOLATCH_*
            Assert.Equal(WaitCategory.Buffer, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("LATCH_SH")]
        [InlineData("LATCH_EX")]
        public void Classify_NonBufferLatch_ReturnsLatch(string waitType)
        {
            Assert.Equal(WaitCategory.Latch, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("LCK_M_S")]
        [InlineData("LCK_M_X")]
        [InlineData("LCK_M_IX")]
        public void Classify_LockWait_ReturnsLock(string waitType)
        {
            Assert.Equal(WaitCategory.Lock, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("WRITELOG")]
        [InlineData("BACKUPIO")]
        [InlineData("BACKUPBUFFER")]
        public void Classify_LogAndBackupIo_ReturnsIo(string waitType)
        {
            Assert.Equal(WaitCategory.Io, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("HADR_SYNC_COMMIT")]
        // PREEMPTIVE_HADR_LEASE_MECHANISM was the prefix arm's example until 2026-10-12, when the corpus list made it
        // idle (lane live-wait-stats, ruling R1). The arm is name-agnostic, so a synthetic name exercises it.
        [InlineData("PREEMPTIVE_HADR_PREFIX_ARM_PROBE")]
        [InlineData("DBMIRROR_SEND")]
        public void Classify_ReplicationFamilies_ReturnsReplication(string waitType)
        {
            Assert.Equal(WaitCategory.Replication, WaitCategoryClassifier.Classify(waitType));
        }

        // ── Exact-match categories ──────────────────────────────────────

        [Theory]
        [InlineData("SOS_SCHEDULER_YIELD")]
        [InlineData("CXPACKET")]
        [InlineData("CXCONSUMER")]
        [InlineData("THREADPOOL")]
        public void Classify_CpuFamily_ReturnsCpu(string waitType)
        {
            Assert.Equal(WaitCategory.Cpu, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("ASYNC_IO_COMPLETION")]
        [InlineData("IO_COMPLETION")]
        [InlineData("IO_QUEUE_LIMIT")]
        public void Classify_IoFamily_ReturnsIo(string waitType)
        {
            Assert.Equal(WaitCategory.Io, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("RESOURCE_SEMAPHORE")]
        [InlineData("RESOURCE_SEMAPHORE_QUERY_COMPILE")]
        [InlineData("CMEMTHREAD")]
        [InlineData("SLEEP_BPOOL_STEAL")]   // was Other until 2026-09-27, lane live-pain-now
        public void Classify_MemoryFamily_ReturnsMemory(string waitType)
        {
            Assert.Equal(WaitCategory.Memory, WaitCategoryClassifier.Classify(waitType));
        }

        [Theory]
        [InlineData("ASYNC_NETWORK_IO")]
        [InlineData("NET_WAITFOR_PACKET")]
        public void Classify_NetworkFamily_ReturnsNetwork(string waitType)
        {
            Assert.Equal(WaitCategory.Network, WaitCategoryClassifier.Classify(waitType));
        }

        // ── Unknown / catch-all ─────────────────────────────────────────

        [Theory]
        [InlineData("SOMETHING_UNKNOWN")]
        [InlineData("MADE_UP_WAIT_TYPE")]
        public void Classify_Unknown_ReturnsOther(string waitType)
        {
            Assert.Equal(WaitCategory.Other, WaitCategoryClassifier.Classify(waitType));
        }

        // ── Cascade / precedence guarantees ─────────────────────────────

        [Fact]
        public void Classify_BenignBeatsExactMatch()
        {
            // EXECSYNC sat in BOTH the benign set AND the CPU-family switch until 2026-10-12 (lane live-wait-stats,
            // ruling R1: keep it idle, delete the dead arm). Benign is checked first, so it was always IdleBenign;
            // a prefix-family name in the set must beat its prefix arm the same way.
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("EXECSYNC"));
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("PREEMPTIVE_HADR_LEASE_MECHANISM"));
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("HADR_FABRIC_CALLBACK"));
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("DBMIRROR_DBM_MUTEX"));
        }

        [Fact]
        public void Classify_PageIoLatchPrefix_BeatsPageLatchPrefix()
        {
            // Guard against accidentally reordering the prefix checks so PAGELATCH_
            // matches the start of PAGEIOLATCH_. PAGEIOLATCH_ must classify as Io.
            Assert.Equal(WaitCategory.Io, WaitCategoryClassifier.Classify("PAGEIOLATCH_SH"));
            Assert.Equal(WaitCategory.Buffer, WaitCategoryClassifier.Classify("PAGELATCH_SH"));
        }

        // ── Case sensitivity of Classify ────────────────────────────────

        [Fact]
        public void Classify_PrefixesAreCaseSensitive()
        {
            // The prefix branches use StringComparison.Ordinal — lowercase input
            // does NOT match. Documented behaviour; locking in via test so a future
            // change to case-insensitive matching is a conscious decision.
            Assert.Equal(WaitCategory.Other, WaitCategoryClassifier.Classify("pageiolatch_sh"));
        }

        [Fact]
        public void Classify_BenignSetIsCaseInsensitive()
        {
            // BenignWaitTypes uses StringComparer.OrdinalIgnoreCase, so this path
            // tolerates lowercase. Pinning so the set comparer isn't changed by mistake.
            Assert.Equal(WaitCategory.IdleBenign, WaitCategoryClassifier.Classify("checkpoint_queue"));
        }

        // ── BenignWaitTypes set sanity ──────────────────────────────────

        [Fact]
        public void BenignWaitTypes_ContainsExpectedAnchorEntries()
        {
            // Sanity check: the set should contain a handful of well-known idle waits.
            // Catches accidental wipe-outs of the static initialiser.
            Assert.Contains("CHECKPOINT_QUEUE", WaitCategoryClassifier.BenignWaitTypes);
            Assert.Contains("LAZYWRITER_SLEEP", WaitCategoryClassifier.BenignWaitTypes);
            Assert.Contains("WAITFOR", WaitCategoryClassifier.BenignWaitTypes);
            Assert.Contains("XE_DISPATCHER_WAIT", WaitCategoryClassifier.BenignWaitTypes);
        }
    }
}
