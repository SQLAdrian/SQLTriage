/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Puts the server settings a Full Diagnostics script may change back the way that script found them
    /// (C9.3, lane service-first-u8-stage2, ruling R4, 2026-10-10).
    ///
    /// <para><b>INVARIANT INV-8n.</b> A Full Diagnostics script that stops for any reason (normal end, cancel, timeout,
    /// exception, a KILL of its session), while SQLTriage runs and can reach the server, leaves each option in
    /// <see cref="Options"/> at the value it had before that script. <see cref="DiagnosticScriptRunner"/> calls
    /// <see cref="ReadAsync"/> before EVERY script and <see cref="RestoreAsync"/> in a finally inside its own try.
    /// Guards: <c>RawDiagnosticsRestoreOnCancelTests</c>, <c>RawDiagnosticsSettingGuardTests</c> (including
    /// <c>Every_shipped_sp_configure_option_is_guarded</c>, which reads every enabled shipped script with ScriptDom) and
    /// <c>DiagnosticScriptRunnerGuardWiringTests</c> (IL: the runner's state machine calls both methods).</para>
    ///
    /// <para><b>Mechanics (critic B-11).</b> The restore never uses the caller's CancellationToken and never the
    /// connection pool: <see cref="OpenNew"/> opens a NEW, unpooled SqlConnection under a 60-second token of its own.
    /// It first waits (at most 30 s) until the run's own session has no request left, because after an attention or a
    /// KILL the old request can still be rolling back; without VIEW SERVER STATE it waits a fixed 2 s and logs that.
    /// Each statement is <c>EXEC sys.sp_configure @configname = @n, @configvalue = @v; RECONFIGURE;</c> with both values
    /// BOUND, and the option names come only from <see cref="Options"/>, never from script text. Dependent options go
    /// back first; show advanced options is raised first when a dependent option must change while it is 0, and goes
    /// back to its own before-value last.</para>
    ///
    /// <para><b>It never throws.</b> A failed restore is logged at Error with the exact statement, journalled Failed on
    /// <see cref="AuditLogService.DdlSurfaces.RawDiagnosticsRestore"/>, and returned in <see cref="RestoreReport.Failures"/>
    /// for the runner to add to the script's result; it never replaces an exception already propagating.</para>
    ///
    /// <para><b>Residuals, stated.</b> An option someone else changed while the script ran is put back too. A pending
    /// value (configured but not RECONFIGUREd) is logged, not restored. Nothing restores if SQLTriage itself stops.</para>
    /// </summary>
    [SpConfigureSite(SpConfigureSiteKind.FixedLiteral, SpConfigureSiteProfile.Both, "declares Options: the three canonical names it reads and restores, never a name from script or operator text", Target = CensusMarkTarget.TypeInitializer)]
    public sealed class RawDiagnosticsSettingGuard
    {
        /// <summary>The guarded options, in RESTORE ORDER: the dependent (advanced) options first, show advanced options last.</summary>
        public static readonly IReadOnlyList<string> Options = new[] { "xp_cmdshell", "Ole Automation Procedures", ShowAdvancedOptions };

        public const string ShowAdvancedOptions = "show advanced options";

        /// <summary>The statement every restore sends, with @n and @v bound.</summary>
        public const string RestoreStatement = "EXEC sys.sp_configure @configname = @n, @configvalue = @v; RECONFIGURE;";

        internal const string ReadStatement =
            "SELECT name, CONVERT(INT, value) AS value, CONVERT(INT, value_in_use) AS value_in_use FROM sys.configurations "
            + "WHERE name IN (N'xp_cmdshell', N'Ole Automation Procedures', N'show advanced options');";

        internal const string WaitStatement =
            "SELECT CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 1 "
            + "THEN (SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @spid AND session_id <> @@SPID) ELSE -1 END;";

        private readonly string _masterConnectionString;
        private readonly string _server;
        private readonly ILogger? _logger;

        /// <summary>Test seam (critic B-11/B-13): opens a NEW connection. Default: an unpooled SqlConnection.</summary>
        internal Func<CancellationToken, Task<DbConnection>> OpenNew;

        internal TimeSpan RestoreBudget = TimeSpan.FromSeconds(60);
        internal TimeSpan SessionWaitMax = TimeSpan.FromSeconds(30);
        internal TimeSpan DeniedWait = TimeSpan.FromSeconds(2);
        internal TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

        public RawDiagnosticsSettingGuard(string masterConnectionString, string server, ILogger? logger = null)
        {
            _masterConnectionString = masterConnectionString;
            _server = server;
            _logger = logger;
            // Never the pool: a pooled physical connection can be the one a KILL just broke. ONE opener, shared with the
            // clean-up (critic C-10): MasterConnections.OpenUnpooledAsync.
            OpenNew = ct => MasterConnections.OpenUnpooledAsync(_masterConnectionString, ct);
        }

        /// <summary>Reads value and value_in_use of every option in <see cref="Options"/> on a NEW connection.</summary>
        public async Task<IReadOnlyDictionary<string, (int Value, int InUse)>> ReadAsync(CancellationToken ct)
        {
            await using var conn = await OpenNew(ct);
            if (conn is SqlConnection sql)
                await SqlSessionSafety.ApplyAsync(sql, readUncommitted: false, cancellationToken: ct);
            return await ReadOnAsync(conn, ct);
        }

        private static async Task<IReadOnlyDictionary<string, (int Value, int InUse)>> ReadOnAsync(DbConnection conn, CancellationToken ct)
        {
            var d = new Dictionary<string, (int Value, int InUse)>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = ReadStatement;
            cmd.CommandTimeout = 30;
            cmd.CommandType = CommandType.Text;
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                d[r.GetString(0)] = (Convert.ToInt32(r.GetValue(1)), Convert.ToInt32(r.GetValue(2)));
            return d;
        }

        /// <summary>One restore statement: the option and the value it is set to.</summary>
        public sealed record PlannedSet(string Option, int Value);

        /// <summary>
        /// The restore plan, pure. For each option whose value_in_use differs from before: raise show advanced options
        /// first when a dependent option must change and it is 0 now; restore the dependent options in
        /// <see cref="Options"/> order; restore show advanced options to its before-value LAST.
        /// </summary>
        [SpConfigureSite(SpConfigureSiteKind.FixedLiteral, SpConfigureSiteProfile.Both, "raises 'show advanced options' first and lowers it last; every other name comes from Options")]
        public static IReadOnlyList<PlannedSet> Plan(
            IReadOnlyDictionary<string, (int Value, int InUse)> before,
            IReadOnlyDictionary<string, (int Value, int InUse)> after)
        {
            var plan = new List<PlannedSet>();
            var dependents = Options.Where(o => o != ShowAdvancedOptions)
                .Where(o => before.ContainsKey(o) && after.ContainsKey(o) && before[o].InUse != after[o].InUse)
                .ToList();
            var saoKnown = before.ContainsKey(ShowAdvancedOptions) && after.ContainsKey(ShowAdvancedOptions);
            var saoNow = saoKnown ? after[ShowAdvancedOptions].InUse : 1;
            if (dependents.Count > 0 && saoNow == 0)
            {
                plan.Add(new PlannedSet(ShowAdvancedOptions, 1));
                saoNow = 1;
            }
            foreach (var o in dependents) plan.Add(new PlannedSet(o, before[o].InUse));
            if (saoKnown && saoNow != before[ShowAdvancedOptions].InUse)
                plan.Add(new PlannedSet(ShowAdvancedOptions, before[ShowAdvancedOptions].InUse));
            return plan;
        }

        /// <summary>What a restore did. <see cref="Failures"/> is empty when every needed statement succeeded.</summary>
        public sealed record RestoreReport(IReadOnlyList<PlannedSet> Restored, IReadOnlyList<string> Failures);

        /// <summary>
        /// Puts every option in <see cref="Options"/> back to its value in <paramref name="before"/>. Uses a NEW connection
        /// and its own 60 s token, never the caller's. Never throws.
        /// </summary>
        /// <param name="before">What <see cref="ReadAsync"/> returned before the script.</param>
        /// <param name="scriptName">The script, for the log line.</param>
        /// <param name="runSessionId">The run connection's @@SPID; the restore waits for its request to end. Null = unknown.</param>
        /// <param name="journal">Journals each statement on RawDiagnosticsRestore. Null = no journal in this host.</param>
        [SpConfigureSite(SpConfigureSiteKind.Downstream, SpConfigureSiteProfile.Both, "sends sp_configure with @configname bound to a name from Options only", Gate = "SQLTriage.Data.Services.RawDiagnosticsSettingGuard..cctor")]
        public async Task<RestoreReport> RestoreAsync(
            IReadOnlyDictionary<string, (int Value, int InUse)> before, string scriptName, int? runSessionId, DdlJournal? journal)
        {
            var restored = new List<PlannedSet>();
            var failures = new List<string>();
            try
            {
                using var cts = new CancellationTokenSource(RestoreBudget);
                var ct = cts.Token;
                await using var conn = await OpenNew(ct);
                if (conn is SqlConnection sql)
                    await SqlSessionSafety.ApplyAsync(sql, readUncommitted: false, cancellationToken: ct);

                await WaitForRunSessionAsync(conn, runSessionId, ct);

                var after = await ReadOnAsync(conn, ct);
                foreach (var o in Options)
                    if (after.TryGetValue(o, out var a) && a.Value != a.InUse)
                        _logger?.LogWarning("[FullAudit] {Option} has a pending value {Value} (in use {InUse}) after {Script} on {Server}; a pending value is logged, not restored",
                            o, a.Value, a.InUse, scriptName, LogAnon.S(_server));

                foreach (var step in Plan(before, after))
                {
                    var journalled = $"{RestoreStatement} -- @n = N'{step.Option}', @v = {step.Value}";
                    journal?.RecordAttempt(AuditLogService.DdlSurfaces.RawDiagnosticsRestore, "restore", _server, journalled,
                        $"after {scriptName}");
                    try
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = RestoreStatement;
                        cmd.CommandTimeout = 30;
                        cmd.CommandType = CommandType.Text;
                        AddParameter(cmd, "@n", step.Option);
                        AddParameter(cmd, "@v", step.Value);
                        await cmd.ExecuteNonQueryAsync(ct);
                        restored.Add(step);
                        _logger?.LogInformation("[FullAudit] restored {Option} to {Value} after {Script} on {Server}",
                            step.Option, step.Value, scriptName, LogAnon.S(_server));
                        if (journal is not null)
                            await journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.RawDiagnosticsRestore, "restore", _server,
                                journalled, AuditLogService.DdlOutcomes.Succeeded);
                    }
                    catch (Exception ex)
                    {
                        var exSafe = SafeErrorText.ForResult(ex, _logger); // INV-RA: one log reference for this failure
                        var msg = $"Could not restore '{step.Option}' to {step.Value} on {_server} after {scriptName}. Run it by hand: "
                                  + $"EXEC sys.sp_configure N'{step.Option}', {step.Value}; RECONFIGURE; ({exSafe})";
                        failures.Add(msg);
                        _logger?.LogError(ex, "[FullAudit] restore FAILED: {Statement}", journalled);
                        if (journal is not null)
                            await journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.RawDiagnosticsRestore, "restore", _server,
                                journalled, AuditLogService.DdlOutcomes.Failed, exSafe);
                    }
                }
            }
            catch (Exception ex)
            {
                // Could not connect or read: nothing was restored, and the operator must check by hand.
                var names = string.Join(", ", Options.Select(o => "'" + o + "'"));
                var msg = $"Could not check the server settings on {_server} after {scriptName} ({SafeErrorText.ForResult(ex, _logger)}). Check them by hand: "
                          + $"SELECT name, value_in_use FROM sys.configurations WHERE name IN ({names});";
                failures.Add(msg);
                _logger?.LogError(ex, "[FullAudit] restore FAILED before any statement, after {Script} on {Server}: nothing was restored",
                    scriptName, LogAnon.S(_server));
            }
            return new RestoreReport(restored, failures);
        }

        private async Task WaitForRunSessionAsync(DbConnection conn, int? runSessionId, CancellationToken ct)
        {
            if (runSessionId is not { } spid)
            {
                await Task.Delay(DeniedWait, ct);
                return;
            }
            var deadline = DateTime.UtcNow + SessionWaitMax;
            while (true)
            {
                int n;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = WaitStatement;
                    cmd.CommandTimeout = 30;
                    cmd.CommandType = CommandType.Text;
                    AddParameter(cmd, "@spid", spid);
                    n = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
                }
                if (n == 0) return;
                if (n < 0)
                {
                    _logger?.LogInformation("[FullAudit] no VIEW SERVER STATE on {Server}: waiting a fixed {Ms} ms before reading the settings",
                        LogAnon.S(_server), (int)DeniedWait.TotalMilliseconds);
                    await Task.Delay(DeniedWait, ct);
                    return;
                }
                if (DateTime.UtcNow >= deadline)
                {
                    _logger?.LogWarning("[FullAudit] session {Spid} on {Server} still has a request after {S} s; restoring anyway",
                        spid, LogAnon.S(_server), (int)SessionWaitMax.TotalSeconds);
                    return;
                }
                await Task.Delay(PollInterval, ct);
            }
        }

        private static void AddParameter(DbCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            cmd.Parameters.Add(p);
        }
    }
}
