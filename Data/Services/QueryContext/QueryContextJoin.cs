/* In the name of God, the Merciful, the Compassionate */
using System.Text.RegularExpressions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.PlanProbe;

namespace SQLTriage.Data.Services.QueryContext;

/// <summary>One row of sys.dm_db_missing_index_group_stats_query (SQL Server 2019+), as read; column lists still in
/// the DMV's bracketed form.</summary>
public sealed record ByHashMissingIndexRow(string QueryHash, double ImpactPercent, string? Database, string? Schema,
    string? Table, string? Equality, string? Inequality, string? Included);

/// <summary>A stored deadlock report, parsed once by <see cref="DeadlockReportParser"/> and shared by every row.</summary>
public sealed record StoredDeadlock(string EventTime, DeadlockReport Report);

/// <summary>
/// THE JOIN (lane query-centric-drilldown, I1), pure so its fixtures test it without a server. For ONE query it
/// combines: the missing indexes its own plan asked for (<see cref="ExecutionPlanParser.ReadMissingIndexes"/>, via
/// <see cref="PlanGraph.MissingIndexes"/>) and, on 2019+, the per-query-hash missing-index statistics, each with a
/// CREATE from <see cref="IndexDdl.FormatCreateIndex"/>; its plan warnings (<see cref="PlanSummary.Warnings"/>, each
/// operator's <see cref="PlanNode.Warnings"/>, and <see cref="PlanXmlParser.Parse"/>'s conversion and non-SARGable
/// findings); the tables its plan touches; and the deadlocks and blocking it took part in. No page builds any part of
/// this; a second page that wants it calls <see cref="QueryContextService"/>. Guard: QueryContextJoinTests.
///
/// <para>DEADLOCK PARTICIPANT (R5, QC-3): a process whose executionStack frame carries the query's representative
/// sql_handle and the same statement offsets ("matched by statement handle"); failing that, a process whose input
/// buffer contains the query's normalized statement text ("text match"). SAME TABLE: a resource whose objectname is a
/// table the plan touches. Limit, stated: only the costliest statement of a query_hash group is matched by handle; the
/// other statements of the group are reached by the text match only.</para>
/// </summary>
public static class QueryContextJoin
{
    /// <summary>A normalized statement shorter than this is never text-matched ("COMMIT" would match everything).</summary>
    internal const int MinTextMatchLength = 16;

    public static QueryJoin Build(
        TopQueryRow row,
        PlanReadState planState,
        string? planXml,
        IReadOnlyList<ByHashMissingIndexRow> byHash,
        IReadOnlyList<StoredDeadlock> deadlocks,
        IReadOnlyList<BlockingEvent> blocking,
        IReadOnlyList<CurrentBlockingRow> current)
    {
        var missing = new List<QueryMissingIndex>();
        var warnings = new List<QueryPlanWarning>();
        var tables = new List<QueryTable>();

        if (planState == PlanReadState.Read && !string.IsNullOrWhiteSpace(planXml))
        {
            List<PlanGraph> graphs;
            try { graphs = ExecutionPlanParser.ParseStatements(planXml); }
            catch (Exception) { graphs = new List<PlanGraph>(); planState = PlanReadState.Unreadable; }

            foreach (var g in graphs)
            {
                foreach (var mi in g.MissingIndexes)
                    AddMissing(missing, MissingIndexSource.Plan, mi.ImpactPercent, mi.Database, mi.Schema, mi.Table,
                               mi.Equality.Concat(mi.Inequality).ToList(), mi.Include);
                foreach (var w in g.Summary?.Warnings ?? new List<string>())
                    warnings.Add(new QueryPlanWarning(QueryContextText.WarningStatement, w));
                foreach (var n in g.Nodes)
                {
                    foreach (var w in n.Warnings)
                        warnings.Add(new QueryPlanWarning(n.PhysicalType, w));
                    if (string.IsNullOrEmpty(n.ObjectTable) || IsInternal(n.ObjectDb, n.ObjectTable)) continue;
                    var t = new QueryTable(n.ObjectDb, n.ObjectSchema, n.ObjectTable);
                    if (!tables.Any(x => string.Equals(x.Qualified, t.Qualified, StringComparison.OrdinalIgnoreCase)))
                        tables.Add(t);
                }
            }
            if (planState == PlanReadState.Read)
            {
                try
                {
                    var findings = PlanXmlParser.Parse(planXml);
                    foreach (var c in findings.Conversions)
                        warnings.Add(new QueryPlanWarning(QueryContextText.WarningConversion,
                            string.Format(System.Globalization.CultureInfo.InvariantCulture, QueryContextText.ConversionFormat, c.Column, c.TargetType)));
                    foreach (var f in findings.NonSargable)
                        warnings.Add(new QueryPlanWarning(QueryContextText.WarningNonSargable,
                            string.Format(System.Globalization.CultureInfo.InvariantCulture, QueryContextText.NonSargableFormat, f.Column, f.Function)));
                }
                catch (PlanParseException) { /* the ExecutionPlanParser read above already succeeded; these rows are extra */ }
            }
        }

        foreach (var h in byHash.Where(h => string.Equals(h.QueryHash, row.QueryHash, StringComparison.OrdinalIgnoreCase)))
        {
            var keys = MissingIndexColumns.Parse(h.Equality).Concat(MissingIndexColumns.Parse(h.Inequality)).ToList();
            AddMissing(missing, MissingIndexSource.QueryHashStats, h.ImpactPercent, h.Database, h.Schema, h.Table,
                       keys, MissingIndexColumns.Parse(h.Included));
        }

        return new QueryJoin
        {
            Row = row,
            PlanState = planState,
            MissingIndexes = missing,
            Warnings = warnings,
            Tables = tables,
            Deadlocks = MatchDeadlocks(row, tables, deadlocks),
            Blocking = MatchStoredBlocking(row, blocking),
            BlockingNow = MatchCurrent(row, current),
        };
    }

    // One entry per distinct suggestion; a suggestion both sources made carries both sources.
    private static void AddMissing(List<QueryMissingIndex> list, MissingIndexSource source, double? impact,
        string? db, string? schema, string? table, IReadOnlyList<string> keys, IReadOnlyList<string> includes)
    {
        var same = list.FindIndex(m =>
            string.Equals(m.Database, db, StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Schema, schema, StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Table, table, StringComparison.OrdinalIgnoreCase)
            && m.KeyColumns.SequenceEqual(keys, StringComparer.OrdinalIgnoreCase)
            && m.IncludeColumns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(includes.OrderBy(c => c, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase));
        if (same >= 0)
        {
            var m = list[same];
            if (!m.Sources.Contains(source))
                list[same] = m with { Sources = m.Sources.Append(source).ToList(), ImpactPercent = m.ImpactPercent ?? impact };
            return;
        }
        // The one index DDL builder (IndexDdl, I-0): an executable statement, or the sentence saying why none is offered.
        var script = IndexDdl.FormatCreateIndex(new IndexTarget(db, schema, table), keys, includes);
        list.Add(new QueryMissingIndex(new[] { source }, impact, db, schema, table, keys, includes, script));
    }

    private static bool IsInternal(string? db, string table) =>
        table.StartsWith('#') || string.Equals(db, "tempdb", StringComparison.OrdinalIgnoreCase)
        || table.StartsWith("Worktable", StringComparison.OrdinalIgnoreCase)
        || table.StartsWith("Workfile", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<DeadlockInvolvement> MatchDeadlocks(TopQueryRow row, IReadOnlyList<QueryTable> tables,
        IReadOnlyList<StoredDeadlock> deadlocks)
    {
        var result = new List<DeadlockInvolvement>();
        var text = Normalize(row.StatementText);
        foreach (var d in deadlocks)
        {
            var objects = d.Report.Resources.Select(r => r.QualifiedObjectName).Where(o => o is not null)
                .Select(o => o!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            DeadlockReportProcess? hit = null;
            var by = MatchedBy.Handle;
            foreach (var p in d.Report.Processes)
                if (p.Frames.Any(f => FrameMatches(f, row))) { hit = p; break; }
            if (hit is null && text.Length >= MinTextMatchLength)
            {
                hit = d.Report.Processes.FirstOrDefault(p => Normalize(p.SqlText).Contains(text, StringComparison.Ordinal));
                by = MatchedBy.Text;
            }
            if (hit is not null)
            {
                result.Add(new DeadlockInvolvement(d.EventTime, InvolvementKind.Participant, by, hit.IsVictim, objects));
                continue;
            }
            var shared = objects.Where(o => tables.Any(t => string.Equals(t.Qualified, o, StringComparison.OrdinalIgnoreCase))).ToList();
            if (shared.Count > 0)
                result.Add(new DeadlockInvolvement(d.EventTime, InvolvementKind.SameTable, MatchedBy.Table, false, shared));
        }
        return result;
    }

    /// <summary>A frame runs the row's statement: same sql_handle, same start offset, and the same end offset (or
    /// either side says "to the end", -1).</summary>
    internal static bool FrameMatches(DeadlockReportFrame f, TopQueryRow row) =>
        string.Equals(f.SqlHandle, row.SqlHandleText, StringComparison.OrdinalIgnoreCase)
        && f.StmtStart == row.StartOffset
        && (f.StmtEnd == row.EndOffset || f.StmtEnd == -1 || row.EndOffset == -1);

    internal static IReadOnlyList<BlockingInvolvement> MatchStoredBlocking(TopQueryRow row, IReadOnlyList<BlockingEvent> events)
    {
        var text = Normalize(row.StatementText);
        if (text.Length < MinTextMatchLength) return Array.Empty<BlockingInvolvement>();
        var result = new List<BlockingInvolvement>();
        foreach (var e in events)
        {
            if (Normalize(e.BlockerSqlText).Contains(text, StringComparison.Ordinal))
                result.Add(new BlockingInvolvement(e.CapturedUtc, true, e.DurationSeconds, e.WaitType));
            else if (Normalize(e.BlockedSqlText).Contains(text, StringComparison.Ordinal))
                result.Add(new BlockingInvolvement(e.CapturedUtc, false, e.DurationSeconds, e.WaitType));
        }
        return result;
    }

    internal static IReadOnlyList<CurrentBlockingInvolvement> MatchCurrent(TopQueryRow row, IReadOnlyList<CurrentBlockingRow> current)
    {
        var result = new List<CurrentBlockingInvolvement>();
        foreach (var c in current.Where(c => string.Equals(c.QueryHash, row.QueryHash, StringComparison.OrdinalIgnoreCase)))
        {
            if (c.BlockingSessionId != 0)
                result.Add(new CurrentBlockingInvolvement(c.SessionId, c.BlockingSessionId, true, c.WaitType, c.WaitMs));
            foreach (var victim in current.Where(v => v.BlockingSessionId == c.SessionId))
                result.Add(new CurrentBlockingInvolvement(c.SessionId, victim.SessionId, false, victim.WaitType, victim.WaitMs));
        }
        return result;
    }

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Upper-cased, whitespace runs collapsed, trimmed: the form both sides of a text match take.</summary>
    internal static string Normalize(string? sql) =>
        string.IsNullOrWhiteSpace(sql) ? "" : Whitespace.Replace(sql, " ").Trim().ToUpperInvariant();
}
