/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// P3 — baseline ("gospel") freeze + Fail→Pass / Pass→Fail transitions.
    /// Each test points the service at a throwaway dbDir (test seam) so the
    /// production governance-history.db is never touched.
    /// </summary>
    public class GovernanceHistoryBaselineTests : IDisposable
    {
        private readonly string _tempDir;

        public GovernanceHistoryBaselineTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "gov-baseline-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var f in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(_tempDir, recursive: true);
            }
            catch { /* test cleanup; ignore */ }
        }

        private GovernanceHistoryService NewService()
            => new(NullLogger<GovernanceHistoryService>.Instance, retentionDays: 365, dbDir: _tempDir);

        private static CheckResult Chk(string id, bool passed, double effort = 1.0, string sev = "High")
            => new()
            {
                CheckId = id,
                CheckName = id + " name",
                Category = "Security",
                Severity = sev,
                Passed = passed,
                EffortHours = effort,
            };

        [Fact]
        public void RecordBaseline_FirstCapture_SetsActiveAndCounts()
        {
            using var svc = NewService();
            Assert.False(svc.HasBaseline("SRV1").Value);

            var id = svc.RecordBaseline("SRV1", compositeScore: 70, new[]
            {
                Chk("SQLT-A", passed: true),
                Chk("SQLT-B", passed: false),
                Chk("SQLT-C", passed: false),
            });

            Assert.True(id > 0);
            Assert.True(svc.HasBaseline("SRV1").Value);

            var b = svc.LookupActiveBaseline("SRV1").Baseline;
            Assert.NotNull(b);
            Assert.Equal(70, b!.CompositeScore);
            Assert.Equal(3, b.TotalChecks);
            Assert.Equal(1, b.PassedChecks);
            Assert.Equal(2, b.FailedChecks);
            Assert.Null(b.Reason); // first/gospel has no reason
        }

        // 2026-07-16: RecordBaseline moved to scored basis (CheckClassification) — a SKIP (via
        // permission error, Passed=true) no longer counts as "passed", and a genuine execution
        // error (Passed=false) no longer counts as "failed"; both are excluded entirely, matching
        // the main governance trend table's PassedFindings/FailedFindings for the same run.
        [Fact]
        public void RecordBaseline_ExcludesSkipAndErrorFromPassedAndFailedCounts()
        {
            using var svc = NewService();

            var skipViaPermission = Chk("SQLT-SKIP", passed: true);
            skipViaPermission.Message = "SKIP — permission denied (SQL error 229)";
            var genuineError = Chk("SQLT-ERR", passed: false);
            genuineError.ErrorMessage = "Timeout expired";

            var id = svc.RecordBaseline("SRV1", compositeScore: 70, new[]
            {
                Chk("SQLT-A", passed: true),   // genuine pass
                Chk("SQLT-B", passed: false),  // genuine open fail
                skipViaPermission,
                genuineError,
            });

            Assert.True(id > 0);
            var b = svc.LookupActiveBaseline("SRV1").Baseline;
            Assert.NotNull(b);
            Assert.Equal(4, b!.TotalChecks);   // raw total unchanged
            Assert.Equal(1, b.PassedChecks);   // only SQLT-A — the skip no longer inflates this
            Assert.Equal(1, b.FailedChecks);   // only SQLT-B — the error no longer inflates this
        }

        [Fact]
        public void RecordBaseline_ReBaseline_SupersedesPreviousActive()
        {
            using var svc = NewService();
            var first = svc.RecordBaseline("SRV1", 50, new[] { Chk("SQLT-A", false) });
            var second = svc.RecordBaseline("SRV1", 80, new[] { Chk("SQLT-A", true) }, reason: "post-remediation milestone");

            Assert.NotEqual(first, second);

            // Only the second baseline is active, and it carries the re-baseline reason.
            var active = svc.LookupActiveBaseline("SRV1").Baseline;
            Assert.NotNull(active);
            Assert.Equal(second, active!.BaselineId);
            Assert.Equal(80, active.CompositeScore);
            Assert.Equal("post-remediation milestone", active.Reason);
        }

        [Fact]
        public void ComputeTransitions_NoBaseline_ReturnsNull()
        {
            using var svc = NewService();
            var result = svc.ComputeTransitions("SRV-UNSEEN", new[] { Chk("SQLT-A", true) }, 90).Value;
            Assert.Null(result);
        }

        [Fact]
        public void ComputeTransitions_ClassifiesAllFourBuckets()
        {
            using var svc = NewService();
            // Baseline: A fail, B pass, C fail, D fail.
            svc.RecordBaseline("SRV1", 60, new[]
            {
                Chk("SQLT-A", passed: false),
                Chk("SQLT-B", passed: true),
                Chk("SQLT-C", passed: false),
                Chk("SQLT-D", passed: false),
            });

            // Current: A now passes (resolved), B now fails (regressed),
            // C still fails (no transition), D absent (disappeared-failing),
            // E new and failing (newly-failing).
            var current = new[]
            {
                Chk("SQLT-A", passed: true),
                Chk("SQLT-B", passed: false),
                Chk("SQLT-C", passed: false),
                Chk("SQLT-E", passed: false),
            };

            var r = svc.ComputeTransitions("SRV1", current, currentCompositeScore: 75).Value;
            Assert.NotNull(r);

            Assert.Single(r!.Resolved);
            Assert.Equal("SQLT-A", r.Resolved[0].CheckId);

            Assert.Single(r.Regressed);
            Assert.Equal("SQLT-B", r.Regressed[0].CheckId);

            Assert.Single(r.NewlyFailing);
            Assert.Equal("SQLT-E", r.NewlyFailing[0].CheckId);

            Assert.Single(r.DisappearedFailing);
            Assert.Equal("SQLT-D", r.DisappearedFailing[0].CheckId);

            Assert.Equal(15, r.HealthDelta); // 75 - 60
        }

        [Fact]
        public void ComputeTransitions_TransitionCarriesEffortHours()
        {
            using var svc = NewService();
            svc.RecordBaseline("SRV1", 40, new[] { Chk("SQLT-A", passed: false, effort: 8.0) });

            var r = svc.ComputeTransitions("SRV1",
                new[] { Chk("SQLT-A", passed: true, effort: 8.0) }, 55).Value;

            Assert.NotNull(r);
            Assert.Single(r!.Resolved);
            Assert.Equal(8.0, r.Resolved[0].EffortHours);
        }

        [Fact]
        public void ComputeTransitions_AgainstActiveBaselineOnly_AfterReBaseline()
        {
            using var svc = NewService();
            // Gospel: A fail.
            svc.RecordBaseline("SRV1", 30, new[] { Chk("SQLT-A", passed: false) });
            // Re-baseline after fixing A: now A pass is the new gospel.
            svc.RecordBaseline("SRV1", 90, new[] { Chk("SQLT-A", passed: true) }, reason: "milestone");

            // Current still passes A — measured against the NEW baseline this is no transition.
            var r = svc.ComputeTransitions("SRV1", new[] { Chk("SQLT-A", passed: true) }, 90).Value;
            Assert.NotNull(r);
            Assert.Empty(r!.Resolved);
            Assert.Empty(r.Regressed);
            Assert.Equal(0, r.HealthDelta);
        }

        [Fact]
        public void RecordBaseline_DuplicateCheckId_NewestFirst_KeepsNewestVerdictAndDeduplicatesHeaderCounts()
        {
            using var svc = NewService();
            var tOlder = new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);
            var tNewer = new DateTime(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc);

            var newerPass = Chk("SQLT-A", passed: true);
            newerPass.ExecutedAt = tNewer;
            var olderFail = Chk("SQLT-A", passed: false);
            olderFail.ExecutedAt = tOlder;
            var otherFail = Chk("SQLT-B", passed: false);
            otherFail.ExecutedAt = tNewer;

            var id = svc.RecordBaseline("SRV1", compositeScore: 50, new[]
            {
                newerPass,
                olderFail,
                otherFail,
            }, reason: "re-baseline from hot list");

            Assert.True(id > 0);

            var b = svc.LookupActiveBaseline("SRV1").Baseline;
            Assert.NotNull(b);
            Assert.Equal(2, b!.TotalChecks);
            Assert.Equal(1, b.PassedChecks);
            Assert.Equal(1, b.FailedChecks);

            // Pass a current result for SQLT-A with the opposite verdict (false) to prove the stored
            // baseline row holds the NEWER verdict (Passed = true -> Regressed).
            var transitions = svc.ComputeTransitions("SRV1", new[]
            {
                Chk("SQLT-A", passed: false),
                Chk("SQLT-B", passed: false),
            }, currentCompositeScore: 50).Value;

            Assert.NotNull(transitions);
            Assert.Equal(2, transitions!.BaselineCheckCount);
            Assert.Single(transitions.Regressed);
            Assert.Equal("SQLT-A", transitions.Regressed[0].CheckId);
            Assert.Empty(transitions.Resolved);
        }

        [Fact]
        public void RecordBaseline_DuplicateCheckId_OlderFirst_StillKeepsNewestVerdictByExecutedAt()
        {
            using var svc = NewService();
            var tOlder = new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);
            var tNewer = new DateTime(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc);

            var olderFail = Chk("SQLT-A", passed: false);
            olderFail.ExecutedAt = tOlder;
            var newerPass = Chk("SQLT-A", passed: true);
            newerPass.ExecutedAt = tNewer;

            var id = svc.RecordBaseline("SRV1", compositeScore: 100, new[]
            {
                olderFail,
                newerPass,
            }, reason: "older-first order");

            Assert.True(id > 0);

            var b = svc.LookupActiveBaseline("SRV1").Baseline;
            Assert.NotNull(b);
            Assert.Equal(1, b!.TotalChecks);
            Assert.Equal(1, b.PassedChecks);
            Assert.Equal(0, b.FailedChecks);

            // Opposite current verdict (false) proves the stored baseline row is Passed = true (newer).
            var transitions = svc.ComputeTransitions("SRV1", new[]
            {
                Chk("SQLT-A", passed: false),
            }, currentCompositeScore: 0).Value;

            Assert.NotNull(transitions);
            Assert.Equal(1, transitions!.BaselineCheckCount);
            Assert.Single(transitions.Regressed);
            Assert.Equal("SQLT-A", transitions.Regressed[0].CheckId);
            Assert.Empty(transitions.Resolved);
        }

        [Fact]
        public void RecordBaseline_DuplicateCheckId_TieKeepsFirstInList_AndBlankCheckIdsRemainUnmerged()
        {
            using var svc = NewService();
            var tSame = new DateTime(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc);

            var firstOnTie = Chk("SQLT-A", passed: true);
            firstOnTie.ExecutedAt = tSame;
            var secondOnTie = Chk("SQLT-A", passed: false);
            secondOnTie.ExecutedAt = tSame;
            var blank1 = Chk("", passed: true);
            var blank2 = Chk("   ", passed: false);

            svc.RecordBaseline("SRV1", compositeScore: 80, new[]
            {
                firstOnTie,
                secondOnTie,
                blank1,
                blank2,
            }, reason: "tie and blank check ids");

            var b = svc.LookupActiveBaseline("SRV1").Baseline;
            Assert.NotNull(b);
            Assert.Equal(3, b!.TotalChecks); // 1 de-duped SQLT-A + 2 unmerged blank CheckIds

            var transitions = svc.ComputeTransitions("SRV1", new[]
            {
                Chk("SQLT-A", passed: false),
            }, currentCompositeScore: 50).Value;

            Assert.NotNull(transitions);
            Assert.Equal(1, transitions!.BaselineCheckCount);
            Assert.Single(transitions.Regressed);
            Assert.Equal("SQLT-A", transitions.Regressed[0].CheckId);
        }
    }
}
