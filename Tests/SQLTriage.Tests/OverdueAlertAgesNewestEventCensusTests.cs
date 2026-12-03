/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I1 (lane backup-overdue-alerts-measure-oldest-backup, 2026-10-19): <b>an overdue alert's per-object value is the time
/// since the object's NEWEST qualifying event</b>, <c>ISNULL(DATEDIFF(unit, MAX(event_time), GETDATE()), sentinel)</c>,
/// never <c>MAX(DATEDIFF(unit, event_time, GETDATE()))</c>, which is the age of the OLDEST retained row. The three
/// backup_*_overdue alerts shipped the second form until this lane, so a database backed up an hour ago read as days
/// overdue whenever msdb still held an older backup of it.
///
/// <para><b>Structure, not characters</b> (generation-discipline rule 2b). Every shipped alert query is enumerated from
/// the EMBEDDED catalogue (<see cref="AlertDefinitionMigrator.ReadShippedDefaults"/>, as AlertSubjectCatalogueCensusTests
/// reads it; no count is pinned) and parsed with ScriptDom. Red when, in a <see cref="QuerySpecification"/> that has a
/// GROUP BY, a <b>MAX</b> (not MIN) call in its select list or HAVING contains a DATEDIFF or DATEDIFF_BIG whose START
/// argument contains a column reference at ANY depth (so CAST, CONVERT or ISNULL cannot hide it) and whose END argument
/// contains none (a "now": GETDATE, SYSDATETIME, SYSUTCDATETIME). A datepart argument (DAY in DATEADD(DAY, ...)) is not
/// counted as a column. Rule proved by the brief's critic over all 78 shipped queries at bb3e3c9c: it flagged exactly
/// the three backup ids (evidence/backup-overdue-alerts-2026-10-19/critic/I1Census.cs).</para>
///
/// <para>Exemptions only by alert id with a cited reason in <see cref="Exempt"/> (none today). Limit, stated: a MAX at a
/// deeper subquery than the grouped one is still attributed to it (the visitor descends), which can only over-report.</para>
/// </summary>
public sealed class OverdueAlertAgesNewestEventCensusTests
{
    private readonly ITestOutputHelper _out;
    public OverdueAlertAgesNewestEventCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>Alert ids exempt from I1, each with its reason. Empty: adding one is a reviewed decision.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private const string FixtureName = "prelane-backup-overdue-alerts-bb3e3c9c.json";

    private static readonly HashSet<string> DateFunctionsWithDatepart = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET",
    };

    private static List<(string Id, string Query)> ShippedQueries()
    {
        var text = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(text), "HARNESS: the embedded alert catalogue could not be read, so this census has nothing to check.");
        var list = new List<(string, string)>();
        foreach (var n in JsonNode.Parse(text!)!["alerts"]!.AsArray())
        {
            var q = n!["query"];
            if (q is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                list.Add((n["id"]!.GetValue<string>(), s));
        }
        Assert.True(list.Count > 0, "HARNESS: the embedded alert catalogue has no alert queries.");
        return list;
    }

    private sealed class Calls : TSqlFragmentVisitor
    {
        public readonly List<FunctionCall> Found = new();
        public override void ExplicitVisit(FunctionCall node) { Found.Add(node); base.ExplicitVisit(node); }
    }

    private sealed class Specs : TSqlFragmentVisitor
    {
        public readonly List<QuerySpecification> Found = new();
        public override void ExplicitVisit(QuerySpecification node) { Found.Add(node); base.ExplicitVisit(node); }
    }

    /// <summary>Column references under <paramref name="fragment"/>, leaving out the datepart argument of a date function.</summary>
    private sealed class Columns : TSqlFragmentVisitor
    {
        private readonly HashSet<TSqlFragment> _dateparts = new();
        public int Count;
        public override void ExplicitVisit(FunctionCall node)
        {
            if (DateFunctionsWithDatepart.Contains(node.FunctionName.Value) && node.Parameters.Count > 0) _dateparts.Add(node.Parameters[0]);
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (!_dateparts.Contains(node)) Count++;
            base.ExplicitVisit(node);
        }
    }

    private static bool HasColumn(TSqlFragment f)
    {
        var c = new Columns();
        f.Accept(c);
        return c.Count > 0;
    }

    private static string Text(TSqlFragment f) =>
        string.Concat(Enumerable.Range(f.FirstTokenIndex, f.LastTokenIndex - f.FirstTokenIndex + 1).Select(i => f.ScriptTokenStream[i].Text));

    /// <summary>Every offending MAX(DATEDIFF(...)) in <paramref name="sql"/>, as its text. Fails on a parse error.</summary>
    internal static List<string> Offences(string name, string sql)
    {
        var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, $"{name}: ScriptDom could not parse it: " + string.Join("; ", errors.Select(e => $"line {e.Line} col {e.Column}: {e.Message}")));
        var specs = new Specs();
        tree.Accept(specs);
        var hits = new List<string>();
        foreach (var qs in specs.Found.Where(q => q.GroupByClause != null))
        {
            var parts = new List<TSqlFragment>(qs.SelectElements);
            if (qs.HavingClause != null) parts.Add(qs.HavingClause);
            foreach (var part in parts)
            {
                var calls = new Calls();
                part.Accept(calls);
                foreach (var max in calls.Found.Where(f => string.Equals(f.FunctionName.Value, "MAX", StringComparison.OrdinalIgnoreCase)))
                {
                    var inner = new Calls();
                    foreach (var p in max.Parameters) p.Accept(inner);
                    foreach (var dd in inner.Found.Where(f => f.FunctionName.Value.Equals("DATEDIFF", StringComparison.OrdinalIgnoreCase)
                                                           || f.FunctionName.Value.Equals("DATEDIFF_BIG", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (dd.Parameters.Count < 3) continue;
                        if (HasColumn(dd.Parameters[1]) && !HasColumn(dd.Parameters[2])) hits.Add(Text(max));
                    }
                }
            }
        }
        return hits.Distinct().ToList();
    }

    [Fact]
    public void EveryShippedOverdueAlertAgesTheNewestEvent()
    {
        var queries = ShippedQueries();
        var red = new List<string>();
        foreach (var (id, q) in queries)
        {
            var hits = Offences(id, q);
            if (hits.Count == 0 || Exempt.ContainsKey(id)) continue;
            red.Add($"{id}: {string.Join(" | ", hits)}");
        }
        _out.WriteLine($"shipped queries parsed: {queries.Count}; offending: {red.Count}");
        foreach (var r in red) _out.WriteLine("  " + r);
        Assert.True(red.Count == 0,
            "These alerts age the OLDEST retained row (MAX(DATEDIFF(unit, event_time, now)) per group) instead of the NEWEST event "
            + "(ISNULL(DATEDIFF(unit, MAX(event_time), now), sentinel)):" + Environment.NewLine + string.Join(Environment.NewLine, red));
    }

    [Fact]
    public void NoExemptIdIsStale()
    {
        var shipped = ShippedQueries().Select(q => q.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, reason) in Exempt)
        {
            Assert.True(shipped.Contains(id), $"exempt id {id} is not a shipped alert query: remove it");
            Assert.False(string.IsNullOrWhiteSpace(reason), $"exempt id {id} has no reason");
        }
    }

    /// <summary>The critic's negative controls: alerts that use DATEDIFF and MAX for a different, honest measure stay green.</summary>
    [Theory]
    [InlineData("long_running_query")]
    [InlineData("agent_job_long_running")]
    [InlineData("job_duration_unusual")]
    [InlineData("integrity_check_overdue")]
    [InlineData("ag_estimated_data_loss")]
    [InlineData("ag_query_slowdown_primary")]
    public void NegativeControls_stayGreen(string id)
    {
        var q = ShippedQueries().SingleOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        Assert.True(q.Query != null, $"HARNESS: {id} is not a shipped alert query, so it controls nothing");
        Assert.Contains("DATEDIFF", q.Query, StringComparison.OrdinalIgnoreCase);   // HARNESS: a control that has no DATEDIFF proves nothing
        Assert.Empty(Offences(id, q.Query));
    }

    private static JsonObject PrelaneBody(string id)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures", FixtureName);
        var a = JsonNode.Parse(File.ReadAllText(path))!["alerts"]!.AsArray().Select(n => n!.AsObject())
            .SingleOrDefault(o => o["id"]!.GetValue<string>() == id);
        Assert.True(a != null, $"HARNESS: {id} is not in {FixtureName}");
        return a!;
    }

    /// <summary>Positive controls: the pre-lane body is RED; its MIN twin and the fixed shipped form are GREEN.</summary>
    [Theory]
    [InlineData("backup_full_overdue")]
    [InlineData("backup_diff_overdue")]
    [InlineData("backup_log_overdue")]
    public void PositiveControls_thePrelaneBodyIsRed_itsMinTwinAndTheFixedFormAreGreen(string id)
    {
        var old = PrelaneBody(id)["query"]!.GetValue<string>();
        var hits = Offences(id + " (pre-lane)", old);
        _out.WriteLine($"{id} pre-lane: {string.Join(" | ", hits)}");
        Assert.Single(hits);

        Assert.Contains("SELECT MAX(ISNULL(DATEDIFF(", old);   // HARNESS: the twin below is made from this exact text
        var minTwin = old.Replace("SELECT MAX(ISNULL(DATEDIFF(", "SELECT MIN(ISNULL(DATEDIFF(");
        Assert.Empty(Offences(id + " (MIN twin)", minTwin));

        var shipped = ShippedQueries().Single(x => x.Id == id).Query;
        Assert.Empty(Offences(id + " (shipped)", shipped));
        Assert.Contains("MAX(b.backup_finish_date)", shipped);
    }

    [Theory]
    [InlineData("SELECT MAX(CAST(DATEDIFF(HOUR, CONVERT(datetime, b.f), SYSDATETIME()) AS INT)) AS value FROM t b GROUP BY b.k", 1)]
    [InlineData("SELECT MAX(DATEDIFF_BIG(MINUTE, ISNULL(b.f, b.g), GETDATE())) AS value FROM t b GROUP BY b.k", 1)]
    [InlineData("SELECT b.k FROM t b GROUP BY b.k HAVING MAX(DATEDIFF(HOUR, b.f, SYSUTCDATETIME())) > 1", 1)]
    [InlineData("SELECT MAX(DATEDIFF(HOUR, b.f, DATEADD(DAY, 1, GETDATE()))) AS value FROM t b GROUP BY b.k", 1)]
    [InlineData("SELECT MAX(DATEDIFF(HOUR, b.f, GETDATE())) AS value FROM t b", 0)]
    [InlineData("SELECT MAX(DATEDIFF(HOUR, b.f, b.g)) AS value FROM t b GROUP BY b.k", 0)]
    [InlineData("SELECT ISNULL(DATEDIFF(HOUR, MAX(b.f), GETDATE()), 9999) AS value FROM t b GROUP BY b.k", 0)]
    public void TheRuleReadsStructure(string sql, int expected)
    {
        Assert.Equal(expected, Offences("synthetic", sql).Count);
    }
}
