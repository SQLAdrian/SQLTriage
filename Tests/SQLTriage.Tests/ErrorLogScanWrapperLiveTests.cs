/* In the name of God, the Merciful, the Compassionate */

// ── lane minpriv-doc-errorlog-wrapper, 2026-10-08: the error-log alerts' two paths, AGAINST REAL SERVERS ──
//
// WHAT THIS PROVES. It runs exactly the text ScanErrorLogAsync runs - SqlSessionSafety.DefaultPrefix +
// AlertEvaluationService.ExecutedTextFor(alert), for every shipped error_log_scan alert - through the
// app's own Microsoft.Data.SqlClient with the handler's CommandTimeout of 15 s, and proves that each path
// RUNS and that a refused login is REFUSED loudly:
//   (a) as the Windows sysadmin (HAS_PERMS_BY_NAME on xp_readerrorlog = 1): it returns a number;
//   (b) as sqlt_novad, which holds VIEW SERVER STATE (HAS_PERMS_BY_NAME = 0, so the sys.sp_readerrorlog
//       branch runs): it returns a number, with no exception;
//   (c) as sqlt_plain, which does not: it throws SqlException 27219, so the handler fails closed and the
//       alert reads Unknown, never a false zero;
//   (d) control: the PRE-LANE text as sqlt_novad throws 229, the refusal this lane routes around (error_log_fatal's
//       control carries the 2026-10-09 colon-form final count; it still calls xp_readerrorlog, so 229 holds).
//
// WHAT IT DOES NOT PROVE. On the local rigs (a) and (b) return 0, because the current logs hold no
// matching line inside the five-minute window. So this test does not show that the two paths COUNT the
// evidence/minpriv-doc-errorlog-wrapper-2026-10-08/probe/: 632 windows placed at log-line edges). The
// statement's shape is ErrorLogScanWrapperCensusTests.
//
// INVOCATION. Inert unless armed: set ERRORLOGWRAPPER_LIVE_INSTANCES to a semicolon-separated list of
// instances reachable with WINDOWS authentication by a sysadmin, e.g.
//     ERRORLOGWRAPPER_LIVE_INSTANCES=lpc:MSI\NEW2022;lpc:MSI\OLD2017
// Each instance must ALREADY have the SQL logins sqlt_novad (VIEW SERVER STATE) and sqlt_plain (no VIEW
// SERVER STATE); this test creates and alters nothing. Read-only: error-log reads, HAS_PERMS_BY_NAME and
// EXECUTE AS LOGIN / REVERT, on Pooling=false connections (AlertCorrectnessLive.ConnectionString), so no
// impersonated session is returned to a pool. One [LiveFact] per case, each looping over instances x ids and
// collecting every failure before one assert (no [Theory]: there is no Theory skip gate).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public class ErrorLogScanWrapperLiveTests
    {
        internal const string InstancesVar = "ERRORLOGWRAPPER_LIVE_INSTANCES";
        internal const string WithViewServerState = "sqlt_novad";
        internal const string WithoutViewServerState = "sqlt_plain";
        internal const int HandlerCommandTimeoutSeconds = 15;   // ScanErrorLogAsync's CommandTimeout

        private const string XpPermission =
            "SELECT HAS_PERMS_BY_NAME(N'master.sys.xp_readerrorlog', N'OBJECT', N'EXECUTE')";

        private readonly ITestOutputHelper _out;
        public ErrorLogScanWrapperLiveTests(ITestOutputHelper output) => _out = output;

        [LiveFact(InstancesVar)]
        public async Task A_sysadmin_reads_through_xp_readerrorlog_and_gets_a_number()
        {
            var instances = Instances(LiveFactAttribute.RequireArmed(InstancesVar));
            var failures = new List<string>();
            foreach (var instance in instances)
            {
                await ExpectPermissionAsync(instance, null, 1, "(a)", failures);
                foreach (var id in Ids())
                    await ExpectNumberAsync(instance, null, Shipped(id), $"(a) {instance} {id} as sysadmin", failures);
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        [LiveFact(InstancesVar)]
        public async Task B_view_server_state_login_reads_through_sp_readerrorlog_and_gets_a_number()
        {
            var instances = Instances(LiveFactAttribute.RequireArmed(InstancesVar));
            var failures = new List<string>();
            foreach (var instance in instances)
            {
                await ExpectPermissionAsync(instance, WithViewServerState, 0, "(b)", failures);
                foreach (var id in Ids())
                    await ExpectNumberAsync(instance, WithViewServerState, Shipped(id), $"(b) {instance} {id} as {WithViewServerState}", failures);
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        [LiveFact(InstancesVar)]
        public async Task C_login_without_view_server_state_is_refused_with_27219_never_a_false_zero()
        {
            var instances = Instances(LiveFactAttribute.RequireArmed(InstancesVar));
            var failures = new List<string>();
            foreach (var instance in instances)
                foreach (var id in Ids())
                    await ExpectRefusalAsync(instance, WithoutViewServerState, Shipped(id), 27219, $"(c) {instance} {id} as {WithoutViewServerState}", failures);
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        [LiveFact(InstancesVar)]
        public async Task D_control_the_pre_lane_text_is_refused_with_229_for_a_view_server_state_login()
        {
            var instances = Instances(LiveFactAttribute.RequireArmed(InstancesVar));
            var failures = new List<string>();
            foreach (var instance in instances)
                foreach (var id in Ids())
                {
                    var old = ErrorLogScanWrapperCensusTests.OldText(id);
                    if (old == null) { failures.Add($"(d) {id}: no pre-lane text pinned in ErrorLogScanWrapperCensusTests.OldText"); continue; }
                    await ExpectRefusalAsync(instance, WithViewServerState, old, 229, $"(d) {instance} {id} pre-lane text as {WithViewServerState}", failures);
                }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        // ── helpers ─────────────────────────────────────────────────────────────────────────────────

        private static string[] Instances(string armed)
        {
            var list = armed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.NotEmpty(list);
            return list;
        }

        private static List<string> Ids()
        {
            var ids = ErrorLogScanWrapperCensusTests.ShippedErrorLogScanIds();
            Assert.NotEmpty(ids);
            return ids;
        }

        private static string Shipped(string id)
        {
            var sql = ErrorLogScanWrapperCensusTests.ShippedScanSql(id);
            Assert.NotNull(sql);
            return sql!;
        }

        /// <summary>DefaultPrefix, then (when <paramref name="login"/> is set) EXECUTE AS LOGIN, then the
        /// statement, then REVERT. The connection is not pooled, so nothing impersonated outlives it.</summary>
        private static string Batch(string? login, string statement) =>
            login == null
                ? SqlSessionSafety.DefaultPrefix + statement
                : SqlSessionSafety.DefaultPrefix + $"EXECUTE AS LOGIN = N'{login}';\n" + statement + ";\nREVERT;";

        private static async Task<(object? Value, SqlException? Error)> ScalarAsync(string instance, string batch)
        {
            await using var conn = new SqlConnection(AlertCorrectnessLive.ConnectionString(instance));
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(batch, conn) { CommandTimeout = HandlerCommandTimeoutSeconds };
            try
            {
                return (await cmd.ExecuteScalarAsync(), null);
            }
            catch (SqlException ex)
            {
                return (null, ex);
            }
        }

        private async Task ExpectPermissionAsync(string instance, string? login, int expected, string label, List<string> failures)
        {
            var (value, error) = await ScalarAsync(instance, Batch(login, XpPermission));
            var who = login ?? "the Windows login";
            _out.WriteLine($"{label} {instance} HAS_PERMS_BY_NAME(xp_readerrorlog, EXECUTE) as {who}: {(error == null ? value : "SqlException " + AlertCorrectnessLive.Describe(error))}");
            if (error != null || value is not int got || got != expected)
                failures.Add($"{label} {instance}: HAS_PERMS_BY_NAME on xp_readerrorlog as {who} is {(error == null ? value : AlertCorrectnessLive.Describe(error))}, expected {expected}, so this case would not exercise the path it names");
        }

        private async Task ExpectNumberAsync(string instance, string? login, string statement, string label, List<string> failures)
        {
            var (value, error) = await ScalarAsync(instance, Batch(login, statement));
            _out.WriteLine($"{label}: {(error == null ? "value=" + value : "SqlException " + AlertCorrectnessLive.Describe(error))}");
            if (error != null)
                failures.Add($"{label}: threw SqlException {AlertCorrectnessLive.Describe(error)} ({error.Message}); expected a count");
            else if (value is not int)
                failures.Add($"{label}: returned [{value ?? "null"}] ({value?.GetType().Name ?? "no value"}); expected an int count");
        }

        private async Task ExpectRefusalAsync(string instance, string login, string statement, int expectedNumber, string label, List<string> failures)
        {
            var (value, error) = await ScalarAsync(instance, Batch(login, statement));
            _out.WriteLine($"{label}: {(error == null ? "NO EXCEPTION, value=" + value : "SqlException " + AlertCorrectnessLive.Describe(error))}");
            if (error == null)
                failures.Add($"{label}: returned [{value ?? "null"}] with no exception; expected SqlException {expectedNumber}. A refused read that returns a value is a FALSE reading.");
            else if (error.Number != expectedNumber)
                failures.Add($"{label}: threw SqlException {AlertCorrectnessLive.Describe(error)} ({error.Message}); expected number {expectedNumber}");
        }
    }
}
