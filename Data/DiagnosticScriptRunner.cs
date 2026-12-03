/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ApexCharts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    public class DiagnosticScriptRunner
    {
        private readonly ServerConnectionManager _connectionManager;
        private readonly ILogger<DiagnosticScriptRunner> _logger;
        private readonly Services.AzureBlobExportService? _blobExport;
        // Optional: when supplied (DI), per-script connections are rented from the
        // shared pool so parallel multi-server runs stay under its caps
        // (MaxPerServer / MaxGlobal). Null in tests / non-DI paths → direct open.
        private readonly SqlConnectionPoolService? _pool;
        private readonly SQLTriage.Data.Services.Licensing.ISeatRegister? _seats;
        // Journals the Full Diagnostics settings restore (C9.3) and the script install/run (C4). Optional: null in tests
        // and non-DI paths; DI resolves the registered DdlJournal (Ruling R1, both registers).
        private readonly Services.DdlJournal? _journal;
        private readonly Services.ProcedureChangeRecord? _procedureChanges;
        private List<ScriptConfiguration>? _scriptConfigurations;
        private readonly object _lock = new();

        // The Azure Blob auto-upload result is NOT an event any more (lane toast-broadcast-to-every-circuit, 2026-10-27,
        // critic C2). This runner is a SINGLETON, so an event on it reached every circuit with /full-audit open: caller A's
        // upload result was painted in every browser. INV-T1/INV-T3: the result now goes back through the per-call
        // onBlobUploadResult that ExecuteScriptAsync's CALLER passes. ToastRoutingCensusTests item (4) goes red on any
        // singleton event whose component subscriber toasts.

        /// <summary>
        /// Maximum number of scripts to execute concurrently when running all enabled scripts.
        /// </summary>
        public int MaxConcurrency { get; set; } = 3;

        private static readonly JsonSerializerOptions ScriptConfigSerializerOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public DiagnosticScriptRunner(ServerConnectionManager connectionManager, ILogger<DiagnosticScriptRunner> logger, Services.AzureBlobExportService? blobExport = null, SqlConnectionPoolService? pool = null, SQLTriage.Data.Services.Licensing.ISeatRegister? seats = null, Services.DdlJournal? journal = null, UserSettingsService? userSettings = null)
        {
            _connectionManager = connectionManager;
            _logger = logger;
            _blobExport = blobExport;
            _pool = pool;
            _seats = seats;
            _journal = journal;
            // Both hosts register UserSettingsService. With none (a test that builds a runner by hand) nothing is recorded.
            _procedureChanges = userSettings is null ? null : Services.ProcedureChangeRecord.BesideSettings(userSettings.SettingsFilePath, logger);
        }

        public List<ScriptConfiguration> LoadScriptConfigurations()
        {
            lock (_lock)
            {
                if (_scriptConfigurations != null)
                    return _scriptConfigurations;

                try
                {
                    // First existing candidate wins; with none, the warning names the last. The list is
                    // ConfigPathCandidates so a test that must write this input takes the same path.
                    var candidates = ConfigPathCandidates(AppContext.BaseDirectory);
                    var configPath = candidates.FirstOrDefault(File.Exists)
                        ?? candidates[candidates.Count - 1];
                    if (!File.Exists(configPath))
                    {
                        _logger.LogWarning("Script configurations file not found at {Path}", configPath);
                        _scriptConfigurations = new List<ScriptConfiguration>();
                        return _scriptConfigurations;
                    }

                    // An install UPGRADED over an older one keeps its own config file
                    // (installer/SQLTriage.iss ships this path onlyifdoesntexist), so shipped
                    // entries added since that install never arrive on their own. Ruling
                    // 2026-08-23 #4: add the missing ones here, before the read, and never touch
                    // anything already in the file. Announces and returns on any problem rather
                    // than throwing or replacing the store.
                    ScriptConfigurationMigrator.EnsureShippedEntries(configPath, _logger);

                    // The same delivery gap, for a value that CHANGED rather than an entry that was
                    // added. The sp_Blitz output query shipped since the repo's first commit produced
                    // shipped file would have fixed only installs that never had the problem. This
                    // replaces a superseded output query (sp_Blitz's, and two schema-qualification
                    // fixes) where the installed file still holds it VERBATIM as we shipped it, and
                    // leaves an operator's edit alone.
                    ScriptConfigurationMigrator.RepairSupersededOutputQueries(configPath, _logger);

                    var json = File.ReadAllText(configPath);
                    _scriptConfigurations = JsonSerializer.Deserialize<List<ScriptConfiguration>>(json, ScriptConfigSerializerOptions)
                        ?? new List<ScriptConfiguration>();

                    // Sort by ExecutionOrder for display and execution
                    _scriptConfigurations = _scriptConfigurations
                        .OrderBy(s => s.ExecutionOrder)
                        .ToList();

                    _logger.LogInformation("Loaded {Count} script configurations", _scriptConfigurations.Count);
                    return _scriptConfigurations;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error loading script configurations");
                    _scriptConfigurations = new List<ScriptConfiguration>();
                    return _scriptConfigurations;
                }
            }
        }

        /// <summary>
        /// Saves script configurations back to the JSON file.
        ///
        /// <para><b>Returns what the save did (K7a, lane antigravity-waves-1-7-land).</b> INVARIANT: a save that
        /// failed is never shown as saved. <see cref="StoreWriteOutcome.Saved"/> when the file was written;
        /// <see cref="StoreWriteOutcome.WriteFailed"/> when it was not (logged here, with the exception; the cached
        /// list is left as it was). It used to rethrow instead, and the one page that calls it relied on its own
        /// catch: the caller now tests the outcome BEFORE it shows "saved". Guard: SettingsSaveOutcomeCensusTests.</para>
        /// </summary>
        public StoreWriteOutcome SaveScriptConfigurations(List<ScriptConfiguration> configurations)
        {
            lock (_lock)
            {
                try
                {
                    var configPath = Path.Combine(AppContext.BaseDirectory, "Config", "script-configurations.json");
                    var json = JsonSerializer.Serialize(configurations, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                    });
                    File.WriteAllText(configPath, json);

                    // Update cached version
                    _scriptConfigurations = configurations.OrderBy(s => s.ExecutionOrder).ToList();

                    _logger.LogInformation("Saved {Count} script configurations", configurations.Count);
                    return StoreWriteOutcome.Saved;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error saving script configurations");
                    return StoreWriteOutcome.WriteFailed;
                }
            }
        }

        public ScriptConfiguration? GetScriptConfiguration(string id)
        {
            var configs = LoadScriptConfigurations();
            return configs.FirstOrDefault(c => c.Id == id);
        }

        public async Task<ScriptExecutionResult> ExecuteScriptAsync(
            ScriptConfiguration config,
            ServerConnection connection,
            string targetServer,
            CancellationToken cancellationToken = default,
            Action<string, bool, string>? onBlobUploadResult = null,
            bool reinstallProcedures = false)
        {
            // reinstallProcedures: the operator's "Reinstall the diagnostic procedures and ignore earlier results" tick
            // (FullDiagnosticsConfirm). Off, a changed procedure still never reuses earlier rows (DiagnosticProcedureInstallCheck).
            // onBlobUploadResult: (fileName, success, message) for the CSV auto-upload this run may start, delivered to
            // THIS caller only (INV-T1). Null = log only. It may run after the caller has gone (fire-and-forget upload).
            var result = new ScriptExecutionResult
            {
                ScriptName = config.Name,
                ServerName = targetServer,
                Success = false
            };

            // INV-U5a-5: in the free edition, Full Diagnostics never installs on or queries a server outside
            // the allocation (communityOnly: a paid or demo licence is admitted with no probe and no claim).
            // Census: ExecuteChecksCapGateCensusTests.
            var refusal = await SQLTriage.Data.Services.Editions.SeatRunGate.AdmitAsync(
                _seats, connection.GetConnectionString(targetServer, "master"), targetServer, communityOnly: true, cancellationToken, _logger);
            if (refusal is not null)
            {
                result.ErrorMessage = refusal;
                result.NotRunReason = refusal;   // INV-U5a-12: the caller shows the refusal, never a completion
                return result;
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            // Install-batch failures are tolerated (version differences) but must not
            // vanish: if the run later fails overall, the first one is usually the root
            // cause (e.g. CREATE PROCEDURE dying on a case-sensitive collation).
            var batchWarnings = new List<string>();

            // Connection to MASTER database for audit scripts. When a shared pool is
            // available (DI), rent from it so parallel multi-server runs stay under the
            // pool caps; otherwise open directly. Either way it is released in `finally`.
            var masterConnectionString = connection.GetConnectionString(targetServer, "master");
            SqlConnection dbConnection;
            bool fromPool = _pool != null;
            if (fromPool)
            {
                dbConnection = (SqlConnection)await _pool!.GetConnectionAsync(masterConnectionString, cancellationToken);
            }
            else
            {
                dbConnection = new SqlConnection(masterConnectionString);
                await dbConnection.OpenAsync(cancellationToken);
            }

            // C9.3 (INV-8n, lane service-first-u8-stage2 ruling R4): the guarded server settings are read BEFORE every
            // script and put back in the finally below, whatever ends the script (normal end, cancel, timeout, an
            // exception, a KILL of the run session). The restore uses a NEW connection and its own token, never this
            // method's token or the pool, and never throws; a failed restore is added to this result.
            // Guards: RawDiagnosticsRestoreOnCancelTests, RawDiagnosticsSettingGuardTests, DiagnosticScriptRunnerGuardWiringTests.
            var settingsGuard = new Services.RawDiagnosticsSettingGuard(masterConnectionString, targetServer, _logger);
            IReadOnlyDictionary<string, (int Value, int InUse)>? settingsBefore = null;
            int? runSessionId = null;
            var restoreFailures = new List<string>();

            // C4.1 journal state (INV-8c, lane service-first-u8-stage2 ruling R5). Each outcome is computed ONCE, in this
            // method's finally (A-09), and recorded only when its attempt was recorded.
            Services.ScriptManifest? manifest = null;
            bool installJournaled = false;
            string? runStatement = null;
            bool runReachedEnd = false;
            string? runNote = null;
            Services.DiagnosticProcedureInstallCheck? procedureCheck = null;   // read after the last finally (R2-1)

            try
            {
                // S-1: apply the same session-safety options the check lane uses (READ UNCOMMITTED
                // + LOCK_TIMEOUT) so a diagnostic script cannot block a busy production server.
                // Applied once to the session rather than prepended per batch: the script batches
                // below are CREATE/ALTER PROCEDURE, which must be the first statement in a batch.
                await SqlSessionSafety.ApplyAsync(dbConnection, cancellationToken: cancellationToken);

                // C9.3: the run session's id, so the restore can wait until this session's request is gone (after a
                // cancel or a KILL it can still be rolling back), then the settings as they are before the script.
                using (var spidCmd = dbConnection.CreateCommand())
                {
                    spidCmd.CommandText = "SELECT @@SPID;";
                    // Fixed probe timeout (D4 allow-list, CheckTimeoutCensusTests): SELECT @@SPID; the scripts below use config.TimeoutSeconds.
                    spidCmd.CommandTimeout = 30;
                    spidCmd.CommandType = CommandType.Text;
                    runSessionId = Convert.ToInt32(await spidCmd.ExecuteScalarAsync(cancellationToken));
                }
                try
                {
                    settingsBefore = await settingsGuard.ReadAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !CancellationClassifier.IsCancelled(ex, cancellationToken))
                {
                    restoreFailures.Add($"Could not read the server settings on {targetServer} before {config.Name} ({Services.SafeErrorText.ForResult(ex, _logger)}); "
                        + "SQLTriage cannot put them back if the script changes them. Check them by hand afterwards: SELECT name, value_in_use "
                        + "FROM sys.configurations WHERE name IN ('xp_cmdshell', 'Ole Automation Procedures', 'show advanced options');");
                    _logger.LogError(ex, "[FullAudit] could not read the guarded settings before {Name} on {Server}", config.Name, LogAnon.S(targetServer));
                }

                try
                {

                    // If ExecutionParameters references a stored procedure, check whether it exists.
                    // If it is missing, the ScriptPath installation script will create it below —
                    // do NOT return early; just log and continue so the install script runs first.
                    if (!string.IsNullOrEmpty(config.ExecutionParameters))
                    {
                        var procedureName = ExtractProcedureName(config.ExecutionParameters);
                        if (!string.IsNullOrEmpty(procedureName))
                        {
                            var procExists = await ProcedureExistsAsync(dbConnection, procedureName, cancellationToken);
                            if (!procExists)
                            {
                                _logger.LogInformation(
                                    "Procedure '{Procedure}' not found on {Server}; installing from '{ScriptPath}' first",
                                    procedureName, targetServer, config.ScriptPath);
                            }
                        }
                    }

                    // Load and validate the script file.
                    //
                    // RESOLVED BESIDE THE BINARY, NOT AGAINST THE WORKING DIRECTORY. Until 2026-08-24
                    // this read Path.Combine("scripts", config.ScriptPath), i.e. CWD-relative, and it
                    // was the only CWD-relative file read in shipping code. Two of the app's own launch
                    // vectors start the process with a working directory of C:\Windows\System32 - the
                    // HKCU Run autostart the installer writes, and the Windows service - so on those
                    // paths the read could never resolve however the installer shipped. Proved
                    // 2026-08-24 by InstallerScriptResolutionLiveTests: from a working directory with
                    // no scripts folder the sp_Blitz entry returned Success=false, "Script not found:
                    // scripts\sp_Blitz.sql".
                    //
                    // BaseDirectory is what the rest of the app already uses for exactly this folder:
                    // ExportPackRunner.cs:703 resolves scripts\identity_manifest.sql there, and
                    // AutoUpdateService.cs:791/:842 CREATE AND FILL AppContext.BaseDirectory\scripts -
                    // the updater was writing a directory this reader never looked in.
                    //
                    // NO CWD FALLBACK, deliberately. Searched WITH THE PATHSPEC, because without one the
                    // same query also matches a comment line in the test tree and returns two hits:
                    //   git log --all -S "Path.Combine(\"scripts\", config.ScriptPath)" \
                    //     -- Data/DiagnosticScriptRunner.cs
                    // That returns exactly one hit, the initial squashed commit c3e91cd, so the CWD form
                    // has no documented reason to exist; and a fallback would let whatever directory the
                    // operator happened to launch from decide which SQL runs against a client's server.
                    var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", config.ScriptPath);

                    // Validate script path to prevent path traversal attacks
                    if (!IsValidScriptPath(config.ScriptPath))
                    {
                        throw new InvalidOperationException($"Invalid script path detected: {config.ScriptPath}");
                    }

                    if (!File.Exists(scriptPath))
                        throw new FileNotFoundException($"Script not found: {scriptPath}");

                    var scriptContent = await File.ReadAllTextAsync(scriptPath, cancellationToken);

                    // --- SQL SAFETY VALIDATION ---
                    // Validate the script content before execution
                    SqlSafetyValidator.ValidateOrThrow(scriptContent, config.Name);

                    // Validate database scope
                    var scopeResult = SqlSafetyValidator.ValidateDatabaseScope(scriptContent);
                    if (!scopeResult.IsSafe)
                    {
                        throw new SqlSafetyException(
                            $"Script '{config.Name}' blocked: {scopeResult.Reason}",
                            config.Name,
                            scopeResult.Reason);
                    }

                    // Also validate ExecutionTest, ExecutionParameters and SqlQueryForOutput
                    if (!string.IsNullOrEmpty(config.ExecutionTest))
                    {
                        SqlSafetyValidator.ValidateOrThrow(config.ExecutionTest, $"{config.Name} (ExecutionTest)");
                    }
                    if (!string.IsNullOrEmpty(config.ExecutionParameters))
                    {
                        SqlSafetyValidator.ValidateOrThrow(config.ExecutionParameters, $"{config.Name} (ExecutionParameters)");
                    }
                    if (!string.IsNullOrEmpty(config.SqlQueryForOutput))
                    {
                        SqlSafetyValidator.ValidateOrThrow(config.SqlQueryForOutput, $"{config.Name} (SqlQueryForOutput)");
                    }

                    _logger.LogInformation("Script {Name} passed safety validation for {Server}", config.Name, LogAnon.S(targetServer));
                    // --- END SQL SAFETY VALIDATION ---

                    // Split on GO lines with the ONE shared splitter (INV-8p; SqlGoBatchSplitterTests.There_is_one_GO_splitter).
                    // It replaced this method's own ^\s*GO\s*$ regex: identical trimmed batches on every shipped
                    // script (SqlGoBatchSplitterParityTests.Shipped_scripts_split_identically), whitespace-only difference.
                    var batches = Services.SqlGoBatchSplitter.Split(scriptContent);

                    // C4.1 (INV-8c): journal the install BEFORE the first batch is sent. A shipped script is stored as a
                    // manifest with its hash; an operator-supplied one (its hash is not the release's) in full.
                    // RecordAttempt flushes and is fail-open by design (DdlJournal: a journal fault is logged and the
                    // send proceeds). Guards: ScriptInstallSurfaceCensusTests, DiagnosticScriptRunnerJournalTests.
                    var sentBatches = batches.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
                    manifest = Services.ScriptManifest.For(config.ScriptPath, sentBatches, scriptContent, config.ExecutionParameters,
                        Services.ScriptHashSource.For(Services.RawDiagnosticsFootprint.KeyFor(config), Services.ScriptHash.Of(scriptContent)));
                    if (_journal is not null)
                    {
                        _journal.RecordAttempt(AuditLogService.DdlSurfaces.DiagnosticInstall, "install", targetServer, manifest.Statement, manifest.Details);
                        installJournaled = true;
                    }

                    // D2 INVARIANT: the procedure that runs is the one this build shipped, and output is never reused across a
                    // changed procedure. Census: DiagnosticProcedureInstallCheckTests (Every_enabled_shipped_script_is_in_the_check,
                    // The_runner_calls_the_check_around_the_install). A pass after the first happens once, after a failed batch.
                    procedureCheck = new Services.DiagnosticProcedureInstallCheck(
                        Services.DiagnosticProcedureInstallCheck.ShippedProceduresOf(manifest.InstalledProcedures, sentBatches),
                        config.Name, targetServer, reinstallProcedures, _journal, _logger, manifest.ScriptParseFailed, _procedureChanges);
                    await procedureCheck.BeforeInstallAsync(dbConnection, cancellationToken);

                    do
                    {
                        procedureCheck.BeginInstallPass(batchWarnings);   // R2-7: a later pass replaces the earlier pass's failures
                        foreach (string batch in batches)
                        {
                            string trimmed = batch.Trim();
                            if (string.IsNullOrWhiteSpace(trimmed))
                                continue;

                            cancellationToken.ThrowIfCancellationRequested();

                            try
                            {
                                using var command = dbConnection.CreateCommand();
                                command.CommandText = batch;
                                command.CommandTimeout = config.TimeoutSeconds;
                                command.CommandType = CommandType.Text;
                                // Don't need results from script creation. INV-8r: the token cancels it for its whole life.
                                await RunCommandAsync(command, cancellationToken, DrainOnly);   // the install step
                            }
                            // K5: the cancel guard comes first, so a cancelled batch is never noted as a batch failure
                            // (census CancelledReadLoggedAsFailureCensusTests).
                            catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, cancellationToken))
                            {
                                CancellationClassifier.LogCoincident(_logger, cancelEx);
                                if (cancelEx is OperationCanceledException) throw;
                                throw new OperationCanceledException("Operation cancelled", cancelEx, cancellationToken);
                            }
                            catch (SqlException ex) when (ex.Number == 2714 || ex.Number == 15233)
                            {
                                // 2714 = Object already exists, 15233 = Property doesn't exist
                                // Continue with next batch. A CREATE PROCEDURE that met 2714 left the old procedure: the check reads that.
                                if (ex.Number == 2714) procedureCheck.NoteBatchFailure("The object already exists", ex.Number);
                            }
                            catch (OperationCanceledException)
                            {
                                throw; // Re-throw cancellation
                            }
                            catch (Exception ex)
                            {
                                var batchError = Services.SafeErrorText.ForResult(ex, _logger, Services.FixContext.OwnLimitQuery);
                                batchWarnings.Add(batchError);
                                procedureCheck.NoteBatchFailure(batchError, (ex as SqlException)?.Number);
                                _logger.LogWarning(ex, "Batch execution warning in script {Name} on {Server}", config.Name, LogAnon.S(targetServer));
                                // Log but continue - some batches may fail due to version differences
                            }
                        }
                    }
                    while (await procedureCheck.AfterInstallAsync(dbConnection, cancellationToken));

                    // The procedure could not be made what shipped: nothing below runs, and the result carries why.
                    var installRefusal = procedureCheck.Refusal;
                    if (installRefusal is not null && batchWarnings.Count == 0) batchWarnings.Add(installRefusal);

                    // C4.1 (B-10): the "run" pair, attempted immediately before the first of ExecutionTest /
                    // ExecutionParameters / SqlQueryForOutput. Its statement is the manifest's first three lines and the
                    // text that runs the check (ExecutionParameters, or SqlQueryForOutput when there is none).
                    var runText = !string.IsNullOrEmpty(config.ExecutionParameters) ? config.ExecutionParameters : config.SqlQueryForOutput;
                    if (_journal is not null && !string.IsNullOrEmpty(runText) && installRefusal is null)
                    {
                        runStatement = manifest.RunStatement(runText);
                        _journal.RecordAttempt(AuditLogService.DdlSurfaces.DiagnosticInstall, "run", targetServer, runStatement, manifest.Details);
                    }

                    // Run ExecutionTest to decide whether ExecutionParameters should run
                    bool shouldRunExecParams = true;
                    if (installRefusal is null && !procedureCheck.MayReuseEarlierRows)
                    {
                        _logger.LogInformation("ExecutionTest for {Name} on {Server} ignored: a reinstall was asked for, or the procedure changed in this run, so earlier rows are not reused",
                            config.Name, LogAnon.S(targetServer));
                    }
                    else if (installRefusal is null && !string.IsNullOrEmpty(config.ExecutionTest))
                    {
                        try
                        {
                            using var testCmd = dbConnection.CreateCommand();
                            testCmd.CommandText = config.ExecutionTest;
                            testCmd.CommandTimeout = config.TimeoutSeconds;
                            testCmd.CommandType = CommandType.Text;
                            // INV-8r: the ExecutionTest step, its first row, under the token.
                            var toRun = await RunCommandAsync(testCmd, cancellationToken, static async (rd, t) =>
                                await rd.ReadAsync(t) ? (int?)Convert.ToInt32(rd.GetValue(rd.GetOrdinal("ToRun"))) : null);
                            if (toRun is { } toRunValue)
                                shouldRunExecParams = toRunValue == 1;

                            _logger.LogInformation("ExecutionTest for {Name} on {Server}: ToRun={ToRun}",
                                config.Name, LogAnon.S(targetServer), shouldRunExecParams ? 1 : 0);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, cancellationToken)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, cancellationToken); }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "ExecutionTest failed for {Name} on {Server}; defaulting to run ExecutionParameters",
                                config.Name, LogAnon.S(targetServer));
                            shouldRunExecParams = true;
                        }
                    }

                    // Execute the stored procedure / execution parameters.
                    //
                    // ⚠ A failure here is FATAL to the run, and until 2026-08-23 it was not. The catch
                    // below recorded a WARNING and execution fell through to SqlQueryForOutput. For every
                    // config whose output query reads a PERSISTED table by its latest timestamp — the
                    // shipped sp_Blitz entry does exactly that, WHERE CheckDate = (SELECT MAX(CheckDate))
                    // — that meant a server where the EXEC failed exported the PREVIOUS run's rows under
                    // today's file name and reported Success = true. Stale data presented as fresh is
                    // worse than a visible failure, and it is invisible precisely on the servers where
                    // something is wrong (missing prerequisite, permissions, timeout). So the run now
                    // fails closed: no output query, no CSV, Success stays false, and FullAudit's
                    // post-run modal raises it as an Error instead of a Warning.
                    bool execParamsFailed = installRefusal is not null;
                    if (execParamsFailed) result.ErrorMessage = installRefusal;
                    if (!execParamsFailed && shouldRunExecParams && !string.IsNullOrEmpty(config.ExecutionParameters))
                    {
                        try
                        {
                            using var command = dbConnection.CreateCommand();
                            command.CommandText = config.ExecutionParameters;
                            command.CommandTimeout = config.TimeoutSeconds;
                            command.CommandType = CommandType.Text;
                            // INV-8r (G-04): every result set is read UNDER the token, and the token cancels the
                            // command, so Cancel stops the script also after its first result set. A cancel surfaces
                            // as OperationCanceledException (rethrown below), never as "ExecutionParameters failed".
                            await RunCommandAsync(command, cancellationToken, DrainOnly);   // the EXEC step
                            procedureCheck.NoteExecutionReachedEnd();   // GAP-3: a cancel or a failure throws past this line
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, cancellationToken)) { CancellationClassifier.LogCoincident(_logger, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, cancellationToken); }
                        catch (Exception ex)
                        {
                            execParamsFailed = true;
                            result.ErrorMessage = $"ExecutionParameters failed: {Services.SafeErrorText.ForResult(ex, _logger, Services.FixContext.OwnLimitQuery)}";
                            _logger.LogError(ex, "ExecutionParameters failed for script {Name} on {Server}. Failing the run closed (no output query, no CSV) so the previous run's rows cannot be exported as this run's", config.Name, LogAnon.S(targetServer));
                        }
                    }
                    else if (!execParamsFailed && !shouldRunExecParams)
                    {
                        result.StatusMessage = "✓ Loaded previous execution";
                        result.ReusedPreviousExecution = true;
                        _logger.LogInformation("ExecutionParameters skipped for {Name} on {Server} (ExecutionTest returned ToRun=0)",
                            config.Name, LogAnon.S(targetServer));
                    }

                    // Select the results. The rule is one line and it is unit-tested as a truth table,
                    // because the live proof of it can only run against a real instance.
                    bool shouldRunOutputQuery =
                        ShouldRunOutputQuery(execParamsFailed, shouldRunExecParams, config.ExportToCsv);
                    if (shouldRunOutputQuery && !string.IsNullOrEmpty(config.SqlQueryForOutput))
                    {
                        using var command = dbConnection.CreateCommand();
                        command.CommandText = config.SqlQueryForOutput;
                        command.CommandTimeout = config.TimeoutSeconds;
                        command.CommandType = CommandType.Text;

                        // Selecting the set and reading the rows are ONE call on purpose. They were two
                        // for an afternoon, and deleting the advance from the call site left every unit
                        // test green because the truth table was testing a function nothing was obliged
                        // to use - the exact bypass shape the config-migration lane was bitten by. As
                        // one member, a reader that skips the advance cannot also read the rows.
                        // INV-8r: the output step runs through RunCommandAsync like the other three.
                        await RunCommandAsync(command, cancellationToken, async (rd, t) =>
                        {
                            result.Results = await ReadOutputRowsAsync(
                                rd, config.OutputResultSetIndex, config.Name, t);
                            return result.Results.Count;
                        });
                        result.RowsAffected = result.Results?.Count ?? 0;
                        result.StepsCouldNotRun = CountStepsCouldNotRun(config, result.Results);
                    }

                    runReachedEnd = !execParamsFailed;
                    if (result.ReusedPreviousExecution) runNote = "No EXEC ran: ExecutionTest returned ToRun=0; the output query read the previous execution's rows.";

                    stopwatch.Stop();
                    result.ExecutionTime = stopwatch.Elapsed;

                    if (execParamsFailed)
                    {
                        // Deliberately NOT exporting and NOT succeeding. result.ErrorMessage already
                        // carries the root cause and result.Results is empty, so nothing downstream can
                        // mistake a stale table for this run's output.
                        _logger.LogError("Script {Name} FAILED on {Server} after {ElapsedMs}ms: {Error}",
                            config.Name, LogAnon.S(targetServer), stopwatch.ElapsedMilliseconds, result.ErrorMessage);
                    }
                    else
                    {
                        ExportScriptToCsv(result, onBlobUploadResult);

                        result.Success = true;

                        // A run that skipped the EXEC did not execute, and the log line said it did. The
                        // rows are the previous execution's and the CSV carries their real CheckDate, so
                        // the data was never wrong; the sentence was. Name the kind of run.
                        if (result.ReusedPreviousExecution)
                            _logger.LogInformation("Script {Name} on {Server} reused the PREVIOUS execution's rows in {ElapsedMs}ms ({Rows} rows). No EXEC ran: ExecutionTest returned ToRun=0. The exported rows carry their own original CheckDate.",
                                config.Name, LogAnon.S(targetServer), stopwatch.ElapsedMilliseconds, result.RowsAffected);
                        else
                            _logger.LogInformation("Script {Name} executed successfully on {Server} in {ElapsedMs}ms ({Rows} rows)",
                                config.Name, LogAnon.S(targetServer), stopwatch.ElapsedMilliseconds, result.RowsAffected);
                    }
                }
                finally
                {
                    // INV-8n: whatever ended the script. RestoreAsync never throws, so it never replaces an exception
                    // that is already propagating to the catches below.
                    if (settingsBefore is not null)
                    {
                        var restore = await settingsGuard.RestoreAsync(settingsBefore, config.Name, runSessionId, _journal);
                        restoreFailures.AddRange(restore.Failures);
                    }
                }
            }
            catch (SqlSafetyException ex)
            {
                stopwatch.Stop();
                result.ExecutionTime = stopwatch.Elapsed;
                result.ErrorMessage = $"BLOCKED: {ex.BlockedReason}";
                _logger.LogError("Script {Name} blocked by safety validator: {Reason}", config.Name, ex.BlockedReason);
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, cancellationToken))
            {
                // K5: the caller cancelled the run. The result says so in the words it always used; the log line
                // is Information, because a cancelled run is not a failure.
                CancellationClassifier.LogCoincident(_logger, ex);
                stopwatch.Stop();
                result.ExecutionTime = stopwatch.Elapsed;
                result.ErrorMessage = "Execution was cancelled.";
                _logger.LogInformation("Script {Name} execution cancelled on {Server}", config.Name, LogAnon.S(targetServer));
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                result.ExecutionTime = stopwatch.Elapsed;
                result.ErrorMessage = "Execution was cancelled.";
                _logger.LogWarning("Script {Name} execution cancelled on {Server}", config.Name, LogAnon.S(targetServer));
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                result.ExecutionTime = stopwatch.Elapsed;
                // Compose, never overwrite: an earlier ExecutionParameters failure (already
                // in ErrorMessage) or a failed install batch is the root cause; this
                // exception is typically only its downstream symptom (e.g. "Invalid object
                // name '<output table>'" after the proc never installed/ran).
                var parts = new List<string>();
                if (batchWarnings.Count > 0)
                    parts.Add($"Install batch failed ({batchWarnings.Count}x, first): {batchWarnings[0]}");
                if (!string.IsNullOrEmpty(result.ErrorMessage))
                    parts.Add(result.ErrorMessage);
                parts.Add(Services.SafeErrorText.ForResult(ex, _logger, Services.FixContext.OwnLimitQuery));   // the connection opened above this try
                result.ErrorMessage = string.Join(" | ", parts);
                _logger.LogError(ex, "Error executing script {Name} on {Server}", config.Name, LogAnon.S(targetServer));
            }
            finally
            {
                // C4.1 (A-09): each journal outcome is computed once, here. Cancelled when the token is cancelled, whatever
                // the exception type (a cancelled SqlClient command surfaces as SqlException number 0). A-06: never
                // `await x?.M()` - awaiting a null Task throws.
                if (_journal is not null && installJournaled && manifest is not null)
                {
                    var installOutcome = cancellationToken.IsCancellationRequested ? AuditLogService.DdlOutcomes.Cancelled
                        : batchWarnings.Count == 0 ? AuditLogService.DdlOutcomes.Succeeded : AuditLogService.DdlOutcomes.Failed;
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.DiagnosticInstall, "install", targetServer,
                        manifest.Statement, installOutcome, batchWarnings.Count == 0 ? null : batchWarnings[0]);
                }
                if (_journal is not null && runStatement is not null)
                {
                    var runOutcome = cancellationToken.IsCancellationRequested ? AuditLogService.DdlOutcomes.Cancelled
                        : runReachedEnd ? AuditLogService.DdlOutcomes.Succeeded : AuditLogService.DdlOutcomes.Failed;
                    await _journal.RecordOutcomeAsync(AuditLogService.DdlSurfaces.DiagnosticInstall, "run", targetServer,
                        runStatement, runOutcome, runReachedEnd ? runNote : result.ErrorMessage);
                }

                // Return the rented connection to the pool, or dispose the direct one.
                if (fromPool)
                    _pool!.ReturnConnection(dbConnection, masterConnectionString);
                else
                    dbConnection.Dispose();
            }

            // R2-1: here, so every ending carries it: a success, a refusal, a cancel, an exception. Not in ErrorMessage: a good
            // run has none, and the page reads ErrorMessage as a fault.
            if (procedureCheck is not null) result.AutomaticDropNotices = procedureCheck.AutomaticDropNotices;

            // R4b: a failed restore (or a settings read that failed before the script) is added to this result, which
            // FullAudit's post-run modal shows: as a Warning when the script itself succeeded, beside the Error when not.
            if (restoreFailures.Count > 0)
                result.ErrorMessage = string.Join(" | ",
                    new[] { result.ErrorMessage }.Where(s => !string.IsNullOrEmpty(s)).Concat(restoreFailures));

            return result;
        }

        /// <summary>
        /// Opens the Full Diagnostics clean-up scope for ONE server's run (C9.4, INV-8m; critic C-10): the page never
        /// builds a connection. The snapshot and the drops use MasterConnections.OpenUnpooledAsync, the same opener as the
        /// settings guard, and the runner's journal. Dispose the scope in a finally after the server's last script.
        /// </summary>
        public Task<Services.DiagnosticProcedureCleanup> BeginCleanupAsync(ServerConnection connection, string targetServer,
            IReadOnlyList<Services.ScriptDisclosure> disclosure, bool removeCreatedProcedures, CancellationToken ct)
        {
            var master = connection.GetConnectionString(targetServer, "master");
            return Services.DiagnosticProcedureCleanup.BeginAsync(c => Services.MasterConnections.OpenUnpooledAsync(master, c),
                targetServer, disclosure, removeCreatedProcedures, _journal, _logger, ct);
        }

        /// <summary>A read for <see cref="RunCommandAsync"/> that takes nothing from the first set (the install and EXEC
        /// steps); the remaining sets are still drained under the token.</summary>
        private static readonly Func<DbDataReader, CancellationToken, Task<int>> DrainOnly = static (_, _) => Task.FromResult(0);

        /// <summary>
        /// INV-8r (lane service-first-u8-stage2b, ruling R1, critic C-02): every SqlCommand that
        /// <see cref="ExecuteScriptAsync"/> executes (the install batches, ExecutionTest, ExecutionParameters and
        /// SqlQueryForOutput) runs through THIS member, so the caller's token cancels it for its WHOLE life: the token
        /// is registered to <see cref="DbCommand.Cancel"/>, and every result set, including the ones a step does not
        /// read, is drained under the token before the reader is disposed. Before 2b the reader was disposed without
        /// the token, and disposing it read the rest of the script's results, so a cancel after the first result set
        /// did not stop sp_triage (gate G-04, 2026-10-10). Any exception once the token is cancelled becomes an
        /// <see cref="OperationCanceledException"/>, so a cancelled EXEC is never caught as "ExecutionParameters failed"
        /// and then followed by the output query.
        /// Census: DiagnosticScriptRunnerGuardWiringTests.Every_runner_command_is_cancellable (IL) and
        /// DiagnosticScriptRunnerCancelTests (unit, a reader that blocks until the command is cancelled).
        /// </summary>
        internal static async Task<T> RunCommandAsync<T>(DbCommand command, CancellationToken ct,
            Func<DbDataReader, CancellationToken, Task<T>> read)
        {
            using var stop = ct.Register(static c => { try { ((DbCommand)c!).Cancel(); } catch { /* Cancel can throw when the command has already finished or is disposed: there is nothing left to stop */ } }, command);
            try
            {
                await using var rd = await command.ExecuteReaderAsync(ct);
                var value = await read(rd, ct);
                while (await rd.NextResultAsync(ct)) { while (await rd.ReadAsync(ct)) { } }   // drain under the token
                return value;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
        }

        public async Task<List<ScriptExecutionResult>> ExecuteAllEnabledScriptsAsync(
            ServerConnection connection,
            string targetServer,
            CancellationToken cancellationToken = default)
        {
            var configs = LoadScriptConfigurations()
                .Where(c => c.Enabled)
                .OrderBy(c => c.ExecutionOrder)
                .ToList();

            // Use SemaphoreSlim for concurrent execution with a limit
            using var semaphore = new SemaphoreSlim(MaxConcurrency);
            var tasks = configs.Select(async config =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    return await ExecuteScriptAsync(config, connection, targetServer, cancellationToken);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            var results = await Task.WhenAll(tasks);
            return results.ToList();
        }

        /// <summary>
        /// Whether <see cref="ExportToCsv"/> puts its own ServerName column in front of the result's
        /// own columns.
        ///
        /// <para>The writer has always prefixed every row with the CONNECTION TARGET - the string the
        /// operator typed, ".\NEW2022" - in a column called ServerName, so a CSV records which server
        /// it came from. That is right for a result set that does not name its own server and wrong
        /// for one that does. sp_Blitz's output table HAS a ServerName column (the name the instance
        /// reports about itself, "MSI\NEW2022"), so the file carried TWO columns called ServerName and
        /// nothing downstream could resolve either by name. The Export Pack's sp_Blitz descriptor
        /// refused the file outright, and every pack built between 2026-07-23 and 2026-08-24 shipped
        /// WITHOUT sp_Blitz because of it (proved live, decisions 2026-08-24).</para>
        ///
        /// <para>So the column is prepended only when the result does not already carry one. Census
        /// over the shipped Config/script-configurations.json, pinned by
        /// <c>BlitzCsvContractTests.sp_Blitz_is_the_only_shipped_entry_whose_output_query_returns_a_ServerName_column</c>:
        /// sp_Blitz is the only shipped entry whose STATIC select list returns a ServerName column -
        /// SQLDBA.ORG.sp_triage and stpChecklist_Seguranca name theirs SQLInstance, sp_ineachdb and
        /// Check_BP_Servers ship no output query at all. sp_PerfCheck is EXEC-only and has no static
        /// select list for this census to read; its result columns are a runtime fact, not something
        /// this file can examine (<c>BlitzCsvContractTests.The_EXEC_only_entry_has_no_select_list_by_design_not_by_parse_failure</c>
        /// names that case explicitly rather than letting it look like the others).
        /// <b>The census was hollow for months.</b> Until 2026-08-24 the select-list parser required a
        /// literal single space on each side of "FROM" and silently returned empty for anything laid
        /// out across lines - which is exactly SQLDBA.ORG.sp_triage's shape, so its select list was
        /// never actually read and the "sp_Blitz is the only carrier" claim was true by construction of
        /// an empty result, not by measurement. Fixed the same day
        /// (<c>BlitzCsvContractTests.IsFromKeywordAt</c>, whole-word match instead of a literal
        /// six-character substring); mutating sp_triage's outer select list to add a ServerName column
        /// now turns the census test red, and
        /// <c>BlitzCsvContractTests.At_least_three_shipped_entries_produce_a_parsed_select_list</c>
        /// guards against the parser going quietly back to returning empty for everything. So exactly
        /// one file's shape changes and no other's. A user-added script whose own query returns
        /// ServerName now keeps its value instead of gaining a duplicate column it could not be read
        /// by.</para>
        ///
        /// <para>The rule lives in code and not in the config on purpose: a config property would
        /// have to reach every installed config to take effect, and installer/SQLTriage.iss ships
        /// that file <c>onlyifdoesntexist</c>. Binaries always arrive.</para>
        ///
        /// <para>Internal (InternalsVisibleTo SQLTriage.Tests) so the decision is measured on its own
        /// rather than only through a writer that needs a whole result set to answer it.</para>
        /// </summary>
        internal static bool ShouldPrependServerName(IEnumerable<string>? resultColumns)
            => resultColumns is null
               || !resultColumns.Any(c => string.Equals(c, "ServerName", StringComparison.OrdinalIgnoreCase));

        public string ExportToCsv(ScriptExecutionResult result)
        {
            if (result.Results == null || result.Results.Count == 0)
                return string.Empty;

            var sb = new StringBuilder();

            // Headers come from the first row; the connection target goes in front only when the
            // result does not already name its server (see ShouldPrependServerName).
            var columns = result.Results.First().Keys.ToList();
            var prependServerName = ShouldPrependServerName(columns);
            var headers = prependServerName
                ? new List<string> { "ServerName" }.Concat(columns).ToList()
                : columns;
            sb.AppendLine(string.Join(",", headers.Select(h => $"\"{h}\"")));

            foreach (var row in result.Results)
            {
                var values = new List<string>();
                if (prependServerName)
                    values.Add($"\"{result.ServerName}\"");

                foreach (var h in columns)
                {
                    if (row.TryGetValue(h, out var value))
                    {
                        values.Add($"\"{value?.ToString()?.Replace("\"", "\"\"") ?? ""}\"");
                    }
                    else
                    {
                        values.Add("\"\"");
                    }
                }
                sb.AppendLine(string.Join(",", values));
            }

            return sb.ToString();
        }

        /// <summary>
        /// Whether SqlQueryForOutput may run at all.
        ///
        /// <list type="bullet">
        /// <item>ExecutionParameters FAILED -&gt; never. Whatever the output table holds is NOT this
        /// run's, and for any config whose output query selects the latest persisted rows - the
        /// shipped sp_Blitz entry does, WHERE CheckDate = (SELECT MAX(CheckDate)) - running it would
        /// return the PREVIOUS run's audit and export it under today's file name.</item>
        /// <item>ExecutionParameters ran, or was empty -&gt; always.</item>
        /// <item>ExecutionParameters was skipped because ExecutionTest returned ToRun=0 -&gt; only when
        /// the config exports to CSV, which is the deliberate "load the previous execution" path.</item>
        /// </list>
        ///
        /// <para>Internal (InternalsVisibleTo SQLTriage.Tests) rather than inline, so the first
        /// clause is measured in CI. The live end-to-end proof needs a real SQL instance and is
        /// therefore skipped there; a rule that only a skipped test measures is not measured.</para>
        /// </summary>
        internal static bool ShouldRunOutputQuery(bool execParamsFailed, bool shouldRunExecParams, bool exportToCsv)
            => !execParamsFailed && (shouldRunExecParams || exportToCsv);

        /// <summary>The shipped sp_triage entry's Id in Config/script-configurations.json.</summary>
        internal const string SpTriageConfigId = "b55522c5-2c13-4ffd-9399-a0d7104cc00e";

        /// <summary>The file name the shipped sp_triage entry's ScriptPath ends with.</summary>
        internal const string SpTriageScriptFile = "SQLDBA.ORG.sp_triage.sql";

        /// <summary>The Section of the rows sp_triage writes for a step it skipped or that failed: its one conversion INSERT
        /// from #sp_triage_skipped (SpTriageSkipRowCensusTests finds it by structure).</summary>
        internal const string CouldNotRunSection = "Could not run";

        /// <summary>The sp_triage entry: its Id, or a ScriptPath that ends with the sp_triage file name.</summary>
        internal static bool IsSpTriage(ScriptConfiguration config) =>
            string.Equals(config.Id, SpTriageConfigId, StringComparison.OrdinalIgnoreCase)
            || (config.ScriptPath ?? string.Empty).EndsWith(SpTriageScriptFile, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The number of rows of an sp_triage run's output whose Section is "Could not run". Counted here, at the read,
        /// because the page never keeps the rows (FullAuditStateService.AddExecutionResult drops them). Section only: the
        /// column is found case-insensitively (a row's keys are the reader's column names, compared ordinally), and the
        /// value is trimmed and compared case-insensitively. Null when the config is not sp_triage, no output was read, or
        /// the rows carry no Section column (an edited output query); 0 when the output had no rows.
        /// Tests: StepsCouldNotRunTests; live: StepsCouldNotRunLiveTests.
        /// </summary>
        internal static int? CountStepsCouldNotRun(ScriptConfiguration config, IReadOnlyList<Dictionary<string, object>>? rows)
        {
            if (!IsSpTriage(config) || rows is null) return null;
            if (rows.Count == 0) return 0;
            var section = rows[0].Keys.FirstOrDefault(k => string.Equals(k, "Section", StringComparison.OrdinalIgnoreCase));
            if (section is null) return null;
            return System.Linq.Enumerable.Count(rows, row => row.TryGetValue(section, out var value)
                && string.Equals(value?.ToString()?.Trim(), CouldNotRunSection, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The ONE sentence a /fullaudit result surface prints for the steps sp_triage could not run (wording ruled by the
        /// product owner, 2026-11-04). Null or 0 prints nothing. Shown by Components/Shared/StepsCouldNotRunNote.razor,
        /// which the page mounts on the script card and the Execution Summary row. Guards: the census
        /// DiagnosticProcedureInstallCheckTests.Every_result_surface_shows_the_steps_that_could_not_run and the tripwire
        /// StepsCouldNotRunTests.The_page_mounts_the_note_on_the_card_and_the_summary_row.
        /// </summary>
        public static string? CouldNotRunText(int? count) =>
            count is int n && n > 0 ? $"{n} step(s) could not run" : null;

        /// <summary>
        /// Reads the rows of the result set the config asks to export: advance, then read, in one
        /// member, because the call site must not be able to do the second without the first.
        ///
        /// <para>WHY ONE MEMBER. The advance started life as its own call in ExecuteScriptAsync
        /// with its own truth table. Deleting that call left the whole suite green, because a
        /// tested function is not a used function: the rows still came back, they were just the
        /// wrong set. That is the bypass shape ScriptConfigurationMigratorTests was written for
        /// after the fence lane hit it. Folded together, the unit test below exercises the same
        /// code path the runner takes, so removing the advance turns CI red without a live
        /// instance.</para>
        ///
        /// <para>WHAT THE FOLD DOES NOT CLOSE. Deleting the CALL to this member from
        /// ExecuteScriptAsync is invisible to any unit test of the member itself, and it stayed
        /// green across the whole suite when it was measured. RuleCallSiteTests reads the call site
        /// as text and asserts result.Results is assigned from here exactly once;
        /// PerfCheckLiveSmokeTests catches the same deletion end to end, and is skipped unless an
        /// instance is named.</para>
        /// </summary>
        internal static async Task<List<Dictionary<string, object>>> ReadOutputRowsAsync(
            DbDataReader reader,
            int outputResultSetIndex,
            string scriptName,
            CancellationToken cancellationToken)
        {
            await AdvanceToOutputResultSetAsync(reader, outputResultSetIndex, scriptName, cancellationToken);

            var rows = new List<Dictionary<string, object>>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new Dictionary<string, object>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null! : reader.GetValue(i);
                }
                rows.Add(row);
            }

            return rows;
        }

        /// <summary>
        /// Moves <paramref name="reader"/> onto the result set the config asks to export, and
        /// throws when that set is not there.
        ///
        /// <para>THE RULE IS FAIL CLOSED, and the reason is the house defect class: a wrong answer
        /// that looks like a right one. If the output query comes back with fewer sets than the
        /// entry claims, the only alternative to throwing is to export whatever set the reader
        /// happens to be sitting on, which for sp_PerfCheck is a two-column server banner exported
        /// under the name of a performance audit. That CSV would be shipped, parsed and filed as
        /// this run's findings. The exception is caught by ExecuteScriptAsync's generic handler,
        /// which composes the message and leaves Success = false, so Full Audit raises it as an
        /// Error rather than a Warning.</para>
        ///
        /// <para>Static and internal so the decision is unit-tested as a truth table in CI. The
        /// live proof needs a real instance and a real two-set procedure, which only
        /// PerfCheckLiveSmokeTests has.</para>
        /// </summary>
        internal static async Task AdvanceToOutputResultSetAsync(
            DbDataReader reader,
            int outputResultSetIndex,
            string scriptName,
            CancellationToken cancellationToken)
        {
            if (outputResultSetIndex < 0)
            {
                throw new InvalidOperationException(
                    $"'{scriptName}' has OutputResultSetIndex {outputResultSetIndex}. Result sets are "
                    + "counted from 0 and a negative index names no set at all, so there is nothing "
                    + "safe to export.");
            }

            for (int advanced = 0; advanced < outputResultSetIndex; advanced++)
            {
                if (!await reader.NextResultAsync(cancellationToken))
                {
                    throw new InvalidOperationException(
                        $"'{scriptName}' is configured to export result set {outputResultSetIndex} of "
                        + $"its output query, but the query returned only {advanced + 1}. Exporting an "
                        + "earlier set instead would ship the wrong columns under this script's name, "
                        + "so the run fails here rather than producing a plausible CSV.");
                }
            }
        }

        /// <summary>
        /// Whether Full Audit should raise a "No-Rows" issue for a script that succeeded and
        /// returned nothing.
        ///
        /// <para>Zero rows means two opposite things depending on the script. For sp_Blitz and
        /// sp_triage the output query reads a table the run has just written, so an empty result is
        /// a broken export and the operator has to know. For sp_PerfCheck the rows ARE the problems
        /// found, so an empty result is a clean bill of health, and flagging it every run would
        /// train the operator to dismiss this modal unread. <see
        /// cref="Models.ScriptConfiguration.EmptyResultIsNormal"/> is which of the two a given entry
        /// is; it defaults to false, so nothing that predates it changes behaviour.</para>
        ///
        /// <para>Here rather than inline in Pages/FullAudit.razor so CI measures the rule. A
        /// decision that only exists inside a Blazor component method is a decision no test reaches.
        /// That buys the rule and not its use: reverting the call site to the old inline predicate
        /// left the whole suite green, and nothing renders Full Audit in CI or in the live harness,
        /// so the operator would have been told every clean server was broken with no signal
        /// anywhere. RuleCallSiteTests reads Pages/FullAudit.razor as text and asserts the guard on
        /// the "No-Rows" issue is this member. A text tripwire proves the call is written, not that
        /// it runs, and it is the only instrument that reaches this call site at all.</para>
        /// </summary>
        internal static bool ShouldRaiseNoRowsIssue(ScriptConfiguration? config, int rowsAffected)
            => config is not null
               && config.ExportToCsv
               && !config.EmptyResultIsNormal
               && rowsAffected == 0;

        /// <summary>
        /// The given path if nothing is there, else the same name with " (2)", " (3)" and so on before
        /// the extension. Never returns a path that exists, so an export cannot destroy an earlier one.
        ///
        /// <para>Internal (InternalsVisibleTo SQLTriage.Tests) so the no-overwrite rule is measured on
        /// its own. It gives up after 99 attempts and returns a name carrying a millisecond suffix,
        /// which cannot collide in practice and still cannot silently overwrite: the caller writes it
        /// only after this returns.</para>
        /// </summary>
        internal static string NextFreeExportPath(string desiredPath, out bool collided)
        {
            collided = false;
            if (!File.Exists(desiredPath)) return desiredPath;

            collided = true;
            var dir  = Path.GetDirectoryName(desiredPath) ?? "";
            var stem = Path.GetFileNameWithoutExtension(desiredPath);
            var ext  = Path.GetExtension(desiredPath);
            for (var n = 2; n <= 99; n++)
            {
                var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
                if (!File.Exists(candidate)) return candidate;
            }
            return Path.Combine(dir, $"{stem}_{DateTime.Now:fffffff}{ext}");
        }

        private void ExportScriptToCsv(ScriptExecutionResult result, Action<string, bool, string>? onBlobUploadResult)
        {
            if (result.Results == null || result.Results.Count == 0)
                return;

            var csv = ExportToCsv(result);
            var outputFolder = Path.Combine(AppContext.BaseDirectory, "output");

            // Ensure output directory exists
            if (!Directory.Exists(outputFolder))
                Directory.CreateDirectory(outputFolder);

            // Sanitize file name to prevent path traversal and invalid characters
            var sanitizedServerName = SanitizeFileName(result.ServerName);
            var sanitizedScriptName = SanitizeFileName(result.ScriptName);

            // CSV only — the unconditional parallel .json twin was retired (Phase D / D3,
            // decision 2026-06-30): nothing in the app or pipeline consumed it, and it doubled
            // the PII-bearing files in output/. (FullAudit's AutoExportAuditJson is separate:
            // an opt-in user setting, off by default.)
            //
            // ⚠ THE STAMP IS THIS EXPORT'S, NOT THE PROCESS'S. It used to be a field initialised at
            // construction, so every export a runner instance ever made carried the timestamp of when
            // the runner was BUILT. Two exports of one script against one server in one process
            // therefore resolved to one file name and the second silently destroyed the first: proved
            // live, two exports produced ONE file, the survivor held run two, no log line, no warning.
            // A long-lived host makes that worse the longer it runs, because the stamp keeps aging
            // while the data keeps changing.
            var csvFileName = Path.Combine(outputFolder,
                $"{sanitizedServerName}_{sanitizedScriptName}_{DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture)}.csv");

            // Same second, same server, same script: still a collision, and an overwrite here would be
            // the same silent destruction wearing a shorter window. Take the next free name and say so.
            csvFileName = NextFreeExportPath(csvFileName, out var collided);
            if (collided)
                _logger.LogWarning("An export for {Script} on {Server} already existed for this second; writing {FileName} instead of overwriting it.",
                    result.ScriptName, LogAnon.S(result.ServerName), Path.GetFileName(csvFileName));

            try
            {
                // Write CSV directly - no need to re-read the file afterward
                File.WriteAllText(csvFileName, csv, Encoding.UTF8);
                _logger.LogInformation("CSV exported to {FileName}", csvFileName);

                // Auto-upload to Azure if enabled — fire-and-forget, never fails the export
                if (_blobExport is { IsConfigured: true, AutoUploadCsvs: true })
                {
                    var fileName = Path.GetFileName(csvFileName);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var uploadResult = await _blobExport.UploadLocalCsvAsync(csvFileName, result.ServerName);
                            if (uploadResult.Success)
                                onBlobUploadResult?.Invoke(fileName, true, uploadResult.Message);
                            else
                                onBlobUploadResult?.Invoke(fileName, false, uploadResult.Message);
                        }
                        catch (Exception uploadEx)
                        {
                            // The exception text passes SasRedactor before the log or the toast; the exception object
                            // never reaches ILogger (a blob request's message can carry the SAS-bearing URI).
                            var reason = Services.SafeErrorText.ForResult(uploadEx, _logger);
                            _logger.LogWarning("Azure auto-upload failed for {FileName} (non-blocking): {Error}", csvFileName, reason);
                            onBlobUploadResult?.Invoke(fileName, false, reason);
                        }
                    });
                }
                else
                {
                    _blobExport?.NoteSkippedUpload();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error exporting files to {FileName}", csvFileName);
            }
        }

        public void DownloadCsv(string csvContent, string fileName)
        {
            var bytes = Encoding.UTF8.GetBytes(csvContent);
            var base64 = Convert.ToBase64String(bytes);

            // In Blazor, we'll return the bytes and let the UI handle download
            // This is a placeholder for the actual download logic
            _logger.LogInformation("CSV content generated for {FileName}, {Size} bytes", fileName, csvContent.Length);
        }

        private string? ExtractProcedureName(string sql)
        {
            // Try to extract procedure name from patterns like:
            // EXEC [dbo].[sp_Blitz] @Param1 = 1
            // EXEC dbo.stpSecurity_Checklist
            // EXEC  [dbo].[sp_triage(c)]

            var match = System.Text.RegularExpressions.Regex.Match(
                sql,
                @"EXEC\s+(?:\[?\w+\]?\.?\[?)([^\s\]@]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            return match.Success ? match.Groups[1].Value.Trim('[', ']') : null;
        }

        private async Task<bool> ProcedureExistsAsync(SqlConnection connection, string procedureName, CancellationToken cancellationToken)
        {
            try
            {
                // First try without schema
                using var command = connection.CreateCommand();
                command.CommandText = @"
                    SELECT COUNT(*) FROM sys.objects
                    WHERE type = 'P' AND name = @ProcName
                    AND is_ms_shipped = 0";
                command.Parameters.AddWithValue("@ProcName", procedureName);
                var count = (int)(await command.ExecuteScalarAsync(cancellationToken))!;

                if (count > 0) return true;

                // Try with common schema prefixes
                foreach (var schema in new[] { "dbo", "guest", "sys" })
                {
                    using var cmd2 = connection.CreateCommand();
                    cmd2.CommandText = @"
                        SELECT COUNT(*) FROM sys.objects o
                        INNER JOIN sys.schemas s ON o.schema_id = s.schema_id
                        WHERE o.type = 'P' AND o.name = @ProcName
                        AND s.name = @Schema AND o.is_ms_shipped = 0";
                    cmd2.Parameters.AddWithValue("@ProcName", procedureName);
                    cmd2.Parameters.AddWithValue("@Schema", schema);
                    if ((int)(await cmd2.ExecuteScalarAsync(cancellationToken))! > 0) return true;
                }

                return false;
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, cancellationToken))
            {
                // K5: a cancelled existence read is not "assume it exists"; the cancellation goes up to ExecuteScriptAsync.
                CancellationClassifier.LogCoincident(_logger, ex);
                if (ex is OperationCanceledException) throw;
                throw new OperationCanceledException("Operation cancelled", ex, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error checking if procedure {Proc} exists", procedureName);
                return true; // If we can't check, assume it exists to avoid false negatives
            }
        }

        /// <summary>
        /// Validates script path to prevent path traversal attacks
        /// </summary>
        internal static bool IsValidScriptPath(string scriptPath)
        {
            if (string.IsNullOrWhiteSpace(scriptPath))
                return false;

            var normalizedPath = scriptPath.Replace('\\', '/').ToLowerInvariant();

            if (normalizedPath.Contains("../") || normalizedPath.Contains("..\\"))
                return false;

            if (normalizedPath.StartsWith("/") || normalizedPath.StartsWith("c:"))
                return false;

            var extension = Path.GetExtension(scriptPath).ToLowerInvariant();
            if (extension != ".sql" && extension != ".txt")
                return false;

            return true;
        }

        /// <summary>
        /// Sanitizes a file name to prevent path traversal and invalid characters
        /// </summary>
        private static string SanitizeFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return "unnamed";

            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = fileName;

            foreach (var c in invalidChars)
                sanitized = sanitized.Replace(c, '_');

            sanitized = sanitized.Replace("../", "_").Replace("..\\", "_");

            if (sanitized.Length > 100)
                sanitized = sanitized.Substring(0, 100);

            return sanitized;
        }

        /// <summary>
        /// The files <see cref="LoadScriptConfigurations"/> reads, in the order it tries them. The first
        /// that exists wins; when none exists it warns naming the last one and loads nothing.
        ///
        /// <para>INVARIANT: a test that must write the loader's own input gets the path from here,
        /// never by naming the folder. ShippedConfigResolutionCensusTests forbids naming it, and the
        /// tests' ShippedConfig helper resolves config.default\, which this loader never reads.
        /// ScriptConfigurationMigratorTests wrote config.default\ until 2026-09-22: it was red on every
        /// freshly built test bin and passed without migrating anything once Config\ had been seeded.</para>
        ///
        /// <para>Placed at the end of the class on purpose: other files cite line numbers in this one
        /// (RuleCallSiteTests, PayloadConfigSplitTests, RuntimeWriteFolderCensusTests, SQLTriage.csproj),
        /// and adding it here moved none of them.</para>
        /// </summary>
        internal static IReadOnlyList<string> ConfigPathCandidates(string baseDirectory) => new[]
        {
            Path.Combine(baseDirectory, "Config", "script-configurations.json"),
            Path.Combine(baseDirectory, "script-configurations.json"),
        };
    }
}
