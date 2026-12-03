/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Reading = SQLTriage.Data.Services.AlertSubjectResolver.SpaceReading;

namespace SQLTriage.Tests;

/// <summary>
/// The row builder of the two space resolvers (lane framework-m1-stage-a1-alert-rows): the rows are the readings ABOVE
/// the alert's warning threshold (its operator is greater_than, critic C8), worst first, ties by label (ordinal, ignore
/// case); none above it (a learned or trend fire) gives the single worst; the subject carries the first
/// <see cref="OffenderContract.MaxOffenders"/> and Total counts them all. The SQL half is proved by
/// WorstDatabaseResolverSqlCensusTests (structure) and AlertSubjectSpaceLiveTests (live).
/// </summary>
public sealed class WorstSpaceRowsTests
{
    private static AlertSubjectResolver.WorstDatabaseSpec Log => AlertSubjectResolver.WorstDatabaseSpecs["log_space_full"];
    private static AlertSubjectResolver.WorstDatabaseSpec Data => AlertSubjectResolver.WorstDatabaseSpecs["database_space_full"];

    [Fact]
    public void Log_rowsAboveTheWarning_worstFirst_tiesByName_measureOneDecimalPercent()
    {
        var readings = new List<Reading>
        {
            new("small", null, 12.04), new("Beta", null, 91.26), new("alpha", null, 91.26), new("mid", null, 80.0), new("hot", null, 99.95),
        };
        var rows = AlertSubjectResolver.WorstSpaceRows(Log, readings, 80);
        Assert.Equal(new[] { "hot", "alpha", "Beta" }, rows.Select(r => r.Label));   // 80.0 is not > 80
        Assert.Equal(new[] { "100.0", "91.3", "91.3" }, rows.Select(r => r.Measure));
        Assert.All(rows, r => Assert.Equal(("database", "percent", "above the alert's warning threshold"), (r.Kind, r.Unit!, r.Reason)));
        var s = AlertSubjectResolver.WorstSpaceSubject(Log, readings, 80)!;
        Assert.Equal("Worst databases: hot 100.0%, alpha 91.3%, Beta 91.3%", s.Sentence);
        Assert.Equal(3, s.Total);
    }

    [Fact]
    public void NoneAboveTheWarning_givesTheSingleWorst()
    {
        var readings = new List<Reading> { new("a", null, 10), new("b", null, 40.54), new("c", null, 3) };
        var rows = AlertSubjectResolver.WorstSpaceRows(Log, readings, 80);
        var only = Assert.Single(rows);
        Assert.Equal(("b", "40.5", "worst reading"), (only.Label, only.Measure, only.Reason));   // one decimal, invariant culture
        Assert.Equal("Worst databases: b 40.5%", AlertSubjectResolver.WorstSpaceSubject(Log, readings, 80)!.Sentence);
    }

    [Fact]
    public void Data_rowsAreFiles_databaseAndLogicalName()
    {
        var readings = new List<Reading> { new("shop", "shop_data2", 95.0), new("shop", "shop_data", 88.04), new("hr", "hr_data", 50) };
        var rows = AlertSubjectResolver.WorstSpaceRows(Data, readings, 85);
        Assert.Equal(new[] { "shop.shop_data2", "shop.shop_data" }, rows.Select(r => r.Label));
        Assert.All(rows, r => Assert.Equal(("file", "shop", ""), (r.Kind, r.Database, r.Schema)));
        Assert.Equal("Fullest data files: shop.shop_data2 95.0%, shop.shop_data 88.0%", AlertSubjectResolver.WorstSpaceSubject(Data, readings, 85)!.Sentence);
    }

    [Fact]
    public void MoreThanMaxOffenders_theSubjectCarriesTheFirst_andTotalCountsAll()
    {
        var readings = Enumerable.Range(1, 8).Select(i => new Reading($"db{i}", null, 90 + i * 0.5)).ToList();
        var rows = AlertSubjectResolver.WorstSpaceRows(Log, readings, 80);
        Assert.Equal(8, rows.Count);
        var s = AlertSubjectResolver.WorstSpaceSubject(Log, readings, 80)!;
        Assert.Equal(OffenderContract.MaxOffenders, s.Objects.Count);
        Assert.Equal(8, s.Total);
        Assert.Equal(rows.Take(OffenderContract.MaxOffenders).Select(r => r.Label), s.Objects.Select(o => o.Label));
        Assert.Equal("Worst databases: db8 94.0%, db7 93.5%, db6 93.0%; +5 more", s.Sentence);
    }

    [Fact]
    public void NoWarningThreshold_listsEveryReading_asWorstReading()
    {
        var rows = AlertSubjectResolver.WorstSpaceRows(Log, new List<Reading> { new("a", null, 1), new("b", null, 2) }, null);
        Assert.Equal(new[] { "b", "a" }, rows.Select(r => r.Label));
        Assert.All(rows, r => Assert.Equal("worst reading", r.Reason));
    }

    [Fact]
    public void NothingRead_givesNoSubject_andUnusableReadingsAreSkipped()
    {
        Assert.Null(AlertSubjectResolver.WorstSpaceSubject(Log, new List<Reading>(), 80));
        Assert.Null(AlertSubjectResolver.WorstSpaceSubject(Log, new List<Reading> { new(" ", null, 95), new("x", null, double.NaN) }, 80));
        Assert.Null(AlertSubjectResolver.WorstSpaceSubject(Data, new List<Reading> { new("db", null, 95) }, 85));   // a file row needs its name
    }

    [Fact]
    public void TheSpecsCoverExactlyTheTwoSpaceAlerts_andTheCatalogueRoutesThemHere()
    {
        // Lane backup-overdue-alerts-measure-oldest-backup added three Flat (backup) specs; the space shape is still exactly
        // these two, and every spec of either shape routes here (the backup rows: WorstDatabaseRowsTests).
        Assert.Equal(new[] { "database_space_full", "log_space_full" }, AlertSubjectResolver.WorstDatabaseSpecs.Values
            .Where(s => s.Shape == AlertSubjectResolver.WorstDatabaseShape.SpaceLoop).Select(s => s.AlertId).OrderBy(k => k));
        foreach (var id in AlertSubjectResolver.WorstDatabaseSpecs.Keys)
        {
            var e = AlertSubjectCatalogue.EntryFor(id)!;
            Assert.Equal(AlertSubjectResolverKey.WorstDatabase, e.Resolver);
            Assert.False(string.IsNullOrWhiteSpace(e.Advice));
        }
        Assert.Equal(AlertSubjectKind.File, AlertSubjectCatalogue.EntryFor("database_space_full")!.Kind);
        Assert.Equal(AlertSubjectKind.Database, AlertSubjectCatalogue.EntryFor("log_space_full")!.Kind);
    }
}
