/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Pins the session-safety preamble applied to production reads (SqlSessionSafety.BuildPrefix), which was
    /// previously asserted only in a comment. This class runs on both profiles. The fix-engine seams it once also
    /// pinned (the @ForChangeControl substitution and the GO batch splitter) moved to <c>SqlSafetyTestsPremium</c> (Gated\, full only)
    /// in lane service-first-u5c, because the community build no longer compiles the types they bind.
    /// </summary>
    public class SqlSafetyTests
    {
        // ── Session safety preamble ─────────────────────────────────────────

        [Fact]
        public void SessionSafety_DefaultPrefix_CarriesBothControls()
        {
            var prefix = SqlSessionSafety.BuildPrefix();

            Assert.Contains("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;", prefix);
            Assert.Contains("SET LOCK_TIMEOUT 5000;", prefix);
            Assert.Contains("SET ANSI_WARNINGS ON;", prefix);
        }

        [Fact]
        public void SessionSafety_NegativeLockTimeout_LeavesServerDefault()
        {
            var prefix = SqlSessionSafety.BuildPrefix(readUncommitted: true, lockTimeoutMs: -1);

            Assert.DoesNotContain("SET LOCK_TIMEOUT", prefix);
            Assert.Contains("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;", prefix);
        }

        /// <summary>Lane bundle-alert-round-trips (critic C3a): with READ UNCOMMITTED off the prefix SETS READ COMMITTED
        /// explicitly. It used to omit the isolation SET, so a session reused from SqlClient's pool kept whatever level
        /// its previous borrower left, because the pool's reset does not restore the isolation level (PROVED, brief F3;
        /// re-proved live by SqlConnectionPoolNativeResetLiveTests). Both branches must set a level.</summary>
        [Fact]
        public void SessionSafety_ReadUncommittedOff_SetsReadCommittedExplicitly()
        {
            var prefix = SqlSessionSafety.BuildPrefix(readUncommitted: false, lockTimeoutMs: 5000);

            Assert.DoesNotContain("READ UNCOMMITTED", prefix);
            Assert.Contains("SET TRANSACTION ISOLATION LEVEL READ COMMITTED;", prefix);
            Assert.Contains("SET LOCK_TIMEOUT 5000;", prefix);
        }

        [Theory]
        [InlineData(true, 5000)]
        [InlineData(true, -1)]
        [InlineData(false, 5000)]
        [InlineData(false, -1)]
        public void SessionSafety_EveryBranchSetsAnIsolationLevel(bool readUncommitted, int lockTimeoutMs)
        {
            var prefix = SqlSessionSafety.BuildPrefix(readUncommitted, lockTimeoutMs);
            Assert.Contains("SET TRANSACTION ISOLATION LEVEL ", prefix);
            Assert.Equal(1, prefix.Split("SET TRANSACTION ISOLATION LEVEL ").Length - 1);
        }

    }
}
