/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// One read of a server's live state by <see cref="PainNowSampler"/> (lane live-pain-now, stage B,
    /// 2026-09-27). Pure data: the analyzer (<see cref="PainNowAnalyzer"/>) is the only thing that reads meaning
    /// into it. Cumulative counters (waits, file I/O) are stored RAW; rates exist only as the difference between
    /// two snapshots of the same server (INV-P1).
    /// </summary>
    public sealed class PainNowSnapshot
    {
        /// <summary>The server as the connection named it (<c>SqlConnection.DataSource</c>).</summary>
        public string Server { get; init; } = "";

        /// <summary>SYSUTCDATETIME() on the server, read at the start of the batch.</summary>
        public DateTime SampledUtc { get; init; }

        /// <summary>sys.dm_os_sys_info.sqlserver_start_time; a change means a restart (R-M6).</summary>
        public DateTime? SqlServerStartTime { get; init; }

        /// <summary>SERVERPROPERTY('IsHadrEnabled'); null when the AG section failed.</summary>
        public bool? HadrEnabled { get; init; }

        /// <summary>Section name (<see cref="PainNowSampler.Sections"/>) to the reason it could not be read.</summary>
        public Dictionary<string, string> Unavailable { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public List<WaitStatRow> Waits { get; init; } = new();
        public List<BlockedTaskRow> Blocked { get; init; } = new();
        public List<HeadSessionRow> Heads { get; init; } = new();
        public WorkerRow? Workers { get; init; }
        public List<GrantWaiterRow> GrantWaiters { get; init; } = new();
        public List<FileIoRow> Files { get; init; } = new();
        public TempdbRow? Tempdb { get; init; }
        public List<LogSpaceRow> Logs { get; init; } = new();
        public List<JobFailureRow> JobFailures { get; init; } = new();
        public List<AgHealthRow> AgUnhealthy { get; init; } = new();

        /// <summary>
        /// The SQL Agent job history limiter as read this sample. Null when the limiter section failed (then
        /// <see cref="Unavailable"/> names it) AND when it does not apply to this engine (no SQL Server Agent: no row and
        /// no reason). The analyzer tells the two apart by <see cref="Has"/>.
        /// </summary>
        public LimiterRow? Limiter { get; init; }

        public bool Has(string section) => !Unavailable.ContainsKey(section);
    }

    /// <summary>sys.dm_os_wait_stats, cumulative since startup or the last clear.</summary>
    public sealed record WaitStatRow(string WaitType, long Tasks, long WaitMs, long SignalMs);

    /// <summary>One blocked session and its direct blocker (sys.dm_os_waiting_tasks, longest task wait).</summary>
    public sealed record BlockedTaskRow(int BlockedSpid, int BlockerSpid, long WaitMs, string? WaitType);

    /// <summary>A session that blocks others and is not blocked itself.</summary>
    public sealed record HeadSessionRow(
        int Spid, string? Status, int OpenTran, bool HasRequest, string? Login, string? Host,
        string? Program, string? Database, int? IdleSec, string? InputBuffer);

    /// <summary>
    /// THREADPOOL waiters now; VISIBLE ONLINE schedulers and their runnable tasks now. INV-E1 (stage E, 2026-09-28):
    /// the waiter count is judged only as the smaller of two samples of a usable window, and no THREADPOOL wait
    /// duration is read (an idle default instance showed 17 waiters "longest 43.8 h" that never reached wait stats).
    /// Pinned by PainNowAnalyzerTests.Worker_pressure_thresholds and
    /// PainNowAnalyzerTests.The_B1_replay_17_waiters_in_one_sample_and_nothing_accrued_raises_nothing.
    /// </summary>
    public sealed record WorkerRow(int ThreadpoolWaiters, int Schedulers, long Runnable);

    /// <summary>A query waiting for a memory grant (grant_time IS NULL).</summary>
    public sealed record GrantWaiterRow(int SessionId, long WaitMs, long RequestedKb);

    /// <summary>sys.dm_io_virtual_file_stats for one file, cumulative since startup.</summary>
    public sealed record FileIoRow(
        int DatabaseId, int FileId, string Database, string FileName, bool IsLog,
        long Reads, long ReadStallMs, long Writes, long WriteStallMs);

    /// <summary>
    /// Tasks waiting on PAGELATCH_* for a tempdb page right now: any tempdb page, not only allocation pages. INV-4
    /// (lane blocking-tree-chain-count, 2026-09-29): the count is judged only as the smaller of two samples of a usable
    /// window, and no wait duration is read. Pinned by PainNowAnalyzerTests.Tempdb_contention_thresholds and
    /// PainNowAnalyzerTests.A_B1_shaped_tempdb_replay_10_waiters_in_one_sample_raises_nothing.
    /// </summary>
    public sealed record TempdbRow(int Tasks);

    /// <summary>Percent Log Used for one database that has a sys.databases row.</summary>
    public sealed record LogSpaceRow(string Database, int PercentUsed, string? ReuseWait, bool CanGrow);

    /// <summary>An Agent job whose run ENDED inside the window with outcome failed.</summary>
    public sealed record JobFailureRow(string JobName, DateTime Ended, string? Message);

    /// <summary>An AG database replica whose synchronization_health is not HEALTHY.</summary>
    public sealed record AgHealthRow(string AgName, string Replica, string Database, string Health, string? State);

    /// <summary>
    /// msdb.dbo.sp_jobhistory_row_limiter as read this sample (lane bundle-agent-job-history-limiter-checks, 2026-11-19).
    /// <see cref="HistoryRows"/> is msdb.dbo.sysjobhistory's row count from partition statistics (null when not visible).
    /// <see cref="Executions"/>, <see cref="CpuMicroseconds"/> and <see cref="CachedTime"/> are the procedure's row in
    /// sys.dm_exec_procedure_stats, cumulative since <see cref="CachedTime"/>: null means no row (no data, not zero), and a
    /// rate exists only as the difference between two samples (INV-P1).
    /// </summary>
    public sealed record LimiterRow(long? HistoryRows, long? Executions, long? CpuMicroseconds, DateTime? CachedTime,
        List<LimiterRequestRow> Requests);

    /// <summary>
    /// One request running the limiter now, with the requests waiting behind its session (their count and the longest
    /// wait). <see cref="BlockerSpid"/> is 0 when the request is not blocked.
    /// </summary>
    public sealed record LimiterRequestRow(int Spid, long ElapsedMs, long CpuMs, int BlockerSpid, string? WaitType,
        int OpenTran, int Waiters, long LongestWaiterMs);

    public enum PainSeverity { Critical = 0, Warning = 1, Info = 2 }

    public enum PainSignal { Blocking, Waits, Workers, MemoryGrants, Storage, Tempdb, Log, Jobs, Availability, JobHistoryLimiter }

    /// <summary>
    /// One ranked row on the "What hurts now" panel. <see cref="WindowSeconds"/> is the measured window a
    /// rate was computed over; null means a point-in-time reading ("now").
    /// </summary>
    public sealed record PainItem(
        PainSeverity Severity, PainSignal Signal, string Title, string Value, string Where,
        string? DrillHref, double Impact, double? WindowSeconds, string? Detail);

    /// <summary>A signal this login could not read, with the reason.</summary>
    public sealed record PainSignalGap(PainSignal Signal, string Reason);

    /// <summary>What the panel shows for one refresh.</summary>
    public sealed class PainNowResult
    {
        public string Server { get; init; } = "";
        public DateTime SampledUtc { get; init; }

        /// <summary>Seconds between this sample and the previous one; null on the first sample.</summary>
        public double? WindowSeconds { get; init; }

        /// <summary>
        /// True only when there was NO previous sample. A previous sample that was too old, a restart or a counter
        /// reset starts a fresh window instead (fix round 2 G3): the subtitle says "fresh window", not "first sample".
        /// </summary>
        public bool FirstSample { get; init; }

        public IReadOnlyList<PainItem> Items { get; init; } = Array.Empty<PainItem>();

        /// <summary>Signals that answered AND could be judged this refresh (the empty state lists ONLY these).</summary>
        public IReadOnlyList<PainSignal> Checked { get; init; } = Array.Empty<PainSignal>();

        /// <summary>Delta signals that answered but have no usable previous sample yet.</summary>
        public IReadOnlyList<PainSignal> WarmingUp { get; init; } = Array.Empty<PainSignal>();

        /// <summary>Signals that failed, each with its reason (the "not visible" footnote).</summary>
        public IReadOnlyList<PainSignalGap> NotVisible { get; init; } = Array.Empty<PainSignalGap>();

        /// <summary>Things the operator should know about the numbers (a counter reset, a restart).</summary>
        public IReadOnlyList<string> Notices { get; init; } = Array.Empty<string>();

        /// <summary>Set when NO signal answered: why this server's live state cannot be seen.</summary>
        public string? CannotSee { get; init; }
    }
}
