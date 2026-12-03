/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// build names (S2, S2b, S2c, S4, S6-S9, S8b, S10, S10b, S10c, S11, S11b, S12, S21, S23, S24, S28-S32) is a unit test in
// OwnImpactMathTests or OwnImpactCollectorTests.
//
// INVARIANTS (C2-20):
//  I1 (measure). Every enabled monitored server has, for each finished UTC hour, ONE stored row: a FLOOR of SQLTriage's share
//     of SQL Server's process CPU, shown as at least X%, or status "not measured: <reason>". Never 0% for could not measure.
//  I2 (attribution). Three figures: this process (program name is SQLTriage's by LiveSampleMath.IsSqlTriageApp AND host_name
//     equals Environment.MachineName, ignoring case, AND host_process_id equals Environment.ProcessId), this computer (program
//     name AND host_name), all SQLTriage (program name alone).
//  I3 (method counted). The sampler holds ONE non-pooled connection per server named SQLTriage-OwnImpact; its cost is inside
//     all three figures and is stored on its own as method_cpu_ms.
//  M1 (a floor). Per (session_id, login_time) the carried counters; a window's delta is the value now minus the value carried
//     from the previous good sample (a key first seen counts from 0; a counter lower than carried counts its current value).
//     The carry map lives across windows and hours and is never cleared at the hour change; an absent key is dropped.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SQLTriage.Data.Services
{
    /// <summary>A session incarnation (M1): a pooled reuse moves login_time, so it is a new key. login_time is server local
    /// time and is only compared with itself (C2-02). Row S29b (GR-7): OwnImpactMathTests.S29b_a_moved_login_time_is_a_new_incarnation_counted_from_zero.</summary>
    internal readonly record struct OwnImpactSessionKey(int SessionId, DateTime LoginTime);

    /// <summary>One row of result set 3 (a SQLTriage session's counters).</summary>
    internal sealed record OwnImpactSessionRow(int SessionId, DateTime LoginTime, string? HostName, int? HostProcessId, string? ProgramName,
        long CpuMs, long LogicalReads, long ElapsedMs, long TempdbPages, long? GrantedKb, byte[]? RecentHandle);

    /// <summary>One row of result set 4 (a SQLTriage running request).</summary>
    internal sealed record OwnImpactRequestRow(int SessionId, byte[]? SqlHandle, int StartOffset, int EndOffset, long CpuMs);

    /// <summary>One sample batch: result set 1 always; <paramref name="SetsRead"/> is false when the batch's IF skipped sets
    /// 2-4 (a standing reason, OwnImpactMath.StandingReason).</summary>
    internal sealed record OwnImpactSample(int? EngineEdition, int? Major, DateTime NowUtc, bool CanRead, bool SetsRead,
        long? SchedCpuMs, long? ProcessCpuMs, DateTime? StartTime,
        IReadOnlyList<OwnImpactSessionRow> Sessions, IReadOnlyList<OwnImpactRequestRow> Requests, int? CpuCount = null);

    /// <summary>One plan-cache row of the statement-stats read (result set 5). Worker and elapsed time are MICROSECONDS.</summary>
    internal sealed record OwnImpactStatRow(byte[] SqlHandle, int StartOffset, int EndOffset, DateTime CreationTime, long ExecutionCount,
        long WorkerTimeUs, long LogicalReads, long ElapsedUs, byte[]? QueryHash, string? Text);

    /// <summary>Who "this process" and "this computer" are (I2).</summary>
    internal readonly record struct OwnImpactIdentity(string MachineName, int ProcessId);

    /// <summary>One entry of top3_json (M4; text at most 120 characters).</summary>
    internal sealed record OwnImpactTopStatement(string? Hash, string? Text, long CpuMs, long Execs, long Reads);

    /// <summary>
    /// One stored row of own_impact_hourly (C2-11): one per server per finished UTC hour. The twelve figure columns and
    /// top3_json are null when <see cref="Status"/> is not measured. Every CPU, reads, elapsed and tempdb figure is an M1
    /// FLOOR (shown as "at least"). <see cref="ServerCpuCount"/> (SB-11, server_cpu_count) is the server's logical CPU count
    /// from the hour's last good sample that read it, null when none did. Written by HistoricalPerformanceService.WriteOwnImpactHour,
    /// read by TryGetOwnImpactHours (OwnImpactStoreTests round-trips every column).
    /// </summary>
    public sealed record OwnImpactHourRow(string ServerName, DateTime HourUtc, string Status, string MeasuredBy, int Samples,
        int CoveredSeconds, bool Partial, string StateAfter, long? ProcessCpuMs, long? ComputerCpuMs, long? AllCpuMs, long? MethodCpuMs,
        long? ServerProcessCpuMs, long? ServerSchedCpuMs, long? ComputerLogicalReads, long? ComputerElapsedMs, long? ComputerTempdbPages,
        long? ComputerMaxGrantKb, int? ComputerMaxSessions, int? AllMaxSessions, string? Top3Json, int? ServerCpuCount = null);

    /// <summary>The pure rules of Part G's measure (texts, attribution, share). State per server: <see cref="OwnImpactServerState"/>.</summary>
    internal static class OwnImpactMath
    {
        internal const string Measured = "measured";

        /// <summary>S11b: the process CPU counter did not move while the scheduler sum did; the share is over scheduler time.</summary>
        internal const string MeasuredSchedulerCpu = "measured (scheduler CPU)";

        internal const string NotMeasuredPrefix = "not measured: ";
        internal const string ReasonAzureSqlDatabase = "Azure SQL Database";
        internal const string ReasonNeedsVersion = "needs SQL Server 2016 or later";
        internal const string ReasonNeedsPermission = "needs VIEW SERVER STATE";
        internal const string ReasonNoServerCpu = "no SQL Server CPU in the window";

        /// <summary>An hour whose only good sample was a baseline (the first sample after a start, a restart or a resume) and
        /// that saw no failure: nothing was measured in it.</summary>
        internal const string ReasonNoWindow = "no window in the hour";

        /// <summary>S12: what the page shows when an hour's top3_json is an empty list.</summary>
        internal const string NoStatementText = "no SQLTriage statement in the plan cache";

        /// <summary>The governor's state written with each row (state_after, C2-04): OwnImpactGovernor.Decide returns one of
        /// these three; a row built without a governor carries normal.</summary>
        internal const string StateNormal = "normal";

        /// <summary>Over the ceiling with OwnImpact:SlowAtCeiling 0: warned, nothing slowed.</summary>
        internal const string StateFlagged = "flagged";

        /// <summary>Over the ceiling: warned, and the safe set runs every second due cycle.</summary>
        internal const string StateSlowed = "slowed";

        /// <summary>C2-14: an hour is partial when it covers fewer seconds than this (55 minutes).</summary>
        internal const int PartialBelowSeconds = 3300;

        /// <summary>C2-14 / S31: a window longer than this many sample periods is counted but adds no covered seconds.</summary>
        internal const int CoveredWindowFactor = 3;

        internal const int Top3TextMax = 120;

        internal static string NotMeasured(string reason) => NotMeasuredPrefix + reason;

        internal static bool IsMeasured(string status) => status == Measured || status == MeasuredSchedulerCpu;

        /// <summary>Rows S2, S2b, S4: the answer that does not change between samples (result set 1), or null when the server
        /// can be measured. Azure SQL Database first, then the version, then the permission.</summary>
        internal static string? StandingReason(int? engineEdition, int? major, bool canRead)
        {
            if (engineEdition == 5) return ReasonAzureSqlDatabase;
            if (major is null || major < 13) return ReasonNeedsVersion;
            if (!canRead) return ReasonNeedsPermission;
            return null;
        }

        /// <summary>M1 / S6: a counter's delta against its carried value: the whole value for a key first seen (null), the
        /// current value when it went DOWN (a reset), else the difference.</summary>
        internal static long Delta(long current, long? carried)
        {
            if (carried is not { } c) return current < 0 ? 0 : current;
            return current < c ? current : current - c;
        }

        /// <summary>I2 / S32: which of the three figures a row belongs to. A row whose program name is not SQLTriage's by
        /// <see cref="LiveSampleMath.IsSqlTriageApp"/> (Ordinal) belongs to none, whatever the server's collation matched.</summary>
        internal static (bool All, bool Computer, bool Process, bool Method) Classify(OwnImpactSessionRow row, OwnImpactIdentity id)
        {
            var all = LiveSampleMath.IsSqlTriageApp(row.ProgramName);
            var computer = all && string.Equals(row.HostName?.Trim(), id.MachineName, StringComparison.OrdinalIgnoreCase);
            var process = computer && row.HostProcessId == id.ProcessId;
            var method = process && string.Equals(row.ProgramName, OwnImpactSql.ApplicationName, StringComparison.Ordinal);
            return (all, computer, process, method);
        }

        /// <summary>The share a row's figures give (this computer over SQL Server's process CPU; over scheduler time for
        /// S11b), in percent, or null when it was not measured (never 0% for "could not measure", I1).</summary>
        internal static double? SharePercent(OwnImpactHourRow row) => SharePercent(row.ComputerCpuMs, row);

        /// <summary>One figure of a row (this computer, the measuring process or all SQLTriage) over the row's SQL Server CPU
        /// (<see cref="ServerCpuMs"/>), in percent; null when either is unknown (never 0% for "could not measure", I1).</summary>
        internal static double? SharePercent(long? figureCpuMs, OwnImpactHourRow row)
        {
            if (figureCpuMs is not { } own) return null;
            if (ServerCpuMs(row) is not { } d || d <= 0) return null;
            return 100.0 * own / d;
        }

        /// <summary>The SQL Server CPU a measured row's share divides by: the process CPU, or the scheduler time for S11b; null
        /// when the row was not measured.</summary>
        internal static long? ServerCpuMs(OwnImpactHourRow row) =>
            row.Status == Measured ? row.ServerProcessCpuMs
            : row.Status == MeasuredSchedulerCpu ? row.ServerSchedCpuMs : null;

        /// <summary>SB-11: this computer's share of the MACHINE in percent: 100 x computer CPU ms / (logical CPUs x covered
        /// seconds x 1000), the capacity from the hour's COVERED seconds, not 3600 (SB11-i). Null when the CPU count is unknown
        /// or 0, nothing was covered, or the hour was not measured (SB11-g). Tests: OwnImpactMathTests.SB11_machine_percent_*.</summary>
        internal static double? MachinePercent(long? computerCpuMs, int? cpuCount, int coveredSeconds)
        {
            if (computerCpuMs is not { } own || cpuCount is not { } n || n <= 0 || coveredSeconds <= 0) return null;
            return 100.0 * own / (n * (double)coveredSeconds * 1000.0);
        }

        internal static DateTime HourStart(DateTime utc) =>
            new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);

        internal static string Hex(byte[] bytes) => "0x" + Convert.ToHexString(bytes);

        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        internal static string Top3Json(IEnumerable<OwnImpactTopStatement> entries) => JsonSerializer.Serialize(entries.ToList(), Json);

        internal static List<OwnImpactTopStatement> ParseTop3(string json) =>
            JsonSerializer.Deserialize<List<OwnImpactTopStatement>>(json, Json) ?? new List<OwnImpactTopStatement>();
    }

    /// <summary>
    /// One server's measuring state (M1, C2-02): the carry map, the previous good sample, the hour in progress, the seen
    /// statement handles (at most 256, least recently seen out: S21) and the plan-cache carry. Pure; the collector owns one
    /// per server and drops it when its host stands down (C2-19), so the next sample is a first sample (S8).
    /// </summary>
    internal sealed class OwnImpactServerState
    {
        private readonly record struct Counters(long Cpu, long Reads, long Elapsed, long Tempdb);
        private readonly record struct StatCounters(long WorkerUs, long Execs, long Reads);

        private sealed class StatAgg
        {
            public string? Hash;
            public string? Text;
            public long WorkerUs, Execs, Reads;
        }

        private sealed class Hour
        {
            public DateTime Start;
            public int Samples, Windows;
            public double Covered;
            public bool Restart;
            public string? LastReason;
            public long Process, Computer, All, Method, ServerProcess, ServerSched, Reads, Elapsed, Tempdb, MaxGrantKb;
            public int MaxComputerSessions, MaxAllSessions;
            public int? CpuCount;
            public readonly Dictionary<string, StatAgg> Statements = new(StringComparer.Ordinal);
        }

        private readonly OwnImpactIdentity _id;
        private readonly string _measuredBy;
        private readonly int _sampleSeconds;

        private Dictionary<OwnImpactSessionKey, Counters> _carry = new();
        private DateTime? _prevNowUtc;
        private DateTime? _prevStart;
        private long _prevProcess, _prevSched;
        private Hour? _hour;

        /// <summary>S10e: the reason of the last attempt, null when it was good. An hour with no attempt at all (the host
        /// skipped it) is written with it (CloseIfLater).</summary>
        private string? _lastAttemptReason;

        private readonly LinkedList<string> _seenOrder = new();
        private readonly Dictionary<string, (byte[] Bytes, LinkedListNode<string> Node)> _seen = new(StringComparer.Ordinal);
        private Dictionary<string, StatCounters> _statCarry = new(StringComparer.Ordinal);
        private HashSet<string> _statHandlesSent = new(StringComparer.Ordinal);
        private long? _lastStatsMinute;

        internal OwnImpactServerState(string serverName, OwnImpactIdentity id, string measuredBy, int sampleSeconds)
        {
            ServerName = serverName;
            _id = id;
            _measuredBy = measuredBy;
            _sampleSeconds = sampleSeconds;
        }

        /// <summary>The configured server name (S24): the store key, never parsed.</summary>
        internal string ServerName { get; }

        /// <summary>Test view: the live keys of the carry map (S29).</summary>
        internal int CarriedKeys => _carry.Count;

        /// <summary>Test view: the hour in progress, or null.</summary>
        internal DateTime? HourInProgress => _hour?.Start;

        /// <summary>The handles the next statement-stats read sends, least recently seen first (at most 256, S21).</summary>
        internal IReadOnlyList<byte[]> SeenHandles() => _seenOrder.Select(k => _seen[k].Bytes).ToList();

        /// <summary>C2-07: the statement-stats read is due on the first sample at or after each whole minute (the server's
        /// clock), which includes the hour close.</summary>
        internal bool StatementsDue(DateTime nowUtc) => _lastStatsMinute != nowUtc.Ticks / TimeSpan.TicksPerMinute;

        /// <summary>
        /// One good sample (sets 2-4 read). Closes the hour in progress when this sample lies in a later UTC hour and
        /// returns its row (C2-11). Then: S8 (first sample, or the first after a restart, S9) every key is a baseline and
        /// nothing is counted; otherwise the window from the previous good sample goes WHOLE to this sample's hour (S30), its
        /// seconds count as covered only when it is no longer than 3 sample periods (S31), and each key's delta is counted
        /// into the figures its row belongs to (S6, S7, S28, S32). The carry becomes exactly this sample's keys (S29).
        /// </summary>
        internal IReadOnlyList<OwnImpactHourRow> Good(OwnImpactSample s)
        {
            var closed = CloseIfLater(s.NowUtc);
            _lastAttemptReason = null;
            var hour = Ensure(s.NowUtc);
            hour.Samples++;
            if (s.CpuCount is { } cpus) hour.CpuCount = cpus;

            var rows = s.Sessions.Where(r => LiveSampleMath.IsSqlTriageApp(r.ProgramName)).ToList();
            var sqlTriageSessions = new HashSet<int>(rows.Select(r => r.SessionId));
            foreach (var r in rows)
                if (r.RecentHandle is { Length: > 0 } h) See(h);
            foreach (var q in s.Requests)
                if (sqlTriageSessions.Contains(q.SessionId) && q.SqlHandle is { Length: > 0 } h) See(h);

            var classes = rows.Select(r => (Row: r, Class: OwnImpactMath.Classify(r, _id))).ToList();
            var computerRows = classes.Where(c => c.Class.Computer).Select(c => c.Row).ToList();
            hour.MaxAllSessions = Math.Max(hour.MaxAllSessions, rows.Count);
            hour.MaxComputerSessions = Math.Max(hour.MaxComputerSessions, computerRows.Count);
            hour.MaxGrantKb = Math.Max(hour.MaxGrantKb, computerRows.Sum(r => r.GrantedKb ?? 0));

            var process = s.ProcessCpuMs ?? 0;
            var sched = s.SchedCpuMs ?? 0;
            var restart = _prevNowUtc.HasValue
                && (_prevStart != s.StartTime || process < _prevProcess || sched < _prevSched);
            if (restart) hour.Restart = true;

            if (_prevNowUtc is { } prev && !restart)
            {
                var seconds = (s.NowUtc - prev).TotalSeconds;
                hour.Windows++;
                if (seconds > 0 && seconds <= OwnImpactMath.CoveredWindowFactor * _sampleSeconds) hour.Covered += seconds;
                hour.ServerProcess += process - _prevProcess;
                hour.ServerSched += sched - _prevSched;
                foreach (var (r, c) in classes)
                {
                    var had = _carry.TryGetValue(new OwnImpactSessionKey(r.SessionId, r.LoginTime), out var carried);
                    var cpu = OwnImpactMath.Delta(r.CpuMs, had ? carried.Cpu : null);
                    if (c.All) hour.All += cpu;
                    if (c.Process) hour.Process += cpu;
                    if (c.Method) hour.Method += cpu;
                    if (!c.Computer) continue;
                    hour.Computer += cpu;
                    hour.Reads += OwnImpactMath.Delta(r.LogicalReads, had ? carried.Reads : null);
                    hour.Elapsed += OwnImpactMath.Delta(r.ElapsedMs, had ? carried.Elapsed : null);
                    hour.Tempdb += OwnImpactMath.Delta(r.TempdbPages, had ? carried.Tempdb : null);
                }
            }

            var next = new Dictionary<OwnImpactSessionKey, Counters>();
            foreach (var r in rows)
                next[new OwnImpactSessionKey(r.SessionId, r.LoginTime)] = new Counters(r.CpuMs, r.LogicalReads, r.ElapsedMs, r.TempdbPages);
            _carry = next;
            _prevNowUtc = s.NowUtc;
            _prevStart = s.StartTime;
            _prevProcess = process;
            _prevSched = sched;
            return closed;
        }

        /// <summary>
        /// An attempt that measured nothing at <paramref name="timeUtc"/> (the server's clock for a standing answer, the app's
        /// UTC clock for a failure, C2-11): closes the hour in progress when the time lies in a later hour, and records the
        /// reason in the hour it falls in (S10: the row is written either way). A STANDING reason (S2, S2b, S4) also drops the
        /// carry, because the collector closes its connection; a failure keeps it, so the next good sample makes one longer
        /// window across the gap (S10b, S31).
        /// </summary>
        internal IReadOnlyList<OwnImpactHourRow> NotMeasured(DateTime timeUtc, string reason, bool standing)
        {
            var closed = CloseIfLater(timeUtc);
            Ensure(timeUtc).LastReason = reason;
            _lastAttemptReason = reason;
            if (standing) ResetCarry();
            return closed;
        }

        /// <summary>
        /// One statement-stats read (M4): per plan-cache key (handle, offsets, creation_time) the delta of worker time,
        /// executions and reads against the previous read, credited to the hour in progress (at the hour close that is the
        /// hour being closed, because the collector reads statements before it hands the sample to <see cref="Good"/>). A key
        /// not carried counts WHOLE when its handle was sent in the previous read (the plan was created since), else it is a
        /// baseline (the handle is new to the read). <paramref name="sent"/> is the handle list this read sent.
        /// </summary>
        internal void Statements(IReadOnlyList<byte[]> sent, IReadOnlyList<OwnImpactStatRow> rows, DateTime nowUtc)
        {
            _lastStatsMinute = nowUtc.Ticks / TimeSpan.TicksPerMinute;
            var next = new Dictionary<string, StatCounters>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                var handle = OwnImpactMath.Hex(r.SqlHandle);
                var statement = handle + "|" + r.StartOffset + "|" + r.EndOffset;
                var key = statement + "|" + r.CreationTime.Ticks;
                var current = new StatCounters(r.WorkerTimeUs, r.ExecutionCount, r.LogicalReads);
                next[key] = current;
                long worker, execs, reads;
                if (_statCarry.TryGetValue(key, out var c))
                {
                    worker = OwnImpactMath.Delta(current.WorkerUs, c.WorkerUs);
                    execs = OwnImpactMath.Delta(current.Execs, c.Execs);
                    reads = OwnImpactMath.Delta(current.Reads, c.Reads);
                }
                else if (_statHandlesSent.Contains(handle))
                {
                    worker = current.WorkerUs; execs = current.Execs; reads = current.Reads;
                }
                else continue;   // a baseline: the handle is new to the read
                if (_hour is null) continue;
                if (!_hour.Statements.TryGetValue(statement, out var agg)) _hour.Statements[statement] = agg = new StatAgg();
                agg.WorkerUs += worker;
                agg.Execs += execs;
                agg.Reads += reads;
                agg.Text ??= r.Text;
                agg.Hash ??= r.QueryHash is { Length: > 0 } qh ? OwnImpactMath.Hex(qh) : null;
            }
            _statCarry = next;
            _statHandlesSent = new HashSet<string>(sent.Select(OwnImpactMath.Hex), StringComparer.Ordinal);
        }

        /// <summary>S8 after a standing answer: the next good sample is a first sample.</summary>
        internal void ResetCarry()
        {
            _carry.Clear();
            _prevNowUtc = null;
            _prevStart = null;
            _prevProcess = 0;
            _prevSched = 0;
            _statCarry.Clear();
            _statHandlesSent.Clear();
        }

        private void See(byte[] handle)
        {
            var key = OwnImpactMath.Hex(handle);
            if (_seen.TryGetValue(key, out var e))
            {
                _seenOrder.Remove(e.Node);
                _seenOrder.AddLast(e.Node);
                return;
            }
            _seen[key] = (handle, _seenOrder.AddLast(key));
            while (_seen.Count > OwnImpactSql.MaxHandles)
            {
                var oldest = _seenOrder.First!;
                _seenOrder.RemoveFirst();
                _seen.Remove(oldest.Value);
            }
        }

        private Hour Ensure(DateTime utc) => _hour ??= new Hour { Start = OwnImpactMath.HourStart(utc) };

        /// <summary>
        /// Closes the hour in progress when <paramref name="utc"/> lies in a later hour, and fills EVERY hour skipped between
        /// them (GR-6, row S10e: attempts at 13:59:58 and 15:00:03 write 13 AND 14) with a not-measured row: the last
        /// attempt's reason (or "no window in the hour" when it was good), samples 0, covered 0, partial (I1). Tests:
        /// OwnImpactMathTests.S10e_every_skipped_hour_gets_a_not_measured_row_with_the_last_reason.
        /// </summary>
        private IReadOnlyList<OwnImpactHourRow> CloseIfLater(DateTime utc)
        {
            var target = OwnImpactMath.HourStart(utc);
            if (_hour is null || target <= _hour.Start) return Array.Empty<OwnImpactHourRow>();
            var rows = new List<OwnImpactHourRow> { Build(_hour) };
            for (var gap = _hour.Start.AddHours(1); gap < target; gap = gap.AddHours(1))
                rows.Add(Build(new Hour { Start = gap, LastReason = _lastAttemptReason }));
            _hour = null;
            return rows;
        }

        /// <summary>C2-11: the hour's row. Measured when it holds a window and SQL Server's CPU moved (process CPU; scheduler
        /// CPU for S11b); "not measured: no SQL Server CPU in the window" when neither moved (S11); else the hour's last reason
        /// (or "no window in the hour"). partial = covered under 3300 s or a restart fell in it (C2-14).</summary>
        private OwnImpactHourRow Build(Hour h)
        {
            var covered = (int)Math.Round(h.Covered, MidpointRounding.AwayFromZero);
            var partial = covered < OwnImpactMath.PartialBelowSeconds || h.Restart;
            string status;
            if (h.Windows == 0) status = OwnImpactMath.NotMeasured(h.LastReason ?? OwnImpactMath.ReasonNoWindow);
            else if (h.ServerProcess > 0) status = OwnImpactMath.Measured;
            else if (h.ServerSched > 0) status = OwnImpactMath.MeasuredSchedulerCpu;
            else status = OwnImpactMath.NotMeasured(OwnImpactMath.ReasonNoServerCpu);

            if (!OwnImpactMath.IsMeasured(status))
                return new OwnImpactHourRow(ServerName, h.Start, status, _measuredBy, h.Samples, covered, partial, OwnImpactMath.StateNormal,
                    null, null, null, null, null, null, null, null, null, null, null, null, null, h.CpuCount);

            var top = h.Statements.Values.Where(a => a.WorkerUs > 0)
                .OrderByDescending(a => a.WorkerUs).ThenBy(a => a.Hash, StringComparer.Ordinal)
                .Take(3)
                .Select(a => new OwnImpactTopStatement(a.Hash, Cut(a.Text), (long)Math.Round(a.WorkerUs / 1000.0, MidpointRounding.AwayFromZero), a.Execs, a.Reads));
            return new OwnImpactHourRow(ServerName, h.Start, status, _measuredBy, h.Samples, covered, partial, OwnImpactMath.StateNormal,
                h.Process, h.Computer, h.All, h.Method, h.ServerProcess, h.ServerSched, h.Reads, h.Elapsed, h.Tempdb, h.MaxGrantKb,
                h.MaxComputerSessions, h.MaxAllSessions, OwnImpactMath.Top3Json(top), h.CpuCount);
        }

        private static string? Cut(string? text)
        {
            if (text is null) return null;
            var t = text.Trim();
            return t.Length <= OwnImpactMath.Top3TextMax ? t : t.Substring(0, OwnImpactMath.Top3TextMax);
        }
    }
}
