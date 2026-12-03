/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G, the store (meta BRIEF-2026-11-23-own-impact-part-g.md, critic
/// rulings C1-14 and C2-11): own_impact_hourly in a scratch governance-history.db through
/// <see cref="HistoricalPerformanceService.WriteOwnImpactHour"/> and <see cref="HistoricalPerformanceService.TryGetOwnImpactHours"/>.
/// Row S24 (a server name with a port, a comma and an instance is stored as configured) and I1/I6 (one row per server per hour).
/// </summary>
public sealed class OwnImpactStoreTests : IDisposable
{
    private static readonly DateTime H = new(2026, 11, 23, 5, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ois-" + Guid.NewGuid().ToString("N"));

    public OwnImpactStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private (HistoricalPerformanceService Store, string Db) NewStore()
    {
        var db = Path.Combine(_dir, $"gh-{Guid.NewGuid():N}.db");
        return (new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: db), db);
    }

    private static OwnImpactHourRow Measured(string server, DateTime hour, long computer = 12_300) => new(server, hour,
        OwnImpactMath.Measured, "service 9600", 360, 3590, false, OwnImpactMath.StateNormal, 400, computer, 15_000, 350, 1_540_000,
        1_900_000, 1_200_000, 42_000, 384, 1024, 3, 6, "[{\"hash\":\"0xAB\",\"text\":\"SELECT 1\",\"cpuMs\":4,\"execs\":2,\"reads\":20}]", 8);

    private static OwnImpactHourRow NotMeasured(string server, DateTime hour) => new(server, hour,
        OwnImpactMath.NotMeasured("SQL error 53"), "desktop 4242", 0, 0, true, OwnImpactMath.StateNormal,
        null, null, null, null, null, null, null, null, null, null, null, null, null);

    /// <summary>S24: a server whose name has a protocol, a port, a comma and an instance is stored and read back by the
    /// configured name; every column round-trips, nulls included (server_cpu_count, SB-11: 8 on the measured row, NULL on the
    /// not-measured one).</summary>
    [Theory]
    [InlineData(@"tcp:db01.corp.local,1433")]
    [InlineData(@"MSI\NEW2022")]
    [InlineData(@"tcp:db01,1433\SALES")]
    public void S24_a_server_name_with_a_port_comma_or_instance_round_trips(string server)
    {
        var (store, _) = NewStore();
        using var _store = store;
        Assert.True(store.WriteOwnImpactHour(Measured(server, H)));
        Assert.True(store.WriteOwnImpactHour(NotMeasured(server, H.AddHours(1))));
        var read = store.TryGetOwnImpactHours(server, H, H.AddHours(1));
        Assert.False(read.CouldNotRead);
        Assert.Equal(new[] { Measured(server, H), NotMeasured(server, H.AddHours(1)) }, read.Value);
        Assert.Equal(DateTimeKind.Utc, read.Value[0].HourUtc.Kind);
        Assert.Equal(8, read.Value[0].ServerCpuCount);
        Assert.Null(read.Value[1].ServerCpuCount);
        Assert.Empty(store.TryGetOwnImpactHours("db01", H, H.AddHours(1)).Value);
    }

    /// <summary>I1 / I6: one row per (server, hour): a second write of the same hour replaces its figures, never a second row.</summary>
    [Fact]
    public void One_row_per_server_per_hour()
    {
        var (store, db) = NewStore();
        using var _store = store;
        store.WriteOwnImpactHour(Measured("SRV", H, computer: 1));
        store.WriteOwnImpactHour(Measured("SRV", H, computer: 2) with { ServerCpuCount = 16 });
        store.WriteOwnImpactHour(Measured("SRV2", H, computer: 3));
        var replaced = Assert.Single(store.TryGetOwnImpactHours("SRV", H, H).Value);
        Assert.Equal(2, replaced.ComputerCpuMs);
        Assert.Equal(16, replaced.ServerCpuCount);   // SB-11: the upsert replaces server_cpu_count too
        using var c = SqliteCipherHelper.OpenEncrypted($"Data Source={db};Mode=ReadWriteCreate;Cache=Shared");
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT hour_utc, COUNT(*) FROM own_impact_hourly GROUP BY hour_utc";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("2026-11-23T05:00:00Z", r.GetString(0));   // CpuRingRecord.SecondKey of the hour's start (C2-11)
        Assert.Equal(2L, r.GetInt64(1));
        Assert.False(r.Read());
    }

    /// <summary>C1-14: the rows keep the store's hourly retention (90 days by default), purged in the same run as cpu_hourly.</summary>
    [Fact]
    public async Task The_hourly_retention_purges_old_rows()
    {
        var (store, _) = NewStore();
        using var _store = store;
        var now = H.AddDays(200);
        store.UtcNow = () => now;
        store.WriteOwnImpactHour(Measured("SRV", now.AddDays(-91)));
        store.WriteOwnImpactHour(Measured("SRV", now.AddDays(-89)));
        await store.RunRollupAsync(CancellationToken.None);
        var left = store.TryGetOwnImpactHours("SRV", now.AddDays(-100), now).Value;
        Assert.Equal(new[] { now.AddDays(-89) }, left.Select(r => r.HourUtc));
    }

    /// <summary>INV-H2: a read that fails says so (CouldNotRead), never an empty "nothing stored".</summary>
    [Fact]
    public void A_failed_read_is_could_not_read()
    {
        var (store, db) = NewStore();
        using var _store = store;
        store.WriteOwnImpactHour(Measured("SRV", H));
        using (var c = SqliteCipherHelper.OpenEncrypted($"Data Source={db};Mode=ReadWriteCreate;Cache=Shared"))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE own_impact_hourly;";
            cmd.ExecuteNonQuery();
        }
        var read = store.TryGetOwnImpactHours("SRV", H, H);
        Assert.True(read.CouldNotRead);
        Assert.Empty(read.Value);
        Assert.False(store.WriteOwnImpactHour(Measured("SRV", H)));
    }
}
