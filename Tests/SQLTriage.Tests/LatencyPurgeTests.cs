/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage B (lane service-first-U2, 2026-09-29): the stored zeros go, once ────────────────────
//
// Before INV-D2 the three latency alerts stored a 0 ms sample for every window with no I/O, and
// long_running_query stored background waits and its own request (E25). Those samples measure something
// the alerts no longer measure, so AlertBaselineService.StartAsync discards them exactly once per database,
// under the dated marker purge-latency-no-io-samples-2026-09-28, the same shape as the 2026-08-23
// cumulative purge. Driven through the REAL StartAsync (with learning OFF, which proves the purge runs
// before the enabled check) over a cache database of the test's own.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class LatencyPurgeTests : IDisposable
{
    private readonly AdaptiveTestHarness _h = new();
    public void Dispose() => _h.Dispose();

    private static readonly string[] Purged = { "disk_latency_read", "disk_latency_write", "io_stall_time", "long_running_query" };
    private const string Kept = "cpu_sql_usage";

    [Fact]
    public async Task PurgesOnceUnderItsMarker()
    {
        Assert.Equal(Purged, AlertBaselineService.LatencyNoIoPurgeIds);

        using var baseline = _h.NewBaseline(out _, enabled: false);
        var cache = _h.BaselineCache!;
        foreach (var id in Purged) Insert(cache, id);
        Insert(cache, Kept);

        await baseline.StartAsync();
        foreach (var id in Purged) Assert.True(Count(cache, id) == 0, $"{id}: the first start must discard its stored samples");
        Assert.True(Count(cache, Kept) > 0, $"{Kept}: an alert whose measurement did not change keeps its samples");

        // Samples recorded after the upgrade are the new measurement: a second start leaves them alone.
        foreach (var id in Purged) Insert(cache, id);
        await baseline.StartAsync();
        foreach (var id in Purged) Assert.True(Count(cache, id) > 0, $"{id}: the second start must not purge again (the marker is claimed)");
    }

    private static void Insert(liveQueriesCacheStore cache, string alertId)
    {
        using var conn = cache.CreateExternalConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"INSERT INTO alert_baseline_samples
            (alert_id, server_name, sampled_at, value, hour_of_day, day_of_week, fetched_at)
            VALUES (@a, @s, @t, 0, 0, 0, @t)";
        cmd.Parameters.AddWithValue("@a", alertId);
        cmd.Parameters.AddWithValue("@s", AdaptiveTestHarness.Server);
        cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.AddTicks(Guid.NewGuid().GetHashCode() & 0xFFFF).ToString("o", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private static long Count(liveQueriesCacheStore cache, string alertId)
    {
        using var conn = cache.CreateExternalConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM alert_baseline_samples WHERE alert_id = @a";
        cmd.Parameters.AddWithValue("@a", alertId);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
