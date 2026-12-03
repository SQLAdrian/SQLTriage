/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The Full Diagnostics clean-up, "Remove the diagnostic procedures and result tables when the run finishes" (C9.4; lane
    /// service-first-u8-stage2b ruling R6; critics B-08, B-12, B-19, C-09, C-10).
    ///
    /// <para><b>INVARIANT INV-8m.</b> The clean-up never drops a procedure that existed before the run started. It runs
    /// only when the operator ticked the box (the box starts at !KeepDiagnosticProcedures every time the dialog opens:
    /// UNTICKED under the default Keep=true, ticked when the operator turned Keep off on Settings, Diagnostics), it drops only
    /// PROCEDURES and, since D3 below, result TABLES (never functions, views or types), and every drop calls <see cref="DdlJournal.RecordAttempt"/>
    /// first (fail-open, DdlJournal). Guards: <c>DiagnosticProcedureCleanupTests</c>, the render rows for both Keep values
    /// and <c>NextTick_truth_table</c> in <c>FullAuditConfirmRenderTests</c>, and live
    /// <c>FullDiagnosticsLiveTests.Cleanup_drops_only_what_this_run_created</c>.</para>
    ///
    /// <para><b>Mechanics.</b> A "run" is the set of scripts one confirm starts, on ONE server; the page opens one scope per
    /// server inside each per-server unit of work (all four FullAudit sites, including inside the parallel path's per-server
    /// task). <see cref="BeginAsync"/> reads which candidates already exist in master (dbo) BEFORE the first script, with
    /// the names bound as a JSON array. If that read fails, the clean-up is OFF for the run and <see cref="Warnings"/> says
    /// so: it never drops without a snapshot. <see cref="DisposeAsync"/> (the scope's finally: normal end, cancel, timeout,
    /// exception) opens a NEW connection under its OWN 60 s budget, never the run's token, re-reads which candidates exist
    /// now, and for each one that was absent before and exists now sends <see cref="DropStatement"/> with @name BOUND
    /// (INV-8a: the name is never spliced into text by the app). A failed drop does not stop the others; it is added to
    /// <see cref="Warnings"/>, which the page shows in the post-run modal. Candidates = the disclosure's procedures in
    /// master.dbo: those the script text creates, plus the footprint's measured runtime procedures.</para>
    ///
    /// <para><b>Residuals, stated</b> (evidence README and the U11 note, not the dialog): the snapshot defines "this run
    /// created", so a procedure with a candidate's name that someone else creates on the server during the run is dropped
    /// too. Another SQLTriage run on the same server, started before this clean-up, can lose a procedure it is using; that
    /// run then fails with "Could not find stored procedure" and reports it. A later run of one script alone may find gone
    /// a helper an earlier ticked run removed. Nothing is removed if SQLTriage itself stops mid-run.</para>
    ///
    /// <para><b>I2, result tables (lane bundle-client-reported-sqltriage-bugs, D3).</b> Ticked, the clean-up ALSO drops every
    /// result TABLE in master.dbo that the disclosure names (<see cref="TableCandidatesOf"/>: static CREATE TABLEs plus the
    /// footprint's runtime tables) and that did not exist before the run, with <see cref="TableDropStatement"/> beside
    /// <see cref="DropStatement"/> (never through SqlSafetyValidator or DangerousExecGuard). A table that existed before the
    /// run stays and is named in <see cref="Warnings"/>, so the post-run modal says it was kept. The drop runs in the
    /// scope's finally, after the scripts ran and the runner read their output. Unticked, nothing changes: the tables stay
    /// and serve as the scripts' 24 h cache (script-configurations.json ExecutionTest). Census:
    /// <c>DiagnosticOutputTableCleanupCensusTests</c> (every table an enabled script creates is a table candidate and is
    /// disclosed).</para>
    /// </summary>
    public sealed class DiagnosticProcedureCleanup : IAsyncDisposable
    {
        /// <summary>The pre-run (and pre-drop) existence read; @names is a JSON array of candidate names.</summary>
        public const string SnapshotStatement =
            "SELECT name FROM master.sys.procedures WHERE schema_id = SCHEMA_ID(N'dbo') AND name IN (SELECT value FROM OPENJSON(@names));";

        /// <summary>The drop, with @name bound.</summary>
        public const string DropStatement =
            "DECLARE @s nvarchar(max) = N'DROP PROCEDURE dbo.' + QUOTENAME(@name); EXEC sp_executesql @s;";

        /// <summary>D3: the pre-run (and pre-drop) existence read of the result tables; @names is a JSON array.</summary>
        public const string TableSnapshotStatement =
            "SELECT name FROM master.sys.tables WHERE schema_id = SCHEMA_ID(N'dbo') AND name IN (SELECT value FROM OPENJSON(@names));";

        /// <summary>D3: the result-table drop, with @name bound as nvarchar (a name with a non-ASCII character keeps it) and
        /// quoted by QUOTENAME on the server.</summary>
        public const string TableDropStatement =
            "DECLARE @s nvarchar(max) = N'DROP TABLE dbo.' + QUOTENAME(@name); EXEC sp_executesql @s;";

        internal static readonly TimeSpan DropBudget = TimeSpan.FromSeconds(60);

        private readonly Func<CancellationToken, Task<DbConnection>> _openMaster;
        private readonly string _server;
        private readonly DdlJournal? _journal;
        private readonly ILogger? _logger;
        private readonly HashSet<string>? _before;
        private readonly HashSet<string>? _tablesBefore;
        private readonly List<string> _warnings = new();
        private readonly List<string> _dropped = new();
        private readonly List<string> _droppedTables = new();
        private readonly List<string> _keptTables = new();
        private readonly IReadOnlyList<string> _unmeasuredTables;
        private bool _disposed;

        private DiagnosticProcedureCleanup(Func<CancellationToken, Task<DbConnection>> openMaster, string server,
            IReadOnlyList<string> candidates, IReadOnlyList<string> tableCandidates, HashSet<string>? before,
            HashSet<string>? tablesBefore, IReadOnlyList<string> unmeasuredTables, DdlJournal? journal, ILogger? logger)
        {
            _openMaster = openMaster;
            _server = server;
            Candidates = candidates;
            TableCandidates = tableCandidates;
            _before = before;
            _tablesBefore = tablesBefore;
            _unmeasuredTables = unmeasuredTables;
            _journal = journal;
            _logger = logger;
        }

        /// <summary>The procedure names this scope may drop (master, schema dbo).</summary>
        public IReadOnlyList<string> Candidates { get; }

        /// <summary>True only when the operator ticked the box AND the pre-run snapshot was read.</summary>
        public bool Active => _before is not null;

        /// <summary>Post-run messages for the page's modal: a skipped clean-up, a failed drop.</summary>
        public IReadOnlyList<string> Warnings => _warnings;

        /// <summary>What DisposeAsync removed.</summary>
        public IReadOnlyList<string> Dropped => _dropped;

        /// <summary>D3: the result-table names this scope may drop (master, schema dbo).</summary>
        public IReadOnlyList<string> TableCandidates { get; }

        /// <summary>D3: the result tables DisposeAsync removed.</summary>
        public IReadOnlyList<string> DroppedTables => _droppedTables;

        /// <summary>D3: the result tables DisposeAsync kept because they existed before the run or their script changed after it
        /// was measured (also named in Warnings).</summary>
        public IReadOnlyList<string> KeptTables => _keptTables;

        /// <summary>The candidate set: every procedure in master.dbo the disclosure names (analysis + measured runtime).</summary>
        public static IReadOnlyList<string> CandidatesOf(IReadOnlyList<ScriptDisclosure>? disclosure) =>
            (disclosure ?? Array.Empty<ScriptDisclosure>())
                .SelectMany(d => d.Objects.Concat(d.EditedSinceMeasured ? Array.Empty<DisclosedObject>() : d.RuntimeObjects))
                .Where(o => o.Kind == DisclosedKind.Procedure
                    && string.Equals(o.Database, "master", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>D3: the table candidates: every TABLE in master.dbo the disclosure names (static creates + measured runtime).
        /// <b>INVARIANT (GAP-4): every object a clean-up promises to remove is removed or named as kept.</b> ForSelected gives an
        /// edited or updated script no RuntimeObjects, so its output table is not here: it is in <see cref="KeptOutputTablesOf"/>.</summary>
        public static IReadOnlyList<string> TableCandidatesOf(IReadOnlyList<ScriptDisclosure>? disclosure) =>
            (disclosure ?? Array.Empty<ScriptDisclosure>())
                .SelectMany(d => d.Objects.Concat(d.RuntimeObjects))
                .Where(o => o.Kind == DisclosedKind.Table
                    && string.Equals(o.Database, "master", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>GAP-4: the output tables of edited or updated scripts that the clean-up will not remove, for the confirm
        /// dialog and the post-run warning. A table the edited text itself creates is a candidate, so it is not here.</summary>
        public static IReadOnlyList<DisclosedObject> KeptOutputTablesOf(IReadOnlyList<ScriptDisclosure>? disclosure)
        {
            var candidates = new HashSet<string>(TableCandidatesOf(disclosure), StringComparer.OrdinalIgnoreCase);
            return (disclosure ?? Array.Empty<ScriptDisclosure>())
                .SelectMany(d => d.UnmeasuredOutputTables)
                .Where(o => !candidates.Contains(o.Name))
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Opens the scope. Not ticked (or no candidate): no query, nothing is ever dropped. Ticked: reads the snapshot on a
        /// connection from <paramref name="openMaster"/>; a failed read turns the clean-up OFF with a warning. Never throws.
        /// </summary>
        public static async Task<DiagnosticProcedureCleanup> BeginAsync(Func<CancellationToken, Task<DbConnection>> openMaster,
            string targetServer, IReadOnlyList<ScriptDisclosure>? disclosure, bool removeCreatedProcedures, DdlJournal? journal,
            ILogger? logger, CancellationToken ct)
        {
            var candidates = CandidatesOf(disclosure);
            var tableCandidates = TableCandidatesOf(disclosure);
            // Only master.dbo: this scope's snapshot statement reads master, as for the candidates.
            var unmeasured = KeptOutputTablesOf(disclosure)
                .Where(o => string.Equals(o.Database, "master", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.Name).ToList();
            if (!removeCreatedProcedures || (candidates.Count == 0 && tableCandidates.Count == 0 && unmeasured.Count == 0))
                return new DiagnosticProcedureCleanup(openMaster, targetServer, candidates, tableCandidates, null, null, unmeasured, journal, logger);
            try
            {
                await using var conn = await openMaster(ct);
                if (conn is SqlConnection sql)
                    await SqlSessionSafety.ApplyAsync(sql, readUncommitted: false, cancellationToken: ct);
                var before = await ExistingAsync(conn, SnapshotStatement, candidates, ct);
                var tablesBefore = tableCandidates.Count == 0
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : await ExistingAsync(conn, TableSnapshotStatement, tableCandidates, ct);
                return new DiagnosticProcedureCleanup(openMaster, targetServer, candidates, tableCandidates, before, tablesBefore, unmeasured, journal, logger);
            }
            // K5: a cancelled snapshot is not a failed one. The scope removes nothing (no "before" set) and warns of nothing.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(logger, ex);
                return new DiagnosticProcedureCleanup(openMaster, targetServer, candidates, tableCandidates, null, null, unmeasured, journal, logger);
            }
            catch (Exception ex)
            {
                var scope = new DiagnosticProcedureCleanup(openMaster, targetServer, candidates, tableCandidates, null, null, unmeasured, journal, logger);
                if (!ct.IsCancellationRequested)
                {
                    scope._warnings.Add($"Clean-up skipped on {targetServer}: SQLTriage could not list the procedures and result tables before the run.");
                    logger?.LogError(ex, "[FullAudit] clean-up skipped on {Server}: the pre-run procedure snapshot failed", LogAnon.S(targetServer));
                }
                return scope;
            }
        }

        private static async Task<HashSet<string>> ExistingAsync(DbConnection conn, string statement, IReadOnlyList<string> names,
            CancellationToken ct)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = statement;
            cmd.CommandTimeout = 30;
            cmd.CommandType = CommandType.Text;
            AddParameter(cmd, "@names", JsonSerializer.Serialize(names));
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                set.Add(r.GetString(0));
            return set;
        }

        /// <summary>The drop, in the scope's finally. Own 60 s budget, NEW connection, never the run's token. Never throws.</summary>
        public async ValueTask DisposeAsync()
        {
            if (_disposed || _before is null) return;
            _disposed = true;
            try
            {
                using var cts = new CancellationTokenSource(DropBudget);
                var ct = cts.Token;
                await using var conn = await _openMaster(ct);
                if (conn is SqlConnection sql)
                    await SqlSessionSafety.ApplyAsync(sql, readUncommitted: false, cancellationToken: ct);
                var now = await ExistingAsync(conn, SnapshotStatement, Candidates, ct);
                foreach (var name in Candidates.Where(n => now.Contains(n) && !_before.Contains(n)))
                    if (await DropOneAsync(conn, DropStatement, name, "procedure", ct)) _dropped.Add(name);

                // D3: the result tables, after the procedures; a table that was there before the run is kept and named.
                if (TableCandidates.Count > 0 && _tablesBefore is not null)
                {
                    var nowTables = await ExistingAsync(conn, TableSnapshotStatement, TableCandidates, ct);
                    foreach (var name in TableCandidates.Where(nowTables.Contains))
                    {
                        if (_tablesBefore.Contains(name))
                        {
                            _keptTables.Add(name);
                            _warnings.Add($"Clean-up on {_server}: kept the result table dbo.{name}, because it was there before this run.");
                        }
                        else if (await DropOneAsync(conn, TableDropStatement, name, "table", ct)) _droppedTables.Add(name);
                    }
                }

                // GAP-4: never removed; named when it is there.
                if (_unmeasuredTables.Count > 0)
                {
                    var present = await ExistingAsync(conn, TableSnapshotStatement, _unmeasuredTables, ct);
                    foreach (var name in _unmeasuredTables.Where(present.Contains))
                    {
                        _keptTables.Add(name);
                        _warnings.Add($"Clean-up on {_server}: kept the result table dbo.{name}, because its script changed after SQLTriage measured it, so SQLTriage cannot say this run created it.");
                    }
                }
            }
            catch (Exception ex)
            {
                _warnings.Add($"Clean-up on {_server}: could not remove the procedures and result tables this run created ({SafeErrorText.ForResult(ex, _logger)}). "
                    + "Check by hand: SELECT name, create_date FROM master.sys.procedures WHERE name IN ("
                    + string.Join(", ", Candidates.Select(n => "N'" + n.Replace("'", "''") + "'")) + ");"
                    + (TableCandidates.Count == 0 ? "" : " SELECT name, create_date FROM master.sys.tables WHERE name IN ("
                        + string.Join(", ", TableCandidates.Select(n => "N'" + n.Replace("'", "''") + "'")) + ");")
                    + (_unmeasuredTables.Count == 0 ? "" : " Not removed in any case, because their script changed after SQLTriage measured it: "
                        + string.Join(", ", _unmeasuredTables.Select(n => "dbo." + n)) + "."));
                _logger?.LogError(ex, "[FullAudit] clean-up FAILED before any drop on {Server}", LogAnon.S(_server));
            }
        }

        /// <summary>One journalled, bound drop (procedure or table). A failure is a warning, never a throw. True when dropped.</summary>
        private async Task<bool> DropOneAsync(DbConnection conn, string statement, string name, string kind, CancellationToken ct)
        {
            var journalled = $"{statement} -- @name = N'{name}'";
            _journal?.RecordAttempt(AuditLogService.DdlSurfaces.RawDiagnosticsCleanup, "drop", _server, journalled,
                "created by this Full Diagnostics run");
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = statement;
                cmd.CommandTimeout = 30;
                cmd.CommandType = CommandType.Text;
                AddParameter(cmd, "@name", name);
                await cmd.ExecuteNonQueryAsync(ct);
                _logger?.LogInformation("[FullAudit] removed {Kind} dbo.{Name}, created by this run", kind, name);
                if (_journal is not null)
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.RawDiagnosticsCleanup, "drop", _server,
                        journalled, AuditLogService.DdlOutcomes.Succeeded);
                return true;
            }
            catch (Exception ex)
            {
                var exSafe = SafeErrorText.ForResult(ex, _logger, FixContext.OwnLimitQuery); // INV-RA: one log reference for this failure
                _warnings.Add($"Clean-up on {_server}: could not remove dbo.{name}: {exSafe}");
                _logger?.LogError(ex, "[FullAudit] clean-up FAILED: {Statement}", journalled);
                if (_journal is not null)
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.RawDiagnosticsCleanup, "drop", _server,
                        journalled, AuditLogService.DdlOutcomes.Failed, exSafe);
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

    /// <summary>
    /// THE one opener of a NEW, UNPOOLED master connection for the Full Diagnostics guard and clean-up (critic C-10):
    /// never the pool, because a pooled physical connection can be the one a KILL just broke.
    /// Callers: RawDiagnosticsSettingGuard (OpenNew default) and DiagnosticScriptRunner.BeginCleanupAsync.
    /// </summary>
    internal static class MasterConnections
    {
        internal static async Task<DbConnection> OpenUnpooledAsync(string masterConnectionString, CancellationToken ct)
        {
            var b = new SqlConnectionStringBuilder(masterConnectionString) { Pooling = false };
            var conn = new SqlConnection(b.ConnectionString);
            try
            {
                await conn.OpenAsync(ct);
                return conn;
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }
    }
}
