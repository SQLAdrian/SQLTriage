/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane bundle-alerts-small M1. INVARIANT: no shipped alert searches plan TEXT; implicit_column_conversions reads the
/// showplan XML structurally and keeps its value (the percent of its TOP (50) CPU plans that carry a Seek Plan convert
/// warning), and when it fires its subject names the converted column and the top query, read by the SHARED
/// <see cref="PlanXmlParser"/> (AlertSubjectResolver.PlanConvertSubject).
/// </summary>
public sealed class AlertSubjectPlanConvertTests
{
    private readonly ITestOutputHelper _out;
    public AlertSubjectPlanConvertTests(ITestOutputHelper output) => _out = output;

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PlanProbe", name + ".sqlplan"));

    private static string OneSpace(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static List<(string Id, string Query)> ShippedQueries()
    {
        var text = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(text), "HARNESS: the embedded alert catalogue could not be read.");
        var list = JsonNode.Parse(text!)!["alerts"]!.AsArray()
            .Select(n => (n!["id"]!.GetValue<string>(), n["query"]?.GetValue<string>() ?? ""))
            .ToList();
        Assert.True(list.Count > 0, "HARNESS: the embedded alert catalogue has no alerts.");
        return list;
    }

    [Fact]
    public void The_fixture_plan_names_the_converted_column_and_the_top_query()
    {
        var rows = new[]
        {
            new AlertSubjectResolver.PlanConvertRow(900, "sqlt_load_shop", null,
                "SELECT /*sqlt_load:P02*/ CustomerId, Name FROM dbo.Customers WHERE CustomerCode = @code", Fixture("P02")),
        };
        var subject = AlertSubjectResolver.PlanConvertSubject(rows);
        Assert.NotNull(subject);
        _out.WriteLine(subject!.Sentence);
        var row = Assert.Single(subject.Objects);
        Assert.Equal("sqlt_load_shop.dbo.Customers.CustomerCode", row.Label);
        Assert.Equal("query-plan", row.Kind);
        Assert.Contains("nvarchar(20)", row.Reason);
        Assert.Contains("sqlt_load_shop.dbo.Customers.CustomerCode", subject.Sentence);
        Assert.Contains("statement: sqlt_load_shop ad hoc \"SELECT /*sqlt_load:P02*/", subject.Sentence);
    }

    [Fact]
    public void The_hottest_plan_names_the_top_query_and_an_unreadable_plan_is_skipped()
    {
        var rows = new[]
        {
            new AlertSubjectResolver.PlanConvertRow(10, "cold", null, "SELECT cold", Fixture("P02")),
            new AlertSubjectResolver.PlanConvertRow(5000, "hot", "dbo.usp_hot", "SELECT hot", Fixture("P02")),
            new AlertSubjectResolver.PlanConvertRow(9000, "big", null, "SELECT big", null),           // over the size cap
            new AlertSubjectResolver.PlanConvertRow(8000, "bad", null, "SELECT bad", "<not-a-plan/>"),
        };
        var subject = AlertSubjectResolver.PlanConvertSubject(rows);
        Assert.NotNull(subject);
        Assert.Single(subject!.Objects);   // the same column in two plans is one row
        Assert.Contains("statement: hot.dbo.usp_hot \"SELECT /*sqlt_load:P02*/", subject.Sentence);
    }

    [Fact]
    public void No_plan_with_a_column_gives_no_subject()
    {
        Assert.Null(AlertSubjectResolver.PlanConvertSubject(Array.Empty<AlertSubjectResolver.PlanConvertRow>()));
        Assert.Null(AlertSubjectResolver.PlanConvertSubject(new[] { new AlertSubjectResolver.PlanConvertRow(1, null, null, null, null) }));
    }

    [Fact]
    public void The_catalogue_resolves_the_alert_with_the_plan_convert_key()
    {
        var e = AlertSubjectCatalogue.EntryFor("implicit_column_conversions");
        Assert.NotNull(e);
        Assert.Equal(AlertSubjectResolverKey.PlanConvert, e!.Resolver);
        Assert.True(AlertSubjectResolver.Implements(AlertSubjectResolverKey.PlanConvert));
    }

    [Fact]
    public void The_resolver_reads_the_alerts_own_sample_structurally_with_the_shared_caps()
    {
        var alert = ShippedQueries().Single(a => a.Id == "implicit_column_conversions").Query;
        const string sample = "SELECT TOP (50) qs.plan_handle, SUM(qs.total_worker_time) AS cpu FROM sys.dm_exec_query_stats qs GROUP BY qs.plan_handle ORDER BY cpu DESC";
        Assert.Contains(sample, OneSpace(alert));
        Assert.Contains(sample, OneSpace(AlertSubjectResolver.PlanConvertSql));
        const string warning = "exist('//p:PlanAffectingConvert[@ConvertIssue=\"Seek Plan\"]') = 1";
        Assert.Contains(warning, alert);
        Assert.Contains(warning, AlertSubjectResolver.PlanConvertSql);
        Assert.Contains("<= " + PlanCacheReader.MaxPlanBytes + " THEN", AlertSubjectResolver.PlanConvertSql);
        Assert.Contains(MonitoringStatementRule.IsMonitoring, AlertSubjectResolver.PlanConvertSql);
    }

    /// <summary>
    /// TRIPWIRE, not the guarantee: this scans CHARACTERS of every shipped alert query for a cast of a plan column to
    /// text (CAST(... query_plan AS [N]VARCHAR ...) or CONVERT([N]VARCHAR(...), ... query_plan)). A plan read written
    /// another way passes it; the structural reads above are the guarantee for implicit_column_conversions.
    /// </summary>
    [Fact]
    public void No_shipped_alert_searches_plan_text()
    {
        var castToText = new Regex(@"query_plan\s+AS\s+N?VARCHAR|CONVERT\s*\(\s*N?VARCHAR\s*\([^)]*\)\s*,\s*[\w.\[\]]*query_plan", RegexOptions.IgnoreCase);
        var queries = ShippedQueries();
        var offenders = queries.Where(q => castToText.IsMatch(q.Query)).Select(q => q.Id).ToList();
        _out.WriteLine($"alerts scanned {queries.Count}");
        Assert.True(offenders.Count == 0, "Alerts that search plan TEXT (read the showplan XML with XQuery instead): " + string.Join(", ", offenders));
    }

    [Fact]
    public void Multi_statement_plan_names_the_converting_statement_and_not_the_first_statement()
    {
        var rows = new[]
        {
            new AlertSubjectResolver.PlanConvertRow(900, "sqlt_load_shop", null,
                "DECLARE @code nvarchar(20) = N'ABC-0000123'; ", Fixture("P02")),
        };
        var subject = AlertSubjectResolver.PlanConvertSubject(rows);
        Assert.NotNull(subject);
        Assert.Contains("statement: sqlt_load_shop ad hoc \"SELECT /*sqlt_load:P02*/", subject!.Sentence);
        Assert.DoesNotContain("DECLARE @code", subject.Sentence);
    }
}
