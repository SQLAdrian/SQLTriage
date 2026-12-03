/* In the name of God, the Merciful, the Compassionate */
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>How the Top queries list is ranked (the @sort parameter of <see cref="CodeHotspotsSql.TopStatements"/>).</summary>
public enum TopQuerySort { Cpu = 0, Duration = 1, Reads = 2, Executions = 3 }

/// <summary>One row of <see cref="CodeHotspotsSql.TopStatements"/>: a (query_hash, database id) group with its totals and
/// ONE representative statement (the costliest), whose handles and offsets key the plan read and the deadlock join.</summary>
public sealed record TopQueryRow(
    string QueryHash, int DbId, string Database, int Statements, long Executions, double TotalCpuMs, double TotalElapsedMs,
    long Reads, long Writes, byte[] SqlHandle, byte[] PlanHandle, int StartOffset, int EndOffset, string StatementText,
    int? ObjectId)
{
    /// <summary>The representative statement's sql_handle as "0x..." (upper case), the form a deadlock frame carries.</summary>
    public string SqlHandleText => QueryContextLinks.HashText(SqlHandle);
    public double AvgCpuMs => Executions > 0 ? TotalCpuMs / Executions : 0;
}

/// <summary>A table a statement's plan touches (its Object elements), names unquoted.</summary>
public sealed record QueryTable(string? Database, string? Schema, string Table)
{
    /// <summary>"db.schema.table", the spelling a deadlock resource's <c>objectname</c> uses.</summary>
    public string Qualified => string.Join(".", new[] { Database, Schema, Table }.Where(p => !string.IsNullOrEmpty(p)));
}

/// <summary>Where a missing index came from (R4: label which).</summary>
public enum MissingIndexSource { Plan, QueryHashStats }

/// <summary>One missing index for a query, with the CREATE from the one index DDL builder or its refusal. A suggestion
/// both sources made is one entry carrying both <see cref="Sources"/>.</summary>
public sealed record QueryMissingIndex(
    IReadOnlyList<MissingIndexSource> Sources, double? ImpactPercent, string? Database, string? Schema, string? Table,
    IReadOnlyList<string> KeyColumns, IReadOnlyList<string> IncludeColumns, IndexScriptResult Script)
{
    public string Target => string.Join(".", new[] { Database, Schema, Table }.Where(p => !string.IsNullOrEmpty(p)));
}

/// <summary>One plan warning: where it was raised (statement, an operator's physical name, or a plan-probe finding
/// kind) and its text.</summary>
public sealed record QueryPlanWarning(string Where, string Text);

/// <summary>The state of the statement-level plan read (I6: a named state, never an empty list).</summary>
public enum PlanReadState { Read, NotInCache, TooLarge, Unreadable }

public enum InvolvementKind { Participant, SameTable }
public enum MatchedBy { Handle, Text, Table, QueryHash }

/// <summary>A stored deadlock that involves the query: as a participant (a process ran it) or on the same table.</summary>
public sealed record DeadlockInvolvement(string EventTime, InvolvementKind Kind, MatchedBy MatchedBy, bool Victim,
    IReadOnlyList<string> Objects);

/// <summary>A stored blocking event whose blocker or blocked input buffer holds the query's text (QC-11).</summary>
public sealed record BlockingInvolvement(DateTime CapturedUtc, bool AsBlocker, int DurationSeconds, string? WaitType);

/// <summary>A request in <c>sys.dm_exec_requests</c> right now, blocked or blocking (QC-4).</summary>
public sealed record CurrentBlockingRow(int SessionId, int BlockingSessionId, string? WaitType, long WaitMs,
    string? QueryHash, string? SqlHandle, int StartOffset, int EndOffset);

/// <summary>A current request matched to the query by query_hash.</summary>
public sealed record CurrentBlockingInvolvement(int SessionId, int BlockingSessionId, bool IsBlocked, string? WaitType, long WaitMs);

/// <summary>The stored-history state for the server over the window (I6). CouldNotRead (K7b, W7-07, lane
/// antigravity-waves-1-7-land) is NOT NothingStored: the store read failed, so nobody knows what is stored.
/// Guard: QueryContextHistoryCouldNotReadTests.</summary>
public enum HistoryState { NothingStored, Stored, CouldNotRead }

/// <summary>THE JOIN for one query (I1): everything the page shows about it, built by <see cref="QueryContextService"/>
/// and <see cref="QueryContextJoin"/> only.</summary>
public sealed class QueryJoin
{
    public required TopQueryRow Row { get; init; }
    public PlanReadState PlanState { get; init; }
    public IReadOnlyList<QueryMissingIndex> MissingIndexes { get; init; } = Array.Empty<QueryMissingIndex>();
    public IReadOnlyList<QueryPlanWarning> Warnings { get; init; } = Array.Empty<QueryPlanWarning>();
    public IReadOnlyList<QueryTable> Tables { get; init; } = Array.Empty<QueryTable>();
    public IReadOnlyList<DeadlockInvolvement> Deadlocks { get; init; } = Array.Empty<DeadlockInvolvement>();
    public IReadOnlyList<BlockingInvolvement> Blocking { get; init; } = Array.Empty<BlockingInvolvement>();
    public IReadOnlyList<CurrentBlockingInvolvement> BlockingNow { get; init; } = Array.Empty<CurrentBlockingInvolvement>();

    public int ParticipantCount => Deadlocks.Count(d => d.Kind == InvolvementKind.Participant) + Blocking.Count + BlockingNow.Count;
    public int SameTableCount => Deadlocks.Count(d => d.Kind == InvolvementKind.SameTable);
    public double? TopImpact => MissingIndexes.Select(m => m.ImpactPercent).Where(v => v.HasValue).DefaultIfEmpty(null).Max();

    public bool Touches(string qualifiedTable) =>
        Tables.Any(t => string.Equals(t.Qualified, qualifiedTable, StringComparison.OrdinalIgnoreCase));
}

/// <summary>What one page read returns: the joined rows, the shared monitoring rule's left-out reveal, and the states
/// that apply to every row.</summary>
public sealed class TopQueriesResult
{
    public IReadOnlyList<QueryJoin> Queries { get; init; } = Array.Empty<QueryJoin>();
    public CodeHotspotsService.LeftOutSummary? LeftOut { get; init; }
    public HistoryState History { get; init; }
    /// <summary>False on a server older than SQL Server 2019, where sys.dm_db_missing_index_group_stats_query does not exist.</summary>
    public bool ByHashSupported { get; init; }
    /// <summary>Why the current-blocking read failed, or null when it ran. The LIVE read only: a failed read of the
    /// stored history is <see cref="HistoryState.CouldNotRead"/> in <see cref="History"/>, never a text here (W7-07).</summary>
    public string? CurrentBlockingError { get; init; }

    /// <summary>K14 (ruling T3-R11, lane antigravity-waves-1-7-land; census CappedHistoryReadCensusTests): the cap
    /// sentence of the stored BLOCKING read when it was cut (<c>CappedRows.NoteOf</c>: the store held more rows than the
    /// read's cap, so older rows were not read), else null. The page shows it (<see cref="QueryContextRender.HistoryCapNote"/>)
    /// and words every count the cut list feeds as "at least N" (<see cref="QueryContextRender.Counts"/>).
    /// Guard: A2Tail3SiteTests.</summary>
    public string? BlockingCapNote { get; init; }

    /// <summary>The same for the stored DEADLOCK read.</summary>
    public string? DeadlockCapNote { get; init; }

    /// <summary>True when either stored-history read was cut: a query's stored blocking and deadlocks are then a floor.</summary>
    public bool HistoryCut => BlockingCapNote is not null || DeadlockCapNote is not null;
}
