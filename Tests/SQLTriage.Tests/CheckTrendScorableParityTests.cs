/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// sweep2-wp2d, C22 (ruled by Adrian 2026-09-24: Check Trend matches the audit grid).
    ///
    /// <para>INVARIANT: every pass rate or assessed/unassessed judgement computed over PERSISTED check
    /// history excludes exactly what <see cref="CheckClassification.IsScorable"/> excludes, by CALLING
    /// it. <c>Pages/CheckTrend.razor</c> excluded WARN only, while PASS, SKIP, INFO and WARN all persist
    /// as passed = 1, so a skipped or informational run counted as a pass on the trend and not in the
    /// audit grid. Two persisted shapes carry verdict NULL and are still unscorable: an Info-severity
    /// numeric check, and a permission or AG-readability skip known only by its "SKIP" message.</para>
    ///
    /// <para>The fix is ONE shared thing, <see cref="CheckClassification.IsScorableHistory"/>, which
    /// builds a CheckResult from the persisted verdict, severity and message and calls IsScorable. The
    /// page's five sites go through one page predicate that calls it, and the dot chart
    /// (<see cref="SparkStates.For"/>) calls it too. Parity here is by BEHAVIOUR, row by row: verdicts
    /// are bare strings and the test project has no syntax tree to enumerate them from.</para>
    ///
    /// <para>The page is driven end to end: a real <see cref="GovernanceHistoryService"/> over a temp
    /// SQLite store, a real <c>GetCheckHistory</c> read (which must now carry the message), and the
    /// real CheckTrend component by reflection, as <c>WarnVerdictTests</c> already does.</para>
    /// </summary>
    public class CheckTrendScorableParityTests
    {
        // ── 1. IsScorableHistory agrees with IsScorable on every persisted shape ────────────

        public static TheoryData<string?, string?, string?, bool> PersistedShapes() => new()
        {
            // verdict   severity  message                 scorable
            { "PASS",    "High",   "",                     true  },
            { "FAIL",    "High",   "",                     true  },
            { "SKIP",    "High",   "",                     false },
            { "INFO",    "Medium", "",                     false },
            { "WARN",    "High",   "",                     false },
            { "warn",    "High",   "",                     false },
            { null,      "High",   "",                     true  },
            { "ERROR",   "High",   "",                     true  },   // a verdict of ERROR alone is scorable; the error arm is errorMessage (section 3)
            { null,      "Info",   "",                     false },   // Info-severity numeric check, verdict NULL
            { null,      "High",   "SKIP - x",             false },   // permission / AG-readability skip, verdict NULL
            { null,      "High",   "  SKIP - x",           false },   // IsMessagePrefixSkip trims leading whitespace
            { null,      null,     null,                   true  },
        };

        [Theory]
        [MemberData(nameof(PersistedShapes))]
        public void IsScorableHistory_agrees_with_IsScorable_on_the_same_fields(
            string? verdict, string? severity, string? message, bool expected)
        {
            var viaCheckResult = CheckClassification.IsScorable(
                new CheckResult { Verdict = verdict, Severity = severity ?? "", Message = message ?? "" });

            Assert.Equal(viaCheckResult, CheckClassification.IsScorableHistory(verdict, severity, message, errorMessage: null));
            Assert.Equal(expected, viaCheckResult);   // parity alone would pass if both were wrong
        }

        [Theory]
        [MemberData(nameof(PersistedShapes))]
        public void The_dot_chart_classifies_every_shape_as_the_rate_does(
            string? verdict, string? severity, string? message, bool expected)
        {
            var point = new CheckHistoryPoint
            {
                Server = "SRV1", RecordedAt = "2026-09-24 10:00:00", Passed = true,
                Verdict = verdict, Severity = severity ?? "", Message = message ?? "",
            };

            Assert.Equal(expected ? SparkState.Pass : SparkState.Unassessed, SparkStates.For(point));
        }


        [Fact]
        public void The_trend_leaves_out_what_the_grid_leaves_out_on_a_seeded_history()
        {
            WithHistory(svc =>
            {
                const string id = "C22-SEED";
                Record(svc, id, passed: true,  verdict: "PASS", severity: "High");
                Record(svc, id, passed: false, verdict: "FAIL", severity: "High");
                Record(svc, id, passed: true,  verdict: "SKIP", severity: "High");
                Record(svc, id, passed: true,  verdict: "INFO", severity: "Medium");
                Record(svc, id, passed: true,  verdict: "WARN", severity: "High");
                Record(svc, id, passed: true,  verdict: null,   severity: "Info");
                Record(svc, id, passed: true,  verdict: null,   severity: "High", message: "SKIP - not applicable on this edition");

                var points = svc.GetCheckHistory(id).Value;
                Assert.Equal(7, points.Count);

                // GetCheckHistory now carries the message, or the message-SKIP row cannot be classified.
                Assert.StartsWith("SKIP", Assert.Single(points, p => p.Verdict is null && p.Severity == "High").Message);

                // THE OLD RULES, stated over the same persisted points so the change is on the record.
                // Base (WARN only, the page before this lane): 5 of 6 = 83.3%, 1 unassessed.
                Assert.Equal(83.3, Math.Round(RateOver(points, p => !CheckClassification.IsWarnVerdict(p.Verdict))!.Value, 1));
                Assert.Equal(1, points.Count(p => CheckClassification.IsWarnVerdict(p.Verdict)));
                // Pre-critic brief (verdict only; misses both NULL-verdict shapes): 3 of 4 = 75%.
                Assert.Equal(75.0, RateOver(points, p => !(p.Verdict is "SKIP" or "INFO" or "WARN")));

                // THE PAGE, as it now computes: full parity with the grid, 1 of 2 = 50%, 5 unassessed.
                var page = Page(svc, id);
                Assert.Equal(50.0, OverallPassRate(page));
                Assert.Equal(5, UnassessedCount(page));

                var server = Assert.Single(Servers(page));
                Assert.Equal(2, Get<int>(server, "Total"));
                Assert.Equal(1, Get<int>(server, "Passed"));
                Assert.Equal(5, Get<int>(server, "Unassessed"));

                var states = Get<List<SparkState>>(server, "States");
                Assert.Equal(1, states.Count(s => s == SparkState.Pass));
                Assert.Equal(1, states.Count(s => s == SparkState.Fail));
                Assert.Equal(5, states.Count(s => s == SparkState.Unassessed));
            });
        }

        [Fact]
        public void A_history_of_only_unscorable_runs_has_no_rate_not_100_percent()
        {
            WithHistory(svc =>
            {
                const string id = "C22-NONE";
                Record(svc, id, passed: true, verdict: "SKIP", severity: "High");
                Record(svc, id, passed: true, verdict: "INFO", severity: "Medium");
                Record(svc, id, passed: true, verdict: "WARN", severity: "High");
                Record(svc, id, passed: true, verdict: null,   severity: "Info");
                Record(svc, id, passed: true, verdict: null,   severity: "High", message: "SKIP - permission denied");

                var points = svc.GetCheckHistory(id).Value;
                Assert.Equal(5, points.Count);

                // The old rule read this as a check that passed every time it could be assessed.
                Assert.Equal(100.0, RateOver(points, p => !CheckClassification.IsWarnVerdict(p.Verdict)));

                var page = Page(svc, id);
                Assert.Null(OverallPassRate(page));   // the A1b nullable contract: no rate, never 100%
                Assert.Equal(5, UnassessedCount(page));

                var server = Assert.Single(Servers(page));
                Assert.Equal(0, Get<int>(server, "Total"));
                Assert.True(Get<bool>(server, "LastWasUnassessed"),
                    "every run here asserted nothing, so the last-result badge must not read pass");
                Assert.All(Get<List<SparkState>>(server, "States"), s => Assert.Equal(SparkState.Unassessed, s));

                var daily = (List<double?>)Field(page, "_dailyRates")!;
                Assert.NotEmpty(daily);
                Assert.All(daily, d => Assert.Null(d));
            });
        }

        // ── 3. A run that ERRORED is unscorable on the trend, as in the grid (small-followups-0924, SMALL-D8 = A) ──

        [Theory]
        [InlineData("Timeout expired", false)]
        [InlineData("", false)]          // "" is an error too: IsSkip reads any non-null ErrorMessage
        [InlineData(null, true)]         // NULL IS NOT AN ERROR
        public void IsScorableHistory_reads_the_error_as_IsScorable_does(string? errorMessage, bool expected)
        {
            var viaCheckResult = CheckClassification.IsScorable(new CheckResult
            {
                Verdict = null, Severity = "High", Message = "Error: x", ErrorMessage = errorMessage,
            });
            Assert.Equal(viaCheckResult, CheckClassification.IsScorableHistory(null, "High", "Error: x", errorMessage));
            Assert.Equal(expected, viaCheckResult);

            var point = new CheckHistoryPoint
            {
                Server = "SRV1", RecordedAt = "2026-09-25 10:00:00", Passed = false,
                Verdict = null, Severity = "High", Message = "Error: x", ErrorMessage = errorMessage,
            };
            Assert.Equal(expected ? SparkState.Fail : SparkState.Unassessed, SparkStates.For(point));
        }

        [Fact]
        public void An_errored_run_is_left_out_of_the_trend_as_the_rehydrated_grid_leaves_it_out()
        {
            WithHistory(svc =>
            {
                const string id = "D8-ERR";
                Record(svc, id, passed: true,  verdict: "PASS", severity: "High");
                // CheckExecutionService's catch: ErrorMessage = ex.Message; Message = "Error: ..."; Passed = false.
                svc.RecordCheckResult("SRV1", new CheckResult
                {
                    InstanceName = "SRV1", CheckId = id, CheckName = id, Category = "Test", Severity = "High",
                    Passed = false, Message = "Error: Timeout expired", ErrorMessage = "Timeout expired",
                });

                // The rehydrated grid's readers are pinned in CheckResultErrorRoundTripTests, one row per check:
                // both rows here share a recorded_at second, and LoadLastKnownResults keeps one row of a tie.

                // The trend: 1 of 1 scorable passed, the errored run unassessed, not a FAIL.
                var points = svc.GetCheckHistory(id).Value;
                Assert.Equal(2, points.Count);
                Assert.Equal("Timeout expired", Assert.Single(points, p => !p.Passed).ErrorMessage);

                var page = Page(svc, id);
                Assert.Equal(100.0, OverallPassRate(page));
                Assert.Equal(1, UnassessedCount(page));
                var server = Assert.Single(Servers(page));
                Assert.Equal(1, Get<int>(server, "Total"));
                Assert.Equal(1, Get<int>(server, "Unassessed"));
            });
        }

        // ── helpers ──────────────────────────────────────────────────────────────────────

        private static void WithHistory(Action<GovernanceHistoryService> body)
        {
            var dir = Path.Combine(Path.GetTempPath(), "c22-trend-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                using var svc = new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, 365, dir);
                body(svc);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        private static void Record(GovernanceHistoryService svc, string checkId, bool passed, string? verdict,
            string severity, string message = "")
            => svc.RecordCheckResult("SRV1", new CheckResult
            {
                InstanceName = "SRV1", CheckId = checkId, CheckName = checkId, Category = "Test",
                Severity = severity, Passed = passed, Verdict = verdict, Message = message,
            });

        private static double? RateOver(IEnumerable<CheckHistoryPoint> points, Func<CheckHistoryPoint, bool> scorable)
        {
            var s = points.Where(scorable).ToList();
            return s.Count == 0 ? null : s.Count(p => p.Passed) * 100.0 / s.Count;
        }

        private static object Page(GovernanceHistoryService svc, string checkId)
        {
            var type = typeof(CheckExecutionService).Assembly.GetType("SQLTriage.Pages.CheckTrend")!;
            var page = Activator.CreateInstance(type)!;
            type.GetProperty("HistoryService", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!
                .SetValue(page, svc);
            type.GetProperty("CheckId")!.SetValue(page, checkId);
            type.GetMethod("OnInitialized", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, null);
            return page;
        }

        private static object? Field(object page, string name) =>
            page.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page);

        private static double? OverallPassRate(object page) =>
            (double?)page.GetType().GetProperty("OverallPassRate", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(page);

        private static int UnassessedCount(object page) =>
            (int)page.GetType().GetProperty("UnassessedCount", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(page)!;

        private static List<object> Servers(object page) => ((IList)Field(page, "_byServer")!).Cast<object>().ToList();

        private static T Get<T>(object serverGroup, string property) =>
            (T)serverGroup.GetType().GetProperty(property)!.GetValue(serverGroup)!;
    }
}
