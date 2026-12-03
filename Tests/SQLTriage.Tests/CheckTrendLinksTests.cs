/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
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
    /// Guards INV-3 for lane <c>check-catalog-nav-move-and-trend-links</c> (commit 2):
    /// <see cref="CheckTrendLinks.For"/> returns a trend route only when the check ID is non-blank
    /// and present (ordinally) in the install's 90-day history set from
    /// <see cref="GovernanceHistoryService.GetCheckIdsWithHistory"/>, and the three finding pages
    /// (<c>Checks.razor</c>, <c>DbaDashboard.razor</c>, <c>QuickCheck.razor</c>) route through
    /// <c>CheckTrendLinks.For(</c>.
    ///
    /// <para>The markup census below scans CHARACTERS, so it is a TRIPWIRE, not the guarantee
    /// (CLAUDE.md generation discipline rule 2).</para>
    /// </summary>
    public class CheckTrendLinksTests
    {
        [Fact]
        public void For_returns_route_only_when_id_is_in_history_set_with_ordinal_comparison()
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { "abc" };

            Assert.Equal("/checks/trend/abc", CheckTrendLinks.For("abc", set));
            Assert.Null(CheckTrendLinks.For("missing", set));
            Assert.Null(CheckTrendLinks.For("ABC", set));
            Assert.Null(CheckTrendLinks.For(null, set));
            Assert.Null(CheckTrendLinks.For("", set));
            Assert.Null(CheckTrendLinks.For("   ", set));
        }

        [Fact]
        public void RouteConstants_CheckTrend_escapes_checkId()
        {
            Assert.Equal("/checks/trend/a%20b%2Fc", RouteConstants.CheckTrend("a b/c"));
        }

        [Fact]
        public void GetCheckIdsWithHistory_returns_only_ids_within_the_90_day_window()
        {
            WithDir(dir =>
            {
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
                        VALUES ('SRV1', 'recent', 'recent', 'Test', 'High', 0, 'fail', 'FAIL');
                        INSERT INTO check_results (server_name, recorded_at, check_id, check_name, category, severity, passed, message, verdict)
                        VALUES ('SRV1', datetime('now','-120 days'), 'old', 'old', 'Test', 'High', 0, 'fail', 'FAIL');";
                    cmd.ExecuteNonQuery();
                }
                SqliteConnection.ClearAllPools();

                using var svc = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
                var ids = svc.GetCheckIdsWithHistory().Value;

                Assert.Equal(new[] { "recent" }, ids.ToArray());
                Assert.Contains("recent", ids);
                Assert.DoesNotContain("RECENT", ids);
                Assert.DoesNotContain("old", ids);
            });
        }

        /// <summary>
        /// Tripwire census over CHARACTERS (not a rendering guarantee): each of the three pages
        /// calls <c>CheckTrendLinks.For(</c> and none constructs <c>/checks/trend/</c> or calls
        /// <c>RouteConstants.CheckTrend(</c> directly.
        /// </summary>
        [Theory]
        [InlineData("Checks.razor")]
        [InlineData("DbaDashboard.razor")]
        [InlineData("QuickCheck.razor")]
        public void Each_finding_page_routes_trend_links_through_CheckTrendLinks_For(string markupFile)
        {
            var code = StripCommentLines(ReadMarkup(markupFile));

            Assert.Contains("CheckTrendLinks.For(", code, StringComparison.Ordinal);
            Assert.DoesNotContain("/checks/trend/", code, StringComparison.Ordinal);
            Assert.DoesNotContain("RouteConstants.CheckTrend(", code, StringComparison.Ordinal);
        }

        private static string ReadMarkup(string fileName)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Markup", fileName);
            Assert.True(File.Exists(path),
                $"{fileName} is copied to the test output by SQLTriage.Tests.csproj; if this fails the " +
                "assertions on it would vacuously pass");
            return File.ReadAllText(path);
        }

        private static string StripCommentLines(string source) =>
            string.Join("\n", source
                .Split('\n')
                .Where(line =>
                {
                    var t = line.TrimStart();
                    return !t.StartsWith("//", StringComparison.Ordinal)
                           && !t.StartsWith("@*", StringComparison.Ordinal)
                           && !t.StartsWith("*", StringComparison.Ordinal);
                }));

        private static void WithDir(Action<string> body)
        {
            var dir = Path.Combine(Path.GetTempPath(), "check-trend-links-" + Guid.NewGuid().ToString("N"));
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
