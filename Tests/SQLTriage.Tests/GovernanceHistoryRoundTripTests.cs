/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (lane bundle-governance-history-honesty): what GovernanceHistoryService returns is what was stored, whole.
    /// I-M2: a check result's message, error and cannot-see reason round-trip through check_results WHOLE (a 500-character
    /// cut dropped the partial-coverage clause of most check messages). I-M3: a result rebuilt from history carries the
    /// object rows it ran with (Offenders, OffendersTotal, OffendersUnreadable, through offenders_json); a stored row the
    /// FindingObject constructor refuses is reported in OffendersUnreadable and never throws the load. Exercised through
    /// both rebuild methods (LoadLatestCheckResults, LoadLastKnownResults) and, for the message, GetCheckHistory.
    /// </summary>
    public class GovernanceHistoryRoundTripTests
    {
        private static FindingObject Row(string db, string measure, string reason) =>
            new(db, "", "", "database", measure, null, reason);

        [Fact]
        public void A_long_message_error_and_cannot_see_reason_round_trip_whole()
        {
            WithDir(dir =>
            {
                var message = "M" + new string('m', 5_998) + "Z";            // 6,000 chars: the coverage clause sits at the end
                var error = "E" + new string('e', 1_998) + "Z";              // 2,000 chars
                var reason = "R" + new string('r', 998) + "Z";               // 1,000 chars
                using var svc = New(dir);
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "LONG-1", CheckName = "LONG-1", Category = "Test", Severity = "High",
                    Passed = true, Verdict = "WARN", Message = message, ErrorMessage = error,
                    CannotSee = CannotSeeState.PartialCoverage, CannotSeeReason = reason,
                });

                var latest = Assert.Single(svc.LoadLatestCheckResults("SRV1").Value);
                var lastKnown = Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value);
                var point = Assert.Single(svc.GetCheckHistory("LONG-1").Value);
                foreach (var r in new[] { latest, lastKnown })
                {
                    Assert.Equal(message, r.Message);
                    Assert.Equal(error, r.ErrorMessage);
                    Assert.Equal(reason, r.CannotSeeReason);
                }
                Assert.Equal(message, point.Message);
                Assert.Equal(error, point.ErrorMessage);
            });
        }

        [Fact]
        public void Offenders_total_and_unreadable_lines_round_trip_through_both_rebuild_methods()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "ROWS-1", CheckName = "ROWS-1", Category = "Test", Severity = "High",
                    Passed = false, Verdict = "FAIL", Message = "three of seven shown",
                    Offenders = new List<FindingObject>
                    {
                        Row("db_a", "ON", "AUTO_SHRINK is ON"),
                        new("db_b", "dbo", "t1", "table", "12.5", "%", "fragmented"),
                        Row("db_c", "OFF", "PAGE_VERIFY is not CHECKSUM"),
                    },
                    OffendersTotal = 7,
                    OffendersUnreadable = new List<string> { "row 4: no kind" },
                });

                var latest = Assert.Single(svc.LoadLatestCheckResults("SRV1").Value);
                var lastKnown = Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value);
                foreach (var r in new[] { latest, lastKnown })
                {
                    Assert.NotNull(r.Offenders);
                    Assert.Equal(
                        new[] { "db_a · ON · AUTO_SHRINK is ON", "db_b.dbo.t1 · 12.5 % · fragmented", "db_c · OFF · PAGE_VERIFY is not CHECKSUM" },
                        r.Offenders!.Select(o => o.ToString()).ToArray());
                    Assert.Equal(7, r.OffendersTotal);
                    Assert.Equal(new[] { "row 4: no kind" }, r.OffendersUnreadable!.ToArray());
                }
            });
        }

        [Fact]
        public void A_total_and_unreadable_lines_without_rows_round_trip()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "NOROWS-1", CheckName = "NOROWS-1", Category = "Test", Severity = "High",
                    Passed = false, Verdict = "FAIL", Message = "four offenders, none readable as a row",
                    Offenders = null,
                    OffendersTotal = 4,
                    OffendersUnreadable = new List<string> { "Offender unreadable: db_x: no kind" },
                });

                foreach (var r in new[] { Assert.Single(svc.LoadLatestCheckResults("SRV1").Value), Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value) })
                {
                    Assert.Null(r.Offenders);
                    Assert.Equal(4, r.OffendersTotal);
                    Assert.Equal(new[] { "Offender unreadable: db_x: no kind" }, r.OffendersUnreadable!.ToArray());
                }
            });
        }

        [Fact]
        public void A_result_without_offenders_reads_back_with_none()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "PLAIN-1", CheckName = "PLAIN-1", Category = "Test", Severity = "High",
                    Passed = true, Verdict = "PASS", Message = "",
                });
                Assert.Null(StoredOffendersJson(dir, "PLAIN-1"));
                var r = Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value);
                Assert.Null(r.Offenders);
                Assert.Null(r.OffendersTotal);
                Assert.Null(r.OffendersUnreadable);
            });
        }

        [Fact]
        public void A_stored_row_the_constructor_refuses_is_unreadable_and_the_good_rows_survive()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                Exec(dir, "INSERT INTO check_results (server_name, check_id, check_name, category, severity, passed, message, verdict, offenders_json) "
                        + "VALUES ('SRV1', 'BAD-ROW', 'BAD-ROW', 'Test', 'High', 0, 'm', 'FAIL', '{\"rows\":["
                        + "{\"Database\":\"db_a\",\"Schema\":\"\",\"Object\":\"\",\"Kind\":\"database\",\"Measure\":\"ON\",\"Unit\":null,\"Reason\":\"good\"},"
                        + "{\"Database\":\"\",\"Schema\":\"\",\"Object\":\"\",\"Kind\":\"database\",\"Measure\":\"ON\",\"Unit\":null,\"Reason\":\"no identity\"},"
                        + "{\"Database\":\"db_c\",\"Schema\":\"\",\"Object\":\"\",\"Kind\":\"database\",\"Measure\":\"OFF\",\"Unit\":null,\"Reason\":\"good too\"}"
                        + "],\"total\":3,\"unreadable\":null}');");

                foreach (var r in new[] { Assert.Single(svc.LoadLatestCheckResults("SRV1").Value), Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value) })
                {
                    Assert.Equal(new[] { "db_a", "db_c" }, r.Offenders!.Select(o => o.Database).ToArray());
                    Assert.Equal(3, r.OffendersTotal);
                    var line = Assert.Single(r.OffendersUnreadable!);
                    Assert.StartsWith("history row 2 unreadable: ", line);
                }
            });
        }

        [Fact]
        public void A_blob_that_is_not_json_gives_one_unreadable_line_and_no_rows()
        {
            WithDir(dir =>
            {
                using var svc = New(dir);
                Exec(dir, "INSERT INTO check_results (server_name, check_id, check_name, category, severity, passed, message, verdict, offenders_json) "
                        + "VALUES ('SRV1', 'BAD-BLOB', 'BAD-BLOB', 'Test', 'High', 0, 'm', 'FAIL', '{not json');");

                foreach (var r in new[] { Assert.Single(svc.LoadLatestCheckResults("SRV1").Value), Assert.Single(svc.LoadLastKnownResults("SRV1", out _).Value) })
                {
                    Assert.Null(r.Offenders);
                    Assert.Null(r.OffendersTotal);
                    Assert.StartsWith("history offenders unreadable: ", Assert.Single(r.OffendersUnreadable!));
                    Assert.Equal("FAIL", r.Verdict);   // the load itself survived
                }
            });
        }

        [Fact]
        public void An_old_store_without_the_column_migrates_old_rows_read_with_no_offenders_and_new_rows_round_trip()
        {
            WithDir(dir =>
            {
                // The store as a build before this lane left it: check_results with no offenders_json.
                using (var conn = SqliteCipherHelper.OpenEncrypted(ConnectionString(dir)))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        CREATE TABLE check_results (
                            id INTEGER PRIMARY KEY AUTOINCREMENT, server_name TEXT NOT NULL,
                            recorded_at TEXT NOT NULL DEFAULT (datetime('now')), check_id TEXT NOT NULL,
                            check_name TEXT NOT NULL, category TEXT NOT NULL, severity TEXT NOT NULL,
                            passed INTEGER NOT NULL, actual_value REAL, expected_value INTEGER, message TEXT,
                            duration_ms INTEGER, verdict TEXT, error_message TEXT, cannot_see TEXT, cannot_see_reason TEXT);
                        INSERT INTO check_results (server_name, check_id, check_name, category, severity, passed, message, verdict)
                        VALUES ('SRV1', 'OLD-1', 'OLD-1', 'Test', 'High', 0, 'from an old build', 'FAIL');";
                    cmd.ExecuteNonQuery();
                    using var probe = conn.CreateCommand();
                    probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info('check_results') WHERE name = 'offenders_json'";
                    Assert.Equal(0L, (long)probe.ExecuteScalar()!);   // premise: the column really is absent
                }
                SqliteConnection.ClearAllPools();

                using var svc = New(dir);   // migrates
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = "NEW-1", CheckName = "NEW-1", Category = "Test", Severity = "High",
                    Passed = false, Verdict = "FAIL", Message = "one object",
                    Offenders = new List<FindingObject> { Row("db_new", "ON", "AUTO_SHRINK is ON") }, OffendersTotal = 1,
                });

                var rows = svc.LoadLastKnownResults("SRV1", out _).Value.ToDictionary(r => r.CheckId);
                Assert.Equal(2, rows.Count);
                Assert.Null(rows["OLD-1"].Offenders);
                Assert.Null(rows["OLD-1"].OffendersTotal);
                Assert.Null(rows["OLD-1"].OffendersUnreadable);
                Assert.Equal("db_new", Assert.Single(rows["NEW-1"].Offenders!).Database);
                Assert.Equal(1, rows["NEW-1"].OffendersTotal);
            });
        }

        private static GovernanceHistoryService New(string dir) =>
            new(NullLogger<GovernanceHistoryService>.Instance, 365, dir);

        private static string ConnectionString(string dir) =>
            $"Data Source={Path.Combine(dir, "governance-history.db")};Mode=ReadWriteCreate;Cache=Shared";

        private static void Exec(string dir, string sql)
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(ConnectionString(dir));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static string? StoredOffendersJson(string dir, string checkId)
        {
            using var conn = SqliteCipherHelper.OpenEncrypted(ConnectionString(dir));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT offenders_json FROM check_results WHERE check_id = @cid;";
            cmd.Parameters.AddWithValue("@cid", checkId);
            var v = cmd.ExecuteScalar();
            return v is DBNull or null ? null : (string)v;
        }

        private static void WithDir(Action<string> body)
        {
            var dir = Path.Combine(Path.GetTempPath(), "ghh-roundtrip-" + Guid.NewGuid().ToString("N"));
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
