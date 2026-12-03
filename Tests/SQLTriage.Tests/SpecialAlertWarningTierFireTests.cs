/* In the name of God, the Merciful, the Compassionate */

//
// The special path's "Alert fired:" line must name the threshold of the tier that FIRED. L0's gate proved
// that a reassignment which always names the CRITICAL threshold stays green on every existing pin (its
// mutation G5, evidence/alert-learning-L0-2026-09-27/stageB/gate/lc-3/mut-G5-red.trx), because every pin
// fired either an alert with no critical threshold or one that crossed it. This is the missing case: a
// Warning-tier fire on an alert that HAS a critical threshold, so the two thresholds differ and the line
// can only be right by naming the warning one.
//
// HARNESS: copied from SpecialAlertFireIsVisibleTests (ThresholdSuffix, PinnedSpecial, BuildEngine,
// DeadEndpoint, LevelCapturingLogger, and the InlineOrchestrator BuildEngine needs) at 2f1fc412. Copied, not
// shared: that class belongs to lane alert-learning-L0 and U2 does not edit it.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests
{
    public class SpecialAlertWarningTierFireTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly ITestOutputHelper _out;

        public SpecialAlertWarningTierFireTests(ITestOutputHelper output)
        {
            _out = output;
            _tempDir = Path.Combine(Path.GetTempPath(), "special-warning-tier-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
        }

        /// <summary>
        /// Declared severity Warning (a declared-Critical alert is lifted to Critical by r1-07, which would
        /// hide the tier), greater_than, thresholds Warning 0 and Critical 1. The dead endpoint measures 1,
        /// and 1 &gt; 1 is false, so the WARNING tier fired. The line must say <c>threshold: 0</c>.
        /// </summary>
        [Fact]
        public async Task AWarningFireOnAnAlertWithACriticalThreshold_namesTheWarningThreshold()
        {
            var log = new LevelCapturingLogger();
            var (connection, deadEndpoint) = DeadEndpoint();
            using var svc = BuildEngine(log);
            svc.DryRun = true;

            var alert = PinnedSpecial();
            alert.Id = "pinned_special_warning_tier";
            alert.Name = "Pinned Special Warning Tier";
            alert.Severity = "Warning";
            alert.Thresholds = new AlertThresholds { Warning = 0, Critical = 1 };

            await svc.EvaluateSpecialAlertAsync(alert, connection, deadEndpoint, new AlertGlobalDefaults());

            var state = Assert.Single(svc.ActiveAlerts);
            Assert.True(state.LastValue == 1, $"HARNESS: the dead endpoint must measure 1 (it measured {state.LastValue})");
            Assert.Equal("Warning", state.Severity);
            Assert.Equal("FixedThreshold", state.BasisKind);
            Assert.NotNull(state.ThresholdValue);
            Assert.True(state.ThresholdValue!.Value == 0, $"the stored threshold must be the warning 0, not {state.ThresholdValue}");

            var fired = Assert.Single(log.At(LogLevel.Warning).Where(IsFireLine));
            _out.WriteLine(fired);
            Assert.Equal(
                string.Format(CultureInfo.InvariantCulture,
                    "Alert fired: {0} on {1} ({2}) - value: {3} - basis: {4}{5} [DRY RUN]",
                    state.AlertName, LogAnon.S(deadEndpoint), state.Severity, state.LastValue,
                    state.BasisKind, ThresholdSuffix(state)),
                fired);
            Assert.EndsWith(" - value: 1 - basis: FixedThreshold, threshold: 0 [DRY RUN]", fired, StringComparison.Ordinal);
            Assert.DoesNotContain("threshold: 1", fired, StringComparison.Ordinal);
        }

        // ── HARNESS (copied, see the header) ─────────────────────────────────────────

        private static bool IsFireLine(string text) =>
            text.StartsWith("Alert fired:", StringComparison.Ordinal);

        private static string ThresholdSuffix(AlertState state) =>
            state.ThresholdValue is double t ? ", threshold: " + t.ToString(CultureInfo.InvariantCulture) : "";

        private static AlertDefinition PinnedSpecial() => new()
        {
            Id = "pinned_special_fire",
            Name = "Pinned Special Fire",
            QueryMode = "connectivity_check",
            Operator = "greater_than",
            Thresholds = new AlertThresholds { Warning = 0 },
            Severity = "Critical",
        };

        private AlertEvaluationService BuildEngine(ILogger<AlertEvaluationService> logger)
        {
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance);
            var channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates);

            return new AlertEvaluationService(
                logger,
                new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance),
                new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
                new AlertingService(NullLogger<AlertingService>.Instance),
                new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                new ToastBroadcast(),
                channels,
                new liveQueriesCacheStore(),
                new InlineOrchestrator(),
                evalFailureStorePath: Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".json"));
        }

        private static (ServerConnection, string) DeadEndpoint()
        {
            const string deadEndpoint = "127.0.0.1,1"; // nothing listens here: refused immediately
            var connection = new ServerConnection
            {
                Id = Guid.NewGuid().ToString(),
                ServerNames = deadEndpoint,
                UseWindowsAuthentication = true,
                ConnectionTimeout = 2,
                IsEnabled = true,
            };
            return (connection, deadEndpoint);
        }

        private sealed class LevelCapturingLogger : ILogger<AlertEvaluationService>
        {
            private readonly List<(LogLevel Level, string Text)> _lines = new();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scope.Instance;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
            }

            public List<string> At(LogLevel level)
            {
                lock (_lines) return _lines.Where(l => l.Level == level).Select(l => l.Text).ToList();
            }

            private sealed class Scope : IDisposable
            {
                public static readonly Scope Instance = new();
                public void Dispose() { }
            }
        }

        private sealed class InlineOrchestrator : IQueryOrchestrator
        {
            public async Task<QueryResult> EnqueueAsync(
                QueryRequest request, QueryPriority priority, CancellationToken cancellationToken = default)
            {
                try
                {
                    await request.Work(cancellationToken);
                    return new QueryResult { QueryId = request.QueryId, Success = true };
                }
                catch (Exception ex)
                {
                    return new QueryResult { QueryId = request.QueryId, Success = false, Exception = ex };
                }
            }

            public Task<OrchestratorHealth> GetHealthAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(new OrchestratorHealth());
            public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(new OrchestratorMetrics());
            public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
            public void Start() { }
            public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
