/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// CheckExecutionService against real instances. Each check's SQL starts <c>EXECUTE AS LOGIN = N'sqlt_plain';</c> (a
/// fixture login present on NEW2022 and OLD2017; no password, no write), on a non-pooled connection that is discarded, so
/// the impersonation dies with it. READ-ONLY: nothing here writes to any instance.
///
/// <para>ARMED by <c>M5_LIVE_SQL</c> = a semicolon list of instances (e.g. <c>lpc:MSI\NEW2022;lpc:MSI\OLD2017</c>); unarmed,
/// every test SKIPS (LiveFactAttribute), never passes. Run it only inside a build-mutex slot-1 window (box rule).</para>
/// </summary>
public class CheckOutcomeLiveSqlTests
{
    private const string Arm = "M5_LIVE_SQL";
    private const string AsPlain = "EXECUTE AS LOGIN = N'sqlt_plain';\n";

    private static IEnumerable<string> Instances() =>
        LiveFactAttribute.RequireArmed(Arm).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string ConnStr(string instance) =>
        new SqlConnectionStringBuilder
        {
            DataSource = instance, IntegratedSecurity = true, TrustServerCertificate = true, InitialCatalog = "master",
            Pooling = false, ConnectTimeout = 30, ApplicationName = "SQLTriage-framework-m5-test",
        }.ConnectionString;

    private static CheckExecutionService Service()
    {
        var config = new ConfigurationBuilder().Build();
        var dir = Path.Combine(Path.GetTempPath(), "m5-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var connMgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(dir, "server-connections.json"));
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, config);
        return new CheckExecutionService(NullLogger<CheckExecutionService>.Instance, repo, connMgr, config);
    }

    private static async Task<CheckResult> Run(string instance, string sql, string? interpretation = null,
        string? execType = null, int expected = 0, string severity = "High")
    {
        var check = new SqlCheck
        {
            Id = "SQLT-M5-LIVE", Name = "framework-m5 live", Severity = severity, SqlQuery = sql, ExpectedValue = expected,
            ResultInterpretation = interpretation, ExecutionType = execType, RowCountCondition = execType == null ? null : "equals",
        };
        return await Service().ExecuteSingleCheckForTestsAsync(check, ConnStr(instance), instance);
    }

    [LiveFact(Arm)]
    public async Task Error_297_is_NotPermitted()
    {
        foreach (var i in Instances())
        {
            var r = await Run(i, AsPlain + "DBCC SQLPERF(LOGSPACE);");
            Assert.True(r.CannotSee == CannotSeeState.NotPermitted, $"{i}: {r.CannotSee} / {r.Message} / {r.ErrorMessage}");
            Assert.Contains("SQL error 297", r.Message);
        }
    }

    [LiveFact(Arm)]
    public async Task Error_300_is_NotPermitted()
    {
        foreach (var i in Instances())
        {
            var r = await Run(i, AsPlain + "SELECT TOP 1 1 FROM sys.dm_os_wait_stats;");
            Assert.True(r.CannotSee == CannotSeeState.NotPermitted, $"{i}: {r.CannotSee} / {r.Message} / {r.ErrorMessage}");
            Assert.Contains("SQL error 300", r.Message);
        }
    }

    [LiveFact(Arm)]
    public async Task Error_916_is_NotPermitted()
    {
        foreach (var i in Instances())
        {
            // A user database sqlt_plain cannot open, found under its own impersonated context (HAS_DBACCESS = 0).
            string? db;
            await using (var conn = new SqlConnection(ConnStr(i)))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "EXECUTE AS LOGIN = N'sqlt_plain'; SELECT TOP 1 name FROM sys.databases " +
                                  "WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 0 ORDER BY name; REVERT;";
                db = await cmd.ExecuteScalarAsync() as string;
            }
            Assert.False(string.IsNullOrEmpty(db), $"{i}: no user database that sqlt_plain cannot open, so 916 cannot be provoked here");
            var r = await Run(i, AsPlain + $"SELECT COUNT(*) FROM [{db!.Replace("]", "]]")}].sys.objects;");
            Assert.True(r.CannotSee == CannotSeeState.NotPermitted, $"{i} ({db}): {r.CannotSee} / {r.Message} / {r.ErrorMessage}");
            Assert.Contains("SQL error 916", r.Message);
        }
    }

    [LiveFact(Arm)]
    public async Task Numeric_NULL_is_NothingReturned_not_PASS()
    {
        foreach (var i in Instances())
        {
            var r = await Run(i, AsPlain + "SELECT CAST(NULL AS INT);", expected: 0);
            Assert.True(r.CannotSee == CannotSeeState.NothingReturned, $"{i}: {r.CannotSee} / {r.Message}");
            Assert.False(CheckClassification.IsScorable(r));
            Assert.NotEqual(FindingState.Pass, CheckClassification.FindingStateOf(r));
        }
    }

    [LiveFact(Arm)]
    public async Task Verdict_with_no_row_is_NothingReturned()
    {
        foreach (var i in Instances())
        {
            var r = await Run(i, AsPlain + "SELECT 'PASS' AS result WHERE 1 = 0;", interpretation: "verdict");
            Assert.True(r.CannotSee == CannotSeeState.NothingReturned, $"{i}: {r.CannotSee} / {r.Message}");
            Assert.False(CheckClassification.IsScorable(r));
        }
    }

    [LiveFact(Arm)]
    public async Task Verdict_with_NULL_result_is_NothingReturned()
    {
        foreach (var i in Instances())
        {
            var r = await Run(i, AsPlain + "SELECT CAST(NULL AS varchar(10)) AS result, N'm' AS message;", interpretation: "verdict");
            Assert.True(r.CannotSee == CannotSeeState.NothingReturned, $"{i}: {r.CannotSee} / {r.Message}");
        }
    }

    [LiveFact(Arm)]
    public async Task Rowcount_with_a_later_failing_statement_is_not_clean()
    {
        foreach (var i in Instances())
        {
            var r = await Run(i, AsPlain + "SELECT 1 WHERE 1 = 0; SELECT 1/0;", execType: "rowcount", expected: 0);
            Assert.True(CheckClassification.FindingStateOf(r) != FindingState.Pass,
                $"{i}: a zero-row count was scored clean although the batch failed: {r.Message} / {r.ErrorMessage}");
            Assert.Equal(FindingState.Error, CheckClassification.FindingStateOf(r));
        }
    }

    [LiveFact(Arm)]
    public async Task A_normal_PASS_is_still_PASS()
    {
        foreach (var i in Instances())
        {
            var v = await Run(i, AsPlain + "SELECT 'PASS' AS result, N'all good' AS message;", interpretation: "verdict");
            Assert.True(v.Passed && v.Verdict == "PASS" && v.CannotSee == null, $"{i}: {v.Verdict} / {v.CannotSee} / {v.Message}");
            Assert.Equal(FindingState.Pass, CheckClassification.FindingStateOf(v));
            var n = await Run(i, AsPlain + "SELECT 0;", expected: 0);
            Assert.True(n.Passed && n.CannotSee == null, $"{i}: numeric {n.CannotSee} / {n.Message}");
            Assert.Equal(FindingState.Pass, CheckClassification.FindingStateOf(n));
            var rc = await Run(i, AsPlain + "SELECT 1 WHERE 1 = 0;", execType: "rowcount", expected: 0);
            Assert.True(rc.Passed && rc.CannotSee == null && rc.ErrorMessage == null, $"{i}: rowcount {rc.Message} / {rc.ErrorMessage}");
        }
    }
}
