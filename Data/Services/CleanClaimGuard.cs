/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services
{
    /// <summary>The clean claims a page may print, each only through <see cref="CleanClaimGuard"/>.</summary>
    public enum CleanClaimKind
    {
        /// <summary>The NOC header badge.</summary>
        NocAllClear,
        /// <summary>One NOC server card with no active alert.</summary>
        NocServerOk,
        /// <summary>The NOC active-alerts table when it is empty.</summary>
        NocNoActiveAlerts,
        /// <summary>The /alerts list when it is empty.</summary>
        AlertsWithinThresholds,
        /// <summary>The script-update panel when the verified manifest has nothing newer.</summary>
        ScriptsUpToDate,
        /// <summary>/alerting-config and /xevents when the Extended Events session list is empty (critic B3-C1).</summary>
        XeSessionsNone,
        /// <summary>/diagnostics-roadmap headline when no mapped check fired; arg {0} = the evaluated count (critic B3-C5, hygiene).</summary>
        RoadmapAllPassed,
        /// <summary>/diagnostics-roadmap top-actions line when no mapped check fired (critic B3-C5, hygiene).</summary>
        RoadmapNoFailedFindings,
        /// <summary>/agent-job-guard when the job read answered with no jobs; arg {0} = the server (critic B3-C11).</summary>
        AgentJobsNone,
        /// <summary>/cio power card with no tuning-headroom driver; args {0} = servers, {1} = plural suffix (critic B3-C4).</summary>
        CioPowerNoHeadroom,
        /// <summary>The CIO executive PDF's top high-priority findings when there are none (critic B3-C4).</summary>
        CioNoOpenHighPriority,
        /// <summary>/performance-trends anomaly panel when nothing crossed the threshold; arg {0} = the z threshold (critic B3-C6).</summary>
        PerformanceNoAnomalies,
        /// <summary>/server-config-diff summary badge when the diff is empty (critic B3-C13).</summary>
        ServerConfigNoChanges,
        /// <summary>/server-config-diff body line when the diff is empty (critic B3-C13).</summary>
        ServerConfigMatchesBaseline,
        /// <summary>/server-config-diff status line after a compare with an empty diff (critic B3-C13).</summary>
        ServerConfigCompareNoChanges,
    }

    /// <summary>What a guarded claim renders: the clean words only when <see cref="Clean"/>, else the cannot-see words.</summary>
    public readonly record struct ClaimText(bool Clean, string Text);

    /// <summary>
    /// THE ONE PLACE a page's clean-claim words live (lane framework-m5, ruling O6b). A page asks for a claim and says
    /// whether it has PROOF that the read behind it happened (the alert engine ran and finished an evaluation with no
    /// server failing; the script manifest verified). Without the proof it gets the cannot-see text and the reason,
    /// never the clean words. Census: SQLTriage.Tests.CleanClaimIlCensusTests reads the BUILT assembly's string
    /// literals and goes red when a clean-claim phrase appears in a method outside this type (beyond its frozen
    /// baseline of not-yet-routed sites).
    /// </summary>
    public static class CleanClaimGuard
    {
        /// <summary>The claim for <paramref name="kind"/>: clean words with proof, else the cannot-see sentence with <paramref name="reason"/>.
        /// <paramref name="unknown"/> is how many servers the page cannot vouch for; the NOC pill names that count (Adrian, rider 2 (a)).</summary>
        public static ClaimText Render(CleanClaimKind kind, bool proved, string? reason, int unknown = 0) =>
            proved ? new ClaimText(true, CleanWords(kind)) : new ClaimText(false, NotProvedWords(kind, reason, unknown));

        /// <summary>The claim for a kind whose clean words carry values (critic B3-C2): the clean words are a composite
        /// format string inside this type, filled from <paramref name="args"/>; markup stays in the page around the
        /// returned text. ⚠ An int passed positionally as the only extra argument binds to the overload above (its
        /// <c>unknown</c>), so callers pass <c>args: new object[] { ... }</c>. Pinned by CleanClaimBatchThreeTests.</summary>
        public static ClaimText Render(CleanClaimKind kind, bool proved, string? reason, params object[] args) =>
            proved
                ? new ClaimText(true, string.Format(System.Globalization.CultureInfo.CurrentCulture, CleanWords(kind), args ?? Array.Empty<object>()))
                : new ClaimText(false, NotProvedWords(kind, reason, 0));

        // Moved into the guard from the /config-diff page by critic finding B3-C13.
        [SpConfigureSite(SpConfigureSiteKind.Display, SpConfigureSiteProfile.Both, "the clean sentence the configuration diff page shows, moved unchanged into the guard; text only, keys nothing")]
        private static string CleanWords(CleanClaimKind kind) => kind switch
        {
            CleanClaimKind.NocAllClear => "All Clear",
            CleanClaimKind.NocServerOk => "OK — no active alerts", // voice-lint:allow the NOC card's existing text, moved unchanged into the guard
            CleanClaimKind.NocNoActiveAlerts => "No active alerts across any server.",
            CleanClaimKind.AlertsWithinThresholds => "No active alerts. All monitored conditions are within thresholds.",
            CleanClaimKind.ScriptsUpToDate => "All scripts are up to date.",
            CleanClaimKind.XeSessionsNone => "No Extended Event sessions found on this server.",
            CleanClaimKind.RoadmapAllPassed => "All {0} checks passed across selected servers. No findings require action.",
            CleanClaimKind.RoadmapNoFailedFindings => "No failed findings — all checks passed successfully.", // voice-lint:allow the roadmap's existing text, moved unchanged into the guard
            CleanClaimKind.AgentJobsNone => "No SQL Agent jobs found on {0}.",
            CleanClaimKind.CioPowerNoHeadroom => "No tuning-headroom signal detected across {0} connected server{1} — power plan healthy, no parallelism or index findings.", // voice-lint:allow the CIO card's existing text, moved into the guard without its <strong>
            CleanClaimKind.CioNoOpenHighPriority => "No open high-priority findings.",
            CleanClaimKind.PerformanceNoAnomalies => "No anomalies detected in the selected range at ≥{0}σ.",
            CleanClaimKind.ServerConfigNoChanges => "No changes detected",
            CleanClaimKind.ServerConfigMatchesBaseline => "All sp_configure settings match the baseline.",
            CleanClaimKind.ServerConfigCompareNoChanges => "Compare complete — no changes.", // voice-lint:allow the page's existing status text, moved unchanged into the guard
            _ => "",
        };

        private static string NotProvedWords(CleanClaimKind kind, string? reason, int unknown)
        {
            var why = string.IsNullOrWhiteSpace(reason) ? "nothing was measured" : reason.Trim().TrimEnd('.');
            return kind switch
            {
                CleanClaimKind.NocAllClear => unknown > 0 ? $"{unknown} Unknown" : "Not known",
                CleanClaimKind.NocServerOk => "UNKNOWN: " + why,
                CleanClaimKind.ScriptsUpToDate => $"Cannot see - the script update check did not run: {why}. This is not a clean result.",
                // Critic B3-C1 / B3-C4 / B3-C5 / B3-C6 / ServerConfigDiff drafts (batch 3 ruling 2), verbatim.
                CleanClaimKind.XeSessionsNone => $"Cannot see - the Extended Events session list could not be read: {why}. This is not a clean result.",
                CleanClaimKind.RoadmapAllPassed or CleanClaimKind.RoadmapNoFailedFindings =>
                    $"Cannot see - the audit files could not be scored: {why}. This is not a clean result.",
                CleanClaimKind.CioPowerNoHeadroom => $"Cannot see - tuning headroom was not assessed: {why}. This is not a clean result.",
                CleanClaimKind.PerformanceNoAnomalies => $"Cannot see - the wait history for this range could not be compared: {why}. This is not a clean result.",
                CleanClaimKind.ServerConfigNoChanges or CleanClaimKind.ServerConfigMatchesBaseline or CleanClaimKind.ServerConfigCompareNoChanges =>
                    $"Cannot see - the configuration comparison did not run: {why}. This is not a clean result.",
                // No unproved sentence is ruled for these two (batch 3 STOP): they print the established muted empty-cell
                // glyph, no words. /agent-job-guard reaches its claim only after a read that answered (_jobsWereRead).
                CleanClaimKind.AgentJobsNone or CleanClaimKind.CioNoOpenHighPriority => "—", // voice-lint:allow the established empty-cell glyph
                _ => $"No alerts are firing, but {why}, so this is not a clean result.",
            };
        }
    }
}
