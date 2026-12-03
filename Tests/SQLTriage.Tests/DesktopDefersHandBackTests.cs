/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T4, T4b and A1 (lane desktop-defers-to-service, INV-DS2, F3, F5). In-process model of "the service and the desktop
/// of one install": engine A (the harness engine) is the service, engine B (a second engine over the SAME history store,
/// U3EngineHarness.NewEngineOverThisStore) is the desktop. The decision is driven through HostRole.StatusForTests, an
/// AsyncLocal, so it changes only what THIS test's flow sees. B reaching a server is counted through its standard-query
/// seam. A1: B pops up each NEW episode A records, once, through ShowEngineToast, never a withheld one, and never the
/// episodes already open when it stood down. T4: when the lease lapses B resumes, rehydrates and sends nothing for a pair
/// A left open. T4b (F3): a task the service ran while the desktop stood by does not run again on hand-back.
/// Stage 2 (S2-5): the hand-back after the window RAN LIVE FIRST reloads again and re-sends nothing (gate probe P2), and
/// the scheduled engine's resume hook itself reloads the durable last runs (gate G9), not only the per-run re-check.
/// </summary>
public sealed class DesktopDefersHandBackTests : IDisposable
{
    private const string Server = U3EngineHarness.Server;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ddts-handback-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _dispose = new();

    public DesktopDefersHandBackTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        HostRole.StatusForTests.Value = null;
        foreach (var d in _dispose) { try { d.Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    /// <summary>A verified lease with every twin live (S2-1: membership alone never defers).</summary>
    private static HostLeaseStatus Verified() => new(LeaseVerdict.Verified, new HostEngineLease
    {
        Pid = 1, HostKind = HostEngineLease.KindService, ExePath = "x", Build = 1, HostRuns = HostRole.TwinSet.ToArray(),
        LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = 3600 }, StringComparer.Ordinal),
    }, "test: verified");

    private static readonly HostLeaseStatus Lapsed = new(LeaseVerdict.NotHeld, null, "test: the service stopped");

    private static int Lines(U3CapturingLogger<AlertEvaluationService> log, string prefix)
        => log.All().Count(l => l.StartsWith(prefix, StringComparison.Ordinal));

    [Fact]
    public async Task DeferredEngine_reachesNoServer_showsTheStore_toastsNewEpisodesOnce_andHandsBackWithoutASend()
    {
        var a1 = U3EngineHarness.Standard("ddts_a1");
        var a2 = U3EngineHarness.Standard("ddts_a2");
        var a3 = U3EngineHarness.Standard("ddts_a3");
        using var h = new U3EngineHarness(new AlertGlobalDefaults { CooldownMinutes = 30 }, U3EngineHarness.WebhookOnly(), alerts: new[] { a1, a2, a3 });

        // The service (A) opens an episode before the desktop stands down.
        await h.CycleAsync(a1, 15);
        Assert.Equal(1, h.WebhookPosts);   // HARNESS: A sent the new episode

        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        var queries = 0;
        b.StandardQueryOverrideForTests = (a, _) => { Interlocked.Increment(ref queries); return Task.FromResult<object?>(a.Id == a3.Id ? 0.0 : 15.0); };

        // Stand down: no server reached, the store's episode shown, no pop-up for an episode already open (no storm).
        HostRole.StatusForTests.Value = Verified();
        var toastsA1 = h.AlertToasts(a1.Name);
        await b.EvaluateAllAsync();
        Assert.Equal(0, queries);
        Assert.True(b.DeferredToHost);
        Assert.Contains(b.ActiveAlerts, s => s.AlertId == a1.Id && s.ServerName == Server);
        Assert.Equal(toastsA1, h.AlertToasts(a1.Name));

        // A1: the service records a NEW episode; the desktop pops it up once.
        HostRole.StatusForTests.Value = null;
        await h.CycleAsync(a2, 15);
        var afterServiceToast = h.AlertToasts(a2.Name);
        HostRole.StatusForTests.Value = Verified();
        await b.EvaluateAllAsync();
        Assert.Equal(afterServiceToast + 1, h.AlertToasts(a2.Name));
        await b.EvaluateAllAsync();
        Assert.Equal(afterServiceToast + 1, h.AlertToasts(a2.Name));   // once, not every tick

        // A1: a withheld episode is not popped up.
        HostRole.StatusForTests.Value = null;
        await h.CycleAsync(a3, 15);
        h.History.StampDelivery(a3.Id, Server, DateTime.UtcNow, notifyWithheld: true, escalatedAtUtc: null);
        var a3Toasts = h.AlertToasts(a3.Name);
        HostRole.StatusForTests.Value = Verified();
        await b.EvaluateAllAsync();
        Assert.Equal(a3Toasts, h.AlertToasts(a3.Name));
        Assert.Equal(0, queries);
        Assert.Equal(0, b.RehydrationPasses);

        // T4: the lease lapses. B resumes, rehydrates first, and a pair A left open takes the re-fire branch: no send.
        var postsBefore = h.WebhookPosts;
        HostRole.StatusForTests.Value = Lapsed;
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        Assert.False(b.DeferredToHost);
        Assert.True(queries > 0, "HARNESS: after the hand-back B must measure again.");
        Assert.Equal(1, b.RehydrationPasses);
        Assert.True(h.WebhookPosts == postsBefore && Lines(log, "Alert fired:") == 0,
            $"The hand-back re-sent an episode the service left open (INV-DS2/INV-RR1): posts {h.WebhookPosts} (was {postsBefore}), "
            + $"B 'Alert fired:' {Lines(log, "Alert fired:")}. CHECK AlertEvaluationService.ApplyResumeIfPending.");
    }

    /// <summary>S2-5 (gate G5, probe P2): the window measured LIVE first (so it had already rehydrated once), then stood
    /// down while the service sent a new episode, then took over again. The hand-back must reload from the shared store a
    /// SECOND time and send nothing the service already sent.</summary>
    [Fact]
    public async Task T4_HandBackAfterTheWindowRanLiveFirst_reloadsAgain_andSendsNothingTheServiceSent()
    {
        var a1 = U3EngineHarness.Standard("ddts_lf_a1");
        var a2 = U3EngineHarness.Standard("ddts_lf_a2");
        using var h = new U3EngineHarness(new AlertGlobalDefaults { CooldownMinutes = 30 }, U3EngineHarness.WebhookOnly(), alerts: new[] { a1, a2 });
        var log = new U3CapturingLogger<AlertEvaluationService>();
        using var b = h.NewEngineOverThisStore(h.ConnectionsFor(Server), log);
        var breaching = new HashSet<string> { a1.Id };
        var queries = 0;
        b.StandardQueryOverrideForTests = (a, _) => { Interlocked.Increment(ref queries); return Task.FromResult<object?>(breaching.Contains(a.Id) ? 15.0 : 0.0); };

        // 1. The window runs alone and measures live (its first pass rehydrates).
        HostRole.StatusForTests.Value = Lapsed;
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;
        Assert.True(queries > 0, "HARNESS: the window measured live first.");
        Assert.Equal(1, b.RehydrationPasses);

        // 2. The service starts: the window stands down.
        HostRole.StatusForTests.Value = Verified();
        await b.EvaluateAllAsync();
        Assert.True(b.DeferredToHost);

        // 3. The service (harness engine A) opens and SENDS a2 while the window stands by.
        HostRole.StatusForTests.Value = Lapsed;
        await h.CycleAsync(a2, 15);
        var postsAfterService = h.WebhookPosts;
        HostRole.StatusForTests.Value = Verified();
        await b.EvaluateAllAsync();
        Assert.Contains(b.ActiveAlerts, s => s.AlertId == a2.Id);   // HARNESS: the window shows what the service records

        // 4. The service stops after time has passed (the due-check memory cleared), with a2 still breaching.
        ((System.Collections.IDictionary)typeof(AlertEvaluationService).GetField("_lastDueCheck", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b)!).Clear();
        breaching.Add(a2.Id);
        var firedBefore = Lines(log, "Alert fired:");
        var queriesBefore = queries;
        HostRole.StatusForTests.Value = Lapsed;
        await b.EvaluateAllAsync();
        await b.LastFiringDispatch;

        Assert.False(b.DeferredToHost);
        Assert.True(queries > queriesBefore, "HARNESS: after the hand-back the window measures again.");
        Assert.True(b.RehydrationPasses == 2, $"The hand-back must reload from the shared store again (G5); passes {b.RehydrationPasses}. "
            + "CHECK AlertEvaluationService.ApplyResumeIfPending resets _rehydrated.");
        Assert.True(h.WebhookPosts == postsAfterService && Lines(log, "Alert fired:") == firedBefore,
            $"The hand-back re-sent what the service sent: posts {h.WebhookPosts} (was {postsAfterService}), 'Alert fired:' {Lines(log, "Alert fired:")} (was {firedBefore}).");
    }

    // ── T4b (F3): the scheduled task engine ─────────────────────────────────────────────────────────────────────────

    private sealed class CountingOrchestrator : IQueryOrchestrator
    {
        public readonly List<string> Enqueued = new();
        public Task<QueryResult> EnqueueAsync(QueryRequest request, QueryPriority priority, CancellationToken cancellationToken = default)
        {
            lock (Enqueued) Enqueued.Add(request.QueryId);
            return Task.FromResult(new QueryResult { QueryId = request.QueryId, Success = true });
        }
        public Task<OrchestratorHealth> GetHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorHealth());
        public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorMetrics());
        public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
        public void Start() { }
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private (ScheduledTaskEngine Engine, ScheduledTaskHistoryService History, CountingOrchestrator Orch, ScheduledTaskDefinition Task, ScheduledTaskDefinition Other) Rig()
    {
        var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
            Path.Combine(_dir, "scheduled-tasks-" + Guid.NewGuid().ToString("N") + ".json"));
        ScheduledTaskDefinition Add(string name)
        {
            var t = new ScheduledTaskDefinition
            {
                Name = name, TaskType = TaskType.SqlQuery, Query = "SELECT 1", Targets = TaskTargets.All(),
                Schedule = new TaskSchedule { Type = ScheduleType.CustomInterval, IntervalMinutes = 60 },
            };
            Assert.True(defs.AddTask(t).Saved);
            return t;
        }
        var task = Add("ddts-t4b-" + Guid.NewGuid().ToString("N"));
        var other = Add("ddts-t4b-control-" + Guid.NewGuid().ToString("N"));
        var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
            Path.Combine(_dir, "conns-" + Guid.NewGuid().ToString("N") + ".json"));
        var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance);
        var orch = new CountingOrchestrator();
        var engine = new ScheduledTaskEngine(NullLogger<ScheduledTaskEngine>.Instance, defs, history, connections, new ToastBroadcast(), orch)
        {
            CommunityBuildForTests = false,
        };
        _dispose.Add(engine);
        return (engine, history, orch, task, other);
    }

    private static void ServiceRan(ScheduledTaskHistoryService history, ScheduledTaskDefinition task)
        => history.InsertExecution(new ScheduledTaskExecution
        {
            TaskId = task.Id, TaskName = task.Name, ServerName = "(service)", Status = "Completed", StartedAt = DateTime.Now, CompletedAt = DateTime.Now,
        });

    [Fact]
    public async Task T4b_ATaskTheServiceRanWhileTheDesktopStoodBy_doesNotRunAgainOnHandBack()
    {
        var (engine, history, orch, task, other) = Rig();
        HostRole.StatusForTests.Value = Verified();
        await engine.ExecuteAllDueAsync();
        Assert.Empty(orch.Enqueued);   // deferred: nothing runs here

        ServiceRan(history, task);   // the service runs the due task meanwhile
        HostRole.StatusForTests.Value = Lapsed;   // the lease lapses: the desktop resumes
        await engine.ExecuteAllDueAsync();

        Assert.DoesNotContain("task:" + task.Id, orch.Enqueued);
        Assert.Contains("task:" + other.Id, orch.Enqueued);   // HARNESS: a task nobody ran still runs
    }

    /// <summary>S2-5 (gate G9): the resume hook ITSELF reloads the durable last runs (ScheduledTaskEngine.OnResumed), so
    /// the engine's memory is right on hand-back before any task is considered, not only through the per-run re-check.</summary>
    [Fact]
    public void T4b_TheResumeHook_reloadsTheDurableLastRuns()
    {
        var (engine, history, _, task, _) = Rig();
        var memory = (ConcurrentDictionary<string, DateTime>)typeof(ScheduledTaskEngine)
            .GetField("_lastExecutionTime", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
        HostRole.StatusForTests.Value = Verified();
        Assert.False(engine.MayRunNow);   // deferred: the gate's latch records it
        ServiceRan(history, task);
        Assert.False(memory.ContainsKey(task.Id), "HARNESS: nothing has read the service's run yet.");
        HostRole.StatusForTests.Value = Lapsed;
        Assert.True(engine.MayRunNow);   // the flip back runs OnResumed
        Assert.True(memory.ContainsKey(task.Id), "On hand-back the scheduled engine must reload the durable last run the service recorded (F3).");
    }

    [Fact]
    public async Task T4b_TheDurableLastRun_isReCheckedBeforeEachRun()
    {
        var (engine, history, orch, task, other) = Rig();
        HostRole.StatusForTests.Value = Lapsed;   // never deferred, so no resume hook: only the re-check can stop it
        ServiceRan(history, task);
        await engine.ExecuteAllDueAsync();
        Assert.DoesNotContain("task:" + task.Id, orch.Enqueued);
        Assert.Contains("task:" + other.Id, orch.Enqueued);
    }
}
