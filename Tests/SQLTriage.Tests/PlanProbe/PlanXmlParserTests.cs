/* In the name of God, the Merciful, the Compassionate */
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;

namespace SQLTriage.Tests.PlanProbe;

/// <summary>
/// <see cref="PlanXmlParser"/> against the lane's fixtures (lane plan-warnings-per-query, 2026-10-14): ESTIMATED plans of
/// the planted statements, captured on OLD2017 (14.0.2130.4) with SET SHOWPLAN_XML by the S0 critic
/// (C:/temp/lanes/plan-warnings/critic/fixture-P*.sqlplan, copied unchanged). The assertions are on STRUCTURE (which
/// column, which function, which cursor type), never on estimates. Two fixtures are derived IN the test from P02 to
/// pin the two rules a mutation would break: the statement-level PlanAffectingConvert gate, and "the predicate's convert,
/// never the first convert in the statement".
/// </summary>
public sealed class PlanXmlParserTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PlanProbe", name + ".sqlplan"));

    private static readonly XNamespace Ns = PlanXmlParser.Ns;

    [Fact]
    public void P02_names_exactly_one_conversion_the_CustomerCode_column_as_nvarchar_20()
    {
        var f = PlanXmlParser.Parse(Fixture("P02"));
        var c = Assert.Single(f.Conversions);
        Assert.Equal("sqlt_load_shop.dbo.Customers.CustomerCode", c.Column);
        Assert.Equal("nvarchar(20)", c.TargetType);   // showplan Length is BYTES: 40 -> 20 characters
    }

    [Fact]
    public void P02_is_not_non_sargable_its_implicit_convert_belongs_to_the_conversion_class()
    {
        Assert.Empty(PlanXmlParser.Parse(Fixture("P02")).NonSargable);
    }

    [Fact]
    public void P12a_is_non_sargable_datepart_over_Orders_OrderDate()
    {
        var f = PlanXmlParser.Parse(Fixture("P12a"));
        var n = Assert.Single(f.NonSargable);
        Assert.Equal("sqlt_load_shop.dbo.Orders.OrderDate", n.Column);
        Assert.Equal("datepart", n.Function);   // the ENGINE's name, never YEAR
        Assert.Empty(f.Conversions);
    }

    [Fact]
    public void P12b_is_non_sargable_substring_over_Customers_CustomerCode()
    {
        var f = PlanXmlParser.Parse(Fixture("P12b"));
        var n = Assert.Single(f.NonSargable);
        Assert.Equal("sqlt_load_shop.dbo.Customers.CustomerCode", n.Column);
        Assert.Equal("substring", n.Function);  // never LEFT
        Assert.Empty(f.Conversions);
    }

    [Fact]
    public void P13_names_the_scalar_udf_and_no_conversion_despite_its_harmless_decimal_converts()
    {
        var f = PlanXmlParser.Parse(Fixture("P13"));
        Assert.Equal("sqlt_load_shop.dbo.fn_OrderTotal", Assert.Single(f.Functions));
        Assert.Empty(f.Conversions);
        // The control: the harmless implicit converts really are in this plan, so "no conversion" is the rule working.
        Assert.Contains(XDocument.Parse(Fixture("P13")).Descendants(Ns + "Convert"), e => (string?)e.Attribute("Implicit") == "1");
    }

    [Fact]
    public void P14_is_a_SnapShot_cursor()
    {
        var f = PlanXmlParser.Parse(Fixture("P14"));
        Assert.Equal("SnapShot", Assert.Single(f.CursorTypes));
        Assert.Empty(f.Conversions);
        Assert.Empty(f.Functions);
        Assert.Empty(f.NonSargable);
    }

    [Theory]
    [InlineData("P06")]
    [InlineData("P07")]
    public void P06_and_P07_are_none_of_the_four(string name)
    {
        var f = PlanXmlParser.Parse(Fixture(name));
        Assert.Empty(f.Conversions);
        Assert.Empty(f.NonSargable);
        Assert.Empty(f.Functions);
        Assert.Empty(f.CursorTypes);
    }

    /// <summary>The gate: the same plan with its statement-level warning saying "Cardinality Estimate" instead of
    /// "Seek Plan" is NOT a finding, though the predicate's implicit convert is unchanged.</summary>
    [Fact]
    public void Without_the_Seek_Plan_warning_the_predicate_convert_is_not_a_finding()
    {
        var doc = XDocument.Parse(Fixture("P02"));
        var warning = doc.Descendants(Ns + "PlanAffectingConvert").Single();
        warning.SetAttributeValue("ConvertIssue", "Cardinality Estimate");
        Assert.Empty(PlanXmlParser.Parse(doc.ToString(SaveOptions.DisableFormatting)).Conversions);
    }

    /// <summary>The column comes from the PREDICATE's convert: a harmless implicit convert placed first in the statement
    /// (a Compute Scalar over Customers.Name, as in P13's decimal converts) must not be named.</summary>
    [Fact]
    public void A_harmless_implicit_convert_ahead_of_the_predicate_is_not_the_one_named()
    {
        var doc = XDocument.Parse(Fixture("P02"));
        var top = doc.Descendants(Ns + "QueryPlan").Single().Element(Ns + "RelOp")!;
        var harmless = new XElement(Ns + "RelOp",
            new XAttribute("NodeId", "90"), new XAttribute("PhysicalOp", "Compute Scalar"), new XAttribute("LogicalOp", "Compute Scalar"),
            new XElement(Ns + "ComputeScalar",
                new XElement(Ns + "DefinedValues",
                    new XElement(Ns + "DefinedValue",
                        new XElement(Ns + "ScalarOperator",
                            new XElement(Ns + "Convert", new XAttribute("DataType", "nvarchar"), new XAttribute("Length", "400"),
                                new XAttribute("Style", "0"), new XAttribute("Implicit", "1"),
                                new XElement(Ns + "ScalarOperator",
                                    new XElement(Ns + "Identifier",
                                        new XElement(Ns + "ColumnReference",
                                            new XAttribute("Database", "[sqlt_load_shop]"), new XAttribute("Schema", "[dbo]"),
                                            new XAttribute("Table", "[Customers]"), new XAttribute("Column", "Name"))))))))));
        top.AddFirst(harmless);   // document order: this convert now comes BEFORE the predicate's

        var firstConvert = doc.Descendants(Ns + "Convert").First(e => (string?)e.Attribute("Implicit") == "1");
        Assert.Equal("Name", (string?)firstConvert.Descendants(Ns + "ColumnReference").First().Attribute("Column")); // control

        var c = Assert.Single(PlanXmlParser.Parse(doc.ToString(SaveOptions.DisableFormatting)).Conversions);
        Assert.Equal("sqlt_load_shop.dbo.Customers.CustomerCode", c.Column);
    }

    /// <summary>
    /// A plan nested far past 128 levels, the limit at which T-SQL's TRY_CAST to xml returns NULL (6 of 50 plans on
    /// OLD2017, probe3): SYNTHESISED, by wrapping P02's index scan in 400 Compute Scalar RelOps. It parses, and the
    /// conversion at the bottom is still found. Not a live capture: the lane chose a synthetic depth over a SELECT
    /// against OLD2017's cache so the test needs no server (the real-plan path is S2's live run).
    /// </summary>
    [Fact]
    public void A_plan_nested_over_400_levels_parses_and_its_bottom_conversion_is_found()
    {
        var doc = XDocument.Parse(Fixture("P02"));
        var qp = doc.Descendants(Ns + "QueryPlan").Single();
        var inner = qp.Element(Ns + "RelOp")!;
        inner.Remove();
        var node = inner;
        for (var i = 0; i < 400; i++)
            node = new XElement(Ns + "RelOp",
                new XAttribute("NodeId", (1000 + i).ToString()), new XAttribute("PhysicalOp", "Compute Scalar"),
                new XAttribute("LogicalOp", "Compute Scalar"),
                new XElement(Ns + "ComputeScalar", node));
        qp.Add(node);
        var xml = doc.ToString(SaveOptions.DisableFormatting);

        var depth = doc.Descendants().Max(e => e.Ancestors().Count());
        Assert.True(depth > 800, $"control: the synthetic plan is {depth} elements deep");

        var c = Assert.Single(PlanXmlParser.Parse(xml).Conversions);
        Assert.Equal("sqlt_load_shop.dbo.Customers.CustomerCode", c.Column);
    }

    [Fact]
    public void A_dtd_is_refused_and_counted_as_not_parseable()
    {
        var xml = "<!DOCTYPE ShowPlanXML [<!ENTITY x \"y\">]>" + Fixture("P06");
        Assert.Throws<PlanParseException>(() => PlanXmlParser.Parse(xml));
    }

    [Fact]
    public void Truncated_or_foreign_xml_is_a_PlanParseException()
    {
        var p = Fixture("P06");
        Assert.Throws<PlanParseException>(() => PlanXmlParser.Parse(p.Substring(0, p.Length / 2)));
        Assert.Throws<PlanParseException>(() => PlanXmlParser.Parse("<root/>"));
        Assert.Throws<PlanParseException>(() => PlanXmlParser.Parse(""));
    }

    [Theory]
    [InlineData("[a].[b].[c]", "a.b.c")]
    [InlineData("[we]]ird].[x]", "we]ird.x")]
    [InlineData("plain", "plain")]
    public void Unbracket_removes_brackets_and_unescapes(string input, string expected)
        => Assert.Equal(expected, PlanXmlParser.Unbracket(input));

    [Fact]
    public void P02_conversion_carries_the_converting_StmtSimple_statement_text()
    {
        var c = Assert.Single(PlanXmlParser.Parse(Fixture("P02")).Conversions);
        Assert.NotNull(c.StatementText);
        Assert.StartsWith("SELECT /*sqlt_load:P02*/ CustomerId, Name FROM dbo.Customers WHERE CustomerCode = @code", c.StatementText);
    }

    // ───────── plan.warnings (lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25) ─────────
    // The PW-* fixtures are CACHED plans captured on NEW2022 (16.0.4315.2) on 2026-11-25 from sys.dm_exec_text_query_plan,
    // as the reader receives them: procedures planted in a scratch database _SQLT_TEST_footprint (AUTO_CREATE_STATISTICS
    // OFF), dropped afterwards. PW-crossjoin and PW-nostats are one statement each; PW-two is a whole two-statement batch;
    // PW-decoy carries the predicate strings only inside its statement text. Shape rows T1-3, T1-4, T1-7, T1-9 and C3-05.

    [Fact]
    public void PW_crossjoin_carries_a_NoJoinPredicate_warning_written_as_1()
    {
        var w = PlanXmlParser.Parse(Fixture("PW-crossjoin")).Warnings;
        Assert.True(w.NoJoinPredicate);
        Assert.False(w.ColumnsWithNoStatistics);
        // Control (C1-02): the server wrote the boolean as 1, not true.
        Assert.Contains(XDocument.Parse(Fixture("PW-crossjoin")).Descendants(Ns + "Warnings"),
            e => (string?)e.Attribute("NoJoinPredicate") == "1");
    }

    [Fact]
    public void PW_nostats_carries_ColumnsWithNoStatistics_and_names_the_column()
    {
        var w = PlanXmlParser.Parse(Fixture("PW-nostats")).Warnings;
        Assert.False(w.NoJoinPredicate);
        Assert.True(w.ColumnsWithNoStatistics);
        Assert.Contains("_SQLT_TEST_footprint.dbo.C.x", w.NoStatisticsColumns);
    }

    [Fact]
    public void PW_two_a_whole_batch_carries_both_warnings_in_its_two_statements()
    {
        var w = PlanXmlParser.Parse(Fixture("PW-two")).Warnings;
        Assert.True(w.NoJoinPredicate);
        Assert.True(w.ColumnsWithNoStatistics);
    }

    [Fact]
    public void PW_decoy_has_the_strings_only_in_its_statement_text_and_is_no_warning()
    {
        var raw = Fixture("PW-decoy");
        // Control (T1-7): the predicate strings are in the document, escaped inside StatementText.
        Assert.Contains("NoJoinPredicate=&quot;1&quot;", raw);
        Assert.Contains("&lt;ColumnsWithNoStatistics&gt;", raw);
        Assert.False(PlanXmlParser.Parse(raw).Warnings.Any);
    }

    [Theory]
    [InlineData("P02")]
    [InlineData("P06")]
    [InlineData("P07")]
    [InlineData("P12a")]
    [InlineData("P12b")]
    [InlineData("P13")]
    [InlineData("P14")]
    public void The_older_fixtures_carry_no_plan_warning(string name)
        => Assert.Same(PlanWarningFindings.None, PlanXmlParser.Parse(Fixture(name)).Warnings);

    /// <summary>C3-05 / T1-3: a showplan boolean is true for 1 and true (any case), false for anything else.</summary>
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    public void NoJoinPredicate_is_read_as_a_showplan_boolean(string value, bool expected)
    {
        var doc = XDocument.Parse(Fixture("PW-crossjoin"));
        var warning = doc.Descendants(Ns + "Warnings").Single(e => e.Attribute("NoJoinPredicate") != null);
        warning.SetAttributeValue("NoJoinPredicate", value);
        Assert.Equal(expected, PlanXmlParser.Parse(doc.ToString(SaveOptions.DisableFormatting)).Warnings.NoJoinPredicate);
    }

    /// <summary>
    /// C3-05: every comparison of a showplan attribute with "1"/"0"/"true"/"false" in PlanXmlParser.cs sits inside
    /// <see cref="PlanXmlParser.IsShowplanTrue"/>, the one reading of a showplan boolean. Read from the file's Roslyn syntax
    /// tree (string-literal tokens; comments are trivia and are not read). A TRIPWIRE on literals: a comparison that builds
    /// its literal some other way is not seen.
    /// </summary>
    [Fact]
    public void Every_showplan_boolean_is_read_through_IsShowplanTrue()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "PlanProbe", "PlanXmlParser.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var booleans = root.DescendantNodes().OfType<LiteralExpressionSyntax>()
            .Where(l => l.RawKind == (int)SyntaxKind.StringLiteralExpression)
            .Where(l => l.Token.ValueText.Trim() is "1" or "0"
                        || l.Token.ValueText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
                        || l.Token.ValueText.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string Owner(LiteralExpressionSyntax l) => l.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "(none)";
        Assert.Equal(new[] { "1", "true" }, booleans.Where(l => Owner(l) == nameof(PlanXmlParser.IsShowplanTrue))
            .Select(l => l.Token.ValueText).OrderBy(v => v, StringComparer.Ordinal));   // control: the helper's two arms
        foreach (var l in booleans)
            Assert.True(Owner(l) == nameof(PlanXmlParser.IsShowplanTrue),
                $"line {l.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: a showplan boolean literal {l} outside IsShowplanTrue (in {Owner(l)})");
    }

    // ───────── plan.key-lookup and plan.missing-index (lane bundle-our-own-footprint-on-the-client-s-server, rest part 1b) ─────────
    // The KL-* and MI-* fixtures are CACHED whole-batch plans captured 2026-11-25 from sys.dm_exec_text_query_plan(handle, 0, -1)
    // (the reader's set-B read): procedures planted in a scratch database _SQLT_TEST_footprint_1b (dropped afterwards) on
    // NEW2022 (16.0.4315.2, showplan 1.564) and, for the -2017 files, OLD2017 (14.0.2150.2, showplan 1.6). KL-two is one
    // batch whose two statements each do a lookup (a key lookup through ix_L_k, a RID lookup on the heap H through ix_H_k);
    // KL-one one key lookup; MI-one a missing index with EQUALITY, INEQUALITY and INCLUDE groups; KL-decoy carries both
    // signals' strings only inside its statement text. Shape rows T3-1, T3-9, T3-12, C3-05.

    private const string SeedDb = "_SQLT_TEST_footprint_1b";

    [Theory]
    [InlineData("KL-two")]
    [InlineData("KL-two-2017")]
    public void KL_two_is_two_statements_a_key_lookup_on_L_then_a_RID_lookup_on_the_heap_H(string name)
    {
        var s = PlanXmlParser.Parse(Fixture(name)).StatementPlans;
        Assert.Equal(new[] { 0, 1 }, s.Select(x => x.Ordinal));   // the batch's two plans, in batch order
        var first = Assert.Single(s[0].Lookups);
        Assert.Equal(("Key Lookup", SeedDb, "dbo", "L"), (first.Operator, first.Database, first.Schema, first.Table));
        var second = Assert.Single(s[1].Lookups);
        Assert.Equal(("RID Lookup", SeedDb, "dbo", "H"), (second.Operator, second.Database, second.Schema, second.Table));
        Assert.StartsWith("SELECT SUM(l.v) FROM dbo.L l WITH (INDEX(ix_L_k)) WHERE l.k < 2000", s[0].StatementText);
        Assert.Contains("SELECT SUM(h.v) FROM dbo.H h", s[1].StatementText);
        // Each statement also carries the optimizer's covering-index suggestion for its table (the server wrote one per statement).
        Assert.Equal(new[] { "L", "H" }, s.Select(x => Assert.Single(x.MissingIndexGroups).Table));
    }

    [Fact]
    public void KL_one_is_one_statement_with_one_key_lookup()
    {
        var st = Assert.Single(PlanXmlParser.Parse(Fixture("KL-one")).StatementPlans);
        Assert.Equal("Key Lookup", Assert.Single(st.Lookups).Operator);
    }

    /// <summary>T3-9: the group's columns in plan order (ColumnGroup by ColumnGroup), with their usage, its impact and its
    /// table, brackets removed.</summary>
    [Theory]
    [InlineData("MI-one", "74.0426")]
    [InlineData("MI-one-2017", "74.039")]
    public void MI_one_names_the_table_the_impact_and_the_columns_in_plan_order(string name, string impact)
    {
        var st = Assert.Single(PlanXmlParser.Parse(Fixture(name)).StatementPlans);
        Assert.Empty(st.Lookups);
        var g = Assert.Single(st.MissingIndexGroups);
        Assert.Equal((SeedDb, "dbo", "M"), (g.Database, g.Schema, g.Table));
        Assert.Equal((decimal?)decimal.Parse(impact, System.Globalization.CultureInfo.InvariantCulture), g.Impact);
        Assert.Equal(new[]
        {
            new SQLTriage.Data.Services.FixText.MissingIndexColumn("a", SQLTriage.Data.Services.FixText.IndexColumnUsage.Equality),
            new SQLTriage.Data.Services.FixText.MissingIndexColumn("b", SQLTriage.Data.Services.FixText.IndexColumnUsage.Inequality),
            new SQLTriage.Data.Services.FixText.MissingIndexColumn("c", SQLTriage.Data.Services.FixText.IndexColumnUsage.Include),
            new SQLTriage.Data.Services.FixText.MissingIndexColumn("d", SQLTriage.Data.Services.FixText.IndexColumnUsage.Include),
        }, g.Columns);
    }

    [Fact]
    public void KL_decoy_has_both_signals_only_in_its_statement_text_and_is_neither()
    {
        var raw = Fixture("KL-decoy");
        // Control: the strings the T-SQL matches are in the document, escaped inside StatementText.
        Assert.Contains("Lookup=&quot;1&quot;", raw);
        Assert.Contains("&lt;MissingIndexGroup ", raw);
        Assert.Empty(PlanXmlParser.Parse(raw).StatementPlans);
    }

    /// <summary>C3-05 for Lookup: a showplan boolean is true for 1 and true (any case), false for anything else.</summary>
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    public void Lookup_is_read_as_a_showplan_boolean(string value, bool expected)
    {
        var doc = XDocument.Parse(Fixture("KL-one"));
        doc.Descendants(Ns + "IndexScan").Single(e => e.Attribute("Lookup") != null).SetAttributeValue("Lookup", value);
        var lookups = PlanXmlParser.Parse(doc.ToString(SaveOptions.DisableFormatting)).StatementPlans.SelectMany(s => s.Lookups);
        Assert.Equal(expected, lookups.Any());
    }

    /// <summary>The older fixtures: P02's own key lookup (an OLD2017 estimated plan) is read as one statement with one lookup;
    /// PW-nostats and PW-two each carry one missing-index group; the rest carry neither signal.</summary>
    [Theory]
    [InlineData("P02", 1, 0)]
    [InlineData("P06", 0, 0)]
    [InlineData("P07", 0, 0)]
    [InlineData("P12a", 0, 0)]
    [InlineData("P12b", 0, 0)]
    [InlineData("P13", 0, 0)]
    [InlineData("P14", 0, 0)]
    [InlineData("PW-crossjoin", 0, 0)]
    [InlineData("PW-nostats", 0, 1)]
    [InlineData("PW-two", 0, 1)]
    public void The_older_fixtures_carry_the_lookups_and_groups_their_text_holds(string name, int lookups, int groups)
    {
        var s = PlanXmlParser.Parse(Fixture(name)).StatementPlans;
        Assert.Equal(lookups, s.Sum(x => x.Lookups.Count));
        Assert.Equal(groups, s.Sum(x => x.MissingIndexGroups.Count));
        // The control: the raw text holds exactly as many lookup booleans and group elements.
        var raw = Fixture(name);
        Assert.Equal(lookups, CountOf(raw, "Lookup=\"1\""));
        Assert.Equal(groups, CountOf(raw, "<MissingIndexGroup "));
    }

    private static int CountOf(string text, string needle)
    {
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
