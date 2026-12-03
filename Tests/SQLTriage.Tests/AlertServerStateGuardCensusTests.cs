/* In the name of God, the Merciful, the Compassionate */

// ── An alert never gives a reading from a login that cannot see the other sessions it reads ──
//    (lane vss-blind-alerts, 2026-09-25)
//
// INVARIANTS.
//   I-V1  An alert never gives a reading from a login that cannot see the other sessions it reads, on every
//         engine edition except Azure SQL Database (EngineEdition 5), where the nested IF skips the guard and
//         behaviour is unchanged (UNTESTED there: no Azure instance). The SET: every shipped alert, enabled or
//         not, whose query reads an object that SQL Server FILTERS (rather than refuses) for a login without
//         VIEW SERVER STATE. Each such alert opens, after any leading SET options, with the guard its object maps to
//         (GuardFor, lane gemini-tables-build batch 3, critic B3-D5): G4, THROW 50005, for other sessions' requests and
//         sessions; G5, THROW 50008, for sys.server_event_sessions. Both fire when
//         HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') = 0 (variant A, ruled 2026-09-25: VSS-D1 = A).
//         On SQL Server 2022 and later a login holding only VIEW SERVER PERFORMANCE STATE therefore reads
//         Unknown too (it does not hold VIEW SERVER STATE); nobody has measured whether that finer permission
//         un-filters these objects (UNTESTED, no such login was approved).
//   I-V2  Every object in the sys.dm_* family, or on NamedCatalog, that any alert reads has a MEASURED
//         disposition for a login without VIEW SERVER STATE on ServerStateObjects: Refuses (an error, which the
//         evaluator already records as a failure, so the alert reads Unknown) or Filters (needs G4). An object
//         nobody has measured is a failure that names it. This is the completeness oracle.
//
// read-only, EXECUTE AS LOGIN the fixture login sqlt_plain (VIEW SERVER STATE 0) against sysadmin and sqlt_novad
// (VIEW SERVER STATE 1) on .\OLD2017 14.0.2130.4 and .\NEW2022 16.0.4275.2; dmv-counts.json, census.json,
// probe2.json and critic-scratch/ in the lane's evidence, the project's private evidence archive):
//   Filters: sys.dm_exec_requests COUNT(*) sysadmin/sqlt_plain/sqlt_novad 54/1/54 on OLD2017 and 78/1/78 on
//   NEW2022 (other sessions' rows vanish); sys.server_event_sessions 4/0/4 and 10/0/10.
//   Refuses: every other sys.dm_* object an alert reads raised Msg 300, Msg 297, Msg 262 then 297, or Msg 300
//   then 297, on both instances. Each entry's Evidence field says which.
// With G4 the three enabled members read Unknown for sqlt_plain (AlertBreakerPermissionLiveTests, armed with
// ALERTCORRECTNESS_LIVE_INSTANCES); failed_login_xevent_session ships disabled, so that test does not run it.
//
// WHAT THIS CENSUS READS: STRUCTURE. Every alert in Config/alert-definitions.json that has a query, enabled or
// not, is parsed by ScriptDom's TSql160Parser and walked as a syntax tree by ServerStateReadVisitor, which
// collects sys.dm_* names (and NamedCatalog names) from NamedTableReference and SchemaObjectFunctionTableReference
// nodes whose schema is sys. It MIRRORS the dynamic-SQL walk of AlertDatabaseVisibilityGuardCensusTests'
// ReadVisitor (a parseable string literal is parsed and walked too, to depth 3); it does not share that class's
// visitor, which stays as it is. Guard-shaped statements are skipped. G4 is matched as a TREE by
// AlertDatabaseVisibilityGuardCensusTests.Mismatch, the same matcher as G1 and G2.
//
// DECLARED LIMITS. Catalog views outside sys.dm_* are covered only when named in NamedCatalog (today
// collected). Handler SQL in AlertEvaluationService is not in the catalogue and is not enumerated by this census.
// A sys.dm_* name written without its sys schema is not collected (no shipped alert writes one). The compatibility
// view sysprocesses IS collected under any schema or database (none, dbo, sys, master.dbo, master..), as
// sys.sysprocesses (lane gemini-tables-build batch 3, critic B3-D6): shipped SQL writes the bare and dbo forms.
// C#-side readers of these views (the topology probe, the XE pages) are NOT enumerated here.
//
// NO COUNT IS PINNED. Each enumerated set is printed and asserted non-empty. Every rule has a negative control.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;
using static SQLTriage.Tests.AlertDatabaseVisibilityGuardCensusTests;

namespace SQLTriage.Tests
{
    public sealed class AlertServerStateGuardCensusTests
    {
        private readonly ITestOutputHelper _out;
        public AlertServerStateGuardCensusTests(ITestOutputHelper output) => _out = output;

        // ── Guard G4, verbatim from the lane brief (section 3.1a, variant A) ──────────────────────────────

        internal const string G4Text =
            "IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') = 0 THROW 50005, N'SQLTriage cannot see other sessions'' requests on this server, so this alert cannot give a reading. The monitoring login needs VIEW SERVER STATE.', 1;";

        internal static readonly GuardSpec G4 = new("G4", 50005, G4Text);

        // ── Guard G5 (lane gemini-tables-build batch 3, critic B3-D5; sentence B3-D3 Q2, ruled 2026-11-05) ──────────

        internal const string G5Text =
            "IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE') = 0 THROW 50008, N'SQLTriage cannot see the event sessions on this server, so this alert cannot give a reading. The monitoring login needs VIEW SERVER STATE.', 1;";

        internal static readonly GuardSpec G5 = new("G5", 50008, G5Text);

        /// <summary>R2's per-object guard map (critic B3-D5): sys.server_event_sessions -> G5 (THROW 50008, event
        /// sessions); every other Filters object -> G4 (THROW 50005, other sessions' requests).</summary>
        internal static GuardSpec GuardFor(string filtersObject) =>
            string.Equals(filtersObject, "sys.server_event_sessions", StringComparison.OrdinalIgnoreCase) ? G5 : G4;

        internal enum Disposition { Refuses, Filters }

        /// <summary>Catalog views outside sys.dm_* that this census collects (sys schema, base name).</summary>
        internal static readonly string[] NamedCatalog = { "server_event_sessions" };

        private const string Msg300 = "Msg 300 (VIEW SERVER STATE, on NEW2022 VIEW SERVER PERFORMANCE STATE, denied) for sqlt_plain on .\\OLD2017 and .\\NEW2022, 2026-09-24";
        private const string Msg297 = "Msg 297 for sqlt_plain on .\\OLD2017 and .\\NEW2022, 2026-09-24";
        private const string Msg262 = "Msg 262 (severity 14) then 297 (severity 16) for sqlt_plain on .\\OLD2017 and .\\NEW2022, 2026-09-24, on instances that are not HADR-enabled";

        /// <summary>Every object an alert reads that this census collects, with its MEASURED disposition for a
        /// login without VIEW SERVER STATE. Two-way: an object an alert reads that is missing here goes red (measure
        /// it), and an entry no alert reads goes red (delete it).</summary>
        internal static readonly IReadOnlyList<(string Name, Disposition Disposition, string Evidence)> ServerStateObjects =
            new[]
            {
                // Measured by lane bundle-sp-triage-and-alerts (C1-02), read by agent_job_history_limiter_long: the CROSS APPLY over
                // sys.dm_exec_requests is refused outright for a login without the permission, it does not filter.
                ("sys.dm_exec_sql_text", Disposition.Refuses, "COUNT(*) of sys.dm_exec_requests CROSS APPLY sys.dm_exec_sql_text: sysadmin/sqlt_plain/sqlt_novad 1/Msg 300 (VIEW SERVER STATE denied)/1 on .\\OLD2017 (22:20 NZDT) and 3/Msg 300 (VIEW SERVER PERFORMANCE STATE denied)/3 on .\\NEW2022 (21:36 NZDT), 2026-11-25"),
                ("sys.dm_exec_requests", Disposition.Filters, "COUNT(*) sysadmin/sqlt_plain/sqlt_novad 54/1/54 on .\\OLD2017 and 78/1/78 on .\\NEW2022, 2026-09-24: other sessions' requests vanish"),
                ("sys.dm_exec_sessions", Disposition.Filters, "COUNT(*) sysadmin/sqlt_plain/sqlt_novad 96/1/96 on .\\OLD2017 and 106/1/106 on .\\NEW2022, 2026-09-29 06:44 NZDT (lane service-first-U2, first read by long_running_query): other sessions vanish"),
                ("sys.server_event_sessions", Disposition.Filters, "COUNT(*) sysadmin/sqlt_plain/sqlt_novad 4/0/4 on .\\OLD2017 and 10/0/10 on .\\NEW2022, 2026-09-24"),
                ("sys.dm_exec_connections", Disposition.Refuses, Msg300),
                ("sys.dm_os_waiting_tasks", Disposition.Refuses, Msg300),
                ("sys.dm_exec_query_stats", Disposition.Refuses, Msg300),
                ("sys.dm_exec_query_plan", Disposition.Refuses, Msg300),
                ("sys.dm_os_performance_counters", Disposition.Refuses, Msg300),
                ("sys.dm_os_wait_stats", Disposition.Refuses, Msg300),
                ("sys.dm_os_ring_buffers", Disposition.Refuses, Msg300),
                ("sys.dm_server_services", Disposition.Refuses, Msg300),
                ("sys.dm_io_virtual_file_stats", Disposition.Refuses, Msg300),
                ("sys.dm_os_sys_memory", Disposition.Refuses, Msg300),
                ("sys.dm_os_process_memory", Disposition.Refuses, Msg300),
                ("sys.dm_os_cluster_nodes", Disposition.Refuses, Msg300),
                ("sys.dm_db_file_space_usage", Disposition.Refuses, Msg300),
                ("sys.dm_os_volume_stats", Disposition.Refuses, Msg300),
                ("sys.dm_db_log_info", Disposition.Refuses, Msg300),
                ("sys.dm_db_index_operational_stats", Disposition.Refuses, Msg297),
                ("sys.dm_db_index_physical_stats", Disposition.Refuses, Msg297 + " (via index_fragmentation)"),
                ("sys.dm_db_partition_stats", Disposition.Refuses, "Msg 262 then 297 for sqlt_plain on .\\OLD2017 and .\\NEW2022 in master and msdb "
                    + "(lane own-query-cost-tune-and-guard builder, 2026-10-14, permission probe); Msg 297 on .\\NEW2022 and Msg 262 on .\\OLD2017 for "
                    + "sqlt_vssblind (design review perm3.sql). Read by index_fragmentation's per-database candidate list"),
                ("sys.dm_hadr_availability_group_states", Disposition.Refuses, Msg262),
                ("sys.dm_hadr_availability_replica_states", Disposition.Refuses, Msg262),
                ("sys.dm_hadr_database_replica_states", Disposition.Refuses, Msg262),
                ("sys.dm_tcp_listener_states", Disposition.Refuses, "Msg 300 then 297 for sqlt_plain on .\\OLD2017 and .\\NEW2022 (via ag_listener_offline), design review 2026-09-25"),
            };

        /// <summary>Filters objects with a MEASURED disposition that no shipped alert reads today (critic B3-D6). R1 and R2
        /// read them like ServerStateObjects, so a future alert that reads one needs its guard; R3 (two-way) skips them.
        /// Its size is asserted by FiltersWithoutAlertReaders_is_the_one_measured_entry.</summary>
        internal static readonly IReadOnlyList<(string Name, Disposition Disposition, string Evidence)> FiltersWithoutAlertReaders =
            new[]
            {
                ("sys.sysprocesses", Disposition.Filters, "COUNT(*) of other spids sysadmin/sqlt_plain 58/0 on .\\OLD2017 and 70/0 on .\\NEW2022, "
                    + "2026-09-25 (lane vss-blind-alerts verify, sysproc-OLD2017.out and sysproc-NEW2022.out): other sessions vanish"),
            };

        // ── The tree walk ───────────────────────────────────────────────────────────────────────────────

        /// <summary>Collects what a statement reads from the server-state family. Mirrors the dynamic-SQL walk of
        /// AlertDatabaseVisibilityGuardCensusTests.ReadVisitor (ExplicitVisit(StringLiteral), depth-limited to 3);
        /// that visitor is not shared or changed.</summary>
        private sealed class ServerStateReadVisitor : TSqlFragmentVisitor
        {
            private readonly SortedSet<string> _objects;
            private readonly int _depth;
            public int DynamicLiteralsWalked;
            public ServerStateReadVisitor(SortedSet<string> objects, int depth) { _objects = objects; _depth = depth; }

            private void Collect(SchemaObjectName? name)
            {
                var schema = name?.SchemaIdentifier?.Value;
                var baseName = name?.BaseIdentifier?.Value;
                // sysprocesses under any schema or database (none, dbo, sys, master.dbo, master..) is sys.sysprocesses (B3-D6).
                if (string.Equals(baseName, "sysprocesses", StringComparison.OrdinalIgnoreCase)) { _objects.Add("sys.sysprocesses"); return; }
                if (baseName == null || !string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase)) return;
                if (baseName.StartsWith("dm_", StringComparison.OrdinalIgnoreCase)
                    || NamedCatalog.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                    _objects.Add("sys." + baseName.ToLowerInvariant());
            }

            public override void ExplicitVisit(NamedTableReference node)
            {
                Collect(node.SchemaObject);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
            {
                Collect(node.SchemaObject);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                if (_depth < 3 && !string.IsNullOrWhiteSpace(node.Value))
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0 && inner.Batches.Count > 0)
                    {
                        DynamicLiteralsWalked++;
                        var walker = new ServerStateReadVisitor(_objects, _depth + 1);
                        inner.Accept(walker);
                        DynamicLiteralsWalked += walker.DynamicLiteralsWalked;
                    }
                }
                base.ExplicitVisit(node);
            }
        }

        internal sealed class Result
        {
            public List<string> Violations = new();
            public SortedDictionary<string, SortedSet<string>> ReadersByObject = new(StringComparer.OrdinalIgnoreCase);
            public List<string> FiltersReaders = new();
            /// <summary>The one guard each Filters reader must open with (GuardFor), by alert id.</summary>
            public SortedDictionary<string, GuardSpec> GuardByReader = new(StringComparer.OrdinalIgnoreCase);
            public int DynamicLiteralsWalked;
        }

        /// <summary>The census over any set of bodies. Pure. <paramref name="twoWay"/> adds R3 (every entry is read
        /// by some body), which only makes sense over a whole catalogue.</summary>
        internal static Result Census(IEnumerable<AlertBody> bodies,
            IReadOnlyList<(string Name, Disposition Disposition, string Evidence)> objects, bool twoWay)
        {
            var r = new Result();
            var known = objects.Concat(FiltersWithoutAlertReaders).ToList();   // R1 and R2 read both lists; R3 reads objects only
            foreach (var a in bodies)
            {
                var script = AlertQueryCensusSource.Parse(a.Query, out var errors);
                if (script == null || errors.Count > 0)
                {
                    r.Violations.Add($"{a.Id}: its query does not parse ({AlertQueryCensusSource.DescribeParseErrors(errors)}), so this census cannot see what it reads.");
                    continue;
                }
                var statements = script.Batches.SelectMany(b => b.Statements).ToList();
                var read = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in statements.Where(s => GuardShape(s) == null))
                {
                    var v = new ServerStateReadVisitor(read, 0);
                    s.Accept(v);
                    r.DynamicLiteralsWalked += v.DynamicLiteralsWalked;
                }
                foreach (var o in read)
                {
                    if (!r.ReadersByObject.TryGetValue(o, out var readers)) r.ReadersByObject[o] = readers = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    readers.Add(a.Id);
                }

                // R1 (completeness): every collected object has a measured disposition.
                foreach (var o in read.Where(o => !known.Any(x => string.Equals(x.Name, o, StringComparison.OrdinalIgnoreCase))))
                    r.Violations.Add($"{a.Id} reads {o}, which has no measured disposition. CHECK: run it as a login without VIEW SERVER STATE on .\\OLD2017 and .\\NEW2022; add it as Refuses or Filters.");

                // R2 (the guard): a reader of a Filters object opens with the guard that object maps to (GuardFor, B3-D5).
                var filtered = read.Where(o => known.Any(x => x.Disposition == Disposition.Filters && string.Equals(x.Name, o, StringComparison.OrdinalIgnoreCase))).ToList();
                if (filtered.Count == 0) continue;
                r.FiltersReaders.Add(a.Id);
                var guards = filtered.Select(GuardFor).Distinct().ToList();
                if (guards.Count > 1)
                {
                    // No shipped alert reads objects mapped to two guards; how two guards combine is a brief-level decision.
                    r.Violations.Add($"{a.Id}: reads {string.Join(" and ", filtered)}, which map to more than one guard ({string.Join(", ", guards.Select(g => g.Name))}); "
                                     + "this census cannot say which must come first. CHECK: GuardFor on this class, and a brief that rules how the guards combine.");
                    continue;
                }
                var guard = guards[0];
                r.GuardByReader[a.Id] = guard;
                var first = statements.FindIndex(s => !IsSetOption(s));
                var why = first < 0 ? "missing (no statement after the SET options)" : Mismatch(statements[first], guard);
                if (why != null)
                    r.Violations.Add($"{a.Id}: reads {string.Join(" and ", filtered)}, which SQL Server FILTERS for a login without VIEW SERVER STATE, so its first statement after any SET options must be guard {guard.Name} (THROW {guard.Number}); found: {why}. "
                                     + $"Without it such a login reads 0 or no value while the server looks healthy. CHECK: lane vss-blind-alerts brief section 3.1a, GuardFor and {guard.Name}Text on this class.");
            }

            // R3 (two-way): every entry is read by at least one alert.
            if (twoWay)
                foreach (var x in objects.Where(x => !r.ReadersByObject.ContainsKey(x.Name)))
                    r.Violations.Add($"ServerStateObjects names {x.Name}, which no shipped alert reads. Delete the entry.");
            return r;
        }

        // ── The census, over the bytes that install ─────────────────────────────────────────────────────

        [Fact]
        public void Every_alert_that_reads_a_filtered_server_state_object_carries_G4()
        {
            var bodies = Bodies(ShippedRoot());
            Assert.NotEmpty(bodies);
            var r = Census(bodies, ServerStateObjects, twoWay: true);

            _out.WriteLine($"alerts with a query: {bodies.Count}; dynamic-SQL literals parsed and walked: {r.DynamicLiteralsWalked}");
            foreach (var (o, readers) in r.ReadersByObject)
            {
                var entry = ServerStateObjects.FirstOrDefault(x => string.Equals(x.Name, o, StringComparison.OrdinalIgnoreCase));
                _out.WriteLine($"{o} [{(entry.Name == null ? "NO DISPOSITION" : entry.Disposition.ToString())}]: {string.Join(", ", readers)}");
            }
            _out.WriteLine($"R2 reads a Filters object ({r.FiltersReaders.Count}): {string.Join(", ", r.FiltersReaders)}");
            foreach (var b in bodies.Where(b => r.FiltersReaders.Contains(b.Id)))
                _out.WriteLine($"  DefinitionSignature {b.Id} = {b.Signature}");   // the REAL AlertDefinitionMigrator.DefinitionSignature
            foreach (var v in r.Violations) _out.WriteLine("VIOLATION " + v);

            Assert.NotEmpty(r.ReadersByObject);
            Assert.NotEmpty(r.FiltersReaders);
            Assert.True(r.Violations.Count == 0, string.Join(Environment.NewLine, r.Violations));
        }

        // ── Negative controls, each with its direction ──────────────────────────────────────────────────

        private static Result CensusOf(params string[] queries) =>
            Census(queries.Select((q, i) => new AlertBody("specimen" + i, q, "specimen-signature")), ServerStateObjects, twoWay: false);

        private const string RequestsBody = "SELECT COUNT(*) AS value FROM sys.dm_exec_requests WHERE blocking_session_id > 0;";

        [Fact]
        public void R2_control_an_unguarded_read_of_a_filtered_object_is_a_violation_and_a_guarded_one_is_not()
        {
            Assert.Contains("guard G4", Assert.Single(CensusOf(RequestsBody).Violations));
            Assert.Contains("guard G5", Assert.Single(CensusOf("SELECT COUNT(*) AS value FROM sys.server_event_sessions;").Violations));
            Assert.Empty(CensusOf(G4Text + " " + RequestsBody).Violations);
            Assert.Empty(CensusOf(G5Text + " " + EventSessionsBody).Violations);

            // As the evaluator sends it: SqlSessionSafety.DefaultPrefix (SET options) in front of the body.
            Assert.Empty(CensusOf(SQLTriage.Data.SqlSessionSafety.DefaultPrefix + "SET NOCOUNT ON; " + G4Text + " " + RequestsBody).Violations);

            // A read of a Refuses object needs no guard: the server's own error already reads Unknown.
            Assert.Empty(CensusOf("SELECT COUNT(*) AS value FROM sys.dm_os_wait_stats;").Violations);
        }

        private const string EventSessionsBody = "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = 'TrackFailedLogins') THEN 0 ELSE 1 END AS value";

        /// <summary>B3-D5: the event-session reader needs G5, and G4 in its place is named with the number it should throw.</summary>
        [Fact]
        public void R2_control_G4_on_an_event_session_reader_is_named_and_G5_on_a_request_reader_too()
        {
            var v = Assert.Single(CensusOf(G4Text + " " + EventSessionsBody).Violations);
            Assert.Contains("guard G5", v);
            Assert.Contains("THROW number 50005, expected 50008", v);
            var w = Assert.Single(CensusOf(G5Text + " " + RequestsBody).Violations);
            Assert.Contains("guard G4", w);
            Assert.Contains("THROW number 50008, expected 50005", w);
        }

        [Fact]
        public void R2_control_stripping_G5_from_failed_login_xevent_session_is_named()
        {
            var r = Census(ShippedWith("failed_login_xevent_session", q => q.Replace(G5Text + " ", "", StringComparison.Ordinal)), ServerStateObjects, twoWay: true);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("failed_login_xevent_session:", v);
            Assert.Contains("guard G5", v);
        }

        [Fact]
        public void R2_control_a_reader_of_objects_mapped_to_two_guards_is_named()
        {
            var v = Assert.Single(CensusOf(G4Text + " " + G5Text + " SELECT (SELECT COUNT(*) FROM sys.dm_exec_requests) + (SELECT COUNT(*) FROM sys.server_event_sessions) AS value;").Violations);
            Assert.Contains("more than one guard (G4, G5)", v);
        }

        /// <summary>B3-D6: sysprocesses is read under any schema or database, and an unguarded read is named.</summary>
        [Theory]
        [InlineData("sysprocesses")]
        [InlineData("dbo.sysprocesses")]
        [InlineData("sys.sysprocesses")]
        [InlineData("master.dbo.sysprocesses")]
        [InlineData("master..sysprocesses")]
        public void R2_control_an_unguarded_read_of_sysprocesses_under_any_schema_is_a_violation(string name)
        {
            var body = $"SELECT COUNT(*) AS value FROM {name} WHERE blocked > 0;";
            var v = Assert.Single(CensusOf(body).Violations);
            Assert.Contains("sys.sysprocesses", v);
            Assert.Contains("guard G4", v);
            Assert.Empty(CensusOf(G4Text + " " + body).Violations);
        }

        /// <summary>B3-D6: the list R3 skips holds exactly the one measured entry, and the shipped census stays green with it.</summary>
        [Fact]
        public void FiltersWithoutAlertReaders_is_the_one_measured_entry()
        {
            var entry = Assert.Single(FiltersWithoutAlertReaders);
            Assert.Equal("sys.sysprocesses", entry.Name);
            Assert.Equal(Disposition.Filters, entry.Disposition);
            Assert.DoesNotContain(ServerStateObjects, x => string.Equals(x.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
            Assert.Empty(Census(Bodies(ShippedRoot()), ServerStateObjects, twoWay: true).Violations);
        }

        [Fact]
        public void R2_control_stripping_G4_from_blocked_sessions_count_is_named()
        {
            var r = Census(ShippedWith("blocked_sessions_count", q => q.Replace(G4Text + " ", "", StringComparison.Ordinal)), ServerStateObjects, twoWay: true);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("blocked_sessions_count:", v);
            Assert.Contains("guard G4", v);
        }

        /// <summary>No member needs G1 or G2 today. A future one that does is a brief-level change: R2 insists on G4
        /// FIRST, so it goes red naming the alert until the brief says how the guards combine.</summary>
        [Fact]
        public void R2_control_G1_before_G4_on_a_member_is_named()
        {
            var r = Census(ShippedWith("blocked_sessions_count", q => G1Text + " " + q), ServerStateObjects, twoWay: true);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("blocked_sessions_count:", v);
            Assert.Contains("guard G4", v);
        }

        [Fact]
        public void R2_control_a_read_inside_dynamic_SQL_still_requires_G4()
        {
            var r = CensusOf("SET NOCOUNT ON; DECLARE @t TABLE(n INT); INSERT INTO @t EXEC (N'SELECT session_id FROM sys.dm_exec_requests'); SELECT COUNT(*) AS value FROM @t;");
            Assert.Contains("guard G4", Assert.Single(r.Violations));
            Assert.True(r.DynamicLiteralsWalked > 0);
        }

        [Fact]
        public void R2_control_a_guard_on_an_ELSE_branch_is_not_a_guard()
        {
            var r = CensusOf(G4Text.TrimEnd(';') + " ELSE PRINT 1; " + RequestsBody);
            Assert.Contains("guard G4", Assert.Single(r.Violations));
        }

        [Theory]
        [InlineData("IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF HAS_PERMS", "IF HAS_PERMS", "not guard-shaped")]
        [InlineData("<> 5 IF", "= 5 IF", "outer IF tests")]
        [InlineData("N'VIEW SERVER STATE') = 0", "N'VIEW SERVER STATE') = 1", "conjunct 1")]
        [InlineData("THROW 50005,", "THROW 50004,", "THROW number 50004")]
        [InlineData("needs VIEW SERVER STATE.'", "needs VIEW SERVER STATE!'", "message")]
        [InlineData("STATE.', 1;", "STATE.', 2;", "state")]
        public void R2_control_every_part_of_G4_is_checked(string from, string to, string expected)
        {
            Assert.Contains(from, G4Text);
            var mutated = G4Text.Replace(from, to, StringComparison.Ordinal);
            Assert.NotEqual(G4Text, mutated);
            var r = CensusOf(mutated + " " + RequestsBody);
            Assert.Contains(expected, Assert.Single(r.Violations));
        }

        [Fact]
        public void Formatting_control_a_reformatted_G4_still_matches_because_the_census_reads_the_tree()
        {
            var reformatted = "set nocount on;\r\nif convert(INT, serverproperty('EngineEdition'))<>5\r\n    if has_perms_by_name(null,null,N'VIEW SERVER STATE')=0\r\n        throw 50005, N'SQLTriage cannot see other sessions'' requests on this server, so this alert cannot give a reading. The monitoring login needs VIEW SERVER STATE.', 1;\r\nselect count(*) as value from sys.dm_exec_requests where blocking_session_id > 0;";
            Assert.Empty(CensusOf(reformatted).Violations);
        }

        [Fact]
        public void R1_control_an_object_with_no_measured_disposition_is_named()
        {
            var r = Census(ShippedWith("blocked_sessions_count", q => q + "; SELECT COUNT(*) AS value FROM sys.dm_exec_cursors(0)"), ServerStateObjects, twoWay: true);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("blocked_sessions_count reads sys.dm_exec_cursors", v);
            Assert.Contains("no measured disposition", v);
        }

        [Fact]
        public void R3_control_an_entry_no_alert_reads_is_named()
        {
            var objects = ServerStateObjects.Append(("sys.dm_tran_locks", Disposition.Refuses, "control")).ToList();
            var r = Census(Bodies(ShippedRoot()), objects, twoWay: true);
            Assert.Contains("sys.dm_tran_locks, which no shipped alert reads", Assert.Single(r.Violations));
        }

        [Fact]
        public void A_query_that_does_not_parse_is_a_violation_not_a_skip()
        {
            Assert.Contains("does not parse", Assert.Single(CensusOf("SELECT COUNT(*) AS value FROM sys.dm_exec_requests WHERE").Violations));
        }

        // ── G4 does not change what the evaluator's shape reader says about a member ────────────────────

        private static AlertEvaluationService.AlertValueShape ShapeOf(AlertDefinition a, string query) =>
            AlertEvaluationService.QueryValueShape(new AlertDefinition { Id = a.Id, Query = query, QueryMode = a.QueryMode });

        /// <summary>AlertEvaluationService.QueryValueShape is a CHARACTER classifier (COUNT(*), THEN 0 ELSE 1). G4 and G5
        /// contain neither, so every member's shape must be the same with and without its guard (GuardFor, B3-D5).</summary>
        [Fact]
        public void G4_leaves_every_members_value_shape_unchanged()
        {
            var census = Census(Bodies(ShippedRoot()), ServerStateObjects, twoWay: true);
            Assert.NotEmpty(census.FiltersReaders);
            Assert.Contains(census.GuardByReader.Values, g => g.Name == "G5");
            var shipped = AlertQueryCensusSource.Shipped();
            foreach (var id in census.FiltersReaders)
            {
                var a = shipped.Single(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                var guard = census.GuardByReader[id];
                Assert.StartsWith(guard.Text + " ", a.Query, StringComparison.Ordinal);
                var unguarded = a.Query.Substring(guard.Text.Length + 1);
                var before = ShapeOf(a, unguarded);
                var after = ShapeOf(a, a.Query);
                _out.WriteLine($"{id}: QueryValueShape without {guard.Name} {before}, with {guard.Name} {after}");
                Assert.Equal(before, after);
            }
        }

        /// <summary>The control can fail: a G4 whose message contained COUNT(*) would flip long_running_query's shape.</summary>
        [Fact]
        public void Shape_control_a_message_containing_COUNT_flips_long_running_querys_shape()
        {
            var a = AlertQueryCensusSource.Shipped().Single(x => x.Id == "long_running_query");
            var unguarded = a.Query.Substring(G4Text.Length + 1);
            var poisoned = G4Text.Replace("cannot give a reading.", "cannot give a COUNT(*) reading.", StringComparison.Ordinal);
            Assert.NotEqual(G4Text, poisoned);
            Assert.NotEqual(ShapeOf(a, unguarded), ShapeOf(a, poisoned + " " + unguarded));
        }
    }
}
