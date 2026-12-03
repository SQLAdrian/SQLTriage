/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using SQLTriage.Data.Services.ChangePlan;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>Before = the baseline; H1, H24, W1 = the checks at applied + 1 hour, 24 hours and 7 days (brief I1).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CaptureKind { Before, H1, H24, W1 }

/// <summary>Due -> Running (the durable claim, I6) -> Done or Failed. A failed capture goes back to Due ONCE (R7).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CaptureState { Due, Running, Done, Failed }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PlanStatus { Made, Applied, Closed }

/// <summary>Which way is worse (R5).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MetricDirection { Higher, Lower }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Verdict { Pass, Improved, Regressed, NotMeasured, NotComparable }

/// <summary>Every metric the loop compares (R5). The four Backup* families are one reading each per database and backup
/// type (<see cref="MetricReading.Object"/> = "FULL" or "LOG", stage B3): the last backup that finished in the capture's
/// backup window (<see cref="CaptureContext.BackupWindow"/>). <see cref="BackupChecksum"/> is 1 with checksums, 0 without.
/// DiskFreePercent is one reading per database and volume (Object = the volume mount point), read once at the capture end.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MetricFamily
{
    WaitMsPerSec, TempdbWaitersAvg, TempdbWaitersMax, PagelatchMsPerSec,
    QsAvgDurationMs, QsAvgCpuMs, QsRegressedQueries,
    PageLifeExpectancy, AvailableOsMemoryMb, MemoryGrantsPending, PlanCacheMb, SingleUsePlans, SingleUsePlansMb, VersionStoreMb,
    AutogrowthPerHour,
    BackupDurationS, BackupSizeMb, BackupCompressedMb, BackupChecksum, DiskFreePercent,
    // Lane change-plan-4 (R8, opt-in): the guarded Extended Events capture (SQLTriage.Data.Services.GuardedCapture). Per
    // frozen query_hash (Object = the hash, "0x..." as the Query Store rows print it), and per database for the two rates.
    XeQueryAvgDurationMs, XeQueryAvgCpuMs, XeSpillsPerMin, XeRecompilesPerMin,
    // Lane change-plan-4 stage B1b (R6, R8, H9, opt-in): opt-in data profiling (GuardedCapture.ProfilingReader). Per column
    // (Database = its database, Object = "schema.table.column"; a database-wide or capture-wide named state has Object null).
    // Each measured reading carries its method (MetricReading.Method); only a scan against a scan is judged (H9).
    ProfiledMaxLength, ProfiledNullPercent,
}

/// <summary>How a sampled average is judged (brief R2). THE ONE SWITCH: Adrian's answer to R2 is an edit of
/// <see cref="XeSampleMethod.Judging"/> only.</summary>
public enum XeSampledJudging
{
    /// <summary>R2 (a): a sampled average is judged like an exact one, subject to the rule's MinExecutions test.</summary>
    MinExecutions,
    /// <summary>R2 (b), BUILT: shown with its sampling and judged "Estimated, not compared." (the profiling precedent).</summary>
    EstimatedNotCompared,
    /// <summary>R2 (c): no sampling at all (k is always 1); the histogram still counts every run.</summary>
    HistogramCountsOnly,
}

/// <summary>Lane bundle-xe-ring-buffer-panels (M4, R2): the method of a 1-in-k sampled Extended Events average, and THE R2
/// switch. Here, beside <see cref="ProfileMethod"/>, because the report reads both and the verification namespace never
/// calls GuardedCapture (ChangeVerificationReadOnlyCensusTests, I8). The capture writes it (GuardedCapture.XeSampling).</summary>
public static class XeSampleMethod
{
    public const XeSampledJudging Judging = XeSampledJudging.EstimatedNotCompared;

    private const string MethodPrefix = "xe-sample-1-in-";

    /// <summary>The <c>MetricReading.Method</c> of a sampled average: it carries k.</summary>
    public static string MethodFor(int k) => MethodPrefix + k.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>k of a sampled reading's method, or null when the reading is not a sampled XE average.</summary>
    public static int? SampleEveryOf(string? method) =>
        method is not null && method.StartsWith(MethodPrefix, StringComparison.Ordinal)
        && int.TryParse(method.AsSpan(MethodPrefix.Length), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var k) ? k : null;
}

/// <summary>Lane change-plan-4 (R6, H9): how a profiled reading was taken. Only <see cref="Scan"/> is exact; a
/// <see cref="Statistics"/> or <see cref="Sample"/> reading is shown with its method and never judged.</summary>
public static class ProfileMethod
{
    public const string Scan = "scan";
    public const string Statistics = "statistics";
    public const string Sample = "sample";
}

/// <summary>One step of a stored plan, the fields the loop needs to name a change and its rollback (I3).
/// <see cref="Number"/> is the plan's step number; 0 = a change for the application owner (it has no number).
/// <see cref="File"/> is the logical file a growth step changes (LogGrowth, FileAutogrowth): the raw name the step's
/// CapturedValueStillCurrent pre-check carries, the same file its Fix.Target names; null for every other class.</summary>
public sealed record StoredStep(int Number, string CheckId, FixClass Class, string? Database, string Target, string Summary,
    string? Rollback, FixRollbackKind RollbackKind, string? File = null)
{
    public bool AppOwner => Number == 0;

    /// <summary>THE one way a plan step becomes a stored step (the plan and the tests both call it).</summary>
    public static StoredStep Of(int number, string checkId, ObjectFix f) => new(number, checkId, f.Class, f.Database, f.Target, f.Summary,
        f.Rollback, f.RollbackKind,
        ObjectFixComposer.GrowthClasses.Contains(f.Class)
            ? f.Preconditions.FirstOrDefault(p => p.Kind == FixPreconditionKind.CapturedValueStillCurrent && !string.IsNullOrEmpty(p.Name))?.Name
            : null);
}

/// <summary>What the store keeps of a generated plan (R1): its id and the steps the loop attributes to.</summary>
public sealed record StoredPlan(string PlanId, string Server, string RunFile, DateTime GeneratedUtc, IReadOnlyList<StoredStep> Steps)
{
    public static StoredPlan From(ChangePlanDocument doc, string planId) => new(planId, doc.Server, doc.RunFile, doc.GeneratedUtc,
        doc.Steps.Select(s => StoredStep.Of(s.Number, s.CheckId, s.Fix))
            .Concat(doc.AppOwner.Select(a => StoredStep.Of(0, a.CheckId, a.Fix)))
            .ToList());

    public string ShortId => ShortOf(PlanId);

    /// <summary>The plan id's first 8 characters: the Before/after file name and section 8's pointer both use it.</summary>
    public static string ShortOf(string planId) => planId.Length >= 8 ? planId[..8] : planId;
}

/// <summary>One measured value, or its named state (I4: <see cref="Value"/> null exactly when <see cref="State"/> is set).
/// <see cref="Executions"/> is set for Query Store rows; <see cref="IsLogFile"/> for autogrowth rows (EventClass 93 = log,
/// 92 = data), so a LogGrowth step is named only for its database's LOG file (F1).
/// <para>Lane change-plan-4 (B1b): <see cref="Method"/> is set on a measured profiled reading (<see cref="ProfileMethod"/>), and
/// <see cref="Bytes"/> when the column is varbinary (its length is in bytes, not characters). Older rows deserialize with both null.</para></summary>
public sealed record MetricReading(MetricFamily Family, string? Database, string? Object, double? Value, string? State, double? Executions = null,
    bool? IsLogFile = null, string? Method = null, bool? Bytes = null)
{
    public string Key => Family + "|" + (Database ?? "") + "|" + (Object ?? "");

    public static MetricReading Of(MetricFamily f, double v, string? db = null, string? obj = null, double? execs = null, bool? isLog = null) =>
        new(f, db, obj, v, null, execs, isLog);
    public static MetricReading Missing(MetricFamily f, string state, string? db = null, string? obj = null) => new(f, db, obj, null, state);
    /// <summary>A measured profiled reading: its value, its method and whether the length is in bytes.</summary>
    public static MetricReading Profiled(MetricFamily f, double v, string db, string obj, string method, bool bytes) =>
        new(f, db, obj, v, null, Method: method, Bytes: bytes ? true : null);
}

/// <summary>Lane change-plan-4 (M6, H9): a column the Before capture chose to profile, with the method it was read by
/// (null = not read in the Before capture). Every check re-measures exactly these. <see cref="Binary"/> = varbinary.</summary>
public sealed record FrozenColumn(string Database, string Schema, string Table, string Column, string? Method, bool Binary = false)
{
    /// <summary>The reading's Object: "schema.table.column".</summary>
    public string Object => Schema + "." + Table + "." + Column;
}

/// <summary>A statement frozen at the Before capture (R5, C8): its database and query_hash.</summary>
public sealed record FrozenQuery(string Database, int DbId, string QueryHash);

/// <summary>What one capture measured. The Before capture also freezes the wait types and the queries every later check
/// reads, so a check compares the same things.</summary>
public sealed class CaptureMetrics
{
    public List<MetricReading> Readings { get; init; } = new();
    public List<string> FrozenWaitTypes { get; init; } = new();
    public List<FrozenQuery> FrozenQueries { get; init; } = new();
    /// <summary>Lane change-plan-4 (M6, H10): the statements the Extended Events capture follows, frozen at the Before capture
    /// from sys.dm_exec_query_stats (top 10 by elapsed time in the plan's databases). Its OWN list: <see cref="FrozenQueries"/>
    /// is Query Store's, and the report reads that one per database as Query Store rows.</summary>
    public List<FrozenQuery> FrozenXeQueries { get; init; } = new();
    /// <summary>Lane change-plan-4 (M6): the columns data profiling follows, frozen at the Before capture (at most 20, largest
    /// tables first, in the plan's databases) with the method each was read by.</summary>
    public List<FrozenColumn> FrozenColumns { get; init; } = new();
    /// <summary>The server-time window Query Store was read over (Before: the 24 h before it; a check: applied to its end).</summary>
    public DateTime? QueryStoreFromServerUtc { get; init; }
    public DateTime? QueryStoreToServerUtc { get; init; }
    /// <summary>The server-time window event counts (autogrowth) were taken over: this capture's own sampling window (R12).</summary>
    public DateTime? EventFromServerUtc { get; init; }
    public DateTime? EventToServerUtc { get; init; }
    /// <summary>The server-time window backups were read over (stage B3): Before = no start, up to its own start; a check =
    /// from the change to its end. Null From = no lower bound.</summary>
    public DateTime? BackupFromServerUtc { get; init; }
    public DateTime? BackupToServerUtc { get; init; }
    /// <summary>The server time the disk headroom read ran (once, at the capture end).</summary>
    public DateTime? DiskReadServerUtc { get; set; }
    /// <summary>How many data and log files the disk headroom read left out because they, or their database, were not
    /// ONLINE (gate A3, finding F4; ruling A3-2-R4): <see cref="DiskRead.NotOnlineFiles"/>, kept by DiskHeadroomMetric.
    /// The Before/after report says it (ChangeVerificationReport.DiskNotes). 0 = none; a capture stored before this
    /// property existed reads 0. Test: A3FixSqlTests.</summary>
    public int DiskNotOnlineFiles { get; set; }
}

/// <summary>A stored plan row (R1, table change_plans).</summary>
public sealed record PlanRow(StoredPlan Plan, PlanStatus Status, DateTime? AppliedUtc, DateTime? AppliedServerUtc,
    DateTime? AppliedMarkedUtc, string? AppliedBy);

/// <summary>A stored capture row (R1, table plan_captures). Times: *Utc = app clock; Server* = the server's SYSUTCDATETIME().</summary>
public sealed record CaptureRow(long Id, string PlanId, CaptureKind Kind, DateTime DueUtc, DateTime? StartedUtc, DateTime? RanUtc,
    DateTime? AppUtcStart, DateTime? ServerUtcStart, DateTime? ServerUtcEnd, DateTime? SqlServerStartTime, CaptureState State,
    int Attempts, string? Failure, CaptureMetrics? Metrics);
