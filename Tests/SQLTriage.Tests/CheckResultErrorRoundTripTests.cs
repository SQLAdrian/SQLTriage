/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT I-8 (lane small-followups-0924, item 8, SMALL-D8 = A): a check result classifies the same
    /// way live and rehydrated. Every reader of <c>check_results</c> that builds a result or a history
    /// point sees whether that run ERRORED, through <c>check_results.error_message</c>. NULL IS NOT AN
    /// ERROR: a row written before the column existed, and a clean run written after, both read back
    /// with ErrorMessage == null and stay scorable. The three readers are LoadLatestCheckResults,
    /// LoadLastKnownResults and GetCheckHistory; each is exercised below.
    /// </summary>
    public class CheckResultErrorRoundTripTests
    {
        [Fact]
        public void A_row_written_before_the_column_existed_reads_back_as_no_error_and_stays_scorable()
        {
            WithDir(dir =>
            {
                // The store as a build before this lane left it: check_results with verdict, no error_message.
                var cs = $"Data Source={Path.Combine(dir, "governance-history.db")};Mode=ReadWriteCreate;Cache=Shared";
                using (var conn = SqliteCipherHelper.OpenEncrypted(cs))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        CREATE TABLE check_results (
                            id INTEGER PRIMARY KEY AUTOINCREMENT, server_name TEXT NOT NULL,
                            recorded_at TEXT NOT NULL DEFAULT (datetime('now')), check_id TEXT NOT NULL,
                            check_name TEXT NOT NULL, category TEXT NOT NULL, severity TEXT NOT NULL,
                            passed INTEGER NOT NULL, actual_value REAL, expected_value INTEGER, message TEXT,
                            duration_ms INTEGER, verdict TEXT);
                        INSERT INTO check_results (server_name, check_id, check_name, category, severity, passed, message, verdict)
                        VALUES ('SRV1', 'OLD-1', 'OLD-1', 'Test', 'High', 0, 'Error: from an old build', NULL);";
                    cmd.ExecuteNonQuery();
                    using var probe = conn.CreateCommand();
                    probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('check_results') WHERE name = 'error_message'";
                    Assert.Equal(0L, (long)probe.ExecuteScalar()!);   // premise: the column really is absent
                }
                SqliteConnection.ClearAllPools();

                using var svc = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);   // migrates

                var latest = Assert.Single(svc.LoadLatestCheckResults("SRV1").Value);
                var lastKnown = Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value);
                var point = Assert.Single(svc.GetCheckHistory("OLD-1").Value);
                Assert.Null(latest.ErrorMessage);
                Assert.Null(lastKnown.ErrorMessage);
                Assert.Null(point.ErrorMessage);

                // Forward-only: the old run's error was never stored, so it still reads as a FAIL.
                Assert.True(CheckClassification.IsScorable(lastKnown));
                Assert.True(CheckClassification.IsScorableHistory(point.Verdict, point.Severity, point.Message, point.ErrorMessage));
            });
        }

        [Fact]
        public void A_pass_written_after_the_migration_reads_back_as_no_error()
        {
            WithDir(dir =>
            {
                using var svc = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "NEW-PASS", CheckName = "NEW-PASS", Category = "Test",
                    Severity = "High", Passed = true, Verdict = "PASS", Message = "", ErrorMessage = null,
                });

                var latest = Assert.Single(svc.LoadLatestCheckResults("SRV1").Value);
                var lastKnown = Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value);
                var point = Assert.Single(svc.GetCheckHistory("NEW-PASS").Value);
                Assert.Null(latest.ErrorMessage);
                Assert.Null(lastKnown.ErrorMessage);
                Assert.Null(point.ErrorMessage);
                Assert.True(CheckClassification.IsScorable(lastKnown));
            });
        }

        [Fact]
        public void An_errored_run_reads_back_as_an_error_in_every_reader()
        {
            WithDir(dir =>
            {
                using var svc = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
                // CheckExecutionService's catch: ErrorMessage = ex.Message; Message = "Error: ..."; Passed = false.
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "ERRORED", CheckName = "ERRORED", Category = "Test",
                    Severity = "High", Passed = false, Message = "Error: Timeout expired", ErrorMessage = "Timeout expired",
                });

                var latest = Assert.Single(svc.LoadLatestCheckResults("SRV1").Value);
                var lastKnown = Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value);
                var point = Assert.Single(svc.GetCheckHistory("ERRORED").Value);
                Assert.Equal("Timeout expired", latest.ErrorMessage);
                Assert.Equal("Timeout expired", lastKnown.ErrorMessage);
                Assert.Equal("Timeout expired", point.ErrorMessage);

                // Unscorable in the rehydrated grid and on the trend, as it is live.
                Assert.False(CheckClassification.IsScorable(latest));
                Assert.False(CheckClassification.IsScorable(lastKnown));
                Assert.False(CheckClassification.IsScorableHistory(point.Verdict, point.Severity, point.Message, point.ErrorMessage));
            });
        }

        private static void WithDir(Action<string> body)
        {
            var dir = Path.Combine(Path.GetTempPath(), "d8-roundtrip-" + Guid.NewGuid().ToString("N"));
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
