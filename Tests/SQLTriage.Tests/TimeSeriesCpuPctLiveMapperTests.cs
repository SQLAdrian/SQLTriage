/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// corr.cpu_pct, RUN LIVE THROUGH THE ONE ROW MAPPER (lane bundle-xe-ring-buffer-panels, I-3).
//
// Invariant: a panel that goes from 0 rows to real rows is proved through its LOADER, not by SQL row counts. corr.cpu_pct
// shipped from this lane at 576924c3 returning rows (the SQL was fine) that the loader could not map (it was wide), so
// a row count proved nothing. This test takes the corr.cpu_pct body from the shipped Config/dashboard-config.json (never a
// copy; TimeSeriesPanelShapeCensusTests.ShippedBodies is the walk), runs it on a live instance, and maps every row with
// TimeSeriesValueMapper.MapPoint, the mapper DynamicDashboard.MapTimeSeriesPoint and MetricHistoryCollectorService.MapPoint
// both call. It asserts at least one measured point for each of "SQL CPU %" and "Other CPU %", at most 60 of each (the
// newest 60 records), and that the newest point is recent (the TOP keeps the NEWEST records, gate finding G-F1).
//
// This class holds ONLY this LiveFact on purpose (brief v2 C5): lane-check fails a class whose every outcome is
// NotExecuted unless it is in -SkipOk, and this class is NOT in -SkipOk, so an unarmed lane-check run of it FAILS
// rather than passing by skipping.
//
// INVOCATION. Inert unless armed: set SQLTRIAGE_TIMESERIES_LIVE_INSTANCE to one instance reachable with Windows
// authentication, e.g. SQLTRIAGE_TIMESERIES_LIVE_INSTANCE=.\NEW2022 (the lane's box packet sets it for its lane-check run).
// READ-ONLY on the server: the shipped corr.cpu_pct batch on its own connection. It reads sys.dm_os_ring_buffers and
// sys.dm_os_sys_info and writes only its own table variables.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class TimeSeriesCpuPctLiveMapperTests
    {
        private const string InstanceVar = "SQLTRIAGE_TIMESERIES_LIVE_INSTANCE";

        private readonly ITestOutputHelper _out;
        public TimeSeriesCpuPctLiveMapperTests(ITestOutputHelper output) => _out = output;

        [LiveFact(InstanceVar)]
        public async Task The_shipped_cpu_pct_body_maps_through_the_shared_mapper_to_both_series()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var body = Assert.Single(TimeSeriesPanelShapeCensusTests.ShippedBodies(), b => b.PanelId == "corr.cpu_pct" && b.Field == "sqlServer");

            var cs = new SqlConnectionStringBuilder
            {
                DataSource = instance,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectTimeout = 10,
                ApplicationName = "SQLTriage-live-test",
            }.ConnectionString;

            var points = new List<TimeSeriesPoint>();
            var rows = 0;
            DateTime serverNow;
            await using (var cn = new SqlConnection(cs))
            {
                await cn.OpenAsync();
                await using (var now = new SqlCommand("SELECT GETDATE()", cn))
                    serverNow = (DateTime)(await now.ExecuteScalarAsync())!;
                await using var cmd = new SqlCommand(body.Sql, cn) { CommandTimeout = 60 };
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                {
                    rows++;
                    points.Add(TimeSeriesValueMapper.MapPoint(rd));
                }
            }

            var measured = points.Where(p => !double.IsNaN(p.Value)).ToList();
            var bySeries = measured.GroupBy(p => p.Series).ToDictionary(g => g.Key, g => g.ToList());
            _out.WriteLine($"{instance}: {rows} rows, {measured.Count} measured points; server now {serverNow:O}");
            foreach (var (series, list) in bySeries)
                _out.WriteLine($"  {series}: {list.Count} points, {list.Min(p => p.Time):O} .. {list.Max(p => p.Time):O}, values {list.Min(p => p.Value)}..{list.Max(p => p.Value)}");

            foreach (var series in new[] { "SQL CPU %", "Other CPU %" })
            {
                Assert.True(bySeries.ContainsKey(series), $"no measured point for series '{series}' (series seen: {string.Join(", ", bySeries.Keys)})");
                Assert.InRange(bySeries[series].Count, 1, 60);
            }
            Assert.Equal(new[] { "Other CPU %", "SQL CPU %" }, bySeries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
            Assert.All(measured, p => Assert.NotEqual(DateTime.MinValue, p.Time));
            // The ring records a scheduler-monitor sample about once a minute; the newest kept point must be close to now.
            var newest = measured.Max(p => p.Time);
            Assert.True(serverNow - newest < TimeSpan.FromMinutes(10),
                $"the newest point is {newest:O}, {(serverNow - newest).TotalMinutes:F1} min before the server's now: the body does not keep the newest records");
        }
    }
}
