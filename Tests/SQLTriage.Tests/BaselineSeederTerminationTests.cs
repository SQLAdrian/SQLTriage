/* In the name of God, the Merciful, the Compassionate */

// ── The baseline seeder terminates and stays inside each alert's cost (lane own-query-cost-trace-and-tune, stage 2a,
//    2026-10-13) ─────────────────────────────────────────────────────────────────────────────────────────────────────
// PROVED on AG2 by stage 1 (XE, 10 minutes): the seeder re-ran six alerts every 15 s for ever, because a NULL result
// stored nothing and counted nothing, and "seeding complete" waited for 10 stored samples on every pair. One of the
// six, index_fragmentation, is a daily alert (86,400 s) whose query cost ~120k reads per run.
// The invariants these tests pin, stated on AlertBaselineService where the next change lands:
//   S1 TERMINATION  every visited pair is terminal at MinSeedSamples samples OR MaxSeedAttempts attempts, so the timer stops;
//   S2 COST BOUND   SeedableAlerts never returns an alert slower than SeedHorizonSeconds;
//   S4 NULL         a NULL counts as an attempt and is never stored (and never becomes 0).
// S3 (the session preamble) is pinned by SessionSafetyCensusTests.No_new_monitored_server_query_site_may_skip_session_safety.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public class BaselineSeederTerminationTests
    {
        private const string DeadEndpoint = "127.0.0.1,1"; // nothing listens here - refused immediately
        private readonly ITestOutputHelper _out;

        public BaselineSeederTerminationTests(ITestOutputHelper output) => _out = output;

        /// <summary>
        /// S1 against the REAL <c>RunSeedCycleAsync</c>, driven by reflection against a dead endpoint, where every attempt
        /// THROWS: the pairs never fill, so only the attempt bound can end seeding. The seed timer is started by reflection
        /// with an interval no real tick reaches, so the test owns every cycle. Not complete after MaxSeedAttempts - 1
        /// cycles; complete with the timer stopped after MaxSeedAttempts. RED at b84ccb50's completion rule (every pair
        /// must hold 10 samples): mutation m1 restores it.
        /// </summary>
        [Fact]
        public async Task Seeding_completes_and_stops_its_timer_after_MaxSeedAttempts_cycles_against_a_dead_endpoint()
        {
            using var h = Harness.Create();
            var seedable = AlertBaselineService.SeedableAlerts(h.Definitions.GetAllAlerts());
            Assert.NotEmpty(seedable);

            var timer = h.SeedTimer();
            timer.Interval = int.MaxValue;
            timer.Start();
            Assert.Equal(TimeSpan.FromSeconds(15), h.Baseline.LiveTickInterval);

            for (var i = 1; i < AlertBaselineService.MaxSeedAttempts; i++)
            {
                await h.RunSeedCycleAsync();
                Assert.False(h.Baseline.SeedingComplete, $"after {i} cycles no pair has used its {AlertBaselineService.MaxSeedAttempts} attempts yet");
                Assert.True(timer.Enabled, $"the seed timer must still run after {i} cycles");
            }
            Assert.All(seedable, a => Assert.Equal(AlertBaselineService.MaxSeedAttempts - 1, h.Baseline.SeedAttempts(a.Id, DeadEndpoint)));

            await h.RunSeedCycleAsync();

            Assert.True(h.Baseline.SeedingComplete, "every pair used MaxSeedAttempts attempts, so every pair is terminal (S1)");
            Assert.False(timer.Enabled, "seeding complete must stop the 15 s seed timer");
            Assert.All(seedable, a => Assert.Equal(AlertBaselineService.MaxSeedAttempts, h.Baseline.SeedAttempts(a.Id, DeadEndpoint)));
            Assert.Equal(seedable.Count, h.Baseline.TotalPairCount);
            Assert.Equal(0, h.Baseline.SeededCount);   // H3: SeededCount still means "has 10 samples", which none has
            Assert.Equal(seedable.Count, h.Baseline.CouldNotSeedCount);
            Assert.Equal(1.0, h.Baseline.SeedingProgress);
            // S5: a completed engine reports its hourly compute tick, so its host stamp stays fresh for a deferring desktop.
            Assert.Equal(TimeSpan.FromSeconds(3600), h.Baseline.LiveTickInterval);

            // A cycle after completion seeds nothing: no attempt is added.
            await h.RunSeedCycleAsync();
            Assert.All(seedable, a => Assert.Equal(AlertBaselineService.MaxSeedAttempts, h.Baseline.SeedAttempts(a.Id, DeadEndpoint)));
        }

        /// <summary>
        /// M2: completion through the evaluator's path (<see cref="AlertBaselineService.RecordSample"/>) must stop the seed
        /// timer too. Every seedable pair is pre-loaded full except one at 9; one recorded sample completes seeding. At
        /// b84ccb50 RecordSample set completion and left the timer running.
        /// </summary>
        [Fact]
        public async Task Completion_through_RecordSample_stops_the_seed_timer()
        {
            using var h = Harness.Create();
            var seedable = AlertBaselineService.SeedableAlerts(h.Definitions.GetAllAlerts());
            Assert.True(seedable.Count >= 2);
            var last = seedable[^1];
            await h.InsertSamplesAsync(seedable.Take(seedable.Count - 1).Select(a => (a.Id, 10)).Append((last.Id, 9)));
            await h.LoadSampleCountsAsync();

            var timer = h.SeedTimer();
            timer.Interval = int.MaxValue;
            timer.Start();
            Assert.False(h.Baseline.SeedingComplete);

            var beforeCompletion = DateTime.UtcNow;
            h.Baseline.RecordSample(last.Id, DeadEndpoint, 1.0);

            Assert.True(h.Baseline.SeedingComplete, "the last pair reached 10 samples through RecordSample");
            Assert.False(timer.Enabled, "completion through RecordSample must stop the seed timer (M2)");
            Assert.Equal(seedable.Count, h.Baseline.SeededCount);

            // S5 (stage-2a gate finding 1, 2026-10-13): completion itself stamps this twin's live tick at the hourly compute
            // cadence, so a desktop deferring to this host does not see the seeder go stale and re-seed. Mutation g4 (the
            // stamp removed from CompleteSeeding) survived every class until this assertion.
            Assert.True(HostRole.LiveTicksSnapshot().TryGetValue(typeof(AlertBaselineService).FullName!, out var stamp),
                "seeding completion must stamp the baseline twin's live tick (S5)");
            Assert.Equal(3600, stamp!.TickSeconds);
            Assert.True(stamp.LastLiveTickUtc >= beforeCompletion, "the stamp must come from this completion, not an earlier tick");
        }

        /// <summary>
        /// S4 + S1 through the one classifier (<c>SeedFromResultAsync</c>), no server needed: NULL and DBNull each count as
        /// an attempt and store nothing; a value stores one sample (the non-vacuous control); a cumulative counter's first
        /// reading is an attempt with no sample, reported separately from NULL (L4).
        /// </summary>
        [Fact]
        public async Task A_null_result_counts_as_an_attempt_and_stores_no_sample()
        {
            using var h = Harness.Create();
            var seedable = AlertBaselineService.SeedableAlerts(h.Definitions.GetAllAlerts());
            var plain = seedable.First(a => !a.IsCumulativeCounter);
            var now = DateTime.UtcNow;

            Assert.Equal(AlertBaselineService.SeedOutcome.Null, await h.Baseline.SeedFromResultAsync(plain, DeadEndpoint, null, now));
            Assert.Equal(AlertBaselineService.SeedOutcome.Null, await h.Baseline.SeedFromResultAsync(plain, DeadEndpoint, DBNull.Value, now));
            Assert.Equal(2, h.Baseline.SeedAttempts(plain.Id, DeadEndpoint));
            Assert.Equal(0, h.SampleCount(plain.Id));
            Assert.Equal(0, await h.StoredRowsAsync(plain.Id));

            Assert.Equal(AlertBaselineService.SeedOutcome.Sample, await h.Baseline.SeedFromResultAsync(plain, DeadEndpoint, 42.0, now));
            Assert.Equal(3, h.Baseline.SeedAttempts(plain.Id, DeadEndpoint));
            Assert.Equal(1, h.SampleCount(plain.Id));
            Assert.Equal(1, await h.StoredRowsAsync(plain.Id));

            var cumulative = h.Definitions.GetAllAlerts().FirstOrDefault(a => a.IsCumulativeCounter && a.CanBaseline);
            Assert.True(cumulative != null, "the shipped catalogue has a baselined cumulative counter; CHECK it if this fails");
            Assert.Equal(AlertBaselineService.SeedOutcome.NoSample,
                await h.Baseline.SeedFromResultAsync(cumulative!, DeadEndpoint, 1_000_000.0, now));
            Assert.Equal(1, h.Baseline.SeedAttempts(cumulative!.Id, DeadEndpoint));
            Assert.Equal(0, await h.StoredRowsAsync(cumulative.Id));
        }

        /// <summary>
        /// The 27 alerts the seeder seeded at dev 604d8152, the base of lane alert-cadence-tiers (enabled, canBaseline, not
        /// handler-routed, frequencySeconds at most 300 s), measured from that tree's shipped file by the lane builder.
        /// </summary>
        internal static readonly string[] SeededAtTheCadenceTiersBase =
        {
            "ag_estimated_data_loss", "ag_redo_queue", "ag_sync_behind", "agent_job_long_running", "blocked_sessions_count",
            "blocking_process", "buffer_cache_hit", "cpu_os_usage", "cpu_sql_usage", "database_space_full", "disk_latency_read",
            "disk_latency_write", "disk_space_low", "filegroup_space", "io_stall_time", "job_duration_unusual", "log_space_full",
            "long_running_query", "os_memory_usage", "page_splits", "processor_under_utilization", "query_recompilations",
            "sql_memory_usage", "tempdb_contention", "tempdb_space_used", "tempdb_version_store", "wait_time_anomaly",
        };

        /// <summary>
        /// S2 over the SHIPPED catalogue, loaded by the app's own loader. REWRITTEN by lane alert-cadence-tiers (A4,
        /// 2026-10-15), not weakened: the cadence tiers moved 23 of the 27 seeded alerts above SeedHorizonSeconds, which
        /// would have stopped seeding them although their queries are no dearer. The census now pins the seeded set
        /// EXACTLY to the base's 27 (no alert lost, none gained) and keeps the cost guard: index_fragmentation (86,400 s, a
        /// ~120k-read scan) is not seedable. Non-vacuous: index_fragmentation passes every OTHER clause of the predicate
        /// (enabled, canBaseline, not routed), so only the cost bound (AlertCadence.SeedableByCost) excludes it.
        /// </summary>
        [Fact]
        public void Every_shipped_seedable_alert_runs_inside_the_seed_horizon()
        {
            var definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance,
                Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"));
            var all = definitions.GetAllAlerts();
            var seedable = AlertBaselineService.SeedableAlerts(all);
            var withoutHorizon = all.Where(a => a.Enabled && a.CanBaseline && !AlertEvaluationService.IsRoutedToBuiltInHandler(a)).ToList();

            _out.WriteLine($"SEEDABLE {seedable.Count}: " + string.Join(", ", seedable.Select(a => $"{a.Id}={a.FrequencySeconds}")));
            _out.WriteLine($"WITHOUT-HORIZON {withoutHorizon.Count}: " + string.Join(", ", withoutHorizon.Select(a => $"{a.Id}={a.FrequencySeconds}")));

            Assert.NotEmpty(seedable);
            Assert.Equal(SeededAtTheCadenceTiersBase.OrderBy(x => x, StringComparer.Ordinal),
                seedable.Select(a => a.Id).OrderBy(x => x, StringComparer.Ordinal));
            // The cost bound still holds for an alert with no tier: an operator's own alert at 86,400 s is not seedable.
            var untiered = new AlertDefinition { Id = "operator_own", Enabled = true, CanBaseline = true, FrequencySeconds = 86400 };
            Assert.Empty(AlertBaselineService.SeedableAlerts(new[] { untiered }));

            var frag = all.SingleOrDefault(a => a.Id == "index_fragmentation");
            Assert.True(frag != null, "index_fragmentation is in the shipped catalogue");
            Assert.True(frag!.Enabled && frag.CanBaseline && !AlertEvaluationService.IsRoutedToBuiltInHandler(frag),
                "index_fragmentation passes every other seeding clause, which is what makes this test mean something");
            Assert.True(frag.FrequencySeconds > AlertCadence.TierPeriodSeconds[AlertCadence.Hourly]);
            Assert.DoesNotContain(seedable, a => a.Id == "index_fragmentation");
        }

        // ── harness (the shape SpecialAlertPathNeverFiresTests established) ──

        private sealed class Harness : IDisposable
        {
            private readonly string _dir;
            private readonly liveQueriesCacheStore _cache;
            public AlertDefinitionService Definitions { get; }
            public AlertBaselineService Baseline { get; }

            private Harness(string dir, AlertDefinitionService definitions, liveQueriesCacheStore cache, AlertBaselineService baseline)
            {
                _dir = dir; Definitions = definitions; _cache = cache; Baseline = baseline;
            }

            public static Harness Create()
            {
                var dir = Path.Combine(Path.GetTempPath(), "sqlt-seed-term-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var defsPath = Path.Combine(dir, "alert-definitions.json");
                File.Copy(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"), defsPath);
                var definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath);

                var settings = new UserSettingsService(Path.Combine(dir, "user-settings.json"));
                settings.SetAlertBaselineEnabled(true);

                var cache = new liveQueriesCacheStore();
                SetField(cache, "_connectionString", "Data Source=" + Path.Combine(dir, "cache.db") + ";Mode=ReadWriteCreate;");
                InvokePrivate(cache, "InitializeSchema");

                var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance);
                SetField(connections, "_connections", new List<ServerConnection>
                {
                    new()
                    {
                        Id = Guid.NewGuid().ToString(),
                        ServerNames = DeadEndpoint,
                        UseWindowsAuthentication = true,
                        ConnectionTimeout = 2,
                        IsEnabled = true,
                    },
                });

                var baseline = new AlertBaselineService(
                    NullLogger<AlertBaselineService>.Instance, definitions, connections, cache, settings)
                { CommunityBuildForTests = false };   // the INV-N1 gate is tested elsewhere; here it stays open in community too
                return new Harness(dir, definitions, cache, baseline);
            }

            public System.Timers.Timer SeedTimer()
            {
                var f = typeof(AlertBaselineService).GetField("_seedTimer", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(f != null, "the harness drives _seedTimer; a rename must fail loudly");
                return (System.Timers.Timer)f!.GetValue(Baseline)!;
            }

            public Task RunSeedCycleAsync() => InvokeTask("RunSeedCycleAsync");
            public Task LoadSampleCountsAsync() => InvokeTask("LoadSampleCountsAsync");

            private Task InvokeTask(string name)
            {
                var m = typeof(AlertBaselineService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(m != null, "the harness calls " + name + "; a rename must fail loudly");
                return (Task)m!.Invoke(Baseline, null)!;
            }

            public int SampleCount(string alertId)
            {
                var counts = (System.Collections.Concurrent.ConcurrentDictionary<string, int>)typeof(AlertBaselineService)
                    .GetField("_sampleCounts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Baseline)!;
                return counts.TryGetValue((alertId + ":" + DeadEndpoint).ToLowerInvariant(), out var n) ? n : 0;
            }

            public async Task<long> StoredRowsAsync(string alertId)
            {
                using var db = _cache.CreateExternalConnection();
                await db.OpenAsync();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM alert_baseline_samples WHERE alert_id = @aid";
                cmd.Parameters.AddWithValue("@aid", alertId);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }

            public async Task InsertSamplesAsync(IEnumerable<(string AlertId, int N)> rows)
            {
                var now = DateTime.UtcNow;
                using var db = _cache.CreateExternalConnection();
                await db.OpenAsync();
                using var tx = db.BeginTransaction();
                foreach (var (alertId, n) in rows)
                    for (var i = 0; i < n; i++)
                    {
                        using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText =
                            "INSERT INTO alert_baseline_samples "
                            + "(alert_id, server_name, sampled_at, value, hour_of_day, day_of_week, fetched_at) "
                            + "VALUES (@aid, @srv, @sat, 1.0, 0, 0, @sat)";
                        cmd.Parameters.AddWithValue("@aid", alertId);
                        cmd.Parameters.AddWithValue("@srv", DeadEndpoint);
                        cmd.Parameters.AddWithValue("@sat", now.AddSeconds(-i).ToString("o"));
                        cmd.ExecuteNonQuery();
                    }
                tx.Commit();
            }

            public void Dispose()
            {
                Baseline.Dispose();
                _cache.Dispose();
                try { Directory.Delete(_dir, recursive: true); } catch { /* a locked sqlite file is not this test's verdict */ }
            }

            private static void SetField(object target, string field, object? value)
            {
                var f = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(f != null, "the harness sets " + field + "; a rename must fail loudly");
                f!.SetValue(target, value);
            }

            private static void InvokePrivate(object target, string method)
            {
                var m = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.True(m != null, "the harness calls " + method + "; a rename must fail loudly");
                m!.Invoke(target, null);
            }
        }
    }
}
