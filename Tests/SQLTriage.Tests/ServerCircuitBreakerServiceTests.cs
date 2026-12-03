/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public class ServerCircuitBreakerServiceTests : IDisposable
    {
        private readonly string _auditDir;

        public ServerCircuitBreakerServiceTests()
        {
            _auditDir = Path.Combine(Path.GetTempPath(), "cbsvc-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_auditDir);
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_auditDir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(_auditDir, recursive: true);
            }
            catch { /* test cleanup; ignore */ }
        }

        private AuditLogService NewAudit() => new(_auditDir, startFlushTimer: false);

        private ServerCircuitBreakerService NewBreaker(AuditLogService? audit = null)
            => new(NullLogger<ServerCircuitBreakerService>.Instance, audit);

        // ── Lane small-followups-0924 (item 1, SMALL-D1 = A): the OPENED line's retry time says UTC ──
        // NextRetryAt is DateTime.UtcNow + back-off. The line printed it as "HH:mm:ss" with no zone, beside
        // a log stamp in local time (PROVED live 2026-09-24: "Next retry at 11:24:09" on a +12:00 line).

        [Fact]
        public void The_opened_line_labels_its_retry_time_UTC_and_it_is_the_UTC_retry_time()
        {
            var logger = new RetryCapturingLogger();
            var svc = new ServerCircuitBreakerService(logger, null);

            svc.RecordFailure("srv-utc", NoAnswer);
            svc.RecordFailure("srv-utc", NoAnswer);
            svc.RecordFailure("srv-utc", NoAnswer);

            var opened = Assert.Single(logger.Lines, l => l.Text.Contains("circuit OPENED", StringComparison.Ordinal));
            var retryText = Assert.IsType<string>(opened.NextRetry);

            var states = (IDictionary)typeof(ServerCircuitBreakerService)
                .GetField("_states", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(svc)!;
            var state = states["srv-utc"]!;
            var nextRetryAt = (DateTime)state.GetType().GetProperty("NextRetryAt")!.GetValue(state)!;
            Assert.Equal(DateTimeKind.Utc, nextRetryAt.Kind);

            Assert.EndsWith(" UTC", retryText, StringComparison.Ordinal);
            Assert.Equal(nextRetryAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC", retryText);
            Assert.Contains("Next retry at " + retryText, opened.Text, StringComparison.Ordinal);
        }

        private sealed class RetryCapturingLogger : ILogger<ServerCircuitBreakerService>
        {
            public List<(string Text, object? NextRetry)> Lines { get; } = new();

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state)!;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                object? retry = null;
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                    retry = pairs.FirstOrDefault(p => p.Key == "NextRetry").Value;
                lock (Lines) Lines.Add((formatter(state, exception), retry));
            }
        }

        // Invariant B (2026-09-19): every failure carries its cause. These tests are about the
        // back-off schedule, so the cause is a real no-answer: a transport error at severity 20.
        private static readonly Exception NoAnswer = ServerAnswerClassifierTests.MakeSqlException((11001, 20));

        // ── T3: after 3 failures, ShouldAttempt returns false ───────────

        [Fact]
        public void AfterThreeFailures_ShouldAttemptReturnsFalse()
        {
            // Arrange
            var svc = NewBreaker();

            // Act: record 3 consecutive failures (threshold for 60-second back-off)
            svc.RecordFailure("srv1", NoAnswer);
            svc.RecordFailure("srv1", NoAnswer);
            svc.RecordFailure("srv1", NoAnswer);

            // Assert: circuit is open — attempt should be suppressed
            Assert.False(svc.ShouldAttempt("srv1"),
                "ShouldAttempt should return false when circuit is open after 3 failures.");
        }

        [Fact]
        public void AfterThreeFailures_NewServer_IsNotAffected()
        {
            // Arrange
            var svc = NewBreaker();
            svc.RecordFailure("srv1", NoAnswer);
            svc.RecordFailure("srv1", NoAnswer);
            svc.RecordFailure("srv1", NoAnswer);

            // Assert: a different server is unaffected
            Assert.True(svc.ShouldAttempt("srv2"),
                "Circuit breaker for srv1 should not block a different server.");
        }

        // ── T4: recovery emits ServerCircuitClosed audit entry ──────────

        [Fact]
        public void RecordSuccess_AfterOpenCircuit_EmitsCircuitClosedAuditEntry()
        {
            // Arrange: drive circuit fully open (threshold == 10 failures for the RecordSuccess
            // "wasOpen" check, which tests ConsecutiveFailures >= BackOffSchedule[^1].Threshold).
            using var audit = NewAudit();
            var svc = NewBreaker(audit);

            // Back-off schedule: threshold 10 → 30 min. Must reach ConsecutiveFailures >= 10
            // for RecordSuccess to treat the circuit as "was open" and emit CircuitClosed.
            for (int i = 0; i < 10; i++)
                svc.RecordFailure("srv1", NoAnswer);

            Assert.False(svc.ShouldAttempt("srv1"), "Circuit should be open after 10 failures.");

            // Act: record a success — circuit should close
            svc.RecordSuccess("srv1");

            // Flush audit so entries are on disk
            audit.Flush();

            // Assert: ShouldAttempt is now true (circuit closed, counter reset)
            Assert.True(svc.ShouldAttempt("srv1"), "ShouldAttempt should return true after RecordSuccess.");

            // Assert: exactly one ServerCircuitClosed entry in the audit log
            var entries = audit.ReadEntries(
                DateTime.UtcNow.AddMinutes(-5),
                DateTime.UtcNow.AddMinutes(5),
                filterType: AuditEventType.ServerCircuitClosed).Entries;

            Assert.Single(entries);
            Assert.Equal("srv1", entries[0].Details["Server"]);
        }
    }
}
