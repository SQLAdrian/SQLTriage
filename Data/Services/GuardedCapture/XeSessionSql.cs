/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>One event read back from the ring buffer: its name, duration and CPU in MICROseconds (M2; null when the event
/// has no such field), the <c>sqlserver.query_hash_signed</c> and <c>sqlserver.database_id</c> actions. Nothing else is
/// kept: the statement text field is collected empty (I5) and never read.</summary>
public sealed record XeEvent(string Name, long? DurationUs, long? CpuUs, long? QueryHashSigned, int? DatabaseId);

/// <summary>The ring buffer read WHILE the session is started (H3), with its loss counters: the RingBufferTarget attributes
/// <c>truncated</c> and <c>droppedCount</c>, and sys.dm_xe_sessions <c>dropped_event_count</c> / <c>dropped_buffer_count</c>.
/// <see cref="MsTicks"/> = the server's ms_ticks at the read (the session's lifetime is measured on the server clock).
/// <see cref="Wrapped"/> (lane bundle-xe-ring-buffer-panels, F12): totalEventsProcessed &gt; eventCount, the ring overwrote its
/// oldest events, judged by <see cref="XeRingCoverage"/>; a wrapped ring is a loss too (I-3). Test:
/// SQLTriage.Tests.Gated.XeCaptureRingWrapTests.</summary>
public sealed record XeRingRead(IReadOnlyList<XeEvent> Events, bool Truncated, long DroppedInTarget, long DroppedEvents, long DroppedBuffers, long MsTicks)
{
    public bool Wrapped { get; init; }
    public bool Lost => Truncated || Wrapped || DroppedInTarget > 0 || DroppedEvents > 0 || DroppedBuffers > 0;
}

/// <summary>The histogram session's read (M4-a): exact runs per query_hash_signed (both statement events), and whether
/// the target ran out of slots (<c>truncated="1"</c>), which makes its counts incomplete.</summary>
public sealed record XeHistogramRead(IReadOnlyDictionary<long, long> Runs, bool Truncated)
{
    public long Total => Runs.Values.Sum();
}

/// <summary>A database the capture watches: its name in the plan and its id on the server.</summary>
public sealed record WatchedDatabase(string Name, int Id);

/// <summary>A followed statement: its database and its query hash as Query Store rows print it ("0x" + 16 hex digits).</summary>
public sealed record FollowedQuery(WatchedDatabase Database, string QueryHash)
{
    /// <summary>The same 64 bits as XE's <c>sqlserver.query_hash_signed</c>: the binary(8) read big-endian as a signed
    /// integer. PROVED 2026-10-21 on OLD2017 and NEW2022: CAST(query_hash AS bigint) of 0x3C70BB3B044DC366 =
    /// 4355186701816939366, the value the session's action carried for the same statement.</summary>
    public long HashSigned => XeSessionSql.SignedHash(QueryHash) ?? 0;
}

/// <summary>
/// THE SQL of the guarded Extended Events capture (brief R7 as amended by H2, H3, H10, M2, M3, M10). Every name goes through
/// <see cref="XEventService.BracketQuote"/> / the start, stop and drop builders of <see cref="XEventService"/> (one escaping
/// rule, pinned by XEventIdentifierEscapingTests). Every number in a predicate is an integer this code formatted, never text
/// from the server or a user.
/// <para>I5 (shapes, never values): the session collects no statement text (<c>collect_statement = (0)</c> on every event
/// that has the field, measured on 2017 and 2022), no data stream, no output parameters, and only the actions
/// <c>sqlserver.query_hash_signed</c> and <c>sqlserver.database_id</c>. Guard: <c>SQLTriage.Tests.Gated.XeSessionDdlTests</c>
/// parses <see cref="BuildCreate"/>'s output with ScriptDom.</para>
/// </summary>
public static class XeSessionSql
{
    public const string Prefix = "SQLTriage_cp4_";
    public const int MaxMemoryKb = 4096;
    public const int MaxEvents = 5000;
    public const int MaxDispatchSeconds = 5;
    /// <summary>The session's name carries its expiry: the end of its window plus this (M10), so another host's sweep never
    /// drops a session that is still being read.</summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(10);

    /// <summary>Statement events: identity = query_hash_signed (H2: rpc_completed carries query_hash 0, so it is not used;
    /// statements inside RPCs and procedures raise sp_statement_completed).</summary>
    public static readonly string[] StatementEvents = { "sql_statement_completed", "sp_statement_completed" };
    public const string SortWarning = "sort_warning";
    public const string HashWarning = "hash_warning";
    public const string Recompile = "sql_statement_recompile";

    /// <summary>The value-bearing or text-bearing customizable fields each event has, switched off explicitly (M3). Measured
    /// on OLD2017 14.0.2140.2 and NEW2022 16.0.4305.5 on 2026-10-21 (sys.dm_xe_object_columns, column_type customizable):
    /// sql_statement_completed {collect_parameterized_plan_handle, collect_statement}; sp_statement_completed
    /// {collect_object_name, collect_statement}; sql_statement_recompile {collect_object_name, collect_statement};
    /// sort_warning and hash_warning none. Object names are switched off too: identity is the hash.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> FieldsOff = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["sql_statement_completed"] = new[] { "collect_statement", "collect_parameterized_plan_handle" },
        ["sp_statement_completed"] = new[] { "collect_statement", "collect_object_name" },
        ["sql_statement_recompile"] = new[] { "collect_statement", "collect_object_name" },
        ["sort_warning"] = Array.Empty<string>(),
        ["hash_warning"] = Array.Empty<string>(),
    };

    // \z, not $: in .NET '$' also matches before a final newline, and this match guards a destructive sweep (gate G-I1).
    private static readonly Regex OwnName = new(@"^SQLTriage_cp4_(\d{12})_([0-9a-f]{8})(?:_h)?\z", RegexOptions.CultureInvariant);

    /// <summary>M4-a: the histogram session is the sampled session's name plus this suffix, so the orphan sweep's strict match
    /// (<see cref="ExpiryOf"/>) finds both.</summary>
    public const string HistogramSuffix = "_h";
    public static string HistogramNameOf(string sessionName) => sessionName + HistogramSuffix;
    /// <summary>Histogram slots: at least the followed queries (<c>SqlXeCaptureServer.FollowTop</c> = 10); XE rounds up.</summary>
    public const int HistogramSlots = 64;

    /// <summary>A fresh name: <c>SQLTriage_cp4_&lt;expiry yyyyMMddHHmm UTC&gt;_&lt;8 hex&gt;</c> (M10).</summary>
    public static string NewName(DateTime expiryServerUtc, string? hex8 = null) =>
        Prefix + expiryServerUtc.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + "_"
        + (hex8 ?? Guid.NewGuid().ToString("N")[..8]);

    /// <summary>The expiry a name carries, or null when the name is not one THIS lane makes (strict match in C#, never a
    /// LIKE: '_' is a LIKE wildcard, and the critic's own test sessions were named SQLTriage_cp4_critic_*).</summary>
    public static DateTime? ExpiryOf(string? name)
    {
        if (name is null) return null;
        var m = OwnName.Match(name);
        if (!m.Success) return null;
        return DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMddHHmm", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    }

    /// <summary>The names an orphan sweep drops: ours (strict match) whose expiry is before the SERVER's clock.</summary>
    public static IReadOnlyList<string> Expired(IEnumerable<string> sessionNames, DateTime serverUtcNow) =>
        sessionNames.Where(n => ExpiryOf(n) is { } e && e < serverUtcNow).OrderBy(n => n, StringComparer.Ordinal).ToList();

    /// <summary>"0x3C70BB3B044DC366" -> 4355186701816939366 (big-endian, signed); null when it is not an 8-byte hash.</summary>
    public static long? SignedHash(string? hash)
    {
        if (hash is null) return null;
        var h = hash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hash[2..] : hash;
        if (h.Length != 16 || !ulong.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var u)) return null;
        return unchecked((long)u);
    }

    /// <summary>
    /// The CREATE EVENT SESSION. <paramref name="queries"/> filters the statement events on query_hash_signed (an OR chain:
    /// XE predicates have no IN) AND the database ids, with NO duration floor (H10), so every capture averages the same
    /// population. No followed query = no statement event at all. The warning and recompile events keep the database filter
    /// only. Ring buffer target capped by memory and event count; events may be lost rather than slow the server.
    /// </summary>
    public static string BuildCreate(string sessionName, IReadOnlyList<int> databaseIds, IReadOnlyList<long> queries, int sampleEvery = 1)
    {
        if (sampleEvery < 1) throw new ArgumentOutOfRangeException(nameof(sampleEvery));
        if (databaseIds.Count == 0) throw new ArgumentException("An Extended Events predicate is never built from an empty database list (M12).", nameof(databaseIds));
        string Ints(IEnumerable<long> xs, string source) => string.Join(" OR ", xs.Select(x => source + " = " + x.ToString(CultureInfo.InvariantCulture)));
        var dbPred = "(" + Ints(databaseIds.Distinct().OrderBy(x => x).Select(x => (long)x), "sqlserver.database_id") + ")";
        var events = new List<string>();
        if (queries.Count > 0)
        {
            var hashPred = "(" + Ints(queries.Distinct().OrderBy(x => x), "sqlserver.query_hash_signed") + ")";
            // M4: the sample predicate goes LAST, so the counter only counts events that already passed the database and hash
            // filters (predicates short-circuit left to right).
            var sample = sampleEvery > 1 ? " AND package0.divides_by_uint64(package0.counter, " + sampleEvery.ToString(CultureInfo.InvariantCulture) + ")" : "";
            foreach (var e in StatementEvents)
                events.Add(Event(e, "sqlserver.query_hash_signed, sqlserver.database_id", dbPred + " AND " + hashPred + sample));
        }
        events.Add(Event(SortWarning, "sqlserver.database_id", dbPred));
        events.Add(Event(HashWarning, "sqlserver.database_id", dbPred));
        events.Add(Event(Recompile, "sqlserver.database_id", dbPred));
        var sb = new StringBuilder();
        sb.Append("CREATE EVENT SESSION ").Append(XEventService.BracketQuote(sessionName)).Append(" ON SERVER\n");
        sb.Append(string.Join(",\n", events)).Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"ADD TARGET package0.ring_buffer (SET max_memory = ({MaxMemoryKb}), max_events_limit = ({MaxEvents}))\n");
        sb.Append(CultureInfo.InvariantCulture,
            $"WITH (MAX_MEMORY = {MaxMemoryKb} KB, EVENT_RETENTION_MODE = ALLOW_MULTIPLE_EVENT_LOSS, MAX_DISPATCH_LATENCY = {MaxDispatchSeconds} SECONDS, STARTUP_STATE = OFF);");
        return sb.ToString();
    }

    /// <summary>M4-a: the EXACT-count session paired with the sampled one. The two statement events only, with the same database
    /// AND frozen-hash predicate and NO sample, into a <c>package0.histogram</c> on the query_hash_signed action. No
    /// filtering_event_name (ruling M4-c): it counts BOTH statement events, as the ring's runs always have.</summary>
    public static string BuildCreateHistogram(string sessionName, IReadOnlyList<int> databaseIds, IReadOnlyList<long> queries)
    {
        if (databaseIds.Count == 0) throw new ArgumentException("An Extended Events predicate is never built from an empty database list (M12).", nameof(databaseIds));
        if (queries.Count == 0) throw new ArgumentException("A histogram session is built only for followed queries.", nameof(queries));
        string Ints(IEnumerable<long> xs, string source) => string.Join(" OR ", xs.Select(x => source + " = " + x.ToString(CultureInfo.InvariantCulture)));
        var pred = "(" + Ints(databaseIds.Distinct().OrderBy(x => x).Select(x => (long)x), "sqlserver.database_id") + ") AND ("
                   + Ints(queries.Distinct().OrderBy(x => x), "sqlserver.query_hash_signed") + ")";
        var sb = new StringBuilder();
        sb.Append("CREATE EVENT SESSION ").Append(XEventService.BracketQuote(sessionName)).Append(" ON SERVER\n");
        sb.Append(string.Join(",\n", StatementEvents.Select(e => Event(e, "sqlserver.query_hash_signed", pred)))).Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"ADD TARGET package0.histogram (SET source = N'sqlserver.query_hash_signed', source_type = (1), slots = ({HistogramSlots}))\n");
        sb.Append(CultureInfo.InvariantCulture,
            $"WITH (MAX_MEMORY = {MaxMemoryKb} KB, EVENT_RETENTION_MODE = ALLOW_MULTIPLE_EVENT_LOSS, MAX_DISPATCH_LATENCY = {MaxDispatchSeconds} SECONDS, STARTUP_STATE = OFF);");
        return sb.ToString();
    }

    /// <summary>The histogram target of a STARTED histogram session.</summary>
    public const string ReadHistogramSql = @"SELECT TOP (1) CAST(t.target_data AS nvarchar(max)) AS target_data
FROM sys.dm_xe_sessions AS s JOIN sys.dm_xe_session_targets AS t ON t.event_session_address = s.address
WHERE s.name = @name AND t.target_name = N'histogram';";

    /// <summary>Parses <c>&lt;HistogramTarget truncated="0"&gt;&lt;Slot count="n"&gt;&lt;value&gt;hash&lt;/value&gt;&lt;/Slot&gt;...</c>
    /// (shape PROVED on OLD2017 by the design review, p14/p17). Null on empty text.</summary>
    public static XeHistogramRead? ParseHistogram(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };
        using var r = XmlReader.Create(new StringReader(xml), settings);
        var runs = new Dictionary<long, long>();
        bool truncated = false;
        long count = 0;
        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element) continue;
            if (r.LocalName == "HistogramTarget") truncated = r.GetAttribute("truncated") == "1";
            else if (r.LocalName == "Slot") count = long.TryParse(r.GetAttribute("count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : 0;
            else if (r.LocalName == "value" && !r.IsEmptyElement
                     && long.TryParse(r.ReadElementContentAsString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
                runs[h] = (runs.TryGetValue(h, out var prev) ? prev : 0) + count;
        }
        return new XeHistogramRead(runs, truncated);
    }

    private static string Event(string name, string actions, string predicate)
    {
        var off = FieldsOff[name];
        var set = off.Length == 0 ? "" : "SET " + string.Join(", ", off.Select(f => f + " = (0)")) + " ";
        return $"ADD EVENT sqlserver.{name}({set}ACTION ({actions}) WHERE ({predicate}))";
    }

    public static string BuildStart(string sessionName) => XEventService.BuildStartSessionSql(sessionName);
    public static string BuildStop(string sessionName) => XEventService.BuildStopSessionSql(sessionName);
    public static string BuildDrop(string sessionName) => XEventService.BuildDropSessionSql(sessionName);

    /// <summary>The load guard's one read (H4, H5): CPU and runnable over VISIBLE ONLINE schedulers, active USER requests
    /// (is_user_process = 1, not this session, not a WAITFOR; NULL-safe, because a running request has no wait type and
    /// <c>wait_type NOT IN (...)</c> alone would drop it), the server's ms_ticks and clock.</summary>
    public const string LoadSql = @"SELECT
 (SELECT SUM(CAST(total_cpu_usage_ms AS bigint)) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS cpu_ms,
 (SELECT COUNT(*) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS schedulers,
 (SELECT SUM(CAST(runnable_tasks_count AS bigint)) FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE') AS runnable,
 (SELECT COUNT(*) FROM sys.dm_exec_requests AS r JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
   WHERE s.is_user_process = 1 AND r.session_id <> @@SPID
     AND (r.wait_type IS NULL OR r.wait_type NOT IN (N'WAITFOR', N'BROKER_RECEIVE_WAITFOR'))) AS active_user_requests,
 (SELECT TOP (1) ms_ticks FROM sys.dm_os_sys_info) AS ms_ticks,
 SYSUTCDATETIME() AS server_utc;";

    /// <summary>Whether the login holds ALTER ANY EVENT SESSION (missing = a named state, never an exception).</summary>
    public const string PermissionSql = "SELECT HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY EVENT SESSION');";

    /// <summary>The orphan sweep's list: every server session whose name starts with the prefix (the strict match is
    /// <see cref="Expired"/>, in C#), and the server's clock.</summary>
    public const string ListSql = @"SELECT n.name, SYSUTCDATETIME() AS server_utc
FROM (SELECT 1 AS one) AS x
LEFT JOIN (SELECT TOP (200) name FROM sys.server_event_sessions WHERE LEFT(name, 14) = N'SQLTriage_cp4_' ORDER BY name) AS n ON 1 = 1;";

    /// <summary>The ring buffer and loss counters of a STARTED session (H3: after STOP both are gone).</summary>
    public const string ReadSql = @"SELECT TOP (1) s.dropped_event_count, s.dropped_buffer_count, CAST(t.target_data AS nvarchar(max)) AS target_data,
 (SELECT TOP (1) ms_ticks FROM sys.dm_os_sys_info) AS ms_ticks
FROM sys.dm_xe_sessions AS s JOIN sys.dm_xe_session_targets AS t ON t.event_session_address = s.address
WHERE s.name = @name AND t.target_name = N'ring_buffer';";

    /// <summary>Parses the ring buffer XML (DTD prohibited). Reads only the event name, the duration and cpu_time fields and
    /// the two actions; any other element is skipped unread.</summary>
    public static (IReadOnlyList<XeEvent> Events, bool Truncated, long Dropped) ParseRing(string? xml)
    {
        var events = new List<XeEvent>();
        if (string.IsNullOrWhiteSpace(xml)) return (events, false, 0);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };
        using var r = XmlReader.Create(new StringReader(xml), settings);
        bool truncated = false;
        long dropped = 0;
        string? evName = null;
        long? dur = null, cpu = null, hash = null;
        int? db = null;
        string? field = null, kind = null;
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.Element)
            {
                switch (r.LocalName)
                {
                    case "RingBufferTarget":
                        truncated = r.GetAttribute("truncated") == "1";
                        dropped = long.TryParse(r.GetAttribute("droppedCount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : 0;
                        break;
                    case "event":
                        evName = r.GetAttribute("name"); dur = cpu = hash = null; db = null;
                        if (r.IsEmptyElement) { events.Add(new XeEvent(evName ?? "", null, null, null, null)); evName = null; }
                        break;
                    case "data": kind = "data"; field = r.GetAttribute("name"); break;
                    case "action": kind = "action"; field = r.GetAttribute("name"); break;
                    case "value":
                        if (evName is not null && field is not null && !r.IsEmptyElement)
                        {
                            var v = r.ReadElementContentAsString();
                            long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n);
                            var ok = long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
                            if (kind == "data" && field == "duration" && ok) dur = n;
                            else if (kind == "data" && field == "cpu_time" && ok) cpu = n;
                            else if (kind == "action" && field == "query_hash_signed" && ok) hash = n;
                            else if (kind == "action" && field == "database_id" && ok) db = (int)n;
                            field = null;
                        }
                        break;
                }
            }
            else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "event" && evName is not null)
            {
                events.Add(new XeEvent(evName, dur, cpu, hash, db));
                evName = null;
            }
        }
        return (events, truncated, dropped);
    }
}
