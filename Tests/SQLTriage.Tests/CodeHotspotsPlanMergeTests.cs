/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Unit tests for INV-1 through INV-4 of lane hotspots-cache-key-drops-plans:
/// verifying that multiple plans for the same statement within one capture are merged
/// (summing metrics), statements across multiple databases retain their own rows without
/// key collision or row dropping, null db_id writes and reads back as null, and version 3
/// tables are rebuilt as version 4.
/// </summary>
public sealed class CodeHotspotsPlanMergeTests : IDisposable
{
    private readonly string _dbPath;
    private readonly CodeHotspotsCacheService _svc;

    public CodeHotspotsPlanMergeTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"hotspots-plan-merge-{Guid.NewGuid():N}.db");
        _svc = new CodeHotspotsCacheService(
            NullLogger<CodeHotspotsCacheService>.Instance,
            _dbPath);
    }

    public void Dispose()
    {
        _svc.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    [Fact]
    public void Two_plans_one_statement_one_database_merge_in_single_capture()
    {
        // Snapshot 1 (capturedAt = 1000): two plans for statement H at offset 0 in db 5
        // Plan 1: exec 10, worker 100, reads 1000, writes 100
        // Plan 2: exec 20, worker 200, reads 2000, writes 200
        // Combined in S1: exec 30, worker 300, reads 3000, writes 300
        _svc.InsertTestSnapshot("SRV1", 1000, new List<CodeHotspotsCacheService.TestSnapshotRow>
        {
            new("H", 0, 100, 5, "appdb", 101, "dbo.ProcA", "SELECT 1", 10, 100, 1000, 100),
            new("H", 0, 100, 5, "appdb", 101, "dbo.ProcA", "SELECT 1", 20, 200, 2000, 200)
        });

        // Snapshot 2 (capturedAt = 2000): same two plans with increased metrics
        // Plan 1: exec 15, worker 150, reads 1500, writes 150
        // Plan 2: exec 30, worker 300, reads 3000, writes 300
        // Combined in S2: exec 45, worker 450, reads 4500, writes 450
        _svc.InsertTestSnapshot("SRV1", 2000, new List<CodeHotspotsCacheService.TestSnapshotRow>
        {
            new("H", 0, 100, 5, "appdb", 101, "dbo.ProcA", "SELECT 1", 15, 150, 1500, 150),
            new("H", 0, 100, 5, "appdb", 101, "dbo.ProcA", "SELECT 1", 30, 300, 3000, 300)
        });

        // Delta for Database grain:
        // Expected DeltaExecs = 45 - 30 = 15
        // Expected DeltaTotalCpuMs = (450 - 300) / 1000.0 = 0.15 ms
        // Expected DeltaReads = 4500 - 3000 = 1500
        // Expected DeltaWrites = 450 - 300 = 150
        var dbDeltas = _svc.ComputeDeltaDatabases("SRV1");
        dbDeltas.Should().HaveCount(1);
        var dbRow = dbDeltas[0];
        dbRow.DbId.Should().Be(5);
        dbRow.DeltaExecs.Should().Be(15);
        dbRow.DeltaTotalCpuMs.Should().BeApproximately(0.15, 0.0001);
        dbRow.DeltaReads.Should().Be(1500);
        dbRow.DeltaWrites.Should().Be(150);

        // Delta for Statement grain:
        var stmtDeltas = _svc.ComputeDeltaStatements("SRV1", databaseId: 5, objectId: 101);
        stmtDeltas.Should().HaveCount(1);
        var stmtRow = stmtDeltas[0];
        stmtRow.Key.Should().Be("H:0");
        stmtRow.DeltaExecs.Should().Be(15);
        stmtRow.DeltaTotalCpuMs.Should().BeApproximately(0.15, 0.0001);
        stmtRow.DeltaReads.Should().Be(1500);
        stmtRow.DeltaWrites.Should().Be(150);
    }

    [Fact]
    public void One_statement_two_databases_one_capture_keeps_both_rows()
    {
        // Snapshot 1 (capturedAt = 1000): statement H at offset 0 in db 5 and db 7
        _svc.InsertTestSnapshot("SRV2", 1000, new List<CodeHotspotsCacheService.TestSnapshotRow>
        {
            new("H", 0, 100, 5, "db_five", 201, "dbo.ProcFive", "SELECT 1", 10, 100, 1000, 100),
            new("H", 0, 100, 7, "db_seven", 202, "dbo.ProcSeven", "SELECT 1", 20, 200, 2000, 200)
        });

        // Snapshot 2 (capturedAt = 2000): same statement in both databases
        _svc.InsertTestSnapshot("SRV2", 2000, new List<CodeHotspotsCacheService.TestSnapshotRow>
        {
            new("H", 0, 100, 5, "db_five", 201, "dbo.ProcFive", "SELECT 1", 12, 120, 1200, 120),
            new("H", 0, 100, 7, "db_seven", 202, "dbo.ProcSeven", "SELECT 1", 25, 250, 2500, 250)
        });

        // Compute delta across databases: both databases must be present and ToDictionary must not throw
        var dbDeltas = _svc.ComputeDeltaDatabases("SRV2");
        dbDeltas.Should().HaveCount(2);

        var rowDb5 = dbDeltas.Single(r => r.DbId == 5);
        rowDb5.DeltaExecs.Should().Be(2);
        rowDb5.DeltaTotalCpuMs.Should().BeApproximately(0.02, 0.0001);

        var rowDb7 = dbDeltas.Single(r => r.DbId == 7);
        rowDb7.DeltaExecs.Should().Be(5);
        rowDb7.DeltaTotalCpuMs.Should().BeApproximately(0.05, 0.0001);
    }

    [Fact]
    public void Null_db_id_writes_and_reads_back_as_null()
    {
        // Snapshot 1 with null db_id
        _svc.InsertTestSnapshot("SRV3", 1000, new List<CodeHotspotsCacheService.TestSnapshotRow>
        {
            new("H_NULL", 0, 100, null, null, null, null, "SELECT @@VERSION", 5, 50, 500, 50)
        });

        // Snapshot 2 with null db_id
        _svc.InsertTestSnapshot("SRV3", 2000, new List<CodeHotspotsCacheService.TestSnapshotRow>
        {
            new("H_NULL", 0, 100, null, null, null, null, "SELECT @@VERSION", 8, 80, 800, 80)
        });

        // Compute delta databases (dbFilter = null for all databases)
        var dbDeltas = _svc.ComputeDeltaDatabases("SRV3");
        dbDeltas.Should().HaveCount(1);
        var row = dbDeltas[0];
        row.DbId.Should().Be(-1, "DeltaRow groups null db_id under pseudo-id -1");
        row.DeltaExecs.Should().Be(3);

        // Verify directly in SQLite that db_id is NULL and db_key is -1
        var cs = $"Data Source={_dbPath};Mode=ReadOnly;Cache=Shared";
        using var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT db_id, db_key FROM snapshots WHERE server = 'SRV3' AND captured_at = 2000;";
        using var rdr = cmd.ExecuteReader();
        rdr.Read().Should().BeTrue();
        rdr.IsDBNull(0).Should().BeTrue("db_id column must be NULL in SQLite");
        rdr.GetInt64(1).Should().Be(-1, "db_key column must be -1 when db_id is null");
    }

    [Fact]
    public void Version_3_table_is_rebuilt_on_init_as_version_4()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hotspots-cache-v3-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";
        try
        {
            using (var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs))
            using (var cmd = conn.CreateCommand())
            {
                // Version 3 schema: includes is_monitoring, but has no db_key column and keys on (server, captured_at, sql_handle_hex, statement_start_offset)
                cmd.CommandText = @"CREATE TABLE snapshots (
                    server                  TEXT    NOT NULL,
                    captured_at             INTEGER NOT NULL,
                    sql_handle_hex          TEXT    NOT NULL,
                    statement_start_offset  INTEGER NOT NULL,
                    statement_end_offset    INTEGER NOT NULL,
                    db_id                   INTEGER,
                    db_name                 TEXT,
                    object_id               INTEGER,
                    object_kind             TEXT,
                    schema_qualified        TEXT,
                    snippet_first200        TEXT,
                    execution_count         INTEGER NOT NULL,
                    total_worker_time_us    INTEGER NOT NULL,
                    total_logical_reads     INTEGER NOT NULL,
                    total_logical_writes    INTEGER NOT NULL,
                    vad_at_capture          INTEGER,
                    is_monitoring           INTEGER NOT NULL,
                    PRIMARY KEY (server, captured_at, sql_handle_hex, statement_start_offset)
                ) WITHOUT ROWID;

                INSERT INTO snapshots VALUES ('OLD_SRV', 100, 'H', 0, 50, 5, 'appdb', 1, NULL, 'dbo.P', 'x', 1, 1, 1, 1, 1, 0);
                PRAGMA user_version = 3;";
                cmd.ExecuteNonQuery();
            }

            // Initialise cache service against the version 3 file
            using var svc = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, path);

            using (var conn = SQLTriage.Data.SqliteCipherHelper.OpenEncrypted(cs))
            {
                using var ver = conn.CreateCommand();
                ver.CommandText = "PRAGMA user_version;";
                Convert.ToInt64(ver.ExecuteScalar()).Should().Be(4, "the table must be upgraded to version 4");

                using var cols = conn.CreateCommand();
                cols.CommandText = "SELECT name FROM pragma_table_info('snapshots');";
                var names = new List<string>();
                using (var r = cols.ExecuteReader()) while (r.Read()) names.Add(r.GetString(0));
                names.Should().Contain("db_key", "version 4 snapshots table must contain db_key column");

                using var count = conn.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM snapshots;";
                Convert.ToInt64(count.ExecuteScalar()).Should().Be(0, "version-3 rows must be dropped when rebuilt");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }
}
