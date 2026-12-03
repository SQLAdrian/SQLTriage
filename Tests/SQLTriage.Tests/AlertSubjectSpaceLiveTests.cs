/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE LIVE PROOF of the two space resolvers (lane framework-m1-stage-a1-alert-rows), through the real
/// <see cref="AlertSubjectResolver"/>. Skipped unless armed.
///
/// <para><b>INVOCATION.</b> <c>SQLTRIAGE_A1_LIVE_NEW2022=lpc:MSI\NEW2022</c>: WRITES. It drops any leftover database named
/// <c>a1_sqlt_full_%</c> older than 6 hours, creates <c>a1_sqlt_full_&lt;random&gt;</c> with ONE 8 MB data file and FILEGROWTH 0 (so the
/// alert's denominator is the file's size), fills it past 90 percent, resolves database_space_full, and DROPS its own database (and any 6-hour leftovers) in a
/// <c>finally</c>. Never point it at a server where writes are not allowed. <c>SQLTRIAGE_A1_LIVE_OLD2017=lpc:MSI\OLD2017</c>:
/// READ-ONLY, the two space resolvers timed. The test pins no live number except the planted file's own reading
/// (above 85) and the deadline (under 3 s). This rig runs the Windows login as sysadmin, so least-privilege behaviour is
/// UNTESTED here.</para>
/// </summary>
public sealed class AlertSubjectSpaceLiveTests
{
    private const string New2022 = "SQLTRIAGE_A1_LIVE_NEW2022";
    private const string Old2017 = "SQLTRIAGE_A1_LIVE_OLD2017";
    private const string PlantPrefix = "a1_sqlt_full_";
    private const string PlantFile = "a1_sqlt_full_data";

    private readonly ITestOutputHelper _out;
    public AlertSubjectSpaceLiveTests(ITestOutputHelper output) => _out = output;

    private static ServerConnection Conn(string instance) => new()
    {
        Id = Guid.NewGuid().ToString(), ServerNames = instance, UseWindowsAuthentication = true,
        TrustServerCertificate = true, ConnectionTimeout = 10, IsEnabled = true,
    };

    private static AlertSubjectResolver Resolver() => new(
        async (cs, ct) => { var c = new SqlConnection(cs); await c.OpenAsync(ct); return ((IDbConnection)c, false); },
        (c, _, _) => c.Dispose(),
        NullLogger.Instance);

    private static string Cs(string instance, string db) => new SqlConnectionStringBuilder
    {
        DataSource = instance, InitialCatalog = db, IntegratedSecurity = true, TrustServerCertificate = true,
        ApplicationName = "a1-space-live", Pooling = false, ConnectTimeout = 10,
    }.ConnectionString;

    private static async Task Exec(string instance, string db, string sql, params (string Name, object Value)[] ps)
    {
        await using var c = new SqlConnection(Cs(instance, db));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> Scalar(string instance, string sql, params (string Name, object Value)[] ps)
    {
        await using var c = new SqlConnection(Cs(instance, "master"));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var r = await cmd.ExecuteScalarAsync();
        return r is DBNull ? null : r;
    }

    /// <summary>Drops this run's own planted database (<paramref name="own"/>, when given) and any <c>a1_sqlt_full_%</c> leftover older than 6 hours.</summary>
    private static Task DropPlanted(string instance, string? own = null) => Exec(instance, "master", @"
DECLARE @n SYSNAME, @sql NVARCHAR(MAX);
DECLARE d CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.databases
    WHERE name = @own
       OR (name LIKE N'a1\_sqlt\_full\_%' ESCAPE N'\' AND create_date < DATEADD(HOUR, -6, GETDATE()));
OPEN d; FETCH NEXT FROM d INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'ALTER DATABASE ' + QUOTENAME(@n) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@n) + N';';
    EXEC sys.sp_executesql @sql;
    FETCH NEXT FROM d INTO @n;
END
CLOSE d; DEALLOCATE d;", ("@own", (object?)own ?? DBNull.Value));

    private async Task<(AlertSubject? Subject, long Ms)> Timed(string alertId, string instance)
    {
        var alert = AdaptiveTestHarness.ShippedAlert(alertId);
        var sw = Stopwatch.StartNew();
        var subject = await Resolver().ResolveAsync(alert, Conn(instance), instance);
        sw.Stop();
        _out.WriteLine($"TIMING {instance} {alertId}: {sw.ElapsedMilliseconds} ms; {(subject == null ? "NO SUBJECT" : $"{subject.Objects.Count} rows of {subject.Total}: {subject.Sentence}")}");
        if (subject != null)
            _out.WriteLine("  message: " + AlertEvaluationService.ComposeAlertMessage(alert, instance, 95, FiringBasis.Fixed(alert.Thresholds!.Warning!.Value), "Warning", subject));
        return (subject, sw.ElapsedMilliseconds);
    }

    private async Task BothSpaceResolversAnswerInTime(string instance)
    {
        foreach (var id in new[] { "log_space_full", "database_space_full" })
        {
            var (subject, ms) = await Timed(id, instance);
            Assert.True(subject != null, $"{id} on {instance}: no subject within {ms} ms (fail-open: an error or the {AlertSubjectResolver.Deadline.TotalSeconds} s deadline)");
            Assert.True(ms < 3000, $"{id} on {instance}: {ms} ms, over 3 s");
            Assert.All(subject!.Objects, o => Assert.Equal(id == "log_space_full" ? "database" : "file", o.Kind));
        }
    }

    [LiveFact(New2022)]
    public async Task PlantedFullDataFile_isInTheUncappedRows_andTheSubjectIsTheirFirstFive_onNew2022()
    {
        var instance = LiveFactAttribute.RequireArmed(New2022);
        var name = PlantPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
        await DropPlanted(instance);
        try
        {
            await Exec(instance, "master", @"
DECLARE @p NVARCHAR(400) = CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS NVARCHAR(400)),
        @l NVARCHAR(400) = CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS NVARCHAR(400));
DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@n)
    + N' ON PRIMARY (NAME = N''a1_sqlt_full_data'', FILENAME = N''' + @p + @n + N'.mdf'', SIZE = 8MB, FILEGROWTH = 0)'
    + N' LOG ON (NAME = N''a1_sqlt_full_log'', FILENAME = N''' + @l + @n + N'_log.ldf'', SIZE = 8MB, FILEGROWTH = 8MB);'
    + N' ALTER DATABASE ' + QUOTENAME(@n) + N' SET RECOVERY SIMPLE;';
EXEC sys.sp_executesql @sql;", ("@n", name));
            await Exec(instance, name, @"
CREATE TABLE dbo.Fill (id INT IDENTITY PRIMARY KEY, pad CHAR(7000) NOT NULL DEFAULT 'x');
WHILE (SELECT CAST(FILEPROPERTY(name, 'SpaceUsed') AS FLOAT) * 100.0 / size FROM sys.database_files WHERE type = 0) <= 93.0
    INSERT dbo.Fill DEFAULT VALUES;");

            var alert = AdaptiveTestHarness.ShippedAlert("database_space_full");
            var spec = AlertSubjectResolver.WorstDatabaseSpecs["database_space_full"];
            var readings = await Resolver().ReadSpaceAsync(spec, Conn(instance), instance, CancellationToken.None);
            var rows = AlertSubjectResolver.WorstSpaceRows(spec, readings, alert.Thresholds?.Warning);
            _out.WriteLine($"{readings.Count} readings; {rows.Count} uncapped rows: " + string.Join(", ", rows.Select(r => $"{r.Label} {r.Measure}")));
            var planted = rows.Select((r, i) => (Row: r, Index: i)).SingleOrDefault(x => x.Row.Database == name && x.Row.Object == PlantFile);
            Assert.True(planted.Row != null, $"the planted file {name}.{PlantFile} is not in the uncapped rows");
            var measure = double.Parse(planted.Row!.Measure, CultureInfo.InvariantCulture);
            _out.WriteLine($"PLANTED {name}.{PlantFile}: {measure}% at index {planted.Index}; reason '{planted.Row.Reason}'");
            Assert.True(measure > 85, $"the planted file reads {measure}%, not above 85");

            var subject = AlertSubjectResolver.WorstSpaceSubject(spec, readings, alert.Thresholds?.Warning)!;
            Assert.Equal(rows.Take(OffenderContract.MaxOffenders).Select(r => r.Label), subject.Objects.Select(o => o.Label));
            Assert.Equal(rows.Count, subject.Total);

            // End to end through ResolveAsync (its own read, so other files may have moved; the planted one is static).
            var (live, ms) = await Timed("database_space_full", instance);
            Assert.True(live != null, $"ResolveAsync gave no subject in {ms} ms");
            if (planted.Index < OffenderContract.MaxOffenders)
                Assert.Contains(live!.Objects, o => o.Database == name && o.Object == PlantFile);
            Assert.True(ms < 3000, $"{ms} ms");
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await DropPlanted(instance, name);
            _out.WriteLine($"dropped {PlantPrefix}% on {instance}");
        }
    }

    [LiveFact(New2022)]
    public async Task DropPlanted_leavesAYoungForeignPlant_onNew2022()
    {
        var instance = LiveFactAttribute.RequireArmed(New2022);
        var foreign = PlantPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
        try
        {
            await Exec(instance, "master", @"
DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@n) + N';';
EXEC sys.sp_executesql @sql;", ("@n", foreign));
            Assert.NotNull(await Scalar(instance, "SELECT DB_ID(@n);", ("@n", foreign)));

            await DropPlanted(instance);

            Assert.NotNull(await Scalar(instance, "SELECT DB_ID(@n);", ("@n", foreign)));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await DropPlanted(instance, foreign);
        }
    }

    [LiveFact(New2022)]
    public async Task SpaceResolvers_nameRows_within3s_onNew2022()
        => await BothSpaceResolversAnswerInTime(LiveFactAttribute.RequireArmed(New2022));

    [LiveFact(Old2017)]
    public async Task SpaceResolvers_nameRows_within3s_onOld2017_readOnly()
        => await BothSpaceResolversAnswerInTime(LiveFactAttribute.RequireArmed(Old2017));
}
