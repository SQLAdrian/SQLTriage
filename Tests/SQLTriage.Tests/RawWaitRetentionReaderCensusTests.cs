/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Gate G1, shape row S25 (lane wait-history-five-minute-sums, fix round 1): both raw wait purges take their retention
/// from the ONE reader, <see cref="WaitStatsHistoryService.RawRetentionDaysFrom"/>, which reads
/// <see cref="WaitStatsHistoryService.RawRetentionKey"/> (Historical:RawWaitRetentionDays), and nothing reads the old key
/// Historical:RawRetentionDays, which every install made before this lane still holds at 14 in its own
/// config/appsettings.json. The callers are read from the product IL (STRUCTURE): the DI factory in
/// <see cref="ServiceCollectionExtensions"/> (HistoricalPerformanceService.PurgeAsync's number) and WaitStatsHistoryService's
/// constructor (PurgeOld's <c>_retentionDays</c>). The old-key half matches characters in product source, so it is a
/// TRIPWIRE: a key assembled from parts escapes it. The behaviour (an old config's 14 gives 7 in both purges) is
/// WaitHistoryCompactionTests.S25.
/// </summary>
[PinsNoProductNumber("pins no number: asserts that the callers of WaitStatsHistoryService.RawRetentionDaysFrom include "
    + "ServiceCollectionExtensions and WaitStatsHistoryService (a presence) and that no product source names the old key "
    + "(an emptiness), never a total.")]
public sealed class RawWaitRetentionReaderCensusTests
{
    private readonly ITestOutputHelper _out;
    public RawWaitRetentionReaderCensusTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Both_raw_wait_purges_read_the_retention_through_the_one_reader_and_nothing_reads_the_old_key()
    {
        var callers = U3IlGraph.Product()
            .CallersOf(m => m.DeclaringType == typeof(WaitStatsHistoryService) && m.Name == nameof(WaitStatsHistoryService.RawRetentionDaysFrom))
            .Select(x => U3IlGraph.Root(x.Owner.DeclaringType!)).Distinct().ToList();
        _out.WriteLine("RawRetentionDaysFrom callers: " + string.Join(", ", callers.Select(t => t.FullName)));
        Assert.Contains(typeof(ServiceCollectionExtensions), callers);
        Assert.Contains(typeof(WaitStatsHistoryService), callers);

        var readers = AppSettingsKeysAreReadTests.LoadProductSources(RawPassedScan.RepoRoot())
            .Where(f => f.Text.Contains("\"Historical:RawRetentionDays\"", StringComparison.Ordinal)).Select(f => f.RelativePath).ToList();
        Assert.True(readers.Count == 0, "the old raw retention key is still read: " + string.Join(", ", readers));
    }
}
