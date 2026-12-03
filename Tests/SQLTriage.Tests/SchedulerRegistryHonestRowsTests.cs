/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane ll-schedhealth-interval. THE INVARIANT (SchedulerRegistryService's doc comment): every interval and status the
    /// Scheduler Health page shows is read from the running service when the registry can reach it, or is flagged
    /// <see cref="SchedulerServiceInfo.IsConfiguredValue"/> so the page labels it; "running" is never shown for a service
    /// the registry did not see running. These tests drive <see cref="SchedulerRegistryService.DescribeServices"/>, the one
    /// place the background rows are made, with a REAL <see cref="AutoRefreshService"/>, <see cref="ScheduledTaskEngine"/>
    /// and <see cref="AlertEvaluationService"/>, and <see cref="SchedulerRegistryService.QuerySchedulerRow"/>. Registry-level only: the
    /// registry's constructor needs the legacy QueryScheduler (it starts a processing loop), and no host registers the
    /// registry, so the page's rows are not rendered here.
    /// </summary>
    public sealed class SchedulerRegistryHonestRowsTests : IDisposable
    {
        private static readonly DateTime Now = new(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "schedhealth-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        /// <summary>Built the way ChangeVerificationTickWiringTests builds one; never started.</summary>
        private ScheduledTaskEngine NewTaskEngine()
        {
            Directory.CreateDirectory(_dir);
            var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
                Path.Combine(_dir, "scheduled-tasks.json"));
            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(_dir, "conns.json"));
            var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance);
            return new ScheduledTaskEngine(NullLogger<ScheduledTaskEngine>.Instance, defs, history, connections, new ToastBroadcast(), null!);
        }

        private static AutoRefreshService NewTimer() => new(new ConfigurationBuilder().Build());

        private static SchedulerServiceInfo Row(AutoRefreshService? timer, string name) =>
            SchedulerRegistryService.DescribeServices(timer, null, null, Now).Single(r => r.Name == name);

        [Fact]
        public void A_started_timer_at_a_non_default_interval_shows_that_interval_as_running_and_unflagged()
        {
            using var timer = NewTimer();
            timer.SetInterval(30);
            timer.Start();

            var row = Row(timer, "AutoRefreshService");

            Assert.Equal(30, row.IntervalSeconds);
            Assert.NotEqual(UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds, row.IntervalSeconds);
            Assert.Equal(SchedulerRegistryService.StatusRunning, row.Status);
            Assert.Equal("status-ok", SchedulerRegistryService.BadgeClass(row.Status));
            Assert.False(row.IsConfiguredValue);
            timer.Stop();
        }

        [Fact]
        public void A_timer_nobody_started_is_shown_stopped_not_running()
        {
            using var timer = NewTimer();
            timer.SetInterval(45);

            var row = Row(timer, "AutoRefreshService");

            Assert.Equal(SchedulerRegistryService.StatusStopped, row.Status);
            Assert.Equal(45, row.IntervalSeconds);
            Assert.False(row.IsConfiguredValue);
            Assert.Equal("status-warn", SchedulerRegistryService.BadgeClass(row.Status));
        }

        [Fact]
        public void With_no_service_reachable_every_row_is_flagged_and_none_says_running()
        {
            var rows = SchedulerRegistryService.DescribeServices(null, null, null, Now);

            Assert.Equal(
                new[] { "AutoRefreshService", "ScheduledTaskEngine", "AlertEvaluationService", "CacheEvictionService", "HealthCheckService" },
                rows.Select(r => r.Name).ToArray());
            Assert.All(rows, r =>
            {
                Assert.True(r.IsConfiguredValue, r.Name + " was not read from its service, so it must be flagged");
                Assert.Equal(SchedulerRegistryService.StatusNotMonitored, r.Status);
                Assert.Equal("status-neutral", SchedulerRegistryService.BadgeClass(r.Status));
                Assert.Null(r.TaskCount);
            });
            Assert.Equal(UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds,
                rows.Single(r => r.Name == "AutoRefreshService").IntervalSeconds);
            Assert.Null(rows.Single(r => r.Name == "HealthCheckService").IntervalSeconds);
        }

        [Fact]
        public void The_rows_with_no_readable_state_stay_flagged_even_when_the_timer_is_live()
        {
            using var timer = NewTimer();
            timer.Start();

            var rows = SchedulerRegistryService.DescribeServices(timer, null, null, Now);

            foreach (var name in new[] { "ScheduledTaskEngine", "AlertEvaluationService", "CacheEvictionService", "HealthCheckService" })
            {
                var row = rows.Single(r => r.Name == name);
                Assert.True(row.IsConfiguredValue, name);
                Assert.NotEqual(SchedulerRegistryService.StatusRunning, row.Status);
            }
            timer.Stop();
        }

        [Fact]
        public void The_query_scheduler_row_is_not_monitored_and_carries_the_multiplier_it_was_given()
        {
            var row = SchedulerRegistryService.QuerySchedulerRow(1.5, Now);

            Assert.Equal("QueryScheduler", row.Name);
            Assert.Equal(SchedulerRegistryService.StatusNotMonitored, row.Status);
            Assert.Equal("status-neutral", SchedulerRegistryService.BadgeClass(row.Status));
            Assert.Equal(1.5, row.GlobalMultiplier);
            Assert.Null(row.IntervalSeconds);
            Assert.False(row.IsConfiguredValue);
            Assert.True(row.Enabled);
        }

        [Fact]
        public void A_task_engine_nobody_started_is_shown_stopped_at_its_own_tick()
        {
            using var engine = NewTaskEngine();
            Assert.False(engine.IsRunning, "precondition: the engine was never started");

            var row = SchedulerRegistryService.DescribeServices(null, engine, null, Now).Single(r => r.Name == "ScheduledTaskEngine");

            Assert.Equal(SchedulerRegistryService.StatusStopped, row.Status);
            Assert.Equal(60, row.IntervalSeconds);
            Assert.False(row.IsConfiguredValue);
        }

        [Fact]
        public void A_running_alert_engine_is_shown_running_at_its_own_tick()
        {
            using var h = new U3EngineHarness(new AlertGlobalDefaults());
            h.Engine.MarkRunningForTests();

            var row = SchedulerRegistryService.DescribeServices(null, null, h.Engine, Now).Single(r => r.Name == "AlertEvaluationService");

            Assert.Equal(SchedulerRegistryService.StatusRunning, row.Status);
            Assert.Equal((int)h.Engine.LiveTickInterval.TotalSeconds, row.IntervalSeconds);
            Assert.Equal(30, row.IntervalSeconds);   // the harness passes no configuration: the default BaseTickSeconds
            Assert.False(row.IsConfiguredValue);
        }

        [Fact]
        public void An_alert_engine_nobody_started_is_shown_stopped()
        {
            using var h = new U3EngineHarness(new AlertGlobalDefaults());
            Assert.False(h.Engine.IsRunning, "precondition: the engine was never started");

            var row = SchedulerRegistryService.DescribeServices(null, null, h.Engine, Now).Single(r => r.Name == "AlertEvaluationService");

            Assert.Equal(SchedulerRegistryService.StatusStopped, row.Status);
            Assert.False(row.IsConfiguredValue);
        }

        [Fact]
        public void A_row_nobody_set_a_status_on_does_not_say_running()
        {
            Assert.Equal(SchedulerRegistryService.StatusNotMonitored, new SchedulerServiceInfo().Status);
        }

        [Theory]
        [InlineData(SchedulerRegistryService.StatusRunning, "status-ok")]
        [InlineData(SchedulerRegistryService.StatusNotMonitored, "status-neutral")]
        [InlineData(SchedulerRegistryService.StatusStopped, "status-warn")]
        public void Only_an_observed_running_gets_the_green_badge(string status, string expected)
        {
            Assert.Equal(expected, SchedulerRegistryService.BadgeClass(status));
        }
    }
}
