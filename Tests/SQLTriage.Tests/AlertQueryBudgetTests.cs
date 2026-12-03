/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane alerts-blind-under-load, 2026-10-14): <b>an alert that cannot evaluate because the server is
/// busy must never go silent and never read as a generic failure.</b> These tests drive the policy
/// (<see cref="AlertQueryBudget"/>) through its ONE seam, <see cref="AlertQueryBudget.ExecuteOverrideForTests"/>, which
/// stands in for the command's Execute call inside the retry loop; everything around it runs for real.
///
/// <para><b>Three groups.</b> (1) The policy alone, no server: a connection object that is never opened is handed over
/// because the seam replaces the only call that would use it. (2) Every site in the evaluator and the seeder, armed by
/// <c>SQLTRIAGE_LIVE_INSTANCE</c> (for example <c>MSI\NEW2022</c>): the site rents and OPENS a real connection, then the
/// seam answers instead of the server, so nothing but a login reaches the instance. (3) Transport, no server: a dead
/// endpoint and a local listener that accepts TCP and never answers TDS, which gives a CONNECT timeout at the open
/// (critic C2) that must keep today's handling and never reach the policy.</para>
///
/// <para>Plus one premise re-proved on the driver the app ships (Microsoft.Data.SqlClient), armed the same way: a real
/// command timeout leaves the SAME connection usable for the retry, with no open transaction (brief R2; the critic proved
/// it on System.Data.SqlClient only).</para>
/// </summary>
public sealed class AlertQueryBudgetTests
{
    private const string LiveVar = "SQLTRIAGE_LIVE_INSTANCE";
    private readonly ITestOutputHelper _out;
    public AlertQueryBudgetTests(ITestOutputHelper output) => _out = output;

    private static SqlException Timeout() => ServerAnswerClassifierTests.MakeSqlException((-2, 11));

    private static readonly AlertQueryRetry Roomy = new(60, DateTime.UtcNow, TimeSpan.FromMinutes(10));

    /// <summary>A seam that answers each attempt from <paramref name="answers"/> in order (an exception is thrown) and
    /// records every attempt it saw.</summary>
    private static (Func<AlertQueryAttempt, Task<object?>> Seam, ConcurrentQueue<AlertQueryAttempt> Seen) Script(params object?[] answers)
    {
        var seen = new ConcurrentQueue<AlertQueryAttempt>();
        var i = 0;
        return (a =>
        {
            seen.Enqueue(a);
            var answer = answers[Math.Min(Interlocked.Increment(ref i) - 1, answers.Length - 1)];
            if (answer is Exception ex) return Task.FromException<object?>(ex);
            return Task.FromResult(answer);
        }, seen);
    }

    // ── (1) The policy alone ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(15, 60, 39)]     // a standard alert at 60 s: min(45, 54 - 15)
    [InlineData(5, 30, 15)]      // connectivity at 30 s: min(15, 27 - 5)
    [InlineData(15, 300, 45)]    // a 300 s alert or a log scan: min(45, 270 - 15)
    [InlineData(10, 3600, 30)]   // the power plan at 3600 s: min(30, 3240 - 10)
    [InlineData(30, 60, null)]   // deadlock_count at 60 s: min(90, 54 - 30) = 24 <= 30, so no retry
    [InlineData(15, 30, null)]   // min(45, 27 - 15) = 12 <= 15
    public void The_retry_budget_follows_the_rule(int baseSeconds, int frequency, int? expected) =>
        Assert.Equal(expected, AlertQueryBudget.ExtendedSeconds(baseSeconds, frequency));

    [Fact]
    public void The_one_wording_names_the_budgets_and_no_server()
    {
        Assert.Equal("Cannot evaluate under load: the server did not answer this alert's query within 15 s, nor within 39 s on retry. It reads Unknown, not Ok, until it measures again.",
            AlertQueryBudget.DescribeUnderLoad(15, 39));
        Assert.Equal("Cannot evaluate under load: the server did not answer this alert's query within 30 s. It reads Unknown, not Ok, until it measures again.",
            AlertQueryBudget.DescribeUnderLoad(30, null));

        var ex = new AlertQueryUnderLoadException(AlertQuerySite.Standard, 15, 39, Timeout());
        var reason = AlertEvaluationService.DescribeEvaluationFailure(ex);
        Assert.Equal(AlertQueryBudget.DescribeUnderLoad(15, 39), reason);
        Assert.DoesNotContain("Execution Timeout", reason);
        Assert.DoesNotContain("Exception", reason);
    }

    [Fact]
    public async Task A_timeout_then_an_answer_is_one_measurement_on_the_retry_budget()
    {
        var (seam, seen) = Script(Timeout(), 7);
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        var answer = await AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 7", AlertQuerySite.Standard, Roomy, default);

        Assert.Equal(7, answer.Scalar);
        Assert.Equal(2, answer.Attempts);
        Assert.Equal(new[] { 15, 39 }, seen.Select(a => a.TimeoutSeconds).ToArray());
        Assert.All(seen, a => Assert.Equal(SqlSessionSafety.DefaultPrefix + "SELECT 7", a.Sql));
    }

    [Fact]
    public async Task Two_timeouts_throw_the_under_load_state_naming_both_budgets()
    {
        var (seam, seen) = Script(Timeout());
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        var ex = await Assert.ThrowsAsync<AlertQueryUnderLoadException>(() =>
            AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 1", AlertQuerySite.Standard, Roomy, default));

        Assert.Equal(2, seen.Count);
        Assert.Equal(AlertQueryBudget.DescribeUnderLoad(15, 39), ex.Message);
        Assert.Equal(-2, ex.LastTimeout.Number);
        Assert.Same(ex.LastTimeout, ex.InnerException);
    }

    [Fact]
    public async Task An_exhausted_cycle_allowance_starts_no_retry()
    {
        var (seam, seen) = Script(Timeout(), 7);
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        var late = new AlertQueryRetry(60, DateTime.UtcNow.AddMinutes(-4), TimeSpan.FromSeconds(200));
        var ex = await Assert.ThrowsAsync<AlertQueryUnderLoadException>(() =>
            AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 1", AlertQuerySite.Standard, late, default));

        Assert.Single(seen);
        Assert.Equal(AlertQueryBudget.DescribeUnderLoad(15, null), ex.Message);
    }

    [Fact]
    public async Task No_retry_when_disabled_or_when_the_frequency_leaves_no_room()
    {
        var (seam, seen) = Script(Timeout(), 7);
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        var none = await Assert.ThrowsAsync<AlertQueryUnderLoadException>(() =>
            AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 1", AlertQuerySite.BaselineSeed, null, default));
        Assert.Single(seen);
        Assert.Equal(AlertQueryBudget.DescribeUnderLoad(15, null), none.Message);

        var (seam2, seen2) = Script(Timeout(), 7);
        AlertQueryBudget.ExecuteOverrideForTests = seam2;
        var tight = await Assert.ThrowsAsync<AlertQueryUnderLoadException>(() =>
            AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 1", AlertQuerySite.DeadlockCount, Roomy, default));
        Assert.Single(seen2);
        Assert.Equal(AlertQueryBudget.DescribeUnderLoad(30, null), tight.Message);
    }

    [Fact]
    public async Task A_cancelled_cycle_is_never_a_timeout()
    {
        var (seam, seen) = Script(Timeout(), 7);
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ex = await Assert.ThrowsAsync<SqlException>(() =>
            AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 1", AlertQuerySite.Standard, Roomy, cts.Token));
        Assert.Equal(-2, ex.Number);
        Assert.Single(seen);
        Assert.False(AlertQueryBudget.IsCommandTimeout(Timeout(), cts.Token));
        Assert.True(AlertQueryBudget.IsCommandTimeout(Timeout(), default));
    }

    [Fact]
    public async Task Any_other_error_passes_through_unchanged_and_is_not_retried()
    {
        var refused = ServerAnswerClassifierTests.MakeSqlException((229, 14));
        var (seam, seen) = Script(refused, 7);
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        var ex = await Assert.ThrowsAsync<SqlException>(() =>
            AlertQueryBudget.ExecuteScalarAsync(new SqlConnection(), "SELECT 1", AlertQuerySite.Standard, Roomy, default));
        Assert.Same(refused, ex);
        Assert.Single(seen);
    }

    // ── The deadlock counter window (brief R3) ──────────────────────────────────────────────────────

    /// <summary>The window these four facts were written against: the pre-2026-10-26 fixed 5 minutes plus 30 s. Since
    /// lane bundle-alert-windows the handler passes its own window (AlertEvaluationService.EventWindowSeconds); the rules
    /// the facts pin do not depend on its length.</summary>
    private static readonly TimeSpan W5 = TimeSpan.FromSeconds(330);

    [Fact]
    public void Deadlock_window_no_history_is_not_yet_measurable_never_zero()
    {
        var w = new DeadlockCounterWindow();
        var t0 = new DateTime(2026, 10, 14, 1, 0, 0, DateTimeKind.Utc);
        var first = w.Observe("s", 100, t0, W5);
        Assert.Null(first.Count);
        Assert.Equal(DeadlockCounterWindow.NoHistoryReason, first.NotMeasuredReason);

        // A second server has its own history.
        Assert.Null(w.Observe("other", 5, t0.AddSeconds(60), W5).Count);
    }

    [Fact]
    public void Deadlock_window_partial_then_full_five_minute_delta()
    {
        var w = new DeadlockCounterWindow();
        var t0 = new DateTime(2026, 10, 14, 1, 0, 0, DateTimeKind.Utc);
        w.Observe("s", 100, t0, W5);
        var partial = w.Observe("s", 101, t0.AddSeconds(60), W5);
        Assert.Equal(1, partial.Count);
        Assert.Equal(60, partial.CoveredSeconds);

        for (var i = 2; i <= 5; i++) w.Observe("s", 101, t0.AddSeconds(60 * i), W5);
        var full = w.Observe("s", 103, t0.AddSeconds(300), W5);
        Assert.Equal(3, full.Count);                   // 100 at t0 -> 103 at t0+300
        Assert.Equal(300, full.CoveredSeconds);

        var slid = w.Observe("s", 103, t0.AddSeconds(360), W5);
        Assert.Equal(2, slid.Count);                   // 101 at t0+60 -> 103: the t0 sample left the window
        Assert.Equal(300, slid.CoveredSeconds);
    }

    [Fact]
    public void Deadlock_window_counter_reset_is_never_a_negative_delta()
    {
        var w = new DeadlockCounterWindow();
        var t0 = new DateTime(2026, 10, 14, 1, 0, 0, DateTimeKind.Utc);
        w.Observe("s", 100, t0, W5);
        w.Observe("s", 104, t0.AddSeconds(60), W5);
        var reset = w.Observe("s", 2, t0.AddSeconds(120), W5);
        Assert.Null(reset.Count);
        Assert.Equal(DeadlockCounterWindow.ResetReason, reset.NotMeasuredReason);

        var after = w.Observe("s", 3, t0.AddSeconds(180), W5);
        Assert.Equal(1, after.Count);                 // differenced from the post-reset sample only
    }

    [Fact]
    public void Deadlock_window_a_gap_longer_than_the_window_restarts_the_history()
    {
        var w = new DeadlockCounterWindow();
        var t0 = new DateTime(2026, 10, 14, 1, 0, 0, DateTimeKind.Utc);
        w.Observe("s", 100, t0, W5);
        var stale = w.Observe("s", 140, t0.AddMinutes(30), W5);
        Assert.Null(stale.Count);                      // 40 deadlocks over 30 minutes are not "in the last 5"
        Assert.Equal(DeadlockCounterWindow.NoHistoryReason, stale.NotMeasuredReason);
        Assert.Equal(0, w.Observe("s", 140, t0.AddMinutes(31), W5).Count);
    }

    /// <summary>Lane bundle-alert-windows (review F4): at the 15-minute performance tier the window is the period plus the
    /// tolerance, so the previous sample (one period, or one period and a tick, back) is the baseline and the value is
    /// the counter's rise since the previous check. With the old fixed 330 s window every reading here was
    /// NOT-YET-MEASURABLE (the last assertion shows it).</summary>
    [Fact]
    public void Deadlock_window_at_a_fifteen_minute_period_counts_the_rise_since_the_previous_check()
    {
        var window = TimeSpan.FromSeconds(AlertCadence.LookbackSeconds(900));
        Assert.Equal(960, window.TotalSeconds);
        var w = new DeadlockCounterWindow();
        var t0 = new DateTime(2026, 10, 26, 1, 0, 0, DateTimeKind.Utc);
        Assert.Equal(DeadlockCounterWindow.NoHistoryReason, w.Observe("s", 100, t0, window).NotMeasuredReason);
        var second = w.Observe("s", 102, t0.AddSeconds(900), window);
        Assert.Equal(2, second.Count);
        Assert.Equal(900, second.CoveredSeconds);
        var late = w.Observe("s", 107, t0.AddSeconds(1830), window);      // one period plus a 30 s tick later
        Assert.Equal(5, late.Count);                                      // 102 -> 107: the t0 sample left the window
        Assert.Equal(930, late.CoveredSeconds);

        var old = new DeadlockCounterWindow();
        old.Observe("s", 100, t0, W5);
        Assert.Equal(DeadlockCounterWindow.NoHistoryReason, old.Observe("s", 102, t0.AddSeconds(900), W5).NotMeasuredReason);
    }

    [Fact]
    public void The_retry_an_alert_gets_uses_its_effective_frequency_and_a_third_of_the_stall_line()
    {
        using var svc = BuildEngine();
        var scan = Shipped("logon_failure");
        var r = svc.RetryFor(scan);
        Assert.Equal(AlertEvaluationService.EffectiveFrequencySeconds(scan), r.FrequencySeconds);
        Assert.Equal(TimeSpan.FromTicks(svc.StallAfter.Ticks / 3), r.Allowance);
        Assert.True(r.AllowsRetryAt(DateTime.UtcNow));
        Assert.False(r.AllowsRetryAt(r.CycleStartedUtc + r.Allowance + TimeSpan.FromSeconds(1)));
    }

    // ── (2) Every site, on a real open connection (armed) ───────────────────────────────────────────

    /// <summary>Two timeouts at each site: ONE failure record whose reason is R7's text with that site's budgets,
    /// never the driver's "Execution Timeout Expired", and (connectivity) never the value 1.</summary>
    [LiveFact(LiveVar)]
    public async Task Every_special_site_turns_two_timeouts_into_the_under_load_state()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        var cases = new (string Id, string? Mode, string Site, string Expected)[]
        {
            ("instance_unreachable", null, "connectivity_check", AlertQueryBudget.DescribeUnderLoad(5, 15)),
            ("machine_unreachable", null, "connectivity_check", AlertQueryBudget.DescribeUnderLoad(5, 15)),
            ("windows_power_plan", null, "registry_check", AlertQueryBudget.DescribeUnderLoad(10, 30)),
            ("sql_response_time", null, "response_time_probe", AlertQueryBudget.DescribeUnderLoad(15, 39)),
            ("error_log_severity", null, "error_log_scan", AlertQueryBudget.DescribeUnderLoad(15, 45)),
            ("deadlock", null, "deadlock_count", AlertQueryBudget.DescribeUnderLoad(30, null)),
            ("io_error", "io_error_check", "io_error_check", AlertQueryBudget.DescribeUnderLoad(10, 30)),   // 300 s: min(30, 270 - 10)
        };
        foreach (var c in cases)
        {
            using var svc = BuildEngine();
            svc.DryRun = true;
            var alert = Shipped(c.Id);
            if (c.Mode != null) alert.QueryMode = c.Mode;
            var (seam, seen) = Script(Timeout());
            AlertQueryBudget.ExecuteOverrideForTests = seam;

            await svc.EvaluateSpecialAlertAsync(alert, Live(target), target, new AlertGlobalDefaults());

            _out.WriteLine($"{c.Id}: attempts {string.Join(",", seen.Select(a => a.Site.Name + "/" + a.TimeoutSeconds))}");
            Assert.All(seen, a => Assert.Equal(c.Site, a.Site.Name));
            var failure = Assert.Single(svc.EvaluationFailures);
            Assert.Equal(c.Id, failure.AlertId);
            Assert.Equal(c.Expected, failure.ErrorSummary);
            Assert.Empty(svc.ActiveAlerts);   // connectivity: Unknown under load, NOT the value 1 that fires Unreachable
        }
    }

    [LiveFact(LiveVar)]
    public async Task Connectivity_timeout_then_answer_is_reachable_with_no_failure_record()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        using var svc = BuildEngine();
        svc.DryRun = true;
        var (seam, seen) = Script(Timeout(), 1);
        AlertQueryBudget.ExecuteOverrideForTests = seam;

        await svc.EvaluateSpecialAlertAsync(Shipped("instance_unreachable"), Live(target), target, new AlertGlobalDefaults());

        Assert.Equal(new[] { 5, 15 }, seen.Select(a => a.TimeoutSeconds).ToArray());
        Assert.Empty(svc.EvaluationFailures);
        Assert.Empty(svc.ActiveAlerts);
    }

    [LiveFact(LiveVar)]
    public async Task The_standard_path_retries_then_measures_and_two_timeouts_record_the_one_wording_and_still_feed_the_breaker()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        var breaker = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
        using var svc = BuildEngine(breaker);
        svc.DryRun = true;
        var alert = Shipped("cpu_sql_usage");

        // A timeout then an answer: ONE measurement, no failure record.
        var (ok, okSeen) = Script(Timeout(), 5.0);
        AlertQueryBudget.ExecuteOverrideForTests = ok;
        await svc.ThrottledEvaluateAsync(alert, Live(target), target, new AlertGlobalDefaults(), default);
        Assert.Equal(new[] { 15, 39 }, okSeen.Select(a => a.TimeoutSeconds).ToArray());
        Assert.Empty(svc.EvaluationFailures);

        // Two timeouts: the one wording, three times running.
        var (busy, busySeen) = Script(Timeout());
        AlertQueryBudget.ExecuteOverrideForTests = busy;
        for (var i = 0; i < 3; i++)
            await svc.ThrottledEvaluateAsync(alert, Live(target), target, new AlertGlobalDefaults(), default);
        Assert.Equal(6, busySeen.Count);
        var failure = Assert.Single(svc.EvaluationFailures);
        Assert.Equal(AlertQueryBudget.DescribeUnderLoad(15, 39), failure.ErrorSummary);

        // R8, REPORT ONLY (nothing changed by this lane): the under-load state still reaches the breaker as the
        // driver's -2, which ServerAnswerClassifier reads as no answer, so three of them back the server off.
        // A later lane that decides otherwise flips this line on purpose.
        Assert.False(breaker.ShouldAttempt(target));
    }

    [LiveFact(LiveVar)]
    public async Task The_deadlock_alert_measures_from_the_counter_and_fires_on_one_deadlock()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        using var svc = BuildEngine();
        svc.DryRun = true;
        var alert = Shipped("deadlock");

        var (seam, seen) = Script(10L, 11L, 11L, 3L);
        AlertQueryBudget.ExecuteOverrideForTests = seam;

        // First sample since start: not yet measurable, never 0, and not a failure either.
        await svc.EvaluateSpecialAlertAsync(alert, Live(target), target, new AlertGlobalDefaults());
        Assert.Empty(svc.EvaluationFailures);
        Assert.Empty(svc.ActiveAlerts);
        Assert.Equal(AlertEvaluationService.BuildDeadlockCounterSql(), seen.Single().Sql.Substring(SqlSessionSafety.DefaultPrefix.Length));

        // One deadlock since: the counter rose by 1, which clears warning 0.
        await svc.EvaluateSpecialAlertAsync(alert, Live(target), target, new AlertGlobalDefaults());
        Assert.Contains(svc.ActiveAlerts, s => s.AlertId == "deadlock");

        // A reset: no measurement, no failure record, never a negative count.
        await svc.EvaluateSpecialAlertAsync(alert, Live(target), target, new AlertGlobalDefaults());
        await svc.EvaluateSpecialAlertAsync(alert, Live(target), target, new AlertGlobalDefaults());
        Assert.Empty(svc.EvaluationFailures);
        Assert.Equal(4, seen.Count);
    }

    [LiveFact(LiveVar)]
    public async Task The_baseline_seeder_uses_the_policy_with_its_base_budget_and_no_retry()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        var dir = Path.Combine(Path.GetTempPath(), "sqlt-aqb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var defsPath = Path.Combine(dir, "alert-definitions.json");
            File.Copy(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"), defsPath);
            var baseline = new AlertBaselineService(
                NullLogger<AlertBaselineService>.Instance,
                new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath),
                new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                new liveQueriesCacheStore(),
                new UserSettingsService(Path.Combine(dir, "user-settings.json")));
            var (seam, seen) = Script(Timeout(), 5.0);
            AlertQueryBudget.ExecuteOverrideForTests = seam;

            await baseline.SeedOnePairAsync(Shipped("cpu_sql_usage"), Live(target), target);

            var only = Assert.Single(seen);
            Assert.Equal("baseline_seed", only.Site.Name);
            Assert.Equal(15, only.TimeoutSeconds);
            Assert.Equal(1, baseline.SeedAttempts("cpu_sql_usage", target));
            baseline.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>The premise R2 builds on, re-proved on Microsoft.Data.SqlClient through the REAL executor (no seam): a
    /// 1 s budget times out a 2 s wait, and the retry on the SAME open connection with a 3 s budget answers, with no
    /// transaction left open by the timed-out batch. Read-only: WAITFOR and @@TRANCOUNT.</summary>
    [LiveFact(LiveVar)]
    public async Task A_real_command_timeout_leaves_the_same_connection_usable_for_the_retry()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        AlertQueryBudget.ExecuteOverrideForTests = null;
        await using var conn = new SqlConnection(Live(target).GetConnectionString(target, "master"));
        await conn.OpenAsync();
        var site = new AlertQuerySite("premise_probe", 1);
        var retry = new AlertQueryRetry(10, DateTime.UtcNow, TimeSpan.FromMinutes(1));   // extended = min(3, 9 - 1) = 3

        var answer = await AlertQueryBudget.ExecuteScalarAsync(conn, "WAITFOR DELAY '00:00:02'; SELECT @@TRANCOUNT", site, retry, default);

        _out.WriteLine($"attempts={answer.Attempts} trancount={answer.Scalar} lastAttempt={answer.LastAttemptElapsed.TotalMilliseconds:F0} ms state={conn.State}");
        Assert.Equal(2, answer.Attempts);
        Assert.Equal(0, Convert.ToInt32(answer.Scalar));
        Assert.Equal(System.Data.ConnectionState.Open, conn.State);
    }

    // ── (3) Transport failures keep today's handling ────────────────────────────────────────────────

    /// <summary>Critic C2: a server that accepts TCP and never answers TDS gives a CONNECT timeout at the open. That
    /// is a transport failure, not a busy server: connectivity still reads 1 (Unreachable fires), and the policy is
    /// never consulted because the connection never opened.</summary>
    [Fact]
    public async Task A_connect_timeout_at_open_is_transport_handling_not_the_under_load_state()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var endpoint = "127.0.0.1," + ((IPEndPoint)listener.LocalEndpoint).Port;
            var (seam, seen) = Script(Timeout());
            AlertQueryBudget.ExecuteOverrideForTests = seam;

            using var svc = BuildEngine();
            svc.DryRun = true;
            var connection = new ServerConnection
            {
                Id = Guid.NewGuid().ToString(),
                ServerNames = endpoint,
                UseWindowsAuthentication = true,
                ConnectionTimeout = 3,
                IsEnabled = true,
            };
            await svc.EvaluateSpecialAlertAsync(Shipped("instance_unreachable"), connection, endpoint, new AlertGlobalDefaults());
            Assert.Empty(seen);
            Assert.Empty(svc.EvaluationFailures);            // a value (1) was measured
            Assert.Contains(svc.ActiveAlerts, s => s.AlertId == "instance_unreachable");

            await svc.ThrottledEvaluateAsync(Shipped("cpu_sql_usage"), connection, endpoint, new AlertGlobalDefaults(), default);
            Assert.Empty(seen);
            var failure = Assert.Single(svc.EvaluationFailures);
            _out.WriteLine("standard path at a silent listener: " + failure.ErrorSummary);
            Assert.StartsWith("SqlException:", failure.ErrorSummary);
            Assert.DoesNotContain("under load", failure.ErrorSummary);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_dead_endpoint_still_reads_unreachable()
    {
        var (seam, seen) = Script(Timeout());
        AlertQueryBudget.ExecuteOverrideForTests = seam;
        using var svc = BuildEngine();
        svc.DryRun = true;
        const string dead = "127.0.0.1,1";
        var connection = new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = dead, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
        };
        await svc.EvaluateSpecialAlertAsync(Shipped("instance_unreachable"), connection, dead, new AlertGlobalDefaults());
        Assert.Empty(seen);
        Assert.Contains(svc.ActiveAlerts, s => s.AlertId == "instance_unreachable");
    }

    /// <summary>Gate G2: the deadlock alert's FIRST counter sample is not-yet-measurable, never a 0, at the HANDLER.
    /// With the shipped warning 0 a reading of 0 neither fires nor fails, so a handler that returned Measured(0) would
    /// pass every other test; at warning -1 a 0 FIRES, so only a true "no measurement" keeps this alert quiet.</summary>
    [LiveFact(LiveVar)]
    public async Task The_deadlock_first_sample_is_no_measurement_at_the_handler_not_a_zero()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        using var svc = BuildEngine();
        svc.DryRun = true;
        var alert = Shipped("deadlock");
        alert.Thresholds.Warning = -1;   // a 0 would breach this; only "not measured" stays quiet
        var (seam, _) = Script(42L);
        AlertQueryBudget.ExecuteOverrideForTests = seam;

        await svc.EvaluateSpecialAlertAsync(alert, Live(target), target, new AlertGlobalDefaults());

        Assert.Empty(svc.ActiveAlerts);
        Assert.Empty(svc.EvaluationFailures);
    }

    /// <summary>Gate G3: R7's "the Warning line uses the same text", on BOTH paths. Two timeouts write exactly one
    /// Warning, whose text carries the one wording, with no exception object attached (so the driver's "Execution Timeout
    /// Expired" never reaches the log), and no generic "can no longer be evaluated" line.</summary>
    [LiveFact(LiveVar)]
    public async Task The_under_load_warning_line_carries_the_one_wording_on_both_paths()
    {
        var target = LiveFactAttribute.RequireArmed(LiveVar);
        var cases = new (string Id, bool Special, string Expected)[]
        {
            ("instance_unreachable", true, AlertQueryBudget.DescribeUnderLoad(5, 15)),
            ("cpu_sql_usage", false, AlertQueryBudget.DescribeUnderLoad(15, 39)),
        };
        foreach (var c in cases)
        {
            var log = new WarningLog();
            using var svc = BuildEngine(logger: log);
            svc.DryRun = true;
            var (seam, _) = Script(Timeout());
            AlertQueryBudget.ExecuteOverrideForTests = seam;

            if (c.Special)
                await svc.EvaluateSpecialAlertAsync(Shipped(c.Id), Live(target), target, new AlertGlobalDefaults());
            else
                await svc.ThrottledEvaluateAsync(Shipped(c.Id), Live(target), target, new AlertGlobalDefaults(), default);

            foreach (var w in log.Warnings) _out.WriteLine($"{c.Id}: {w.Text} | ex={w.Ex?.GetType().Name}");
            // Only this alert's lines: an engine may warn about other things at construction.
            var only = Assert.Single(log.Warnings.Where(w => w.Text.Contains(c.Id, StringComparison.Ordinal)));
            Assert.Contains(c.Expected, only.Text, StringComparison.Ordinal);
            Assert.Null(only.Ex);
            Assert.DoesNotContain("can no longer be evaluated", only.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Execution Timeout", only.Text, StringComparison.Ordinal);
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Keeps every Warning-or-worse line the engine writes, with its exception object.</summary>
    private sealed class WarningLog : Microsoft.Extensions.Logging.ILogger<AlertEvaluationService>
    {
        public ConcurrentQueue<(string Text, Exception? Ex)> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning) Warnings.Enqueue((formatter(state, exception), exception));
        }
    }

    private static AlertDefinition Shipped(string id)
    {
        var json = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"));
        var file = JsonSerializer.Deserialize<AlertDefinitionsFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(file);
        return file!.Alerts.Single(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private static ServerConnection Live(string target) => new()
    {
        Id = "aqb-live",
        ServerNames = target,
        UseWindowsAuthentication = true,
        TrustServerCertificate = true,
        ConnectionTimeout = 5,
        IsEnabled = true,
    };

    private static AlertEvaluationService BuildEngine(ServerCircuitBreakerService? breaker = null,
        Microsoft.Extensions.Logging.ILogger<AlertEvaluationService>? logger = null)
    {
        var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance);
        return new AlertEvaluationService(
            logger ?? NullLogger<AlertEvaluationService>.Instance,
            new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance),
            new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
            new AlertingService(NullLogger<AlertingService>.Instance),
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            new ToastBroadcast(),
            new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates),
            new liveQueriesCacheStore(),
            new InlineOrchestrator(),
            breaker: breaker);
    }

    /// <summary>Runs the work inline, so the seam (an AsyncLocal) flows into it.</summary>
    private sealed class InlineOrchestrator : IQueryOrchestrator
    {
        public async Task<QueryResult> EnqueueAsync(QueryRequest request, QueryPriority priority, CancellationToken ct = default)
        {
            try
            {
                await request.Work(ct);
                return new QueryResult { QueryId = request.QueryId, Success = true };
            }
            catch (Exception ex)
            {
                return new QueryResult { QueryId = request.QueryId, Success = false, Exception = ex };
            }
        }

        public Task<OrchestratorHealth> GetHealthAsync(CancellationToken ct = default) => Task.FromResult(new OrchestratorHealth());
        public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken ct = default) => Task.FromResult(new OrchestratorMetrics());
        public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
        public void Start() { }
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
