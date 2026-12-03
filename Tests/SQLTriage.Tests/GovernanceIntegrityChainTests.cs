/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT I-M1 (lane bundle-governance-history-honesty, M1): an integrity verification of governance-history.db
    /// that could not complete says so (<see cref="GovernanceHistoryService.IntegrityBroken"/> == null); it never leaves the
    /// service looking verified, and it never poisons the next write's chain link. The app's own retention never reads as
    /// tampering: report_integrity is not purged, and a chain whose head was purged by an older build reports
    /// could-not-verify-the-head (<see cref="GovernanceHistoryService.IntegrityHeadUnverifiable"/>), not a violation.
    /// A real edit of a stored link is still reported. Each fix has a mutation in the lane's lane-check run.
    /// </summary>
    public class GovernanceIntegrityChainTests
    {
        [Fact]
        public void A_verification_that_cannot_read_the_chain_is_could_not_verify_and_the_next_write_links_to_the_stored_tail()
        {
            WithDir(dir =>
            {
                using (var first = New(dir))
                {
                    Assert.False(first.IntegrityBroken);   // an empty chain verified
                    first.RecordGovernanceScore("SRV1", Score(80));
                }

                Exec(dir, "ALTER TABLE report_integrity RENAME COLUMN chain_hash TO chain_hash_hidden;");
                using var second = New(dir);              // the constructor's verification throws: no chain_hash column
                Assert.Null(second.IntegrityBroken);

                Exec(dir, "ALTER TABLE report_integrity RENAME COLUMN chain_hash_hidden TO chain_hash;");
                second.RecordGovernanceScore("SRV1", Score(70));
                var violations = second.VerifyIntegrityChain();

                // Before the fix the second write linked from "" (the in-memory tail the failed verification never set):
                // two violations at record 2, the app's own read failure reported as tampering.
                Assert.True(violations.Count == 0, string.Join(" | ", violations.Select(v => $"{v.IntegrityId}: {v.Message}")));
                Assert.False(second.IntegrityBroken);
                Assert.Equal(2L, IntegrityRows(dir));
            });
        }

        [Fact]
        public void A_reverification_that_fails_after_a_good_one_is_could_not_verify_not_the_old_answer()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordGovernanceScore("SRV1", Score(80));
                svc.RecordGovernanceScore("SRV1", Score(70));
                // A good verification whose head is unverifiable (the oldest link was removed), so BOTH properties hold
                // an answer the failed verification below must not leave standing.
                Exec(dir, "DELETE FROM report_integrity WHERE id = (SELECT MIN(id) FROM report_integrity);");
                Assert.Empty(svc.VerifyIntegrityChain());
                Assert.False(svc.IntegrityBroken);
                Assert.True(svc.IntegrityHeadUnverifiable);

                Exec(dir, "ALTER TABLE report_integrity RENAME COLUMN chain_hash TO chain_hash_hidden;");
                svc.VerifyIntegrityChain();
                Assert.Null(svc.IntegrityBroken);
                Assert.False(svc.IntegrityHeadUnverifiable);

                Exec(dir, "ALTER TABLE report_integrity RENAME COLUMN chain_hash_hidden TO chain_hash;");
                Assert.Empty(svc.VerifyIntegrityChain());
                Assert.False(svc.IntegrityBroken);
                Assert.True(svc.IntegrityHeadUnverifiable);
            });
        }

        [Fact]
        public void The_retention_purge_keeps_the_integrity_chain_and_it_still_verifies()
        {
            WithDir(dir =>
            {
                using var svc = New(dir, retentionDays: 90);
                svc.RecordGovernanceScore("SRV1", Score(80));
                svc.RecordGovernanceScore("SRV1", Score(70));
                Exec(dir, "UPDATE report_integrity SET recorded_at = datetime('now', '-100 days') WHERE id = (SELECT MIN(id) FROM report_integrity);");

                svc.PurgeOldRecords();

                Assert.Equal(2L, IntegrityRows(dir));
                Assert.Empty(svc.VerifyIntegrityChain());
                Assert.False(svc.IntegrityBroken);
                Assert.False(svc.IntegrityHeadUnverifiable);
            });
        }

        [Fact]
        public void The_one_time_legacy_offset_sweep_never_removes_a_link_of_the_chain()
        {
            WithDir(dir =>
            {
                using (var first = New(dir))
                {
                    first.RecordGovernanceScore("SRV1", Score(80));
                    first.RecordGovernanceScore("SRV1", Score(70));
                    first.RecordGovernanceScore("SRV1", Score(60));
                }
                // Re-arm the once-per-install sweep and give a MIDDLE link the legacy '+00:00' timestamp it selects by.
                Exec(dir, "DELETE FROM _legacy_offset_purge_marker; "
                        + "UPDATE report_integrity SET recorded_at = '2026-01-01T00:00:00.0000000+00:00' WHERE id = (SELECT MIN(id) + 1 FROM report_integrity);");

                using var second = New(dir);              // runs the sweep, then is verified below

                Assert.Equal(3L, IntegrityRows(dir));
                Assert.Empty(second.VerifyIntegrityChain());
                Assert.False(second.IntegrityBroken);
            });
        }

        [Fact]
        public void A_chain_whose_head_was_purged_by_an_older_build_is_could_not_verify_the_head_not_tampered()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordGovernanceScore("SRV1", Score(80));
                svc.RecordGovernanceScore("SRV1", Score(70));
                svc.RecordGovernanceScore("SRV1", Score(60));
                Exec(dir, "DELETE FROM report_integrity WHERE id = (SELECT MIN(id) FROM report_integrity);");

                var violations = svc.VerifyIntegrityChain();

                Assert.True(violations.Count == 0, string.Join(" | ", violations.Select(v => $"{v.IntegrityId}: {v.Message}")));
                Assert.True(svc.IntegrityHeadUnverifiable);
                Assert.False(svc.IntegrityBroken);

                // The rest of the chain is still verified from the anchor: a later write links on and verifies.
                svc.RecordGovernanceScore("SRV1", Score(50));
                Assert.Empty(svc.VerifyIntegrityChain());
            });
        }

        [Fact]
        public void A_real_edit_of_a_stored_link_is_still_reported()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordGovernanceScore("SRV1", Score(80));
                svc.RecordGovernanceScore("SRV1", Score(70));
                svc.RecordGovernanceScore("SRV1", Score(60));
                Exec(dir, "UPDATE report_integrity SET payload_hash = 'deadbeef' WHERE id = (SELECT MIN(id) + 1 FROM report_integrity);");

                var violations = svc.VerifyIntegrityChain();

                Assert.Contains(violations, v => v.Message.StartsWith("Chain hash mismatch", StringComparison.Ordinal));
                Assert.True(svc.IntegrityBroken);
                Assert.False(svc.IntegrityHeadUnverifiable);
            });
        }

        [Fact]
        public void A_deleted_middle_link_is_still_reported()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordGovernanceScore("SRV1", Score(80));
                svc.RecordGovernanceScore("SRV1", Score(70));
                svc.RecordGovernanceScore("SRV1", Score(60));
                // Only the OLDEST surviving link may be anchored on; a gap in the middle is a break in the chain.
                Exec(dir, "DELETE FROM report_integrity WHERE id = (SELECT MIN(id) + 1 FROM report_integrity);");

                var v = svc.VerifyIntegrityChain();

                Assert.Contains(v, x => x.Message.StartsWith("Previous hash mismatch", StringComparison.Ordinal));
                Assert.True(svc.IntegrityBroken);
                Assert.False(svc.IntegrityHeadUnverifiable);
            });
        }

        private static GovernanceHistoryService New(string dir, int retentionDays = 365) =>
            new(NullLogger<GovernanceHistoryService>.Instance, retentionDays, dir);

        private static GovernanceScore Score(double overall) => new()
        {
            Overall = overall, Band = ScoreBand.Emerging, TotalFindings = 10, PassedFindings = 8, FailedFindings = 2,
        };

        private static string ConnectionString(string dir) =>
            $"Data Source={Path.Combine(dir, "governance-history.db")};Mode=ReadWriteCreate;Cache=Shared";

        private static void Exec(string dir, string sql)
        {
            SqliteConnection.ClearAllPools();
            using (var conn = SqliteCipherHelper.OpenEncrypted(ConnectionString(dir)))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
        }

        private static long IntegrityRows(string dir)
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(ConnectionString(dir));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM report_integrity;";
            return (long)cmd.ExecuteScalar()!;
        }

        private static void WithDir(Action<string> body)
        {
            var dir = Path.Combine(Path.GetTempPath(), "ghh-chain-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { body(dir); }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(dir, true); } catch { /* test cleanup */ }
            }
        }
    }
}
