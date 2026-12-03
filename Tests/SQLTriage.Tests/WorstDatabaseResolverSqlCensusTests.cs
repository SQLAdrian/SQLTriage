/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I6 (lane framework-m1-stage-a1-alert-rows): a worst-database resolver names what the ALERT measured. STRUCTURE, not
/// characters: the shipped alert query (read from the EMBEDDED catalogue, <see cref="AlertDefinitionMigrator.ReadShippedDefaults"/>,
/// as AlertSubjectCatalogueCensusTests reads it) and the resolver constant are both parsed with ScriptDom and the
/// fragments compared as <see cref="Sql160ScriptGenerator"/> renders them, whitespace normalised (critic C5):
/// the per-file value expression (the MAX argument of the final SELECT), the final FROM (the table variable and the
/// OUTER APPLY call), the final WHERE (<c>f.ft</c>), the cursor SELECT's FROM and WHERE, the table variable's columns,
/// and the dynamic body's SELECT list, FROM and WHERE (the <c>N'...'</c> literal, parsed). For database_space_full the
/// ONLY permitted difference is one added column <c>name</c> in the dynamic SELECT list and one added column in the
/// table variable. The resolver's own additions are pinned too: GROUP BY f.dbid (log) or f.dbid, f.fileid (data), and
/// ORDER BY the value, descending, first. If the alert's query changes and the resolver does not, this goes red.
///
/// <para><b>Two shapes, selected by <see cref="AlertSubjectResolver.WorstDatabaseSpec.Shape"/></b> (lane
/// backup-overdue-alerts-measure-oldest-backup, I3): the space theory above runs over the SpaceLoop specs only;
/// <see cref="TheBackupResolverIsTheAlertsOwnQuery"/> runs over the Flat (backup) specs; <see cref="EverySpecIsCoveredByOneShapeTheory"/>
/// goes red if a spec escapes both.</para>
/// </summary>
public sealed class WorstDatabaseResolverSqlCensusTests
{
    private readonly ITestOutputHelper _out;
    public WorstDatabaseResolverSqlCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>The space-shaped specs, selected by <see cref="AlertSubjectResolver.WorstDatabaseSpec.Shape"/>, never by an id list.</summary>
    public static IEnumerable<object[]> Alerts() => SpecsOf(AlertSubjectResolver.WorstDatabaseShape.SpaceLoop);

    /// <summary>The flat (backup) specs, selected by shape (I3, lane backup-overdue-alerts-measure-oldest-backup).</summary>
    public static IEnumerable<object[]> FlatAlerts() => SpecsOf(AlertSubjectResolver.WorstDatabaseShape.Flat);

    private static IEnumerable<object[]> SpecsOf(AlertSubjectResolver.WorstDatabaseShape shape) => AlertSubjectResolver.WorstDatabaseSpecs.Values
        .Where(s => s.Shape == shape).Select(s => s.AlertId).OrderBy(k => k, StringComparer.Ordinal).Select(k => new object[] { k });

    private static string ShippedQuery(string id)
    {
        var text = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(text), "HARNESS: the embedded alert catalogue could not be read.");
        var alert = JsonNode.Parse(text!)!["alerts"]!.AsArray().SingleOrDefault(n => n!["id"]!.GetValue<string>() == id);
        Assert.True(alert != null, $"HARNESS: {id} is not a shipped alert");
        return alert!["query"]!.GetValue<string>();
    }

    private static TSqlScript Parse(string name, string sql)
    {
        var script = (TSqlScript)new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, $"{name}: ScriptDom could not parse it: " + string.Join("; ", errors.Select(e => $"line {e.Line} col {e.Column}: {e.Message}")));
        return script;
    }

    private static string Gen(TSqlFragment? f)
    {
        if (f == null) return "<none>";
        new Sql160ScriptGenerator().GenerateScript(f, out var s);
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private sealed class Collector : TSqlFragmentVisitor
    {
        public readonly List<TSqlStatement> Statements = new();
        public readonly List<StringLiteral> Literals = new();
        public override void Visit(TSqlStatement node) { Statements.Add(node); base.Visit(node); }
        public override void Visit(StringLiteral node) { Literals.Add(node); base.Visit(node); }
    }

    /// <summary>The parts of a space query that I6 compares.</summary>
    private sealed record Parts(string Value, string From, string Where, string? GroupBy, string? FirstOrder,
        string CursorFrom, string CursorWhere, List<string> TableColumns, List<string> DynamicSelect, string DynamicFrom, string DynamicWhere,
        string InsertTarget, string ExecutedProc);

    private Parts Read(string name, string sql)
    {
        var script = Parse(name, sql);
        var all = new Collector();
        script.Accept(all);

        var final = script.Batches.SelectMany(b => b.Statements).OfType<SelectStatement>().Last();
        var qs = Assert.IsType<QuerySpecification>(final.QueryExpression);
        var valueEl = qs.SelectElements.OfType<SelectScalarExpression>().Single(e => e.ColumnName?.Value == "value");
        var max = Assert.IsType<FunctionCall>(valueEl.Expression);
        Assert.Equal("MAX", max.FunctionName.Value, ignoreCase: true);

        var cursor = Assert.Single(all.Statements.OfType<DeclareCursorStatement>());
        var cq = Assert.IsType<QuerySpecification>(cursor.CursorDefinition.Select.QueryExpression);

        var table = Assert.Single(all.Statements.OfType<DeclareTableVariableStatement>());
        var columns = table.Body.Definition.ColumnDefinitions.Select(Gen).ToList();

        var set = Assert.Single(all.Statements.OfType<SetVariableStatement>(), s => s.Variable.Name == "@s");
        var lits = new Collector();
        set.Accept(lits);
        var body = Assert.Single(lits.Literals, l => l.Value.Contains("SELECT", StringComparison.OrdinalIgnoreCase)).Value;
        var dyn = Parse(name + " (dynamic body)", "USE [sample]" + body);
        var dynSel = Assert.IsType<QuerySpecification>(dyn.Batches.SelectMany(b => b.Statements).OfType<SelectStatement>().Single().QueryExpression);

        var insert = Assert.Single(all.Statements.OfType<InsertStatement>());
        var exec = Assert.IsType<ExecuteInsertSource>(insert.InsertSpecification.InsertSource);
        var proc = Assert.IsType<ExecutableProcedureReference>(exec.Execute.ExecutableEntity);

        return new Parts(Gen(max.Parameters.Single()), Gen(qs.FromClause), Gen(qs.WhereClause),
            qs.GroupByClause == null ? null : Gen(qs.GroupByClause),
            qs.OrderByClause == null ? null : Gen(qs.OrderByClause.OrderByElements[0]),
            Gen(cq.FromClause), Gen(cq.WhereClause), columns,
            dynSel.SelectElements.Select(Gen).ToList(), Gen(dynSel.FromClause), Gen(dynSel.WhereClause),
            Gen(insert.InsertSpecification.Target), proc.ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value);
    }

    [Theory]
    [MemberData(nameof(Alerts))]
    public void TheResolverMeasuresWhatTheAlertMeasures(string alertId)
    {
        var spec = AlertSubjectResolver.WorstDatabaseSpecs[alertId];
        var alert = Read(alertId + " (shipped query)", ShippedQuery(alertId));
        var resolver = Read(alertId + " (resolver)", spec.Sql);
        _out.WriteLine($"value: {resolver.Value}");
        _out.WriteLine($"from: {resolver.From} | where: {resolver.Where} | group: {resolver.GroupBy} | order: {resolver.FirstOrder}");
        _out.WriteLine($"dynamic: {string.Join(", ", resolver.DynamicSelect)} {resolver.DynamicFrom} {resolver.DynamicWhere}");

        Assert.Equal(alert.Value, resolver.Value);
        Assert.Equal(alert.From, resolver.From);
        Assert.Equal(alert.Where, resolver.Where);
        Assert.Equal(alert.CursorFrom, resolver.CursorFrom);
        Assert.Equal(alert.CursorWhere, resolver.CursorWhere);
        Assert.Equal(alert.DynamicFrom, resolver.DynamicFrom);
        Assert.Equal(alert.DynamicWhere, resolver.DynamicWhere);
        Assert.Equal(alert.InsertTarget, resolver.InsertTarget);
        Assert.Equal(alert.ExecutedProc, resolver.ExecutedProc, ignoreCase: true);
        Assert.Null(alert.GroupBy);   // HARNESS: the alert is one MAX over every file; the resolver groups that same MAX

        if (spec.PerFile)
        {
            // The ONLY permitted difference: one column `name` in the dynamic SELECT and one column in the table variable.
            Assert.Equal(alert.DynamicSelect.Append("name"), resolver.DynamicSelect);
            Assert.Equal(alert.TableColumns.Count + 1, resolver.TableColumns.Count);
            Assert.Equal(alert.TableColumns, resolver.TableColumns.Take(alert.TableColumns.Count));
            Assert.StartsWith("name ", resolver.TableColumns[^1]);
            Assert.Equal("GROUP BY f.dbid, f.fileid", resolver.GroupBy);
        }
        else
        {
            Assert.Equal(alert.DynamicSelect, resolver.DynamicSelect);
            Assert.Equal(alert.TableColumns, resolver.TableColumns);
            Assert.Equal("GROUP BY f.dbid", resolver.GroupBy);
        }
        Assert.Equal("value DESC", resolver.FirstOrder);
    }

    // ── I3 (lane backup-overdue-alerts-measure-oldest-backup): the flat backup resolvers ─────────────────────────

    /// <summary>Every spec has one of the two shapes, and each shape has a theory here, so no spec escapes the census.</summary>
    [Fact]
    public void EverySpecIsCoveredByOneShapeTheory()
    {
        var covered = Alerts().Concat(FlatAlerts()).Select(o => (string)o[0]).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.Equal(AlertSubjectResolver.WorstDatabaseSpecs.Keys.OrderBy(k => k, StringComparer.Ordinal), covered);
        Assert.NotEmpty(Alerts());
        Assert.NotEmpty(FlatAlerts());
    }

    private static QuerySpecification OnlyQuery(string name, TSqlScript script, bool last)
    {
        var selects = script.Batches.SelectMany(b => b.Statements).OfType<SelectStatement>().ToList();
        Assert.True(selects.Count > 0, $"{name}: no SELECT statement");
        if (!last) Assert.True(selects.Count == 1, $"{name}: the resolver must hold exactly ONE SELECT, holds {selects.Count}");
        return Assert.IsType<QuerySpecification>(selects[^1].QueryExpression);
    }

    private static SelectScalarExpression ValueElement(string name, QuerySpecification qs)
    {
        var els = qs.SelectElements.OfType<SelectScalarExpression>().Where(e => e.ColumnName?.Value == "value").ToList();
        Assert.True(els.Count == 1, $"{name}: expected exactly one select element named value, found {els.Count}");
        return els[0];
    }

    private sealed class ThrowFinder : TSqlFragmentVisitor
    {
        public int Count;
        public override void Visit(ThrowStatement node) { Count++; base.Visit(node); }
    }

    /// <summary>
    /// I3: a backup resolver's SQL is the alert's OWN query. Compared as <see cref="Sql160ScriptGenerator"/> renders the
    /// fragments, over the alert's LAST SELECT and the resolver's ONLY SELECT: the <c>value</c> select element, the whole
    /// FROM clause (joins and ON terms), WHERE and GROUP BY. The resolver's other select elements are exactly
    /// <c>d.name AS database_name</c> and <c>COUNT(b.backup_finish_date) AS n</c>, in that order around <c>value</c>
    /// (the reader's ordinals), its ORDER BY is <c>value DESC, d.name</c>, and it holds no THROW. The expected fragments
    /// are themselves parsed and generated, so the comparison is structure against structure.
    /// </summary>
    [Theory]
    [MemberData(nameof(FlatAlerts))]
    public void TheBackupResolverIsTheAlertsOwnQuery(string alertId)
    {
        var spec = AlertSubjectResolver.WorstDatabaseSpecs[alertId];
        Assert.False(spec.PerFile, $"{alertId}: a flat spec is per database");
        Assert.True(spec.HasCount, $"{alertId}: a flat spec reads n");
        var alert = OnlyQuery(alertId + " (shipped query)", Parse(alertId + " (shipped query)", ShippedQuery(alertId)), last: true);
        var resolverScript = Parse(alertId + " (resolver)", spec.Sql);
        var resolver = OnlyQuery(alertId + " (resolver)", resolverScript, last: false);

        var alertValue = Gen(ValueElement(alertId + " (shipped query)", alert));
        var resolverValue = Gen(ValueElement(alertId + " (resolver)", resolver));
        _out.WriteLine($"value: {resolverValue}");
        _out.WriteLine($"from: {Gen(resolver.FromClause)} | where: {Gen(resolver.WhereClause)} | group: {Gen(resolver.GroupByClause)} | order: {Gen(resolver.OrderByClause)}");

        Assert.Equal(alertValue, resolverValue);
        Assert.Equal(Gen(alert.FromClause), Gen(resolver.FromClause));
        Assert.Equal(Gen(alert.WhereClause), Gen(resolver.WhereClause));
        Assert.NotNull(alert.GroupByClause);   // HARNESS: the backup alerts are already grouped per database
        Assert.Equal(Gen(alert.GroupByClause), Gen(resolver.GroupByClause));

        var expected = OnlyQuery("expected", Parse("expected",
            "SELECT d.name AS database_name, 0 AS value, COUNT(b.backup_finish_date) AS n FROM t AS d ORDER BY value DESC, d.name;"), last: false);
        Assert.Equal(3, resolver.SelectElements.Count);
        Assert.Equal(Gen(expected.SelectElements[0]), Gen(resolver.SelectElements[0]));
        Assert.Equal("value", Assert.IsType<SelectScalarExpression>(resolver.SelectElements[1]).ColumnName?.Value);
        Assert.Equal(Gen(expected.SelectElements[2]), Gen(resolver.SelectElements[2]));
        Assert.Equal(Gen(expected.OrderByClause), Gen(resolver.OrderByClause));

        var throws = new ThrowFinder();
        resolverScript.Accept(throws);
        Assert.Equal(0, throws.Count);
    }
}
