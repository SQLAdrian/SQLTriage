/* In the name of God, the Merciful, the Compassionate */

// ── Panels and C# readers never report "none" from an Extended Events source they cannot fully see ──
//    (lane bundle-xe-ring-buffer-panels, 2026-10-26; class defect-classes/xe-ring-buffer-truncation-blind.md)
//
// INVARIANT I-1. Every dashboard panel and C# reader that reads Extended Events data reads a source the instance records,
// and never reports "none" from a source it cannot fully see. The XML view of a ring_buffer target's target_data is capped
// (about 8 MiB) and keeps the OLDEST events, so a reader of it must say when it cannot see (truncated / wrapped).
// INVARIANT I-1a. Never a lower bound on the BARE timestamp_utc column of sys.fn_xe_file_target_read_file: PROVED 2026-10-26
//
// WHAT THIS HALF READS: STRUCTURE. Panels come from OwnQueryCostCensusTests.LoadShippedDashboards (the shared walker) and
// DashboardDefinition.AllPanels(); C# readers are every string literal token under Data/ found by Roslyn's syntax tree that
// ScriptDom parses as T-SQL with no error. DECLARED LIMIT: interpolated and concatenated C# strings are NOT parsed, so the
// census would not have seen the class's own C# instance, XEventService.GetLiveEventsAsync (an interpolated $@ string with a
// bare timestamp_utc >; deleted by this lane). An expression-wrapped bound such as DATEADD(MINUTE, 10, f.timestamp_utc) >
// SYSUTCDATETIME() (AlertSubjectResolver.DeadlockSql2017, PROVED correct 2026-10-14 by its own comment) is allowed. Each body
// is walked by the same SourceVisitor as the alerts. Rules:
//   r1 a tree that reads dm_xe_session_targets and compares target_name with 'ring_buffer' must read the RingBufferTarget
//      @truncated attribute and produce the "Coverage unknown - " row (panels), or be a PINNED C# reader whose coverage test
//      exists (CSharpRingReaders). The @truncated and row checks look at the CHARACTERS of string literals: a TRIPWIRE, not
//      the guarantee (CLAUDE.md generation rule 2b); the guarantee for the C# readers is XeRingCoverage and its tests.
//   r2 (I-1a) a tree that reads fn_xe_file_target_read_file carries no lower bound on the bare timestamp_utc column
//      (>, >=, reversed <, <=, and BETWEEN with the bare column tested).
//   r3 every (source, event) pair a panel reads is on MeasuredSources as Recorded, or the panel is a pinned exception.
//   r4 every panel that reads fn_xe_file_target_read_file has the "No events recorded since " row (a string literal that
//      starts with it: a TRIPWIRE over characters), or is a pinned exception with its reason.
// NO COUNT IS PINNED: the enumerated sites are printed and asserted non-empty; every rule has a negative control.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data.Models;
using Xunit;
using static SQLTriage.Tests.AlertDatabaseVisibilityGuardCensusTests;

namespace SQLTriage.Tests
{
    public sealed partial class AlertEventSourceRecordedCensusTests
    {
        internal const string SinceRowPrefix = "No events recorded since ";
        internal const string RingCoveragePrefix = "Coverage unknown - ";

        /// <summary>Panels exempt from r3 or r4, by panel id, with the reason. Adding one is a reviewed code change.</summary>
        internal static readonly IReadOnlyDictionary<string, string> PanelSourceExceptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["live.xe_deadlock_status"] = "r3: a metadata read (is any running session capturing xml_deadlock_report?), it counts no event.",
            ["live.deadlocks"] = "r4: reads the system_health FILE for the last day and shows an empty grid when none; its coverage row is OUT of "
                                 + "this lane's scope by the orchestrator's ruling F14 (brief: related, not this class) and is listed in the lane notes.",
        };

        /// <summary>The C# ring_buffer readers, by "Type.Member" of the literal, and the test class that proves each says when it
        /// cannot see. A new reader is red until it is added here with its test; a pinned reader that is gone is red too.</summary>
        internal static readonly IReadOnlyDictionary<string, (string ProductType, string Test)> CSharpRingReaders = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["BlockingForensicsService.DeadlockRingBufferSql"] = ("SQLTriage.Data.Services.BlockingForensicsService", "BlockingForensicsRingCoverageTests"),
            // Full-only: buildprofile.targets removes Data\Services\GuardedCapture under community, and its test is Gated.
            ["XeSessionSql.ReadSql"] = ("SQLTriage.Data.Services.GuardedCapture.XeSessionSql", "Gated.XeCaptureRingWrapTests"),
        };

        internal static List<AlertBody> PanelBodies(DashboardConfigRoot? root = null)
        {
            var list = new List<AlertBody>();
            foreach (var d in (root ?? OwnQueryCostCensusTests.LoadShippedDashboards()).Dashboards ?? new List<DashboardDefinition>())
                foreach (var (_, p) in OwnQueryCostCensusTests.PanelsWithTab(d))
                    foreach (var q in new[] { p.Query?.SqlServer, p.Query?.SqlServerLegacy })
                        if (!string.IsNullOrWhiteSpace(q)) list.Add(new AlertBody(p.Id, q!, ""));
            return list;
        }

        internal sealed record CSharpSql(string Site, string Sql);

        /// <summary>Every string literal token under Data/ (Roslyn syntax tree) that parses as T-SQL and reads an XE source.</summary>
        internal static List<CSharpSql> CSharpXeReaders()
        {
            var root = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data");
            var sites = new List<CSharpSql>();
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
                foreach (var lit in tree.GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.StringLiteralExpression)))
                {
                    var text = lit.Token.ValueText;
                    if (text.Length < 20) continue;
                    var trees = TreesOf(text, out var err);
                    if (trees == null || !trees.Any(t => t.Sources.Any(s => s.Kind is "fn_xe" or "xe"))) continue;
                    var member = lit.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
                    var type = lit.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?";
                    var name = member switch
                    {
                        FieldDeclarationSyntax f => f.Declaration.Variables.First().Identifier.Text,
                        MethodDeclarationSyntax m => m.Identifier.Text,
                        PropertyDeclarationSyntax pr => pr.Identifier.Text,
                        _ => "?",
                    };
                    sites.Add(new CSharpSql(type + "." + name, text));
                }
            }
            return sites;
        }

        private static bool ReadsRing(Tree t) =>
            t.Sources.Any(s => s.Key == "dm_xe_session_targets")
            && t.Compared.Any(c => string.Equals(c.Column, "target_name", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Literal, "ring_buffer", StringComparison.OrdinalIgnoreCase));

        /// <summary>r1, r2, r4 over panel bodies. Pure.</summary>
        internal static List<string> PanelCoverageCensus(IEnumerable<AlertBody> panels)
        {
            var v = new List<string>();
            foreach (var p in panels)
            {
                var trees = TreesOf(p.Query, out var err);
                if (trees == null) { v.Add($"{p.Id}: the query does not parse ({err}), so its sources cannot be checked."); continue; }
                var literals = trees.SelectMany(t => t.Literals).ToList();
                foreach (var t in trees)
                {
                    if (ReadsRing(t) && !(t.Literals.Any(l => l.Contains("@truncated", StringComparison.Ordinal)) && literals.Any(l => l.StartsWith(RingCoveragePrefix, StringComparison.Ordinal))))
                        v.Add($"{p.Id}: reads the ring_buffer target's XML without reading @truncated and showing a '{RingCoveragePrefix}...' row (I-1).");
                    if (t.Sources.Any(s => s.Kind == "fn_xe"))
                        foreach (var b in t.BareTimestampLowerBounds)
                            v.Add($"{p.Id}: a lower bound on the bare timestamp_utc column ({b}) returns no rows (I-1a): write CAST(timestamp_utc AS datetime2(7)).");
                }
                if (trees.Any(t => t.Sources.Any(s => s.Kind == "fn_xe")) && !literals.Any(l => l.StartsWith(SinceRowPrefix, StringComparison.Ordinal))
                    && !(PanelSourceExceptions.TryGetValue(p.Id, out var why) && why.StartsWith("r4", StringComparison.Ordinal)))
                    v.Add($"{p.Id}: reads the system_health file and has no '{SinceRowPrefix}...' row, so no events would show as an empty grid (I-1).");
            }
            return v.Distinct().ToList();
        }

        [Fact]
        public void Every_event_a_panel_reads_is_measured_as_recorded()
        {
            var seen = new List<EventRead>();
            var violations = Census(PanelBodies(), MeasuredSources, seen)
                .Where(x => !PanelSourceExceptions.Any(e => e.Value.StartsWith("r3", StringComparison.Ordinal) && x.StartsWith(e.Key + ":", StringComparison.Ordinal))).ToList();
            foreach (var r in seen.OrderBy(r => r.AlertId, StringComparer.Ordinal)) _out.WriteLine($"{r.AlertId}: {r.Source} / {r.Event}");
            Assert.NotEmpty(seen);
            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
            foreach (var id in new[] { "pevents.io_issues", "pevents.nonyyielding", "pevents.memory_oom", "pevents.memory_broker", "corr.cpu_pct" })
                Assert.Contains(seen, r => r.AlertId == id);
        }

        [Fact]
        public void Every_panel_reading_an_XE_source_can_see_it_or_says_so()
        {
            var bodies = PanelBodies();
            var v = PanelCoverageCensus(bodies);
            _out.WriteLine($"{bodies.Count} panel bodies walked");
            Assert.NotEmpty(bodies);
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
        }

        [Fact]
        public void Every_alert_reading_the_event_file_has_no_bare_timestamp_lower_bound()
        {
            var v = new List<string>();
            foreach (var b in ShippedBodies())
                foreach (var t in TreesOf(b.Query, out _) ?? new List<Tree>())
                    if (t.Sources.Any(s => s.Kind == "fn_xe")) v.AddRange(t.BareTimestampLowerBounds.Select(x => $"{b.Id}: {x}"));
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
        }

        [Fact]
        public void Every_csharp_ring_buffer_reader_is_pinned_with_its_coverage_test()
        {
            var sites = CSharpXeReaders();
            foreach (var s in sites) _out.WriteLine(s.Site);
            Assert.NotEmpty(sites);
            var v = new List<string>();
            var ring = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in sites)
                foreach (var t in TreesOf(s.Sql, out _)!)
                {
                    if (t.Sources.Any(x => x.Kind == "fn_xe"))
                        v.AddRange(t.BareTimestampLowerBounds.Select(x => $"{s.Site}: a lower bound on the bare timestamp_utc column ({x}) returns no rows (I-1a)."));
                    if (ReadsRing(t)) ring.Add(s.Site);
                }
            foreach (var site in ring.Where(r => !CSharpRingReaders.ContainsKey(r)))
                v.Add($"{site}: reads a ring_buffer target's XML and is not pinned in CSharpRingReaders with a test that proves it says when it cannot see (I-1).");
            var product = typeof(SQLTriage.Data.Services.XeRingCoverage).Assembly;
            foreach (var (site, (productType, test)) in CSharpRingReaders)
            {
                if (!ring.Contains(site)) v.Add($"{site}: pinned in CSharpRingReaders but no longer reads a ring_buffer target: remove the pin.");
                var compiled = product.GetType(productType) != null;   // false = this build profile removed the reader
                if (compiled && typeof(AlertEventSourceRecordedCensusTests).Assembly.GetType("SQLTriage.Tests." + test) == null)
                    v.Add($"{site}: its coverage test class SQLTriage.Tests.{test} does not exist.");
            }
            Assert.True(v.Count == 0, string.Join(Environment.NewLine, v));
        }

        // ── Negative controls ───────────────────────────────────────────────────────────────────────────

        /// <summary>The base (f74a83de) body of pevents.nonyyielding, which read the ring buffer's XML with no coverage row.</summary>
        internal const string SeedRingPanel =
            "IF EXISTS (SELECT 1 FROM sys.dm_xe_sessions WHERE name = 'system_health')\nBEGIN\n  DECLARE @rb XML = (SELECT CAST(t.target_data AS XML) FROM sys.dm_xe_session_targets t JOIN sys.dm_xe_sessions s ON t.event_session_address = s.address WHERE s.name = 'system_health' AND t.target_name = 'ring_buffer');\n  SELECT TOP 50\n    xdr.value('(@timestamp)[1]','datetime2')  AS [Time]\n  FROM @rb.nodes('/RingBufferTarget/event[@name=\"scheduler_monitor_non_yielding_ring_buffer_recorded\"]') AS x(xdr)\n  ORDER BY [Time] DESC\nEND\nELSE SELECT 'system_health XEvent session not running' AS [Info]";

        [Fact]
        public void Control_the_base_ring_buffer_panel_body_is_named()
        {
            var v = PanelCoverageCensus(new[] { new AlertBody("pevents.nonyyielding", SeedRingPanel, "") });
            Assert.Contains(v, x => x.Contains("reads the ring_buffer target's XML without reading @truncated", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_a_bare_timestamp_lower_bound_is_named_in_either_order_and_the_cast_form_is_not()
        {
            const string ok = "SELECT 1 FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) f WHERE f.object_name = N'xml_deadlock_report' AND CAST(f.timestamp_utc AS datetime2(7)) > DATEADD(HOUR, -1, SYSUTCDATETIME())";
            var since = $" SELECT N'{SinceRowPrefix}x' AS [Info]";
            Assert.Empty(PanelCoverageCensus(new[] { new AlertBody("x", ok + since, "") }));
            // The PROVED expression-wrapped form stays allowed (AlertSubjectResolver.DeadlockSql2017).
            Assert.Empty(PanelCoverageCensus(new[] { new AlertBody("x", ok.Replace("CAST(f.timestamp_utc AS datetime2(7)) > DATEADD(HOUR, -1, SYSUTCDATETIME())",
                "DATEADD(MINUTE, 10, f.timestamp_utc) > SYSUTCDATETIME()", StringComparison.Ordinal) + since, "") }));
            foreach (var bad in new[] { "f.timestamp_utc > DATEADD(HOUR, -1, SYSUTCDATETIME())", "f.timestamp_utc >= @from", "@from < f.timestamp_utc",
                                        "f.timestamp_utc BETWEEN DATEADD(HOUR, -1, SYSUTCDATETIME()) AND SYSUTCDATETIME()" })
            {
                var v = PanelCoverageCensus(new[] { new AlertBody("x", ok.Replace("CAST(f.timestamp_utc AS datetime2(7)) > DATEADD(HOUR, -1, SYSUTCDATETIME())", bad, StringComparison.Ordinal) + since, "") });
                Assert.Contains(v, x => x.Contains("bare timestamp_utc", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void Control_a_bare_timestamp_lower_bound_inside_dynamic_SQL_is_named()
        {
            var inner = "SELECT 1 FROM sys.fn_xe_file_target_read_file(N''system_health*.xel'', NULL, NULL, NULL) f WHERE f.timestamp_utc > DATEADD(HOUR, -1, SYSUTCDATETIME())";
            var v = PanelCoverageCensus(new[] { new AlertBody("x", $"EXEC sys.sp_executesql N'{inner}'; SELECT N'{SinceRowPrefix}x'", "") });
            Assert.Contains(v, x => x.Contains("bare timestamp_utc", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_a_file_panel_without_the_since_row_is_named()
        {
            var v = PanelCoverageCensus(new[] { new AlertBody("pevents.memory_oom",
                "SELECT TOP 50 f.object_name FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) f WHERE f.object_name = N'memory_node_oom_ring_buffer_recorded'", "") });
            Assert.Contains(v, x => x.Contains("has no 'No events recorded since", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_a_variable_file_path_is_keyed_by_its_xel_literal_and_an_unmeasured_event_on_it_is_named()
        {
            const string body = "DECLARE @path nvarchar(260) = (SELECT TOP 1 name FROM sys.objects); IF @path IS NULL SET @path = N'system_health*.xel'; "
                                + "SELECT 1 FROM sys.fn_xe_file_target_read_file(@path, NULL, NULL, NULL) f WHERE f.object_name = N'wait_info'";
            var reads = ReadsOf("x", body, out _)!;
            Assert.Contains(reads, r => r.Source == "system_health*.xel" && r.Event == "wait_info");
            Assert.Contains(Census(new[] { new AlertBody("x", body, "") }, MeasuredSources), x => x.Contains("'wait_info' from 'system_health*.xel', a pair nobody has measured", StringComparison.Ordinal));
        }

        [Fact]
        public void Control_the_base_out_of_memory_event_is_measured_not_recorded()
        {
            var v = Census(new[] { new AlertBody("pevents.memory_oom",
                "SELECT COUNT(*) FROM sys.fn_xe_file_target_read_file(N'system_health*.xel', NULL, NULL, NULL) WHERE object_name = N'out_of_memory'", "") }, MeasuredSources);
            Assert.Contains(v, x => x.Contains("NOT RECORDED", StringComparison.Ordinal));
        }
    }
}
