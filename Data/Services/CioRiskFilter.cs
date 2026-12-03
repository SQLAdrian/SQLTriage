/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Shared open-risk and critical-finding filter for the CIO Dashboard and its PDF export
    /// (INV-2, member m2): counts a finding as open only when
    /// <see cref="CheckClassification.CountsAsPass"/> is false and
    /// <see cref="CheckClassification.IsScorable"/> is true, so client-accepted findings are excluded
    /// from critical counts and Top Risks alongside passed, INFO, SKIP, and WARN rows.
    /// </summary>
    // CioRiskFilter guard: CioDashboardAcceptedCountTests
    internal static class CioRiskFilter
    {
        internal static bool IsOpenScorable(CheckResult r) =>
            !CheckClassification.CountsAsPass(r) && CheckClassification.IsScorable(r);

        internal static bool IsOpenCritical(CheckResult r) =>
            IsOpenScorable(r) && IsCriticalSeverity(r.Severity);

        internal static bool IsCriticalSeverity(string? sev) =>
            sev?.ToLowerInvariant() is "error" or "critical";

        internal static int SeverityRank(string? severity) => severity?.ToLowerInvariant() switch
        {
            "critical" => 4,
            "high" => 3,
            "medium" => 2,
            "low" => 1,
            _ => 0,
        };

        internal static int CountOpenCritical(IEnumerable<CheckResult> results) =>
            results.Count(IsOpenCritical);

        internal static List<CheckResult> SelectTopRisks(IEnumerable<CheckResult> results, int limit = 10) =>
            results.Where(IsOpenScorable)
                   .OrderByDescending(r => SeverityRank(r.Severity))
                   .Take(limit)
                   .ToList();
    }
}
