/* In the name of God, the Merciful, the Compassionate */

// Lane live-session-sampler (step 2a of the Live Sessions timeline, 2026-11-20; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2a-live-session-sampler.md). The immutable records one
// LiveSessionSampler tick publishes. INVARIANT S8: a sample is never changed after it is published; a read of the ring
// returns references to these records, never copies. Every member is init-only and every list is an array the composer
// builds once (LiveSampleMath.Compose) and never touches again. Pinned by LiveSampleMathTests and LiveSessionSamplerTests.

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Models
{
    /// <summary>What a published sample is: a reading, a failed batch (S9), or "nobody is watching" (S1).</summary>
    public enum LiveSampleKind { Data, Gap, Paused }

    /// <summary>S9: the fixed list a failed batch is put in. No exception text ever enters a sample.</summary>
    public enum LiveGapReason { Timeout, Login, Permission, Cancelled, Other }

    /// <summary>
    /// Lane live-sessions-timeline-lanes (step 2b): what an optional read inside the tick batch did. NotAsked: the batch did
    /// not run it (the ring read only once a minute, 4.5; a read whose input was missing, row C7); Read: it ran; Failed: the
    /// server refused it inside its own TRY/CATCH and the rest of the batch stood (rows C3, T17).
    /// </summary>
    public enum LiveReadStatus : byte { NotAsked, Read, Failed }

    /// <summary>
    /// tick batch did (io_status, ag_status, vol_status; LiveSessionSampler.TileStatusOf maps the number). NotAsked: not due
    /// this tick; Read; Failed: the read's own TRY/CATCH caught an error (its number rides beside it); Off: the AG read on a
    /// server with HADR off (A1); NotPermitted: the login lacks the VIEW ANY DEFINITION trio, so the read did not run (D18,
    /// A10). <see cref="LiveReadStatus"/> is not changed: its consumers' switches stay as they are.
    /// </summary>
    public enum LiveTileReadStatus : byte { NotAsked, Read, Failed, Off, NotPermitted }

    /// <summary>Step 4a: the roles of the database files on one drive (every role its files have).</summary>
    [Flags]
    public enum LiveDriveRoles : byte { None = 0, Data = 1, Logs = 2, Tempdb = 4, Other = 8 }

    /// <summary>
    /// Step 4a, 4.2 (D3; rows D1 to D22): one drive's IO over ONE interval between two io reads, as LiveTileMath summed it
    /// from the files' deltas. <see cref="VolumeKey"/> is the volume_id (M5), or "" for the one "all database files" interval
    /// (<see cref="AllFiles"/>: D18 no VIEW ANY DEFINITION, D16b no volume map yet). <see cref="Seconds"/> is the interval on
    /// the server's ms_ticks clock (M3). Total and available bytes come from the last volume read that mapped the drive
    /// (null: never mapped, or <see cref="AllFiles"/>). <see cref="WorstReadMs"/> and <see cref="WorstWriteMs"/> are the
    /// worst FILE's ms per operation among files with at least ceil(4 x seconds) operations of that kind, the alerts' own
    /// rule (M7, C2-M5); null when no file reaches it (D22). Counters are the interval's sums; never negative (V3).
    /// </summary>
    public sealed record LiveDriveInterval(string VolumeKey, string? MountPoint, string? VolumeName, LiveDriveRoles Roles, double Seconds,
        long Reads, long Writes, long BytesRead, long BytesWritten, long StallReadMs, long StallWriteMs,
        long? TotalBytes, long? AvailableBytes, int FilesCounted, int FilesSkipped, double? WorstReadMs, double? WorstWriteMs,
        bool AllFiles);

    /// <summary>
    /// C2-M1: compared by value). The input of <c>LiveTileMath.Deltas</c>, the one per-file delta function.
    /// </summary>
    public readonly record struct LiveFileCounters(int DatabaseId, int FileId, long Reads, long Writes, long BytesRead,
        long BytesWritten, long StallReadMs, long StallWriteMs, long? FileHandle);

    /// <summary>Step 4a (M10): one file's change over one interval; never negative (a reset file has none, D3).</summary>
    public readonly record struct LiveFileDelta(int DatabaseId, int FileId, long Reads, long Writes, long BytesRead,
        long BytesWritten, long StallReadMs, long StallWriteMs);

    /// <summary>
    /// LiveTileMath's derivation as DATA, never text: <see cref="Drawn"/> (a tile is drawn for it), <see cref="SeenFromSecondary"/>
    /// (this server's own replica of that AG is a SECONDARY, so only the local replica is drawn, A5), <see cref="MayColour"/>
    /// (A11: only a remote replica seen from the primary is coloured, as both AG alerts read is_local = 0). Queues are KB and
    /// rates KB/s as SQL reports them; a null is "not reported" (A4, A6), never 0.
    /// </summary>
    public sealed record LiveAgReplica(string AgName, bool IsDistributed, string ReplicaName, bool? IsLocal, string? Role,
        string? ConnectedState, string? SyncHealth, int? Databases, long? SendQueueKb, long? SendRateKbs, long? RedoQueueKb,
        long? RedoRateKbs, long? LagSeconds, long? MaxDbSendRedoKb, long? MaxDbRedoKb, bool Drawn, bool SeenFromSecondary, bool MayColour);

    /// <summary>
    /// Step 4a, 4.2: what the tile strip reads from ONE sample that carried an io read (<see cref="LiveSample.Tiles"/>). The
    /// three statuses with their error numbers (M2; no error text, S9); the drive intervals (empty on a first read, a
    /// restart, a failed read: <see cref="Interval"/> says which); the AG rows of this read; and how many folders the volume
    /// map holds (D21: "drives mapped in turn: N of M folders" while <see cref="FoldersMapped"/> is under
    /// <see cref="FoldersTotal"/>). <see cref="FilesUnmapped"/> files contributed nothing because no volume read has mapped
    /// their folder yet (D6, D21); <see cref="FilesNoVolume"/> because their volume call failed (D7). <see cref="VolStatus"/>
    /// and <see cref="VolError"/> are the NEWEST volume read's at or before this io read (a volume read may run in a batch
    /// with no io read). <see cref="DbsSkipped"/>: databases whose own file-stats call failed inside the io loop (SR1, SR-f).
    /// <see cref="IoEverySeconds"/>: the io cadence in force after this read (SR2; the strip says "drives read every N s"
    /// when it is over 10).
    /// </summary>
    public sealed record LiveTiles(LiveTileReadStatus IoStatus, int? IoError, LiveTileReadStatus AgStatus, int? AgError,
        LiveTileReadStatus VolStatus, int? VolError, LiveTileInterval Interval, IReadOnlyList<LiveDriveInterval> Drives,
        IReadOnlyList<LiveAgReplica> Replicas, int FoldersMapped, int FoldersTotal, int FilesUnmapped, int FilesNoVolume,
        int DbsSkipped, int IoEverySeconds);

    /// <summary>
    /// Step 4a, 4.2: whether an io read gave an interval. Interval: yes. FirstRead: the loop's first io read, baselines only
    /// (D1). Restarted: every baseline restarted (D10 a gap over max(3 x 10 s, 3 x tick), D17 the clock moved back). NotRead:
    /// the io read failed (D15), baselines kept.
    /// </summary>
    public enum LiveTileInterval : byte { Interval, FirstRead, Restarted, NotRead }

    /// <summary>
    /// Step 2b, 4.4 (U2): one statement's key. The text is fetched once per key per server while the key stays cached
    /// (LiveSessionSampler's text cache). Equality is over the handle's BYTES, both offsets and <see cref="IsMostRecentBatch"/>
    /// (the last one only decides the "last batch:" label; a request's whole-batch key and a no-request row's key are two keys).
    /// Pinned by LiveSampleMathTests.T_key_equality_is_over_the_handle_bytes_and_offsets.
    /// </summary>
    public sealed record LiveStatementKey(byte[] Handle, int StartOffset, int EndOffset, bool IsMostRecentBatch)
    {
        /// <summary>A handle a key may be made from: present, not empty and not all zero bytes (row T12).</summary>
        public static bool IsUsable(byte[]? handle) => handle != null && handle.Length > 0 && handle.Any(b => b != 0);

        public bool Equals(LiveStatementKey? other) =>
            other is not null && StartOffset == other.StartOffset && EndOffset == other.EndOffset
            && IsMostRecentBatch == other.IsMostRecentBatch && Handle.AsSpan().SequenceEqual(other.Handle);

        public override int GetHashCode()
        {
            var h = new HashCode();
            h.AddBytes(Handle);
            h.Add(StartOffset);
            h.Add(EndOffset);
            h.Add(IsMostRecentBatch);
            return h.ToHashCode();
        }
    }

    /// <summary>
    /// Step 2b, 4.5: one scheduler-monitor ring record as read in a tick batch: its second on the SERVER's UTC clock (step
    /// 1's conversion, CpuRingRecord.Shred), SQL Server's CPU percent, and the machine's idle percent (null on Linux or when
    /// the record has none: no whole-machine line, row L10).
    /// </summary>
    public sealed record LiveMachineCpu(DateTime ServerUtc, int SqlPercent, int? IdlePercent);

    /// <summary>
    /// Step 4b (lane live-timeline-chips-4b, brief 4.1 with critic rulings C2-H1, C2-M1, C3-H1): what one chk read returned
    /// (the tick batch's set 8, once a minute). <see cref="MemoryStatus"/>: the two low-memory signals' read
    /// (<see cref="LowSignal"/> = dm_os_sys_memory.system_low_memory_signal_state, <see cref="ProcessLow"/> =
    /// dm_os_process_memory.process_physical_memory_low; both false unless read). <see cref="TempdbStatus"/>: tempdb percent full
    /// by the shipped tempdb_space_used expression (<see cref="TempdbPercent"/> null: no size reported, row S4). Failed: the
    /// read's own TRY/CATCH caught an error, its number beside it (300: VIEW SERVER STATE was denied).
    /// </summary>
    public sealed record LiveChkReading(LiveReadStatus MemoryStatus, int? MemoryError, bool LowSignal, bool ProcessLow,
        LiveReadStatus TempdbStatus, int? TempdbError, double? TempdbPercent);

    /// <summary>The band a working session is drawn in (brief section 4, "Bands"; SessionWaitBands.Of decides).</summary>
    public enum LiveBand : byte { Blocked, OnCpu, WaitingForCpu, LogWrite, Disk, Other, IdleInTransaction, IdleWait }

    /// <summary>
    /// What does not change for one session between samples, so the ring holds it once (the brief's ring budget): its
    /// id, its login time (a pooled reuse moves it: P1 (b), PROVED on NEW2022 and OLD2017), and who it is.
    /// </summary>
    public sealed record LiveSessionIdentity(int SessionId, DateTime LoginTime, string ProgramName, string? HostName, string? LoginName);

    /// <summary>
    /// Step 3 (lane live-sessions-timeline-bubbles, brief 4.1): the key a selected session is held by on the timeline page.
    /// A session id with a new login time is another connection, so another key (shape row S4). The page's bubbles and
    /// strip chips raise it; LiveBubbleLayout reads it only to ring the selected bubble.
    /// </summary>
    public sealed record LiveSessionKey(int SessionId, DateTime LoginTime)
    {
        /// <summary>The key of <paramref name="row"/>'s session.</summary>
        public static LiveSessionKey Of(LiveSessionRow row) =>
            new((row ?? throw new ArgumentNullException(nameof(row))).Session.SessionId, row.Session.LoginTime);
    }

    /// <summary>Step 3, 4.4: which card button a read answers.</summary>
    public enum LiveCardPart : byte { FullText, Plan }

    /// <summary>
    /// Step 3, 4.4 (critic rulings F8, F9, S2, S11): one card read's parameters, made from a row of the shown sample by
    /// <see cref="For"/>. <see cref="IdleHolder"/>: the session has no request, so Plan reads the cached plans of its last
    /// batch (mode 2). A request with no statement key reads its live plan with no offset test and no cached part (P9r).
    /// <see cref="PlanHandle"/> and <see cref="EndOffset"/> (critic ruling T4): the busiest-statements panel's plan press,
    /// made by <see cref="ForTopQuery"/>; a plan handle chooses mode 3.
    /// </summary>
    public sealed record LiveCardAsk(LiveCardPart Part, int SessionId, int? RequestId, DateTime? StartTime,
        int? StatementStartOffset, byte[]? Handle, bool IdleHolder, byte[]? PlanHandle = null, int? EndOffset = null)
    {
        /// <summary>
        /// T4, Y-TQ1 point 4: the Plan ask for a busiest-statements row: the plan handle and statement offsets its details
        /// batch read (mode 3; no session, no statement handle), or null when the row has no plan handle.
        /// </summary>
        public static LiveCardAsk? ForTopQuery(LiveQsDetail detail)
        {
            if (detail == null) throw new ArgumentNullException(nameof(detail));
            return detail.PlanHandle == null ? null
                : new LiveCardAsk(LiveCardPart.Plan, 0, null, null, detail.StartOffset, null, false, detail.PlanHandle, detail.EndOffset);
        }

        /// <summary>
        /// The ask for <paramref name="part"/> on <paramref name="row"/>, or null when the button has nothing to read: Full
        /// query with no statement key ("no statement handle", P9r); Plan for a session with neither a request nor a last
        /// batch.
        /// </summary>
        public static LiveCardAsk? For(LiveSessionRow row, LiveCardPart part)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            var key = row.Statement;
            var sid = row.Session.SessionId;
            if (part == LiveCardPart.FullText)
                return key == null ? null : new LiveCardAsk(part, sid, null, null, null, key.Handle, false);
            if (row.Request is { } rq)
                return new LiveCardAsk(part, sid, rq.RequestId, rq.StartTime, key?.StartOffset, key?.Handle, false);
            return key is { IsMostRecentBatch: true } ? new LiveCardAsk(part, sid, null, null, null, key.Handle, true) : null;
        }
    }

    public sealed record LiveCardPlan(byte Part, int StartOffset, int EndOffset, string PlanXml, DateTime? LastRun);

    /// <summary>
    /// Step 3, 4.4 (critic rulings F9, S2): what one card read returned. Full query: <see cref="Live"/> is the text read's
    /// status and <see cref="Text"/> its text (null: no longer cached); Plan: the live and cached parts' statuses and the
    /// plans found. <see cref="ServerNow"/> is the server's local clock; <see cref="Cost"/> the batch's own cost (null: "not
    /// measured", row C1). Held only in the page's memory while the card shows that session (B4).
    /// </summary>
    public sealed record LiveCardResult(LiveReadStatus Live, LiveReadStatus Cached, DateTime? ServerNow, string? Text,
        IReadOnlyList<LiveCardPlan> Plans, LiveOwnCost? Cost);

    /// <summary>
    /// What does not change for one request between samples: the key S6 names (request id and start time, with the
    /// session's) and the statement's query_hash (null when the server sent none). No sql_handle and no statement offsets
    /// in step 2a (builder stop ruling B1: they cost the ring about 200 bytes a row; they return with step 2b's text
    /// cache), and no text is read (S4).
    /// </summary>
    public sealed record LiveRequestIdentity(int RequestId, DateTime StartTime, string? Command, ulong? QueryHash)
    {
        /// <summary>"0x" and sixteen hex digits, or "" when the server sent no hash.</summary>
        public string QueryHashText => QueryHash is { } h ? "0x" + h.ToString("X16", System.Globalization.CultureInfo.InvariantCulture) : "";
    }

    /// <summary>One request's counters, for a session's OTHER requests (MARS, row M1); the shown one is on the row.</summary>
    public sealed record LiveRequestCounters(LiveRequestIdentity Request, string? Status, string? WaitType,
        int BlockingSessionId, long CpuMs, long LogicalReads);

    /// <summary>
    /// One SESSION in one sample (requests folded, row M1: a blocked request first, else the longest running). The
    /// shown request's fields are inline; <see cref="OtherRequests"/> is null unless the session had more than one.
    /// A rate is null when none may be shown (rows R2, R5, a first sight); <see cref="RateIsFloor"/> means "at least"
    /// (rows R3, R4).
    /// </summary>
    public sealed record LiveSessionRow
    {
        public required LiveSessionIdentity Session { get; init; }
        public required string SessionStatus { get; init; }
        public string? DatabaseName { get; init; }
        /// <summary>
        /// the shown request's row (set 3's last column), or null when the server sent none. The card's Query Store read
        /// takes it with the request's query hash.
        /// </summary>
        public int? DatabaseId { get; init; }
        public int OpenTransactionCount { get; init; }
        public long SessionCpuMs { get; init; }
        public long SessionLogicalReads { get; init; }
        public DateTime? LastRequestStartTime { get; init; }
        /// <summary>
        /// Step 4b (lane live-timeline-chips-4b, brief 4.1): the session's last_request_end_time, on the server's LOCAL clock
        /// (C5); the IDLE chip's idle age is the sample's <see cref="LiveSample.ServerLocal"/> less this (R3). Null when the
        /// server sent none.
        /// </summary>
        public DateTime? LastRequestEndTime { get; init; }
        /// <summary>
        /// under the idle-holder guard; null when the read did not run, was refused or the row went between reads (row I4).
        /// </summary>
        public DateTime? TranBeginTime { get; init; }

        /// <summary>The shown request, or null when the session has none (idle in a transaction, or holding locks).</summary>
        public LiveRequestIdentity? Request { get; init; }
        public string? RequestStatus { get; init; }
        public string? WaitType { get; init; }
        public int WaitTimeMs { get; init; }
        /// <summary>Step 4b: the shown request's percent_complete (0 or null for a command that does not report it, row M3).</summary>
        public float? PercentComplete { get; init; }
        /// <summary>The server's blocking_session_id for the shown request (0 when none; below 0 is not a session, row W8).</summary>
        public int BlockingSessionId { get; init; }
        public long RequestCpuMs { get; init; }
        public long RequestLogicalReads { get; init; }
        public IReadOnlyList<LiveRequestCounters>? OtherRequests { get; init; }
        public int RequestCount { get; init; }

        public LiveBand Band { get; init; }
        /// <summary>No request and no open transaction, but named as a blocker: shown as "Idle, holding locks" (row W7).</summary>
        public bool HoldsLocksOnly { get; init; }
        /// <summary>Blocks somebody and is not blocked itself.</summary>
        public bool IsHeadBlocker { get; init; }
        /// <summary>Every session beneath this one (BlockingChainCount.Beneath); 0 when it blocks nobody.</summary>
        public int ChainCount { get; init; }
        /// <summary>The sessions this one blocks directly (BlockingChainCount.Direct).</summary>
        public int DirectCount { get; init; }

        /// <summary>
        /// Step 2b, 4.4: the statement's key (from the shown request's sql_handle and offsets; for a row with no request, from
        /// most_recent_sql_handle with offsets 0 and -1), or null (rows T12, T13, T17, T18). OtherRequests carry no key (T8).
        /// </summary>
        public LiveStatementKey? Statement { get; init; }

        public float? CpuMsPerSecond { get; init; }
        public float? ReadsPerSecond { get; init; }
        public bool RateIsFloor { get; init; }

        /// <summary>The blocker a reader is shown: the server's id when it names another session, else null (row W8).</summary>
        public int? Blocker => BlockingSessionId > 0 && BlockingSessionId != Session.SessionId ? BlockingSessionId : null;
    }

    /// <summary>
    /// One application (program_name) in one sample. Never a rate (brief section 4, Adrian's answer 2026-11-20): its
    /// session and sleeping counts, how many of its requests were on CPU at this tick (status running, or runnable and
    /// held a core since the previous sample: gate round 1 ruling G1, <see cref="SQLTriage.Data.Services.LiveSampleMath.OnCpuShareOfInterval"/>,
    /// or over its whole life when it began inside the interval: round 2 ruling N1, <see cref="SQLTriage.Data.Services.LiveSampleMath.MinLifeForBandMs"/>;
    /// the "on CPU in N of M samples" reading is built from it over the ring), and the CPU its working sessions used this interval as far as
    /// the samples can show, which is a floor ("at least").
    /// </summary>
    public sealed record LiveAppRow(string Name, int Sessions, int Sleeping, int RunningRequests, long CpuMsAtLeast);

    /// <summary>S5: this batch's own cost, read by the server for @@SPID in the batch's last statement.</summary>
    public sealed record LiveOwnCost(long CpuMs, long LogicalReads, long ElapsedMs);

    /// <summary>Counts per band over EVERY working session of a sample (not only the kept rows, row G1).</summary>
    public sealed record LiveBandCounts(int Blocked, int OnCpu, int WaitingForCpu, int LogWrite, int Disk, int Other, int IdleInTransaction)
    {
        public static readonly LiveBandCounts Zero = new(0, 0, 0, 0, 0, 0, 0);
        public int Working => Blocked + OnCpu + WaitingForCpu + LogWrite + Disk + Other + IdleInTransaction;
    }

    /// <summary>
    /// One published sample. A <see cref="LiveSampleKind.Data"/> sample carries the server's clock and the readings; a
    /// gap or paused sample carries no reading at all (the page shows "not read", never 0).
    /// </summary>
    public sealed record LiveSample
    {
        public required LiveSampleKind Kind { get; init; }
        public required string Server { get; init; }
        public int TickSeconds { get; init; }
        /// <summary>The app's clock when the sample was made.</summary>
        public DateTime MadeUtc { get; init; }
        /// <summary>The server's UTC clock (SYSUTCDATETIME()); null on a gap or paused sample.</summary>
        public DateTime? ServerUtc { get; init; }
        /// <summary>The server's local clock (SYSDATETIME()), the clock login_time and start_time are in.</summary>
        public DateTime? ServerLocal { get; init; }
        /// <summary>Server seconds since the previous data sample in the ring; null on the first.</summary>
        public double? SecondsSincePrevious { get; init; }
        public LiveGapReason? GapReason { get; init; }
        /// <summary>SQL error / certificate error code from a failed tick read, used only for FixHints lookup (no driver message text).</summary>
        public int? GapErrorNumber { get; init; }
        /// <summary>Pre-classified Msg 300 VIEW SERVER STATE refusal boolean from the failed tick read.</summary>
        public bool GapServerStateDenied { get; init; }

        public IReadOnlyList<LiveSessionRow> Rows { get; init; } = Array.Empty<LiveSessionRow>();
        public LiveBandCounts BandCounts { get; init; } = LiveBandCounts.Zero;
        public int IdleWaiters { get; init; }
        public int Sleepers { get; init; }
        public int UserSessions { get; init; }
        public IReadOnlyList<LiveAppRow> Applications { get; init; } = Array.Empty<LiveAppRow>();
        public int? CpuCount { get; init; }
        public long? ProcessCpuMs { get; init; }
        /// <summary>SQL Server's share of the whole machine since the previous sample (premise P2); null when absent (row R6).</summary>
        public double? SqlServerCpuPercent { get; init; }
        /// <summary>Null when the own-cost row was missing (row C1: "not measured").</summary>
        public LiveOwnCost? OwnCost { get; init; }
        /// <summary>Working sessions beyond the 200 kept rows (row G1).</summary>
        public int RowsDropped { get; init; }

        /// <summary>Step 2b, 4.4: the text batch's own cost on the sample of the tick that ran one; null otherwise (row T15).</summary>
        public LiveOwnCost? TextCost { get; init; }
        /// <summary>Step 2b, 4.5: the ring records newly read in this batch, oldest first; null when the batch read none.</summary>
        public IReadOnlyList<LiveMachineCpu>? MachineCpu { get; init; }
        /// <summary>Step 2b: the ring read's status in this batch (rows C3, C6, C7).</summary>
        public LiveReadStatus RingStatus { get; init; }
        /// <summary>Step 2b (rest builder stop ruling Y1): the connections read's status (Failed: no "last batch" keys, row T17).</summary>
        public LiveReadStatus ConnectionsStatus { get; init; }
        /// <summary>The server runs on Linux (the ring's idle figure is not read there).</summary>
        public bool IsLinux { get; init; }
        /// <summary>Step 2b, 4.6 (X4): the smallest tick the watching viewers chose; <see cref="TickSeconds"/> is the tick in force.</summary>
        public int RequestedTickSeconds { get; init; }
        /// <summary>Step 2b, 4.6: why the tick in force differs from the requested one; null when it does not.</summary>
        public string? StretchReason { get; init; }
        /// <summary>
        /// Step 4a, 4.2: the tile strip's reading, set ONLY on a sample whose batch ran the io read (at the cadence
        /// LiveTileMath.IoReadEveryFor sets, SR2 and SR-l); null otherwise. The page reads it through LiveTileMath.At (C3-H2), never from the
        /// sample on show directly.
        /// </summary>
        public LiveTiles? Tiles { get; init; }
        /// <summary>
        /// Step 4b (C3-M7): the chk reading, set ONLY on a sample whose batch ran the chk read (LiveTileMath.ChkDue); null
        /// otherwise. The chips read it through LiveTileMath.At at the page's TileShownUtc (C3-H3), never from the sample on show.
        /// </summary>
        public LiveChkReading? Chk { get; init; }
    }
}
