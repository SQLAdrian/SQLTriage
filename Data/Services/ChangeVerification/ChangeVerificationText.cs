/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Services.QueryContext;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>
/// EVERY client-visible string of the change verification loop (lane change-plan-3-verification-loop, brief R10): the
/// Before/after PDF, the named states, the refusals and the plan id line the change plan prints. The wording goes to
/// Adrian as ONE question before landing; an edit after his answer is a diff of this file only. No footprint claim and
/// no index-DDL-shaped literal sits here (FootprintClaimCensusTests, IndexDdlEmissionCensusTests).
/// </summary>
public static class ChangeVerificationText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Utc(DateTime t) =>
        DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss", Inv) + " UTC";

    public static string N(double v, int decimals = 1) => v.ToString("N" + decimals, Inv);

    // ── the plan id, printed by the change plan PDF and .sql (R1) ──

    public const string LabelPlanId = "Plan id";
    public static string PlanIdLine(string planId) => LabelPlanId + ": " + planId;

    // ── capture kinds ──

    public static string KindName(CaptureKind k) => k switch
    {
        CaptureKind.Before => "Before",
        CaptureKind.H1 => "1 hour",
        CaptureKind.H24 => "24 hours",
        CaptureKind.W1 => "1 week",
        _ => k.ToString(),
    };

    // ── the Before/after PDF (R8 b) ──

    public static string Title(string server) => "Before and after: " + server;
    public static string FooterMeta(string server, DateTime generatedUtc) => $"SQLTriage. {Title(server)}. Generated {Utc(generatedUtc)}.";
    public const string SectionPlan = "The plan";
    public const string SectionChecks = "When each check ran";
    public const string SectionMetrics = "Before and after, metric by metric";
    public const string SectionRegressions = "Regressions";
    public const string LabelServer = "Server";
    public const string LabelGenerated = "Plan generated";
    public const string LabelStatus = "Status";
    public const string LabelApplied = "Change applied (as the DBA stated)";
    public const string LabelAppliedServer = "Change applied, server time";
    public const string LabelBaseline = "Baseline taken";
    public const string LabelBaselineAge = "Baseline age when applied";
    public const string NotApplied = "not marked applied yet";
    public const string ColCheck = "Check";
    public const string ColDue = "Due";
    public const string ColRan = "Ran";
    public const string ColState = "State";
    public const string ColMetric = "Metric";
    public const string ColBefore = "Before";
    public const string ColRule = "Rule";
    public const string ColVerdict = "Verdict";
    public const string NothingInSection = "Nothing in this section.";
    public const string NoRegression = "No metric regressed at the latest check.";
    public const string HeuristicNote =
        "Every rule below is a SQLTriage heuristic with no outside source. Event counts are rates per hour over each check's own two-minute window, the baseline's included. Query Store compares the 24 hours before the baseline with the time since the change.";
    public const string QueryListNote =
        "Query Store rows follow the 20 statements with the most elapsed time in the plan cache when the baseline was taken.";
    public const string BackupDiskNote =
        "Backup rows compare the last backup of each database and type that finished before the baseline with the last one that finished between the change and each check. Free space is read once, at the end of each check.";
    /// <summary>The line the Before/after report prints, under <see cref="BackupDiskNote"/>, for a capture whose disk
    /// read left out files that are not online (gate A3, finding F4; ruling A3-2-R4): the capture's name, then THE ONE
    /// SENTENCE (<see cref="VolumeStatsSql.NotOnlineFilesNote"/>). Empty when the count is 0.</summary>
    public static string DiskNotOnlineLine(CaptureKind k, int count) =>
        count <= 0 ? "" : KindName(k) + ": " + VolumeStatsSql.NotOnlineFilesNote(count);
    public const string NotTakenYet = "not taken yet";

    public static string StatusName(PlanStatus s) => s switch
    {
        PlanStatus.Made => "made, not applied",
        PlanStatus.Applied => "applied",
        PlanStatus.Closed => "closed",
        _ => s.ToString(),
    };

    public static string StateName(CaptureState s) => s switch
    {
        CaptureState.Due => "waiting to run",
        CaptureState.Running => "running",
        CaptureState.Done => "done",
        CaptureState.Failed => "failed",
        _ => s.ToString(),
    };

    public static string RanLate(DateTime dueUtc, DateTime ranUtc) =>
        ranUtc - dueUtc > TimeSpan.FromMinutes(5) ? $"{Utc(ranUtc)} (ran late: due {Utc(dueUtc)})" : Utc(ranUtc);

    public static string Age(TimeSpan t) =>
        t.TotalHours >= 1 ? N(t.TotalHours) + " h" : N(t.TotalMinutes, 0) + " min";

    public static string BeforeAndAfterFileName(string safeServer, string planIdShort, string stamp) =>
        $"{safeServer}_before-after_{planIdShort}_{stamp}.pdf";

    // ── metric names and units ──

    public static string MetricName(MetricFamily f, string? database, string? obj) => f switch
    {
        MetricFamily.WaitMsPerSec => "Wait time, " + obj,
        MetricFamily.TempdbWaitersAvg => "tempdb PAGELATCH waiting tasks (average)",
        MetricFamily.TempdbWaitersMax => "tempdb PAGELATCH waiting tasks (highest)",
        MetricFamily.PagelatchMsPerSec => "PAGELATCH wait time, all types",
        MetricFamily.QsAvgDurationMs => $"Query {obj} in {database}: average duration",
        MetricFamily.QsAvgCpuMs => $"Query {obj} in {database}: average CPU",
        MetricFamily.QsRegressedQueries => $"Regressed queries in {database}",
        MetricFamily.PageLifeExpectancy => "Page life expectancy",
        MetricFamily.AvailableOsMemoryMb => "Available OS memory",
        MetricFamily.MemoryGrantsPending => "Memory grants pending",
        MetricFamily.PlanCacheMb => "Plan cache size",
        MetricFamily.SingleUsePlans => "Single-use ad hoc plans",
        MetricFamily.SingleUsePlansMb => "Single-use ad hoc plans, size",
        MetricFamily.VersionStoreMb => "Version store size",
        MetricFamily.AutogrowthPerHour => database is null ? "Autogrowth events, all databases" : $"Autogrowth events, {database}, file {obj}",
        MetricFamily.BackupDurationS or MetricFamily.BackupSizeMb or MetricFamily.BackupCompressedMb or MetricFamily.BackupChecksum when database is null =>
            "Backups, all databases",
        MetricFamily.BackupDurationS => $"{obj} backup of {database}: duration",
        MetricFamily.BackupSizeMb => $"{obj} backup of {database}: size",
        MetricFamily.BackupCompressedMb => $"{obj} backup of {database}: size after compression",
        MetricFamily.BackupChecksum => $"{obj} backup of {database}: checksums",
        MetricFamily.DiskFreePercent => obj is null ? "Free space, all volumes" : database is null ? $"Free space on {obj}" : $"Free space on {obj} ({database} files)",
        MetricFamily.XeQueryAvgDurationMs => GuardedCaptureText.XeQueryDurationName(database, obj),
        MetricFamily.XeQueryAvgCpuMs => GuardedCaptureText.XeQueryCpuName(database, obj),
        MetricFamily.XeSpillsPerMin => GuardedCaptureText.XeSpillsName(database),
        MetricFamily.XeRecompilesPerMin => GuardedCaptureText.XeRecompilesName(database),
        MetricFamily.ProfiledMaxLength => GuardedCaptureText.ProfiledMaxLengthName(database, obj),
        MetricFamily.ProfiledNullPercent => GuardedCaptureText.ProfiledNullPercentName(database, obj),
        _ => f.ToString(),
    };

    public static string Unit(MetricFamily f) => f switch
    {
        MetricFamily.WaitMsPerSec or MetricFamily.PagelatchMsPerSec => "ms/s",
        MetricFamily.TempdbWaitersAvg or MetricFamily.TempdbWaitersMax => "tasks",
        MetricFamily.QsAvgDurationMs or MetricFamily.QsAvgCpuMs or MetricFamily.XeQueryAvgDurationMs or MetricFamily.XeQueryAvgCpuMs => "ms",
        MetricFamily.XeSpillsPerMin => "spills/min",
        MetricFamily.XeRecompilesPerMin => "recompiles/min",
        MetricFamily.ProfiledMaxLength => "characters",
        MetricFamily.ProfiledNullPercent => "% empty",
        MetricFamily.QsRegressedQueries => "queries",
        MetricFamily.PageLifeExpectancy => "s",
        MetricFamily.AvailableOsMemoryMb or MetricFamily.PlanCacheMb or MetricFamily.SingleUsePlansMb or MetricFamily.VersionStoreMb => "MB",
        MetricFamily.MemoryGrantsPending => "pending",
        MetricFamily.SingleUsePlans => "plans",
        MetricFamily.AutogrowthPerHour => "events/h",
        MetricFamily.BackupDurationS => "s",
        MetricFamily.BackupSizeMb or MetricFamily.BackupCompressedMb => "MB",
        MetricFamily.DiskFreePercent => "% free",
        _ => "",
    };

    /// <summary>The unit for a number in a rule sentence: singular for exactly 1 (Adrian, Q7 2026-10-22: a rule never prints
    /// "1 spills/min"; applied to every plural unit, ruling 2026-10-22-0221). Census: ChangeVerificationRulesTests.</summary>
    public static string UnitFor(MetricFamily f, double value)
    {
        var u = Unit(f);
        if (value != 1) return u;
        return u switch
        {
            "tasks" => "task", "queries" => "query", "plans" => "plan", "characters" => "character",
            "spills/min" => "spill/min", "recompiles/min" => "recompile/min", "events/h" => "event/h",
            _ => u,
        };
    }

    public const string WithChecksums = "with checksums";
    public const string WithoutChecksums = "no checksums";

    public static string Value(MetricFamily f, double v, double? executions)
    {
        if (f == MetricFamily.BackupChecksum) return v >= 0.5 ? WithChecksums : WithoutChecksums;
        var s = N(v, f is MetricFamily.QsRegressedQueries or MetricFamily.SingleUsePlans or MetricFamily.MemoryGrantsPending ? 0 : 1) + " " + Unit(f);
        return executions is { } e ? s + $" ({N(e, 0)} runs)" : s;
    }

    public static string VerdictName(Verdict v) => v switch
    {
        Verdict.Pass => "Pass",
        Verdict.Improved => "Improved",
        Verdict.Regressed => "Regressed",
        Verdict.NotMeasured => "Not measured",
        Verdict.NotComparable => "Not comparable",
        _ => v.ToString(),
    };

    // ── the rule, printed from ChangeVerificationRules (R5) ──

    public static string RuleWords(MetricRule r)
    {
        if (r.Family == MetricFamily.QsRegressedQueries)
            return $"Regressed when any of the baseline's queries runs more than {N(r.RegressedRatio, 0)} times its baseline average duration, with at least {r.MinExecutions} runs in the check window. SQLTriage heuristic.";
        if (r.RegressedRatio > 0)
            return $"Regressed when the average is at least {N(r.RegressedRatio, 0)} times the baseline average and more than {N(r.Floor, 0)} {UnitFor(r.Family, r.Floor)} higher. Improved when the baseline average is at least {N(r.RegressedRatio, 0)} times this one and more than {N(r.Floor, 0)} {UnitFor(r.Family, r.Floor)} lower. Otherwise Pass. Needs at least {r.MinExecutions} runs in both windows. SQLTriage heuristic.";
        if (r.Family == MetricFamily.BackupChecksum)
            return "Regressed when the baseline backup had checksums and this one has none. Improved when the reverse. Otherwise Pass. SQLTriage heuristic.";
        // Lane change-plan-4 stage B1b (H9): the two profiled families, from their rule row.
        if (r.Family == MetricFamily.ProfiledMaxLength)
            return $"Regressed when the longest value is shorter than the baseline by more than {N(r.Percent * 100, 0)}%. " + ExactOnly;
        if (r.Family == MetricFamily.ProfiledNullPercent)
            return $"Regressed when the share of empty values is higher than the baseline by more than {N(r.Floor, 0)} percentage point. " + ExactOnly;
        var worse = r.WorseIs == MetricDirection.Higher ? "higher" : "lower";
        var better = r.WorseIs == MetricDirection.Higher ? "lower" : "higher";
        var floor = N(r.Floor, r.Floor % 1 == 0 ? 0 : 1) + " " + (r.Family == MetricFamily.DiskFreePercent ? (r.Floor == 1 ? "percentage point" : "percentage points") : UnitFor(r.Family, r.Floor));
        var s = r.Percent == 0
            ? $"Regressed when {worse} than the baseline by more than {floor}."
            : $"Regressed when {worse} than the baseline by more than {N(r.Percent * 100, 0)}% and by more than {floor}.";
        s += r.ImprovedAllowed
            ? $" Improved when {better} by the same margins. Otherwise Pass."
            : " No Improved verdict: it grows with uptime. Otherwise Pass.";
        if (r.MinExecutions > 0) s += $" Needs at least {r.MinExecutions} runs in both windows.";
        return s + " SQLTriage heuristic.";
    }

    /// <summary>Lane change-plan-4 stage B1b (H9): the tail of the two profiled rules.</summary>
    public const string ExactOnly =
        "Judged only when both readings are exact, from a full read of a small table; a reading from statistics or a sample gets no verdict. No Improved verdict. Otherwise Pass. SQLTriage heuristic.";

    // ── named states (I4): never 0, blank or a number from another window ──

    public static string NoPermission(string permission) => $"not measured: the login does not hold {permission}";
    public static string QueryStoreState(QueryStoreDbState s) => "not measured: " + QueryContextText.QsStateShort(s);
    public static string NoIntervalYet(int? minutes) =>
        "not measured: no Query Store interval wholly after the change yet" + (minutes is { } m ? $" (interval length {m} min)" : "");
    public const string QueryNotInStore = "not measured: Query Store holds no row for this query in the window";
    public static string FewRuns(int min) => $"not measured: fewer than {min} runs in a window";
    public static string TraceNoLongerCovers(DateTime oldestUtc) => $"not measured: the default trace no longer covers this window (oldest event {Utc(oldestUtc)})";
    public const string TraceDisabled = "not measured: the default trace is off on this server";
    public const string Restarted = "not comparable: SQL Server restarted between the baseline and this check";
    public const string TimedOut = "not measured: the read timed out";
    public const string ReadFailed = "not measured: the read failed";
    public const string NotInThisCheck = "not measured: this check did not read it";
    public const string SectionUnavailable = "not measured: the server did not return this section";
    public const string NoBackupBeforeBaseline = "not measured: no backup finished before the baseline";
    public const string NoBackupInWindow = "not measured: no backup finished between the change and this check";
    public const string NotRecorded = "not measured: the server did not record this value";
    public const string NoFileVisible = "not measured: the login sees no database file";
    /// <summary>The permission named when the backup history read is refused (public holds it by default).</summary>
    public const string BackupHistoryRead = "SELECT on msdb.dbo.backupset";
    public const string CaptureDidNotFinish = "the capture did not finish within 10 minutes";
    public const string NoSingleConnection = "no single saved connection names this server";
    public const string DatabaseNotFound = "not measured: the database is not on the server now";

    // ── regressions (I3) ──

    public static string RegressionHeading(string metric, CaptureKind at) => $"{metric}: Regressed at the {KindName(at)} check";
    public static string RegressionValues(string before, string after) => $"Baseline {before}; now {after}.";
    public static string StepLine(int number, string target, string summary) => $"Step {number}: {target}. Change: {summary}";
    public static string AppOwnerLine(string target, string summary) => $"Change for the application owner: {target}. Change: {summary}";
    public static string RollbackLine(string rollback) => "Rollback: " + rollback;
    public static string NotReversibleLine(string why) => "No rollback statement: " + why;
    public const string NoServerChangeLine = "SQLTriage changed nothing on the server for this step.";
    public const string OneStepWatches = "One change in this plan watches this metric, so this is the change to look at first.";
    public static string SeveralStepsWatch(int n) => $"{n} changes in this plan watch this metric. SQLTriage cannot single one out.";
    public const string NoStepWatches = "SQLTriage does not attribute this metric to any one change in this plan.";
    public const string LiveAttributionUntested =
        "Attribution for max server memory, optimize for ad hoc workloads, the backup defaults and file autogrowth is proved on composed fixes only; a real audit does not plan these yet.";

    // ── refusals (R2, R3) ──

    public const string RefuseNoPlan = "No stored plan has that id.";
    public const string RefuseNoBaseline = "This plan has no finished baseline yet. Wait for it, or take a fresh one, then mark the change applied.";
    public const string RefuseAlreadyApplied = "This plan is already marked applied. A fresh baseline now would be taken after the change.";
    public const string RefuseAppliedTwice = "This plan is already marked applied.";
    public const string ChangeTimePlaceholder = "yyyy-MM-dd HH:mm";
    public const string RefuseFuture = "The change time is in the future. Give the time the change was made.";
    public static string RefuseBeforeBaseline(DateTime baselineEndUtc) =>
        $"The change time is before the baseline finished ({Utc(baselineEndUtc)}). A change made before its own baseline cannot be measured against it.";

    // ── the Change plan card's stored-plan list and actions (R9, stage B2) ──

    public const string PlansHeading = "Stored plans for this server";
    public const string NoStoredPlans = "No stored plan for this server yet. Generate a change plan to start one.";
    public const string ColGenerated = "Generated";
    public const string ColPlan = "Plan";
    public const string ColChecks = "Checks";
    public const string ColActions = "Actions";
    public const string ActionFreshBaseline = "Take a fresh baseline";
    public const string ActionMarkApplied = "Mark applied";
    public const string ActionBeforeAfter = "Before/after report";
    public const string LabelChangeTime = "Change made at (UTC, yyyy-MM-dd HH:mm; empty = now)";
    public const string FreshBaselineDue = "A fresh baseline is due now. It runs at the next background tick and takes about two minutes.";
    public const string MarkedApplied = "Marked applied. The checks fall due 1 hour, 24 hours and 1 week after the change.";
    public const string BeforeAfterFailed = "The before/after report could not be written. The app log has the details.";
    public const string RefuseBadTime = "The change time is not in the form yyyy-MM-dd HH:mm (UTC).";
    public static string CaptureStateLine(CaptureKind k, CaptureState s) => KindName(k) + ": " + StateName(s);

    // ── section 8 of the change plan PDF, "Measured after the change" (R8 a) ──

    public static string MeasuredAt(CaptureKind k, string verdicts) => KindName(k) + ": " + verdicts;
    public static string MeasuredState(CaptureKind k, CaptureState s, string? failure) =>
        KindName(k) + ": " + StateName(s) + (failure is { } f ? " (" + f + ")" : "");
    public const string NoCheckYet = "baseline only, no check has run yet";
    public const string NothingWatched = "no measured metric watches this step";

    /// <summary>R8 a (amended): the change plan PDF is written once, when the plan is made, so its section 8 can never hold a
    /// measured value. A plan with a stored id points at its Before/after report instead.</summary>
    public static string SeeBeforeAfter(string planId) =>
        $"See the Before/after report for plan {StoredPlan.ShortOf(planId)}: it fills after each check.";

    public static string FamilyShort(MetricFamily f) => f switch
    {
        MetricFamily.QsAvgDurationMs => "query duration",
        MetricFamily.QsAvgCpuMs => "query CPU",
        MetricFamily.QsRegressedQueries => "regressed queries",
        MetricFamily.PageLifeExpectancy => "page life expectancy",
        MetricFamily.AvailableOsMemoryMb => "available OS memory",
        MetricFamily.MemoryGrantsPending => "memory grants pending",
        MetricFamily.PlanCacheMb => "plan cache size",
        MetricFamily.SingleUsePlans => "single-use plans",
        MetricFamily.SingleUsePlansMb => "single-use plans size",
        MetricFamily.AutogrowthPerHour => "autogrowth",
        MetricFamily.BackupDurationS => "backup duration",
        MetricFamily.BackupSizeMb => "backup size",
        MetricFamily.BackupCompressedMb => "compressed backup size",
        MetricFamily.BackupChecksum => "backup checksums",
        MetricFamily.DiskFreePercent => "disk free space",
        MetricFamily.XeQueryAvgDurationMs => "query time (Extended Events)",
        MetricFamily.XeQueryAvgCpuMs => "query CPU (Extended Events)",
        MetricFamily.XeSpillsPerMin => "spills",
        MetricFamily.XeRecompilesPerMin => "recompiles",
        MetricFamily.ProfiledMaxLength => "longest value",
        MetricFamily.ProfiledNullPercent => "empty values",
        _ => MetricName(f, null, null),
    };

    /// <summary>"autogrowth Regressed", or "query duration 18 Pass, 2 Regressed" when several rows share the family.</summary>
    public static string FamilyVerdicts(MetricFamily f, IReadOnlyList<Verdict> verdicts) =>
        FamilyShort(f) + " " + (verdicts.Count == 1
            ? VerdictName(verdicts[0])
            : string.Join(", ", verdicts.GroupBy(v => v).OrderBy(g => g.Key).Select(g => g.Count().ToString(Inv) + " " + VerdictName(g.Key))));
}
