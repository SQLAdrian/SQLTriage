/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>One pass rule (R5). Every number is a SQLTriage heuristic with no outside source; the report prints the rule
/// from this row (<see cref="ChangeVerificationText.RuleWords"/>), so the words and the arithmetic cannot drift apart.</summary>
public sealed record MetricRule(MetricFamily Family, MetricDirection WorseIs, double Floor, bool ImprovedAllowed = true,
    int MinExecutions = 0, bool CacheBased = false, double Percent = 0.25, double RegressedRatio = 0)
{
    public string Words => ChangeVerificationText.RuleWords(this);
}

/// <summary>
/// THE ONE TABLE of rules, directions and floors (brief R5). Default rule: Regressed when worse than the baseline by more
/// than <see cref="MetricRule.Percent"/> AND by more than the floor (Percent 0 = the floor alone); Improved when better by
/// both margins; else Pass. <see cref="MetricFamily.BackupChecksum"/> has its own rule (1 = checksums, 0 = none): Regressed
/// when the baseline had checksums and the check has none, Improved the reverse (mutation m10 goes RED in
/// Gated/ChangeVerificationBackupDiskTests).
/// <see cref="MetricRule.CacheBased"/> rows are "not comparable" across a SQL Server restart (R4). Guard:
/// Gated/ChangeVerificationRulesTests (mutation m1 flips a direction here and goes RED there).
/// </summary>
public static class ChangeVerificationRules
{
    public const int QsMinExecutions = 5;

    public static readonly IReadOnlyList<MetricRule> All = new[]
    {
        new MetricRule(MetricFamily.WaitMsPerSec, MetricDirection.Higher, 50),
        new MetricRule(MetricFamily.TempdbWaitersAvg, MetricDirection.Higher, 1),
        new MetricRule(MetricFamily.TempdbWaitersMax, MetricDirection.Higher, 1),
        new MetricRule(MetricFamily.PagelatchMsPerSec, MetricDirection.Higher, 20),
        new MetricRule(MetricFamily.QsAvgDurationMs, MetricDirection.Higher, 5, MinExecutions: QsMinExecutions),
        new MetricRule(MetricFamily.QsAvgCpuMs, MetricDirection.Higher, 5, MinExecutions: QsMinExecutions),
        // The twin panel's rule (Config/dashboard-config.json, id qs.regressed_queries): more than 2x the historical
        // average with at least 5 runs in the recent window. Same rule; here "historical" is the baseline's 24 hours.
        new MetricRule(MetricFamily.QsRegressedQueries, MetricDirection.Higher, 0, ImprovedAllowed: false, MinExecutions: QsMinExecutions, RegressedRatio: 2),
        new MetricRule(MetricFamily.PageLifeExpectancy, MetricDirection.Lower, 60, ImprovedAllowed: false, CacheBased: true),
        new MetricRule(MetricFamily.AvailableOsMemoryMb, MetricDirection.Lower, 256),
        new MetricRule(MetricFamily.MemoryGrantsPending, MetricDirection.Higher, 1),
        new MetricRule(MetricFamily.PlanCacheMb, MetricDirection.Higher, 50, CacheBased: true),
        new MetricRule(MetricFamily.SingleUsePlans, MetricDirection.Higher, 500, CacheBased: true),
        new MetricRule(MetricFamily.SingleUsePlansMb, MetricDirection.Higher, 50, CacheBased: true),
        new MetricRule(MetricFamily.VersionStoreMb, MetricDirection.Higher, 100),
        new MetricRule(MetricFamily.AutogrowthPerHour, MetricDirection.Higher, 1),
        // Stage B3: the last backup per database and type. Duration: more than 20% AND more than 60 s longer. Size and
        // compressed size: more than 10% AND more than 50 MB bigger. Checksum: its own rule in Judge.
        new MetricRule(MetricFamily.BackupDurationS, MetricDirection.Higher, 60, Percent: 0.20),
        new MetricRule(MetricFamily.BackupSizeMb, MetricDirection.Higher, 50, Percent: 0.10),
        new MetricRule(MetricFamily.BackupCompressedMb, MetricDirection.Higher, 50, Percent: 0.10),
        new MetricRule(MetricFamily.BackupChecksum, MetricDirection.Lower, 0, Percent: 0),
        // Disk headroom: free space lower by more than 2 percentage points, NO relative margin (Percent 0): 25% of a 40%
        // free volume would be 10 points, far past the point a DBA wants to hear about it.
        new MetricRule(MetricFamily.DiskFreePercent, MetricDirection.Lower, 2, Percent: 0),
        // Lane change-plan-4 (R8, opt-in Extended Events): a frozen query's average duration and CPU per run. Regressed when
        // the check's average is at least 2 times the baseline's AND more than 5 ms higher, with at least 5 runs in both
        // windows; Improved the mirror image. Spills (sort + hash warnings) and recompiles per minute per database: the
        // default rule with a floor of 1 and 10 a minute. SQLTriage heuristics with no outside source.
        new MetricRule(MetricFamily.XeQueryAvgDurationMs, MetricDirection.Higher, 5, MinExecutions: QsMinExecutions, RegressedRatio: 2),
        new MetricRule(MetricFamily.XeQueryAvgCpuMs, MetricDirection.Higher, 5, MinExecutions: QsMinExecutions, RegressedRatio: 2),
        new MetricRule(MetricFamily.XeSpillsPerMin, MetricDirection.Higher, 1),
        new MetricRule(MetricFamily.XeRecompilesPerMin, MetricDirection.Higher, 10),
        // Lane change-plan-4 stage B1b (R8, H9, opt-in data profiling): per column. The longest value Regressed when more than
        // 10% shorter (values may have been cut off); the share of empty (NULL) values Regressed when more than 1 percentage
        // point higher (data may have been lost). Neither has an Improved verdict. Judged ONLY scan against scan: a statistics
        // or sample reading is NotComparable in ChangeVerificationReport (critic H9). SQLTriage heuristics, no outside source.
        new MetricRule(MetricFamily.ProfiledMaxLength, MetricDirection.Lower, 0, ImprovedAllowed: false, Percent: 0.10),
        new MetricRule(MetricFamily.ProfiledNullPercent, MetricDirection.Higher, 1, ImprovedAllowed: false, Percent: 0),
    };

    public static MetricRule For(MetricFamily f) => All.Single(r => r.Family == f);

    /// <summary>The verdict of one metric: <paramref name="before"/> against <paramref name="after"/> under its rule.
    /// Either side missing = NotMeasured (the caller shows that side's named state).</summary>
    public static Verdict Judge(MetricRule rule, double? before, double? after)
    {
        if (before is not double b || after is not double a) return Verdict.NotMeasured;
        if (rule.Family == MetricFamily.QsRegressedQueries) return a > 0 ? Verdict.Regressed : Verdict.Pass;
        if (rule.Family == MetricFamily.BackupChecksum) return b > a ? Verdict.Regressed : a > b ? Verdict.Improved : Verdict.Pass;
        if (rule.RegressedRatio > 0)
        {
            // Ratio rule (change-plan-4, the XE query families): at least RegressedRatio times AND past the floor.
            if (a >= rule.RegressedRatio * b && a - b > rule.Floor) return Verdict.Regressed;
            if (rule.ImprovedAllowed && b >= rule.RegressedRatio * a && b - a > rule.Floor) return Verdict.Improved;
            return Verdict.Pass;
        }
        var worse = rule.WorseIs == MetricDirection.Higher ? a - b : b - a;
        var basis = Math.Abs(b);
        bool Beyond(double by) => by > rule.Floor && (rule.Percent == 0 || (basis == 0 ? by > 0 : by / basis > rule.Percent));
        if (Beyond(worse)) return Verdict.Regressed;
        if (rule.ImprovedAllowed && Beyond(-worse)) return Verdict.Improved;
        return Verdict.Pass;
    }

    /// <summary>The regressed-query flag of one statement (the QsRegressedQueries rule): its check-window average is more
    /// than <see cref="MetricRule.RegressedRatio"/> times its baseline average, with at least MinExecutions runs in the check.</summary>
    public static bool IsRegressedQuery(double beforeAvgMs, double afterAvgMs, double afterExecutions)
    {
        var r = For(MetricFamily.QsRegressedQueries);
        return afterExecutions >= r.MinExecutions && beforeAvgMs > 0 && afterAvgMs > r.RegressedRatio * beforeAvgMs;
    }
}
