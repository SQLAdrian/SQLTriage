/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Models
{
    /// <summary>
    /// Represents a live SQL Server session from sys.dm_exec_sessions / sys.dm_exec_requests.
    /// Used by the real-time Sessions bubble view.
    ///
    /// <para>ONE ROW PER SESSION (INV-S1, lane live-pain-now 2026-09-27). A MARS session can hold
    /// several requests; the source query picks ONE of them (a blocked request first, else the
    /// longest-running), so a session_id never repeats. Consumers still defend against a repeat:
    /// <c>SessionBubbleLayout.Dedupe</c>, pinned by SessionBubbleLayoutTests.</para>
    ///
    /// <para>UNITS (INV-S2). Every number says what it is: <see cref="LogicalReads"/> is logical
    /// reads (sys.dm_exec_sessions.logical_reads, 8-KB pages read from cache or disk) and
    /// <see cref="PhysicalReads"/> is physical reads (sys.dm_exec_sessions.reads). Until 2026-09-27
    /// the field called LogicalReads carried the PHYSICAL count. <see cref="MemoryUsageKB"/> is KB
    /// (memory_usage is 8-KB pages; the query multiplies by 8).</para>
    /// </summary>
    public class SessionInfo
    {
        public int SPID { get; set; }
        public string LoginName { get; set; } = "";
        public string HostName { get; set; } = "";
        public string DatabaseName { get; set; } = "";
        public string SessionStatus { get; set; } = "";
        public long CpuTime { get; set; }

        /// <summary>Logical reads by this session since login (8-KB pages; sys.dm_exec_sessions.logical_reads).</summary>
        public long LogicalReads { get; set; }

        /// <summary>Physical reads by this session since login (8-KB pages; sys.dm_exec_sessions.reads).</summary>
        public long PhysicalReads { get; set; }

        public long Writes { get; set; }
        public int OpenTransactionCount { get; set; }
        public string? RequestStatus { get; set; }
        public string? Command { get; set; }
        public string? WaitType { get; set; }
        public long WaitTime { get; set; }
        public int BlockingSessionId { get; set; }
        public long TotalElapsedTime { get; set; }
        public string? QueryText { get; set; }
        public string? ProgramName { get; set; }

        /// <summary>Number of distinct sessions whose request is blocked directly by this session.</summary>
        public int BlockedCount { get; set; }

        /// <summary>
        /// Every session in the chain beneath this one (direct victims and theirs), set by
        /// <see cref="SQLTriage.Data.BlockingChainCount.Annotate"/> after each read; never below <see cref="BlockedCount"/>.
        /// "Blocks N sessions" is always this N (fix round 2 C3).
        /// </summary>
        public int ChainBlockedCount { get; set; }

        /// <summary>True when this session blocks others and is not itself blocked: the head of a chain.</summary>
        public bool IsHeadBlocker { get; set; }

        /// <summary>Seconds since this session's oldest open transaction began; null when none is open.</summary>
        public int? TranAgeSec { get; set; }

        /// <summary>Seconds since the session's last request ended; null while a request is running.</summary>
        public int? IdleSec { get; set; }

        /// <summary>The current wait as "(Nms)WAIT_TYPE:resource"; null when the request is not waiting.</summary>
        public string? WaitInfo { get; set; }

        /// <summary>CPU ms of the CURRENT request only (not the session total in <see cref="CpuTime"/>).</summary>
        public long? RequestCpuMs { get; set; }

        /// <summary>Logical reads of the CURRENT request only (8-KB pages).</summary>
        public long? RequestLogicalReads { get; set; }

        /// <summary>sys.dm_exec_requests.percent_complete, for the commands that report it.</summary>
        public double? PercentComplete { get; set; }

        /// <summary>Memory grant requested by the current request, KB.</summary>
        public long? GrantRequestedKB { get; set; }

        /// <summary>Memory grant received by the current request, KB (null or 0 while waiting).</summary>
        public long? GrantGrantedKB { get; set; }

        /// <summary>True when the current request has asked for a memory grant and not received it.</summary>
        public bool WaitingForGrant { get; set; }

        /// <summary>tempdb pages this session allocated (session + running tasks), KB.</summary>
        public long? TempdbAllocKB { get; set; }

        /// <summary>tempdb space this session holds now (allocated minus deallocated), KB.</summary>
        public long? TempdbCurrentKB { get; set; }

        /// <summary>The statement the current request is running (offset-trimmed from the batch).</summary>
        public string? CurrentStatement { get; set; }

        /// <summary>Last batch sent by a SLEEPING session that holds an open transaction (dm_exec_input_buffer).</summary>
        public string? InputBuffer { get; set; }

        /// <summary>True if this session is being blocked by another session.</summary>
        public bool IsBlocked => BlockingSessionId > 0;

        /// <summary>True if session is sleeping/idle with an open transaction (dangerous).</summary>
        public bool IsIdleInTransaction =>
            OpenTransactionCount > 0 &&
            (SessionStatus?.Equals("sleeping", System.StringComparison.OrdinalIgnoreCase) == true);

        /// <summary>True if session has an active request running.</summary>
        public bool IsActive =>
            RequestStatus != null &&
            !RequestStatus.Equals("background", System.StringComparison.OrdinalIgnoreCase);

        /// <summary>True if session status is sleeping.</summary>
        public bool IsSleeping =>
            SessionStatus?.Equals("sleeping", System.StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>Activity score used for bubble sizing (higher = bigger).</summary>
        public double ActivityScore => CpuTime + LogicalReads + (Writes * 2);

        /// <summary>Memory used by the session, KB (sys.dm_exec_sessions.memory_usage pages x 8).</summary>
        public long MemoryUsageKB { get; set; }

        /// <summary>Row count from sys.dm_exec_requests when active.</summary>
        public long? RowCount { get; set; }
    }
}
