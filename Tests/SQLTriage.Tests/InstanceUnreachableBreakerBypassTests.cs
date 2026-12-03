/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane instance-unreachable-starved-by-breaker (2026-10-14). THE INVARIANT: every path by which an instance becomes
/// unreachable raises <c>instance_unreachable</c> (and <c>machine_unreachable</c>) within its own cycle, INCLUDING a
/// server whose circuit breaker is already open; and the breaker keeps protecting a dead server from every OTHER alert.
///
/// <para><b>What was wrong (PROVED on the 4564 tip copy, lane evidence <c>builder/tip-run1-service.log</c>).</b> The
/// breaker gate in <c>AlertEvaluationService.EvaluateAllAsync</c> skipped every alert for a server in back-off. On a
/// steadily dead server the four standard alerts that run first (catalogue order, four slots) fail inside the first
/// cycle and open the breaker before <c>instance_unreachable</c> (32nd of 74 enabled) or <c>machine_unreachable</c>
/// (74th) reads it, so a dead server never raised either. The fix is ONE predicate,
/// <c>AlertEvaluationService.MeasuresReachability</c>, asked by that one gate.</para>
///
/// <para><b>What these tests read.</b> The census reads the SHIPPED <c>alert-definitions.json</c> beside the test
/// assembly by JSON structure (JsonDocument), never by characters; the expected population is computed from
/// <c>AlertQueryBudget.SiteForQueryMode</c>, independently of the predicate under test. "Attempted" is measured by a
/// recording <see cref="IQueryOrchestrator"/> (each QueryId), not inferred. Category is NOT a criterion: most
/// <c>availability</c> alerts are standard-mode.</para>
/// </summary>
public sealed class InstanceUnreachableBreakerBypassTests
{
    private const string DeadPort = "127.0.0.1,1";              // nothing listens: refused (1225) or a timeout, never TDS
    private const string Unresolvable = "nosuchhost.invalid";   // RFC 6761: never resolves
    private const string New2022 = @"lpc:MSI\NEW2022";          // shared memory, Windows auth, SELECT 1 only

    private readonly ITestOutputHelper _out;
    public InstanceUnreachableBreakerBypassTests(ITestOutputHelper output) => _out = output;

    // ── seams ────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Runs the work inline (as U3InlineOrchestrator does) and records every QueryId, and whether the breaker
    /// said "attempt" for that server at the moment the request was enqueued.</summary>
    private sealed class RecordingOrchestrator : IQueryOrchestrator
    {
        private readonly ServerCircuitBreakerService? _breaker;
        internal readonly ConcurrentQueue<(string QueryId, bool BreakerSaidAttempt)> Requests = new();
        internal RecordingOrchestrator(ServerCircuitBreakerService? breaker) => _breaker = breaker;

        public async Task<QueryResult> EnqueueAsync(QueryRequest request, QueryPriority priority, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue((request.QueryId, _breaker?.ShouldAttempt(Parse(request.QueryId).Server) ?? true));
            try { await request.Work(cancellationToken); return new QueryResult { QueryId = request.QueryId, Success = true }; }
            catch (Exception ex) { return new QueryResult { QueryId = request.QueryId, Success = false, Exception = ex }; }
        }
        public Task<OrchestratorHealth> GetHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorHealth());
        public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorMetrics());
        public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
        public void Start() { }
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        /// <summary>(alert id, server) of a QueryId: <c>alert:{id}:{server}</c> or <c>alert:special:{id}:{server}</c>.
        /// An alert id holds no ':'; a server name may (<c>lpc:</c>), so the server is everything after the id.</summary>
        internal static (string AlertId, string Server) Parse(string queryId)
        {
            var p = queryId.Split(':', 3);
            if (p[1] != "special") return (p[1], p[2]);
            var q = p[2].Split(':', 2);
            return (q[0], q[1]);
        }

        /// <summary>(alert id, server) of every evaluation attempted.</summary>
        internal HashSet<(string AlertId, string Server)> Attempted() => Requests.Select(r => Parse(r.QueryId)).ToHashSet();
    }

    /// <summary>A half-open endpoint (fix round 1, gate finding F1): a listener on 127.0.0.1, an ephemeral port, started
    /// and never accepted. TCP completes in the kernel backlog and TDS never answers, so SqlClient's OPEN fails with a
    /// connect timeout (SqlException -2), the one unreachable path 127.0.0.1,1 and *.invalid never produce. Dispose it.</summary>
    private sealed class HalfOpenEndpoint : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        internal string Server { get; }
        internal HalfOpenEndpoint()
        {
            _listener.Start(100);
            Server = "127.0.0.1," + ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        }
        public void Dispose() => _listener.Stop();
    }

    private static ServerCircuitBreakerService NewBreaker() => new(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);

    /// <summary>Opens the breaker for <paramref name="server"/> the way three failed evaluations would.</summary>
    private static void OpenBreaker(ServerCircuitBreakerService breaker, string server, Func<Exception> cause)
    {
        for (var i = 0; i < 3; i++) breaker.RecordFailure(server, cause());
    }

    /// <summary>The breaker's consecutive-failure count for a server, read from its state (no public getter).</summary>
    private static int FailureCount(ServerCircuitBreakerService breaker, string server)
    {
        var states = (IDictionary)typeof(ServerCircuitBreakerService)
            .GetField("_states", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(breaker)!;
        var state = states[server];
        Assert.NotNull(state);
        return (int)state!.GetType().GetProperty("ConsecutiveFailures")!.GetValue(state)!;
    }

    /// <summary>The SHIPPED catalogue, deserialised the way the app saves one (order preserved).</summary>
    private static AlertDefinitionsFile ShippedCatalogue()
        => JsonSerializer.Deserialize<AlertDefinitionsFile>(File.ReadAllText(ShippedConfig.Path("alert-definitions.json")),
                                                             AlertDefinitionService.JsonOptions)!;

    /// <summary>A connection store in the harness folder, one enabled connection per server name.</summary>
    private static ServerConnectionManager Connections(U3EngineHarness h, int connectTimeout, params string[] servers)
    {
        var list = servers.Select(s => new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = s, UseWindowsAuthentication = true, ConnectionTimeout = connectTimeout,
            IsEnabled = true, TrustServerCertificate = true, TrustServerCertificateReason = "test: local instance",
            TrustServerCertificateGrantedUtc = DateTime.UtcNow,
        }).ToList();
        var path = Path.Combine(h.Dir, Guid.NewGuid().ToString("N") + "-server-connections.json");
        File.WriteAllText(path, JsonSerializer.Serialize(list));
        return new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path);
    }

    /// <summary>The independent oracle: an alert whose mode the budget table runs at the Connectivity site.</summary>
    private static bool AtConnectivitySite(string? queryMode)
        => ReferenceEquals(AlertQueryBudget.SiteForQueryMode(queryMode), AlertQuerySite.Connectivity);

    private static bool IsActive(AlertEvaluationService engine, string alertId, string server)
        => engine.ActiveAlerts.Any(s => s.AlertId == alertId && string.Equals(s.ServerName, server, StringComparison.OrdinalIgnoreCase)
                                        && s.Status == AlertStatus.Active);

    // ── 1. THE GUARD: one cycle over the shipped catalogue with the breaker ALREADY open ─────────────────────────

    public static IEnumerable<object[]> BreakerCauses() => new[]
    {
        new object[] { "non-SQL failure" },
        new object[] { "login failure 18456" },   // ServerAnswerClassifier: a login failure at OPEN is still a breaker failure
    };

    [Theory]
    [MemberData(nameof(BreakerCauses))]
    public async Task With_the_breaker_already_open_a_dead_server_raises_every_reachability_alert_in_one_cycle_and_nothing_else_runs(string causeName)
    {
        Func<Exception> cause = causeName == "non-SQL failure"
            ? () => new InvalidOperationException("test: server did not answer")
            : () => ServerAnswerClassifierTests.MakeSqlException((18456, 14));
        var shipped = ShippedCatalogue();
        var enabled = shipped.Alerts.Where(a => a.Enabled).ToList();
        var reachability = enabled.Where(a => AtConnectivitySite(a.QueryMode)).Select(a => a.Id).ToList();
        _out.WriteLine($"shipped: {shipped.Alerts.Count} alerts, {enabled.Count} enabled; Connectivity-site (enabled): [{string.Join(", ", reachability)}]");
        Assert.Contains("instance_unreachable", reachability);

        using var h = new U3EngineHarness(shipped.GlobalDefaults, U3EngineHarness.NoChannels(), alerts: shipped.Alerts.ToArray());
        h.Engine.Stop();
        var breaker = NewBreaker();
        using var halfOpen = new HalfOpenEndpoint();
        var servers = new[] { DeadPort, Unresolvable, halfOpen.Server };
        foreach (var s in servers) OpenBreaker(breaker, s, cause);
        foreach (var s in servers)
            Assert.False(breaker.ShouldAttempt(s), $"CONTROL FAILED: three '{causeName}' failures did not open the breaker for {s}.");

        var rec = new RecordingOrchestrator(breaker);
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var engine = h.NewEngineOverThisStore(Connections(h, 2, servers), log, breaker: breaker, orchestrator: rec);
        engine.StandardQueryOverrideForTests = (_, _) => throw ServerAnswerClassifierTests.MakeSqlException((0, 20));

        await engine.EvaluateAllAsync();
        await engine.LastFiringDispatch;

        var attempted = rec.Attempted();
        var expected = servers.SelectMany(s => reachability.Select(id => (id, s))).ToHashSet();
        _out.WriteLine("attempted: " + string.Join(", ", attempted.OrderBy(x => x.Item1).ThenBy(x => x.Item2)));

        var missing = expected.Except(attempted).ToList();
        Assert.True(missing.Count == 0,
            "The breaker starved a reachability alert: with the breaker open these were NOT attempted: "
            + string.Join(", ", missing) + ". CHECK: the breaker gate in EvaluateAllAsync asks AlertEvaluationService.MeasuresReachability.");
        var extra = attempted.Except(expected).ToList();
        Assert.True(extra.Count == 0,
            "The breaker stopped protecting a dead server: with the breaker open these alerts were attempted: "
            + string.Join(", ", extra) + ". Only an alert whose mode maps to AlertQuerySite.Connectivity may bypass it.");

        foreach (var s in servers)
            foreach (var id in reachability)
                Assert.True(IsActive(engine, id, s), $"{id} is not Active for {s} after one cycle with the breaker open.");

        // I3: the connectivity check must not record a FAILURE (INVARIANT B, lane bundle-circuit-breaker-truth: it records a
        // success only on a COMPLETED SELECT 1, and against these dead servers nothing completes, row C4).
        foreach (var s in servers)
        {
            Assert.False(breaker.ShouldAttempt(s), $"The cycle closed the breaker for {s}: the connectivity check must not record a FAILURE, and no SELECT 1 completed against a dead server.");
            Assert.Equal(3, FailureCount(breaker, s));
        }
    }

    // ── 2. The race inside the FIRST cycle: breaker closed at the start, shipped order, four slots ──────────────

    [Fact]
    public async Task A_dead_server_raises_instance_unreachable_in_the_first_cycle_even_though_earlier_alerts_open_the_breaker()
    {
        var shipped = ShippedCatalogue();
        using var h = new U3EngineHarness(shipped.GlobalDefaults, U3EngineHarness.NoChannels(), alerts: shipped.Alerts.ToArray());
        h.Engine.Stop();
        using var halfOpen = new HalfOpenEndpoint();
        var servers = new[] { DeadPort, halfOpen.Server };
        var breaker = NewBreaker();
        foreach (var s in servers)
            Assert.True(breaker.ShouldAttempt(s), $"CONTROL FAILED: the breaker is not closed at the start for {s}.");

        var rec = new RecordingOrchestrator(breaker);
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var engine = h.NewEngineOverThisStore(Connections(h, 2, servers), log, breaker: breaker, orchestrator: rec);
        // Standard alerts fail as a dead server fails them: a severity-20 error, which the classifier counts as a
        // breaker failure (AlertStampKeyPerServerTests' control), so the first three open the breaker mid-cycle.
        engine.StandardQueryOverrideForTests = (_, _) => throw ServerAnswerClassifierTests.MakeSqlException((0, 20));

        await engine.EvaluateAllAsync();
        await engine.LastFiringDispatch;

        foreach (var s in servers)
        {
            Assert.False(breaker.ShouldAttempt(s),
                $"CONTROL FAILED: the cycle did not open the breaker for {s}, so this test did not reproduce the race.");
            var iu = rec.Requests.Where(r => r.QueryId == $"alert:special:instance_unreachable:{s}").ToList();
            _out.WriteLine($"{s}: requests: {rec.Requests.Count}; instance_unreachable requests: {iu.Count}; breaker said attempt at that moment: "
                           + string.Join(",", iu.Select(r => r.BreakerSaidAttempt)));
            Assert.True(iu.Count == 1,
                $"instance_unreachable was never attempted for {s} in the first cycle: the standard alerts ahead of it opened the "
                + "breaker and the gate skipped it. CHECK: AlertEvaluationService.MeasuresReachability at the breaker gate.");
            // F5: it ran PAST a closed gate - the breaker said no at the moment it was enqueued.
            Assert.False(iu[0].BreakerSaidAttempt,
                $"CONTROL FAILED: the breaker still said 'attempt' for {s} when instance_unreachable ran, so this run did not "
                + "prove the bypass; the race was not reproduced.");
            foreach (var id in new[] { "instance_unreachable", "machine_unreachable" })
                Assert.True(IsActive(engine, id, s), $"{id} is not Active for {s} after the first cycle.");
        }
    }

    // ── 3. Census over the shipped modes (structure: JsonDocument), and each such mode measures a dead server ───────

    [Fact]
    public async Task The_predicate_admits_exactly_the_shipped_alerts_whose_mode_runs_at_the_Connectivity_site()
    {
        // Reads the shipped file's JSON tree: each alert's "id", "queryMode" (absent = standard) and nothing else.
        using var doc = JsonDocument.Parse(File.ReadAllText(ShippedConfig.Path("alert-definitions.json")));
        var rows = doc.RootElement.GetProperty("alerts").EnumerateArray().Select(e => (
            Id: e.GetProperty("id").GetString()!,
            Mode: e.TryGetProperty("queryMode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null)).ToList();
        Assert.NotEmpty(rows);

        var admitted = rows.Where(r => AlertEvaluationService.MeasuresReachability(new AlertDefinition { Id = r.Id, QueryMode = r.Mode }))
                           .Select(r => r.Id).ToList();
        var oracle = rows.Where(r => AtConnectivitySite(r.Mode)).Select(r => r.Id).ToList();
        _out.WriteLine($"{rows.Count} shipped alerts; admitted by MeasuresReachability: [{string.Join(", ", admitted)}]; "
                       + $"Connectivity site: [{string.Join(", ", oracle)}]");
        Assert.Equal(oracle.OrderBy(x => x), admitted.OrderBy(x => x));
        Assert.Contains("instance_unreachable", admitted);

        // Each shipped mode at that site, as a synthetic alert, measures a dead endpoint as 1 (unreachable) and fires.
        var modes = rows.Where(r => AtConnectivitySite(r.Mode)).Select(r => r.Mode!).Distinct().ToList();
        foreach (var mode in modes)
        {
            var alert = new AlertDefinition
            {
                Id = "iubb_" + mode, Name = "IUBB " + mode, Enabled = true, QueryMode = mode, Operator = "greater_than",
                Thresholds = new AlertThresholds { Warning = 0 }, Severity = "Critical",
            };
            using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: new[] { alert });
            await h.Engine.EvaluateSpecialAlertAsync(alert, new ServerConnection
            {
                Id = Guid.NewGuid().ToString(), ServerNames = DeadPort, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
            }, DeadPort, new AlertGlobalDefaults());
            var state = h.Engine.ActiveAlerts.SingleOrDefault(s => s.AlertId == alert.Id);
            Assert.True(state != null && state.LastValue == 1, $"mode {mode}: a dead endpoint did not read 1 (unreachable) and fire.");
        }
    }

    // ── 4. Recovery while the breaker is still open (needs a server that answers TDS) ──────────────────────────────

    [New2022ReachableFact]
    public async Task A_recovered_server_resolves_its_open_instance_unreachable_episode_while_the_breaker_is_still_open()
    {
        var shipped = ShippedCatalogue();
        var iu = shipped.Alerts.Where(a => a.Id is "instance_unreachable").ToArray();
        Assert.Single(iu);
        using var h = new U3EngineHarness(shipped.GlobalDefaults, U3EngineHarness.NoChannels(), alerts: iu);

        // Engine A records an open instance_unreachable episode for the server (a reading of 1 = unreachable).
        await h.CycleAsync(iu[0], 1, New2022);
        Assert.Contains(h.History.GetOpenEpisodes(), e => e.AlertId == "instance_unreachable");
        h.Engine.Stop();

        var breaker = NewBreaker();
        OpenBreaker(breaker, New2022, () => new InvalidOperationException("test: earlier outage"));
        var rec = new RecordingOrchestrator(breaker);
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(Connections(h, 5, New2022), log, breaker: breaker, orchestrator: rec);
        var due = (ConcurrentDictionary<string, DateTime>)typeof(AlertEvaluationService)
            .GetField("_lastDueCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b)!;

        var cycles = 0;
        while (cycles < 3)
        {
            due.Clear();   // the next cycle is due now: one cycle per loop, as the 30 s tick would run them
            await b.EvaluateAllAsync();
            await b.LastFiringDispatch;
            cycles++;
            if (!h.History.GetOpenEpisodes().Any(e => e.AlertId == "instance_unreachable")) break;
        }
        _out.WriteLine($"cycles to resolve: {cycles}; requests: {string.Join(", ", rec.Requests.Select(r => r.QueryId))}");

        // Lane bundle-circuit-breaker-truth, M2 (row C2, ruling C10): this assertion FLIPPED on purpose. The failures above are
        // no-answers (not -2), so the connectivity check's completed SELECT 1 closes the breaker in that call
        // (ServerCircuitBreakerService.RecordReachabilityAnswer). Before the lane it stayed open for the whole back-off.
        Assert.True(breaker.ShouldAttempt(New2022),
            "The server answered SELECT 1 and the breaker is still open: every other alert waits out the back-off (M2). "
            + "CHECK: CheckConnectivityAsync calls _breaker.RecordReachabilityAnswer after a completed SELECT 1.");
        Assert.DoesNotContain(h.History.GetOpenEpisodes(), e => e.AlertId == "instance_unreachable");
        Assert.False(IsActive(b, "instance_unreachable", New2022), "instance_unreachable is still Active after the server answered.");
    }

    // ── 5. Recovery: the connectivity check's completed SELECT 1 closes the breaker (M2, lane bundle-circuit-breaker-truth) ──
    //
    // INVARIANT B, M2 (2026-11-14): when the connectivity check's SELECT 1 COMPLETES against a server whose alert/health
    // breaker is open (any tier: 60 s, 5 min, 30 min), the breaker closes in that same call, so every other alert for that
    // server is attempted no later than the next cycle. It still never records a FAILURE. One exception, ruling R6: a breaker
    // opened by command timeouts (-2, a busy server) keeps its back-off. Before the lane CheckConnectivityAsync fed the breaker
    // nothing, so after a server came back every standard alert waited out the back-off (up to 30 minutes at ten failures).
    //
    // Rows (the brief's shape table): C1, C2/C9, C3, C6, C7 need a server that answers SELECT 1, so they use MSI\NEW2022
    // (read-only, shared memory, Windows auth; New2022ReachableFact skips where it is absent). C4/C8 need none. C5 (a connection
    // accepted and SELECT 1 unanswered within the budget) is not built: no fixture produces it without load, and its handler
    // branch is unchanged. C8's producer is a login failure against a live server; the row is driven here with the same breaker
    // state against a dead endpoint, which reaches the same catch (the open fails), because this lane runs no login against
    // NEW2022. Every case uses only APIs the base already had, so these are the RED-on-base witnesses of M2 (with test 4).

    private static string NewAuditDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cbt-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static AlertDefinition ShippedByMode(string mode)
        => ShippedCatalogue().Alerts.First(a => a.Enabled && a.QueryMode == mode);

    private static ServerConnection Conn(string server) => new()
    {
        Id = Guid.NewGuid().ToString(), ServerNames = server, UseWindowsAuthentication = true, ConnectionTimeout = 5, IsEnabled = true,
        TrustServerCertificate = true, TrustServerCertificateReason = "test: local instance", TrustServerCertificateGrantedUtc = DateTime.UtcNow,
    };

    /// <summary>The breaker's consecutive-failure count, 0 when it holds no state for the server.</summary>
    private static int Failures(ServerCircuitBreakerService breaker, string server)
    {
        var states = (System.Collections.IDictionary)typeof(ServerCircuitBreakerService)
            .GetField("_states", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(breaker)!;
        if (!states.Contains(server)) return 0;
        var state = states[server]!;
        return (int)state.GetType().GetProperty("ConsecutiveFailures")!.GetValue(state)!;
    }

    private static Exception Cause(string kind) => kind switch
    {
        "no-answer (non-SQL)" => new InvalidOperationException("test: earlier outage"),
        "transport 11001/20" => ServerAnswerClassifierTests.MakeSqlException((11001, 20)),
        "dead port 258/20" => ServerAnswerClassifierTests.MakeSqlException((258, 20)),
        "CancelAfter OCE (ConnectionHealthService, hung login)" => new OperationCanceledException("test: CancelAfter(6 s) on a hung login"),
        "login 18456" => ServerAnswerClassifierTests.MakeSqlException((18456, 14)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Runs ONE connectivity evaluation (the special handler) of <paramref name="alert"/> against
    /// <paramref name="server"/> on an engine wired to <paramref name="breaker"/>; returns the value it measured (null when
    /// it raised no state).</summary>
    private static async Task<double?> ConnectivityOnceAsync(AlertDefinition alert, string server, ServerCircuitBreakerService breaker)
    {
        using var h = new U3EngineHarness(new AlertGlobalDefaults(), U3EngineHarness.NoChannels(), alerts: new[] { alert });
        h.Engine.Stop();
        using var engine = h.NewEngineOverThisStore(h.ConnectionsFor(server), new U3CapturingLogger<AlertEvaluationService>(), breaker: breaker);
        await engine.EvaluateSpecialAlertAsync(alert, Conn(server), server, new AlertGlobalDefaults());
        return engine.ActiveAlerts.SingleOrDefault(s => s.AlertId == alert.Id)?.LastValue;
    }

    private static int AuditCount(AuditLogService audit, AuditEventType type)
    {
        audit.Flush();
        return audit.ReadEntries(DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5), filterType: type).Entries.Count;
    }

    // ── C1: the 30-minute tier closes on the SELECT 1, and the next cycle attempts a standard alert ──────────────

    [New2022ReachableFact]
    public async Task C1_at_the_30_minute_tier_a_completed_SELECT_1_closes_the_breaker_and_the_next_cycle_attempts_a_standard_alert()
    {
        using var audit = new AuditLogService(NewAuditDir(), startFlushTimer: false);
        var breaker = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit);
        for (var i = 0; i < 10; i++) breaker.RecordFailure(New2022, Cause("no-answer (non-SQL)"));
        Assert.False(breaker.ShouldAttempt(New2022), "CONTROL FAILED: ten no-answers did not open the breaker.");

        var shipped = ShippedCatalogue();
        var iu = shipped.Alerts.Single(a => a.Id == "instance_unreachable");
        var standard = shipped.Alerts.First(a => a.Enabled && !AlertEvaluationService.IsRoutedToBuiltInHandler(a));
        using var h = new U3EngineHarness(shipped.GlobalDefaults, U3EngineHarness.NoChannels(), alerts: new[] { standard, iu });
        h.Engine.Stop();
        var rec = new RecordingOrchestrator(breaker);
        using var engine = h.NewEngineOverThisStore(Connections(h, 5, New2022),
            new U3CapturingLogger<AlertEvaluationService>(), breaker: breaker, orchestrator: rec);
        engine.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(0);   // the standard alert answers; no SQL

        await engine.EvaluateSpecialAlertAsync(iu, Conn(New2022), New2022, shipped.GlobalDefaults);
        Assert.True(breaker.ShouldAttempt(New2022),
            "The server answered SELECT 1 and the breaker is still open at the 30-minute tier: every other alert waits out the "
            + "back-off (M2). CHECK: CheckConnectivityAsync calls _breaker.RecordReachabilityAnswer after a completed SELECT 1.");

        var due = (ConcurrentDictionary<string, DateTime>)typeof(AlertEvaluationService)
            .GetField("_lastDueCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
        due.Clear();
        await engine.EvaluateAllAsync();
        await engine.LastFiringDispatch;
        var attempted = rec.Attempted();
        _out.WriteLine($"standard alert {standard.Id}; next cycle attempted: {string.Join(", ", attempted)}");
        Assert.Contains((standard.Id, New2022), attempted);

        Assert.Equal(1, AuditCount(audit, AuditEventType.ServerCircuitClosed));
    }

    // ── C2 / C9: the 60 s and 5 min tiers, opened by every no-answer shape the producers send ─────────────────────

    [New2022ReachableFact]
    public async Task C2_C9_at_the_60_second_and_5_minute_tiers_a_completed_SELECT_1_closes_the_breaker_in_that_call()
    {
        var iu = ShippedByMode("connectivity_check");
        foreach (var failures in new[] { 3, 6 })
        foreach (var kind in new[] { "no-answer (non-SQL)", "transport 11001/20", "dead port 258/20", "CancelAfter OCE (ConnectionHealthService, hung login)" })
        {
            var breaker = NewBreaker();
            for (var i = 0; i < failures; i++) breaker.RecordFailure(New2022, Cause(kind));
            Assert.False(breaker.ShouldAttempt(New2022), $"CONTROL FAILED: {failures} x {kind} did not open the breaker.");

            var value = await ConnectivityOnceAsync(iu, New2022, breaker);
            _out.WriteLine($"{failures} x {kind}: measured {value?.ToString() ?? "no state"}; failures after {Failures(breaker, New2022)}");
            Assert.True(breaker.ShouldAttempt(New2022), $"{failures} x {kind}: the server answered SELECT 1 and the breaker stayed open (M2).");
            Assert.Equal(0, Failures(breaker, New2022));
        }
    }

    // ── C3: a closed breaker: nothing changes, nothing is said ────────────────────────────────────────────────────

    [New2022ReachableFact]
    public async Task C3_with_the_breaker_closed_a_completed_SELECT_1_changes_nothing_and_says_nothing()
    {
        using var audit = new AuditLogService(NewAuditDir(), startFlushTimer: false);
        var log = new U3CapturingLogger<ServerCircuitBreakerService>();
        var breaker = new ServerCircuitBreakerService(log, audit);

        await ConnectivityOnceAsync(ShippedByMode("connectivity_check"), New2022, breaker);

        Assert.True(breaker.ShouldAttempt(New2022));
        Assert.Equal(0, Failures(breaker, New2022));
        Assert.Equal(0, AuditCount(audit, AuditEventType.ServerCircuitClosed));
        Assert.Equal(0, AuditCount(audit, AuditEventType.ServerCircuitOpened));
        Assert.Empty(log.All());
    }

    // ── C4 / C8: the check fails (rent or open): value 1, the breaker is told nothing ─────────────────────────────

    [Theory]
    [InlineData("no-answer (non-SQL)")]
    [InlineData("login 18456")]
    public async Task C4_C8_when_the_check_fails_it_reads_1_and_feeds_the_breaker_nothing(string kind)
    {
        var breaker = NewBreaker();
        for (var i = 0; i < 3; i++) breaker.RecordFailure(DeadPort, Cause(kind));
        Assert.False(breaker.ShouldAttempt(DeadPort), "CONTROL FAILED: three failures did not open the breaker.");

        var value = await ConnectivityOnceAsync(ShippedByMode("connectivity_check"), DeadPort, breaker);

        Assert.Equal(1, value);
        Assert.False(breaker.ShouldAttempt(DeadPort), $"{kind}: a FAILED connectivity check closed the breaker; it must feed nothing.");
        Assert.Equal(3, Failures(breaker, DeadPort));
    }

    // ── C6: host_connectivity_check runs the same handler ──────────────────────────────────────────────────────────

    [New2022ReachableFact]
    public async Task C6_host_connectivity_check_closes_the_breaker_the_same_way()
    {
        var host = ShippedByMode("host_connectivity_check");
        foreach (var failures in new[] { 3, 10 })
        {
            var breaker = NewBreaker();
            for (var i = 0; i < failures; i++) breaker.RecordFailure(New2022, Cause("no-answer (non-SQL)"));
            Assert.False(breaker.ShouldAttempt(New2022), "CONTROL FAILED");
            await ConnectivityOnceAsync(host, New2022, breaker);
            Assert.True(breaker.ShouldAttempt(New2022), $"{host.Id} ({host.QueryMode}) at {failures} failures: SELECT 1 completed and the breaker stayed open (M2).");
        }
    }

    // ── C7 (ruling R6): a busy server's -2 back-off holds ──────────────────────────────────────────────────────────

    [New2022ReachableFact]
    public async Task C7_a_breaker_opened_by_command_timeouts_keeps_its_back_off_until_a_failure_that_is_not_a_timeout()
    {
        var iu = ShippedByMode("connectivity_check");
        var breaker = NewBreaker();
        for (var i = 0; i < 3; i++) breaker.RecordFailure(New2022, ServerAnswerClassifierTests.MakeSqlException((-2, 11)), connectionWasOpen: true);
        Assert.False(breaker.ShouldAttempt(New2022), "CONTROL FAILED: three command timeouts did not open the breaker (R8).");

        await ConnectivityOnceAsync(iu, New2022, breaker);
        Assert.False(breaker.ShouldAttempt(New2022),
            "A busy server (three -2 command timeouts) answered SELECT 1 and the breaker closed: ruling R6 keeps that back-off, "
            + "because closing on a trivial SELECT 1 puts the full alert load back on a server too busy to answer it.");
        Assert.Equal(3, Failures(breaker, New2022));

        // The flag follows the LAST counted failure: a no-answer after the timeouts makes the next SELECT 1 close it.
        breaker.RecordFailure(New2022, Cause("transport 11001/20"));
        await ConnectivityOnceAsync(iu, New2022, breaker);
        Assert.True(breaker.ShouldAttempt(New2022), "the last counted failure was a no-answer, not -2, so the completed SELECT 1 must close the breaker");
    }

    /// <summary>Skips unless <c>MSI\NEW2022</c> is registered on this machine AND answers <c>SELECT 1</c> over shared
    /// memory with Windows auth (read-only; one probe per test discovery). Reads no environment variable: it arms on the
    /// machine's own state, so an absent instance (CI) skips rather than passes.</summary>
    public sealed class New2022ReachableFactAttribute : FactAttribute
    {
        private static readonly Lazy<string?> Reason = new(Probe);
        public New2022ReachableFactAttribute() { if (Reason.Value is { } r) Skip = r; }

        private static string? Probe()
        {
            if (!OperatingSystem.IsWindows()) return "not Windows";
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL"))
                if (k?.GetValue("NEW2022") is null || !string.Equals(System.Net.Dns.GetHostName(), "MSI", StringComparison.OrdinalIgnoreCase))
                    return @"MSI\NEW2022 is not on this machine";
            try
            {
                using var c = new SqlConnection(new SqlConnectionStringBuilder
                {
                    DataSource = New2022, IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 5,
                    InitialCatalog = "master", Pooling = false, ApplicationName = "SQLTriage-iubb-test-probe",
                }.ConnectionString);
                c.Open();
                using var cmd = new SqlCommand("SELECT 1", c) { CommandTimeout = 5 };
                cmd.ExecuteScalar();
                return null;
            }
            catch (Exception ex) { return @"MSI\NEW2022 did not answer SELECT 1: " + ex.GetType().Name; }
        }
    }
}
