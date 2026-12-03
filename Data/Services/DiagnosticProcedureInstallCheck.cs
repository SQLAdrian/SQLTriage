/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>A procedure a script installs in master.dbo, and the text the script ships for it: everything after the
    /// name in its last CREATE or ALTER, line endings normalised. Null when that header could not be found.</summary>
    public sealed record ShippedProcedure(string Name, string? ShippedBody);

    /// <summary>
    /// <b>INVARIANT (lane bundle-client-reported-sqltriage-bugs, R2-1).</b> Every automatic drop that succeeded is told to the
    /// person who ran it, on every surface that shows a run's result. The one place the sentences are built; the option's own
    /// drop has its own approved line, RawDiagnosticsDisclosure.ReinstallLine. Census:
    /// DiagnosticProcedureInstallCheckTests.Every_run_site_tells_the_automatic_drops and
    /// Every_result_surface_shows_the_automatic_drop_notices.
    /// </summary>
    public static class AutomaticDropCopy
    {
        private const string PermissionLost = "Any permission granted on it was lost.";

        /// <summary>The procedure was dropped, and the second pass produced the one this build shipped.</summary>
        public static string ReCreated(string procedure, string server) =>
            $"SQLTriage dropped and re-created dbo.{procedure} on {server} because the install failed. {PermissionLost}";

        /// <summary>The procedure was dropped, and "re-created" cannot be said: the run was refused or stopped first.</summary>
        public static string Dropped(string procedure, string server) =>
            $"SQLTriage dropped dbo.{procedure} on {server} because the install failed. {PermissionLost}";
    }

    /// <summary>
    /// <b>INVARIANT (lane bundle-client-reported-sqltriage-bugs, D2).</b> The procedure that runs is the one this build
    /// shipped, and output is never reused across a changed procedure. DiagnosticScriptRunner tolerates a failed install
    /// batch as a warning, because some batches differ by version, so before this check a failed ALTER left the OLD
    /// procedure running with no error, and ExecutionTest's ToRun=0 could reuse its rows. This is the ONE check, for every
    /// script: the runner calls <see cref="BeforeInstallAsync"/> before its first batch and <see cref="AfterInstallAsync"/>
    /// after its last, and sends the batches once more when that returns true.
    ///
    /// <para><b>What it compares, and why.</b> Not <c>sys.objects.modify_date</c>: every run ALTERs, so the date moves on
    /// every run whether or not anything changed. "Changed" is the definition read from the target before and after
    /// (<see cref="ScriptHash"/> of <c>sys.sql_modules.definition</c>, read as text and hashed here, because HASHBYTES takes
    /// only 8000 bytes before SQL Server 2016 and these scripts support 2008). "What shipped" is
    /// <see cref="IsShipped"/>: the stored text ENDS with what the script sends after the procedure's name. The start of the
    /// stored text is not compared, because leading comments are kept and the server may store ALTER as CREATE. That
    /// comparison only ever acts after a failed batch; a clean install is trusted, so a comparison that was wrong in some
    /// unforeseen way could not stop a healthy run. The live exercise of it is DiagnosticProcedureInstallCheckLiveTests.</para>
    ///
    /// <para><b>After a failed batch</b> (<see cref="Decide"/>): the procedure is what shipped: go on. It is not: DROP it
    /// once and send the batches again. Still not, or it cannot be read: <see cref="Refusal"/> is set and the script does
    /// NOT run. The drop is <see cref="DiagnosticProcedureCleanup.DropStatement"/> with @name bound, journalled before it
    /// is sent, never through SqlSafetyValidator or DangerousExecGuard, the same treatment as the clean-up's. A drop loses
    /// any permission granted on the procedure. The confirm dialog says so when the operator asks for it; after an automatic
    /// drop that succeeded, <see cref="AutomaticDropNotices"/> says so on the run's result.</para>
    ///
    /// <para><b>The operator's option</b> (<c>reinstall</c>, "Reinstall the diagnostic procedures and ignore earlier
    /// results", off by default): every procedure the script installs is dropped before the first batch, and
    /// <see cref="MayReuseEarlierRows"/> is false. It goes through this class so there is no second install path. A
    /// procedure dropped this way existed before the run, so the clean-up's snapshot keeps it (INV-8m).</para>
    ///
    /// <para><b>Census.</b> <c>DiagnosticProcedureInstallCheckTests.Every_enabled_shipped_script_is_in_the_check</c> enumerates
    /// the enabled scripts' procedures from the ScriptDom tree, and <c>The_runner_calls_the_check_around_the_install</c>
    /// reads the runner's IL. Branch tests are in the same class; the real server is
    /// <c>DiagnosticProcedureInstallCheckLiveTests</c>.</para>
    /// </summary>
    public sealed class DiagnosticProcedureInstallCheck
    {
        /// <summary>One procedure's definition: no row = absent; a NULL definition = there, but the login cannot read it (or
        /// it is encrypted). @name is bound as nvarchar, so a name with a non-ASCII character keeps it. Valid on SQL 2008.</summary>
        public const string DefinitionStatement =
            "SELECT m.definition FROM master.sys.procedures p LEFT JOIN master.sys.sql_modules m ON m.object_id = p.object_id "
            + "WHERE p.schema_id = SCHEMA_ID(N'dbo') AND p.name = @name;";

        internal const int CommandSeconds = 30;

        internal enum AfterInstallStep { Proceed, DropAndReinstall, Refuse }

        private sealed class Entry
        {
            public required string Name { get; init; }
            public required string? Body { get; init; }
            public bool BeforeKnown;
            public bool BeforeExists;
            public string? BeforeHash;
        }

        private readonly List<Entry> _entries;
        private readonly string _scriptName;
        private readonly string _server;
        private readonly bool _reinstall;
        private readonly DdlJournal? _journal;
        private readonly ILogger? _logger;
        private string? _firstFailure;
        private bool _retried;
        private bool _definitionChangedOrUnknown;
        private readonly bool _scriptParseFailed;
        private readonly ProcedureChangeRecord? _changeRecord;
        private bool _earlierRunUnfinished;
        private readonly List<string> _automaticallyDropped = new();
        private readonly HashSet<string> _reCreated = new(StringComparer.Ordinal);

        public DiagnosticProcedureInstallCheck(IReadOnlyList<ShippedProcedure> procedures, string scriptName, string server,
            bool reinstall, DdlJournal? journal, ILogger? logger, bool scriptParseFailed = false, ProcedureChangeRecord? changeRecord = null)
        {
            _entries = (procedures ?? Array.Empty<ShippedProcedure>())
                .Select(p => new Entry { Name = p.Name, Body = p.ShippedBody }).ToList();
            _scriptName = scriptName;
            _server = server;
            _reinstall = reinstall;
            _journal = journal;
            _logger = logger;
            _scriptParseFailed = scriptParseFailed;
            _changeRecord = changeRecord;
        }

        /// <summary>Set when a procedure cannot be made what shipped: the script must not run, and this is why, in plain words.</summary>
        public string? Refusal { get; private set; }

        /// <summary>False when ToRun=0 must be ignored: the operator asked for a reinstall, or a procedure's definition changed
        /// in this run, or could not be read (not knowing is treated as changed: a fresh run is the safe side). Two more cases of
        /// not knowing: a script ScriptDom could not parse names no procedure, so with a failed batch nothing here can say what
        /// is on the server; and an earlier run changed the procedure and its EXEC did not end (<see cref="ProcedureChangeRecord"/>).</summary>
        public bool MayReuseEarlierRows => !_reinstall && !_definitionChangedOrUnknown && !_earlierRunUnfinished
            && !(_scriptParseFailed && _firstFailure is not null);

        /// <summary>One sentence per procedure whose AUTOMATIC drop succeeded (<see cref="AutomaticDropCopy"/>). Not the option's
        /// drop, and not a failed one. Safe to read whatever ended the run: until a later pass proves the shipped procedure is
        /// there, the sentence claims only the drop.</summary>
        public IReadOnlyList<string> AutomaticDropNotices => _automaticallyDropped
            .Select(n => _reCreated.Contains(n) ? AutomaticDropCopy.ReCreated(n, _server) : AutomaticDropCopy.Dropped(n, _server))
            .ToList();

        /// <summary>The script's procedures with their shipped text. A name's header is the FIRST match in the LAST batch that
        /// has one: the stub batch comes first, and its CREATE sits inside a string.</summary>
        public static IReadOnlyList<ShippedProcedure> ShippedProceduresOf(IReadOnlyList<string> procedureNames, IReadOnlyList<string> batches)
        {
            var list = new List<ShippedProcedure>();
            foreach (var name in procedureNames ?? Array.Empty<string>())
            {
                var header = new Regex(
                    @"\b(?:CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+PROC(?:EDURE)?\s+(?:\[?dbo\]?\s*\.\s*)?\[?" + Regex.Escape(name) + @"\]?(?![\w@#$])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                string? body = null;
                foreach (var batch in (batches ?? Array.Empty<string>()).Reverse())
                {
                    var m = header.Match(batch);
                    if (!m.Success) continue;
                    body = Normalise(batch[(m.Index + m.Length)..]);
                    break;
                }
                list.Add(new ShippedProcedure(name, body));
            }
            return list;
        }

        /// <summary>The stored definition ends with the text the script ships after the procedure's name.</summary>
        internal static bool IsShipped(string definition, string shippedBody) =>
            Normalise(definition).EndsWith(shippedBody, StringComparison.Ordinal);

        private static string Normalise(string text) => text.Replace("\r\n", "\n").Trim();

        /// <summary>The whole rule. <paramref name="isShipped"/> null = it could not be told (a failed read, an unreadable
        /// definition, no header found): never a reason to drop blind, and with a failed batch never a reason to run.</summary>
        internal static AfterInstallStep Decide(bool batchFailed, bool? isShipped, bool alreadyRetried) =>
            !batchFailed || isShipped == true ? AfterInstallStep.Proceed
            : isShipped is null || alreadyRetried ? AfterInstallStep.Refuse : AfterInstallStep.DropAndReinstall;

        /// <summary>A batch failed. Only the first is kept: it is usually the root cause. The text comes from
        /// SafeErrorText.ForResult (INV-RA: a FixHint or a log reference; the full text is in the log), the number is the server's.</summary>
        public void NoteBatchFailure(string safeText, int? sqlErrorNumber)
        {
            _firstFailure ??= sqlErrorNumber is { } n ? $"{safeText} (SQL error {n})" : safeText;
        }

        /// <summary>At the start of each pass over the batches (R2-7, invariant: the install journal row says what finally
        /// happened). A later pass sends every batch again, so the earlier pass's failures no longer describe the install: the
        /// list is emptied, and a failure in this pass goes back on it. This class keeps its own first failure for the refusal.</summary>
        public void BeginInstallPass(List<string> batchWarnings)
        {
            if (_retried) batchWarnings.Clear();
        }

        /// <summary>Before the first batch: reads each definition, then, for a reinstall, drops each procedure that is there.</summary>
        public async Task BeforeInstallAsync(DbConnection conn, CancellationToken ct)
        {
            // Before anything can change: a run stopped between its ALTER and its EXEC leaves this entry behind.
            if (_changeRecord is not null && (_changeRecord.IsOpen(_server, _scriptName) || !_changeRecord.TryOpen(_server, _scriptName)))
            {
                _earlierRunUnfinished = true;
                _logger?.LogInformation("[FullAudit] {Script} on {Server}: earlier rows are not reused: an earlier run changed the procedure and its EXEC did not end, or the local record of that could not be read or written",
                    _scriptName, LogAnon.S(_server));
            }
            foreach (var e in _entries)
            {
                var before = await TryReadAsync(conn, e.Name, ct);
                e.BeforeKnown = before.Read && (!before.Exists || before.Definition is not null);
                e.BeforeExists = before.Exists;
                e.BeforeHash = before.Definition is { } d ? ScriptHash.Of(d) : null;
            }
            if (_reinstall) await DropEveryPresentProcedureAsync(conn, ct);
        }

        private async Task DropEveryPresentProcedureAsync(DbConnection conn, CancellationToken ct)
        {
            // An unknown state is dropped too: a failed DROP is noted and the install still overwrites with ALTER.
            foreach (var e in _entries.Where(e => e.BeforeExists || !e.BeforeKnown))
                await DropAsync(conn, e.Name, ct);
        }

        /// <summary>After the last batch. True = the procedures that were not what shipped are gone: send the batches once
        /// more, then call this again. False = finished: read <see cref="Refusal"/> and <see cref="MayReuseEarlierRows"/>.</summary>
        public async Task<bool> AfterInstallAsync(DbConnection conn, CancellationToken ct)
        {
            var resend = false;
            var toDrop = new List<string>();
            foreach (var e in _entries)
            {
                var after = await TryReadAsync(conn, e.Name, ct);
                var hash = after.Definition is { } d ? ScriptHash.Of(d) : null;
                var unreadable = !after.Read || (after.Exists && after.Definition is null);
                if (unreadable || !e.BeforeKnown || after.Exists != e.BeforeExists || !string.Equals(hash, e.BeforeHash, StringComparison.Ordinal))
                    _definitionChangedOrUnknown = true;

                bool? isShipped = unreadable || e.Body is null ? null : after.Exists && IsShipped(after.Definition!, e.Body);
                if (_retried && isShipped == true) _reCreated.Add(e.Name);
                switch (Decide(_firstFailure is not null, isShipped, _retried))
                {
                    case AfterInstallStep.DropAndReinstall:
                        resend = true;
                        if (after.Exists) toDrop.Add(e.Name);
                        break;
                    case AfterInstallStep.Refuse:
                        Refusal ??= $"{_scriptName} did not run on {_server}. SQLTriage could not install dbo.{e.Name}, so it will not run "
                            + $"whatever copy of that procedure is on the server. First install error: {_firstFailure}";
                        break;
                }
            }
            if (Refusal is not null)
            {
                _logger?.LogError("[FullAudit] {Script} refused on {Server}: a procedure could not be installed, and the older copy must not run. {Refusal}",
                    _scriptName, LogAnon.S(_server), Refusal);
                return false;
            }
            if (!resend)
            {
                // This run may reuse, so nothing changed and no earlier run is owed a fresh one: no reason to keep the entry open until the EXEC.
                if (MayReuseEarlierRows) _changeRecord?.Close(_server, _scriptName);
                return false;
            }

            _retried = true;
            foreach (var name in toDrop)
                if (await DropAsync(conn, name, ct)) _automaticallyDropped.Add(name);
            return true;
        }

        /// <summary>This run's EXEC reached its end: the rows now on the server come from the procedure now on the server.</summary>
        public void NoteExecutionReachedEnd() => _changeRecord?.Close(_server, _scriptName);

        /// <summary>A failed read is not a failed run: it is logged and reported as "could not tell". A cancel still cancels.</summary>
        private async Task<(bool Read, bool Exists, string? Definition)> TryReadAsync(DbConnection conn, string name, CancellationToken ct)
        {
            try
            {
                var (exists, definition) = await ReadDefinitionAsync(conn, name, ct);
                return (true, exists, definition);
            }
            catch (Exception ex) when (!CancellationClassifier.IsCancelled(ex, ct))
            {
                _logger?.LogWarning(ex, "[FullAudit] could not read the definition of dbo.{Name} on {Server}", name, LogAnon.S(_server));
                return (false, false, null);
            }
        }

        // S-1: the preamble is on the command text, because this method's connection comes from the runner, which applied the
        // same session options to it (a batch here need not start with its own statement). Reached only through
        // DiagnosticScriptRunner.ExecuteScriptAsync; INV-8r: both commands run through RunCommandAsync, under the run's token.
        private static async Task<(bool Exists, string? Definition)> ReadDefinitionAsync(DbConnection conn, string name, CancellationToken ct)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + DefinitionStatement;
            cmd.CommandTimeout = CommandSeconds;
            cmd.CommandType = CommandType.Text;
            AddParameter(cmd, "@name", name);
            return await DiagnosticScriptRunner.RunCommandAsync<(bool Exists, string? Definition)>(cmd, ct, static async (rd, t) =>
                await rd.ReadAsync(t) ? (true, rd.IsDBNull(0) ? null : rd.GetString(0)) : (false, (string?)null));
        }

        /// <summary>One journalled, bound drop. A failure is noted as an install failure, never a throw; a cancel rethrows.
        /// True when the drop succeeded.</summary>
        private async Task<bool> DropAsync(DbConnection conn, string name, CancellationToken ct)
        {
            var journalled = $"{DiagnosticProcedureCleanup.DropStatement} -- @name = N'{name}'";
            _journal?.RecordAttempt(AuditLogService.DdlSurfaces.DiagnosticInstall, "drop", _server, journalled,
                "dropped so the procedure can be re-created from the script this build shipped; any permission granted on it is lost");
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + DiagnosticProcedureCleanup.DropStatement;
                cmd.CommandTimeout = CommandSeconds;
                cmd.CommandType = CommandType.Text;
                AddParameter(cmd, "@name", name);
                await DiagnosticScriptRunner.RunCommandAsync(cmd, ct, static (_, _) => Task.FromResult(0));
                _logger?.LogInformation("[FullAudit] dropped dbo.{Name} on {Server}, to re-create it from the shipped script", name, LogAnon.S(_server));
                if (_journal is not null)
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.DiagnosticInstall, "drop", _server,
                        journalled, AuditLogService.DdlOutcomes.Succeeded);
                return true;
            }
            catch (OperationCanceledException)
            {
                if (_journal is not null)
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.DiagnosticInstall, "drop", _server,
                        journalled, AuditLogService.DdlOutcomes.Cancelled);
                throw;
            }
            // K5: a cancel that arrives as a SqlException (or a closed reader) is the same cancel: journalled Cancelled.
            catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct))
            {
                CancellationClassifier.LogCoincident(_logger, cancelEx);
                if (_journal is not null)
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.DiagnosticInstall, "drop", _server,
                        journalled, AuditLogService.DdlOutcomes.Cancelled);
                throw new OperationCanceledException("Operation cancelled", cancelEx, ct);
            }
            catch (Exception ex)
            {
                var safe = SafeErrorText.ForResult(ex, _logger, FixContext.OwnLimitQuery); // INV-RA: one log reference for this failure
                NoteBatchFailure(safe, (ex as SqlException)?.Number);
                if (_journal is not null)
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.DiagnosticInstall, "drop", _server,
                        journalled, AuditLogService.DdlOutcomes.Failed, safe);
                return false;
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
