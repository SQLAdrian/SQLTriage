/* In the name of God, the Merciful, the Compassionate */
/*
 * SqlServerRun: THE house run id of a SQL Server instance start, as T-SQL over sys.dm_os_sys_info: the start time in
 * style 126, a '|', then sqlserver_start_time_ms_ticks. Two reads with an equal run id are in the same instance start;
 * a restart changes it. Spliced by ResourceHistoryCollectorService.CpuBatchSql (the CPU ring mark, rows C13 to C17) and
 * by MissingIndexSnapshotReader (lane missing-index-dmv-snapshots-survive-restart, D2), so both key a run the same way.
 * Both editions. The columns are unqualified: splice it into a statement whose FROM is sys.dm_os_sys_info.
 */

namespace SQLTriage.Data.Services
{
    internal static class SqlServerRun
    {
        internal const string IdSql =
            "CONVERT(varchar(23), sqlserver_start_time, 126) + N'|' + CONVERT(varchar(20), sqlserver_start_time_ms_ticks)";
    }
}
