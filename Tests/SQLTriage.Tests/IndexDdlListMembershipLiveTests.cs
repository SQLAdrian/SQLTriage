/* In the name of God, the Merciful, the Compassionate */

// ── IndexDdlListMembershipLiveTests (lane index-ddl-guardrails, 2026-10-07) ──────────────────
//
// INVOCATION. Armed by IDDL_LIST_TARGET, the ONE instance seeded state may go on:
//   IDDL_LIST_TARGET='lpc:MSI\AG2'
// Unarmed, LiveFactAttribute reports every test here as SKIPPED. On this box it runs only inside a
// slot-1 build-mutex window (the lane-check that arms it holds the slot), because a parallel verifier
// or gate would otherwise see this class's fixtures.
//
// SEEDED STATE, TORN DOWN. Each test creates its OWN database, named with a per-run nonce and holding a
// ']' so the quoting is exercised, and drops it in `finally`; teardown asserts DB_ID IS NULL. Nothing
// else on the instance is written.
//
// WHAT IT PROVES, by EXECUTION (PARSEONLY never resolves a name, critic C13):
//   1. The REAL unused-index read (IndexAnalysisService.ReadUnusedIndexesAsync, by reflection) lists no
//      primary key, unique constraint, unique index or clustered index, and lists a partitioned index
//      ONCE (I-4; brief P4 was UX_U and CIX_P listed, NXP three times).
//   2. IndexDdl's CREATE and DROP, executed from master inside BEGIN TRAN ... ROLLBACK, make the named
//      index appear / disappear on the intended object; REBUILD, REORGANIZE and UPDATE STATISTICS run for
//      real. Negative control: the same DROP aimed at [dbo] fails with "does not exist".
//   3. The REAL missing-index read (ReadMissingIndexesAsync) returns the key and include columns RAW from
//      sys.dm_db_missing_index_columns (critic C12), and the CREATE the Index Analysis page builds from
//      them executes and creates the index.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class IndexDdlListMembershipLiveTests
{
    private const string ArmingVariable = "IDDL_LIST_TARGET";
    private readonly ITestOutputHelper _out;

    public IndexDdlListMembershipLiveTests(ITestOutputHelper output) => _out = output;

    private static string Server() => LiveFactAttribute.RequireArmed(ArmingVariable);

    private static string Cs(string server, string database) => new SqlConnectionStringBuilder
    {
        DataSource = server,
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        Pooling = false,
        ConnectTimeout = 60,
        ApplicationName = "SQLTriage.Tests IndexDdlListMembershipLiveTests",
    }.ConnectionString;

    private static string NewDatabaseName() => "iddl_lm_" + Guid.NewGuid().ToString("N").Substring(0, 8) + "]x";

    private static async Task ExecAsync(SqlConnection conn, string sql, SqlTransaction? tx = null)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> IndexCountAsync(SqlConnection conn, string quotedDb, string quotedTarget, string indexName, SqlTransaction? tx = null)
    {
        await using var cmd = new SqlCommand(
            $"SELECT COUNT(*) FROM {quotedDb}.sys.indexes WHERE object_id = OBJECT_ID(@obj) AND name = @name;", conn, tx);
        cmd.Parameters.AddWithValue("@obj", quotedTarget);
        cmd.Parameters.AddWithValue("@name", indexName);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    /// <summary>Creates the database, runs the seed in it, runs the body, and drops it whatever happens.</summary>
    private async Task WithSeededDatabaseAsync(string[] seed, Func<string, string, Task> body)
    {
        var server = Server();
        var db = NewDatabaseName();
        var qdb = IndexDdl.QuoteName(db);
        await using var master = new SqlConnection(Cs(server, "master"));
        await master.OpenAsync();
        try
        {
            await ExecAsync(master, $"CREATE DATABASE {qdb};");
            await using (var conn = new SqlConnection(Cs(server, db)))
            {
                await conn.OpenAsync();
                foreach (var batch in seed) await ExecAsync(conn, batch);
            }
            _out.WriteLine($"seeded {db} on {server}");
            await body(server, db);
        }
        finally
        {
            await ExecAsync(master,
                $"IF DB_ID(@db) IS NOT NULL BEGIN ALTER DATABASE {qdb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {qdb}; END"
                    .Replace("@db", "N'" + db.Replace("'", "''") + "'"));
            await using var check = new SqlCommand("SELECT CASE WHEN DB_ID(@db) IS NULL THEN 1 ELSE 0 END;", master);
            check.Parameters.AddWithValue("@db", db);
            var gone = Convert.ToInt32(await check.ExecuteScalarAsync()) == 1;
            _out.WriteLine(gone ? $"TEARDOWN OK: {db} absent" : $"TEARDOWN FAILED: {db} still present");
            gone.Should().BeTrue($"teardown must remove {db}");
        }
    }

    private static readonly string[] UnusedFixture =
    {
        "CREATE TABLE dbo.U (id INT NOT NULL, k INT NOT NULL, u INT NOT NULL, w INT NOT NULL, v INT NULL, "
            + "CONSTRAINT PK_U PRIMARY KEY NONCLUSTERED (id), CONSTRAINT UQ_U UNIQUE (u));",
        "CREATE CLUSTERED INDEX CIX_U ON dbo.U (k);",
        "CREATE UNIQUE INDEX UX_U ON dbo.U (w);",
        "CREATE INDEX NX_U ON dbo.U (v);",
        "CREATE PARTITION FUNCTION pf_iddl (INT) AS RANGE LEFT FOR VALUES (10, 20);",
        "CREATE PARTITION SCHEME ps_iddl AS PARTITION pf_iddl ALL TO ([PRIMARY]);",
        "CREATE TABLE dbo.P (id INT NOT NULL, v INT NULL) ON ps_iddl (id);",
        "CREATE CLUSTERED INDEX CIX_P ON dbo.P (id) ON ps_iddl (id);",
        "CREATE INDEX NXP ON dbo.P (v) ON ps_iddl (id);",
        "INSERT INTO dbo.U (id, k, u, w, v) SELECT n, n % 7, n, n, n % 5 FROM (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns) q;",
        "INSERT INTO dbo.P (id, v) SELECT n, n % 3 FROM (SELECT TOP (30) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns) q;",
        "UPDATE dbo.U SET v = v + 1, k = k + 1, w = w + 1000, u = u + 1000;",
    };

    [LiveFact(ArmingVariable)]
    public async Task The_real_unused_read_lists_no_key_unique_or_clustered_index_and_a_partitioned_index_once()
    {
        await WithSeededDatabaseAsync(UnusedFixture, async (server, db) =>
        {
            await using var conn = new SqlConnection(Cs(server, db));
            await conn.OpenAsync();
            var read = typeof(IndexAnalysisService).GetMethod("ReadUnusedIndexesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            read.Should().NotBeNull("the real unused read is the subject");
            var rows = await (Task<List<IndexAnalysisUnusedRow>>)read.Invoke(new IndexAnalysisService(), new object[] { conn, 30, CancellationToken.None })!;
            foreach (var r in rows) _out.WriteLine($"UNUSED {r.Schema}.{r.Table} {r.IndexName} {r.IndexType} reads={r.UserReads} writes={r.UserWrites}");

            var names = rows.Select(r => r.IndexName).ToList();
            names.Should().Contain("NX_U", "haystack: a plain written-not-read nonclustered index IS listed");
            names.Count(n => n == "NXP").Should().Be(1, "a partitioned index is ONE row, not one per partition");
            foreach (var never in new[] { "PK_U", "UQ_U", "UX_U", "CIX_U", "CIX_P" })
                names.Should().NotContain(never, $"{never} is a key, unique or clustered index: no DROP may be offered for it (I-4)");
            rows.Should().OnlyContain(r => r.IndexType == "NONCLUSTERED");
        });
    }

    private const string Schema = "s]x";
    private const string Table = "Ord we]ird";
    private const string ExistingIndex = "NX]q2 &<ü>";

    private static readonly string[] AwkwardFixture =
    {
        "CREATE SCHEMA [s]]x];",
        "CREATE TABLE [s]]x].[Ord we]]ird] (id INT IDENTITY(1,1) NOT NULL, [a]]b] INT NOT NULL, [R&D] INT NOT NULL, "
            + "[<x>] INT NOT NULL, [Ünï cødé] INT NOT NULL, filler CHAR(200) NOT NULL DEFAULT 'f');",
        "INSERT INTO [s]]x].[Ord we]]ird] ([a]]b], [R&D], [<x>], [Ünï cødé]) SELECT TOP (20000) n % 97, n % 89, n % 83, n % 79 "
            + "FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns c1 CROSS JOIN sys.all_columns c2) q;",
    };

    [LiveFact(ArmingVariable)]
    public async Task IndexDdl_statements_executed_from_master_act_on_the_intended_object()
    {
        var seed = AwkwardFixture.Append("CREATE INDEX [NX]]q2 &<ü>] ON [s]]x].[Ord we]]ird] ([R&D]);").ToArray();
        await WithSeededDatabaseAsync(seed, async (server, db) =>
        {
            var target = new IndexTarget(db, Schema, Table);
            var qdb = IndexDdl.QuoteName(db);
            await using var master = new SqlConnection(Cs(server, "master"));
            await master.OpenAsync();

            // CREATE, inside a transaction: the index appears on THIS table, then the rollback removes it.
            var create = IndexDdl.FormatCreateIndex(target, new[] { "a]b", "Ünï cødé" }, new[] { "<x>", "R&D" }, "NX]q &<ü>");
            create.Ok.Should().BeTrue(create.RefusalText);
            _out.WriteLine("CREATE " + create.Script!.Statement);
            await using (var tx = (SqlTransaction)await master.BeginTransactionAsync())
            {
                await ExecAsync(master, create.Script.Statement, tx);
                (await IndexCountAsync(master, qdb, create.Script.Target, "NX]q &<ü>", tx)).Should().Be(1, "CREATE built the index on the intended object");
                await tx.RollbackAsync();
            }
            (await IndexCountAsync(master, qdb, create.Script.Target, "NX]q &<ü>")).Should().Be(0, "rolled back");

            // DROP of the existing index, inside a transaction: it disappears, then the rollback restores it.
            var drop = IndexDdl.FormatDropIndex(target, ExistingIndex, new IndexFacts(false, false, false, false));
            drop.Ok.Should().BeTrue(drop.RefusalText);
            _out.WriteLine("DROP " + drop.Script!.Statement);
            await using (var tx = (SqlTransaction)await master.BeginTransactionAsync())
            {
                await ExecAsync(master, drop.Script.Statement, tx);
                (await IndexCountAsync(master, qdb, drop.Script.Target, ExistingIndex, tx)).Should().Be(0, "DROP removed the intended index");
                await tx.RollbackAsync();
            }
            (await IndexCountAsync(master, qdb, drop.Script.Target, ExistingIndex)).Should().Be(1, "rolled back");

            // Negative control: the same DROP aimed at [dbo] names an object that does not exist.
            var wrong = IndexDdl.FormatDropIndex(new IndexTarget(db, "dbo", Table), ExistingIndex, new IndexFacts(false, false, false, false));
            var ex = await Record.ExceptionAsync(() => ExecAsync(master, wrong.Script!.Statement));
            _out.WriteLine("NEGATIVE " + wrong.Script!.Statement + " :: " + ex?.Message);
            ex.Should().BeOfType<SqlException>().Which.Message.Should().Contain("does not exist",
                "a target that guesses [dbo] names the wrong object; this is the harness seeing a failure");

            // REBUILD, REORGANIZE and UPDATE STATISTICS run for real on the seeded table (torn down after).
            foreach (var r in new[]
                     {
                         IndexDdl.FormatRebuild(target, ExistingIndex),
                         IndexDdl.FormatRebuild(target, ExistingIndex, sortInTempDb: true),
                         IndexDdl.FormatReorganize(target, ExistingIndex),
                         IndexDdl.FormatUpdateStatistics(target, ExistingIndex),
                     })
            {
                r.Ok.Should().BeTrue(r.RefusalText);
                _out.WriteLine("RUN " + r.Script!.Statement);
                await ExecAsync(master, r.Script.Statement);
            }
        });
    }

    [LiveFact(ArmingVariable)]
    public async Task The_real_missing_index_read_returns_raw_columns_and_the_page_s_create_executes()
    {
        // MAX, not COUNT_BIG: [<x>] is NOT NULL, so COUNT_BIG([<x>]) reads no value and SQL Server suggested
        // no INCLUDE (lc-11, includes=''). MAX reads the value, so the suggestion includes it.
        var provoke = "DECLARE @r INT; SELECT @r = MAX([<x>]) FROM [s]]x].[Ord we]]ird] "
                      + "WHERE [a]]b] = 5 AND [Ünï cødé] = 3 AND [R&D] > 10 AND 1 = (SELECT 1) OPTION (RECOMPILE);";
        var seed = AwkwardFixture.Append(provoke).Append(provoke).ToArray();
        await WithSeededDatabaseAsync(seed, async (server, db) =>
        {
            await using var master = new SqlConnection(Cs(server, "master"));
            await master.OpenAsync();
            var read = typeof(IndexAnalysisService).GetMethod("ReadMissingIndexesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var rows = await (Task<List<IndexAnalysisMissingRow>>)read.Invoke(new IndexAnalysisService(), new object[] { master, CancellationToken.None })!;
            var mine = rows.Where(r => r.Database == db).ToList();
            foreach (var r in mine)
                _out.WriteLine($"MISSING {r.Schema}.{r.Table} display keys='{r.KeyColumns}' includes='{r.IncludedColumns}' "
                               + $"raw keys=[{string.Join("|", r.KeyColumnNames)}] raw includes=[{string.Join("|", r.IncludedColumnNames)}]");

            mine.Should().NotBeEmpty("the seeded query produced a missing-index suggestion in this database");
            var row = mine.First();
            row.Schema.Should().Be(Schema);
            row.Table.Should().Be(Table);
            row.KeyColumnNames.Should().Equal(new[] { "a]b", "Ünï cødé", "R&D" },
                "equality columns in column_id order, then the inequality column, each RAW (no brackets, no doubled ']')");
            row.IncludedColumnNames.Should().Equal(new[] { "<x>" });

            // The exact call Pages/IndexAnalysis.razor makes (MissingScript), executed in a rolled-back transaction.
            var built = IndexDdl.FormatCreateIndex(new IndexTarget(row.Database, row.Schema, row.Table), row.KeyColumnNames, row.IncludedColumnNames);
            built.Ok.Should().BeTrue(built.RefusalText);
            _out.WriteLine("PAGE CREATE " + built.Script!.Statement);
            var name = built.Script.Statement.Substring("CREATE NONCLUSTERED INDEX [".Length);
            name = name.Substring(0, name.IndexOf(']'));
            await using var tx = (SqlTransaction)await master.BeginTransactionAsync();
            await ExecAsync(master, built.Script.Statement, tx);
            (await IndexCountAsync(master, IndexDdl.QuoteName(db), built.Script.Target, name, tx)).Should().Be(1,
                "the page's CREATE runs and creates the suggested index on the suggested table");
            await tx.RollbackAsync();
        });
    }
}
