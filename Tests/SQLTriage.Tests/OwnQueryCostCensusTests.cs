/* In the name of God, the Merciful, the Compassionate */

// ── Every query the app runs on a monitored server has a measured cost budget (lane own-query-cost-tune-and-guard, 2026-10-14) ──
//
// INVARIANT I2. Every ENABLED alert the evaluator runs as a standard text query, and every ENABLED panel's query.sqlServer
// text, has an entry in Tests/SQLTriage.Tests/Fixtures/own-query-cost-budget.json, keyed by SITE, and a live run judges each
// measured entry against its budget. A new query without a budget is red; a budget without a query is red; a query that
// costs more than its budget is red.
//
// THE STRUCTURAL HALF (CI, no SQL) READS STRUCTURE. Alerts come from AlertQueryCensusSource (the loader the result-set
// census uses); an alert the evaluator routes to a built-in handler (AlertEvaluationService.IsRoutedToBuiltInHandler, the
// evaluator's own test) is LISTED as routed and carries no budget, because its query field is not what runs. Panels come
// from DashboardDefinition.AllPanels(), so a tab's panels are seen like flat ones; a panel is keyed by dashboard id + tab id
// + panel id, because one id can carry two bodies (repo.perf_counters on instance and repository,
// DashboardPanelIds.RuledSharedIds). A site whose text is not the text DashboardConfigService.GetQuery returns for its id
// never runs (it is SHADOWED by another copy of its id) and must carry notMeasurable saying so. The budget arithmetic is
// re-derived here from the measured numbers, so a budget cannot drift from the rule in the file header.
//
// CEILING EXCEPTIONS are PINNED in CeilingExceptions below: adding one is a reviewed code change, never a fixture edit.
//
// THE LIVE HALF is [LiveFact(SQLTRIAGE_COST_CENSUS_INSTANCE)], e.g. SQLTRIAGE_COST_CENSUS_INSTANCE=.\NEW2022 (the instance the
// budgets were measured on). Alerts run through AlertQueryBudget.ExecuteScalarAsync (the evaluator's executor, standard
// site, no retry) on a dedicated master connection; panels run through QueryExecutor.ExecuteQueryAsync itself with the ONE
// DashboardFilter the budget file's header states. Cost is read from sys.dm_exec_sessions on a separate monitor connection,
// summed over every session this test process holds other than the monitor. Each query runs once to warm and three times
// measured; the MEDIAN of the three is judged, never one run. A sample whose session vanished or whose counters went
// backwards is not a measurement and fails. SQLTRIAGE_COST_CENSUS_WRITE=<path> (with the instance) runs the measuring test,
// which writes the raw numbers the budget file is generated from (builder script gen_budget.py in the lane evidence).
//
// READ-ONLY on the server: every query is a shipped read; the harness itself only reads sys.dm_exec_sessions.

using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class OwnQueryCostCensusTests
    {
        internal const string InstanceVar = "SQLTRIAGE_COST_CENSUS_INSTANCE";
        internal const string WriteVar = "SQLTRIAGE_COST_CENSUS_WRITE";
        internal const string BudgetRelativePath = "Tests/SQLTriage.Tests/Fixtures/own-query-cost-budget.json";

        // The CEILINGS are the tune target, enforced on the MEASURED numbers (structural test). The FLOORS and multipliers are the
        // live regression headroom (orchestrator ruling 2026-10-15, fix round 1): elapsed on this box varies 2-3x across minutes
        // under parallel lane load, and one panel's reads vary with its data window, so time headroom is 4x with a 2 s floor and
        // reads headroom 3x with a 2,000 floor (fix round 2, hub ruling 2026-10-15: the gate proved a 20,000 floor let a 10x
        // regression pass on 193 of 238 queries; reads were stable to ~3% across runs). Reads are the stable signal; time
        // catches only gross regressions.
        private const int ReadsFloor = 2_000, ReadsCeiling = 100_000, MsFloor = 2_000, MsCeiling = 1_000;
        private const int ReadsMultiplier = 3, MsMultiplier = 4;
        private const int WaitforMarginMs = 1_000;

        /// <summary>
        /// THE PINNED EXCEPTION LIST. A query that cannot meet a ceiling carries "ceilingException" in the budget file, and its
        /// key, kind and queue item must be here, exactly. kind "waitfor": the query waits on purpose to sample a rate, so its
        /// maxMs is its WAITFOR delay plus 1,000 ms. kind "tuned-still-over": tuned and still over 1,000 ms (its one entry,
        /// pevents.memory_broker, was removed by lane bundle-xe-ring-buffer-panels on 2026-10-26: it now reads
        /// sys.dm_os_ring_buffers, 69 reads / 103 ms on NEW2022 per its own-query-cost-budget.json row; the kind stays for the next one). kind "untuned-queued": found over a ceiling
        /// on NEW2022 by this census and NOT tuned in this lane (stage 1 never measured NEW2022); its queue item owns the tune.
        /// Its four entries (qs.regressed_queries, dbh.cpu_io_memory, jobs.overview, instance.file_stats_throughput) were
        /// removed by lane bundle-new2022-panel-cost on 2026-10-29: each census median on NEW2022 (build window 32) is under
        /// both ceilings, per its own-query-cost-budget.json row; the kind stays for the next one.
        /// Every kind is judged by the same headroom rule as any other query; the exception only exempts it from the ceiling.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, (string Kind, string QueueItem)> CeilingExceptions =
            new Dictionary<string, (string, string)>(StringComparer.Ordinal)
            {
                ["alert:io_stall_time"] = ("waitfor", "queue/own-query-daily-volume-levers.md"),
                ["alert:disk_latency_read"] = ("waitfor", "queue/own-query-daily-volume-levers.md"),
                ["alert:disk_latency_write"] = ("waitfor", "queue/own-query-daily-volume-levers.md"),
                ["alert:page_life_expectancy"] = ("waitfor", "queue/own-query-daily-volume-levers.md"),
            };

        private readonly ITestOutputHelper _out;
        public OwnQueryCostCensusTests(ITestOutputHelper output) => _out = output;

        // ── Enumeration from structure ───────────────────────────────────────────────────────────────────────

        internal sealed record Site(string Key, string Id, string Sql, AlertDefinition? Alert, string? ShadowedBy);

        internal static DashboardConfigRoot LoadShippedDashboards()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.json");
            var config = JsonSerializer.Deserialize<DashboardConfigRoot>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            Assert.NotNull(config);
            return config!;
        }

        /// <summary>Every panel of <paramref name="d"/> through the shared walker, with the tab that holds it (by reference),
        /// or null for a flat panel.</summary>
        internal static IEnumerable<(string? Tab, PanelDefinition Panel)> PanelsWithTab(DashboardDefinition d)
        {
            foreach (var p in d.AllPanels())
            {
                if (p is null) continue;
                var tab = d.Tabs?.FirstOrDefault(t => t?.Panels != null && t.Panels.Any(x => ReferenceEquals(x, p)));
                yield return (tab?.Id, p);
            }
        }

        internal static (List<Site> Sites, List<string> Routed) Enumerate()
        {
            var sites = new List<Site>();
            var routed = new List<string>();
            foreach (var a in AlertQueryCensusSource.Shipped().Where(a => a.Enabled))
            {
                if (AlertEvaluationService.IsRoutedToBuiltInHandler(a)) { routed.Add($"alert:{a.Id} (queryMode {a.QueryMode})"); continue; }
                if (string.IsNullOrWhiteSpace(a.Query)) continue;
                sites.Add(new Site("alert:" + a.Id, a.Id, a.Query, a, null));
            }

            var config = LoadShippedDashboards();
            var service = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, LoadShippedDashboards());
            foreach (var d in config.Dashboards)
                foreach (var (tab, p) in PanelsWithTab(d))
                {
                    if (!p.Enabled || string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.Query?.SqlServer)) continue;
                    var runs = service.HasQuery(p.Id) ? service.GetQuery(p.Id, "SqlServer", 16) : null;
                    var shadowed = string.Equals(runs, p.Query!.SqlServer, StringComparison.Ordinal) ? null
                        : $"never runs: id {p.Id} resolves to another copy's text (DashboardConfigService.GetQuery; DashboardPanelIds.RuledSharedIds)";
                    sites.Add(new Site($"panel:{d.Id}/{tab ?? "-"}/{p.Id}", p.Id, p.Query.SqlServer!, null, shadowed));
                }
            return (sites, routed);
        }

        // ── The budget file ──────────────────────────────────────────────────────────────────────────────────

        internal static string BudgetPath() => Path.Combine(RawPassedScan.RepoRoot().FullName, BudgetRelativePath);

        internal static JsonObject Budgets() =>
            JsonNode.Parse(File.ReadAllText(BudgetPath()))!["budgets"]!.AsObject();

        /// <summary>The WAITFOR DELAY of <paramref name="sql"/>, in ms, from the syntax tree; null when it has none.</summary>
        internal static int? WaitforDelayMs(string sql)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            Assert.True(errors.Count == 0, "the WAITFOR reader could not parse the query: " + AlertQueryCensusSource.DescribeParseErrors(errors));
            var v = new WaitForVisitor();
            script!.Accept(v);
            if (v.Delays.Count == 0) return null;
            return v.Delays.Sum(d => (int)TimeSpan.Parse(d).TotalMilliseconds);
        }

        private sealed class WaitForVisitor : TSqlFragmentVisitor
        {
            public readonly List<string> Delays = new();
            public override void ExplicitVisit(WaitForStatement node)
            {
                if (node.WaitForOption == WaitForOption.Delay && node.Parameter is StringLiteral s) Delays.Add(s.Value);
                base.ExplicitVisit(node);
            }
        }

        internal static long ExpectedMaxReads(long measured) => Math.Max(ReadsMultiplier * measured, ReadsFloor);

        internal static long ExpectedMaxMs(long measured, string? exceptionKind, int? waitforMs) => exceptionKind switch
        {
            "waitfor" => (waitforMs ?? 0) + WaitforMarginMs,
            _ => Math.Max(MsMultiplier * measured, MsFloor),
        };

        [Fact]
        public void Every_enumerated_query_has_exactly_one_budget_and_every_budget_has_a_query()
        {
            var (sites, routed) = Enumerate();
            _out.WriteLine($"{sites.Count(s => s.Alert != null)} standard alert(s), {sites.Count(s => s.Alert == null)} panel site(s), "
                + $"{sites.Count(s => s.ShadowedBy != null)} shadowed; routed (no budget): {string.Join(", ", routed)}");
            Assert.True(sites.Count(s => s.Alert != null) > 0 && sites.Count(s => s.Alert == null) > 0 && routed.Count > 0,
                "HARNESS: an enumeration came back empty, so the 1:1 check below would mean nothing");
            Assert.True(sites.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count() == sites.Count,
                "two sites share a key: " + string.Join(", ", sites.GroupBy(s => s.Key).Where(g => g.Count() > 1).Select(g => g.Key)));

            var budgets = Budgets();
            var keys = sites.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            var missing = keys.Where(k => !budgets.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var orphan = budgets.Select(b => b.Key).Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.True(missing.Count == 0 && orphan.Count == 0,
                $"{BudgetRelativePath} is not 1:1 with the enumerated queries.\n  No budget ({missing.Count}): {string.Join(", ", missing)}\n"
                + $"  No query ({orphan.Count}): {string.Join(", ", orphan)}\nMeasure a new query on .\\NEW2022 (the live half's write mode) and add its budget.");
        }

        [Fact]
        public void Every_budget_follows_the_rule_and_every_exception_is_pinned()
        {
            var (sites, _) = Enumerate();
            var byKey = sites.ToDictionary(s => s.Key, StringComparer.Ordinal);
            var failures = new List<string>();
            var seenExceptions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, node) in Budgets())
            {
                var b = node!.AsObject();
                if (!byKey.TryGetValue(key, out var site)) continue; // reported by the 1:1 test
                var notMeasurable = (string?)b["notMeasurable"];
                if (site.ShadowedBy != null && notMeasurable == null)
                    failures.Add($"{key}: this site never runs ({site.ShadowedBy}) and must carry notMeasurable");
                if (notMeasurable != null)
                {
                    if (string.IsNullOrWhiteSpace(notMeasurable)) failures.Add($"{key}: notMeasurable carries no reason");
                    if (b["ceilingException"] != null) failures.Add($"{key}: notMeasurable and ceilingException together");
                    continue;
                }
                foreach (var f in new[] { "maxReads", "maxMs", "measuredOn", "measuredReads", "measuredMs" })
                    if (b[f] == null) failures.Add($"{key}: no {f}");
                if (b["maxReads"] == null || b["maxMs"] == null || b["measuredReads"] == null || b["measuredMs"] == null) continue;

                string? kind = null;
                if (b["ceilingException"] is JsonObject ex)
                {
                    seenExceptions.Add(key);
                    kind = (string?)ex["kind"];
                    if (!CeilingExceptions.TryGetValue(key, out var pinned))
                        failures.Add($"{key}: carries a ceilingException that is not in the pinned list (OwnQueryCostCensusTests.CeilingExceptions)");
                    else if (pinned.Kind != kind || pinned.QueueItem != (string?)ex["queueItem"])
                        failures.Add($"{key}: ceilingException {kind} / {(string?)ex["queueItem"]} differs from the pinned {pinned.Kind} / {pinned.QueueItem}");
                    if (string.IsNullOrWhiteSpace((string?)ex["reason"])) failures.Add($"{key}: ceilingException carries no reason");
                }
                var wait = site.Alert != null ? WaitforDelayMs(site.Sql) : null;
                if (kind == "waitfor" && wait == null) failures.Add($"{key}: kind waitfor, but its query has no WAITFOR DELAY");

                var measuredReads = (long)b["measuredReads"]!; var measuredMs = (long)b["measuredMs"]!;
                var wantReads = ExpectedMaxReads(measuredReads);
                var wantMs = ExpectedMaxMs(measuredMs, kind, wait);
                if ((long)b["maxReads"]! != wantReads) failures.Add($"{key}: maxReads {(long)b["maxReads"]!}, the rule gives {wantReads} from measuredReads {measuredReads}");
                if ((long)b["maxMs"]! != wantMs) failures.Add($"{key}: maxMs {(long)b["maxMs"]!}, the rule gives {wantMs} from measuredMs {measuredMs}");
                if (kind == null && (measuredReads > ReadsCeiling || measuredMs > MsCeiling))
                    failures.Add($"{key}: measured {measuredReads} reads / {measuredMs} ms is over a ceiling ({ReadsCeiling} / {MsCeiling} ms) with no pinned exception");
            }
            foreach (var pinned in CeilingExceptions.Keys.Where(k => !seenExceptions.Contains(k)))
                failures.Add($"{pinned}: pinned as a ceiling exception, but its budget entry carries none");
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        // ── The live half ────────────────────────────────────────────────────────────────────────────────────

        internal sealed record Sample(long Reads, long CpuMs, long ElapsedMs);

        private sealed class Harness : IAsyncDisposable
        {
            public SqlConnection Monitor = null!, AlertConn = null!;
            public QueryExecutor Executor = null!;
            public DashboardFilter Filter = null!;
            public string Dir = null!;
            private int _monitorSpid, _alertSpid;

            public static async Task<Harness> OpenAsync(string instance)
            {
                var h = new Harness();
                string Cs(bool pooling) => new SqlConnectionStringBuilder
                {
                    DataSource = instance, InitialCatalog = "master", IntegratedSecurity = true, TrustServerCertificate = true,
                    Pooling = pooling, ConnectTimeout = 10, ApplicationName = "SQLTriage-cost-census",
                }.ConnectionString;
                h.Monitor = new SqlConnection(Cs(false)); await h.Monitor.OpenAsync();
                h.AlertConn = new SqlConnection(Cs(false)); await h.AlertConn.OpenAsync();
                await using (var a = new SqlCommand("SELECT @@SPID", h.AlertConn)) h._alertSpid = Convert.ToInt32(await a.ExecuteScalarAsync());
                await using (var c = new SqlCommand("SELECT @@SPID, @@SERVERNAME", h.Monitor))
                await using (var r = await c.ExecuteReaderAsync())
                {
                    await r.ReadAsync();
                    h._monitorSpid = Convert.ToInt32(r.GetValue(0));
                    // THE ONE FILTER (stated in the budget file header): the last hour, this server's own name, 1-minute aggregation.
                    h.Filter = new DashboardFilter
                    {
                        TimeFrom = DateTime.Now.AddHours(-1), TimeTo = DateTime.Now,
                        Instances = new[] { r.GetString(1) }, AggregationMinutes = 1,
                    };
                }

                h.Dir = Path.Combine(Path.GetTempPath(), "cost-census-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(h.Dir);
                var configService = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance, LoadShippedDashboards());
                var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
                    connectionsFilePath: Path.Combine(h.Dir, "server-connections.json"));
                Assert.True(manager.AddConnection(new ServerConnection
                {
                    ServerNames = instance, UseWindowsAuthentication = true, TrustServerCertificate = true, IsEnabled = true, HasSqlWatch = true,
                }).Succeeded);
                var factory = new SqlServerConnectionFactory(manager,
                    new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance), fallbackConnectionString: null);
                var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
                h.Executor = new QueryExecutor(factory, configService, configuration, manager, new ResilienceService());
                return h;
            }

            /// <summary>Counters of every session this process holds, other than the monitor, read in their own batch.</summary>
            private async Task<Dictionary<int, (long Reads, long Cpu, long Elapsed, DateTime LastRequest)>> CountersAsync()
            {
                var map = new Dictionary<int, (long, long, long, DateTime)>();
                await using var c = new SqlCommand(
                    "SELECT session_id, logical_reads, cpu_time, total_elapsed_time, last_request_start_time FROM sys.dm_exec_sessions "
                    + "WHERE host_process_id = @pid AND session_id <> @me AND is_user_process = 1", Monitor);
                c.Parameters.AddWithValue("@pid", Environment.ProcessId);
                c.Parameters.AddWithValue("@me", _monitorSpid);
                await using var r = await c.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    map[Convert.ToInt32(r.GetValue(0))] = (Convert.ToInt64(r.GetValue(1)), Convert.ToInt64(r.GetValue(2)), Convert.ToInt64(r.GetValue(3)), r.GetDateTime(4));
                return map;
            }

            /// <summary>
            /// The cost of <paramref name="run"/>. Two kinds of session, two rules. The dedicated alert connection is not pooled,
            /// so its counters are cumulative: cost = after - before, and a counter that goes backwards is not a measurement.
            /// The executor's connections ARE pooled, and SqlClient resets a pooled session (sp_reset_connection) on every
            /// reuse, which zeroes these counters: PROVED on .\NEW2022 2026-10-14, where the first measuring run saw them go
            /// backwards on 205 of 274 sites. So for any other session whose last_request_start_time moved during the run,
            /// cost = its counters after the run (everything since the reset at the start of its use); a session that is new
            /// counts whole; one that ran no request counts nothing. A session that closed during the run loses its cost and
            /// fails the sample. RESIDUAL: if the executor reused ONE pooled session twice inside one run, the first use is lost
            /// to the second reset (we believe QueryExecutor opens one connection per ExecuteQueryAsync; UNTESTED).
            /// </summary>
            public async Task<Sample> MeasureAsync(Func<Task> run)
            {
                var before = await CountersAsync();
                await run();
                var after = await CountersAsync();
                long reads = 0, cpu = 0, elapsed = 0;
                foreach (var spid in before.Keys)
                    if (!after.ContainsKey(spid))
                        throw new InvalidOperationException($"session {spid} closed during the run, so its cost is lost: not a measurement");
                foreach (var (spid, a) in after)
                {
                    if (spid == _alertSpid)
                    {
                        var b = before[spid];
                        if (a.Reads < b.Reads || a.Cpu < b.Cpu || a.Elapsed < b.Elapsed)
                            throw new InvalidOperationException($"the unpooled alert session {spid}'s counters went backwards: not a measurement");
                        reads += a.Reads - b.Reads; cpu += a.Cpu - b.Cpu; elapsed += a.Elapsed - b.Elapsed;
                    }
                    else if (!before.TryGetValue(spid, out var pb) || pb.LastRequest != a.LastRequest)
                    {
                        reads += a.Reads; cpu += a.Cpu; elapsed += a.Elapsed;
                    }
                }
                return new Sample(reads, cpu, elapsed);
            }

            public async ValueTask DisposeAsync()
            {
                await Monitor.DisposeAsync();
                await AlertConn.DisposeAsync();
                try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
            }
        }

        private static Func<Task> RunOf(Harness h, Site s) => s.Alert != null
            ? async () => await AlertQueryBudget.ExecuteScalarAsync(h.AlertConn, s.Sql, AlertQuerySite.Standard, retry: null, CancellationToken.None)
            : async () => { using var dt = await h.Executor.ExecuteQueryAsync(s.Id, h.Filter); };

        /// <summary>One warm-up, then three measured runs; the median of each counter. Throws what the query throws.</summary>
        private static async Task<(Sample Median, List<Sample> Runs)> MeasureSiteAsync(Harness h, Site s)
        {
            var run = RunOf(h, s);
            await run();
            var runs = new List<Sample>();
            for (var i = 0; i < 3; i++) runs.Add(await h.MeasureAsync(run));
            long Med(Func<Sample, long> f) => runs.Select(f).OrderBy(x => x).ElementAt(1);
            return (new Sample(Med(x => x.Reads), Med(x => x.CpuMs), Med(x => x.ElapsedMs)), runs);
        }

        [LiveFact(InstanceVar)]
        public async Task Every_measured_query_runs_within_its_budget()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var (sites, _) = Enumerate();
            var budgets = Budgets();
            await using var h = await Harness.OpenAsync(instance);
            _out.WriteLine($"instance {instance}; filter {h.Filter.TimeFrom:s}..{h.Filter.TimeTo:s} instances={string.Join(",", h.Filter.Instances)} aggMin={h.Filter.AggregationMinutes}");
            _out.WriteLine("key | median reads / max | median ms / max | cpu ms | verdict");

            var failures = new List<string>();
            var measured = 0;
            foreach (var s in sites)
            {
                var b = budgets[s.Key]?.AsObject();
                if (b == null) { failures.Add($"{s.Key}: no budget (see the structural test)"); continue; }
                if (b["notMeasurable"] != null) { _out.WriteLine($"{s.Key} | not measurable: {(string?)b["notMeasurable"]}"); continue; }
                try
                {
                    var (med, _) = await MeasureSiteAsync(h, s);
                    measured++;
                    var maxReads = (long)b["maxReads"]!; var maxMs = (long)b["maxMs"]!;
                    var over = med.Reads > maxReads || med.ElapsedMs > maxMs;
                    _out.WriteLine($"{s.Key} | {med.Reads} / {maxReads} | {med.ElapsedMs} / {maxMs} | {med.CpuMs} | {(over ? "OVER" : "ok")}");
                    if (over) failures.Add($"{s.Key}: median {med.Reads} reads / {med.ElapsedMs} ms against a budget of {maxReads} / {maxMs} ms");
                }
                catch (Exception ex)
                {
                    _out.WriteLine($"{s.Key} | ERROR {ex.GetType().Name}: {ex.Message}");
                    failures.Add($"{s.Key}: could not be measured ({ex.GetType().Name}: {ex.Message})");
                }
            }
            Assert.True(measured > 0, "HARNESS: no query was measured, so no budget was judged");
            Assert.True(failures.Count == 0, $"{failures.Count} of {sites.Count} site(s) failed:\n" + string.Join("\n", failures));
        }

        [LiveFact(InstanceVar, WriteVar)]
        public async Task Measure_every_enumerated_query_and_write_the_numbers()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var path = LiveFactAttribute.RequireArmed(WriteVar);
            var (sites, routed) = Enumerate();
            await using var h = await Harness.OpenAsync(instance);
            var root = new JsonObject
            {
                ["instance"] = instance,
                ["measuredAt"] = DateTime.Now.ToString("s"),
                ["filter"] = $"TimeFrom = now - 1 h, TimeTo = now (local), Instances = [{string.Join(",", h.Filter.Instances)}], AggregationMinutes = {h.Filter.AggregationMinutes}",
                ["routed"] = new JsonArray(routed.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            };
            var results = new JsonObject();
            foreach (var s in sites)
            {
                var o = new JsonObject();
                if (s.ShadowedBy != null) o["shadowed"] = s.ShadowedBy;
                else
                {
                    try
                    {
                        var (med, runs) = await MeasureSiteAsync(h, s);
                        o["medianReads"] = med.Reads; o["medianMs"] = med.ElapsedMs; o["medianCpuMs"] = med.CpuMs;
                        o["runs"] = new JsonArray(runs.Select(r => (JsonNode)new JsonObject { ["reads"] = r.Reads, ["ms"] = r.ElapsedMs, ["cpu"] = r.CpuMs }).ToArray());
                        if (s.Alert != null && WaitforDelayMs(s.Sql) is int w) o["waitforMs"] = w;
                    }
                    catch (Exception ex)
                    {
                        o["error"] = $"{ex.GetType().Name}: {ex.Message}";
                    }
                }
                results[s.Key] = o;
                _out.WriteLine($"{s.Key}: {o.ToJsonString()}");
            }
            root["results"] = results;
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Assert.True(results.Count > 0, "HARNESS: nothing was enumerated");
        }
    }
}
