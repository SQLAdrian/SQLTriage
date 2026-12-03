/* In the name of God, the Merciful, the Compassionate */

// ── IndexDdl, live PARSE (lane index-ddl-guardrails, 2026-10-07) ─────────────────────────────
//
// INVOCATION. Armed by IDDL_PARSE_TARGETS, a ';'-separated list of SQL Server names, e.g.
//   IDDL_PARSE_TARGETS='lpc:MSI\OLD2017;lpc:MSI\NEW2022'
// Unarmed, LiveFactAttribute reports every test here as SKIPPED. On this box it runs only inside a
// slot-1 build-mutex window (the lane-check that arms it holds the slot).
//
// WHAT IT PROVES. Every statement IndexDdl builds over the awkward-name fixture (IndexDdlFixtures:
// CREATE with and without INCLUDE, after IndexOptionSubstitution.Apply, DROP, REBUILD, REORGANIZE,
// UPDATE STATISTICS) PARSES on each target, under SET PARSEONLY ON. That is invariant I-1 only:
// PARSEONLY checks syntax and never resolves a name, so whether the three-part target names the RIGHT
// object is IndexDdlListMembershipLiveTests' job (executed on AG2).
//
// READS NOTHING, WRITES NOTHING, except the one audit test named below. PARSEONLY executes no statement
// except USE, and IndexDdl never emits USE (brief P7). The connection is unpooled, so PARSEONLY cannot
// leak into another test's session.
//
// THE ONE WRITER. MissingIndexAudit_ReadsARealSuggestion_AndBuildsItsCreate creates its own scratch
// database on every armed target (prefix iddl_scratch_), writes only there, and drops it in finally. So
// arm this class only with instances that accept writes (OLD2017, NEW2022), never '.'.
//
// NEGATIVE CONTROL. The verbatim pre-fix Index Analysis text MUST fail with Msg 102 on every target:
// a harness that cannot see a parse failure proves nothing by passing.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class IndexDdlParseLiveTests
{
    private const string ArmingVariable = "IDDL_PARSE_TARGETS";
    private readonly ITestOutputHelper _out;

    public IndexDdlParseLiveTests(ITestOutputHelper output) => _out = output;

    private static IReadOnlyList<string> Targets()
    {
        var raw = LiveFactAttribute.RequireArmed(ArmingVariable);
        var targets = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        targets.Should().NotBeEmpty($"{ArmingVariable} must name at least one instance");
        return targets;
    }

    private static string ConnectionString(string server) => new SqlConnectionStringBuilder
    {
        DataSource = server,
        InitialCatalog = "master",
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        Pooling = false,
        ConnectTimeout = 60,
        ApplicationName = "SQLTriage.Tests IndexDdlParseLiveTests",
    }.ConnectionString;

    /// <summary>Runs each statement as its own batch after SET PARSEONLY ON; returns the SQL error numbers per label.</summary>
    private Task<Dictionary<string, List<int>>> ParseAsync(string server, IEnumerable<(string Label, string Statement)> statements)
        => ParseAsync(server, statements, _out);

    private static async Task<Dictionary<string, List<int>>> ParseAsync(
        string server, IEnumerable<(string Label, string Statement)> statements, ITestOutputHelper output)
    {
        var errors = new Dictionary<string, List<int>>();
        await using var conn = new SqlConnection(ConnectionString(server));
        await conn.OpenAsync();
        await using (var on = new SqlCommand("SET PARSEONLY ON;", conn)) await on.ExecuteNonQueryAsync();
        try
        {
            foreach (var (label, statement) in statements)
            {
                var found = new List<int>();
                try
                {
                    await using var cmd = new SqlCommand(statement, conn) { CommandTimeout = 30 };
                    await cmd.ExecuteNonQueryAsync();
                }
                catch (SqlException ex)
                {
                    foreach (SqlError e in ex.Errors)
                    {
                        found.Add(e.Number);
                        output.WriteLine($"{server} {label} Msg {e.Number}: {e.Message}");
                    }
                }
                errors[label] = found;
            }
        }
        finally
        {
            await using var off = new SqlCommand("SET PARSEONLY OFF;", conn);
            await off.ExecuteNonQueryAsync();
        }
        return errors;
    }

    private static async Task<int> MajorVersionAsync(string server)
    {
        await using var conn = new SqlConnection(ConnectionString(server));
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int);", conn);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    /// <summary>
    /// Every shape on every target, ALL measured before anything is asserted, so one failure cannot hide
    /// another target's result. The two plan-viewer options that are SQL 2019 syntax (RESUMABLE on CREATE
    /// INDEX, OPTIMIZE_FOR_SEQUENTIAL_KEY) must parse from major 15 and must FAIL with Msg 155 below it:
    /// that second half is the evidence QueryPlanModal's version gates rest on. A combination SQL Server
    /// refuses (<see cref="IndexDdlFixtures.RejectedFromMajor15"/>: RESUMABLE with SORT_IN_TEMPDB = ON) must
    /// FAIL with its named error from major 15 and fail at all below it: the evidence for the modal's rule
    /// that RESUMABLE yields to SORT_IN_TEMPDB.
    /// </summary>
    [LiveFact(ArmingVariable)]
    public async Task Every_builder_shape_parses_on_every_armed_target()
    {
        var statements = IndexDdlFixtures.EveryStatement().ToList();
        statements.Count.Should().BeGreaterThanOrEqualTo(12, "haystack: every builder shape plus the substituted plan-viewer templates");

        var problems = new List<string>();
        foreach (var server in Targets())
        {
            var major = await MajorVersionAsync(server);
            var result = await ParseAsync(server, statements);
            foreach (var (label, statement) in statements)
            {
                var errs = result[label];
                _out.WriteLine($"{server} major={major} {label} errors=[{string.Join(",", errs)}] :: {statement.Replace("\n", " ")}");
                var needs15 = IndexDdlFixtures.RequiresMajor15.Contains(label);
                if (IndexDdlFixtures.RejectedFromMajor15.TryGetValue(label, out var refusedWith))
                {
                    if (major >= 15 ? !errs.Contains(refusedWith) : errs.Count == 0)
                        problems.Add($"{server} (major {major}) {label}: expected SQL Server to REFUSE this combination"
                                     + (major >= 15 ? $" with Msg {refusedWith}" : "") + $", got [{string.Join(",", errs)}]");
                }
                else if (!needs15 || major >= 15)
                {
                    if (errs.Count > 0) problems.Add($"{server} (major {major}) {label}: errors [{string.Join(",", errs)}] :: {statement}");
                }
                else if (!errs.Contains(155))
                {
                    problems.Add($"{server} (major {major}) {label}: expected Msg 155 below SQL 2019, got [{string.Join(",", errs)}]");
                }
            }
        }
        problems.Should().BeEmpty();
    }

    [LiveFact(ArmingVariable)]
    public async Task Control_the_pre_fix_index_analysis_text_fails_with_msg_102()
    {
        foreach (var server in Targets())
        {
            var result = await ParseAsync(server, new[] { ("pre-fix", IndexDdlFixtures.PreFixMissingIndexScript) });
            _out.WriteLine($"{server} pre-fix errors=[{string.Join(",", result["pre-fix"])}]");
            result["pre-fix"].Should().Contain(102,
                $"the verbatim pre-fix text is a syntax error on {server} (brief P3). If this passes clean, the harness "
                + "is not seeing parse failures and the test above proves nothing.");
        }
    }

    [LiveFact(ArmingVariable)]
    public async Task SqlAssessmentExportedRemediationScript_ParsesCleanly_OnEveryTarget()
    {
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());

        var targetSales = new IndexTarget("Sales]Db", "Sales.Reporting", "Order]Lines");
        var keysSales = new[] { "Tenant,Id", "select" };
        var includesSales = new[] { "Amount]USD", "O'Brien" };
        var builtSales = IndexDdl.FormatCreateIndex(targetSales, keysSales, includesSales);
        builtSales.Ok.Should().BeTrue(builtSales.RefusalText);

        var builtFixture = IndexDdl.FormatCreateIndex(
            IndexDdlFixtures.Target,
            IndexDdlFixtures.Keys,
            IndexDdlFixtures.Includes);
        builtFixture.Ok.Should().BeTrue(builtFixture.RefusalText);

        var summary = AssessmentSummary.FromResults(new List<AssessmentResult>
        {
            new()
            {
                CheckId = "VA1234",
                DisplayId = "VA1234",
                DisplayName = "Multi-line prose rule",
                TargetName = "Server[@Name='SRV']",
                TargetType = "Server",
                Message = "Multi-line advisory message",
                Remediation = "Line one\r\n\r\nLine three",
                Severity = "Error",
                RawSeverity = "High",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on Sales]Db.Order]Lines",
                TargetName = "Database[@Name='Sales]Db']/Table[@Name='Order]Lines']",
                TargetType = "Table",
                Message = "Missing index on Sales]Db.Order]Lines (Impact: 88.5000%, Usage: 310)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(targetSales, keysSales, includesSales),
                Severity = AssessmentResultClassifier.MapNoteSeverity("High"),
                RawSeverity = "High",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on iddl]probe.Ord we]ird",
                TargetName = "Database[@Name='iddl]probe']/Table[@Name='Ord we]ird']",
                TargetType = "Table",
                Message = "Missing index on iddl]probe.Ord we]ird (Impact: 52.0000%, Usage: 85)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(
                    IndexDdlFixtures.Target,
                    IndexDdlFixtures.Keys,
                    IndexDdlFixtures.Includes),
                Severity = AssessmentResultClassifier.MapNoteSeverity("Medium"),
                RawSeverity = "Medium",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on Sales]Db.UnreadableTable",
                TargetName = "Database[@Name='Sales]Db']/Table[@Name='UnreadableTable']",
                TargetType = "Table",
                Message = "Missing index on Sales]Db.UnreadableTable (Impact: 21.0000%, Usage: 12)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(
                    new IndexTarget("Sales]Db", null, "UnreadableTable"),
                    keysSales),
                Severity = AssessmentResultClassifier.MapNoteSeverity("Low"),
                RawSeverity = "Low",
                Status = "Failed",
            },
        });

        var exportedScript = svc.GenerateRemediationScript(summary);
        const string preFixUnprefixed = "-- Action : CREATE NONCLUSTERED INDEX [IX_T]\r\nON [db].[dbo].[T] ([a]);";

        var batches = new (string Label, string Statement)[]
        {
            ("exported-remediation-script", exportedScript),
            ("extracted-statement-sales", builtSales.Script!.Statement),
            ("extracted-statement-fixture", builtFixture.Script!.Statement),
            ("control-pre-fix-unprefixed", preFixUnprefixed),
        };

        foreach (var server in Targets())
        {
            var result = await ParseAsync(server, batches);
            foreach (var (label, _) in batches)
                _out.WriteLine($"{server} {label} errors=[{string.Join(",", result[label])}]");

            result["exported-remediation-script"].Should().BeEmpty(
                $"exported remediation script must parse cleanly under SET PARSEONLY ON on {server}");
            result["extracted-statement-sales"].Should().BeEmpty(
                $"extracted CREATE NONCLUSTERED INDEX statement for Sales]Db must parse cleanly on {server}");
            result["extracted-statement-fixture"].Should().BeEmpty(
                $"extracted CREATE NONCLUSTERED INDEX statement for IndexDdlFixtures.Target must parse cleanly on {server}");
            result["control-pre-fix-unprefixed"].Should().Contain(156,
                $"pre-fix unprefixed continuation line 'ON [db].[dbo].[T] ([a]);' must fail with Msg 156 on {server}");
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql, int timeoutSeconds = 60)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The audit's real path, from a live DMV row to its CREATE (shape table A17): the two DMV reads, the names and the
    /// key list, on a table in a schema that is not dbo. The self-join forces full optimization: a one-table filter can get
    /// a trivial plan, which may record no missing-index suggestion. The audit's filter (database_id above 4)
    /// admits a user database, and the row is picked out by the scratch database's own name, so other databases' suggestions
    /// on the instance cannot satisfy it.
    /// </summary>
    [LiveFact(ArmingVariable)]
    public async Task MissingIndexAudit_ReadsARealSuggestion_AndBuildsItsCreate()
    {
        const string schema = "iddl_reporting";
        const string table = "iddl_rows";
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());

        foreach (var server in Targets())
        {
            var master = ConnectionString(server);
            var db = "iddl_scratch_" + Guid.NewGuid().ToString("N");
            try
            {
                await ExecuteAsync(master, $"CREATE DATABASE [{db}];", timeoutSeconds: 120);
                var scratch = new SqlConnectionStringBuilder(master) { InitialCatalog = db }.ConnectionString;
                await ExecuteAsync(scratch, $"CREATE SCHEMA [{schema}];");
                await ExecuteAsync(scratch, $@"
CREATE TABLE [{schema}].[{table}] (Id int NOT NULL PRIMARY KEY CLUSTERED, FilterKey int NOT NULL, Payload nvarchar(100) NOT NULL);
INSERT [{schema}].[{table}] (Id, FilterKey, Payload)
SELECT TOP (5000) n, n, REPLICATE(N'x', 100)
FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;", timeoutSeconds: 120);

                var seeded = false;
                for (var attempt = 0; attempt < 20 && !seeded; attempt++)
                {
                    if (attempt > 0) await Task.Delay(500);
                    await ExecuteAsync(scratch, $"SELECT a.Payload, b.Payload FROM [{schema}].[{table}] a JOIN [{schema}].[{table}] b ON b.Id = a.Id WHERE a.FilterKey = 4321;");
                    await using var conn = new SqlConnection(master);
                    await conn.OpenAsync();
                    await using var poll = new SqlCommand(@"
SELECT COUNT(*)
FROM sys.dm_db_missing_index_details d
JOIN sys.dm_db_missing_index_groups g ON d.index_handle = g.index_handle
JOIN sys.dm_db_missing_index_group_stats gs ON g.index_group_handle = gs.group_handle
WHERE d.database_id = DB_ID(@db);", conn);
                    poll.Parameters.AddWithValue("@db", db);
                    seeded = Convert.ToInt32(await poll.ExecuteScalarAsync()) > 0;
                }
                seeded.Should().BeTrue($"the seed must raise a suggestion on {server}, or this test proves nothing about the audit");

                var rows = new List<AssessmentResult>();
                await svc.RunMissingIndexAuditAsync(master, server, rows);
                foreach (var r in rows) _out.WriteLine($"{server} {r.Status} {r.TargetName} :: {r.Remediation}");

                var mine = rows.Where(r => r.Status == "Failed" && r.TargetName == $"Database[@Name='{db}']/Table[@Name='{table}']").ToList();
                mine.Should().ContainSingle($"one suggestion was seeded in {db} on {server}");

                var qualified = $"[{db}].[{schema}].[{table}]";
                var remediation = mine[0].Remediation;
                remediation.Should().StartWith("CREATE NONCLUSTERED INDEX ");
                remediation.Should().Contain(qualified);

                // The key list is what follows the target and comes before any INCLUDE.
                var statement = SqlAssessmentService.MissingIndexFirstParagraph(remediation);
                var afterTarget = statement.Substring(statement.IndexOf(qualified, StringComparison.Ordinal) + qualified.Length);
                var include = afterTarget.IndexOf(" INCLUDE ", StringComparison.Ordinal);
                (include < 0 ? afterTarget : afterTarget.Substring(0, include)).Should().Contain("[FilterKey]");
            }
            finally
            {
                await ExecuteAsync(master, $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END;", timeoutSeconds: 120);
            }
        }
    }
}
