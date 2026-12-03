/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// The REAL result sets of the tick batch (LiveSessionSampler.TickBatchSql), RE-CAPTURED on 2026-11-21 by lane
/// from 2a's capture.ps1) from the instances NEW2022 and OLD2017 through SqlClient with @ring_after bound as a real parameter:
/// -1 in capture 1 (the 15-minute ring read: set 4 holds the records) and NULL in capture 2 (set 4 empty). The same roles were
/// present as in 2a: a sleeping head blocker with an open transaction and a two-deep chain behind it (W3; its row carries
/// most_recent_sql_handle, T7), a session applock held by a sleeping session with no transaction and a waiter (W7; no last
/// batch, T18), a WAITFOR (W5), one MARS session with two requests (M1), a serial CPU burner (W1 running) and a MAXDOP 4
/// request (W6), and a sleeping connection named SQLTriage-LssFixture (A3). Two captures per server about 2 s apart. Five
/// sets: clock, applications, sessions (with sql_handle, statement offsets and most_recent_sql_handle), ring records, own
/// cost. host_name and login_name are scrubbed; nothing else is changed; no statement text is in any set (the tick batch
/// reads none, S4). "ids" names each role's session id. The 2a files of 2026-11-20 were replaced: no producer sends their
/// shape any more. The files are read through the PRODUCT's mapper (LiveSessionSampler.MapBatchAsync) over a
/// DataTableReader whose columns carry the types the server sent.
/// <para>STEP 4a (lane live-timeline-tiles, builder-small2, 2026-11-25; critic rulings C2-M3, C3-H1, C3-M1, small-build stop
/// rulings SR4, SR5): every tick file was RE-CAPTURED with the product's text (SqlSessionSafety.DefaultPrefix +
/// LiveSessionSampler.TickBatchSql) by capture-4a.ps1 (scratch C:/temp/lanes/live-timeline-tiles/capture-4a/, for promotion
/// to meta evidence/live-sessions-timeline-2026-11-19/capture-4a/), binding all FIVE parameters. EIGHT sets now: clock (with
/// the tile reads' statuses, error numbers, sqlserver_start_ms_ticks and dbs_skipped appended), applications, sessions, ring
/// records, io files, AG rows, volume map, own cost. Captures: -1 (@ring_after -1, @io_read 1, @vol_read 1), -2 (11 s later:
/// @ring_after NULL, @io_read 1, @vol_read NULL), -3 (all three NULL: the real not-due shape) on NEW2022 and OLD2017 with the
/// 2b workload above (the MAXDOP 4 request's inner TOP raised from 400 to 4000 so it outlives the 11 s); dot-1 from the
/// default instance `.` (read-only; HADR on: AgTestAGD and the distributed AgTestDAG) and new2022-novad-1 as the login
/// sqlt_novad (no VIEW ANY DEFINITION: vol_status 4), each with -1's parameters and no workload ("ids" empty). Tests that
/// fake a not-due tick call <see cref="NotDue"/>.</para>
/// <para>STEP 4a REST (builder-rest, 2026-11-25; small-build builder rulings SB2, SB3): every tick file RE-CAPTURED again the
/// same way (scratch C:/temp/lanes/live-timeline-tiles/builder-rest/capture-4a/, @vol_max 8), because set 1 gained io_mode
/// (0 not read, 1 the per-database loop, 2 the whole-server read of a login without VIEW ANY DATABASE). new2022-novad-1 now
/// carries io_mode 2 and every database's files (45, against 11 from the loop before, row SR-k).</para>
/// <para>STEP 4b (lane live-timeline-chips-4b, builder-small, 2026-11-28; review 1 ruling H4): every tick file RE-CAPTURED
/// with the product's text by capture-4b.ps1 (4a's script extended; scratch C:/temp/lanes/live-timeline-chips-4b/capture-4b/,
/// for promotion to meta evidence/live-timeline-chips-4b-2026-11-28/capture-4b/), because set 3 gained last_request_end_time,
/// percent_complete (real) and tran_begin_time (the @tx fill). The -1 to -3 workload GAINS three sleeping sessions each holding
/// a row of its own table in an open transaction, idle at least 45 s and blocking nobody ("ids" idle1 to idle3: rows I1, I7),
/// and a loop of throttled COPY_ONLY backups of a scratch database to NUL running through all three captures ("ids" backup:
/// row M1). NEW: tick-new2022-connectonly-1.json, NEW2022 as a CONNECT-SQL-only login (created and dropped by the capture
/// script; -1's parameters; no workload): set 1's cpu_count is NULL (P7's own-session marker, row OWN).</para>
/// <para>STEP 4b REST (builder-rest, 2026-11-28 01:36Z to 01:40Z; small-gate correction SG4): every tick file RE-CAPTURED again
/// (scratch C:/temp/lanes/live-timeline-chips-4b/capture-4b-rest/), because the batch gained @chk_read and set 8, the chk
/// reads (memory signals and tempdb percent full; NINE sets, the own cost last). -1 and the simple captures bind @chk_read 1, -2
/// and -3 NULL. Each idle holder now runs a second UPDATE 6 s after its BEGIN TRAN, so its tran_begin_time is at least 5 s
/// before its last_request_end_time (PR-I1m). The CONNECT-SQL-only capture's two chk reads are refused with error 300.</para>
/// </summary>
internal static class LiveSampleFixtures
{
    internal sealed record Capture(DataTable[] Sets, IReadOnlyDictionary<string, int> Ids);

    private static string PathOf(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "LiveSampler", name);

    /// <summary>tick-&lt;server&gt;-&lt;n&gt;.json as five typed tables.</summary>
    internal static Capture Load(string server, int n) => LoadFile($"tick-{server}-{n}.json");

    private static Capture LoadFile(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(PathOf(file)));
        var sets = new List<DataTable>();
        foreach (var set in doc.RootElement.GetProperty("sets").EnumerateArray())
        {
            var t = new DataTable();
            var types = new List<Type>();
            foreach (var c in set.GetProperty("columns").EnumerateArray())
            {
                var type = Type.GetType(c.GetProperty("type").GetString()!, throwOnError: true)!;
                types.Add(type);
                t.Columns.Add(c.GetProperty("name").GetString()!, type);
            }
            foreach (var row in set.GetProperty("rows").EnumerateArray())
            {
                var values = new object[types.Count];
                int i = 0;
                foreach (var v in row.EnumerateArray()) { values[i] = Value(v, types[i]); i++; }
                t.Rows.Add(values);
            }
            sets.Add(t);
        }
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("ids").EnumerateObject()) ids[p.Name] = p.Value.GetInt32();
        return new Capture(sets.ToArray(), ids);
    }

    private static object Value(JsonElement v, Type type)
    {
        if (v.ValueKind == JsonValueKind.Null) return DBNull.Value;
        if (type == typeof(DateTime)) return DateTime.Parse(v.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.None);
        if (type == typeof(byte[])) return Convert.FromHexString(v.GetString()!.Substring(2));
        if (type == typeof(string)) return v.GetString()!;
        if (type == typeof(byte)) return v.GetByte();   // step 3: the card batch's part column (tinyint)
        if (type == typeof(short)) return v.GetInt16();
        if (type == typeof(int)) return v.GetInt32();
        if (type == typeof(long)) return v.GetInt64();
        if (type == typeof(float)) return v.GetSingle();   // step 4b: percent_complete (real)
        if (type == typeof(double)) return v.GetDouble();  // step 4b rest: the chk set's value (float)
        if (type == typeof(bool)) return v.GetBoolean();
        throw new NotSupportedException(type.FullName);
    }

    /// <summary>
    /// LiveSessionSampler.CardTextSql or CardPlanSql captured from NEW2022 on 2026-11-22 (capture-card.ps1, the lane's
    /// builder-rest q/ folder) with real parameters: text-running, text-ended (a request running, then ended), text-permission
    /// and plan-permission (a CONNECT-SQL-only login: status 2), plan-running (the live statement plan), plan-ended (the
    /// cached plan after the request ended), plan-none (a cancelled request: never cached), plan-idle (an idle holder's last
    /// batch, mode 2). Three sets: statuses, text or plans, own cost. "ids" names the session asked.
    /// </summary>
    internal static Capture LoadCard(string name) => LoadFile($"card-new2022-{name}.json");

    /// <summary>
    /// The busiest-statements panel (lane live-sessions-timeline-bubbles, builder-tq3): qs-&lt;server&gt;-&lt;name&gt;.json, the
    /// REAL result sets of LiveSessionSampler.QueryStatsProbeSql, QueryStatsSql (NEW2022), QueryStatsNoSpillsSql (OLD2017,
    /// 14.0.2150.2, no total_spills) and QueryStatsDetailSql, captured on 2026-11-22 18:46 NZDT (fix round 5, gate ruling Q1:
    /// the stats sets carry plans_since, read A with @since NULL, read B with read A's server local clock) by a copy of
    /// builder-tq3's capture-tq.ps1 (lane scratch round5/capture/capture-r5.ps1) from the product's own const text
    /// (extract.py): probe, probe-permission (a login with no VIEW SERVER STATE: the entry count NULL, status 2), a (read A),
    /// b (read B after a workload: s1 to s4 burners, an OPTION (RECOMPILE) statement ad hoc and in a procedure, a monitoring
    /// statement, one plan of s2's hash freed by DBCC FREEPROCCACHE (plan_handle), and d1 to d3, each with a DATEFORMAT mdy
    /// and dmy plan before A, then in the window: d1 its dmy plan freed and a ymd plan compiled, d2 its dmy plan freed and
    /// ymd and dym plans compiled, d3 a ymd plan compiled), detail (the workload's s, p and m hashes; its statement texts are
    /// the capture's own synthetic statements). The reads also hold the instance's own statements. No value is changed.
    /// detail was re-captured on 2026-11-22 20:26 NZDT (fix round 6, final render ruling W2, row TQ-28: the database from the
    /// plan's dbid attribute) on NEW2022 by round6/capture/capture-r6.ps1, the same workload; the other files are round 5's.
    /// "ids" is empty.
    /// </summary>
    internal static Capture LoadQs(string name) => LoadFile($"qs-{name}.json");

    /// <summary>A busiest-statements capture through the product's mappers (probe, stats or detail).</summary>
    internal static LiveQsResult Qs(DataTable[] sets, LiveQsPart part)
    {
        using var reader = new DataTableReader(sets);
        return (part switch
        {
            LiveQsPart.Probe => LiveSessionSampler.MapQsProbeAsync(reader, CancellationToken.None),
            LiveQsPart.Detail => LiveSessionSampler.MapQsDetailAsync(reader, CancellationToken.None),
            _ => LiveSessionSampler.MapQsStatsAsync(reader, CancellationToken.None),
        }).GetAwaiter().GetResult();
    }

    /// <summary>The card capture through the product's mapper (LiveSessionSampler.MapCardAsync).</summary>
    internal static LiveCardResult Card(DataTable[] sets, LiveCardPart part)
    {
        using var reader = new DataTableReader(sets);
        return LiveSessionSampler.MapCardAsync(reader, part, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>The capture's tables, each copied, for a test that edits one value of a REAL row (a shape the producer sends).</summary>
    internal static DataTable[] Copy(Capture c) => c.Sets.Select(t => t.Copy()).ToArray();

    /// <summary>
    /// to 7 emptied, ring_status, io_status, ag_status, vol_status and io_mode 0, the error numbers and dbs_skipped NULL. Proved equal
    /// in shape to the real all-not-due capture -3 (LiveTileMathTests.C3_M1_capture_3_is_the_real_not_due_shape_and_NotDue_of_capture_1_matches_it).
    /// </summary>
    internal static DataTable[] NotDue(DataTable[] sets)
    {
        for (int i = 3; i <= 7; i++) sets[i].Rows.Clear();   // step 4b: set 8, the chk reads, too
        var clock = sets[0].Rows[0];
        foreach (var c in new[] { "ring_status", "io_status", "ag_status", "vol_status", "io_mode" }) clock[c] = 0;
        foreach (var c in new[] { "io_error", "ag_error", "vol_error", "dbs_skipped" }) clock[c] = DBNull.Value;
        return sets;
    }

    /// <summary>Tables through the product's mapper.</summary>
    internal static LiveBatch Batch(DataTable[] sets)
    {
        using var reader = new DataTableReader(sets);
        return LiveSessionSampler.MapBatchAsync(reader, null, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static LiveBatch Batch(string server, int n) => Batch(Load(server, n).Sets);

    /// <summary>Set 3's rows for one session id.</summary>
    internal static IEnumerable<DataRow> RowsOf(DataTable[] sets, int sessionId) =>
        sets[2].Rows.Cast<DataRow>().Where(r => Convert.ToInt32(r["session_id"], CultureInfo.InvariantCulture) == sessionId);

    internal static ServerTarget Target(string server = "MSI\\NEW2022") =>
        new(new ServerConnection { ServerNames = server }, server);
}
