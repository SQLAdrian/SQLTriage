/* In the name of God, the Merciful, the Compassionate */

// INVARIANT (lane autogrow-alerts-never-fire, 2026-10-15): AN AUTOGROW ALERT THAT CANNOT READ THE DEFAULT TRACE READS
// UNKNOWN WITH THE REASON, NEVER A COUNT OF 0 AND NEVER OK. data_file_autogrow, log_file_autogrow and tempdb_autogrow
// read sys.fn_trace_gettable over the default trace (Adrian's ruling 2026-10-14 22:31). Each opens with two plain
// top-level guards, reviewed on AlertDatabaseVisibilityGuardCensusTests.ReviewedThrows:
//   THROW 50006  the login lacks ALTER TRACE (without the guard the server raises Msg 8189, which names no fix);
//   THROW 50007  no default trace is running (server option default trace enabled = 0), where the count would be 0 for ever.
// No engine change: a THROW numbered 50000 or above reaches the standard SqlException catch in
// AlertEvaluationService.EvaluateAlertOnServerAsync, which records an evaluation failure ("SqlException: <message>",
// the wall reads Unknown), stamps no measurement clock, and ServerAnswerClassifier reads it as "the server answered",
// so the circuit breaker does not count it.
//
// UNIT AXIS: no server. The SqlException is REAL, built through SqlClient's own internal factory by
// IntegrityUnreadableIsUnknownTests.ThrowAsTheServerRaisesIt, with the number, severity 16 and the message read off the
// SHIPPED query's parse tree (ScriptDom), so this test follows the copy rather than restating it. The live SQL proof of
// both THROWs (a login without ALTER TRACE, and the is_default predicate forced false) is in the lane's evidence (L3, L4).

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class DefaultTraceUnreadableIsUnknownTests : IDisposable
    {
        private readonly string _dir;
        private readonly ITestOutputHelper _out;

        internal static readonly string[] AutogrowAlerts = { "data_file_autogrow", "log_file_autogrow", "tempdb_autogrow" };

        public DefaultTraceUnreadableIsUnknownTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "default-trace-unreadable-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        public static IEnumerable<object[]> Rows() =>
            AutogrowAlerts.SelectMany(id => new[] { new object[] { id, 50006 }, new object[] { id, 50007 } });

        private AlertDefinitionService ShippedDefinitionsCopy()
        {
            var local = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-alert-definitions.json");
            File.Copy(ShippedConfig.Path("alert-definitions.json"), local);
            return new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, local);
        }

        /// <summary>The message of the ONE top-level THROW <paramref name="number"/> in the shipped query, read off its
        /// parse tree. Asserts there is exactly one, that it is a plain top-level IF ... THROW (the reviewed shape, not
        /// the nested EngineEdition shape of G1/G2/G4), and that it sits before the final SELECT, so no value is computed
        /// on the unreadable path.</summary>
        internal static string ShippedThrowMessage(AlertDefinition alert, int number)
        {
            var script = AlertQueryCensusSource.Parse(alert.Query, out var errors);
            Assert.True(script != null && errors.Count == 0,
                $"{alert.Id}: the shipped query does not parse ({string.Join("; ", errors.Select(e => e.Message))}). CHECK: Config/alert-definitions.json.");
            var statements = script!.Batches.SelectMany(b => b.Statements).ToList();
            var guards = statements
                .Select((s, i) => (Index: i, Throw: s is IfStatement { ElseStatement: null, ThenStatement: ThrowStatement t } ? t : null))
                .Where(x => x.Throw?.ErrorNumber is IntegerLiteral lit && lit.Value == number.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .ToList();
            Assert.True(guards.Count == 1,
                $"{alert.Id}: expected exactly one top-level IF ... THROW {number}, found {guards.Count}. CHECK: the guards at the start of the "
                + "query in Config/alert-definitions.json against this lane's brief (50006 = no ALTER TRACE, 50007 = no default trace).");
            var lastSelect = statements.FindLastIndex(s => s is SelectStatement);
            Assert.True(lastSelect > guards[0].Index,
                $"{alert.Id}: THROW {number} is not before the final SELECT, so a value could be computed on the unreadable path. CHECK: statement order.");
            var message = guards[0].Throw!.Message as StringLiteral;
            Assert.True(message != null && !string.IsNullOrWhiteSpace(message.Value), $"{alert.Id}: THROW {number} carries no literal message.");
            return message!.Value;
        }

        private AlertEvaluationService NewEngine(AlertDefinitionService defs, ServerCircuitBreakerService breaker)
        {
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance);
            var channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates);
            var svc = new AlertEvaluationService(
                NullLogger<AlertEvaluationService>.Instance, defs,
                new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
                new AlertingService(NullLogger<AlertingService>.Instance),
                new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
                new ToastBroadcast(), channels, new liveQueriesCacheStore(), new IntegrityUnreadableIsUnknownTests.InlineOrchestrator(),
                breaker: breaker,
                evalFailureStorePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-eval-failures.json"));
            svc.DryRun = true;
            return svc;
        }

        /// <summary>Whether the engine stamped a measurement for this alert on this server (a completed cycle does; a
        /// thrown one must not). Read from the private clock, the same reflection pattern as the breaker reader in
        /// IntegrityUnreadableIsUnknownTests.</summary>
        private static bool MeasurementStamped(AlertEvaluationService svc, string alertId, string server)
        {
            var clock = typeof(AlertEvaluationService).GetField("_lastServerEvaluation", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(svc) as IDictionary;
            Assert.True(clock != null, "AlertEvaluationService no longer has _lastServerEvaluation; CHECK this reader.");
            return clock!.Contains(AlertEvaluationService.StateKey(alertId, server));
        }

        [Theory]
        [MemberData(nameof(Rows))]
        public async Task A_default_trace_guard_reads_Unknown_with_its_reason_never_0_and_never_Ok(string alertId, int number)
        {
            var defs = ShippedDefinitionsCopy();
            var alert = defs.GetAlert(alertId)!;
            Assert.True(alert != null && alert.Enabled, alertId + " is not an enabled shipped alert.");
            alert.AlwaysAlert = true;   // an operational window in the test tree must not suppress anything
            var message = ShippedThrowMessage(alert, number);
            var server = "default-trace-" + number + "-" + Guid.NewGuid().ToString("N")[..6];
            var breaker = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
            using var svc = NewEngine(defs, breaker);
            var connection = new ServerConnection { Id = Guid.NewGuid().ToString(), ServerNames = server, UseWindowsAuthentication = true, IsEnabled = true };
            svc.StandardQueryOverrideForTests = (_, _) => throw IntegrityUnreadableIsUnknownTests.ThrowAsTheServerRaisesIt(number, 16, message);

            for (var i = 0; i < 3; i++)
                await svc.ThrottledEvaluateAsync(alert, connection, server, new AlertGlobalDefaults(), CancellationToken.None);

            var failure = svc.EvaluationFailures.FirstOrDefault(f => f.AlertId == alertId && string.Equals(f.ServerName, server, StringComparison.OrdinalIgnoreCase));
            var stamped = MeasurementStamped(svc, alertId, server);
            var active = svc.ActiveAlerts.Any(a => a.AlertId == alertId && a.ServerName == server);
            _out.WriteLine($"{alertId} THROW {number}: unknown={svc.HasEvaluationFailure(server)} reason='{failure?.ErrorSummary ?? "(none)"}' "
                + $"measured={stamped} active={active} breakerShouldAttempt={breaker.ShouldAttempt(server)}");

            Assert.True(failure != null && failure.ErrorSummary == "SqlException: " + message,
                $"{alertId}: expected an evaluation failure (Unknown) reading 'SqlException: {message}', got '{failure?.ErrorSummary ?? "(none)"}'. "
                + "CHECK: the SqlException catch in AlertEvaluationService.EvaluateAlertOnServerAsync and DescribeEvaluationFailure.");
            Assert.True(svc.HasEvaluationFailure(server), alertId + ": the server does not read Unknown.");
            Assert.False(stamped, $"{alertId}: a cycle that threw {number} stamped a measurement, so the wall could read it as a value (0 / Ok).");
            Assert.False(active, $"{alertId}: a cycle that threw {number} fired the alert.");
            Assert.True(breaker.ShouldAttempt(server), $"{alertId}: the breaker counted THROW {number} as a no-answer. CHECK: ServerAnswerClassifier.");
        }

        /// <summary>CONTROL for the absences above: the same harness, the same alerts, answering 0 (no growth) records NO
        /// failure and DOES stamp a measurement (that is Ok), and answering 1 fires. So "no stamp, a failure" on the THROW
        /// rows is a measurement of the guard path, not the silence of an unwired harness.</summary>
        [Theory]
        [InlineData("data_file_autogrow")]
        [InlineData("log_file_autogrow")]
        [InlineData("tempdb_autogrow")]
        public async Task Control_the_same_harness_reads_0_as_Ok_and_1_as_fired(string alertId)
        {
            var defs = ShippedDefinitionsCopy();
            var alert = defs.GetAlert(alertId)!;
            alert.AlwaysAlert = true;
            var connection0 = "default-trace-ok-" + Guid.NewGuid().ToString("N")[..6];
            var connection1 = "default-trace-fire-" + Guid.NewGuid().ToString("N")[..6];
            var breaker = new ServerCircuitBreakerService(NullLogger<ServerCircuitBreakerService>.Instance, audit: null);
            using var svc = NewEngine(defs, breaker);

            object? answer = 0;
            svc.StandardQueryOverrideForTests = (_, _) => Task.FromResult(answer);
            await svc.ThrottledEvaluateAsync(alert, new ServerConnection { Id = Guid.NewGuid().ToString(), ServerNames = connection0, UseWindowsAuthentication = true, IsEnabled = true },
                connection0, new AlertGlobalDefaults(), CancellationToken.None);
            answer = 1;
            await svc.ThrottledEvaluateAsync(alert, new ServerConnection { Id = Guid.NewGuid().ToString(), ServerNames = connection1, UseWindowsAuthentication = true, IsEnabled = true },
                connection1, new AlertGlobalDefaults(), CancellationToken.None);

            Assert.False(svc.HasEvaluationFailure(connection0), $"CONTROL FAILED: {alertId} answering 0 recorded an evaluation failure.");
            Assert.True(MeasurementStamped(svc, alertId, connection0), $"CONTROL FAILED: {alertId} answering 0 stamped no measurement, so the THROW rows' 'no stamp' proves nothing.");
            Assert.False(svc.ActiveAlerts.Any(a => a.AlertId == alertId && a.ServerName == connection0), $"CONTROL FAILED: {alertId} fired on 0.");
            Assert.True(svc.ActiveAlerts.Any(a => a.AlertId == alertId && a.ServerName == connection1), $"CONTROL FAILED: {alertId} did not fire on 1 growth event.");
        }
    }
}
