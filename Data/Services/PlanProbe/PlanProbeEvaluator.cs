/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace SQLTriage.Data.Services.PlanProbe;

public enum PlanProbeOutcomeKind { Offenders, Clean, Skip }

/// <summary>Why a plan-probe outcome is a Skip (lane framework-m5, H2): the check maps each to its own state
/// (NothingRead -> NothingReturned, NotPermitted / NotReachable -> the same cannot-see state, Timeout -> ERROR,
/// UnknownKey -> NotRun). <see cref="None"/> on an Offenders or Clean outcome.</summary>
public enum PlanProbeSkipKind { None, NothingRead, NotPermitted, NotReachable, Timeout, UnknownKey }

/// <summary>What one plan-probe check found. <see cref="Message"/> is the one-line result (at most
/// <see cref="PlanProbeEvaluator.MaxMessageChars"/>); <see cref="Detail"/> is the fuller per-offender text for the log.</summary>
public sealed record PlanProbeOutcome(PlanProbeOutcomeKind Kind, int Count, string Message, IReadOnlyList<string> Detail)
{
    /// <summary>The named objects as structured subjects, worst (CPU) first, for the fix composer (lane
    /// sqltriage-fix-text-for-named-objects, I-1). The implicit-conversion and missing-index classes fill it (the second since
    /// lane bundle-our-own-footprint-on-the-client-s-server, C2-03: an app-only addition, never in the offenders column).</summary>
    public IReadOnlyList<SQLTriage.Data.Services.FixText.FixSubject> Subjects { get; init; } = Array.Empty<SQLTriage.Data.Services.FixText.FixSubject>();

    /// <summary>framework-m5: why a Skip is a Skip (see <see cref="PlanProbeSkipKind"/>).</summary>
    public PlanProbeSkipKind SkipKind { get; init; }

    /// <summary>framework-m5: how many statements/plans were actually read (the clean outcome's proof).</summary>
    public int PlansRead { get; init; }

    /// <summary>framework-m5: how many candidates could NOT be read. A Clean outcome with gaps is PartialCoverage.</summary>
    public int Gaps { get; init; }

    /// <summary>The offenders column (contract v1, <c>&lt;offenders total=".."&gt;&lt;o .../&gt;</c>) in the SAME shape the
    /// check's T-SQL fallback returns, for a check converted from T-SQL (lane bundle-our-own-footprint-on-the-client-s-server,
    /// C2-03). The check reads it through FindingRows, the one reader of that column. Set by plan.warnings, plan.key-lookup and
    /// plan.missing-index; null for the four older keys, whose results do not change (shape row T3-15).</summary>
    public string? OffendersXml { get; init; }
}

/// <summary>
/// Turns the shared <see cref="PlanCacheSnapshot"/> into one check's result for a pinned <see cref="PlanProbeKeys"/> key
/// (lane plan-warnings-per-query, 2026-10-14). Every message: one line, at most 500 characters (one readable line; the
/// history store keeps it whole since lane bundle-governance-history-honesty), offenders separated by "; ", worst (CPU) first, "+N more", and it ALWAYS ends with the
/// monitoring rule's left-out count and any coverage gap (invariants S1-I4, S1-I5). Each offender names the object and the
/// query: database, object or "ad hoc", and a statement snippet of at most 60 characters. Guard: PlanProbeEvaluatorTests.
/// </summary>
public static class PlanProbeEvaluator
{
    public const int MaxMessageChars = 500;
    public const int SnippetMaxChars = 60;

    private sealed record Offender(long WorkerTimeUs, string Text);

    public static PlanProbeOutcome Evaluate(string probeKey, PlanCacheSnapshot snap) =>
        Evaluate(probeKey, snap, SQLTriage.Data.Services.FixText.OffenderContract.MaxOffenders);

    /// <summary>
    /// The same outcome with EVERY offenders row in <see cref="PlanProbeOutcome.OffendersXml"/>, not only the first
    /// <see cref="SQLTriage.Data.Services.FixText.OffenderContract.MaxOffenders"/>: for PlanProbeLiveParityTests, which
    /// compares the app's whole row set with the T-SQL fallback's (C2-03 step 4) and must name the plan behind any difference.
    /// Never used to build a result.
    /// </summary>
    internal static PlanProbeOutcome EvaluateAllRows(string probeKey, PlanCacheSnapshot snap) => Evaluate(probeKey, snap, int.MaxValue);

    private static PlanProbeOutcome Evaluate(string probeKey, PlanCacheSnapshot snap, int rowCap)
    {
        if (snap.SkipReason != null)
            return new PlanProbeOutcome(PlanProbeOutcomeKind.Skip, 0, snap.SkipReason, Array.Empty<string>())
                { SkipKind = snap.SkipKind == PlanProbeSkipKind.None ? PlanProbeSkipKind.NotPermitted : snap.SkipKind };

        var key = probeKey.Trim().ToLowerInvariant();
        return key switch
        {
            PlanProbeKeys.ImplicitConversion => StatementClass(snap, "implicit conversion that costs an index seek",
                s => s.Findings!.Conversions.Select(c => $"{c.Column} converted to {c.TargetType}"))
                with { Subjects = ConversionSubjects(snap) },
            PlanProbeKeys.NonSargable => StatementClass(snap, "non-SARGable predicate",
                s => s.Findings!.NonSargable.Select(n => $"{n.Function} over {n.Column}")),
            PlanProbeKeys.ScalarUdf => ScalarUdf(snap),
            PlanProbeKeys.Cursor => Cursor(snap),
            PlanProbeKeys.Warnings => PlanWarnings(snap, rowCap),
            PlanProbeKeys.KeyLookup => KeyLookup(snap, rowCap),
            PlanProbeKeys.MissingIndex => MissingIndex(snap, rowCap),
            _ => new PlanProbeOutcome(PlanProbeOutcomeKind.Skip, 0,
                     $"this SQLTriage version does not know plan-probe key '{probeKey}'", Array.Empty<string>())
                     { SkipKind = PlanProbeSkipKind.UnknownKey },
        };
    }

    // ───────── classes ─────────

    private static PlanProbeOutcome StatementClass(PlanCacheSnapshot snap, string what,
                                                   Func<PlanStatement, IEnumerable<string>> objectsOf)
    {
        var read = snap.Statements.Where(s => s.Findings != null).ToList();
        var gaps = snap.Statements.Where(s => s.Findings == null).Select(s => s.Gap).ToList();
        if (read.Count == 0) return NothingRead(snap, gaps, "statement");

        var offenders = new List<Offender>();
        var system = 0;
        foreach (var s in read)
            foreach (var obj in objectsOf(s).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (IsSystemObject(s.Database, s.ObjectName)) { system++; continue; }
                offenders.Add(new Offender(s.WorkerTimeUs, $"{obj} in {QueryOf(s.Database, s.ObjectName, s.Snippet)}"));
            }

        var scope = $"the top {read.Count} cached statement(s) by CPU";
        return Build(offenders, what, scope, SystemTail(system) + Tail(snap.LeftOut, gaps, "statement"),
            clean: $"No {what} in {scope}.") with { PlansRead = read.Count, Gaps = gaps.Count };
    }

    /// <summary>
    /// The implicit conversions as <see cref="SQLTriage.Data.Services.FixText.ImplicitConversionSubject"/>, worst (CPU)
    /// first, the same statements and the same system-object rule as the message. A conversion whose plan leaves out the
    /// database, schema or table is not a subject (the composer could not name it); the message still lists it. The
    /// column's declared type is not read (no extra query): the fix says to use the column's own type.
    /// </summary>
    internal static IReadOnlyList<SQLTriage.Data.Services.FixText.FixSubject> ConversionSubjects(PlanCacheSnapshot snap)
    {
        if (snap.SkipReason != null) return Array.Empty<SQLTriage.Data.Services.FixText.FixSubject>();
        var list = new List<(long Cpu, SQLTriage.Data.Services.FixText.FixSubject Subject)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in snap.Statements.Where(s => s.Findings != null))
        {
            if (IsSystemObject(s.Database, s.ObjectName)) continue;
            foreach (var c in s.Findings!.Conversions)
            {
                if (c.Database is null || c.Schema is null || c.Table is null || c.ColumnName is null) continue;
                var query = QueryOf(s.Database, s.ObjectName, s.Snippet);
                if (!seen.Add(c.Column + "\u001F" + query)) continue;
                list.Add((s.WorkerTimeUs, new SQLTriage.Data.Services.FixText.ImplicitConversionSubject(
                    c.Database, c.Schema, c.Table, c.ColumnName, c.TargetType, null, query)));
            }
        }
        return list.OrderByDescending(x => x.Cpu).Select(x => x.Subject).ToList();
    }

    private static PlanProbeOutcome ScalarUdf(PlanCacheSnapshot snap)
    {
        var read = snap.Statements.Where(s => s.Findings != null).ToList();
        var gaps = snap.Statements.Where(s => s.Findings == null).Select(s => s.Gap).ToList();
        if (read.Count == 0) return NothingRead(snap, gaps, "statement");

        // One offender per function: the costliest statement that calls it names the query.
        var byFunction = new Dictionary<string, PlanStatement>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in read.OrderByDescending(s => s.WorkerTimeUs))
            foreach (var f in s.Findings!.Functions)
                byFunction.TryAdd(f, s);

        var offenders = new List<Offender>();
        foreach (var (fn, s) in byFunction)
        {
            string cost;
            long order = s.WorkerTimeUs;
            if (snap.FunctionStats is null) cost = "cost not read";
            else if (snap.FunctionStats.TryGetValue(fn, out var fc))
            {
                cost = $"{fc.Executions.ToString("N0", CultureInfo.InvariantCulture)} executions, " +
                       $"{(fc.WorkerTimeUs / 1000).ToString("N0", CultureInfo.InvariantCulture)} ms CPU";
                order = fc.WorkerTimeUs;
            }
            else cost = "no cost row";
            offenders.Add(new Offender(order, $"{fn} ({cost}) in {QueryOf(s.Database, s.ObjectName, s.Snippet)}"));
        }

        var scope = $"the top {read.Count} cached statement(s) by CPU";
        var tail = (snap.FunctionStats is null ? " Function cost not read: sys.dm_exec_function_stats needs SQL Server 2016." : "")
                   + Tail(snap.LeftOut, gaps, "statement");
        return Build(offenders, "scalar user-defined function", scope, tail,
            clean: $"No scalar user-defined function in {scope}.") with { PlansRead = read.Count, Gaps = gaps.Count };
    }

    private static PlanProbeOutcome Cursor(PlanCacheSnapshot snap)
    {
        var read = snap.CursorPlans.Where(c => c.Gap == null).ToList();
        var gaps = snap.CursorPlans.Where(c => c.Gap != null).Select(c => c.Gap).ToList();
        if (read.Count == 0) return NothingRead(snap, gaps, "plan");

        var withCursor = read.Where(c => c.CursorTypes.Count > 0).ToList();
        var system = withCursor.Count(c => IsSystemObject(c.Database, c.ObjectName));
        var offenders = withCursor.Where(c => !IsSystemObject(c.Database, c.ObjectName))
            .Select(c => new Offender(c.WorkerTimeUs,
                $"{string.Join("/", c.CursorTypes)} cursor in {QueryOf(c.Database, c.ObjectName, c.Snippet)}"))
            .ToList();

        var scope = $"the {read.Count} costliest cached plan(s)";
        return Build(offenders, "cursor", scope, SystemTail(system) + Tail(snap.LeftOut, gaps, "plan"),
            clean: $"No cursor in {scope}.") with { PlansRead = read.Count, Gaps = gaps.Count };
    }

    /// <summary>One cached plan that carries a plan warning, with the T-SQL's measure (its costliest statement's CPU).</summary>
    private sealed record WarnedPlan(string Key, string? HandleHex, long CpuUs, string Text, string Reason);

    /// <summary>
    /// plan.warnings (SQLT-CUSTOM-PLAN-WARNINGS; lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25). A CACHED
    /// PLAN counts once when a statement of working set A in it carries a NoJoinPredicate (accidental cross join) or a
    /// ColumnsWithNoStatistics warning: the check's T-SQL counts plans, one per plan_handle (shape row T3-14: a statement in
    /// two lists, or two statements of one plan, count once). The plan's measure is the CPU of its costliest set-A statement
    /// (the T-SQL's MAX(total_worker_time) per plan). The offenders column is the T-SQL's own shape (C2-03: kind query-plan,
    /// object = the plan handle as 0x hex, measure ms CPU, worst first, then the handle), built by
    /// <see cref="WarningsOffendersXml"/>. Population (recorded in the check's comment, not a defect): set A is the top
    /// <see cref="PlanCacheReader.StatementTop"/> STATEMENTS by CPU after the monitoring rule, with SQL Server's own objects
    /// left out and counted, as every plan-probe class; the T-SQL reads the top 50 PLANS with neither rule. Guard:
    /// PlanProbeEvaluatorTests.
    /// </summary>
    private static PlanProbeOutcome PlanWarnings(PlanCacheSnapshot snap, int rowCap)
    {
        var read = snap.Statements.Where(s => s.Findings != null).ToList();
        var gaps = snap.Statements.Where(s => s.Findings == null).Select(s => s.Gap).ToList();
        if (read.Count == 0) return NothingRead(snap, gaps, "statement");

        // The plan's CPU: its costliest statement in set A, read or not (the T-SQL's MAX over the plan's statements).
        var cpuByPlan = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < snap.Statements.Count; i++)
        {
            var s = snap.Statements[i];
            var key = PlanKey(s, i);
            cpuByPlan[key] = cpuByPlan.TryGetValue(key, out var prior) ? Math.Max(prior, s.WorkerTimeUs) : s.WorkerTimeUs;
        }

        var plans = new List<WarnedPlan>();
        var system = 0;
        var warned = snap.Statements.Select((s, i) => (S: s, Key: PlanKey(s, i)))
            .Where(x => x.S.Findings != null && x.S.Findings.Warnings.Any).ToList();
        foreach (var g in warned.GroupBy(x => x.Key, StringComparer.Ordinal))
        {
            var client = g.Where(x => !IsSystemObject(x.S.Database, x.S.ObjectName)).Select(x => x.S).ToList();
            if (client.Count == 0) { system++; continue; }
            var noJoin = client.Any(s => s.Findings!.Warnings.NoJoinPredicate);
            var noStats = client.Any(s => s.Findings!.Warnings.ColumnsWithNoStatistics);
            var columns = client.SelectMany(s => s.Findings!.Warnings.NoStatisticsColumns).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var kinds = new List<string>();
            if (noJoin) kinds.Add("NoJoinPredicate (accidental cross join)");
            if (noStats) kinds.Add(columns.Count == 0 ? "ColumnsWithNoStatistics" : $"ColumnsWithNoStatistics ({string.Join(", ", columns)})");
            var worst = client.OrderByDescending(s => s.WorkerTimeUs).First();
            var handle = worst.PlanHandle is { Length: > 0 } h ? "0x" + System.Convert.ToHexString(h) : null;
            var reason = noJoin && noStats ? "a statement of this plan, among the top cached statements by CPU, carries NoJoinPredicate and ColumnsWithNoStatistics warnings"
                : noJoin ? "a statement of this plan, among the top cached statements by CPU, carries a NoJoinPredicate (accidental cross join) warning"
                : "a statement of this plan, among the top cached statements by CPU, carries a ColumnsWithNoStatistics warning";
            plans.Add(new WarnedPlan(g.Key, handle, cpuByPlan[g.Key],
                $"{string.Join(" and ", kinds)} in {QueryOf(worst.Database, worst.ObjectName, worst.Snippet)}", reason));
        }

        // Worst first, then the plan handle: the T-SQL's ORDER BY cpu_us DESC, plan_handle (same-length uppercase hex orders
        // as the bytes do). Build keeps this order for equal CPU (a stable sort).
        var ordered = plans.OrderByDescending(p => p.CpuUs).ThenBy(p => p.HandleHex ?? p.Key, StringComparer.Ordinal).ToList();
        var offenders = ordered.Select(p => new Offender(p.CpuUs, p.Text)).ToList();
        const string what = "cached plan(s) with a NoJoinPredicate or ColumnsWithNoStatistics warning";
        var scope = $"the top {read.Count} cached statement(s) by CPU";
        var outcome = Build(offenders, what, scope, SystemTail(system) + Tail(snap.LeftOut, gaps, "statement"),
            clean: $"No NoJoinPredicate or ColumnsWithNoStatistics plan warning in {scope}.") with { PlansRead = read.Count, Gaps = gaps.Count };
        return ordered.Count == 0 ? outcome : outcome with { OffendersXml = WarningsOffendersXml(ordered, rowCap) };
    }

    /// <summary>The plan a statement belongs to: its handle as hex, or (no handle: a test row) the statement itself.</summary>
    private static string PlanKey(PlanStatement s, int index) =>
        s.PlanHandle is { Length: > 0 } h ? "0x" + System.Convert.ToHexString(h) : "#" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The offenders column of SQLT-CUSTOM-PLAN-WARNINGS as its T-SQL builds it (contract v1, corpus-v2/finding-contract.json;
    /// C2-03): <c>&lt;offenders total="N"&gt;</c>, then at most <see cref="SQLTriage.Data.Services.FixText.OffenderContract.MaxOffenders"/>
    /// rows <c>&lt;o db="" schema="" object="0x&lt;UPPER HEX&gt;" kind="query-plan" measure="&lt;ms&gt;" unit="ms CPU" reason=".."/&gt;</c>.
    /// total = every warned plan. A plan with no handle is counted and has no row (the T-SQL's WHERE plan_handle IS NOT NULL).
    /// The reason is this evaluator's own sentence (showplan carries no statement offset); parity is judged on total and the
    /// (object, kind, measure) rows, never the reason.
    /// </summary>
    private static string WarningsOffendersXml(IReadOnlyList<WarnedPlan> ordered, int rowCap) =>
        PlanRowsXml(ordered.Count, ordered.Select(p => new PlanRow(p.HandleHex, (p.CpuUs / 1000).ToString(CultureInfo.InvariantCulture), p.Reason)),
            "ms CPU", rowCap);

    /// <summary>One row of a converted check's offenders column: a plan (its handle as 0x hex; null = no handle, no row), the
    /// measure and the evaluator's own reason sentence.</summary>
    private sealed record PlanRow(string? Object, string Measure, string Reason);

    /// <summary>
    /// The offenders column (contract v1, corpus-v2/finding-contract.json) in the shape the three converted checks' T-SQL
    /// builds it (C2-03): <c>&lt;offenders total="N"&gt;</c>, then at most <paramref name="rowCap"/> rows in the order given,
    /// each <c>&lt;o db="" schema="" object="0x&lt;UPPER HEX&gt;" kind="query-plan" measure=".." [unit=".."] reason=".."/&gt;</c>.
    /// A row with no plan handle is counted in total and has no <c>o</c> (the T-SQL's WHERE plan_handle IS NOT NULL).
    /// </summary>
    private static string PlanRowsXml(int total, IEnumerable<PlanRow> rows, string? unit, int rowCap)
    {
        var root = new XElement("offenders", new XAttribute("total", total.ToString(CultureInfo.InvariantCulture)));
        foreach (var r in rows.Where(r => r.Object != null).Take(rowCap))
        {
            var o = new XElement("o",
                new XAttribute("db", ""), new XAttribute("schema", ""), new XAttribute("object", r.Object!),
                new XAttribute("kind", "query-plan"), new XAttribute("measure", r.Measure));
            if (unit != null) o.Add(new XAttribute("unit", unit));
            o.Add(new XAttribute("reason", r.Reason));
            root.Add(o);
        }
        return root.ToString(SaveOptions.DisableFormatting);
    }

    // ───────── plan.key-lookup and plan.missing-index (working set B, per statement) ─────────

    /// <summary>One statement of a set-B plan that carries the class's signal: one row of the T-SQL's count.</summary>
    private sealed record StatementHit(CursorPlanEntry Plan, string? HandleHex, StatementPlanFindings Statement);

    /// <summary>
    /// Working set B as the two classes read it: the plans that were read, ONE per plan handle (shape row T3-14: a plan in
    /// several of the four TOP lists is one plan; the reader already groups by handle, this holds it for any snapshot), and
    /// the gaps.
    /// </summary>
    private static (List<CursorPlanEntry> Read, List<string?> Gaps) SetB(PlanCacheSnapshot snap)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var read = new List<CursorPlanEntry>();
        foreach (var c in snap.CursorPlans.Where(c => c.Gap == null))
        {
            if (c.PlanHandle is { Length: > 0 } h && !seen.Add(System.Convert.ToHexString(h))) continue;
            read.Add(c);
        }
        return (read, snap.CursorPlans.Where(c => c.Gap != null).Select(c => c.Gap).ToList());
    }

    /// <summary>Every statement of every read plan that <paramref name="isHit"/> accepts; a plan that is SQL Server's own object
    /// (master/msdb/model) is left out and its statements counted, as every plan-probe class does (gate row D9).</summary>
    private static (List<StatementHit> Hits, int System) HitsOf(IEnumerable<CursorPlanEntry> read, Func<StatementPlanFindings, bool> isHit)
    {
        var hits = new List<StatementHit>();
        var system = 0;
        foreach (var p in read)
        {
            var statements = (p.Findings?.StatementPlans ?? Array.Empty<StatementPlanFindings>()).Where(isHit).ToList();
            if (statements.Count == 0) continue;
            if (IsSystemObject(p.Database, p.ObjectName)) { system += statements.Count; continue; }
            var hex = p.PlanHandle is { Length: > 0 } h ? "0x" + System.Convert.ToHexString(h) : null;
            hits.AddRange(statements.Select(s => new StatementHit(p, hex, s)));
        }
        return (hits, system);
    }

    private static string Dotted3(string? database, string? schema, string? table)
    {
        var parts = new[] { database, schema, table }.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return parts.Count == 0 ? "an unnamed object" : string.Join(".", parts);
    }

    private static string QueryOfHit(StatementHit h) =>
        QueryOf(h.Plan.Database, h.Plan.ObjectName, h.Statement.StatementText ?? h.Plan.Snippet);

    /// <summary>
    /// plan.key-lookup (SQLT-BLITZ-KEY-RID-LOOKUP-IN-CACHED-PLAN; lane bundle-our-own-footprint-on-the-client-s-server,
    /// 2026-11-25). Working set B (sp_Blitz 66's four TOP lists, the T-SQL's set), each plan read WHOLE: every statement of
    /// it with a RID or key lookup counts once, as the T-SQL counts one row per (plan, statement) (T3-11, T3-12). The
    /// offenders column is the T-SQL's (C2-03): object = the plan handle, kind query-plan, measure 1, no unit, ordered by
    /// handle then statement order, total = the count. Population differences, recorded in the check's comment and not
    /// failed: the T-SQL reads only the statements in its TOP lists and the app the whole plan (T3-16); the app leaves out a
    /// batch with a monitoring statement (T3-13) and SQL Server's own objects (D9); the app ranks its four TOP lists AFTER
    /// leaving monitoring statements out, so it can name a plan none of whose statements is in the T-SQL's TOP (20) lists
    /// (POP-B, brief row T3-18); a plan still cached for which SQL Server returns no whole-batch plan is a counted gap the app
    /// does not read, while the T-SQL reads its statement plans (brief rows W1, W2: recorded, not built; PROVED 2026-11-25 on
    /// 13 of 341 plans NEW2022, 4 of 50 OLD2017). The same population rules hold for plan.missing-index and plan.cursor (one
    /// working set B). Guard: PlanProbeEvaluatorTests.
    /// </summary>
    private static PlanProbeOutcome KeyLookup(PlanCacheSnapshot snap, int rowCap)
    {
        var (read, gaps) = SetB(snap);
        if (read.Count == 0) return NothingRead(snap, gaps, "plan");

        var (hits, system) = HitsOf(read, s => s.Lookups.Count > 0);
        var offenders = hits.Select(h => new Offender(h.Plan.WorkerTimeUs,
            string.Join(", ", h.Statement.Lookups.Select(l => $"{l.Operator} on {Dotted3(l.Database, l.Schema, l.Table)}")
                .Distinct(StringComparer.OrdinalIgnoreCase)) + " in " + QueryOfHit(h))).ToList();

        var scope = $"the {read.Count} costliest cached plan(s)";
        var outcome = Build(offenders, "statement(s) with a RID or key lookup", scope, SystemTail(system) + Tail(snap.LeftOut, gaps, "plan"),
            clean: $"No RID or key lookup in {scope}.") with { PlansRead = read.Count, Gaps = gaps.Count };
        if (hits.Count == 0) return outcome;

        var rows = hits.OrderBy(h => h.HandleHex ?? "", StringComparer.Ordinal).ThenBy(h => h.Statement.Ordinal)
            .Select(h => new PlanRow(h.HandleHex, "1",
                "a statement of this cached plan, one of the top resource users, does a "
                + string.Join(" and ", h.Statement.Lookups.Select(l => l.Operator).Distinct(StringComparer.OrdinalIgnoreCase))));
        return outcome with { OffendersXml = PlanRowsXml(hits.Count, rows, unit: null, rowCap) };
    }

    /// <summary>
    /// plan.missing-index (SQLT-BLITZ-MISSING-INDEX-IN-CACHED-PLAN; lane bundle-our-own-footprint-on-the-client-s-server,
    /// 2026-11-25). Working set B, each plan read whole: every statement with at least one MissingIndexGroup counts once; its
    /// measure is its group count (the T-SQL counts each <c>&lt;MissingIndexGroup </c> element of the statement's plan). The
    /// offenders column is the T-SQL's (C2-03): object = the plan handle, kind query-plan, measure = groups, unit
    /// "missing-index groups", ordered by groups (most first), then handle, then statement order. The suggested indexes go
    /// to <see cref="PlanProbeOutcome.Subjects"/> as <see cref="SQLTriage.Data.Services.FixText.MissingIndexSubject"/> (an
    /// APP-ONLY addition, gated at the fix composer as ImplicitConversion's are; never in the offenders column). Population
    /// differences as plan.key-lookup's (T3-13, T3-16, D9, POP-B, and W1/W2: a cached plan with no whole-batch plan is a
    /// counted gap here, read by the T-SQL through its statement plans). Guard: PlanProbeEvaluatorTests.
    /// </summary>
    private static PlanProbeOutcome MissingIndex(PlanCacheSnapshot snap, int rowCap)
    {
        var (read, gaps) = SetB(snap);
        if (read.Count == 0) return NothingRead(snap, gaps, "plan");

        var (hits, system) = HitsOf(read, s => s.MissingIndexGroups.Count > 0);
        var offenders = hits.Select(h => new Offender(h.Plan.WorkerTimeUs,
            $"{h.Statement.MissingIndexGroups.Count} missing-index group(s) on "
            + string.Join(", ", h.Statement.MissingIndexGroups.Select(g => Dotted3(g.Database, g.Schema, g.Table)).Distinct(StringComparer.OrdinalIgnoreCase))
            + " in " + QueryOfHit(h))).ToList();

        var scope = $"the {read.Count} costliest cached plan(s)";
        var outcome = Build(offenders, "statement(s) with a missing-index recommendation", scope,
            SystemTail(system) + Tail(snap.LeftOut, gaps, "plan"),
            clean: $"No missing-index recommendation in {scope}.") with { PlansRead = read.Count, Gaps = gaps.Count };
        if (hits.Count == 0) return outcome;

        var rows = hits.OrderByDescending(h => h.Statement.MissingIndexGroups.Count)
            .ThenBy(h => h.HandleHex ?? "", StringComparer.Ordinal).ThenBy(h => h.Statement.Ordinal)
            .Select(h => new PlanRow(h.HandleHex, h.Statement.MissingIndexGroups.Count.ToString(CultureInfo.InvariantCulture),
                $"a statement of this cached plan, one of the top resource users, carries {h.Statement.MissingIndexGroups.Count} missing-index group(s)"));
        return outcome with
        {
            OffendersXml = PlanRowsXml(hits.Count, rows, "missing-index groups", rowCap),
            Subjects = MissingIndexSubjects(hits),
        };
    }

    /// <summary>
    /// Each missing-index group as a <see cref="SQLTriage.Data.Services.FixText.MissingIndexSubject"/> (C2-03): identity =
    /// the group's MissingIndex Database/Schema/Table (brackets removed by the parser); columns in plan order; Impact =
    /// <c>MissingIndexGroup/@Impact</c>; Seeks null (a plan carries none). Worst (plan CPU) first, then statement order. A
    /// group whose plan leaves out a name part, or with no key column (INCLUDE only: the composer could build no index), is
    /// not a subject; the message still counts it. The same index suggested twice is one subject.
    /// </summary>
    private static IReadOnlyList<SQLTriage.Data.Services.FixText.FixSubject> MissingIndexSubjects(IEnumerable<StatementHit> hits)
    {
        var list = new List<SQLTriage.Data.Services.FixText.FixSubject>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hits.OrderByDescending(h => h.Plan.WorkerTimeUs).ThenBy(h => h.HandleHex ?? "", StringComparer.Ordinal).ThenBy(h => h.Statement.Ordinal))
            foreach (var g in h.Statement.MissingIndexGroups)
            {
                if (g.Database is null || g.Schema is null || g.Table is null) continue;
                if (!g.Columns.Any(c => c.Usage != SQLTriage.Data.Services.FixText.IndexColumnUsage.Include)) continue;
                var key = string.Join("\u001F", new[] { g.Database, g.Schema, g.Table }.Concat(g.Columns.Select(c => c.Usage + ":" + c.Name)));
                if (!seen.Add(key)) continue;
                list.Add(new SQLTriage.Data.Services.FixText.MissingIndexSubject(g.Database, g.Schema, g.Table, g.Columns, g.Impact, null));
            }
        return list;
    }

    // ───────── message ─────────

    /// <summary>Nothing was read: every candidate was a gap, or there was no candidate at all (a freshly started server whose
    /// cache holds only monitoring statements). Either way it is a SKIP that says so, never a clean PASS (I-5; gate
    /// 2026-10-14, finding 5). Guard: PlanProbeEvaluatorTests.</summary>
    private static PlanProbeOutcome NothingRead(PlanCacheSnapshot snap, IReadOnlyList<string?> gaps, string unit) =>
        new(PlanProbeOutcomeKind.Skip, 0,
            (gaps.Count == 0
                ? $"no cached {unit} to assess once monitoring statements were left out."
                : $"none of the {gaps.Count} cached {Plans(unit)} could be read.") + Tail(snap.LeftOut, gaps, unit),
            Array.Empty<string>()) { SkipKind = PlanProbeSkipKind.NothingRead, Gaps = gaps.Count };

    /// <summary>The tail every message ends with: the left-out count, then each kind of coverage gap with its own count and
    /// reason (gate 2026-10-14, finding 2: a NULL plan was reported as "over the size cap or not parseable"; brief row W1,
    /// 2026-11-25: a set-B plan still cached with no whole-batch plan was reported as "no longer in the cache"). Guard:
    /// PlanProbeEvaluatorTests.Each_set_B_gap_kind_has_its_own_tail_wording.</summary>
    private static string Tail(long leftOut, IReadOnlyList<string?> gaps, string unit)
    {
        var sb = new StringBuilder();
        sb.Append(" Left out ").Append(leftOut.ToString("N0", CultureInfo.InvariantCulture))
          .Append(" monitoring/system-catalogue statement(s).");
        var noPlan = gaps.Count(g => g != null && g.StartsWith("no plan", StringComparison.Ordinal));
        // Brief row W1 (gate finding R1): a set-B plan still cached with no whole-batch plan is not "no longer in the cache".
        var noWhole = gaps.Count(g => g == PlanCacheReader.NoWholeBatchPlanGap);
        var other = gaps.Count - noPlan - noWhole;
        var parts = new List<string>();
        if (noPlan > 0) parts.Add($"{noPlan} {Plans(unit)} no longer in the cache");
        if (noWhole > 0) parts.Add($"{noWhole} {Plans(unit)} still cached, for which SQL Server returned no whole-batch plan");
        if (other > 0) parts.Add($"{other} {Plans(unit)} over a size cap or not parseable");
        if (parts.Count > 0) sb.Append(" Not assessed: ").Append(string.Join("; ", parts)).Append('.');
        return sb.ToString();
    }

    private static string Plans(string unit) => unit == "plan" ? "plan(s)" : unit + " plan(s)";

    /// <summary>Databases whose OWN objects (procedures, functions) ship with SQL Server and that a client cannot change; an
    /// ad hoc statement run in them is still the client's (or a tool's) and is kept. sp_BlitzCache leaves system databases
    /// out by default (@IgnoreSystemDBs = 1). Counted in the message, never hidden. Guard: PlanProbeEvaluatorTests.</summary>
    private static readonly HashSet<string> SystemDatabases =
        new(StringComparer.OrdinalIgnoreCase) { "master", "msdb", "model", "mssqlsystemresource" };

    internal static bool IsSystemObject(string? database, string? objectName) =>
        objectName != null && database != null && SystemDatabases.Contains(database);

    private static string SystemTail(int system) =>
        system > 0 ? $" Also {system} in SQL Server's own objects in master/msdb/model (not changeable, left out)." : "";

    private static PlanProbeOutcome Build(List<Offender> offenders, string what, string scope, string tail, string clean)
    {
        if (offenders.Count == 0)
            return new PlanProbeOutcome(PlanProbeOutcomeKind.Clean, 0, Fit(clean + tail), Array.Empty<string>());

        var ordered = offenders.OrderByDescending(o => o.WorkerTimeUs).ToList();
        var head = $"{ordered.Count} found ({what}) in {scope}: ";
        var sb = new StringBuilder(head);
        var shown = 0;
        foreach (var o in ordered)
        {
            var piece = (shown == 0 ? "" : "; ") + o.Text;
            var more = ordered.Count - shown - 1;
            var reserve = (more > 0 ? $"; +{more} more." : ".").Length + tail.Length;
            if (sb.Length + piece.Length + reserve > MaxMessageChars)
            {
                if (shown > 0) break;
                // The first offender alone is too long: cut IT, so the left-out count and the gaps still end the line.
                var room = Math.Max(1, MaxMessageChars - sb.Length - reserve);
                piece = piece.Length > room ? piece.Substring(0, Math.Max(1, room - 3)) + "..." : piece;
            }
            sb.Append(piece);
            shown++;
        }
        var rest = ordered.Count - shown;
        sb.Append(rest > 0 ? $"; +{rest} more." : ".");
        sb.Append(tail);
        return new PlanProbeOutcome(PlanProbeOutcomeKind.Offenders, ordered.Count, Fit(sb.ToString()),
            ordered.Select(o => o.Text).ToList());
    }

    /// <summary>One line, at most <see cref="MaxMessageChars"/> (a backstop: <see cref="Build"/> already cuts an over-long
    /// first offender so the tail survives).</summary>
    private static string Fit(string s)
    {
        s = OneLine(s);
        return s.Length <= MaxMessageChars ? s : s.Substring(0, MaxMessageChars - 3) + "...";
    }

    /// <summary>"db ad hoc \"snippet\"" or "db.schema.proc \"snippet\"".</summary>
    internal static string QueryOf(string? database, string? objectName, string snippet)
    {
        var where = objectName is null ? $"{database ?? "unknown database"} ad hoc" : Dotted(database, objectName);
        return $"{where} \"{Snippet(snippet)}\"";
    }

    private static string Dotted(string? database, string objectName) =>
        database is null ? objectName : database + "." + objectName;

    /// <summary>The statement's first characters, whitespace collapsed, at most <see cref="SnippetMaxChars"/>.</summary>
    internal static string Snippet(string text)
    {
        var s = OneLine(text).Trim();
        return s.Length <= SnippetMaxChars ? s : s.Substring(0, SnippetMaxChars - 3) + "...";
    }

    private static string OneLine(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch)) { if (!space) sb.Append(' '); space = true; }
            else { sb.Append(ch); space = false; }
        }
        return sb.ToString();
    }
}
