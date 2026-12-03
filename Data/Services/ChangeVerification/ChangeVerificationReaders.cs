/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.QueryContext;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>One counters read (R4): every value at one instant, or the named state of a failed read.</summary>
public sealed record CounterRead(DateTime? ServerUtc, double? PleSeconds, double? AvailableOsMemoryMb, double? GrantsPending,
    double? VersionStoreMb, double? PlanCacheMb, double? SingleUsePlans, double? SingleUsePlansMb, string? State = null)
{
    public static CounterRead Failed(string state) => new(null, null, null, null, null, null, null, null, state);
}

/// <summary>Autogrowth events (EventClass 92 data, 93 log) per database and file in a server-time window, and the oldest
/// event the default trace still holds. <see cref="State"/> set = nothing was counted (I4).</summary>
public sealed record AutogrowthRead(string? State, DateTime? OldestServerUtc, IReadOnlyList<AutogrowthCount> Counts)
{
    public static AutogrowthRead Failed(string state) => new(state, null, Array.Empty<AutogrowthCount>());
}

/// <summary><see cref="IsLog"/>: the events were EventClass 93 (Log File Auto Grow); false = 92 (Data File Auto Grow).</summary>
public sealed record AutogrowthCount(string Database, string File, int Events, bool IsLog);

public sealed record DatabaseIdRead(IReadOnlyDictionary<string, int> Ids, string? State = null);

public sealed record HashRead(IReadOnlyList<string> Hashes, string? State = null);

/// <summary>The last FULL or LOG backup of one database that finished in a server-time window (stage B3). Times are UTC
/// (msdb stores the server's LOCAL time; the reader shifts it). <see cref="Type"/> is "FULL" or "LOG".</summary>
public sealed record BackupRow(string Database, string Type, DateTime StartUtc, DateTime FinishUtc, double SizeMb, double? CompressedMb,
    bool? HasChecksums);

/// <summary>Backups read for one window. <see cref="State"/> set = nothing was read (I4); no rows = no backup finished in it.</summary>
public sealed record BackupRead(string? State, IReadOnlyList<BackupRow> Rows)
{
    public static BackupRead Failed(string state) => new(state, Array.Empty<BackupRow>());
}

/// <summary>One database file on one volume and that volume's free space in percent (null = the volume reported no size).
/// <see cref="Database"/> null = the server named no database for the file.</summary>
public sealed record DiskVolumeRow(string? Database, string File, string Volume, double? FreePercent);

/// <summary>The disk headroom read, once, at the capture end. <see cref="ServerUtc"/> = when it ran, server time.</summary>
public sealed record DiskRead(string? State, DateTime? ServerUtc, IReadOnlyList<DiskVolumeRow> Rows)
{
    /// <summary>How many data and log files the reader left out because they, or their database, are not ONLINE (gate
    /// A3, finding F4; the sentence for it is <see cref="VolumeStatsSql.NotOnlineFilesNote"/>). 0 = none, or the read
    /// failed. The capture keeps it (CaptureMetrics.DiskNotOnlineFiles) and the Before/after report says it.</summary>
    public int NotOnlineFiles { get; init; }

    public static DiskRead Failed(string state) => new(state, null, Array.Empty<DiskVolumeRow>());
}

/// <summary>
/// INVARIANT (K14, ruling W2R2, lane antigravity-waves-1-7-land; meta defect class capped-history-read-silent): <b>a
/// TOP-bounded reader of the loop never hands on a list its TOP may have cut.</b> A reader whose row count reaches its
/// RowCap returns this named state instead of the rows (the capture shows a state as "not measured", I4), because a
/// sum, a "no backup" or a missing volume worked out from a cut list would read as a measurement. ONE function, called
/// by DefaultTraceAutogrowthReader, ChangeVerificationBackupReader and DiskHeadroomReader. Census:
/// CappedHistoryReadCensusTests (their Notice rows name <c>ChangeVerificationReadCap.StateFor</c>). Guard:
/// Gated/A2Tail2GatedSiteTests.
/// </summary>
public static class ChangeVerificationReadCap
{
    /// <summary>The state's wording; {0} is the reader's RowCap.</summary>
    public const string ReachedCapFormat = "not measured: the read reached its limit of {0:N0} rows, so it may not hold every row";

    /// <summary>The state for a read that returned <paramref name="rowsRead"/> rows under a TOP of
    /// <paramref name="cap"/>: null while the read is below its cap.</summary>
    public static string? StateFor(int rowsRead, int cap) =>
        rowsRead >= cap ? string.Format(System.Globalization.CultureInfo.InvariantCulture, ReachedCapFormat, cap) : null;
}

/// <summary>
/// Everything a capture reads from the server, behind one seam so the loop is tested without a server (brief §4 tests use
/// a fake). The real one is <see cref="SqlChangeVerificationSource"/>. Every read is a SELECT (I1).
/// </summary>
public interface IChangeVerificationSource
{
    /// <summary>
    /// PainNowSampler.SampleForChangeCheckAsync (lane change-plan-painnow-ib): server UTC, sqlserver_start_time, waits and
    /// tempdb waiters ONLY, never the panel's head-blocker input buffer; every other section is marked unavailable. The
    /// loop calls no other PainNow member: ChangeCheckSampleNoTextCensusTests (product IL and the batch's parse tree).
    /// </summary>
    Task<SQLTriage.Data.Services.PainNowSnapshot> SampleAsync(CancellationToken ct);
    Task<CounterRead> ReadCountersAsync(CancellationToken ct);
    Task<AutogrowthRead> ReadAutogrowthAsync(DateTime fromServerUtc, DateTime toServerUtc, CancellationToken ct);
    Task<DatabaseIdRead> ReadDatabaseIdsAsync(CancellationToken ct);
    Task<HashRead> ReadTopHashesAsync(int dbId, CancellationToken ct);
    Task<QueryStoreTrendResult> ReadQueryStoreAsync(QueryStoreTrendWindow window, IReadOnlyList<(int DbId, string QueryHash)> queries, CancellationToken ct);
    /// <summary>Per database and type, the last backup that finished at or after <paramref name="fromServerUtc"/> (null = no
    /// lower bound) and before <paramref name="toServerUtc"/>.</summary>
    Task<BackupRead> ReadBackupsAsync(DateTime? fromServerUtc, DateTime toServerUtc, CancellationToken ct);
    Task<DiskRead> ReadDiskAsync(CancellationToken ct);
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

/// <summary>The named state of a failed read (I4). Never the exception's text (ExceptionDisclosureCensusTests).</summary>
public static class ChangeVerificationFailure
{
    private static readonly HashSet<int> NoPermissionErrors = new() { 229, 262, 297, 300, 916, 8189 };

    public static string Classify(Exception ex, string permission = MonitoringLoginPermissions.ViewServerState) => ex switch
    {
        SqlException { Number: -2 } => ChangeVerificationText.TimedOut,
        SqlException s when NoPermissionErrors.Contains(s.Number) => ChangeVerificationText.NoPermission(permission),
        TimeoutException => ChangeVerificationText.TimedOut,
        _ => ChangeVerificationText.ReadFailed,
    };
}

/// <summary>
/// THE ONE COUNTERS READER of the loop (R4, I2): one SqlCommand, one round trip, TOP-bounded, CommandTimeout, the session-
/// safety prefix. PLE from Buffer Manager ONLY (Buffer Node carries the same counter name, proved 2026-10-20 on both test
/// instances); available OS memory; the Memory Manager "Memory Grants Pending" counter; version store MB; plan cache MB and
/// single-use ad hoc plans (count, MB), single-use = objtype N'Adhoc' AND usecounts = 1 (OffenderContract's words).
/// Twins counted, not migrated: version store (Config/alert-definitions.json, Config/dashboard-config.json); grants pending
/// (PainNowSampler's grant waiters).
/// </summary>
public static class ChangeVerificationCountersReader
{
    public const int CommandTimeoutSeconds = 15;

    internal const string Sql = @"
SELECT TOP (1)
    SYSUTCDATETIME() AS server_utc,
    (SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters
      WHERE object_name LIKE N'%Buffer Manager%' AND counter_name = N'Page life expectancy') AS ple_s,
    (SELECT TOP (1) available_physical_memory_kb FROM sys.dm_os_sys_memory) AS available_kb,
    (SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters
      WHERE object_name LIKE N'%Memory Manager%' AND counter_name = N'Memory Grants Pending') AS grants_pending,
    (SELECT SUM(CAST(version_store_reserved_page_count AS bigint)) FROM tempdb.sys.dm_db_file_space_usage) AS version_store_pages,
    cp.total_bytes, cp.single_use_count, cp.single_use_bytes
FROM (SELECT SUM(CAST(size_in_bytes AS bigint)) AS total_bytes,
             SUM(CASE WHEN objtype = N'Adhoc' AND usecounts = 1 THEN 1 ELSE 0 END) AS single_use_count,
             SUM(CASE WHEN objtype = N'Adhoc' AND usecounts = 1 THEN CAST(size_in_bytes AS bigint) ELSE 0 END) AS single_use_bytes
      FROM sys.dm_exec_cached_plans) AS cp;";

    public static async Task<CounterRead> ReadAsync(string connectionString, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + Sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return CounterRead.Failed(ChangeVerificationText.ReadFailed);
            double? Num(int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
            const double Mb = 1024.0 * 1024.0;
            return new CounterRead(
                DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc),
                Num(1), Num(2) / 1024.0, Num(3), Num(4) * 8.0 / 1024.0, Num(5) / Mb, Num(6), Num(7) / Mb);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { return CounterRead.Failed(ChangeVerificationFailure.Classify(ex)); }
    }
}

/// <summary>
/// THE NEW DEFAULT-TRACE AUTOGROWTH READER (R5, C7): reads ALL rollover files (base name = sys.traces.path with its _&lt;n&gt;
/// suffix removed, then .trc, to fn_trace_gettable(&lt;base&gt;, DEFAULT)), EventClass 92/93, per database and file, bounded by
/// STORED SERVER times, and returns the OLDEST StartTime it could read. ⚠ The default trace's StartTime is the server's LOCAL
/// time (PROVED 2026-10-20 on NEW2022 and OLD2017: newest event = SYSDATETIME(), 780 min ahead of SYSUTCDATETIME()), so the
/// window is shifted by the server's own offset in the batch and the oldest time is returned as UTC. ALTER TRACE is checked
/// first (MonitoringLoginPermissions.AlterTrace). Twins counted, not migrated: the three autogrow alerts read the CURRENT
/// file only (Config/alert-definitions.json).
/// </summary>
public static class DefaultTraceAutogrowthReader
{
    public const int CommandTimeoutSeconds = 30;
    /// <summary>The TOP of the per-file rows (one row per database and file).</summary>
    public const int RowCap = 2000;

    internal const string Sql = @"
SET NOCOUNT ON;
DECLARE @can int = HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER TRACE');
DECLARE @path nvarchar(260) = NULL, @base nvarchar(260) = NULL;
DECLARE @off int = DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME());
IF @can = 1 SELECT TOP (1) @path = path FROM sys.traces WHERE is_default = 1;
IF @path IS NOT NULL
BEGIN
    DECLARE @u int = CHARINDEX(N'_', REVERSE(@path)), @d int = CHARINDEX(N'.', REVERSE(@path));
    SET @base = CASE WHEN @u > @d + 1 AND SUBSTRING(@path, LEN(@path) - @u + 2, @u - @d - 1) NOT LIKE N'%[^0-9]%'
                     THEN LEFT(@path, LEN(@path) - @u) + N'.trc' ELSE @path END;
END
DECLARE @oldest datetime = NULL;
IF @base IS NOT NULL SELECT TOP (1) @oldest = MIN(t.StartTime) FROM sys.fn_trace_gettable(@base, DEFAULT) AS t;
SELECT TOP (1) @can AS can_trace, CASE WHEN @path IS NULL THEN 0 ELSE 1 END AS trace_on, DATEADD(MINUTE, -@off, @oldest) AS oldest_utc;
IF @base IS NOT NULL
    SELECT TOP (2000) t.DatabaseName, t.FileName, COUNT(*) AS events, CASE WHEN t.EventClass = 93 THEN 1 ELSE 0 END AS is_log
    FROM sys.fn_trace_gettable(@base, DEFAULT) AS t
    WHERE t.EventClass IN (92, 93)
      AND t.StartTime >= DATEADD(MINUTE, @off, @from) AND t.StartTime < DATEADD(MINUTE, @off, @to)
    GROUP BY t.DatabaseName, t.FileName, t.EventClass
    ORDER BY COUNT(*) DESC;";

    public static async Task<AutogrowthRead> ReadAsync(string connectionString, DateTime fromServerUtc, DateTime toServerUtc, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + Sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@from", SqlDbType.DateTime2).Value = fromServerUtc;
            cmd.Parameters.Add("@to", SqlDbType.DateTime2).Value = toServerUtc;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return AutogrowthRead.Failed(ChangeVerificationText.ReadFailed);
            if (r.IsDBNull(0) || Convert.ToInt32(r.GetValue(0)) != 1)
                return AutogrowthRead.Failed(ChangeVerificationText.NoPermission(MonitoringLoginPermissions.AlterTrace));
            if (Convert.ToInt32(r.GetValue(1)) != 1) return AutogrowthRead.Failed(ChangeVerificationText.TraceDisabled);
            DateTime? oldest = r.IsDBNull(2) ? null : DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
            var counts = new List<AutogrowthCount>();
            if (await r.NextResultAsync(ct))
                while (await r.ReadAsync(ct))
                    counts.Add(new AutogrowthCount(r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), Convert.ToInt32(r.GetValue(2)), Convert.ToInt32(r.GetValue(3)) == 1));
            // K14: a list the TOP may have cut is not summed (ChangeVerificationReadCap).
            if (ChangeVerificationReadCap.StateFor(counts.Count, RowCap) is { } capped) return AutogrowthRead.Failed(capped);
            return new AutogrowthRead(null, oldest, counts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { return AutogrowthRead.Failed(ChangeVerificationFailure.Classify(ex, MonitoringLoginPermissions.AlterTrace)); }
    }
}

/// <summary>Database ids by name, so the frozen hashes are read per step database (R5, C8). One TOP-bounded SELECT.
/// K14 (W2R2): the TOP is 32,767, the most databases one SQL Server instance can hold, so it cannot cut the list (it was
/// 1,000, which silently dropped the ids of the databases past it).</summary>
public static class ChangeVerificationDatabaseReader
{
    public const int CommandTimeoutSeconds = 15;
    internal const string Sql = "SELECT TOP (32767) name, database_id FROM sys.databases ORDER BY database_id;";

    public static async Task<DatabaseIdRead> ReadAsync(string connectionString, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + Sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(ct)) ids[r.GetString(0)] = Convert.ToInt32(r.GetValue(1));
            return new DatabaseIdRead(ids);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { return new DatabaseIdRead(new Dictionary<string, int>(), ChangeVerificationFailure.Classify(ex)); }
    }
}

/// <summary>
/// THE BACKUP HISTORY READER of the loop (stage B3): one SqlCommand, TOP-bounded, CommandTimeout, the session-safety prefix.
/// Per database and type (FULL = 'D', LOG = 'L', copy-only included), the last backup in msdb.dbo.backupset whose
/// backup_finish_date falls in the window. msdb stores the server's LOCAL time (like the default trace), so the window is
/// shifted by the server's own offset in the batch and the times come back as UTC. public's SELECT on backupset is enough
/// (MinPrivilegeDocCensusTests' note, critic H7). Twins counted, not reused (each answers another question: overdue
/// backups, restore targets, the portal, documentation, a finding's text, a plan pre-check, a remediation script):
/// Config/dashboard-config.json, RestoreVerifyService, Portal/BackupCollector, DocumentationService, FindingTranslator,
/// ChangePlan/ChangePlanProbes, Remediation/BackupCheckDbOpRenderer.
/// </summary>
public static class ChangeVerificationBackupReader
{
    public const int CommandTimeoutSeconds = 30;
    /// <summary>The TOP of the rows: one per database and type.</summary>
    public const int RowCap = 2000;

    internal const string Sql = @"
SET NOCOUNT ON;
DECLARE @off int = DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME());
SELECT TOP (2000) x.database_name, CASE WHEN x.type = N'D' THEN N'FULL' ELSE N'LOG' END AS backup_type,
       DATEADD(MINUTE, -@off, x.backup_start_date) AS start_utc, DATEADD(MINUTE, -@off, x.backup_finish_date) AS finish_utc,
       x.backup_size, x.compressed_backup_size, x.has_backup_checksums
FROM (SELECT b.database_name, b.type, b.backup_start_date, b.backup_finish_date, b.backup_size, b.compressed_backup_size,
             b.has_backup_checksums,
             ROW_NUMBER() OVER (PARTITION BY b.database_name, b.type ORDER BY b.backup_finish_date DESC, b.backup_set_id DESC) AS rn
      FROM msdb.dbo.backupset AS b
      WHERE b.type IN (N'D', N'L')
        AND b.backup_finish_date < DATEADD(MINUTE, @off, @to)
        AND (@from IS NULL OR b.backup_finish_date >= DATEADD(MINUTE, @off, @from))) AS x
WHERE x.rn = 1
ORDER BY x.database_name, backup_type;";

    public static async Task<BackupRead> ReadAsync(string connectionString, DateTime? fromServerUtc, DateTime toServerUtc, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + Sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@from", SqlDbType.DateTime2).Value = fromServerUtc is { } f ? (object)f : DBNull.Value;
            cmd.Parameters.Add("@to", SqlDbType.DateTime2).Value = toServerUtc;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            const double Mb = 1024.0 * 1024.0;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var rows = new List<BackupRow>();
            while (await r.ReadAsync(ct))
                rows.Add(new BackupRow(r.GetString(0), r.GetString(1),
                    DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc), DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc),
                    r.IsDBNull(4) ? 0 : Convert.ToDouble(r.GetValue(4), inv) / Mb,
                    r.IsDBNull(5) ? null : Convert.ToDouble(r.GetValue(5), inv) / Mb,
                    r.IsDBNull(6) ? null : Convert.ToBoolean(r.GetValue(6), inv)));
            // K14: a list the TOP may have cut is not read as "no backup" for the databases past it (ChangeVerificationReadCap).
            if (ChangeVerificationReadCap.StateFor(rows.Count, RowCap) is { } capped) return BackupRead.Failed(capped);
            return new BackupRead(null, rows);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { return BackupRead.Failed(ChangeVerificationFailure.Classify(ex, ChangeVerificationText.BackupHistoryRead)); }
    }
}

/// <summary>
/// THE DISK HEADROOM READER of the loop (stage B3): sys.master_files CROSS APPLY sys.dm_os_volume_stats, one row per database
/// file: database, file logical name, volume mount point, free percent, and the server time of the read. One SqlCommand,
/// TOP-bounded, CommandTimeout, the session-safety prefix. Without VIEW SERVER STATE SQL Server refuses dm_os_volume_stats
/// (Msg 300, AlertServerStateGuardCensusTests), which classifies as the named state. Twin counted, not reused:
/// Portal/CapacityCollector.cs (Portal-gated, no session-safety prefix, no database per volume).
/// </summary>
public static class DiskHeadroomReader
{
    public const int CommandTimeoutSeconds = 15;
    /// <summary>The TOP of the rows: one per database file.</summary>
    public const int RowCap = 4000;

    // K9 (W4-01, W4-17): the folder key, the ONLINE representative and the once-per-folder volume read are
    // VolumeStatsSql's texts (VolumeStatsPerFolderCensusTests, PhysicalNameSplitCensusTests). A file that is not ONLINE,
    // or whose database is not ONLINE, is left out by the status filter (WHERE d.is_online = 1, VolumeStatsSql.OnlineFilter):
    // OFFLINE, RESTORING, RECOVERY_PENDING, SUSPECT and EMERGENCY alike, whether or not a volume row exists for it (an
    // EMERGENCY database has one: gate A3, finding F6). Those files are COUNTED: the column not_online_files carries the
    // count on every row and DiskRead.NotOnlineFiles holds it (finding F4, A3FixSqlTests). An online file whose folder
    // has no volume row is KEPT with a NULL free percent, which reads as "could not read", never as enough space.
    // LEFT HASH JOIN vols (gate A3, finding F2; ruling A3-2-R2): the hint forces ONE build of vols. A plain LEFT JOIN
    // let SQL Server 2022 run vols again for every file row (about 9 s at 350 files). A hint and not a table variable,
    // because this reader sits under the read-only tripwire (no INSERT). The Disk IO inventory is its twin
    // (DiskIoService.GetInventoryAsync). Pin: Gated/A2SitesD1GatedTests.
    // INVARIANT (re-gate A3R-MUT-2): EVERY SQL text that joins per-file rows to vols carries the HASH hint, not only
    // these two. Guard: VolsHashJoinCensusTests.Every_text_that_joins_vols_carries_the_hash_hint (a tripwire on the
    // characters "JOIN vols" over every product SQL text; this statement is one of its two liveness controls).
    internal const string Sql = @"
SET NOCOUNT ON;
WITH " + VolumeStatsSql.FolderRepresentativesCte + @"
SELECT TOP (4000) DB_NAME(d.database_id) AS database_name, mf.name AS file_name, v.volume_mount_point,
       CAST(v.available_bytes AS float) * 100.0 / NULLIF(CAST(v.total_bytes AS float), 0) AS free_percent,
       SYSUTCDATETIME() AS server_utc, " + VolumeStatsSql.NotOnlineFilesCountExpr + @" AS " + VolumeStatsSql.NotOnlineFilesColumn + @"
FROM dirs AS d
INNER JOIN sys.master_files AS mf ON mf.database_id = d.database_id AND mf.file_id = d.file_id
LEFT HASH JOIN vols AS v ON v.dir_key = d.dir_key
WHERE d.is_online = 1
ORDER BY d.database_id, d.file_id;";

    public static async Task<DiskRead> ReadAsync(string connectionString, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + Sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await MapAsync(r, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { return DiskRead.Failed(ChangeVerificationFailure.Classify(ex)); }
    }

    /// <summary>THE ONE ROW MAPPING, by column name. The fake source feeds it a DataTable of the same columns, so the unit tests
    /// run this code (mutation m9 drops the database column here and Gated/ChangeVerificationBackupDiskTests goes RED).</summary>
    internal static async Task<DiskRead> MapAsync(DbDataReader r, CancellationToken ct)
    {
        int db = r.GetOrdinal("database_name"), file = r.GetOrdinal("file_name"), vol = r.GetOrdinal("volume_mount_point"),
            free = r.GetOrdinal("free_percent"), at = r.GetOrdinal("server_utc");
        // Gate A3, finding F4: the count of files left out because they are not ONLINE rides every row. The column is
        // found by name and may be absent (the fake source's table has the five columns above): absent reads as 0.
        var notOnlineAt = -1;
        for (var i = 0; i < r.FieldCount; i++)
            if (string.Equals(r.GetName(i), VolumeStatsSql.NotOnlineFilesColumn, StringComparison.Ordinal)) notOnlineAt = i;
        var rows = new List<DiskVolumeRow>();
        DateTime? serverUtc = null;
        var notOnlineFiles = 0;
        while (await r.ReadAsync(ct))
        {
            serverUtc ??= DateTime.SpecifyKind(r.GetDateTime(at), DateTimeKind.Utc);
            if (notOnlineAt >= 0 && !r.IsDBNull(notOnlineAt))
                notOnlineFiles = Convert.ToInt32(r.GetValue(notOnlineAt), System.Globalization.CultureInfo.InvariantCulture);
            rows.Add(new DiskVolumeRow(r.IsDBNull(db) ? null : r.GetString(db),
                r.IsDBNull(file) ? "" : r.GetString(file), r.IsDBNull(vol) ? "" : r.GetString(vol),
                r.IsDBNull(free) ? null : Convert.ToDouble(r.GetValue(free), System.Globalization.CultureInfo.InvariantCulture)));
        }
        // K14: a list the TOP may have cut is not judged for headroom (ChangeVerificationReadCap).
        if (ChangeVerificationReadCap.StateFor(rows.Count, RowCap) is { } capped) return DiskRead.Failed(capped);
        return rows.Count == 0 ? DiskRead.Failed(ChangeVerificationText.NoFileVisible) : new DiskRead(null, serverUtc, rows) { NotOnlineFiles = notOnlineFiles };
    }
}

/// <summary>
/// The real source: every connection string per server through <see cref="ServerConnection.GetConnectionString(string, string)"/>
/// (ServerListConnectionCensusTests). Query Store numbers come ONLY from <see cref="QueryStoreRuntimeStatsReader.ReadAsync"/>
/// (I2); the frozen hashes come from CodeHotspotsSql.TopHashes through the ONE hash-only seam
/// <see cref="QueryContextService.ReadTopHashesAsync"/> (C8; no statement text, plan or handle comes back, gate finding
/// G-H1), never GetTopQueriesAsync (that also reads plans, text, blocking and deadlocks). Guard: FreezeReadHashOnlyTests.
/// </summary>
public sealed class SqlChangeVerificationSource : IChangeVerificationSource
{
    public const int TopHashes = 20;
    private readonly ServerConnection _conn;
    private readonly string _server;

    public SqlChangeVerificationSource(ServerConnection conn, string server)
    {
        _conn = conn;
        _server = server;
    }

    public async Task<SQLTriage.Data.Services.PainNowSnapshot> SampleAsync(CancellationToken ct)
    {
        await using var c = new SqlConnection(_conn.GetConnectionString(_server, "master"));
        return await SQLTriage.Data.Services.PainNowSampler.SampleForChangeCheckAsync(c, ct);
    }

    public Task<CounterRead> ReadCountersAsync(CancellationToken ct) =>
        ChangeVerificationCountersReader.ReadAsync(_conn.GetConnectionString(_server, "master"), ct);

    public Task<AutogrowthRead> ReadAutogrowthAsync(DateTime fromServerUtc, DateTime toServerUtc, CancellationToken ct) =>
        DefaultTraceAutogrowthReader.ReadAsync(_conn.GetConnectionString(_server, "master"), fromServerUtc, toServerUtc, ct);

    public Task<DatabaseIdRead> ReadDatabaseIdsAsync(CancellationToken ct) =>
        ChangeVerificationDatabaseReader.ReadAsync(_conn.GetConnectionString(_server, "master"), ct);

    public async Task<HashRead> ReadTopHashesAsync(int dbId, CancellationToken ct)
    {
        try
        {
            await using var c = new SqlConnection(_conn.GetConnectionString(_server, "master"));
            await c.OpenAsync(ct);
            var rows = await QueryContextService.ReadTopHashesAsync(c, dbId, ct);
            // The capture freezes them (QueryStoreMetric.FreezeHashes: no NULL or all-zero hash, top 20).
            return new HashRead(rows.Select(r => r.QueryHash).ToList());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception ex) { return new HashRead(Array.Empty<string>(), ChangeVerificationFailure.Classify(ex)); }
    }

    public Task<QueryStoreTrendResult> ReadQueryStoreAsync(QueryStoreTrendWindow window, IReadOnlyList<(int DbId, string QueryHash)> queries, CancellationToken ct) =>
        new QueryStoreRuntimeStatsReader().ReadAsync(_conn, _server, window, queries, ct);

    public Task<BackupRead> ReadBackupsAsync(DateTime? fromServerUtc, DateTime toServerUtc, CancellationToken ct) =>
        ChangeVerificationBackupReader.ReadAsync(_conn.GetConnectionString(_server, "master"), fromServerUtc, toServerUtc, ct);

    public Task<DiskRead> ReadDiskAsync(CancellationToken ct) =>
        DiskHeadroomReader.ReadAsync(_conn.GetConnectionString(_server, "master"), ct);

    public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
}
