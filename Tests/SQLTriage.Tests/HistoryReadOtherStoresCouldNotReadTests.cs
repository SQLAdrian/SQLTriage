/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Capacity;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-H2 proof across all 9 remaining non-licensing encrypted history stores converted in
/// wave7-queue-fixes: a healthy empty database reads as empty (<c>CouldNotRead == false</c>),
/// a foreign-key encrypted database reads as refused (<c>CouldNotRead == true</c>,
/// <c>StoreRefused == true</c>, <c>NoteText == HistoryRead.StoreRefusedText</c>), and a
/// damaged store returns <c>CouldNotRead == true</c>, <c>StoreRefused == false</c>,
/// <c>NoteText == HistoryRead.CouldNotReadText</c>.
/// </summary>
public sealed class HistoryReadOtherStoresCouldNotReadTests : IDisposable
{
    private readonly string _root;
    private readonly List<IDisposable> _owned = new();

    public HistoryReadOtherStoresCouldNotReadTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hrost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var d in _owned)
        {
            try { d.Dispose(); } catch { /* cleanup */ }
        }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* cleanup */ }
    }

    private string DbPath(string name)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    private T Own<T>(T instance)
    {
        if (instance is IDisposable d) _owned.Add(d);
        return instance;
    }

    private static void DropTableAfterInit(string path, string tableName)
    {
        SqliteConnection.ClearAllPools();
        using var conn = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWrite;Cache=Shared");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DROP TABLE IF EXISTS [{tableName}];";
        cmd.ExecuteNonQuery();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// K7, W7-12 (lane antigravity-waves-1-7-land): a reader that throws after N rows hands its half-filled
    /// collection to <c>HistoryRead.Failed</c>. The failed read must carry a NEW empty collection, never those N rows,
    /// so a caller that reads <c>Value</c> without the flag cannot show a partial result as the whole history.
    /// RED on the base: <c>Value</c> was the reader's own list.
    /// </summary>
    [Fact]
    public void A_failed_read_never_carries_the_rows_read_before_the_failure()
    {
        var ex = new InvalidOperationException("the read failed after two rows");

        var halfFilled = new List<int> { 1, 2 };
        var list = HistoryRead.Failed(halfFilled, ex);
        Assert.True(list.CouldNotRead);
        Assert.Empty(list.Value);
        Assert.NotSame(halfFilled, list.Value);
        Assert.Equal(2, halfFilled.Count);   // the reader's own list is not emptied behind its back

        var table = new DataTable();
        table.Columns.Add("c", typeof(int));
        table.Rows.Add(1);
        var tableRead = HistoryRead.Failed(table, ex);
        Assert.Empty(tableRead.Value.Rows);
        Assert.Single(tableRead.Value.Columns);   // the columns stay, so a grid bound to it still renders
        Assert.NotSame(table, tableRead.Value);

        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["A"] = 1 };
        var dictRead = HistoryRead.Failed(dict, ex);
        Assert.Empty(dictRead.Value);
        Assert.NotSame(dict, dictRead.Value);
        dictRead.Value["a"] = 1;
        Assert.True(dictRead.Value.ContainsKey("A"), "the new empty dictionary keeps the comparer");

        var set = new HashSet<string>(StringComparer.Ordinal) { "x" };
        Assert.Empty(HistoryRead.Failed(set, ex).Value);

        // The overload that takes an already classified failure obeys the same rule.
        Assert.Empty(HistoryRead<List<int>>.Failed(new List<int> { 9 }, storeRefused: false).Value);

        // A scalar, a null and an already empty collection pass through unchanged.
        Assert.Equal(0, HistoryRead.Failed(0, ex).Value);
        Assert.False(HistoryRead.Failed(false, ex).Value);
        Assert.Null(HistoryRead<string?>.Failed(null, storeRefused: true).Value);
        var empty = new List<int>();
        Assert.Same(empty, HistoryRead.Failed(empty, ex).Value);
    }

    private static void AssertHealthyEmpty<T>(HistoryRead<T> read)
    {
        Assert.False(read.CouldNotRead);
        Assert.False(read.StoreRefused);
        Assert.Null(read.NoteText);
    }

    private static void AssertRefused<T>(HistoryRead<T> read)
    {
        Assert.True(read.CouldNotRead);
        Assert.True(read.StoreRefused);
        Assert.Equal(HistoryRead.StoreRefusedText, read.NoteText);
    }

    private static void AssertCouldNotReadNotRefused<T>(HistoryRead<T> read)
    {
        Assert.True(read.CouldNotRead);
        Assert.False(read.StoreRefused);
        Assert.Equal(HistoryRead.CouldNotReadText, read.NoteText);
    }

    [Fact]
    public async Task PerformanceBaselineService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("gov-healthy.db");
        var hpsHealthy = Own(new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: healthyPath));
        var svcHealthy = Own(new PerformanceBaselineService(NullLogger<PerformanceBaselineService>.Instance, hpsHealthy, healthyPath));

        var baselineEmpty = svcHealthy.GetBaseline("SRV1", "PAGEIOLATCH_SH");
        var hasEmpty = svcHealthy.HasBaseline("SRV1", "PAGEIOLATCH_SH");
        AssertHealthyEmpty(baselineEmpty);
        Assert.Empty(baselineEmpty.Value);
        AssertHealthyEmpty(hasEmpty);
        Assert.False(hasEmpty.Value);
        var anomalyEmpty = await svcHealthy.DetectAnomaliesAsync("SRV1", "PAGEIOLATCH_SH", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        Assert.False(anomalyEmpty.ReadFailed);

        var refusedPath = DbPath("gov-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var hpsRefused = Own(new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: refusedPath));
        var svcRefused = Own(new PerformanceBaselineService(NullLogger<PerformanceBaselineService>.Instance, hpsRefused, refusedPath));

        var baselineRefused = svcRefused.GetBaseline("SRV1", "PAGEIOLATCH_SH");
        var hasRefused = svcRefused.HasBaseline("SRV1", "PAGEIOLATCH_SH");
        AssertRefused(baselineRefused);
        Assert.Empty(baselineRefused.Value);
        AssertRefused(hasRefused);
        Assert.False(hasRefused.Value);
        var anomalyRefused = await svcRefused.DetectAnomaliesAsync("SRV1", "PAGEIOLATCH_SH", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        Assert.True(anomalyRefused.ReadFailed);

        DropTableAfterInit(healthyPath, "performance_baselines");
        var baselineDamaged = svcHealthy.GetBaseline("SRV1", "PAGEIOLATCH_SH");
        AssertCouldNotReadNotRefused(baselineDamaged);
        AssertCouldNotReadNotRefused(svcHealthy.HasBaseline("SRV1", "PAGEIOLATCH_SH"));
    }

    [Fact]
    public void WaitStatsHistoryService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("wait-healthy.db");
        var healthy = Own(new WaitStatsHistoryService(NullLogger<WaitStatsHistoryService>.Instance, 7, null, healthyPath));
        var emptyRead = healthy.GetWindowTotals("SRV1", 60);
        AssertHealthyEmpty(emptyRead);
        Assert.Null(emptyRead.Value);

        var refusedPath = DbPath("wait-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new WaitStatsHistoryService(NullLogger<WaitStatsHistoryService>.Instance, 7, null, refusedPath));
        var refusedRead = refused.GetWindowTotals("SRV1", 60);
        AssertRefused(refusedRead);
        Assert.Null(refusedRead.Value);

        DropTableAfterInit(healthyPath, "wait_stats_history");
        var damagedRead = healthy.GetWindowTotals("SRV1", 60);
        AssertCouldNotReadNotRefused(damagedRead);
        Assert.Null(damagedRead.Value);
    }

    [Fact]
    public void UptimeTrackerService_distinguishes_healthy_from_refused_and_broken()
    {
        var healthyPath = DbPath("uptime-healthy.db");
        var healthy = Own(new UptimeTrackerService(NullLogger<UptimeTrackerService>.Instance, false, healthyPath));
        var healthyRead = healthy.GetUptimePercent(DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
        AssertHealthyEmpty(healthyRead);

        var refusedPath = DbPath("uptime-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new UptimeTrackerService(NullLogger<UptimeTrackerService>.Instance, false, refusedPath));
        var refusedRead = refused.GetUptimePercent(DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
        AssertRefused(refusedRead);
        Assert.Equal(0.0, refusedRead.Value);

        DropTableAfterInit(healthyPath, "uptime_events");
        var damagedRead = healthy.GetUptimePercent(DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
        AssertCouldNotReadNotRefused(damagedRead);
        Assert.Equal(0.0, damagedRead.Value);
    }

    [Fact]
    public void ConsolidationHistoryStore_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("consol-healthy.db");
        var healthy = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, healthyPath);
        AssertHealthyEmpty(healthy.GetServerSummaries());
        AssertHealthyEmpty(healthy.GetConfig("sample_mode"));
        AssertHealthyEmpty(healthy.GetServerCollectionFlags());

        var refusedPath = DbPath("consol-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, refusedPath);
        AssertRefused(refused.GetServerSummaries());
        AssertRefused(refused.GetConfig("sample_mode"));
        AssertRefused(refused.GetServerCollectionFlags());

        DropTableAfterInit(healthyPath, "consolidation_samples");
        DropTableAfterInit(healthyPath, "consolidation_collector_config");
        DropTableAfterInit(healthyPath, "consolidation_server_collection");
        AssertCouldNotReadNotRefused(healthy.GetServerSummaries());
        AssertCouldNotReadNotRefused(healthy.GetConfig("sample_mode"));
        AssertCouldNotReadNotRefused(healthy.GetServerCollectionFlags());
    }

    [Fact]
    public async Task ServerConfigBaselineService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("scb-healthy.db");
        var healthy = Own(new ServerConfigBaselineService(NullLogger<ServerConfigBaselineService>.Instance, dbPath: healthyPath));
        var listEmpty = await healthy.GetBaselinesAsync("SRV1");
        var loadEmpty = await healthy.LoadBaselineAsync(1);
        var saEmpty = await healthy.LoadSurfaceAreaBaselineAsync(1);
        AssertHealthyEmpty(listEmpty);
        Assert.Empty(listEmpty.Value);
        AssertHealthyEmpty(loadEmpty);
        Assert.Null(loadEmpty.Value);
        AssertHealthyEmpty(saEmpty);
        Assert.Null(saEmpty.Value);

        var refusedPath = DbPath("scb-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new ServerConfigBaselineService(NullLogger<ServerConfigBaselineService>.Instance, dbPath: refusedPath));
        AssertRefused(await refused.GetBaselinesAsync("SRV1"));
        AssertRefused(await refused.LoadBaselineAsync(1));
        AssertRefused(await refused.LoadSurfaceAreaBaselineAsync(1));

        DropTableAfterInit(healthyPath, "server_config_baselines");
        DropTableAfterInit(healthyPath, "server_surface_area_baselines");
        AssertCouldNotReadNotRefused(await healthy.GetBaselinesAsync("SRV1"));
        AssertCouldNotReadNotRefused(await healthy.LoadBaselineAsync(1));
        AssertCouldNotReadNotRefused(await healthy.LoadSurfaceAreaBaselineAsync(1));
    }

    [Fact]
    public void ScheduledTaskHistoryService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("tasks-healthy.db");
        var healthy = Own(new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance, 90, healthyPath));
        var recentEmpty = healthy.GetRecentExecutions();
        var byTaskEmpty = healthy.GetExecutionsByTask("task-1");
        var lastEmpty = healthy.GetLastExecution("task-1");
        AssertHealthyEmpty(recentEmpty);
        Assert.Empty(recentEmpty.Value);
        AssertHealthyEmpty(byTaskEmpty);
        Assert.Empty(byTaskEmpty.Value);
        AssertHealthyEmpty(lastEmpty);
        Assert.Null(lastEmpty.Value);

        var refusedPath = DbPath("tasks-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance, 90, refusedPath));
        AssertRefused(refused.GetRecentExecutions());
        AssertRefused(refused.GetExecutionsByTask("task-1"));
        AssertRefused(refused.GetLastExecution("task-1"));

        DropTableAfterInit(healthyPath, "task_executions");
        AssertCouldNotReadNotRefused(healthy.GetRecentExecutions());
        AssertCouldNotReadNotRefused(healthy.GetExecutionsByTask("task-1"));
        AssertCouldNotReadNotRefused(healthy.GetLastExecution("task-1"));
    }

    [Fact]
    public async Task ChangedObjectsService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("changed-healthy.db");
        var healthy = Own(new ChangedObjectsService(NullLogger<ChangedObjectsService>.Instance, healthyPath));
        var emptyRead = await healthy.GetChangesAsync();
        AssertHealthyEmpty(emptyRead);
        Assert.Empty(emptyRead.Value);

        var refusedPath = DbPath("changed-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new ChangedObjectsService(NullLogger<ChangedObjectsService>.Instance, refusedPath));
        AssertRefused(await refused.GetChangesAsync());

        DropTableAfterInit(healthyPath, "object_change_log");
        AssertCouldNotReadNotRefused(await healthy.GetChangesAsync());
    }

    [Fact]
    public async Task BlockingHistoryService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("blocking-healthy.db");
        var healthy = Own(new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, 30, healthyPath));
        var from = DateTime.UtcNow.AddHours(-24);
        var to = DateTime.UtcNow;

        var evEmpty = await healthy.GetEventsAsync("SRV1", from, to);
        var offEmpty = await healthy.GetTopOffendersAsync("SRV1", from);
        var dlEmpty = await healthy.GetDeadlocksAsync("SRV1", from, to);
        AssertHealthyEmpty(evEmpty);
        Assert.Empty(evEmpty.Value);
        AssertHealthyEmpty(offEmpty);
        Assert.Empty(offEmpty.Value);
        AssertHealthyEmpty(dlEmpty);
        Assert.Equal(0, dlEmpty.Value.Rows.Count);

        var refusedPath = DbPath("blocking-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, 30, refusedPath));
        AssertRefused(await refused.GetEventsAsync("SRV1", from, to));
        AssertRefused(await refused.GetTopOffendersAsync("SRV1", from));
        AssertRefused(await refused.GetDeadlocksAsync("SRV1", from, to));

        DropTableAfterInit(healthyPath, "blocking_events");
        DropTableAfterInit(healthyPath, "deadlock_events");
        AssertCouldNotReadNotRefused(await healthy.GetEventsAsync("SRV1", from, to));
        AssertCouldNotReadNotRefused(await healthy.GetTopOffendersAsync("SRV1", from));
        AssertCouldNotReadNotRefused(await healthy.GetDeadlocksAsync("SRV1", from, to));
    }

    [Fact]
    public void AlertHistoryService_distinguishes_empty_from_refused_and_broken()
    {
        var healthyPath = DbPath("alert-healthy.db");
        var healthy = Own(new AlertHistoryService(NullLogger<AlertHistoryService>.Instance, 365, null, healthyPath));
        var from = DateTime.UtcNow.AddDays(-7);
        var to = DateTime.UtcNow;

        AssertHealthyEmpty(healthy.GetActiveAlerts());
        AssertHealthyEmpty(healthy.GetAllActiveAlerts());
        AssertHealthyEmpty(healthy.GetRecentHistory());
        AssertHealthyEmpty(healthy.GetHistoryByDateRange(from, to));
        AssertHealthyEmpty(healthy.GetHistoryByAlert("cpu_high"));
        var countEmpty = healthy.GetActiveCount();
        AssertHealthyEmpty(countEmpty);
        Assert.Equal(0, countEmpty.Value);

        var refusedPath = DbPath("alert-refused.db");
        HistoryReadCouldNotReadTests.MakeForeignKeyStore(refusedPath);
        var refused = Own(new AlertHistoryService(NullLogger<AlertHistoryService>.Instance, 365, null, refusedPath));
        AssertRefused(refused.GetActiveAlerts());
        AssertRefused(refused.GetAllActiveAlerts());
        AssertRefused(refused.GetRecentHistory());
        AssertRefused(refused.GetHistoryByDateRange(from, to));
        AssertRefused(refused.GetHistoryByAlert("cpu_high"));
        AssertRefused(refused.GetActiveCount());

        DropTableAfterInit(healthyPath, "alert_history");
        AssertCouldNotReadNotRefused(healthy.GetActiveAlerts());
        AssertCouldNotReadNotRefused(healthy.GetAllActiveAlerts());
        AssertCouldNotReadNotRefused(healthy.GetRecentHistory());
        AssertCouldNotReadNotRefused(healthy.GetHistoryByDateRange(from, to));
        AssertCouldNotReadNotRefused(healthy.GetHistoryByAlert("cpu_high"));
        AssertCouldNotReadNotRefused(healthy.GetActiveCount());
    }
}
