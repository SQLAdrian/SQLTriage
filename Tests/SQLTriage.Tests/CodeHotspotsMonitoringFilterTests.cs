/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (lane hotspots-own-queries, 2026-10-13): Code Hotspots treats monitoring statements by the ONE shared rule
/// (<see cref="MonitoringStatementRule"/>) and hides nothing silently. Every ranking grain (<see cref="CodeHotspotsSql.Objects"/>,
/// <see cref="CodeHotspotsSql.Statements"/>, the top-queries grains) leaves flagged statements out through the flag
/// <see cref="CodeHotspotsSql.Rows"/> computes, exactly once; the database grain and the reveal are ONE pass
/// (<see cref="CodeHotspotsSql.DatabasesAndLeftOut"/>, lane bundle-hotspots-collector) that GROUPS by the flag and filters
/// no row, so the reveal counts exactly what the grain leaves out (the reader's split: CodeHotspotsServiceSplitTests);
/// the capture keeps the flag for the delta view; and the rule's two terms appear in each query ONCE, inside <see cref="CodeHotspotsSql.Rows"/>, over the
/// statement text cut from its batch (<c>st.stmt</c>), never over the batch text <c>t.text</c>.
///
/// <para>It reads STRUCTURE: each query is parsed into a T-SQL syntax tree (ScriptDom TSql160Parser) and the predicates,
/// column references and the derived table <c>st</c> are counted as nodes, so a reformat or a line wrap cannot move it.
/// What it does NOT catch: a filter written in C# after the rows are read, and any reader outside
/// <see cref="CodeHotspotsSql"/> (CodeHotspotsSharedRuleTests holds both views to these constants). The terms' VALUES are
/// held to the rules file by MonitoringStatementRuleParityTests; the delta view's use of the flag by
/// CodeHotspotsCacheServiceTests.</para>
/// </summary>
public sealed class CodeHotspotsMonitoringFilterTests
{
    private const string Flag = "s.is_monitoring";

    private static TSqlFragment Parse(string sql)
    {
        var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, "the query must parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));
        return tree;
    }

    private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
    {
        public readonly List<T> Found = new();
        public override void Visit(TSqlFragment node)
        {
            if (node is T t) Found.Add(t);
            base.Visit(node);
        }
    }

    private static List<T> All<T>(TSqlFragment tree) where T : TSqlFragment
    {
        var c = new Collector<T>();
        tree.Accept(c);
        return c.Found;
    }

    private static string Name(ColumnReferenceExpression c)
        => c.MultiPartIdentifier is null ? "" : string.Join(".", c.MultiPartIdentifier.Identifiers.Select(i => i.Value));

    /// <summary>The top-level AND terms of a search condition, parentheses unwrapped. An OR or NOT stays one term.</summary>
    private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression? e)
    {
        switch (e)
        {
            case null: yield break;
            case BooleanParenthesisExpression p:
                foreach (var x in Conjuncts(p.Expression)) yield return x;
                break;
            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } b:
                foreach (var x in Conjuncts(b.FirstExpression)) yield return x;
                foreach (var x in Conjuncts(b.SecondExpression)) yield return x;
                break;
            default: yield return e; break;
        }
    }

    private static bool IsColumn(ScalarExpression? e, string name)
        => e is ColumnReferenceExpression c && string.Equals(Name(c), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Why <paramref name="sql"/> breaks the rule's placement (the terms, once, inside Rows, over the cut
    /// statement), or null. Pure, so the controls can feed it text.</summary>
    internal static string? TermsBreach(string sql)
    {
        var tree = Parse(sql);
        var likes = All<LikePredicate>(tree);
        if (likes.Count != 2)
            return $"holds {likes.Count} LIKE predicates; the rule's two terms belong once, inside CodeHotspotsSql.Rows, and nowhere else";
        var patterns = likes.Select(l => (l.SecondExpression as StringLiteral)?.Value).OrderBy(v => v, StringComparer.Ordinal).ToList();
        var terms = new[] { MonitoringStatementRule.SysTerm, MonitoringStatementRule.MarkerTerm }.OrderBy(v => v, StringComparer.Ordinal).ToList();
        if (!patterns.SequenceEqual(terms)) return $"LIKE patterns [{string.Join(", ", patterns)}] are not the helper's two terms";
        var off = likes.FirstOrDefault(l => l.NotDefined || !IsColumn(l.FirstExpression, "st.stmt"));
        if (off is not null)
            return $"a term is tested against '{(off.FirstExpression is ColumnReferenceExpression c ? Name(c) : off.FirstExpression?.GetType().Name)}', not the cut statement st.stmt";

        var cuts = All<QueryDerivedTable>(tree).Where(q => string.Equals(q.Alias?.Value, "st", StringComparison.OrdinalIgnoreCase)).ToList();
        if (cuts.Count != 1) return $"holds {cuts.Count} derived tables named st; the statement is cut exactly once";
        var element = (cuts[0].QueryExpression as QuerySpecification)?.SelectElements.OfType<SelectScalarExpression>().ToList();
        if (element is not { Count: 1 }
            || !string.Equals(element[0].ColumnName?.Value, "stmt", StringComparison.OrdinalIgnoreCase)
            || element[0].Expression is not FunctionCall { } f
            || !string.Equals(f.FunctionName.Value, "SUBSTRING", StringComparison.OrdinalIgnoreCase)
            || !IsColumn(f.Parameters.FirstOrDefault(), "t.text"))
            return "the derived table st is not the one SUBSTRING(t.text, ...) AS stmt cut";
        return null;
    }

    public static IEnumerable<object[]> AllQueries() => new[]
    {
        new object[] { nameof(CodeHotspotsSql.DatabasesAndLeftOut) },
        new object[] { nameof(CodeHotspotsSql.Objects) },
        new object[] { nameof(CodeHotspotsSql.Statements) },
        new object[] { nameof(CodeHotspotsSql.Capture) },
        new object[] { nameof(CodeHotspotsSql.TopStatements) },
        new object[] { nameof(CodeHotspotsSql.TopHashes) },
    };

    private static string Sql(string name) => name switch
    {
        nameof(CodeHotspotsSql.DatabasesAndLeftOut) => CodeHotspotsSql.DatabasesAndLeftOut,
        nameof(CodeHotspotsSql.Objects) => CodeHotspotsSql.Objects,
        nameof(CodeHotspotsSql.Statements) => CodeHotspotsSql.Statements,
        nameof(CodeHotspotsSql.Capture) => CodeHotspotsSql.Capture,
        nameof(CodeHotspotsSql.TopStatements) => CodeHotspotsSql.TopStatements,
        nameof(CodeHotspotsSql.TopHashes) => CodeHotspotsSql.TopHashes,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Fact]
    public void The_set_under_test_is_every_shared_query()
    {
        // The theories below enumerate by name; this holds that list to the guard's own list of shared queries.
        AllQueries().Select(r => Sql((string)r[0])).Should().BeEquivalentTo(CodeHotspotsSharedRuleTests.Shared);
    }

    [Theory]
    [MemberData(nameof(AllQueries))]
    public void Each_query_reads_the_flag_from_Rows_exactly_once(string name)
    {
        var tree = Parse(Sql(name));
        var refs = All<ColumnReferenceExpression>(tree).Where(c => IsColumn(c, Flag)).ToList();
        var tests = All<BooleanComparisonExpression>(tree).Where(b => IsColumn(b.FirstExpression, Flag)).ToList();
        if (name == nameof(CodeHotspotsSql.DatabasesAndLeftOut))
        {
            // One pass for the database grain and the reveal: the flag is a GROUP BY key and an output column (the
            // reader splits on it), and it filters no row, so every statement lands in exactly one of the two halves.
            tests.Should().BeEmpty("the one-pass read filters no row; the reader splits by the flag");
            // The OUTER query of the one-pass read carries no WHERE (a WHERE there would drop rows from both halves). Scoped
            // to the top-level SELECT's own query specification: Rows (the derived table s) keeps its plan-attribute
            // lookup's WHERE a.attribute = N'dbid', which filters attributes, not statements.
            var outer = All<SelectStatement>(tree).Should().ContainSingle("the one-pass read is one SELECT").Which;
            var outerSpec = outer.QueryExpression.Should().BeOfType<QuerySpecification>().Which;
            outerSpec.WhereClause.Should().BeNull("a WHERE on the one-pass read would drop rows from both halves");
            All<ExpressionGroupingSpecification>(tree).Should().Contain(g => IsColumn(g.Expression, Flag),
                "the flag must be a grouping key, so no group mixes monitoring and other statements");
            All<SelectScalarExpression>(tree).Should().Contain(e => IsColumn(e.Expression, Flag), "the reader needs the flag to split");
            refs.Should().HaveCount(2, "the flag appears once as a grouping key and once as an output column, nowhere else");
            return;
        }
        refs.Should().ContainSingle($"{name} must use the shared flag exactly once: no grain may drop it, none may add another copy");

        switch (name)
        {
            case nameof(CodeHotspotsSql.Capture):
                tests.Should().BeEmpty("the capture keeps every row; the delta view filters by the stored flag");
                All<SelectScalarExpression>(tree).Should().Contain(e => IsColumn(e.Expression, Flag), "the capture must store the flag");
                break;
            default:
                const string expected = "0";
                tests.Should().ContainSingle($"{name} filters on the flag once");
                tests[0].ComparisonType.Should().Be(BooleanComparisonType.Equals);
                tests[0].SecondExpression.Should().BeOfType<IntegerLiteral>().Which.Value.Should().Be(expected,
                    $"{name} leaves monitoring out");
                // Placement (gate mutation g4, lane query-centric-drilldown 2026-10-15): "WHERE s.is_monitoring = 0 OR <x>"
                // kept one comparison with 0 and passed. The test must be a top-level AND term of a WHERE clause.
                All<WhereClause>(tree).Should().Contain(w => Conjuncts(w.SearchCondition).Contains(tests[0]),
                    $"{name}: the flag test must be an AND term of the WHERE, so no OR or NOT can let other rows through");
                break;
        }
    }

    [Theory]
    [MemberData(nameof(AllQueries))]
    public void The_rule_terms_appear_once_inside_Rows_over_the_cut_statement(string name)
        => TermsBreach(Sql(name)).Should().BeNull();

    [Fact]
    public void The_placement_check_sees_a_hand_copied_filter_and_a_batch_text_flag()
    {
        TermsBreach(CodeHotspotsSql.Objects.Replace("AND s.is_monitoring = 0",
                "AND s.stmt_text NOT LIKE N'" + MonitoringStatementRule.SysTerm + "'", StringComparison.Ordinal))
            .Should().NotBeNull("control: a hand-copied term outside Rows is a breach");
        TermsBreach(CodeHotspotsSql.Objects.Replace("st.stmt LIKE", "t.text LIKE", StringComparison.Ordinal))
            .Should().NotBeNull("control: the flag over the batch text t.text is a breach");
    }
}
