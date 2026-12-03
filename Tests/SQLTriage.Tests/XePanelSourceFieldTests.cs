/* In the name of God, the Merciful, the Compassionate */

// ── Every XML field a changed panel reads exists in a record of the source it reads (lane bundle-xe-ring-buffer-panels) ──
//
// INVARIANT. The five panels this lane moved to a recorded source (pevents.io_issues, pevents.nonyyielding, pevents.memory_oom,
// pevents.memory_broker, corr.cpu_pct) read only XML paths their source's records carry, and every equality they test on an
// XML value holds on a real record. The pre-lane bodies read fields the events do not have (scheduler_id, worker_address,
// Record/@type with a value no record carries (0 of 256, critic Q1), so they showed NULL columns or no rows.
//
// STRUCTURE: each panel body (and each parseable string literal in it: the dynamic SQL) is parsed by ScriptDom; every
// .value(path, type) / .exist(path) call with a literal path is collected, and evaluated as XPath against the panel's
// fixture records below. FIXTURES: "real" = copied from MSI\OLD2017 on 2026-10-26 (lane evidence builder/live/b04-records.txt);
// "synthesized" = built from the field names sys.dm_xe_object_columns returned on OLD2017 and NEW2022 (b01-fields-*.out),
// because neither instance has ever recorded that event. A path a record may lack by design is listed in OptionalPaths.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.XPath;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class XePanelSourceFieldTests
    {
        private readonly ITestOutputHelper _out;
        public XePanelSourceFieldTests(ITestOutputHelper output) => _out = output;

        private const string IoEventReal =
            "<event name=\"sp_server_diagnostics_component_result\" package=\"sqlserver\" timestamp=\"2026-10-26T05:16:16.264Z\"><data name=\"component\"><value>3</value><text><![CDATA[IO_SUBSYSTEM]]></text></data><data name=\"state\"><value>1</value><text><![CDATA[CLEAN]]></text></data><data name=\"data\"><value><ioSubsystem ioLatchTimeouts=\"0\" intervalLongIos=\"0\" totalLongIos=\"0\"><longestPendingRequests></longestPendingRequests></ioSubsystem></value></data></event>";
        private const string EventFileTargetSynth = "<EventFileTarget truncated=\"0\"><Buffers logged=\"1\" dropped=\"0\" /><File name=\"C:\\Log\\system_health_0_1.xel\" /></EventFileTarget>";
        private const string NonYieldSynth =
            "<event name=\"scheduler_monitor_non_yielding_ring_buffer_recorded\" package=\"sqlos\" timestamp=\"2026-10-26T05:00:00.000Z\"><data name=\"node_id\"><value>0</value></data><data name=\"scheduler\"><value>3</value></data><data name=\"worker\"><value>0x000001A2B3C4D5E6</value></data><data name=\"yields\"><value>1234</value></data></event>";
        private const string OomSynth =
            "<event name=\"memory_node_oom_ring_buffer_recorded\" package=\"sqlos\" timestamp=\"2026-10-26T05:00:00.000Z\"><data name=\"memory_node_id\"><value>0</value></data><data name=\"target_kb\"><value>1000</value></data><data name=\"committed_kb\"><value>900</value></data><data name=\"available_physical_memory_kb\"><value>500</value></data><data name=\"failure\"><value>1</value><text>FAIL_PAGE_ALLOCATION</text></data><data name=\"factor\"><value>2</value><text>MEMORY_PRESSURE</text></data></event>";
        private const string BrokerReal =
            "<Record id = \"5629\" type =\"RING_BUFFER_MEMORY_BROKER\" time =\"373708891\"><MemoryBroker><DeltaTime>101</DeltaTime><Pool>2</Pool><Broker>MEMORYBROKER_FOR_HASHED_DATA_PAGES</Broker><Notification>GROW</Notification><MemoryRatio>100</MemoryRatio><NewTarget>45381</NewTarget><Overall>210124</Overall><Rate>0</Rate><CurrentlyPredicted>0</CurrentlyPredicted><CurrentlyAllocated>0</CurrentlyAllocated><PreviouslyAllocated>0</PreviouslyAllocated></MemoryBroker></Record>";
        private const string CpuReal =
            "<Record id = \"5410\" type =\"RING_BUFFER_SCHEDULER_MONITOR\" time =\"376888076\"><SchedulerMonitorEvent><SystemHealth><ProcessUtilization>0</ProcessUtilization><SystemIdle>75</SystemIdle><UserModeTime>87500000</UserModeTime><KernelModeTime>12656250</KernelModeTime><PageFaults>122330</PageFaults><WorkingSetDelta>4218880</WorkingSetDelta><MemoryUtilization>65</MemoryUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

        internal static readonly IReadOnlyDictionary<string, string[]> Fixtures = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["pevents.io_issues"] = new[] { IoEventReal, EventFileTargetSynth },
            ["pevents.nonyyielding"] = new[] { NonYieldSynth },
            ["pevents.memory_oom"] = new[] { OomSynth },
            ["pevents.memory_broker"] = new[] { BrokerReal },
            ["corr.cpu_pct"] = new[] { CpuReal },
        };

        /// <summary>Paths a record may lack by design. pendingRequest appears only while an I/O is pending 15 s or more; no
        /// instance here had one, so its two columns read NULL on both (b02c) and their filling is UNTESTED.</summary>
        internal static readonly IReadOnlySet<string> OptionalPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "(//pendingRequest/@duration)[1]", "(//pendingRequest/@filePath)[1]",
        };

        internal sealed record XmlRead(string Path, string? EqualsLiteral);

        private sealed class XmlVisitor : TSqlFragmentVisitor
        {
            public readonly List<XmlRead> Reads = new();
            private readonly int _depth;
            public XmlVisitor(int depth) => _depth = depth;

            private static string? PathOf(ScalarExpression e) =>
                e is FunctionCall f && f.CallTarget != null && f.FunctionName.Value is "value" or "exist" && f.Parameters.Count > 0 && f.Parameters[0] is StringLiteral s ? s.Value : null;

            public override void ExplicitVisit(FunctionCall node)
            {
                if (PathOf(node) is { } p) Reads.Add(new XmlRead(p, null));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                if (node.ComparisonType == BooleanComparisonType.Equals)
                {
                    if (PathOf(node.FirstExpression) is { } p1 && node.SecondExpression is StringLiteral l1) Reads.Add(new XmlRead(p1, l1.Value));
                    else if (PathOf(node.SecondExpression) is { } p2 && node.FirstExpression is StringLiteral l2) Reads.Add(new XmlRead(p2, l2.Value));
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                if (_depth < 2)
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0 && inner.Batches.Count > 0)
                    {
                        var v = new XmlVisitor(_depth + 1);
                        inner.Accept(v);
                        Reads.AddRange(v.Reads);
                    }
                }
                base.ExplicitVisit(node);
            }
        }

        internal static List<XmlRead> XmlReadsOf(string sql)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            Assert.True(script != null && errors.Count == 0, "the panel SQL does not parse: " + AlertQueryCensusSource.DescribeParseErrors(errors));
            var v = new XmlVisitor(0);
            script!.Accept(v);
            return v.Reads;
        }

        private static (bool Selects, string? First) Eval(string xml, string path)
        {
            var nav = new XPathDocument(new StringReader(xml)).CreateNavigator();
            var r = nav.Evaluate(path);
            if (r is XPathNodeIterator it) return it.MoveNext() ? (true, it.Current!.Value) : (false, null);
            return (r is bool b ? b : r != null, Convert.ToString(r, System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>Violations of one body against its fixtures. Pure.</summary>
        internal static List<string> Check(string panelId, string sql)
        {
            var v = new List<string>();
            var reads = XmlReadsOf(sql);
            if (reads.Count == 0) v.Add($"{panelId}: no XML read was found, so nothing was checked.");
            foreach (var r in reads.Distinct())
            {
                var hits = Fixtures[panelId].Select(x => Eval(x, r.Path)).Where(h => h.Selects).ToList();
                if (hits.Count == 0 && !OptionalPaths.Contains(r.Path))
                    v.Add($"{panelId}: reads {r.Path}, which no record of its source carries.");
                if (r.EqualsLiteral != null && !hits.Any(h => h.First == r.EqualsLiteral))
                    v.Add($"{panelId}: tests {r.Path} = '{r.EqualsLiteral}', which no record of its source satisfies.");
            }
            return v;
        }

        private static string ShippedSql(string panelId) =>
            AlertEventSourceRecordedCensusTests.PanelBodies().First(b => b.Id == panelId).Query;

        [Fact]
        public void Every_xml_path_a_changed_panel_reads_is_in_a_record_of_its_source()
        {
            var v = new List<string>();
            foreach (var id in Fixtures.Keys)
            {
                var reads = XmlReadsOf(ShippedSql(id));
                _out.WriteLine($"{id}: {reads.Count} xml read(s)");
                v.AddRange(Check(id, ShippedSql(id)));
            }
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
        }

        // ── B3-1 (brief v3, gate G-F1): every TOP n (n > 1) in a changed panel keeps the NEWEST n records ──
        // corr.cpu_pct shipped from this lane at 46c2f98b as SELECT TOP 60 ... ORDER BY record_time ASC over a 256-record ring:
        // the OLDEST hour (PROVED by the gate on NEW2022). The rule reads STRUCTURE: each QuerySpecification with a TOP is
        // simulated over a fixture ring of 256 records (timestamps 1..256): ORDER BY ... DESC keeps the largest n, anything
        // else (ASC, none) keeps the smallest n. TOP (1) is out of scope by design: the "since" row and the current-file check
        // read the FIRST (oldest) event on purpose.

        internal sealed record TopRead(int N, bool Descending);

        private sealed class TopVisitor : TSqlFragmentVisitor
        {
            public readonly List<TopRead> Tops = new();
            private readonly int _depth;
            public TopVisitor(int depth) => _depth = depth;
            public override void ExplicitVisit(QuerySpecification node)
            {
                var e = node.TopRowFilter?.Expression;
                while (e is ParenthesisExpression pe) e = pe.Expression;
                if (e is IntegerLiteral lit && int.TryParse(lit.Value, out var n) && n > 1)
                    Tops.Add(new TopRead(n, node.OrderByClause?.OrderByElements.Count > 0 && node.OrderByClause.OrderByElements[0].SortOrder == SortOrder.Descending));
                base.ExplicitVisit(node);
            }
            public override void ExplicitVisit(StringLiteral node)
            {
                if (_depth < 2)
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0 && inner.Batches.Count > 0) { var v = new TopVisitor(_depth + 1); inner.Accept(v); Tops.AddRange(v.Tops); }
                }
                base.ExplicitVisit(node);
            }
        }

        internal static List<TopRead> TopsOf(string sql)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            Assert.True(script != null && errors.Count == 0, "the panel SQL does not parse: " + AlertQueryCensusSource.DescribeParseErrors(errors));
            var v = new TopVisitor(0);
            script!.Accept(v);
            return v.Tops;
        }

        /// <summary>The fixture ring's record timestamps a TOP keeps.</summary>
        internal static int[] Kept(TopRead t, int ringSize = 256)
        {
            var ring = Enumerable.Range(1, ringSize);
            return (t.Descending ? ring.OrderByDescending(x => x) : ring.OrderBy(x => x)).Take(t.N).OrderBy(x => x).ToArray();
        }

        [Fact]
        public void Cpu_pct_keeps_the_newest_60_of_a_256_record_ring()
        {
            var top = Assert.Single(TopsOf(ShippedSql("corr.cpu_pct")));
            Assert.Equal(60, top.N);
            Assert.Equal(Enumerable.Range(197, 60).ToArray(), Kept(top));
        }

        [Fact]
        public void Every_top_n_in_a_changed_panel_keeps_the_newest_n()
        {
            var v = new List<string>();
            foreach (var id in Fixtures.Keys)
            {
                var tops = TopsOf(ShippedSql(id));
                _out.WriteLine($"{id}: {tops.Count} TOP n > 1: {string.Join(", ", tops.Select(t => $"TOP {t.N} {(t.Descending ? "DESC" : "not DESC")}"))}");
                foreach (var t in tops)
                    if (!Kept(t).SequenceEqual(Enumerable.Range(256 - t.N + 1, t.N)))
                        v.Add($"{id}: TOP {t.N} keeps the OLDEST {t.N} records (its ORDER BY is not DESC), not the newest.");
            }
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
        }

        [Fact]
        public void Control_the_46c2f98b_cpu_body_keeps_the_oldest_hour()
        {
            const string seed = "SELECT TOP 60 record_time AS [Time] FROM (SELECT DATEADD(ms, -1 * (i.ms_ticks - rb.timestamp), GETDATE()) AS record_time FROM sys.dm_os_ring_buffers rb CROSS JOIN sys.dm_os_sys_info i) x ORDER BY record_time ASC";
            Assert.Equal(Enumerable.Range(1, 60).ToArray(), Kept(Assert.Single(TopsOf(seed))));
        }

        [Fact]
        public void Control_the_base_bodies_read_fields_their_source_does_not_carry()
        {
            // The f74a83de nonyielding and cpu bodies, reduced to their XML reads.
            var nonyield = "SELECT x.value('(data[@name=\"scheduler_id\"]/value)[1]','int'), x.value('(data[@name=\"worker_address\"]/value)[1]','varchar(50)') FROM (SELECT CAST(N'' AS XML) AS x) q";
            Assert.Contains(Check("pevents.nonyyielding", nonyield), m => m.Contains("scheduler_id", StringComparison.Ordinal));
            var cpu = "SELECT 1 FROM (SELECT CAST(N'' AS XML) AS r) q WHERE r.value('(./Record/@type)[1]','varchar(50)') = 'SCHEDULER_MONITOR_SYSTEM_HEALTH_RING_BUFFER_RECORDED'";
            Assert.Contains(Check("corr.cpu_pct", cpu), m => m.Contains("which no record of its source satisfies", StringComparison.Ordinal));
        }
    }
}
