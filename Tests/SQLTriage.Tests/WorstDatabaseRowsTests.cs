/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Reading = SQLTriage.Data.Services.AlertSubjectResolver.SpaceReading;

namespace SQLTriage.Tests;

/// <summary>
/// The backup half of THE ONE worst-database row builder (<see cref="AlertSubjectResolver.WorstSpaceRows"/>; lane
/// backup-overdue-alerts-measure-oldest-backup, brief 2.3): rows above the warning threshold (greater_than), else the single
/// worst; worst first, ties by label (ordinal, ignore case); measure a whole number in the spec's unit (hours or minutes);
/// a database with n = 0 has no backup on record and reads "never", no unit, with the spec's own reason. The space half is
/// WorstSpaceRowsTests, unchanged. The SQL half is WorstDatabaseResolverSqlCensusTests.TheBackupResolverIsTheAlertsOwnQuery
/// (structure) and BackupOverdueLiveTests (live).
/// </summary>
public sealed class WorstDatabaseRowsTests
{
    private static AlertSubjectResolver.WorstDatabaseSpec Full => AlertSubjectResolver.WorstDatabaseSpecs["backup_full_overdue"];
    private static AlertSubjectResolver.WorstDatabaseSpec Diff => AlertSubjectResolver.WorstDatabaseSpecs["backup_diff_overdue"];
    private static AlertSubjectResolver.WorstDatabaseSpec Log => AlertSubjectResolver.WorstDatabaseSpecs["backup_log_overdue"];

    [Fact]
    public void Full_rowsAboveTheWarning_worstFirst_tiesByName_wholeHours()
    {
        var readings = new List<Reading>
        {
            new("fresh", null, 3, 9), new("Beta", null, 400, 2), new("alpha", null, 400, 5), new("edge", null, 168, 1), new("old", null, 2351, 2),
        };
        var rows = AlertSubjectResolver.WorstSpaceRows(Full, readings, 168);
        Assert.Equal(new[] { "old", "alpha", "Beta" }, rows.Select(r => r.Label));   // 168 is not > 168
        Assert.Equal(new[] { "2351", "400", "400" }, rows.Select(r => r.Measure));
        Assert.All(rows, r => Assert.Equal(("database", "hours", "above the alert's warning threshold"), (r.Kind, r.Unit!, r.Reason)));
        var s = AlertSubjectResolver.WorstSpaceSubject(Full, readings, 168)!;
        Assert.Equal("Worst databases: old 2351 hours, alpha 400 hours, Beta 400 hours", s.Sentence);
        Assert.Equal(3, s.Total);
    }

    [Theory]
    [InlineData("backup_full_overdue", "no backup on record")]
    [InlineData("backup_diff_overdue", "no backup on record")]
    [InlineData("backup_log_overdue", "no log backup on record")]
    public void NoBackupOnRecord_readsNever_noUnit_withTheSpecsReason(string id, string reason)
    {
        var spec = AlertSubjectResolver.WorstDatabaseSpecs[id];
        var sentinel = id == "backup_log_overdue" ? 99999 : 9999;
        var readings = new List<Reading> { new("nobackup", null, sentinel, 0), new("late", null, sentinel - 1, 3) };
        var rows = AlertSubjectResolver.WorstSpaceRows(spec, readings, 24);
        Assert.Equal(new[] { "nobackup", "late" }, rows.Select(r => r.Label));
        Assert.Equal(("never", (string?)null, reason), (rows[0].Measure, rows[0].Unit, rows[0].Reason));
        Assert.Equal((sentinel - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), rows[1].Measure);
        Assert.Equal("above the alert's warning threshold", rows[1].Reason);
        Assert.Equal(spec.Unit, rows[1].Unit);
        Assert.StartsWith("Worst databases: nobackup never, late ", AlertSubjectResolver.WorstSpaceSubject(spec, readings, 24)!.Sentence);
    }

    [Fact]
    public void Log_isMinutes_andNoneAboveTheWarning_givesTheSingleWorst()
    {
        var readings = new List<Reading> { new("a", null, 10, 4), new("b", null, 45, 7), new("c", null, 3, 1) };
        var only = Assert.Single(AlertSubjectResolver.WorstSpaceRows(Log, readings, 60));
        Assert.Equal(("b", "45", "minutes", "worst reading"), (only.Label, only.Measure, only.Unit!, only.Reason));
        Assert.Equal("Worst databases: b 45 minutes", AlertSubjectResolver.WorstSpaceSubject(Log, readings, 60)!.Sentence);
    }

    [Fact]
    public void Diff_isHours_andACountedRowKeepsItsNumber()
    {
        var row = Assert.Single(AlertSubjectResolver.WorstSpaceRows(Diff, new List<Reading> { new("d", null, 130, 1) }, 24));
        Assert.Equal(("130", "hours"), (row.Measure, row.Unit!));
    }

    [Fact]
    public void MoreThanMaxOffenders_theSubjectCarriesTheFirst_andTotalCountsAll()
    {
        var readings = Enumerable.Range(1, 8).Select(i => new Reading($"db{i}", null, 200 + i, i % 2)).ToList();
        var rows = AlertSubjectResolver.WorstSpaceRows(Full, readings, 168);
        Assert.Equal(8, rows.Count);
        var s = AlertSubjectResolver.WorstSpaceSubject(Full, readings, 168)!;
        Assert.Equal(OffenderContract.MaxOffenders, s.Objects.Count);
        Assert.Equal(8, s.Total);
        Assert.Equal(rows.Take(OffenderContract.MaxOffenders).Select(r => r.Label), s.Objects.Select(o => o.Label));
        Assert.Equal("Worst databases: db8 never, db7 207 hours, db6 never; +5 more", s.Sentence);
    }

    [Fact]
    public void ASpaceReadingWithACountOfZero_isStillAPercentage()
    {
        // The never mapping belongs to the backup specs only (NeverReason null for space), so space output cannot change.
        var row = Assert.Single(AlertSubjectResolver.WorstSpaceRows(AlertSubjectResolver.WorstDatabaseSpecs["log_space_full"],
            new List<Reading> { new("x", null, 91.26, 0) }, 80));
        Assert.Equal(("91.3", "percent"), (row.Measure, row.Unit!));
    }

    [Fact]
    public void TheBackupSpecsAreFlat_perDatabase_andTheCatalogueRoutesThemHereWithAdvice()
    {
        foreach (var spec in new[] { Full, Diff, Log })
        {
            Assert.Equal(AlertSubjectResolver.WorstDatabaseShape.Flat, spec.Shape);
            Assert.False(spec.PerFile);
            Assert.True(spec.HasCount);
            Assert.Equal("Worst databases: ", spec.Head);
            var e = AlertSubjectCatalogue.EntryFor(spec.AlertId)!;
            Assert.Equal((AlertSubjectKind.Database, AlertSubjectResolverKey.WorstDatabase), (e.Kind, e.Resolver));
        }
        Assert.Equal("Take a full backup of each database named, then fix the job or schedule that missed it.",
            AlertSubjectCatalogue.EntryFor("backup_full_overdue")!.Advice);
        Assert.Equal("Take a differential or full backup of each database named, then fix the job or schedule that missed it.",
            AlertSubjectCatalogue.EntryFor("backup_diff_overdue")!.Advice);
        Assert.Equal("Take a full backup of any database named that has none, then a log backup of each, then fix the log backup job.",
            AlertSubjectCatalogue.EntryFor("backup_log_overdue")!.Advice);
    }
}
