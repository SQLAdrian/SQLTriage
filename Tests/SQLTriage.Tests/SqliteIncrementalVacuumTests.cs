/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using Microsoft.Data.Sqlite;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The EFFECT half of INV-5 (lane desktop-service-folder-hang, 2026-10-09): on a governance-history-style file whose
/// auto_vacuum is INCREMENTAL, <see cref="SqliteIncrementalVacuum"/> drives the freelist to zero in one call. The site
/// census is <c>GovernanceHistoryPurgeVacuumCensusTests</c>. The scratch file is switched to INCREMENTAL by VACUUM, the
/// same route the one-time rewrite at start takes. Since lane bundle-history-stores-honest (D1) a fresh file opened
/// through <see cref="SqliteCipherHelper"/> is born INCREMENTAL: the key check sets the pragma before it creates
/// <c>_sqlcipher_init</c>. <see cref="A_fresh_file_opened_through_the_cipher_helper_is_incremental"/> records that; it
/// FLIPPED on purpose from the base's <c>A_fresh_file_opened_through_the_cipher_helper_is_not_incremental</c>.
/// </summary>
public sealed class SqliteIncrementalVacuumTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir;

    public SqliteIncrementalVacuumTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = Path.Combine(Path.GetTempPath(), "ghvac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    // ── The helper's effect, on a scratch file that allows it ─────────────────────────────────

    private string BuildFragmentedIncrementalDb(string name, out long freeBefore)
    {
        var path = Path.Combine(_dir, name);
        var cs = $"Data Source={path};Mode=ReadWriteCreate;Pooling=False";
        using var conn = SqliteCipherHelper.OpenEncrypted(cs);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                PRAGMA auto_vacuum=INCREMENTAL;
                VACUUM;
                CREATE TABLE t (id INTEGER PRIMARY KEY, pad BLOB NOT NULL);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000)
                INSERT INTO t (id, pad) SELECT i, randomblob(300) FROM n;
                DELETE FROM t;";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(2L, Scalar(conn, "PRAGMA auto_vacuum;")); // 2 = INCREMENTAL
        freeBefore = Scalar(conn, "PRAGMA freelist_count;");
        Assert.True(freeBefore > 100, $"scratch DB has only {freeBefore} free pages");
        return cs;
    }

    private static long Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void The_helper_drives_the_freelist_to_zero_on_an_incremental_file()
    {
        // The call shape the three sites used until 2026-10-09 (ExecuteNonQuery). Asserted too: it records that this
        // driver steps the pragma to completion (the brief's critic premise C2, "steps once", refuted 2026-10-09).
        var csA = BuildFragmentedIncrementalDb("nonquery.db", out var beforeA);
        using (var conn = SqliteCipherHelper.OpenEncrypted(csA))
        {
            using var vac = conn.CreateCommand();
            vac.CommandText = "PRAGMA incremental_vacuum;";
            vac.ExecuteNonQuery();
            var afterA = Scalar(conn, "PRAGMA freelist_count;");
            _out.WriteLine($"ExecuteNonQuery: freelist {beforeA} -> {afterA}");
            Assert.Equal(0L, afterA);
        }

        var csB = BuildFragmentedIncrementalDb("helper.db", out var beforeB);
        using (var conn = SqliteCipherHelper.OpenEncrypted(csB))
        {
            var pages = SqliteIncrementalVacuum.Run(conn);
            var after = Scalar(conn, "PRAGMA freelist_count;");
            _out.WriteLine($"SqliteIncrementalVacuum.Run: freelist {beforeB} -> {after}, pages reported {pages}");
            Assert.Equal(0L, after);
            Assert.Equal(beforeB, pages);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task The_async_helper_drives_the_freelist_to_zero_too()
    {
        var cs = BuildFragmentedIncrementalDb("helper-async.db", out var before);
        using var conn = SqliteCipherHelper.OpenEncrypted(cs);
        var pages = await SqliteIncrementalVacuum.RunAsync(conn, System.Threading.CancellationToken.None);
        Assert.Equal(0L, Scalar(conn, "PRAGMA freelist_count;"));
        Assert.Equal(before, pages);
    }

    [Fact]
    public void A_fresh_file_opened_through_the_cipher_helper_is_incremental()
    {
        // FLIPPED ON PURPOSE (lane bundle-history-stores-honest, D1): the key check now sets auto_vacuum=INCREMENTAL on a
        // file with no schema object, before it creates _sqlcipher_init. No store pragma runs here: the helper alone does it.
        var cs = $"Data Source={Path.Combine(_dir, "fresh.db")};Mode=ReadWriteCreate;Pooling=False";
        using var conn = SqliteCipherHelper.OpenEncrypted(cs);
        var mode = Scalar(conn, "PRAGMA auto_vacuum;");
        _out.WriteLine($"fresh file through SqliteCipherHelper: auto_vacuum={mode}");
        Assert.Equal(2L, mode);
    }
}
