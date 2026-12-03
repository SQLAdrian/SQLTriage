/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE LIVE PROOF of I1 and I3 (lane backup-overdue-alerts-measure-oldest-backup, brief 4.1): the fixed backup alerts read
/// the time since the NEWEST backup, the pre-lane bodies read the age of the OLDEST retained row, and the backup resolvers
/// name a database with no backup on record as "never". Skipped unless armed.
///
/// <para><b>INVOCATION.</b> <c>SQLTRIAGE_BK_LIVE_NEW2022=lpc:MSI\NEW2022</c>: WRITES. It drops any leftover database named
/// <c>a1_sqlt_bk_%</c> or <c>a1_sqlt_bknone_%</c> older than 6 hours and deletes orphaned msdb backup history for those prefixes, creates <c>a1_sqlt_bk_&lt;random&gt;</c>
/// with RECOVERY FULL set explicitly, takes a real full, differential and log backup <c>TO DISK = N'NUL'</c> twice each,
/// then BACKDATES that database's own msdb.dbo.backupset rows: the two fulls and the two differentials to now-600 d and
/// now-500 d, the two logs to now-100 d and now-90 d (so it is the shipped query's FIRST row: 14400 h / 12000 h are above
/// the 9999 sentinel, 144000 / 129600 min above 99999). It creates <c>a1_sqlt_bknone_&lt;random&gt;</c> with no backup. In a
/// <c>finally</c> it drops both of its own databases (and any 6-hour leftovers) and runs msdb.dbo.sp_delete_database_backuphistory for them and any orphaned prefix rows. Never point it at a server
/// where writes are not allowed. This rig runs the Windows login as sysadmin, so least-privilege behaviour is UNTESTED
/// here. Assertions are on values and rows, never on the sentence (WorstShown = 3 and the box already holds 9999 rows).</para>
/// </summary>
public sealed class BackupOverdueLiveTests
{
    private const string New2022 = "SQLTRIAGE_BK_LIVE_NEW2022";
    private const string PlantPrefix = "a1_sqlt_bk_";
    private const string NonePrefix = "a1_sqlt_bknone_";
    private const string FixtureName = "prelane-backup-overdue-alerts-bb3e3c9c.json";

    private readonly ITestOutputHelper _out;
    public BackupOverdueLiveTests(ITestOutputHelper output) => _out = output;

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
        ApplicationName = "bk-overdue-live", Pooling = false, ConnectTimeout = 10,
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

    /// <summary>The first row's value of an alert query (ExecuteScalar reads the first column of the first row).</summary>
    private static async Task<long> FirstValue(string instance, string sql)
    {
        var v = await Scalar(instance, sql);
        Assert.True(v != null, "the alert query returned no row");
        return Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Drops this run's own planted databases (<paramref name="own1"/>, <paramref name="own2"/>) and any
    /// <c>a1_sqlt_bk_%</c> or <c>a1_sqlt_bknone_%</c> leftover older than 6 hours, then deletes msdb backup history for
    /// those own names and for any prefix-matching name whose database is already gone.
    /// Loop invariant: <c>DROP DATABASE</c> runs ONLY for (a) this run's own names (<c>@own1</c>, <c>@own2</c>), or
    /// (b) a name selected from <c>sys.databases</c> with the prefix AND <c>create_date &lt; DATEADD(HOUR, -6, GETDATE())</c>.
    /// A name that reaches the code only through <c>msdb.dbo.backupset</c> is NEVER passed to <c>DROP DATABASE</c>. Its
    /// history is deleted only when <c>DB_ID(name) IS NULL</c> (its own run has already dropped the database, or it was
    /// killed), or when it is one of this run's names.</summary>
    private static Task DropPlanted(string instance, string? own1 = null, string? own2 = null) => Exec(instance, "master", @"
DECLARE @n SYSNAME, @sql NVARCHAR(MAX);
DECLARE d CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.databases
    WHERE name IN (@own1, @own2)
       OR ((name LIKE N'a1\_sqlt\_bk\_%' ESCAPE N'\' OR name LIKE N'a1\_sqlt\_bknone\_%' ESCAPE N'\')
           AND create_date < DATEADD(HOUR, -6, GETDATE()));
OPEN d; FETCH NEXT FROM d INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF DB_ID(@n) IS NOT NULL
    BEGIN
        SET @sql = N'ALTER DATABASE ' + QUOTENAME(@n) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@n) + N';';
        EXEC sys.sp_executesql @sql;
    END
    FETCH NEXT FROM d INTO @n;
END
CLOSE d; DEALLOCATE d;

DECLARE h CURSOR LOCAL FAST_FORWARD FOR
    SELECT DISTINCT database_name FROM msdb.dbo.backupset
    WHERE (database_name LIKE N'a1\_sqlt\_bk\_%' ESCAPE N'\' OR database_name LIKE N'a1\_sqlt\_bknone\_%' ESCAPE N'\')
      AND (DB_ID(database_name) IS NULL OR database_name IN (@own1, @own2));
OPEN h; FETCH NEXT FROM h INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = @n;
    FETCH NEXT FROM h INTO @n;
END
CLOSE h; DEALLOCATE h;", ("@own1", (object?)own1 ?? DBNull.Value), ("@own2", (object?)own2 ?? DBNull.Value));

    private static string PrelaneQuery(string id)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Fixtures", FixtureName);
        var a = JsonNode.Parse(File.ReadAllText(path))!["alerts"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == id)!;
        return a["query"]!.GetValue<string>();
    }

    private static string AgeSql(string unit, string agg, string types) => $@"
SELECT DATEDIFF({unit}, {agg}(backup_finish_date), GETDATE()) FROM msdb.dbo.backupset
WHERE database_name = @n AND type IN ({types});";

    [LiveFact(New2022)]
    public async Task FixedAlertsReadTheNewestBackup_prelaneBodiesTheOldest_andNoBackupReadsNever_onNew2022()
    {
        var instance = LiveFactAttribute.RequireArmed(New2022);
        var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var planted = PlantPrefix + suffix;
        var none = NonePrefix + suffix;
        await DropPlanted(instance);
        try
        {
            await Exec(instance, "master", @"
DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@n) + N'; ALTER DATABASE ' + QUOTENAME(@n) + N' SET RECOVERY FULL;'
    + N' CREATE DATABASE ' + QUOTENAME(@m) + N'; ALTER DATABASE ' + QUOTENAME(@m) + N' SET RECOVERY FULL;';
EXEC sys.sp_executesql @sql;", ("@n", planted), ("@m", none));
            await Exec(instance, "master", @"
DECLARE @sql NVARCHAR(MAX) = N'BACKUP DATABASE ' + QUOTENAME(@n) + N' TO DISK = N''NUL'';'
    + N' BACKUP DATABASE ' + QUOTENAME(@n) + N' TO DISK = N''NUL'';'
    + N' BACKUP DATABASE ' + QUOTENAME(@n) + N' TO DISK = N''NUL'' WITH DIFFERENTIAL;'
    + N' BACKUP DATABASE ' + QUOTENAME(@n) + N' TO DISK = N''NUL'' WITH DIFFERENTIAL;'
    + N' BACKUP LOG ' + QUOTENAME(@n) + N' TO DISK = N''NUL'';'
    + N' BACKUP LOG ' + QUOTENAME(@n) + N' TO DISK = N''NUL'';';
EXEC sys.sp_executesql @sql;", ("@n", planted));
            await Exec(instance, "master", @"
DECLARE @now DATETIME = GETDATE();
WITH r AS (
    SELECT backup_start_date, backup_finish_date, type,
           ROW_NUMBER() OVER (PARTITION BY type ORDER BY backup_set_id) AS rn
    FROM msdb.dbo.backupset WHERE database_name = @n)
UPDATE r SET
    backup_start_date  = DATEADD(DAY, CASE WHEN type IN ('D', 'I') THEN CASE rn WHEN 1 THEN -600 ELSE -500 END ELSE CASE rn WHEN 1 THEN -100 ELSE -90 END END, @now),
    backup_finish_date = DATEADD(DAY, CASE WHEN type IN ('D', 'I') THEN CASE rn WHEN 1 THEN -600 ELSE -500 END ELSE CASE rn WHEN 1 THEN -100 ELSE -90 END END, @now);", ("@n", planted));

            var counts = await Scalar(instance, @"SELECT STRING_AGG(type + ':' + CAST(c AS VARCHAR(10)), ',') WITHIN GROUP (ORDER BY type)
FROM (SELECT type, COUNT(*) AS c FROM msdb.dbo.backupset WHERE database_name = @n GROUP BY type) x;", ("@n", planted));
            _out.WriteLine($"planted {planted}: backupset rows {counts}; no-backup {none}");
            Assert.Equal("D:2,I:2,L:2", counts as string);

            foreach (var (id, unit, newestTypes, oldTypes) in new[]
            {
                ("backup_full_overdue", "HOUR", "'D'", "'D'"),
                ("backup_diff_overdue", "HOUR", "'I', 'D'", "'I'"),
                ("backup_log_overdue", "MINUTE", "'L'", "'L'"),
            })
            {
                var newest = Convert.ToInt64(await Scalar(instance, AgeSql(unit, "MAX", newestTypes), ("@n", planted)));
                var oldest = Convert.ToInt64(await Scalar(instance, AgeSql(unit, "MIN", oldTypes), ("@n", planted)));
                var fixedFirst = await FirstValue(instance, AdaptiveTestHarness.ShippedAlert(id).Query!);
                var prelaneFirst = await FirstValue(instance, PrelaneQuery(id));
                _out.WriteLine($"{id}: newest {newest} {unit}, oldest {oldest}; fixed first row {fixedFirst}; pre-lane first row {prelaneFirst}");
                Assert.True(Math.Abs(fixedFirst - newest) <= 1, $"{id}: the fixed query's first row is {fixedFirst}, expected the age of the NEWEST backup {newest} (+/-1)");
                Assert.True(Math.Abs(prelaneFirst - oldest) <= 1, $"{id}: the pre-lane query's first row is {prelaneFirst}, expected the age of the OLDEST row {oldest} (+/-1)");
                Assert.True(prelaneFirst > fixedFirst, $"{id}: the pre-lane body ({prelaneFirst}) should read OLDER than the fixed one ({fixedFirst})");

                // The resolver, uncapped: the planted database is named with the newest age.
                var alert = AdaptiveTestHarness.ShippedAlert(id);
                var spec = AlertSubjectResolver.WorstDatabaseSpecs[id];
                var readings = await Resolver().ReadSpaceAsync(spec, Conn(instance), instance, CancellationToken.None);
                var rows = AlertSubjectResolver.WorstSpaceRows(spec, readings, alert.Thresholds?.Warning);
                _out.WriteLine($"  {readings.Count} readings; {rows.Count} uncapped rows: " + string.Join(", ", rows.Select(r => $"{r.Label} {r.Measure}")));
                var row = rows.SingleOrDefault(r => r.Database == planted);
                Assert.True(row != null, $"{id}: the planted database {planted} is not in the uncapped rows");
                Assert.True(Math.Abs(long.Parse(row!.Measure, System.Globalization.CultureInfo.InvariantCulture) - newest) <= 1,
                    $"{id}: the resolver row reads {row.Measure}, expected {newest} (+/-1)");
                Assert.Equal(spec.Unit, row.Unit);
                // Backdated past the sentinel, the planted database is the worst row (rows are worst first).
                Assert.Equal(planted, rows[0].Database);

                // End to end through ResolveAsync, inside the deadline.
                var sw = Stopwatch.StartNew();
                var subject = await Resolver().ResolveAsync(alert, Conn(instance), instance);
                sw.Stop();
                _out.WriteLine($"  TIMING {id}: {sw.ElapsedMilliseconds} ms; {(subject == null ? "NO SUBJECT" : $"{subject.Objects.Count} rows of {subject.Total}: {subject.Sentence}")}");
                Assert.True(subject != null, $"{id}: no subject within {sw.ElapsedMilliseconds} ms");
                Assert.True(sw.ElapsedMilliseconds < 3000, $"{id}: {sw.ElapsedMilliseconds} ms, over 3 s");
                Assert.False(string.IsNullOrWhiteSpace(subject!.Advice), $"{id}: the subject carries no advice");
            }

            // The database with no backup is named "never" by the full resolver's uncapped rows.
            {
                var spec = AlertSubjectResolver.WorstDatabaseSpecs["backup_full_overdue"];
                var alert = AdaptiveTestHarness.ShippedAlert("backup_full_overdue");
                var readings = await Resolver().ReadSpaceAsync(spec, Conn(instance), instance, CancellationToken.None);
                var rows = AlertSubjectResolver.WorstSpaceRows(spec, readings, alert.Thresholds?.Warning);
                var never = rows.SingleOrDefault(r => r.Database == none);
                Assert.True(never != null, $"the no-backup database {none} is not in the full resolver's uncapped rows");
                _out.WriteLine($"NO BACKUP {none}: measure '{never!.Measure}', unit '{never.Unit}', reason '{never.Reason}'");
                Assert.Equal(("never", (string?)null, "no backup on record"), (never.Measure, never.Unit, never.Reason));
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await DropPlanted(instance, planted, none);
            _out.WriteLine($"dropped {PlantPrefix}% and {NonePrefix}% and their backup history on {instance}");
        }
    }

    [LiveFact(New2022)]
    public async Task DropPlanted_leavesAYoungForeignPlantAndItsHistory_onNew2022()
    {
        var instance = LiveFactAttribute.RequireArmed(New2022);
        var foreign = PlantPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
        try
        {
            await Exec(instance, "master", @"
DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@n) + N'; BACKUP DATABASE ' + QUOTENAME(@n) + N' TO DISK = N''NUL'';';
EXEC sys.sp_executesql @sql;", ("@n", foreign));
            Assert.NotNull(await Scalar(instance, "SELECT DB_ID(@n);", ("@n", foreign)));
            var beforeHistory = Convert.ToInt32(await Scalar(instance, "SELECT COUNT(*) FROM msdb.dbo.backupset WHERE database_name = @n;", ("@n", foreign)));
            Assert.Equal(1, beforeHistory);

            await DropPlanted(instance);

            Assert.NotNull(await Scalar(instance, "SELECT DB_ID(@n);", ("@n", foreign)));
            var afterHistory = Convert.ToInt32(await Scalar(instance, "SELECT COUNT(*) FROM msdb.dbo.backupset WHERE database_name = @n;", ("@n", foreign)));
            Assert.Equal(beforeHistory, afterHistory);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await DropPlanted(instance, foreign);
        }
    }
}
