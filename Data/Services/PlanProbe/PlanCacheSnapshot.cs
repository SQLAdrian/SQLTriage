/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services.PlanProbe;

/// <summary>One statement of working set A (top statements by CPU after the monitoring rule), with its parsed plan.
/// <see cref="Findings"/> is null exactly when <see cref="Gap"/> says why the plan was not read. <see cref="PlanHandle"/> and
/// <see cref="StatementStart"/> (the statement's start offset in its batch) name the cached plan the way a corpus check's
/// T-SQL names it (lane bundle-our-own-footprint-on-the-client-s-server, C2-03: the offenders column's object is the plan
/// handle); they are LAST and defaulted so every older construction still compiles.</summary>
public sealed record PlanStatement(
    string? Database,
    string? ObjectName,
    string Snippet,
    long ExecutionCount,
    long WorkerTimeUs,
    PlanFindings? Findings,
    string? Gap,
    byte[]? PlanHandle = null,
    int StatementStart = -1);

/// <summary>One distinct plan of working set B (sp_Blitz 66's set), read whole, with the cursor types it declares.
/// <see cref="Findings"/> is the whole plan's parse (null exactly when <see cref="Gap"/> is set, or in a test that builds an
/// entry by hand): plan.key-lookup and plan.missing-index read its per-statement findings (lane
/// bundle-our-own-footprint-on-the-client-s-server, 2026-11-25). LAST and defaulted so every older construction compiles.</summary>
public sealed record CursorPlanEntry(
    string? Database,
    string? ObjectName,
    long WorkerTimeUs,
    IReadOnlyList<string> CursorTypes,
    string? Gap,
    string Snippet = "",
    byte[]? PlanHandle = null,
    PlanFindings? Findings = null);

/// <summary>A scalar function's cost from <c>sys.dm_exec_function_stats</c>.</summary>
public sealed record FunctionCost(long Executions, long WorkerTimeUs)
{
    /// <summary>One more dm_exec_function_stats row (one cached plan of the function) added to the running total.</summary>
    public static FunctionCost Add(FunctionCost? prior, long executions, long workerTimeUs) =>
        prior is null ? new(executions, workerTimeUs) : new(prior.Executions + executions, prior.WorkerTimeUs + workerTimeUs);
}

/// <summary>
/// ONE read of the plan cache for one server in one audit run (invariant S1-I3), shared by every plan-probe check of
/// that run. Either <see cref="SkipReason"/> is set (the read did not happen: no VIEW SERVER STATE, a timeout) or the
/// working sets are. <see cref="LeftOut"/> is the number of statements the monitoring rule left out of the ranking
/// (S1-I4); it appears in every plan-probe message.
/// </summary>
public sealed class PlanCacheSnapshot
{
    public string? SkipReason { get; init; }

    /// <summary>Cached statements the monitoring rule (MonitoringStatementRule) left out before ranking.</summary>
    public long LeftOut { get; init; }

    /// <summary>The top statements by CPU (<see cref="PlanCacheReader.StatementTop"/>), worst first.</summary>
    public IReadOnlyList<PlanStatement> Statements { get; init; } = Array.Empty<PlanStatement>();

    /// <summary>The distinct plans of the cursor working set, worst first.</summary>
    public IReadOnlyList<CursorPlanEntry> CursorPlans { get; init; } = Array.Empty<CursorPlanEntry>();

    /// <summary>Function cost by "db.schema.name"; null when the server has no sys.dm_exec_function_stats (before 2016).</summary>
    public IReadOnlyDictionary<string, FunctionCost>? FunctionStats { get; init; }

    /// <summary>framework-m5: why the read did not happen (the plan-probe check maps it to a cannot-see state or ERROR).</summary>
    public PlanProbeSkipKind SkipKind { get; init; }

    public static PlanCacheSnapshot Skip(string reason) => new() { SkipReason = reason, SkipKind = PlanProbeSkipKind.NotPermitted };

    public static PlanCacheSnapshot Skip(string reason, PlanProbeSkipKind kind) => new() { SkipReason = reason, SkipKind = kind };
}
