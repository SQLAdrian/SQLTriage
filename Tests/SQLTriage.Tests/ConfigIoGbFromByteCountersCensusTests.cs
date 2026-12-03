/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant (lane daily-io-check-and-dashboard-count-times-8kb, 2026-11-22): every "bytes" or "GB" figure computed from
    /// sys.dm_io_virtual_file_stats is computed from the byte counters num_of_bytes_read and num_of_bytes_written, never from an
    /// operation count (num_of_reads, num_of_writes) times an assumed page size (8 or 8192). One IO is not one 8 KB page:
    /// read-ahead and log flushes move more or less than 8 KB. The counts stay legal as COUNTS (Total IO, IO %, latency).
    /// The same rule holds for sp_triage under <see cref="SpTriageIoBytesAndCpuUnitCensusTests"/>.
    /// STRUCTURE, not a tripwire: each SQL body is parsed with ScriptDom (TSql160Parser) and the rows walk its tree. The bodies
    /// are enumerated from parsed JSON: every panel of every dashboard in Config/dashboard-config.json
    /// (DashboardConfigMigrator.EnumerateDashboardPanels, so tabs[].panels count) with its query.sqlServer and
    /// query.sqlServerLegacy; every SqlQuery in Config/sql-checks*.json (globbed, so a new file is covered); every alert query in
    /// Config/alert-definitions.json (ShippedConfigBodyHistoryCensusTests.AllAlerts).
    /// NOT covered: SQL held in C# strings; scripts/*.sql (sp_triage has its own census, the rest is vendor); the corpus repo;
    /// a divide by 128 (pages to MB); a count held in a variable before it is multiplied; a CAST-wrapped literal (CAST(8 AS INT));
    /// a count carried out of a derived table under an alias and multiplied outside it (io.total_io*8.0, gate finding 1);
    /// a page size written as an expression (*(8*1024)).
    /// </summary>
    public class ConfigIoGbFromByteCountersCensusTests
    {
        private static readonly string[] CountColumns = { "num_of_reads", "num_of_writes" };

        private sealed record Body(string Where, string Sql);

        private static string ConfigDir() => Path.Combine(RawPassedScan.RepoRoot().FullName, "Config");

        private static IEnumerable<Body> Bodies()
        {
            var dashboardFile = Path.Combine(ConfigDir(), "dashboard-config.json");
            foreach (var (key, panel) in ShippedConfigBodyHistoryCensusTests.AllPanels(File.ReadAllText(dashboardFile)))
                if (panel["query"] is JsonObject query)
                    foreach (var field in new[] { "sqlServer", "sqlServerLegacy" })
                        if (query[field] is JsonValue v && v.TryGetValue<string>(out var sql) && !string.IsNullOrWhiteSpace(sql))
                            yield return new Body($"dashboard-config.json {key} ({field})", sql);

            var alertsFile = Path.Combine(ConfigDir(), "alert-definitions.json");
            foreach (var (id, alert) in ShippedConfigBodyHistoryCensusTests.AllAlerts(File.ReadAllText(alertsFile)))
                if (alert["query"] is JsonValue v && v.TryGetValue<string>(out var sql) && !string.IsNullOrWhiteSpace(sql))
                    yield return new Body($"alert-definitions.json {id}", sql);

            foreach (var file in Directory.GetFiles(ConfigDir(), "sql-checks*.json").OrderBy(f => f, StringComparer.Ordinal))
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonArray checks)
                    foreach (var node in checks)
                        if (node is JsonObject check && check["SqlQuery"] is JsonValue v && v.TryGetValue<string>(out var sql)
                            && !string.IsNullOrWhiteSpace(sql))
                            yield return new Body($"{Path.GetFileName(file)} {(string?)check["Name"] ?? "<no name>"}", sql);
        }

        private static bool MentionsCounts(string sql) =>
            CountColumns.Any(c => sql.Contains(c, StringComparison.OrdinalIgnoreCase));

        private static (Body Body, List<TSqlFragment> Nodes, int Errors) Parse(Body body)
        {
            var parser = new TSql160Parser(true);
            var tree = parser.Parse(new StringReader(body.Sql), out var errors);
            return (body, SpTriageIoBytesAndCpuUnitCensusTests.Subtree(tree), errors.Count);
        }

        /// <summary>Every body whose text names a count column, parsed. Text is only the pre-filter: the rows read the tree.</summary>
        private static List<(Body Body, List<TSqlFragment> Nodes, int Errors)> CountBodies() =>
            Bodies().Where(b => MentionsCounts(b.Sql)).Select(Parse).ToList();

        private static bool ReadsCounts(TSqlFragment f) =>
            CountColumns.Any(c => SpTriageIoBytesAndCpuUnitCensusTests.Holds(f, c));

        /// <summary>
        /// R1: no Multiply has an Integer or Numeric literal equal to 8 or 8192 (compared as numbers, so 8.0 and 8 are the same)
        /// as one operand and a reference to num_of_reads or num_of_writes in the other operand's subtree.
        /// </summary>
        [Fact]
        public void No_io_count_is_multiplied_by_a_page_size()
        {
            var offenders = new List<string>();
            foreach (var (body, nodes, _) in CountBodies())
                foreach (var b in nodes.OfType<BinaryExpression>().Where(b => b.BinaryExpressionType == BinaryExpressionType.Multiply))
                {
                    bool Page(ScalarExpression x) =>
                        SpTriageIoBytesAndCpuUnitCensusTests.IsNumber(x, 8m) || SpTriageIoBytesAndCpuUnitCensusTests.IsNumber(x, 8192m);
                    if ((Page(b.FirstExpression) && ReadsCounts(b.SecondExpression)) || (Page(b.SecondExpression) && ReadsCounts(b.FirstExpression)))
                    {
                        offenders.Add(body.Where);
                        break;
                    }
                }
            offenders.Should().BeEmpty("a GB or bytes figure must come from num_of_bytes_read + num_of_bytes_written; one IO is not "
                + $"one 8 KB page. {offenders.Count} body(ies): " + string.Join(" | ", offenders));
        }

        /// <summary>
        /// R1-found: R1 is not green on nothing. At least one body references the count columns in its parse tree, and every body
        /// whose text names them parsed with 0 errors (a body ScriptDom cannot parse is a body R1 cannot see).
        /// </summary>
        [Fact]
        public void The_walk_finds_the_count_bodies_and_parses_every_one()
        {
            var bodies = CountBodies();
            var unparsed = bodies.Where(x => x.Errors > 0).Select(x => $"{x.Body.Where} ({x.Errors} parse error(s))").ToList();
            unparsed.Should().BeEmpty("a body with parse errors can hide a count times 8 from R1: " + string.Join(" | ", unparsed));
            bodies.Count(x => x.Nodes.Any(ReadsCounts)).Should().BeGreaterThan(0,
                "the dashboards, alerts and checks read num_of_reads/num_of_writes as counts; finding none means the walk is blind");
        }

        /// <summary>
        /// R2: the two Database Health panels that show Daily IO GB (livedbhealth/dbh.io_latency and
        /// livedbhealth/dbh.cpu_io_memory) each hold a Divide whose right operand is the literal 1073741824.0 and whose left
        /// subtree reads BOTH num_of_bytes_read and num_of_bytes_written.
        /// </summary>
        [Theory]
        [InlineData("livedbhealth/dbh.io_latency")]
        [InlineData("livedbhealth/dbh.cpu_io_memory")]
        public void The_daily_io_gb_panels_divide_the_byte_counters(string key)
        {
            var bodies = Bodies().Where(b => b.Where.StartsWith($"dashboard-config.json {key} (", StringComparison.Ordinal)).ToList();
            bodies.Should().NotBeEmpty($"panel {key} ships a Daily IO GB column; not finding it means it moved or the walk is blind");
            foreach (var (body, nodes, errors) in bodies.Select(Parse))
            {
                errors.Should().Be(0, $"{body.Where} must parse for R2 to read it");
                nodes.OfType<BinaryExpression>().Count(b => b.BinaryExpressionType == BinaryExpressionType.Divide
                        && SpTriageIoBytesAndCpuUnitCensusTests.Unwrap(b.SecondExpression) is NumericLiteral
                        && SpTriageIoBytesAndCpuUnitCensusTests.IsNumber(b.SecondExpression, 1073741824m)
                        && SpTriageIoBytesAndCpuUnitCensusTests.Holds(b.FirstExpression, "num_of_bytes_read")
                        && SpTriageIoBytesAndCpuUnitCensusTests.Holds(b.FirstExpression, "num_of_bytes_written"))
                    .Should().BeGreaterOrEqualTo(1, $"{body.Where}: Daily IO GB divides the byte counters by 1073741824.0");
            }
        }
    }
}
