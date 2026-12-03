/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// A ratchet against inline-style debt in source .razor markup, born from the gemini-salvage
    /// lane (2026-08-31, plan §4 item 6 / §5). Gemini's diff extracted 15 files' <c>&lt;style&gt;</c>
    /// blocks into <c>wwwroot/css/*.css</c> (a genuine improvement, kept). The inline
    /// <c>style="..."</c> ATTRIBUTE count on individual elements is a separate, much larger debt
    /// (3787 occurrences across 111 files, frozen below) that the extractions did not touch and
    /// this test does not try to fix. It only stops the count from growing.
    ///
    /// <para><b>The ratchet contract.</b> <see cref="FrozenPerFile"/> and
    /// <see cref="StyleAttributeBaseline"/> were re-measured on 2026-08-31 on
    /// ruling on the verify round" were applied (every inline colour change in <c>*.razor</c> restored
    /// to <c>main</c>'s exact value) and after the <c>app.css</c> import-order cascade fix, then
    /// RE-FROZEN the same day after "§5 ADDENDUM 2" ruled five more files back to <c>main</c> in full
    /// (AgentJobTimeline, ComplianceBoard, DiagnosticsRoadmap, Governance, and VulnerabilityAssessment
    /// minus its <c>&lt;style&gt;</c>-block extraction). That re-freeze RAISED the numbers, by +62:
    /// the lane had been converting inline styles to CSS classes, and the conversions were reverted
    /// because one of them (AgentJobTimeline's Gantt bars) dropped working colour fallbacks onto
    /// tokens defined nowhere and rendered the bars transparent. The debt came back with the
    /// shipped appearance; the shipped appearance wins. This is the "raise it explicitly, with a
    /// reason" path in <see cref="No_source_razor_file_grew_its_inline_style_count"/>'s own failure
    /// message, exercised deliberately and once. Cross-check anchoring the freeze: every file in the
    /// map below now equals its count on <c>main</c> (<c>fc67a2c</c>) except
    /// <c>Pages/PerformanceReport.razor</c>, +1 for the kept try/catch error-alert fix. Numbers may
    /// only go DOWN. If a change removes inline <c>style=</c> attributes (an extraction, a cleanup),
    /// lower the affected map entries and the total in the SAME commit — a ratchet that lags its own
    /// improvement stops being evidence of anything. If a change legitimately needs to ADD one, that is
    /// a decision for a human to make explicitly by editing this map with a reason, not something a
    /// failing CI run should be worked around silently.</para>
    ///
    /// <para><b>Why per-file, not one total.</b> The first version of this test froze a single total.
    /// The 2026-08-31 verifier mutation-proved that it failed correctly but named the ten LARGEST
    /// files, none of which had changed — a developer tripping it in CI was pointed at the wrong
    /// code. The frozen map below lets the failure name exactly the file that grew, plus any file
    /// that acquired its first inline style.</para>
    ///
    /// <para><b>What this does and does not prove.</b> It is a lint on markup text, not a render —
    /// it cannot tell a necessary one-off inline style from a copy-pasted card border. It cannot
    /// distinguish a swap's target token from an unrelated new inline style landing in the same
    /// commit. It only pins a number, per file, and a direction.</para>
    /// </summary>
    public class UiDebtRatchetTests
    {
        /// <summary>Frozen 2026-08-31 — the sum of <see cref="FrozenPerFile"/>. Kept as its own
        /// constant so a half-finished edit (map lowered, total not, or the reverse) fails loudly in
        /// <see cref="Frozen_map_sum_equals_the_frozen_total"/> instead of silently slackening.</summary>
        // 3787 until 2026-09-09. -3: the operator-picker-mailchain lane converted three inline
        // styles on Pages/ServerConfiguration.razor to CSS classes and the map was left at 75 while the
        // page measured 72, so three new inline styles were free (gate finding F5, proved by mutation:
        // an added style="x" left this class 3/3 green). Lowered to the measured count in the fix round.
        // 3784 until 2026-09-22. -2: sweep 2 (lane sweep2-wp2a) moved the routed-query notice on
        // Pages/Alerts.razor from two inline styles to the .routed-query-notice class in Alerts.css.
        // 3782 until 2026-09-25. -2: lane alert-routing-wiring replaced the daily-summary tick on
        // Pages/Alerts.razor (a label and a checkbox, one inline style each) with the
        // .alert-summary-optout class in Alerts.css; lowered to the measured count so the two are not free.
        // 3780 until 2026-10-15. -11: lane one-instance-selector-scales-to-many deleted
        // Components/Shared/GlobalServerSelector.razor (6; replaced by ServerSelector Global mode, styled in
        // ServerSelector.css), DynamicDashboard's header instance <select> and its label (2) and Sessions'
        // unreachable "Select Instance" button list (3); each lowered to the measured count.
        // 3769 until 2026-10-20. -34: Pages/BuildProfile.razor deleted (build-profile authoring left the app).
        // 3733 until 2026-10-26. -1: Components/Dashboards/LiveDashboard.razor, its one inline style sat in a dead
        // commented block that was removed (lane bundle-dashboard-refresh-default).
        // 3732 until 2026-11-10. -9: lane patch-currency rewrote Pages/Servers.razor's patch-level card line and
        // patch modal on CSS classes in app.css (.server-patch-line, .patches-modal-dialog/-heading/-story/-actions);
        // lowered to the measured count so the nine are not free.
        // 3723 until 2026-11-30. -3: lane wave3-queue-fixes moved the three inline style attributes on
        // Components/Layout/MainLayout.razor (.global-toolbar, .global-toolbar-left, .global-user-actions) into app.css.
        // 3720 until 2026-12-01. -24 net: lane antigravity-waves-1-7-land, stage A2 wave 2, re-measured at c557eda7.
        // LOWERED to the measured count (-32): Components/Layout/MainLayout.razor 27 -> 20, Components/Shared/ServerModeToggle.razor
        // 1 -> 0 (row removed), Pages/Alerts.razor 238 -> 237, Pages/FullAudit.razor 35 -> 27, Pages/Settings.razor 421 -> 406.
        // RAISED on purpose (+8), each a new line a ruled change shows, written in its page's existing inline style:
        // Pages/CapacityConsolidation.razor 46 -> 49 (W1R4, W7-05: the "could not read the consolidation settings" note, its
        // Retry button, and the per-server switches could-not-read note); Pages/PerformanceTrends.razor 50 -> 52 (K7, W7-04: the
        // two "baseline could not be read" notes); Pages/Remediation.razor 275 -> 276 (K8, W5-05: the "Preview only" line of a
        // ruled refusal, two added and one removed elsewhere); Pages/ScheduledTasks.razor 51 -> 53 (K7b: "Execution history
        // could not be read" and its icon).
        private const int StyleAttributeBaseline = 3696;

        private static readonly Regex StyleAttr = new(@"style=[""']", RegexOptions.Compiled);
        private static readonly Regex StyleBlock = new(@"<style\b", RegexOptions.Compiled);

        /// <summary>
        /// Repo-relative path (forward slashes, ordinal comparison) to inline <c>style=</c>
        /// attribute count, measured 2026-08-31. Only files with a non-zero count appear; a file
        /// absent from this map is expected to carry ZERO inline styles, so its first one is
        /// reported as a new offender by name.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, int> FrozenPerFile =
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["Components/DevTools/PerfLoadWaterfall.razor"] = 7,
                ["Components/Layout/DashboardToolbar.razor"] = 1,
                ["Components/Layout/MainLayout.razor"] = 20,
                ["Components/Layout/NavMenu.razor"] = 36,
                ["Components/Layout/StatusBar.razor"] = 2,
                ["Components/Shared/ActivateFullAuditCard.razor"] = 4,
                ["Components/Shared/AddSectionModal.razor"] = 4,
                ["Components/Shared/AdminGuard.razor"] = 5,
                ["Components/Shared/BarGauge.razor"] = 2,
                ["Components/Shared/BaselineSeedingProgress.razor"] = 10,
                ["Components/Shared/BlockingTreeViewer.razor"] = 3,
                ["Components/Shared/BoundaryCanary.razor"] = 1,
                ["Components/Shared/CheckValidatorTable.razor"] = 49,
                ["Components/Shared/DashboardPanelWrapper.razor"] = 1,
                ["Components/Shared/DataGrid.razor"] = 8,
                ["Components/Shared/DeadlockViewer.razor"] = 55,
                ["Components/Shared/DeltaStatCard.razor"] = 3,
                ["Components/Shared/DynamicDashboard.razor"] = 24,
                ["Components/Shared/DynamicPanel.razor"] = 13,
                ["Components/Shared/FixPowerBadge.razor"] = 1,
                ["Components/Shared/GovernanceTimeline.razor"] = 20,
                ["Components/Shared/HealthBadge.razor"] = 3,
                ["Components/Shared/LoadingIndicator.razor"] = 3,
                ["Components/Shared/OnboardingWizard.razor"] = 13,
                ["Components/Shared/PageLoadingSpinner.razor"] = 3,
                ["Components/Shared/PanelEditorModal.razor"] = 33,
                ["Components/Shared/QueryPlanModal.razor"] = 31,
                ["Components/Shared/ReleaseNotesModal.razor"] = 9,
                // Lane service-first-u8-stage3 (C13.4): 21 inline styles MOVED unchanged out of ServiceManagement.razor
                // (108 -> 87) into the extracted, private-build-only panel. Net zero.
                ["Components/Shared/ScriptUpdatePanel.razor"] = 21,
                ["Components/Shared/SectionEditorModal.razor"] = 4,
                ["Components/Shared/SessionBubbleView.razor"] = 3,
                ["Components/Shared/SessionDetailPanel.razor"] = 9,
                ["Components/Shared/SessionLegend.razor"] = 1,
                ["Components/Shared/StatCard.razor"] = 2,
                ["Components/Shared/ToggleSwitch.razor"] = 1,
                ["Components/Shared/WelcomeTourOverlay.razor"] = 1,
                ["Pages/About.razor"] = 5,
                ["Pages/AccessSurface.razor"] = 77,
                ["Pages/AdvancedReporting.razor"] = 2,
                ["Pages/AgentJobGuard.razor"] = 47,
                ["Pages/AgentJobSync.razor"] = 46,
                ["Pages/AgentJobTimeline.razor"] = 14,
                ["Pages/AlertingConfig.razor"] = 210,
                ["Pages/Alerts.razor"] = 237,
                ["Pages/AlertsNoc.razor"] = 76,
                ["Pages/AppMetrics.razor"] = 10,
                ["Pages/AuditLogViewer.razor"] = 8,
                ["Pages/BaselineProgress.razor"] = 36,
                ["Pages/Benchmark.razor"] = 8,
                ["Pages/BestPractice.razor"] = 43,
                ["Pages/BlitzDashboard.razor"] = 3,
                ["Pages/BlockingForensics.razor"] = 3,
                ["Pages/CapacityConsolidation.razor"] = 49,
                ["Pages/CapacityPlanning.razor"] = 66,
                ["Pages/CheckTrend.razor"] = 7,
                ["Pages/CheckValidator.razor"] = 26,
                ["Pages/Checks.razor"] = 70,
                ["Pages/CioDashboard.razor"] = 63,
                ["Pages/CodeHotspots.razor"] = 5,
                ["Pages/ComplianceBoard.razor"] = 17,
                ["Pages/ComplianceMap.razor"] = 7,
                ["Pages/ComplianceTree.razor"] = 6,
                ["Pages/DbaTools.razor"] = 26,
                ["Pages/DiagnosticsRoadmap.razor"] = 242,
                ["Pages/DiskIo.razor"] = 2,
                ["Pages/Documentation.razor"] = 12,
                ["Pages/EditAuditScripts.razor"] = 10,
                ["Pages/EnvironmentView.razor"] = 47,
                ["Pages/FullAudit.razor"] = 27,
                ["Pages/Governance.razor"] = 26,
                ["Pages/Health.razor"] = 9,
                ["Pages/ImportResults.razor"] = 33,
                ["Pages/IndexAnalysis.razor"] = 2,
                ["Pages/InstallationHelper.razor"] = 25,
                ["Pages/Login.razor"] = 9,
                ["Pages/MaintenanceRecommendations.razor"] = 13,
                ["Pages/OffboardingTrace.razor"] = 55,
                ["Pages/Onboarding.razor"] = 5,
                ["Pages/PerformanceReport.razor"] = 30,
                ["Pages/PerformanceTrends.razor"] = 52,
                ["Pages/Playbooks.razor"] = 5,
                ["Pages/Portal/ExportPack.razor"] = 87,
                ["Pages/Portal/PortalStatus.razor"] = 73,
                ["Pages/Portal/PublishToPortal.razor"] = 23,
                ["Pages/Premium.razor"] = 45,
                ["Pages/QueryExecutor.razor"] = 16,
                ["Pages/QuickCheck.razor"] = 12,
                ["Pages/Remediation.razor"] = 276,
                ["Pages/RemediationLab.razor"] = 19,
                ["Pages/RemediationTuner.razor"] = 4,
                ["Pages/ReplicationMap.razor"] = 1,
                ["Pages/ReportBundles.razor"] = 43,
                ["Pages/RiskReport.razor"] = 8,
                ["Pages/ScheduledTasks.razor"] = 53,
                ["Pages/SchedulerHealth.razor"] = 1,
                ["Pages/ServerComparison.razor"] = 11,
                ["Pages/ServerConfigDiff.razor"] = 2,
                ["Pages/ServerConfiguration.razor"] = 72,
                ["Pages/ServerDocs.razor"] = 1,
                ["Pages/Servers.razor"] = 28,
                ["Pages/ServiceManagement.razor"] = 87,
                ["Pages/Services.razor"] = 13,
                ["Pages/Sessions.razor"] = 5,
                ["Pages/Settings.razor"] = 406,
                ["Pages/SodMatrix.razor"] = 135,
                ["Pages/TestPlan.razor"] = 3,
                ["Pages/VulnerabilityAssessment.razor"] = 94,
                ["Pages/XEvents.razor"] = 1,
            };

        /// <summary>
        /// Every source <c>.razor</c> file: the whole repo tree, excluding the top-level
        /// <c>Tests/</c> directory and any <c>bin/</c> or <c>obj/</c> build-output directory
        /// anywhere in the tree (mirrors <see cref="RawPassedScan.IsBuildOutput"/>'s exclusion,
        /// widened to also drop <c>Tests/</c> so a fixture or a copied Markup dump under a test
        /// project can never inflate the count).
        /// </summary>
        private static List<string> SourceRazorFiles()
        {
            var root = RawPassedScan.RepoRoot();
            var sep = Path.DirectorySeparatorChar;

            return Directory
                .EnumerateFiles(root.FullName, "*.razor", SearchOption.AllDirectories)
                .Where(f =>
                {
                    var p = f.Replace('/', sep);
                    return !p.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
                        && !p.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
                        && !p.Contains($"{sep}Tests{sep}", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }

        private static string Rel(string path) =>
            Path.GetRelativePath(RawPassedScan.RepoRoot().FullName, path).Replace('\\', '/');

        private static int CountInFile(string path, Regex pattern) =>
            pattern.Matches(File.ReadAllText(path)).Count;

        private static Dictionary<string, int> MeasurePerFile()
        {
            var measured = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in SourceRazorFiles())
            {
                var n = CountInFile(f, StyleAttr);
                if (n > 0)
                {
                    measured[Rel(f)] = n;
                }
            }

            return measured;
        }

        [Fact]
        public void Frozen_map_sum_equals_the_frozen_total()
        {
            var sum = FrozenPerFile.Values.Sum();
            Assert.True(sum == StyleAttributeBaseline,
                $"The frozen per-file map sums to {sum} but {nameof(StyleAttributeBaseline)} is " +
                $"{StyleAttributeBaseline}. Both are edited by hand; edit them together, in the same " +
                "commit, from one measurement.");
        }

        [Fact]
        public void No_source_razor_file_grew_its_inline_style_count()
        {
            var measured = MeasurePerFile();

            var grew = measured
                .Where(kv => FrozenPerFile.TryGetValue(kv.Key, out var frozen) && kv.Value > frozen)
                .Select(kv => $"  {kv.Key}: frozen {FrozenPerFile[kv.Key]} -> measured {kv.Value} " +
                              $"(+{kv.Value - FrozenPerFile[kv.Key]})")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            var appeared = measured
                .Where(kv => !FrozenPerFile.ContainsKey(kv.Key))
                .Select(kv => $"  {kv.Key}: frozen 0 (absent from the map) -> measured {kv.Value}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            if (grew.Count == 0 && appeared.Count == 0)
            {
                return;
            }

            var total = measured.Values.Sum();
            var shrank = measured
                .Where(kv => FrozenPerFile.TryGetValue(kv.Key, out var frozen) && kv.Value < frozen)
                .Select(kv => $"  {kv.Key}: frozen {FrozenPerFile[kv.Key]} -> measured {kv.Value}")
                .Concat(FrozenPerFile.Keys.Where(k => !measured.ContainsKey(k))
                    .Select(k => $"  {k}: frozen {FrozenPerFile[k]} -> measured 0"))
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            var lines = new List<string>
            {
                $"Inline style=\"/style=' attributes grew. Total {total} vs frozen " +
                $"{StyleAttributeBaseline} (delta {total - StyleAttributeBaseline}). " +
                "The ratchet only tightens — either undo the new inline styles (prefer a CSS class or " +
                "an existing wwwroot/css/*.css rule) or, if the growth is deliberate, raise the entry " +
                $"in {nameof(FrozenPerFile)} AND {nameof(StyleAttributeBaseline)} explicitly, with a reason.",
            };

            if (grew.Count > 0)
            {
                lines.Add($"Files that GREW ({grew.Count}):");
                lines.AddRange(grew);
            }

            if (appeared.Count > 0)
            {
                lines.Add($"Files that gained their FIRST inline style ({appeared.Count}):");
                lines.AddRange(appeared);
            }

            if (shrank.Count > 0)
            {
                lines.Add($"For context, files that shrank since the freeze ({shrank.Count}) — " +
                          "lowering their map entries is welcome, but it does not license the growth above:");
                lines.AddRange(shrank);
            }

            Assert.Fail(string.Join("\n", lines));
        }

        [Fact]
        public void No_source_razor_file_has_a_scoped_style_block()
        {
            // A true floor, not a ratchet: the 2026-08-30/31 extractions moved every <style> block
            // out of source .razor files and into wwwroot/css/*.css (CLAUDE.md convention). Zero is
            // the correct permanent value here, not a number to be lowered later.
            var files = SourceRazorFiles();
            var offenders = files
                .Where(f => CountInFile(f, StyleBlock) > 0)
                .Select(Rel)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            Assert.True(offenders.Count == 0,
                "Found <style> block(s) reintroduced into source .razor files (should have been " +
                "extracted to wwwroot/css/*.css): " + string.Join(", ", offenders));
        }
    }
}
