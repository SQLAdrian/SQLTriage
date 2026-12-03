/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangePlan;

/// <summary>One pre-change check as read: what it expected, what the server said, when, and PASS or FAIL (I5).</summary>
public sealed record PreCheckRead(FixClass Class, FixPrecondition Precondition, string Value, DateTime? ReadAtUtc, bool Pass, string? Note);

/// <summary>The server's version and edition, read when the plan was generated.</summary>
public sealed record InstanceRead(string? Version, string? Edition, DateTime? ReadAtUtc, string? Failure);

/// <summary>The folder a log backup goes to (R5), and which source gave it; null folder = unknown.</summary>
public sealed record BackupFolderRead(string? Folder, bool FromMsdb, DateTime? ReadAtUtc, string? Failure);

/// <summary>Runs one read-only SELECT. The production runner is <see cref="ChangePlanProbes"/>; tests substitute a fake.</summary>
public interface IChangePlanProbeRunner
{
    Task<InstanceRead> ReadInstanceAsync(CancellationToken ct);
    Task<PreCheckRead> ReadAsync(FixClass cls, FixPrecondition precondition, CancellationToken ct);
    Task<BackupFolderRead> ReadBackupFolderAsync(string database, CancellationToken ct);
}

/// <summary>
/// THE live pre-change checks (lane change-plan-1, R6 and I3). Each <see cref="FixPreconditionKind"/> maps to ONE constant,
/// read-only SELECT in <see cref="Probes"/> (census ChangePlanProbeCensusTests: every kind has one, enumerated from the
/// enum). This is the ONLY type in the ChangePlan namespace that constructs a SqlCommand, and its command text is always
/// loaded from that table, never from a fix's statement: the type takes no ObjectFix at all (census, IL). Object names
/// travel as parameters, so the command text never changes. A probe that cannot read is FAIL with its reason, never PASS (I5).
/// </summary>
public sealed class ChangePlanProbes : IChangePlanProbeRunner
{
    /// <summary>Bounded: a plan's checks are quick catalog reads.</summary>
    public const int CommandTimeoutSeconds = 15;

    /// <summary>The instance read: version and edition (section 2).</summary>
    internal const string InstanceSql =
        "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)), CAST(SERVERPROPERTY('Edition') AS nvarchar(128));";

    /// <summary>THE probe table: ONE read-only SELECT per pre-check kind.</summary>
    internal static readonly IReadOnlyDictionary<FixPreconditionKind, string> Probes = new Dictionary<FixPreconditionKind, string>
    {
        // master: a database that is not ONLINE cannot be connected to.
        [FixPreconditionKind.DatabaseOnlineReadWrite] =
            "SELECT d.state_desc + N', ' + CASE d.is_read_only WHEN 1 THEN N'READ_ONLY' ELSE N'READ_WRITE' END FROM sys.databases AS d WHERE d.name = @db;",
        [FixPreconditionKind.EditionOffersOnline] =
            "SELECT N'EngineEdition ' + CAST(CAST(SERVERPROPERTY('EngineEdition') AS int) AS nvarchar(10));",
        // In the finding's database (OBJECT_ID resolves there); master for an instance-level value. Lane change-plan-2
        // (R8): the growth branch serves LogGrowth AND FileAutogrowth with no file-type filter (a logical file name is
        // unique within its database, so the name alone picks the file); the sp_configure classes read the CONFIGURED
        // value (sys.configurations.value: what their rollback restores) of the option the pre-check names.
        [FixPreconditionKind.CapturedValueStillCurrent] =
            "SELECT CASE"
            + " WHEN @what IN (N'LogGrowth', N'FileAutogrowth') THEN (SELECT TOP (1) CASE WHEN mf.is_percent_growth = 1 THEN CAST(mf.growth AS nvarchar(20)) + N'%' ELSE CAST(CAST(mf.growth AS bigint) * 8 AS nvarchar(20)) + N' KB' END"
            + " FROM sys.master_files AS mf WHERE mf.database_id = DB_ID(@db) AND mf.name = @name)"
            + " WHEN @what IN (N'MaxServerMemory', N'OptimizeForAdHoc', N'BackupChecksumDefault', N'BackupCompressionDefault')"
            + " THEN (SELECT TOP (1) CAST(c.value AS nvarchar(20)) FROM sys.configurations AS c WHERE c.name = @name)"
            + " WHEN @what = N'MemoryGrant' THEN (SELECT TOP (1) CAST(g.request_max_memory_grant_percent AS nvarchar(20)) + N'%' FROM sys.resource_governor_workload_groups AS g WHERE g.name = @name)"
            + " WHEN @what = N'StaleStatistics' THEN (SELECT TOP (1) CASE s.no_recompute WHEN 1 THEN N'NORECOMPUTE on' ELSE N'NORECOMPUTE off' END FROM sys.stats AS s"
            + " WHERE s.object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@object)) AND s.name = @name)"
            // Lane change-plan-2b (R5): tempdb's data-file count (@name NULL), or one data file's CURRENT size and growth,
            // written exactly as ObjectFixComposer.TempdbFileCount / TempdbFileState write Expected (whole MB, else KB).
            + " WHEN @what = N'TempdbFiles' AND @name IS NULL THEN (SELECT CAST(COUNT(*) AS nvarchar(20)) + N' data files' FROM tempdb.sys.database_files AS df WHERE df.type = 0)"
            + " WHEN @what = N'TempdbFiles' THEN (SELECT TOP (1)"
            + " CASE WHEN df.size % 128 = 0 THEN CAST(df.size / 128 AS nvarchar(20)) + N' MB' ELSE CAST(CAST(df.size AS bigint) * 8 AS nvarchar(20)) + N' KB' END + N', '"
            + " + CASE WHEN df.is_percent_growth = 1 THEN CAST(df.growth AS nvarchar(20)) + N'%' WHEN df.growth % 128 = 0 THEN CAST(df.growth / 128 AS nvarchar(20)) + N' MB'"
            + " ELSE CAST(CAST(df.growth AS bigint) * 8 AS nvarchar(20)) + N' KB' END"
            + " FROM tempdb.sys.database_files AS df WHERE df.type = 0 AND df.name = @name)"
            // Lane change-plan-2b: SIMPLE or FORCED, as ObjectFixComposer.ParameterizationSimple writes Expected.
            + " WHEN @what = N'ForcedParameterization' THEN (SELECT TOP (1) CASE d.is_parameterization_forced WHEN 1 THEN N'FORCED' ELSE N'SIMPLE' END FROM sys.databases AS d WHERE d.name = @db)"
            + " END;",
        [FixPreconditionKind.LogBackupRecent] =
            "SELECT N'last full: ' + ISNULL(CONVERT(nvarchar(30), MAX(CASE WHEN b.type = 'D' THEN b.backup_finish_date END), 120), N'none')"
            + " + N', last log: ' + ISNULL(CONVERT(nvarchar(30), MAX(CASE WHEN b.type = 'L' THEN b.backup_finish_date END), 120), N'none')"
            + " FROM msdb.dbo.backupset AS b WHERE b.database_name = @db;",
        // R5: (1) the folder of this database's most recent disk LOG backup, (2) the instance default (NULL before 2019).
        [FixPreconditionKind.BackupFolderKnown] =
            "SELECT TOP (1) x.folder, x.source FROM ("
            + " SELECT f.folder, N'msdb' AS source, 1 AS ord FROM (SELECT TOP (1) LEFT(mf.physical_device_name, LEN(mf.physical_device_name) - CHARINDEX(N'\\', REVERSE(mf.physical_device_name))) AS folder"
            + " FROM msdb.dbo.backupset AS bs JOIN msdb.dbo.backupmediafamily AS mf ON mf.media_set_id = bs.media_set_id"
            + " WHERE bs.database_name = @db AND bs.type = 'L' AND mf.device_type = 2 AND CHARINDEX(N'\\', mf.physical_device_name) > 0"
            + " ORDER BY bs.backup_finish_date DESC) AS f"
            + " UNION ALL SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000)), N'instance', 2 WHERE SERVERPROPERTY('InstanceDefaultBackupPath') IS NOT NULL"
            + ") AS x ORDER BY x.ord;",
        // Lane change-plan-2: BACKUP ... CHECKSUM can check only pages that carry a checksum. tempdb is never backed up.
        [FixPreconditionKind.DatabasesPageVerifyChecksum] =
            "SELECT CAST(COUNT(*) AS nvarchar(20)) + N' databases without PAGE_VERIFY CHECKSUM' FROM sys.databases AS d"
            + " WHERE d.database_id <> 2 AND d.page_verify_option_desc <> N'CHECKSUM';",
        // Lane change-plan-2b (R11): free MB on the volume of the tempdb data file the pre-check names (one per folder the
        // fix writes to). Judge compares it with the MB the fix adds there.
        [FixPreconditionKind.TempdbVolumeRoom] =
            "SELECT CAST(CAST(vs.available_bytes / 1048576 AS bigint) AS nvarchar(20)) + N' MB free' FROM sys.master_files AS mf"
            + " CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) AS vs WHERE mf.database_id = 2 AND mf.name = @name;",
        // Lane change-plan-2b (R10): runs IN the user database (DatabaseFor). The state, the days of history from the oldest
        // interval to now, and how many of the last 7 UTC dates (today and the 6 before it) hold an interval, all computed
        // on the server, so no client clock enters. The window is ObjectFixComposer.BaselineDays; Judge applies
        // ObjectFixComposer.HasQueryStoreBaseline to the parsed text.
        [FixPreconditionKind.QueryStoreBaseline] =
            "SELECT o.actual_state_desc + N', ' + CAST(CAST(ISNULL(h.days, 0) AS decimal(12,2)) AS nvarchar(20)) + N' days, '"
            + " + CAST(h.covered AS nvarchar(10)) + N' of the last 7 days covered'"
            + " FROM sys.database_query_store_options AS o CROSS JOIN (SELECT DATEDIFF_BIG(second, MIN(i.start_time), SYSDATETIMEOFFSET()) / 86400.0 AS days,"
            + " COUNT(DISTINCT CASE WHEN CAST(SWITCHOFFSET(i.start_time, N'+00:00') AS date) > CAST(DATEADD(day, -7, SYSUTCDATETIME()) AS date)"
            + " THEN CAST(SWITCHOFFSET(i.start_time, N'+00:00') AS date) END) AS covered FROM sys.query_store_runtime_stats_interval AS i) AS h;",
    };

    private readonly Func<string, string>? _connectionString;
    private readonly string? _noConnection;

    /// <param name="connectionString">database -> connection string (ServerConnection.GetConnectionString); null when the
    /// run's server has no single saved connection.</param>
    /// <param name="noConnection">Why there is no connection: every check then FAILs with it.</param>
    public ChangePlanProbes(Func<string, string>? connectionString, string? noConnection)
    {
        _connectionString = connectionString;
        _noConnection = noConnection;
    }

    /// <summary>Which database a probe connects to: the finding's own for CapturedValueStillCurrent (when it has one) and
    /// for QueryStoreBaseline (lane change-plan-2b: sys.database_query_store_options and the Query Store intervals are
    /// per-database views, so that probe must run IN the user database), master for the rest.</summary>
    internal static string DatabaseFor(FixPrecondition p) =>
        p.Kind is FixPreconditionKind.CapturedValueStillCurrent or FixPreconditionKind.QueryStoreBaseline && !string.IsNullOrEmpty(p.Database) ? p.Database : "master";

    private async Task<(List<object?[]> Rows, string? Error)> SelectAsync(string database, string sql, Action<SqlParameterCollection> bind, CancellationToken ct)
    {
        if (_connectionString is null) return (new List<object?[]>(), _noConnection ?? ChangePlanText.NoConnection);
        try
        {
            await using var conn = new SqlConnection(_connectionString(database));
            await conn.OpenAsync(ct).ConfigureAwait(false);
            // K10 (W5-02): every pre-check SELECT runs on the monitored server, so it carries the session-safety prefix
            // (ANSI_WARNINGS ON, READ UNCOMMITTED, LOCK_TIMEOUT; it sets no deadlock priority). The probe text itself still
            // comes only from Probes.
            await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            bind(cmd.Parameters);
            var rows = new List<object?[]>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return (rows, null);
        }
        catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
        {
            CancellationClassifier.LogCoincident(null, ex);
            if (ex is OperationCanceledException) throw;
            throw new OperationCanceledException("Operation cancelled", ex, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (new List<object?[]>(), SafeErrorText.ForSharedStore(ex, null));
        }
    }

    public async Task<InstanceRead> ReadInstanceAsync(CancellationToken ct)
    {
        var (rows, error) = await SelectAsync("master", InstanceSql, _ => { }, ct).ConfigureAwait(false);
        if (error is not null || rows.Count == 0) return new InstanceRead(null, null, null, error ?? ChangePlanText.NoRow);
        return new InstanceRead(rows[0][0] as string, rows[0][1] as string, DateTime.UtcNow, null);
    }

    public async Task<PreCheckRead> ReadAsync(FixClass cls, FixPrecondition p, CancellationToken ct)
    {
        if (!Probes.TryGetValue(p.Kind, out var sql)) return new PreCheckRead(cls, p, "", null, false, ChangePlanText.NoProbeFor(p.Kind));
        var (rows, error) = await SelectAsync(DatabaseFor(p), sql, ps =>
        {
            ps.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = p.Database });
            ps.Add(new SqlParameter("@what", System.Data.SqlDbType.NVarChar, 64) { Value = cls.ToString() });
            ps.Add(new SqlParameter("@schema", System.Data.SqlDbType.NVarChar, 128) { Value = (object?)p.Schema ?? DBNull.Value });
            ps.Add(new SqlParameter("@object", System.Data.SqlDbType.NVarChar, 128) { Value = (object?)p.Object ?? DBNull.Value });
            ps.Add(new SqlParameter("@name", System.Data.SqlDbType.NVarChar, 128) { Value = (object?)p.Name ?? DBNull.Value });
        }, ct).ConfigureAwait(false);
        var at = DateTime.UtcNow;
        if (error is not null) return new PreCheckRead(cls, p, "", at, false, ChangePlanText.CouldNotRead(error));
        var raw = rows.Count == 0 ? null : rows[0][0]?.ToString();
        var second = rows.Count == 0 || rows[0].Length < 2 ? null : rows[0][1]?.ToString();
        var (value, pass, note) = Judge(cls, p, raw, second);
        return new PreCheckRead(cls, p, value, at, pass, note);
    }

    public async Task<BackupFolderRead> ReadBackupFolderAsync(string database, CancellationToken ct)
    {
        var (rows, error) = await SelectAsync("master", Probes[FixPreconditionKind.BackupFolderKnown],
            ps => ps.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = database }), ct).ConfigureAwait(false);
        if (error is not null) return new BackupFolderRead(null, false, DateTime.UtcNow, error);
        if (rows.Count == 0 || rows[0][0] is not string folder || string.IsNullOrWhiteSpace(folder))
            return new BackupFolderRead(null, false, DateTime.UtcNow, null);
        return new BackupFolderRead(folder.TrimEnd('\\', '/'), string.Equals(rows[0][1] as string, "msdb", StringComparison.Ordinal), DateTime.UtcNow, null);
    }

    /// <summary>
    /// PASS or FAIL for one read (pure; tested offline in ChangePlanProbeTests). <paramref name="raw"/> null = the probe
    /// returned no row or NULL: FAIL, never PASS (I5). The value shown is the server's, formatted like the expected value.
    /// </summary>
    internal static (string Value, bool Pass, string? Note) Judge(FixClass cls, FixPrecondition p, string? raw, string? second = null)
    {
        switch (p.Kind)
        {
            case FixPreconditionKind.DatabaseOnlineReadWrite:
                if (raw is null) return ("", false, ChangePlanText.NoDatabaseFound(p.Database));
                return (raw, string.Equals(raw, p.Expected, StringComparison.OrdinalIgnoreCase), null);
            case FixPreconditionKind.EditionOffersOnline:
                if (raw is null) return ("", false, ChangePlanText.EditionUnreadable);
                // I2: the words are for the reader; PASS is judged on the RAW read.
                return (ChangePlanText.EditionRead(raw), raw is "EngineEdition 3" or "EngineEdition 8", null);
            case FixPreconditionKind.CapturedValueStillCurrent:
                if (raw is null) return ("", false, ChangePlanText.ValueUnreadable);
                var value = raw;
                if (ObjectFixComposer.GrowthClasses.Contains(cls) && raw.EndsWith(" KB", StringComparison.Ordinal)
                    && decimal.TryParse(raw[..^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                    value = ObjectFixComposer.FormatGrowth(kb / 1024m);
                if (string.Equals(p.Expected, ObjectFixComposer.AnyPercentGrowth, StringComparison.Ordinal))
                    return (value, value.EndsWith("%", StringComparison.Ordinal), ChangePlanText.PercentageNotRead);
                return (value, string.Equals(value, p.Expected, StringComparison.OrdinalIgnoreCase), null);
            case FixPreconditionKind.LogBackupRecent:
                if (raw is null) return ("", false, ChangePlanText.BackupHistoryUnreadable);
                // I2: the words are for the reader; PASS is judged on the RAW read.
                return (BackupValue(raw), !raw.StartsWith("last full: none", StringComparison.Ordinal), null);
            case FixPreconditionKind.DatabasesPageVerifyChecksum:
                if (raw is null) return ("", false, ChangePlanText.PageVerifyUnreadable);
                return (raw, string.Equals(raw, p.Expected, StringComparison.Ordinal), null);
            case FixPreconditionKind.TempdbVolumeRoom:
                if (raw is null) return ("", false, ChangePlanText.VolumeUnreadable);
                if (!TryLeadingNumber(raw, out var free)) return ("", false, ChangePlanText.CouldNotRead(raw));
                if (!TryLeadingNumber(p.Expected.StartsWith(RoomPrefix, StringComparison.Ordinal) ? p.Expected[RoomPrefix.Length..] : p.Expected, out var need))
                    return (Mb(free), false, ChangePlanText.ExpectedUnreadable(p.Expected));
                return (Mb(free), free >= need, null);
            case FixPreconditionKind.QueryStoreBaseline:
                if (raw is null) return ("", false, ChangePlanText.QueryStoreUnreadable);
                var parts = raw.Split(", ");
                if (parts.Length != 3 || !TryLeadingNumber(parts[1], out var days) || !TryLeadingNumber(parts[2], out var covered))
                    return ("", false, ChangePlanText.CouldNotRead(raw));
                var shown = parts[0] + ", " + days.ToString("0.##", CultureInfo.InvariantCulture) + " days, " + covered.ToString("0", CultureInfo.InvariantCulture)
                    + " of the last " + ObjectFixComposer.BaselineDays.ToString(CultureInfo.InvariantCulture) + " days covered";
                return (shown, ObjectFixComposer.HasQueryStoreBaseline(parts[0], days, (int)covered), null);
            case FixPreconditionKind.BackupFolderKnown:
                if (string.IsNullOrWhiteSpace(raw)) return ("", false, ChangePlanText.BackupFolderUnknown);
                return (raw.TrimEnd('\\', '/') + " (" + ChangePlanText.FolderSource(string.Equals(second, "msdb", StringComparison.Ordinal)) + ")", true, null);
            default:
                return ("", false, ChangePlanText.NoProbeFor(p.Kind));
        }
    }

    private const string RoomPrefix = "at least ";

    /// <summary>The LogBackupRecent probe's row: "last full: X, last log: Y", each X or Y a CONVERT style 120 time or "none".</summary>
    private static readonly Regex BackupReadShape = new(@"^last full: (?<full>.+?), last log: (?<log>.+)$", RegexOptions.CultureInvariant);

    /// <summary>The LogBackupRecent read in words (<see cref="ChangePlanText.BackupRead"/>); a read of any other shape is shown as it came.</summary>
    internal static string BackupValue(string raw)
    {
        var m = BackupReadShape.Match(raw);
        if (!m.Success) return raw;
        static string? Time(string t) => string.Equals(t, "none", StringComparison.Ordinal) ? null : t;
        return ChangePlanText.BackupRead(Time(m.Groups["full"].Value), Time(m.Groups["log"].Value));
    }

    private static string Mb(decimal mb) => mb.ToString("N0", CultureInfo.InvariantCulture) + " MB free";

    /// <summary>The number a read or an Expected starts with ("123456 MB free", "4,160 MB free", "7.50 days").</summary>
    private static bool TryLeadingNumber(string text, out decimal value)
    {
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] is '.' or ',')) end++;
        return decimal.TryParse(text[..end], NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }
}
