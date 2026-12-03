/* In the name of God, the Merciful, the Compassionate */

// ── An alert never counts an event its instance does not record ──
//    (lane autogrow-alerts-never-fire, 2026-10-15)
//
// INVARIANT I-3. Every shipped alert body (enabled or not) that reads an Extended Events file target, the default trace or
// a ring buffer reads, for each event it filters on, a (source, event) pair that is on MeasuredSources as Recorded, with a
// cite. A pair that nobody measured, or that was measured NotRecorded, is a failure that names the alert and the pair.
// Rule: Every_event_an_alert_counts_is_measured_as_recorded.
//
// WHY. data_file_autogrow, log_file_autogrow and tempdb_autogrow counted database_file_size_change in system_health*.xel
// up to 936aff23. That event is not in system_health's definition on NEW2022 or OLD2017 and no running session carried it
// (EventClass 92 data file, 93 log file; Adrian's ruling 2026-10-14 22:31). The default-trace body reads only the CURRENT
// trace file (sys.traces.path): a growth logged in the evaluation interval just before a 20 MB rollover is missed (rollover
// about every 2.7 h on OLD2017 under load, about 13 h on NEW2022, measured by the critic), and the NZ daylight-saving
// fall-back hour can double-count or skip five minutes, because default-trace StartTime is server local time.
//
// WHAT THIS CENSUS READS: STRUCTURE. Every alert body in Config/alert-definitions.json is parsed by ScriptDom's
// TSql160Parser (AlertQueryCensusSource.Parse) and walked as a syntax tree; a parse error is a failure naming the alert.
// A parseable string literal (dynamic SQL) is parsed and walked too, to depth 3, the same walk as
// AlertDatabaseVisibilityGuardCensusTests' ReadVisitor. Sources are SchemaObjectFunctionTableReference nodes
// fn_xe_file_target_read_file and fn_trace_gettable, and NamedTableReference nodes dm_xe_session_targets, dm_xe_sessions
// and dm_os_ring_buffers. The source KEY is:
//   fn_xe_file_target_read_file  the file pattern, its first argument as a string literal (e.g. system_health*.xel);
//   fn_trace_gettable            "default trace" when the same tree reads sys.traces filtered on is_default = 1, else the
//                                rendered first argument (unmeasured, so red);
//   dm_os_ring_buffers           "dm_os_ring_buffers"; dm_xe_sessions / dm_xe_session_targets: the view's name.
// The EVENTS are the literals compared (= or IN) with the source's event column ANYWHERE in the same tree:
//   object_name (fn_xe), EventClass (fn_trace_gettable), ring_buffer_type (dm_os_ring_buffers), name (dm_xe_*).
// A source read with no such literal is the pair (source, "(any)"), which is never measured, so an unfiltered read is red.
//
// DECLARED LIMITS. Events named inside an XQuery string (event/@name) are not seen, and the literals are collected per tree,
// not tied to the FROM clause that reads the source (no shipped alert reads two of these sources at once). A file path given
// as a VARIABLE is keyed by the .xel string literal(s) assigned to that variable in the same tree (DECLARE or SET); any
// other assignment to it is not followed. Since lane bundle-xe-ring-buffer-panels (2026-10-26) every panel in
// Config/dashboard-config.json and every C# string literal under Data/ that parses as T-SQL ARE enumerated too, by the
// rules in AlertEventSourceRecordedCensusTests.Panels.cs (I-1 ring coverage, I-1a bare timestamp_utc, recorded events,
// the "since" row). C# string literals built by interpolation or concatenation are not parsed (declared there).
//
// NO COUNT IS PINNED. The enumerated pairs are printed and asserted non-empty. Every rule has a negative control below,
// including the 936aff23 system_health body of data_file_autogrow restored into a copy of the shipped catalogue.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;
using static SQLTriage.Tests.AlertDatabaseVisibilityGuardCensusTests;

namespace SQLTriage.Tests
{
    public sealed partial class AlertEventSourceRecordedCensusTests
    {
        private readonly ITestOutputHelper _out;
        public AlertEventSourceRecordedCensusTests(ITestOutputHelper output) => _out = output;

        internal enum Capture { Recorded, NotRecorded }

        internal const string DefaultTrace = "default trace";
        internal const string AnyEvent = "(any)";

        /// <summary>
        /// THE MEASURED LIST, read by AlertEventSourceRecordedCensusTests (this class): every (source, event) pair a shipped
        /// alert may count, with whether the instance records it and where that was measured. An alert counting a pair that
        /// is not here as Recorded goes red. Add a pair only with a measurement on both test instances.
        /// </summary>
        internal static readonly IReadOnlyList<(string Source, string Event, Capture Capture, string Cite)> MeasuredSources =
            new[]
            {
                (DefaultTrace, "92", Capture.Recorded,
                 "Data File Auto Grow. In the default trace's event list on NEW2022 and OLD2017 (lane autogrow-alerts-never-fire brief "
                 + "critic probe4) and planted live by the lane's builder: a 1 MB growth of a new database's data file logged an "
                 + "EventClass 92 row on both instances (evidence builder/live/L1-*)."),
                (DefaultTrace, "93", Capture.Recorded,
                 "Log File Auto Grow. In the default trace's event list on NEW2022 and OLD2017 (design review probe4) and planted live "
                 + "by the lane's builder: a log growth logged an EventClass 93 row on both instances (evidence builder/live/L1-*)."),
                ("dm_os_ring_buffers", "RING_BUFFER_SCHEDULER_MONITOR", Capture.Recorded,
                 "The scheduler-monitor ring buffer held 256 records, each with a SystemHealth node, on NEW2022 and OLD2017 "
                 + "(lane autogrow-alerts-never-fire design review class-sweep table, probe3, 2026-10-14)."),
                ("system_health*.xel", "xml_deadlock_report", Capture.Recorded,
                 "In system_health's event list on NEW2022 and OLD2017; its event files held 137 (NEW2022) and 90 (OLD2017) of them "
                 + "on 2026-10-26 (lane bundle-xe-ring-buffer-panels evidence builder/live/b01-fields-*.out)."),
                ("system_health*.xel", "sp_server_diagnostics_component_result", Capture.Recorded,
                 "In system_health's event list on both; the IO_SUBSYSTEM component was read 12 times in the last hour on both "
                 + "(lane bundle-xe-ring-buffer-panels builder/live/b02b-panels-*.out)."),
                ("system_health*.xel", "scheduler_monitor_non_yielding_ring_buffer_recorded", Capture.Recorded,
                 "In system_health's event list on NEW2022 and OLD2017 (b01). 0 occurred in the files (since 2026-10-12 12:47:53 UTC on "
                 + "NEW2022, 2026-10-22 16:26:13 UTC on OLD2017); the field names are from sys.dm_xe_object_columns on both (b01)."),
                ("system_health*.xel", "memory_node_oom_ring_buffer_recorded", Capture.Recorded,
                 "In system_health's event list on NEW2022 and OLD2017 (b01). 0 occurred in the files over the same coverage; the "
                 + "field names are from sys.dm_xe_object_columns on both (b01)."),
                ("dm_os_ring_buffers", "RING_BUFFER_MEMORY_BROKER", Capture.Recorded,
                 "256 records on NEW2022 and on OLD2017, each a MemoryBroker element with Broker, Notification, NewTarget and "
                 + "CurrentlyAllocated (b01, b04-records.txt; the panel returned 50 rows on both, b02b)."),
                ("dm_xe_sessions", "system_health", Capture.Recorded,
                 "system_health was running on NEW2022 and OLD2017 on 2026-10-26 (b01: its ring and event file targets were read)."),
                ("dm_xe_session_targets", "system_health", Capture.Recorded,
                 "system_health's event_file and ring_buffer targets were read on NEW2022 and OLD2017 (b01, b03 printed the current file)."),
                ("system_health*.xel", "io_request_slow", Capture.NotRecorded,
                 "Not in system_health's event list on NEW2022 or OLD2017 (b01); the pre-lane pevents.io_issues body read it from the "
                 + "ring buffer and could never show a row."),
                ("system_health*.xel", "out_of_memory", Capture.NotRecorded,
                 "Not in system_health's event list on NEW2022 or OLD2017 (b01); the pre-lane pevents.memory_oom body read it."),
                ("system_health*.xel", "database_file_size_change", Capture.NotRecorded,
                 "Not in system_health's event list on NEW2022 or OLD2017 and in no running session (design review probe P9, "
                 + "2026-10-14). The 936aff23 autogrow bodies counted it and read 0 for ever."),
            };

        internal sealed record EventRead(string AlertId, string Source, string Event);

        // ── The tree walk ───────────────────────────────────────────────────────────────────────────────

        private sealed class Tree
        {
            public readonly List<(string Kind, string Key)> Sources = new();
            public readonly List<(string Column, string Literal)> Compared = new();
            public bool ReadsDefaultTraceRow;
            public bool ReadsSysTraces;
            /// <summary>Every string literal value in the tree (the panel rules read them; a check over their CHARACTERS is a tripwire).</summary>
            public readonly List<string> Literals = new();
            /// <summary>Variable name -> the string literals assigned to it directly (DECLARE ... = N'...' or SET ... = N'...').</summary>
            public readonly Dictionary<string, List<string>> VarLiterals = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>I-1a: comparisons that put a lower bound on the BARE timestamp_utc column (col &gt; x, col &gt;= x, x &lt; col, x &lt;= col).</summary>
            public readonly List<string> BareTimestampLowerBounds = new();
        }

        private static string? LastName(ColumnReferenceExpression c) =>
            c.MultiPartIdentifier?.Identifiers.Count > 0 ? c.MultiPartIdentifier.Identifiers[^1].Value : null;

        private static string? LiteralText(ScalarExpression e) => e switch
        {
            StringLiteral s => s.Value,
            IntegerLiteral i => i.Value,
            _ => null,
        };

        private sealed class SourceVisitor : TSqlFragmentVisitor
        {
            private readonly Tree _tree;
            private readonly int _depth;
            private readonly List<Tree> _trees;
            public SourceVisitor(Tree tree, List<Tree> trees, int depth) { _tree = tree; _trees = trees; _depth = depth; }

            public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
            {
                var name = node.SchemaObject?.BaseIdentifier?.Value;
                if (string.Equals(name, "fn_xe_file_target_read_file", StringComparison.OrdinalIgnoreCase))
                    _tree.Sources.Add(("fn_xe", node.Parameters.Count > 0 && node.Parameters[0] is StringLiteral p ? p.Value
                        : node.Parameters.Count > 0 && node.Parameters[0] is VariableReference v ? VarKeyPrefix + v.Name.TrimStart('@') : Render(node)));
                else if (string.Equals(name, "fn_trace_gettable", StringComparison.OrdinalIgnoreCase))
                    _tree.Sources.Add(("fn_trace", node.Parameters.Count > 0 ? Render(node.Parameters[0]) : Render(node)));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(NamedTableReference node)
            {
                var name = node.SchemaObject?.BaseIdentifier?.Value;
                if (string.Equals(name, "dm_os_ring_buffers", StringComparison.OrdinalIgnoreCase)) _tree.Sources.Add(("rb", "dm_os_ring_buffers"));
                else if (string.Equals(name, "dm_xe_sessions", StringComparison.OrdinalIgnoreCase)) _tree.Sources.Add(("xe", "dm_xe_sessions"));
                else if (string.Equals(name, "dm_xe_session_targets", StringComparison.OrdinalIgnoreCase)) _tree.Sources.Add(("xe", "dm_xe_session_targets"));
                else if (string.Equals(name, "traces", StringComparison.OrdinalIgnoreCase)
                         && string.Equals(node.SchemaObject?.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase))
                    _tree.ReadsSysTraces = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(DeclareVariableElement node)
            {
                if (node.Value is StringLiteral s) VarLiteral(node.VariableName.Value, s.Value);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                if (node.Expression is StringLiteral s && node.Variable != null) VarLiteral(node.Variable.Name, s.Value);
                base.ExplicitVisit(node);
            }

            private void VarLiteral(string name, string value)
            {
                name = name.TrimStart('@');
                if (!_tree.VarLiterals.TryGetValue(name, out var l)) _tree.VarLiterals[name] = l = new List<string>();
                l.Add(value);
            }

            private static bool IsBareTimestampUtc(ScalarExpression e) =>
                e is ColumnReferenceExpression c && string.Equals(LastName(c), "timestamp_utc", StringComparison.OrdinalIgnoreCase);

            public override void ExplicitVisit(BooleanTernaryExpression node)
            {
                // B3-3: x BETWEEN a AND b on the bare column is a lower bound too (brief v3; ScriptDom node, not characters).
                if (node.TernaryExpressionType == BooleanTernaryExpressionType.Between && IsBareTimestampUtc(node.FirstExpression))
                    _tree.BareTimestampLowerBounds.Add(Render(node));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                var lower = node.ComparisonType switch
                {
                    BooleanComparisonType.GreaterThan or BooleanComparisonType.GreaterThanOrEqualTo => IsBareTimestampUtc(node.FirstExpression),
                    BooleanComparisonType.LessThan or BooleanComparisonType.LessThanOrEqualTo => IsBareTimestampUtc(node.SecondExpression),
                    _ => false,
                };
                if (lower) _tree.BareTimestampLowerBounds.Add(Render(node));
                if (node.ComparisonType == BooleanComparisonType.Equals)
                {
                    if (node.FirstExpression is ColumnReferenceExpression c1 && LiteralText(node.SecondExpression) is string l1) Add(LastName(c1), l1);
                    else if (node.SecondExpression is ColumnReferenceExpression c2 && LiteralText(node.FirstExpression) is string l2) Add(LastName(c2), l2);
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(InPredicate node)
            {
                if (!node.NotDefined && node.Subquery == null && node.Expression is ColumnReferenceExpression c)
                    foreach (var v in node.Values)
                        if (LiteralText(v) is string l) Add(LastName(c), l);
                base.ExplicitVisit(node);
            }

            private void Add(string? column, string literal)
            {
                if (column == null) return;
                _tree.Compared.Add((column, literal));
                if (string.Equals(column, "is_default", StringComparison.OrdinalIgnoreCase) && literal == "1") _tree.ReadsDefaultTraceRow = true;
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                _tree.Literals.Add(node.Value);
                if (_depth < 3 && !string.IsNullOrWhiteSpace(node.Value))
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0 && inner.Batches.Count > 0)
                    {
                        var t = new Tree();
                        _trees.Add(t);
                        inner.Accept(new SourceVisitor(t, _trees, _depth + 1));
                    }
                }
                base.ExplicitVisit(node);
            }
        }

        private static readonly Dictionary<string, string> EventColumn = new(StringComparer.Ordinal)
        {
            ["fn_xe"] = "object_name", ["fn_trace"] = "EventClass", ["rb"] = "ring_buffer_type", ["xe"] = "name",
        };

        private const string VarKeyPrefix = "@var:";

        /// <summary>The trees of one body (the body and each parseable string literal in it, to depth 3). Null when it does not parse.</summary>
        private static List<Tree>? TreesOf(string query, out string? parseError)
        {
            var script = AlertQueryCensusSource.Parse(query, out var errors);
            if (script == null || errors.Count > 0) { parseError = AlertQueryCensusSource.DescribeParseErrors(errors); return null; }
            parseError = null;
            var trees = new List<Tree> { new() };
            script.Accept(new SourceVisitor(trees[0], trees, 0));
            return trees;
        }

        /// <summary>A source key, with a variable file path resolved to the ONE distinct .xel literal assigned to it in its tree.</summary>
        private static string Key(Tree t, string key)
        {
            if (!key.StartsWith(VarKeyPrefix, StringComparison.Ordinal)) return key;
            var name = key[VarKeyPrefix.Length..];
            var xel = t.VarLiterals.TryGetValue(name, out var l)
                ? l.Where(v => v.EndsWith(".xel", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
            return xel.Count == 1 ? xel[0] : name;
        }

        /// <summary>Every (source, event) pair one body reads. Null when the body does not parse.</summary>
        internal static List<EventRead>? ReadsOf(string alertId, string query, out string? parseError)
        {
            var trees = TreesOf(query, out parseError);
            if (trees == null) return null;
            var reads = new List<EventRead>();
            foreach (var t in trees)
                foreach (var (kind, rawKey) in t.Sources)
                {
                    var key = Key(t, rawKey);
                    var source = kind == "fn_trace" && t.ReadsSysTraces && t.ReadsDefaultTraceRow ? DefaultTrace : key;
                    var events = t.Compared.Where(x => string.Equals(x.Column, EventColumn[kind], StringComparison.OrdinalIgnoreCase))
                        .Select(x => x.Literal).Distinct(StringComparer.Ordinal).ToList();
                    if (events.Count == 0) events.Add(AnyEvent);
                    reads.AddRange(events.Select(e => new EventRead(alertId, source, e)));
                }
            return reads.Distinct().ToList();
        }

        /// <summary>The census over any set of bodies. Pure.</summary>
        internal static List<string> Census(IEnumerable<AlertBody> bodies,
            IReadOnlyList<(string Source, string Event, Capture Capture, string Cite)> measured, List<EventRead>? seen = null)
        {
            var violations = new List<string>();
            foreach (var b in bodies)
            {
                var reads = ReadsOf(b.Id, b.Query, out var parseError);
                if (reads == null) { violations.Add($"{b.Id}: the query does not parse ({parseError}), so its event sources cannot be checked."); continue; }
                foreach (var r in reads)
                {
                    seen?.Add(r);
                    var m = measured.FirstOrDefault(x => string.Equals(x.Source, r.Source, StringComparison.OrdinalIgnoreCase)
                                                         && string.Equals(x.Event, r.Event, StringComparison.OrdinalIgnoreCase));
                    if (m.Source == null)
                        violations.Add($"{b.Id}: counts event '{r.Event}' from '{r.Source}', a pair nobody has measured. CHECK: that the instance records it "
                                       + "(on both test instances), then add it to AlertEventSourceRecordedCensusTests.MeasuredSources with the cite; or read a recorded source.");
                    else if (m.Capture != Capture.Recorded)
                        violations.Add($"{b.Id}: counts event '{r.Event}' from '{r.Source}', which is measured NOT RECORDED ({m.Cite}). "
                                       + "This alert would read 0 for ever. CHECK: read a source the instance records, or read Unknown with the reason.");
                }
            }
            return violations;
        }

        private static List<AlertBody> ShippedBodies() => Bodies(ShippedRoot());

        /// <summary>The 936aff23 body of data_file_autogrow, verbatim: the seed of this lane's defect.</summary>
        internal const string SeedDataBody =
            "SELECT COUNT(*) AS value FROM sys.fn_xe_file_target_read_file('system_health*.xel', NULL, NULL, NULL) WHERE object_name = 'database_file_size_change' AND CONVERT(XML, event_data).value('(event/data[@name=\"file_type\"]/text)[1]','varchar(10)') = 'Data' AND CONVERT(XML, event_data).value('(event/@timestamp)[1]','datetime2') > DATEADD(MINUTE, -5, SYSUTCDATETIME())";

        private static List<AlertBody> WithBody(string id, string query) =>
            ShippedBodies().Select(b => b.Id == id ? b with { Query = query } : b).ToList();

        // ── The rule ────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Every_event_an_alert_counts_is_measured_as_recorded()
        {
            var seen = new List<EventRead>();
            var violations = Census(ShippedBodies(), MeasuredSources, seen);
            foreach (var r in seen.OrderBy(r => r.AlertId, StringComparer.Ordinal)) _out.WriteLine($"{r.AlertId}: {r.Source} / {r.Event}");
            Assert.NotEmpty(seen);
            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

            // The three autogrow alerts are enumerated as default-trace readers (the census is not vacuous for its seed).
            foreach (var id in DefaultTraceUnreadableIsUnknownTests.AutogrowAlerts)
                Assert.Contains(seen, r => r.AlertId == id && r.Source == DefaultTrace);
        }

        [Fact]
        public void Every_recorded_entry_is_read_by_some_alert()
        {
            var seen = new List<EventRead>();
            Census(ShippedBodies(), MeasuredSources, seen);
            Census(PanelBodies(), MeasuredSources, seen);
            var unread = MeasuredSources.Where(m => m.Capture == Capture.Recorded
                && !seen.Any(r => string.Equals(r.Source, m.Source, StringComparison.OrdinalIgnoreCase) && string.Equals(r.Event, m.Event, StringComparison.OrdinalIgnoreCase)))
                .Select(m => $"{m.Source} / {m.Event}").ToList();
            Assert.True(unread.Count == 0, "MeasuredSources lists Recorded pairs no shipped alert or panel reads (delete them or keep them as NotRecorded knowledge): " + string.Join(", ", unread));
        }

        // ── Negative controls ───────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Control_restoring_the_936aff23_system_health_body_of_data_file_autogrow_is_named()
        {
            var v = Assert.Single(Census(WithBody("data_file_autogrow", SeedDataBody), MeasuredSources));
            _out.WriteLine(v);
            Assert.Contains("data_file_autogrow: counts event 'database_file_size_change' from 'system_health*.xel'", v);
            Assert.Contains("NOT RECORDED", v);
        }

        [Fact]
        public void Control_an_unmeasured_event_is_named()
        {
            var v = Assert.Single(Census(WithBody("log_file_autogrow",
                "SELECT COUNT(*) AS value FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) WHERE object_name IN (N'wait_info')"), MeasuredSources));
            Assert.Contains("'wait_info' from 'system_health*.xel', a pair nobody has measured", v);
        }

        [Fact]
        public void Control_a_trace_event_class_nobody_measured_is_named()
        {
            var shipped = ShippedBodies().Single(b => b.Id == "tempdb_autogrow").Query;
            Assert.Contains("EventClass IN (92, 93)", shipped);
            var v = Assert.Single(Census(WithBody("tempdb_autogrow", shipped.Replace("EventClass IN (92, 93)", "EventClass IN (92, 94)", StringComparison.Ordinal)), MeasuredSources));
            Assert.Contains("tempdb_autogrow: counts event '94' from 'default trace'", v);
        }

        [Fact]
        public void Control_an_unfiltered_read_and_a_trace_file_that_is_not_the_default_are_named()
        {
            var unfiltered = Assert.Single(Census(WithBody("data_file_autogrow",
                "SELECT COUNT(*) AS value FROM sys.fn_xe_file_target_read_file('system_health*.xel', NULL, NULL, NULL)"), MeasuredSources));
            Assert.Contains($"event '{AnyEvent}'", unfiltered);

            var shipped = ShippedBodies().Single(b => b.Id == "data_file_autogrow").Query;
            var notDefault = Assert.Single(Census(WithBody("data_file_autogrow", shipped.Replace("WHERE is_default = 1)", "WHERE id = 2)", StringComparison.Ordinal)), MeasuredSources));
            Assert.Contains("counts event '92' from '@path'", notDefault);
        }

        [Fact]
        public void Control_a_read_inside_dynamic_SQL_is_still_checked()
        {
            var dynamicSeed = "EXEC (N'" + SeedDataBody.Replace("'", "''", StringComparison.Ordinal) + "')";
            var v = Assert.Single(Census(WithBody("data_file_autogrow", dynamicSeed), MeasuredSources));
            Assert.Contains("'database_file_size_change' from 'system_health*.xel'", v);
        }

        [Fact]
        public void Formatting_control_a_reformatted_body_reads_the_same_pairs_because_the_census_reads_the_tree()
        {
            var shipped = ShippedBodies().Single(b => b.Id == "data_file_autogrow").Query;
            var reformatted = shipped.Replace(" ", "\r\n  ", StringComparison.Ordinal).Replace("EventClass", "eventclass", StringComparison.Ordinal)
                .Replace("is_default", "IS_DEFAULT", StringComparison.Ordinal);
            Assert.Equal(ReadsOf("x", shipped, out _)!.Select(r => (r.Source, r.Event)), ReadsOf("x", reformatted, out _)!.Select(r => (r.Source, r.Event)));
            Assert.Empty(Census(WithBody("data_file_autogrow", reformatted), MeasuredSources));
        }

        [Fact]
        public void A_query_that_does_not_parse_is_a_violation_not_a_skip()
        {
            var v = Assert.Single(Census(WithBody("data_file_autogrow", "SELECT COUNT(* FROM"), MeasuredSources));
            Assert.Contains("data_file_autogrow: the query does not parse", v);
        }
    }
}
