/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT K5 (lane antigravity-waves-1-7-land; queue item cancelled-read-logged-as-failure-class): <b>a cancelled
/// read is not a failure.</b> When the operation's token is cancelled, no catch logs a failure, marks a record Failed,
/// shows an error or retries. Every catch that can see a cancellation decides through ONE shared function,
/// <see cref="CancellationClassifier.IsCancelled"/>, written as a guard BEFORE the failure catch:
/// <c>catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(log, ex); throw; }</c>.
///
/// <para>INVARIANT K6, stage A (same lane): <b>no silent failure.</b> An empty catch block says why in a comment, and
/// the bool a timed <c>Wait</c> returns is never thrown away (a stop that timed out must leave a trace).</para>
///
/// <para><b>HOW THE SET IS FOUND: FROM SYNTAX TREES, with no pinned count.</b> <see cref="ProductSyntaxTrees.Load"/>
/// parses every <c>.cs</c> file the product compiles (the folder tree under the repo root minus the
/// <c>Compile Remove</c> items read from SQLTriage.csproj's own XML, so App.xaml.cs, MainWindow.xaml.cs, Cli and Mcp are
/// in) and the C# the Razor generator wrote for every page (through <see cref="RazorGeneratedSources"/>; no
/// <c>.razor</c> text is read). <see cref="CatchCensus"/> then walks every <c>try</c> statement and every catch clause.</para>
///
/// <para><b>THE K5 RULE.</b> A try statement is in the population when its try block uses a cancellation token the
/// member can name (a parameter, local, field or property whose declared type names CancellationToken or
/// CancellationTokenSource, or any <c>.Token</c> read, handed to a call as an argument; or ThrowIfCancellationRequested), or when it has an
/// OperationCanceledException / TaskCanceledException clause. In such a statement, a catch that can receive a
/// cancellation (no type, Exception, SqlException, DbException, InvalidOperationException, ObjectDisposedException,
/// AggregateException; or an unfiltered OperationCanceledException clause) and whose body is a FAILURE PATH must come
/// after a classifier guard in the same statement, or carry the negated filter itself
/// (<c>when (!CancellationClassifier.IsCancelled(ex, ct))</c>). A guard is <c>catch (Exception ex)</c> whose filter
/// calls <c>CancellationClassifier.IsCancelled(ex, tok)</c> with its OWN exception variable and a token the member
/// owns (a parameter, a local, or a READONLY field; a field a later call can replace is refused), whose body is not
/// itself a failure path and calls <c>CancellationClassifier.LogCoincident</c>. The older inline form
/// <c>when (ct.IsCancellationRequested)</c> is NOT a guard: it cannot see a cancel that arrives as a SqlException
/// under another caller's token, and it has no Debug line for a real failure that coincided.</para>
///
/// <para><b>A FAILURE HANDED BACK AS A VALUE (A1-G01).</b> A catch that can receive a cancellation and logs nothing is
/// still a failure path when it RETURNS, or assigns to a name its member returns, a value built from the exception it
/// caught (<see cref="CatchCensus.BuiltFailureValue"/>): <c>catch (SqlException ex) { return Classify(ex); }</c>
/// reports a cancelled read to its caller as a failed one. Read structurally (the catch variable, and the locals of
/// the catch body initialised from it, followed into each return and assignment), not from names. A catch that
/// returns a constant, or a value that does not use the exception, is NOT in this arm: it has no brief row.</para>
///
/// <para><b>CLASSES IT PRINTS AND DOES NOT FAIL.</b> "no failure path": an OperationCanceledException clause in a
/// statement with no failure catch (the clause stays as it is). "timeout branch": an OperationCanceledException
/// clause whose filter tests a timeout source or negates a token (the caller-token guard goes before it).</para>
///
/// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> It reads SYNTAX and does not bind symbols. (1) "Failure path" is
/// decided from the NAMES of what the catch body calls and assigns (<see cref="CatchCensus.FailureReason"/>): a log
/// call at Warning or above, a ShowError / ShowWarning toast or a SafeErrorText sentence, a member whose name holds
/// "fail" or "faulted" in any case, an assignment to a member whose name holds "Error" or <c>Success = false</c> (neither counts
/// when the same body records the word Cancelled: that is the cancel being recorded on a trace or a run), or a retry
/// (Task.Delay, Thread.Sleep, an attempt or retry counter). A failure written under another name is not seen; that
/// part is a TRIPWIRE on names, not a guarantee. (2) A token reached only through a method call or an untyped
/// <c>var</c> is not recognised, so a try block that uses one and has no OperationCanceledException clause is outside
/// the population. (3) When a member owns two tokens the census cannot tell which one the call used; it checks only
/// that the guard's token is one the member owns. (4) A field declared in another file of a partial class is not seen
/// as readonly, so a guard that names it is refused: capture it in a local first.</para>
///
/// <para><b>EXEMPTIONS</b> (<see cref="Exempt"/>) are keyed by file, member, caught type and the catch body's first
/// statement text, never by an ordinal: a guard clause inserted beside an exempt catch does not move its key, and a
/// new catch in the same member is not exempt.</para>
/// </summary>
public sealed class CancelledReadLoggedAsFailureCensusTests
{
    private readonly ITestOutputHelper _out;

    public CancelledReadLoggedAsFailureCensusTests(ITestOutputHelper output) => _out = output;

    private const string WhatIsRead =
        "the catch clauses the K5 and K6 censuses read from the Razor-generated documents (embedded in a Release build only)";

    private const string BreakerReason =
        "asks the caller's own token inside the catch: CountsAsOffline(ex, cancellationToken) -> "
        + "CallerAbandonment.WasAbandoned, so a cancelled caller records no breaker failure, and the rest of the catch "
        + "serves the panel from cache and logs no failure. Guards: BreakerFeedCensusTests, CancelledLoadBreakerTests.";

    private const string BreakerFirstStatement = "if (CountsAsOffline(ex, cancellationToken)) _stateTracker.RecordFailure();";

    // ── W1R1 (lane antigravity-waves-1-7-land, stage A2 wave 1; brief "A2 wave 1 rulings"): K5's invariant is about READS.
    // On a write path that changes a client server, a cancel during apply, verify or rollback is RECORDED (failure or
    // unknown), never dropped; and a method whose only token is its own budget treats its firing as a timeout, which is
    // a failure. Each reason below says which of the two holds at its site.
    private const string W1R1ChangeRecord =
        "W1R1, a write path that changes a client server: this catch records what happened to the change (could not run, "
        + "applied but not verified, rollback failed, or what was left behind) in the result the executor returns. That "
        + "record must be returned when the token is cancelled too: a cancel during apply, verify or rollback is recorded, never dropped.";

    private const string W1R1PreApplyRead =
        "W1R1, a read inside a remediation executor's write method, made before the change is sent: the catch returns the "
        + "could-not-run result that names the read that failed, and nothing has reached the server. The ruling exempts the "
        + "executor's Execute and Rollback catches as one write path: the outcome of an attempt is recorded, never dropped.";

    private const string W1R1RunnerRecord =
        "W1R1, the runner's own record of an apply or an undo that threw: it logs, writes the audit row and flushes it "
        + "(the apply also refunds its reservation; the undo returns Unconfirmed). A cancel here is recorded, never dropped.";

    private const string W1R1ConfigApplyConnect =
        "W1R1, a server config APPLY run: a connect failure returns this instance's own result (refused, with the reason), "
        + "so the run reports every instance it was asked to change; nothing was sent to this one.";

    private const string W1R1ConfigApplyLost =
        "W1R1, a server config APPLY run that lost its connection part-way: the server may be half-changed, so the loss is "
        + "added to the batch errors and the run goes on to export and audit what it captured, under a cancelled token too.";

    private const string W1R1ConfigApplyRollbackFile =
        "W1R1, a server config APPLY run that has already run: writing its rollback script failed, and the error is kept for "
        + "the result so the operator is told there is no rollback script. Never dropped as a cancel.";

    private const string W1R1ConfigLane =
        "W1R1, the lane loop of a server config preview or apply run: it records one state per instance, and an instance "
        + "whose run threw is marked failed with the reason, so an apply that stopped part-way stays visible.";

    private const string W1R1PrintOwnTimeout =
        "W1R1, own budget: the only token in this try is a CancellationTokenSource the method makes itself with a deadline; "
        + "no caller token exists, so a cancellation here is that timeout, and a timeout is a failure (the PDF was not written).";

    private const string W1R1RestoreOwnBudget =
        "W1R1, own budget on a write: the restore uses its own RestoreBudget token and never the caller's, and it puts server "
        + "settings back after an audit. A restore that did not finish is reported with the statement to run by hand, never dropped.";

    private const string W1R1CleanupOwnBudget =
        "W1R1, own budget on a write: the clean-up drops what the run created under its own DropBudget token (declared in "
        + "DisposeAsync; DropOneAsync is called only with it). When it fires the clean-up timed out, which the warning must report.";

    private const string W1R1UpdateCheckNoToken =
        "W1R1, no token: CheckForUpdatesAsync takes no cancellation token, so there is no caller cancel to classify; the "
        + "HttpClient timeout is caught by the TaskCanceledException clause above it and reported as a timeout.";

    // ── W2R1 (stage A2 wave 2; brief "A2 wave 2 rulings"): the UI owners' write paths and the one call with no caller token.
    private const string W2R1RunJobOwnBudget =
        "W2R1 (W1R1, own budget on a write): ExecuteRunJob starts a SQL Agent job through OnRunJob, and the only token in "
        + "the try is a CancellationTokenSource the method makes itself with a 30 second deadline; no caller can cancel it, "
        + "so its firing is a timeout, shown as Failed with the reason.";

    private const string W2R1IndexCancelRecorded =
        "W2R1 (W1R1, a write path that changes a client server): the operator's own Cancel of CREATE INDEX is journaled as "
        + "Cancelled, because the server-side effect is unknown, and shown as a toast; the cancel is recorded, never dropped.";

    private const string W2R1IndexFailureRecorded =
        "W2R1 (W1R1, a write path that changes a client server): a failure while CREATE INDEX runs is journaled as Failed "
        + "with its reference and shown; what happened to the change is recorded, never dropped.";

    private const string W2R1ManifestNoToken =
        "W2R1, no caller token: GenerateManifestAsync hands the manifest export CancellationToken.None, so nothing can "
        + "cancel it and there is no cancellation to classify.";

    // ── T3-R0 (stage A2 tail 3; brief "A2 tail-3 rulings"): MainWindow.Window_Closing has no caller token.
    private const string T3R0ClosingOwnBudget =
        "T3-R0 (W1R1, own budget): the only token in Window_Closing is the handler's own 8-second CancellationTokenSource "
        + "around the server-mode stop; its firing IS the timeout, a failure to stop in time, so the Warning is true.";

    private const string T3R0ClosingNoCallerToken =
        "T3-R0, no caller token: a window Closing handler is handed no cancellation token, so there is no caller cancel to "
        + "classify; the inner clause owns the 8-second budget, and what reaches this catch is a real error while stopping.";

    /// <summary>
    /// K5 exemptions: a failure catch that is right as it stands, with the reason. Key =
    /// <see cref="CatchCensus.Key"/>(file, Type.Member, caught type, first statement of the catch body).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [CatchCensus.Key("Data/Caching/CachingQueryExecutor.cs", "CachingQueryExecutor.ExecuteQueryInternalAsync", "Exception", BreakerFirstStatement)] = BreakerReason,
        [CatchCensus.Key("Data/Caching/CachingQueryExecutor.cs", "CachingQueryExecutor.DeltaFetchTimeSeriesAsync", "Exception", BreakerFirstStatement)] = BreakerReason,
        [CatchCensus.Key("Data/Caching/CachingQueryExecutor.cs", "CachingQueryExecutor.FullFetchTimeSeriesAsync", "Exception", BreakerFirstStatement)] = BreakerReason,
        [CatchCensus.Key("Data/Caching/CachingQueryExecutor.cs", "CachingQueryExecutor.FetchWithFallbackBarGaugeAsync", "Exception", BreakerFirstStatement)] = BreakerReason,
        [CatchCensus.Key("Data/Caching/CachingQueryExecutor.cs", "CachingQueryExecutor.FetchWithFallbackCheckStatusAsync", "Exception", BreakerFirstStatement)] = BreakerReason,

        // W1R1 write-path and own-budget rows (62), keyed by the catch body's first statement.
        [CatchCensus.Key("Data/AutoUpdateService.cs", "AutoUpdateService.CheckForUpdatesAsync", "Exception", "LastCheckState = UpdateCheckState.Failed;")] = W1R1UpdateCheckNoToken,
        [CatchCensus.Key("Data/Services/DiagnosticProcedureCleanup.cs", "DiagnosticProcedureCleanup.DisposeAsync", "Exception", "_warnings.Add($\"Clean-up on {_server}: could not remove the procedures and result tables this run created ({SafeErrorText.ForResult(ex, _logger)}). \" + \"Check by hand: SELECT name, create_date FROM master.sys.procedures WHERE name IN (\" + string.Join(\", \", Candidates.Select(n => \"N'\" + n.Replace(\"'\", \"''\") + \"'\")) + \");\" + (TableCandidates.Count == 0 ? \"\" : \" SELECT name, create_date FROM master.sys.tables WHERE name IN (\" + string.Join(\", \", TableCandidates.Select(n => \"N'\" + n.Replace(\"'\", \"''\") + \"'\")) + \");\") + (_unmeasuredTables.Count == 0 ? \"\" : \" Not removed in any case, because their script changed after SQLTriage measured it: \" + string.Join(\", \", _unmeasuredTables.Select(n => \"dbo.\" + n)) + \".\"));")] = W1R1CleanupOwnBudget,
        [CatchCensus.Key("Data/Services/DiagnosticProcedureCleanup.cs", "DiagnosticProcedureCleanup.DropOneAsync", "Exception", "var exSafe = SafeErrorText.ForResult(ex, _logger, FixContext.OwnLimitQuery);")] = W1R1CleanupOwnBudget,
        [CatchCensus.Key("Data/Services/PrintService.cs", "PrintService.PrintToPdfAsync", "Exception", "var exSafe = SafeErrorText.ForResult(ex, _logger);")] = W1R1PrintOwnTimeout,
        [CatchCensus.Key("Data/Services/PrintService.cs", "PrintService.PrintHtmlToPdfAsync", "Exception", "var exSafe = SafeErrorText.ForResult(ex, _logger);")] = W1R1PrintOwnTimeout,
        [CatchCensus.Key("Data/Services/RawDiagnosticsSettingGuard.cs", "RawDiagnosticsSettingGuard.RestoreAsync", "Exception", "var exSafe = SafeErrorText.ForResult(ex, _logger);")] = W1R1RestoreOwnBudget,
        [CatchCensus.Key("Data/Services/RawDiagnosticsSettingGuard.cs", "RawDiagnosticsSettingGuard.RestoreAsync", "Exception", "var names = string.Join(\", \", Options.Select(o => \"'\" + o + \"'\"));")] = W1R1RestoreOwnBudget,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "SqlException", "return PermsAwareFailure(ex, \"Index existence snapshot failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "Exception", "bool committed = false;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCreateIndexAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = verifyError, RollbackState = RemediationRollbackState.Failed, RollbackError = $\"Rollback failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgPrimaryGuardAsync", "SqlException", "return PermsAwareFailure(ex, \"Agent availability probe failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgPrimaryGuardAsync", "SqlException", "return PermsAwareFailure(ex, \"AG primary guard snapshot failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgPrimaryGuardAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgPrimaryGuardAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.TryRollbackGuardAsync", "Exception", "return (RemediationRollbackState.Failed, $\"Rollback failed: {SafeErrorText.ForResult(ex, _logger)}\");")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentJobSyncAsync", "Exception", "if (ex is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentJobSyncAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteDeleteExtraJobAsync", "SqlException", "return PermsAwareFailure(ex, $\"Deleting '{jobName}' failed\");")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.RestoreJobAsync", "Exception", "return (RemediationRollbackState.Failed, $\"Rollback failed: {SafeErrorText.ForResult(ex, _logger)}\");")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentAlertPackAsync", "SqlException", "return PermsAwareFailure(ex, \"Agent availability probe failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentAlertPackAsync", "SqlException", "return PermsAwareFailure(ex, \"Agent alert pack snapshot failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentAlertPackAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentAlertPackAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteAgentAlertPackAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = verifyError, RollbackState = RemediationRollbackState.Failed, RollbackError = $\"Rollback failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionInstallAsync", "SqlException", "return PermsAwareFailure(ex, \"Maintenance Solution install snapshot failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionInstallAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionInstallAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionInstallAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = verifyError, RollbackState = RemediationRollbackState.Failed, RollbackError = $\"Rollback failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionScheduleAsync", "SqlException", "return PermsAwareFailure(ex, \"Agent availability probe failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionScheduleAsync", "SqlException", "return PermsAwareFailure(ex, \"Schedule job existence snapshot failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionScheduleAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionScheduleAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteMaintenanceSolutionScheduleAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = verifyError, RollbackState = RemediationRollbackState.Failed, RollbackError = $\"Rollback failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteBackupDatabaseNowAsync", "SqlException", "return PermsAwareFailure(ex, \"Database state probe failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteBackupDatabaseNowAsync", "SqlException", "return PermsAwareFailure(ex, \"Backup-size estimate failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteBackupDatabaseNowAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteBackupDatabaseNowAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCheckDbNowAsync", "SqlException", "return PermsAwareFailure(ex, \"Database state probe failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCheckDbNowAsync", "SqlException", "return PermsAwareFailure(ex, \"Database-size read failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteCheckDbNowAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteConfigurationAsync", "SqlException", "return PermsAwareFailure(ex, $\"Snapshot read failed for '{name}'\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteConfigurationAsync", "SqlException", "return PermsAwareFailure(ex, \"Snapshot read failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteConfigurationAsync", "SqlException", "var (sideNoteApply, _) = await RestoreSideEffectOptionsAsync(connString, applySql, t.Operation.ConfigName, configuredBefore, ct).ConfigureAwait(false);")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteConfigurationAsync", "SqlException", "var (sideNoteA, _) = await RestoreSideEffectOptionsAsync(connString, applySql, t.Operation.ConfigName, configuredBefore, ct).ConfigureAwait(false);")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteConfigurationAsync", "SqlException", "var (sideNoteF, _) = await RestoreSideEffectOptionsAsync(connString, applySql, t.Operation.ConfigName, configuredBefore, ct).ConfigureAwait(false);")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.RollBackConfigurationAsync", "SqlException", "return NoUndo($\"the pre-undo read of '{touched}' failed ({SafeErrorText.ForResult(ex, _logger)}), so nothing was \" + \"sent to the server.\", PermissionDeniedErrors.Contains(ex.Number));")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.RollBackConfigurationAsync", "SqlException", "var (failNote, _) = await RestoreSideEffectOptionsAsync( connString, inverseSql, t.Operation.ConfigName, configuredBefore, ct).ConfigureAwait(false);")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.RestoreSideEffectOptionsAsync", "SqlException", "note.Append($\" '{name}' could not be re-read after this change, so it was left as the fix set it ({SafeErrorText.ForResult(ex, null)}).\");")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.RestoreSideEffectOptionsAsync", "SqlException", "note.Append($\" '{name}' was changed by this fix to make the change possible, and putting it back to {value} failed ({SafeErrorText.ForResult(ex, null)}).\");")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteDbSetOptionAsync", "SqlException", "return PermsAwareFailure(ex, \"Offenders snapshot failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteDbSetOptionAsync", "Exception", "if (applyEx is OperationCanceledException) throw;")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteDbSetOptionAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.RollbackDbSetOptionAsync", "Exception", "ranAndFailed.Add($\"{db}: {SafeErrorText.ForResult(ex, _logger)}\");")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteViaDbatoolsAsync", "SqlException", "return PermsAwareFailure(ex, \"Snapshot read failed\");")] = W1R1PreApplyRead,
        [CatchCensus.Key("Data/Services/Remediation/DbatoolsRemediationExecutor.cs", "DbatoolsRemediationExecutor.ExecuteViaDbatoolsAsync", "SqlException", "return new RemediationExecution { Outcome = RemediationOutcome.AppliedVerifyFailed, Error = $\"Verify read failed: {SafeErrorText.ForResult(ex, _logger)}\", IsPermissionDenied = PermissionDeniedErrors.Contains(ex.Number) };")] = W1R1ChangeRecord,
        [CatchCensus.Key("Data/Services/Remediation/RemediationRunner.cs", "RemediationRunner.ApplyCoreAsync", "Exception", "var exSafe = SafeErrorText.ForResult(ex, _logger);")] = W1R1RunnerRecord,
        [CatchCensus.Key("Data/Services/Remediation/RemediationRunner.cs", "RemediationRunner.RollBackCoreAsync", "Exception", "var exSafe = SafeErrorText.ForResult(ex, _logger);")] = W1R1RunnerRecord,
        [CatchCensus.Key("Data/Services/ServerConfigRunState.cs", "ServerConfigRunState.RunLaneAsync", "Exception", "status.State = StateFailed;")] = W1R1ConfigLane,
        [CatchCensus.Key("Data/Services/ServerConfigScriptService.cs", "ServerConfigScriptService.RunApplyForInstanceAsync", "SqlException", "var reason = $\"Could not connect to {instanceName}: {SafeErrorText.ForResult(ex, _logger)}\";")] = W1R1ConfigApplyConnect,
        [CatchCensus.Key("Data/Services/ServerConfigScriptService.cs", "ServerConfigScriptService.RunApplyForInstanceAsync", "InvalidOperationException", "var lossMessage = $\"Connection lost mid-run: {SafeErrorText.ForResult(ex, _logger)}\";")] = W1R1ConfigApplyLost,
        [CatchCensus.Key("Data/Services/ServerConfigScriptService.cs", "ServerConfigScriptService.RunApplyForInstanceAsync", "Exception", "rollbackError = $\"Writing it to {outputDir} failed: {SafeErrorText.ForResult(ex, _logger)}\";")] = W1R1ConfigApplyRollbackFile,

        // W2R1 rows (4), keyed by the catch body's first statement.
        [CatchCensus.Key("Components/Shared/DataGrid.razor", "DataGrid.ExecuteRunJob", "Exception", "_runJobStates[rowIndex] = RunJobState.Failed;")] = W2R1RunJobOwnBudget,
        [CatchCensus.Key("Components/Shared/QueryPlanModal.razor", "QueryPlanModal.ExecuteSingleIndex", "OperationCanceledException", "await JournalOutcome(SQLTriage.Data.AuditLogService.DdlOutcomes.Cancelled, journaledServer, journaledDdl);")] = W2R1IndexCancelRecorded,
        [CatchCensus.Key("Components/Shared/QueryPlanModal.razor", "QueryPlanModal.ExecuteSingleIndex", "Exception", "var safe = SafeErrorText.ForResult(ex, Logger, out var reference);")] = W2R1IndexFailureRecorded,
        [CatchCensus.Key("Pages/Portal/PublishToPortal.razor.cs", "PublishToPortal.GenerateManifestAsync", "Exception", "AppendLine($\"FAIL: manifest generation failed: {SQLTriage.Data.Services.SafeErrorText.For(ex, UserState, Logger)}\");")] = W2R1ManifestNoToken,

        // T3-R0 rows (2), keyed by the catch body's first statement.
        [CatchCensus.Key("MainWindow.xaml.cs", "MainWindow.Window_Closing", "OperationCanceledException", "_logger?.LogWarning(\"Server mode stop timed out after 8 seconds\");")] = T3R0ClosingOwnBudget,
        [CatchCensus.Key("MainWindow.xaml.cs", "MainWindow.Window_Closing", "Exception", "_logger?.LogWarning(ex, \"Error stopping server mode during close\");")] = T3R0ClosingNoCallerToken,
    };

    /// <summary>K6 exemptions for a discarded timed Wait, same key shape (caught type = "Wait", text = the statement).</summary>
    internal static readonly IReadOnlyDictionary<string, string> ExemptDiscardedWaits = new Dictionary<string, string>(StringComparer.Ordinal);

    // ── K5 ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_failure_catch_that_can_see_a_cancellation_asks_CancellationClassifier()
    {
        var trees = ProductSyntaxTrees.Load(_out, WhatIsRead);
        var findings = trees.SelectMany(CatchCensus.CancelFindings).ToList();

        foreach (var group in findings.GroupBy(f => f.Class).OrderBy(g => g.Key, StringComparer.Ordinal))
            _out.WriteLine($"class '{group.Key}': {group.Count()} clause(s)");
        foreach (var f in findings.Where(f => f.Class is CatchCensus.NoFailurePath or CatchCensus.TimeoutBranch))
            _out.WriteLine($"{f.Class}: {f.Where}");

        var seenKeys = new HashSet<string>(findings.Where(f => f.Red).Select(f => f.Key), StringComparer.Ordinal);
        var offences = findings.Where(f => f.Red && !Exempt.ContainsKey(f.Key))
            .OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line)
            .Select(f => $"{f.Where} [{f.CaughtType}] {f.Detail}")
            .ToList();
        var stale = Exempt.Keys.Where(k => !seenKeys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => "STALE EXEMPTION " + k + ": no failure catch has this file, member, caught type and first statement any more. Remove the row.")
            .ToList();
        var thin = Exempt.Where(kv => kv.Value.Trim().Length < 40).Select(kv => "EXEMPTION WITHOUT A REASON " + kv.Key).ToList();

        Assert.True(offences.Count == 0 && stale.Count == 0 && thin.Count == 0,
            "A CANCELLED READ CAN BE REPORTED AS A FAILURE HERE (K5). Each catch below logs, shows or records a failure, "
            + "or retries, in a try statement that can receive a cancellation, and no clause before it asks "
            + "CancellationClassifier.IsCancelled. WHAT TO DO: put this clause before it, with the token the call used "
            + "(a parameter, a local captured before the first await, or a readonly field):\n"
            + "    catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(log, ex); throw; }\n"
            + "(or return quietly instead of throw, where the member did so before). A guard line below says what is "
            + "wrong with a guard that is already there.\n"
            + string.Join("\n", offences.Concat(stale).Concat(thin)));
    }

    // ── K6, stage A ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_empty_catch_says_why()
    {
        var trees = ProductSyntaxTrees.Load(_out, WhatIsRead);
        var catches = trees.SelectMany(CatchCensus.SilenceFindings).ToList();

        Assert.True(catches.Count > 100, $"liveness: only {catches.Count} catch clauses were read from {trees.Count} sources");
        _out.WriteLine($"catch clauses read: {catches.Count}");
        foreach (var group in catches.GroupBy(c => c.Class).OrderBy(g => g.Key, StringComparer.Ordinal))
            _out.WriteLine($"class '{group.Key}': {group.Count()}");

        // Stage B's set (brief ruling R13), printed and NOT asserted here: a non-empty catch that neither logs nor
        // throws nor says why. Stage B gives each one a reason comment or a log line and then asserts this class empty.
        foreach (var c in catches.Where(c => c.Class == CatchCensus.SilentNonEmpty))
            _out.WriteLine($"stage B (not asserted): {c.Where} [{c.CaughtType}] {c.FirstStatement}");

        var offences = catches.Where(c => c.Class == CatchCensus.EmptyNoReason)
            .OrderBy(c => c.File, StringComparer.Ordinal).ThenBy(c => c.Line)
            .Select(c => $"{c.Where} [{(c.CaughtType.Length == 0 ? "catch" : c.CaughtType)}]")
            .ToList();

        Assert.True(offences.Count == 0,
            "AN EMPTY CATCH WITH NO REASON (K6). Each catch below swallows an exception and says nothing: no log line, "
            + "no rethrow and no comment. WHAT TO DO: log it (Warning, or Debug when it is deliberately quiet), or write "
            + "the reason as a comment inside the braces. There is no exemption list: the comment is the exemption.\n"
            + string.Join("\n", offences));
    }

    [Fact]
    public void No_timed_Wait_result_is_thrown_away()
    {
        var trees = ProductSyntaxTrees.Load(_out, WhatIsRead);
        var waits = trees.SelectMany(CatchCensus.DiscardedWaits).ToList();

        var seenKeys = new HashSet<string>(waits.Select(w => w.Key), StringComparer.Ordinal);
        var offences = waits.Where(w => !ExemptDiscardedWaits.ContainsKey(w.Key))
            .OrderBy(w => w.File, StringComparer.Ordinal).ThenBy(w => w.Line)
            .Select(w => $"{w.Where}: {w.FirstStatement}")
            .ToList();
        var stale = ExemptDiscardedWaits.Keys.Where(k => !seenKeys.Contains(k)).Select(k => "STALE EXEMPTION " + k).ToList();

        Assert.True(offences.Count == 0 && stale.Count == 0,
            "A TIMED WAIT WHOSE ANSWER IS THROWN AWAY (K6). Wait(timeout) returns false when the time ran out; each "
            + "statement below drops that bool, so a stop that timed out leaves no trace. WHAT TO DO: test the result "
            + "and log a Warning when it is false. (TRIPWIRE on the name Wait with an argument that is not a token: "
            + "the census does not bind the call.)\n"
            + string.Join("\n", offences.Concat(stale)));
    }

    // ── The detector proves itself on specimens (no product code) ────────────────────────────────────────

    private const string GuardThenFailure = """
        using System; using System.Threading; using System.Threading.Tasks;
        class S {
            ILogger _logger;
            async Task M(CancellationToken ct) {
                try { await Task.Delay(1, ct); }
                catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); throw; }
                catch (Exception ex) { _logger.LogError(ex, "read failed"); }
            }
        }
        """;

    private static List<CatchCensus.CancelFinding> Cancel(string source)
        => CatchCensus.CancelFindings(ProductSyntaxTrees.Specimen(source)).ToList();

    private static List<CatchCensus.CancelFinding> Reds(string source) => Cancel(source).Where(f => f.Red).ToList();

    private static string Method(string body, string fields = "ILogger _logger;") => $$"""
        using System; using System.Threading; using System.Threading.Tasks;
        class S {
            {{fields}}
            async Task M(CancellationToken ct) {
                {{body}}
            }
        }
        """;

    [Fact]
    public void Detector_accepts_a_classifier_guard_before_the_failure_catch()
    {
        Assert.Empty(Reds(GuardThenFailure));
        Assert.Contains(Cancel(GuardThenFailure), f => f.Class == CatchCensus.Guarded);
    }

    [Fact]
    public void Detector_refuses_the_inline_token_test_and_the_bare_failure_catch()
    {
        var inline = Method("""
            try { await Task.Delay(1, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "read failed"); }
            """);
        var red = Assert.Single(Reds(inline));
        Assert.Equal("Exception", red.CaughtType);
        Assert.Equal("_logger.LogWarning(ex, \"read failed\");", red.FirstStatement);
        Assert.Equal("S.M", red.Member);

        var swallowThenLog = Method("""
            while (true) {
                try { await Task.Delay(1, ct); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _logger.LogError(ex, "cycle failed"); }
            }
            """);
        Assert.Single(Reds(swallowThenLog));

        var typedOnly = Method("""
            try { await Task.Delay(1, ct); }
            catch (SqlException ex) { _error = ex.Number.ToString(); }
            """, "string _error;");
        Assert.Equal("SqlException", Assert.Single(Reds(typedOnly)).CaughtType);

        var oceThatLogs = Method("""
            try { await Task.Delay(1, ct); }
            catch (OperationCanceledException) { _logger.LogWarning("timed out"); }
            """);
        Assert.Single(Reds(oceThatLogs));

        var marksFailed = Method("""
            try { await Task.Delay(1, ct); }
            catch (Exception) { state = RollbackState.Failed; }
            """, "object state;");
        Assert.Single(Reds(marksFailed));

        var retries = Method("""
            try { await Task.Delay(1, ct); }
            catch (Exception) { await Task.Delay(500); }
            """);
        Assert.Single(Reds(retries));
    }

    [Fact]
    public void Detector_checks_the_guard_itself()
    {
        string Guard(string filter, string body, string fields = "ILogger _logger;") => Method($$"""
            try { await Task.Delay(1, ct); }
            catch (Exception ex) when ({{filter}}) { {{body}} }
            catch (Exception ex) { _logger.LogError(ex, "read failed"); }
            """, fields);

        // A field a later call can replace is not the method's token.
        var mutableField = Guard("CancellationClassifier.IsCancelled(ex, _cts.Token)", "CancellationClassifier.LogCoincident(_logger, ex); throw;",
            "ILogger _logger; CancellationTokenSource _cts;");
        Assert.Contains(Reds(mutableField), f => f.Detail.Contains("not the member's token", StringComparison.Ordinal));

        var readonlyField = Guard("CancellationClassifier.IsCancelled(ex, _cts.Token)", "CancellationClassifier.LogCoincident(_logger, ex); throw;",
            "ILogger _logger; readonly CancellationTokenSource _cts;");
        Assert.Empty(Reds(readonlyField));

        var twoTokens = Guard("CancellationClassifier.IsCancelled(ex, ct) || CancellationClassifier.IsCancelled(ex, _cts.Token)",
            "CancellationClassifier.LogCoincident(_logger, ex); return;", "ILogger _logger; readonly CancellationTokenSource _cts;");
        Assert.Empty(Reds(twoTokens));

        var noDebugLine = Guard("CancellationClassifier.IsCancelled(ex, ct)", "throw;");
        Assert.Contains(Reds(noDebugLine), f => f.Detail.Contains("LogCoincident", StringComparison.Ordinal));

        var guardLogsFailure = Guard("CancellationClassifier.IsCancelled(ex, ct)",
            "CancellationClassifier.LogCoincident(_logger, ex); _logger.LogWarning(ex, \"cancelled\"); return;");
        Assert.Contains(Reds(guardLogsFailure), f => f.Detail.Contains("guard body", StringComparison.Ordinal));

        var otherVariable = Method("""
            Exception last = null;
            try { await Task.Delay(1, ct); }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(last, ct)) { CancellationClassifier.LogCoincident(_logger, ex); throw; }
            catch (Exception ex) { _logger.LogError(ex, "read failed"); }
            """);
        Assert.Contains(Reds(otherVariable), f => f.Detail.Contains("its own exception", StringComparison.Ordinal));

        var negatedIsNotAGuard = Guard("!CancellationClassifier.IsCancelled(ex, ct)", "_logger.LogDebug(\"x\");");
        Assert.NotEmpty(Reds(negatedIsNotAGuard));

        // A guard that records the cancel on a trace or a run record is a guard (DynamicDashboard's panel trace).
        var recordsCancelled = Guard("CancellationClassifier.IsCancelled(ex, ct)",
            "trace.Success = false; trace.ErrorMessage = \"Cancelled\"; CancellationClassifier.LogCoincident(_logger, ex);", "ILogger _logger; Trace trace;");
        Assert.Empty(Reds(recordsCancelled));
    }

    [Fact]
    public void Detector_accepts_the_negated_filter_on_the_failure_catch_itself()
    {
        var self = Method("""
            try { await Task.Delay(1, ct); }
            catch (Exception ex) when (!CancellationClassifier.IsCancelled(ex, ct)) { _logger.LogError(ex, "read failed"); }
            """);
        Assert.Empty(Reds(self));
    }

    [Fact]
    public void Detector_names_the_classes_it_does_not_fail()
    {
        var noFailurePath = Method("""
            try { await Task.Delay(1, ct); }
            catch (OperationCanceledException) { }
            """);
        Assert.Empty(Reds(noFailurePath));
        Assert.Equal(CatchCensus.NoFailurePath, Assert.Single(Cancel(noFailurePath)).Class);

        var timeoutBranch = Method("""
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try { await Task.Delay(1, timeoutCts.Token); }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); throw; }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested) { _logger.LogWarning("timed out"); }
            catch (Exception ex) { _logger.LogError(ex, "read failed"); }
            """);
        Assert.Empty(Reds(timeoutBranch));
        Assert.Contains(Cancel(timeoutBranch), f => f.Class == CatchCensus.TimeoutBranch);

        // No token in the try block and no cancellation clause: the statement cannot receive a cancel the member can name.
        var outside = Method("""
            try { System.IO.File.ReadAllText("x"); }
            catch (Exception ex) { _logger.LogError(ex, "read failed"); }
            """);
        Assert.Empty(Cancel(outside));

        // A quiet catch is not a failure path.
        var quiet = Method("""
            try { await Task.Delay(1, ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "best effort"); return; }
            """);
        Assert.Empty(Reds(quiet));
    }

    [Fact]
    public void Detector_reads_an_empty_catch_and_its_reason_comment()
    {
        List<CatchCensus.SilenceFinding> Silence(string body)
            => CatchCensus.SilenceFindings(ProductSyntaxTrees.Specimen(Method(body))).ToList();

        Assert.Equal(CatchCensus.EmptyNoReason, Assert.Single(Silence("try { M(ct); } catch { }")).Class);
        Assert.Equal(CatchCensus.EmptyNoReason, Assert.Single(Silence("try { M(ct); } catch (Exception) { }")).Class);
        Assert.Equal(CatchCensus.EmptyWithReason, Assert.Single(Silence("try { M(ct); } catch { /* best effort */ }")).Class);
        Assert.Equal(CatchCensus.EmptyWithReason, Assert.Single(Silence("try { M(ct); } catch { } // best effort")).Class);
        Assert.Equal(CatchCensus.EmptyWithReason, Assert.Single(Silence("""
            try { M(ct); }
            catch
            {
                // Fall through to the assembly version
            }
            """)).Class);
        Assert.Equal(CatchCensus.SilentNonEmpty, Assert.Single(Silence("try { M(ct); } catch { _logger = null; }")).Class);
        Assert.Equal(CatchCensus.Speaks, Assert.Single(Silence("try { M(ct); } catch (Exception ex) { _logger.LogDebug(ex, \"x\"); }")).Class);
        Assert.Equal(CatchCensus.Speaks, Assert.Single(Silence("try { M(ct); } catch { throw; }")).Class);
        Assert.Equal(CatchCensus.Speaks, Assert.Single(Silence("try { M(ct); } catch { _logger = null; /* deliberately quiet: x */ }")).Class);
    }

    [Fact]
    public void Detector_reads_a_discarded_timed_Wait()
    {
        List<CatchCensus.SilenceFinding> Waits(string body)
            => CatchCensus.DiscardedWaits(ProductSyntaxTrees.Specimen(Method(body, "Task _loopTask; ILogger _logger;"))).ToList();

        Assert.Single(Waits("_loopTask.Wait(TimeSpan.FromSeconds(5));"));
        Assert.Single(Waits("_loopTask?.Wait(TimeSpan.FromSeconds(5));"));
        Assert.Single(Waits("Task.Run(() => M(ct)).Wait(5000);"));
        Assert.Empty(Waits("if (!_loopTask.Wait(TimeSpan.FromSeconds(5))) _logger.LogWarning(\"stop timed out\");"));
        Assert.Empty(Waits("var done = _loopTask.Wait(5000);"));
        Assert.Empty(Waits("_loopTask.Wait();"));
        Assert.Empty(Waits("_loopTask.Wait(ct);"));
    }

    [Fact]
    public void The_census_reads_every_compile_item_and_the_razor_pages()
    {
        var trees = ProductSyntaxTrees.Load(_out, WhatIsRead);

        foreach (var path in new[] { "App.xaml.cs", "MainWindow.xaml.cs", "Data/CancellationClassifier.cs" })
            Assert.True(trees.Any(t => !t.IsRazor && t.Path == path), $"liveness: {path} is a Compile item and was not read");
        Assert.True(trees.Any(t => !t.IsRazor && t.Path.StartsWith("Cli/", StringComparison.Ordinal)), "liveness: no Cli source was read");
        Assert.True(trees.Any(t => t.IsRazor && t.Root.DescendantNodes().OfType<CatchClauseSyntax>().Any()),
            "liveness: no Razor-generated document holds a catch clause, so the Razor half of the census reads nothing");
        Assert.False(trees.Any(t => t.Path.StartsWith("Tests/", StringComparison.Ordinal) || t.Path.Contains("/obj/", StringComparison.Ordinal)),
            "the census must not read the test project or build output");

        var cancel = trees.SelectMany(CatchCensus.CancelFindings).ToList();
        Assert.True(cancel.Any(f => f.Class == CatchCensus.NoFailurePath), "liveness: the walk classified no clause 'no failure path'");
        Assert.True(cancel.Any(f => f.Class == CatchCensus.TimeoutBranch), "liveness: the walk classified no clause 'timeout branch'");
        Assert.True(cancel.Any(f => f.File.EndsWith(".razor", StringComparison.Ordinal)), "liveness: the walk classified no clause in a Razor page");
    }
}

/// <summary>
/// A1-G01 (lane antigravity-waves-1-7-land), the K5 census's arm for a failure HANDED BACK AS A VALUE
/// (<see cref="CatchCensus.BuiltFailureValue"/>), on specimens only (no product code): one fact per brief row. The
/// product sites the arm finds are reported by
/// <see cref="CancelledReadLoggedAsFailureCensusTests.Every_failure_catch_that_can_see_a_cancellation_asks_CancellationClassifier"/>.
/// </summary>
public sealed class CancelledReadReturnedAsFailureValueTests
{
    private static string Method(string body, string signature = "async Task<(int Outcome, string Reason)> M(CancellationToken ct)") => $$"""
        using System; using System.Threading; using System.Threading.Tasks;
        class S {
            ILogger _logger;
            {{signature}} {
                {{body}}
            }
        }
        """;

    private static List<CatchCensus.CancelFinding> Cancel(string source)
        => CatchCensus.CancelFindings(ProductSyntaxTrees.Specimen(source)).ToList();

    private static List<CatchCensus.CancelFinding> Reds(string source) => Cancel(source).Where(f => f.Red).ToList();

    /// <summary>Row 1: catch SqlException -> return Classify(ex), a token in scope, no guard -> RED. The shape of
    /// ScheduledTaskEngine's restore verify (W4-06): both of its value-returning catches.</summary>
    [Fact]
    public void A_catch_that_returns_a_value_built_from_its_exception_with_a_token_in_scope_and_no_guard_is_red()
    {
        var source = Method("""
            try { await cmd.ExecuteNonQueryAsync(ct); return (0, "verified"); }
            catch (SqlException sqlEx) { var classification = Classify(sqlEx); return (classification.Outcome, classification.Reason); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return (2, $"Could not verify: a {ex.GetType().Name} prevented the verification from running."); }
            """);

        var reds = Reds(source);
        Assert.Equal(new[] { "SqlException", "Exception" }, reds.Select(r => r.CaughtType).ToArray());
        Assert.All(reds, r => Assert.Equal(CatchCensus.FailureUnguarded, r.Class));
        Assert.All(reds, r => Assert.Contains("returns a value built from the exception it caught", r.Detail, StringComparison.Ordinal));

        // The same failure assigned to the name the member returns.
        var assigned = Method("""
            (int, string) result = (0, "verified");
            try { await cmd.ExecuteNonQueryAsync(ct); }
            catch (SqlException sqlEx) { result = Classify(sqlEx); }
            return result;
            """);
        var red = Assert.Single(Reds(assigned));
        Assert.Contains("assigns the member's result from the exception it caught", red.Detail, StringComparison.Ordinal);
    }

    /// <summary>Row 2: the same catch with a classifier guard before it -> GREEN.</summary>
    [Fact]
    public void The_same_catch_after_a_classifier_guard_is_green()
    {
        var source = Method("""
            try { await cmd.ExecuteNonQueryAsync(ct); return (0, "verified"); }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); throw; }
            catch (SqlException sqlEx) { var classification = Classify(sqlEx); return (classification.Outcome, classification.Reason); }
            catch (Exception ex) { return (2, $"Could not verify: a {ex.GetType().Name} prevented the verification from running."); }
            """);

        Assert.Empty(Reds(source));
        Assert.Equal(2, Cancel(source).Count(f => f.Class == CatchCensus.Guarded && f.Detail == "a classifier guard precedes it"));
    }

    /// <summary>Row 3: a catch that returns a constant "not supported", with no token in scope -> GREEN (the try
    /// statement is not in the population at all).</summary>
    [Fact]
    public void A_catch_that_returns_a_constant_with_no_token_in_scope_is_green()
    {
        var source = Method("""
            try { return Probe(); }
            catch (Exception) { return "not supported"; }
            """, "string M()");

        Assert.Empty(Cancel(source));
    }

    /// <summary>What the arm leaves alone, so its edge is on the record: with a token in scope, a catch that returns
    /// a value NOT built from the exception (a constant, an empty result), and a return inside a lambda of the catch.
    /// The brief has no row that makes these red.</summary>
    [Fact]
    public void A_value_that_does_not_use_the_exception_is_not_in_this_arm()
    {
        Assert.Empty(Reds(Method("""
            try { await cmd.ExecuteNonQueryAsync(ct); return (0, "verified"); }
            catch (SqlException) { return (1, "not supported"); }
            catch (Exception ex) { _logger.LogDebug(ex, "best effort"); return default; }
            """)));

        Assert.Empty(Reds(Method("""
            try { await cmd.ExecuteNonQueryAsync(ct); return (0, "verified"); }
            catch (Exception ex) { Later(() => { return Describe(ex); }); return (1, "queued"); }
            """)));

        Assert.Null(CatchCensus.BuiltFailureValue(
            ProductSyntaxTrees.Specimen(Method("try { M(ct); } catch { return (1, \"x\"); }")).Root.DescendantNodes().OfType<CatchClauseSyntax>().Single()));
    }
}

/// <summary>One parsed product source: a <c>.cs</c> file from disk (repo-relative path) or the C# generated for a
/// <c>.razor</c> file (the <c>.razor</c> path). Lines are MAPPED lines, so a Razor site reports its <c>.razor</c> line.</summary>
internal sealed record ProductTree(string Path, SyntaxTree Tree, bool IsRazor)
{
    public SyntaxNode Root => Tree.GetRoot();

    public int LineOf(SyntaxNode node) => node.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;

    public int LineOf(SyntaxToken token) => token.GetLocation().GetMappedLineSpan().StartLinePosition.Line + 1;
}

/// <summary>
/// The product's source as syntax trees, for the structural censuses of lane antigravity-waves-1-7-land
/// (<see cref="CancelledReadLoggedAsFailureCensusTests"/>, <see cref="EventSubscriptionDispatcherCensusTests"/>,
/// the site tests in LifecycleAndSwitchHygieneTests and AlreadyComposedToastDetailTests). It THROWS when a source
/// cannot be read; it never returns a smaller set quietly.
/// </summary>
internal static class ProductSyntaxTrees
{
    /// <summary>Every Compile item from disk and every Razor-generated document, parsed with the symbols the build used.</summary>
    internal static IReadOnlyList<ProductTree> Load(ITestOutputHelper output, string whatIsRead)
    {
        var product = typeof(CancellationClassifier).Assembly;

        // The Razor half is read from the embedded PDB, which a Debug build does not have: fail, never skip.
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(product, output, whatIsRead);

        // The same preprocessor symbols for both halves: a region the build did not compile is not product code.
        var symbols = RazorGeneratedSources.PreprocessorSymbols(product.Location);
        var options = new CSharpParseOptions(preprocessorSymbols: symbols);

        var root = RawPassedScan.RepoRoot().FullName;
        var trees = new List<ProductTree>();
        foreach (var file in ProductCsFiles(root))
        {
            var rel = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
            trees.Add(new ProductTree(rel, CSharpSyntaxTree.ParseText(File.ReadAllText(file), options, path: rel), IsRazor: false));
        }

        var disk = trees.Count;
        foreach (var doc in RazorGeneratedSources.Read(product.Location))
            trees.Add(new ProductTree(doc.RazorPath, RazorGeneratedSources.Parse(doc, symbols), IsRazor: true));

        output.WriteLine($"sources parsed: {disk} .cs files from disk, {trees.Count - disk} Razor pages from the embedded PDB");
        Assert.True(disk > 100, $"liveness: only {disk} product .cs files were found under {root}");
        return trees;
    }

    /// <summary>A specimen source, for a detector's own tests.</summary>
    internal static ProductTree Specimen(string source, string path = "Specimen.cs", bool isRazor = false)
        => new(path, CSharpSyntaxTree.ParseText(source, path: path), isRazor);

    /// <summary>The tree of one Razor page by its <c>.razor</c> path, or null when this build profile has no such page.</summary>
    internal static ProductTree? Razor(IReadOnlyList<ProductTree> trees, string razorPath)
        => trees.FirstOrDefault(t => t.IsRazor && string.Equals(t.Path, razorPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// EVERY COMPILE ITEM: each <c>.cs</c> file under the repo root that the product project compiles. The SDK
    /// compiles the whole folder tree except bin, obj and dot-folders, minus the project's own exclusions. Those are
    /// read from SQLTriage.csproj's XML here (the MSBuild property <c>DefaultItemExcludes</c> and every
    /// <c>Compile Remove</c> item; an item tree, not a text scan), so a folder the project stops compiling leaves the
    /// census with it and a new product folder joins without an edit here. An exclusion under a Condition takes a
    /// file out of ONE build profile; it is still product source and stays in.
    /// </summary>
    internal static IReadOnlyList<string> ProductCsFiles(string root)
    {
        var csproj = System.IO.Path.Combine(root, "SQLTriage.csproj");
        if (!File.Exists(csproj))
            throw new FileNotFoundException("PRODUCT SOURCE CANNOT BE READ: there is no SQLTriage.csproj under " + root, csproj);

        var project = XDocument.Load(csproj);
        var globs = new List<string>();
        foreach (var element in project.Descendants())
        {
            if (element.Attribute("Condition") != null || element.Parent?.Attribute("Condition") != null) continue;
            if (element.Name.LocalName == "Compile") globs.AddRange(Globs((string?)element.Attribute("Remove")));
            else if (element.Name.LocalName == "DefaultItemExcludes") globs.AddRange(Globs(element.Value));
        }

        if (globs.Count == 0)
            throw new InvalidOperationException(
                "PRODUCT SOURCE CANNOT BE READ: SQLTriage.csproj names no Compile Remove item and no DefaultItemExcludes. "
                + "The project excludes Tests and several scratch folders; a reader that finds none is reading the wrong shape.");

        var excluded = globs.Select(GlobToRegex).ToList();
        var prunedFolders = globs.Where(g => g.EndsWith("/**", StringComparison.Ordinal) && !g.Substring(0, g.Length - 3).Contains('*'))
            .Select(g => g.Substring(0, g.Length - 2)).ToList();

        var files = new List<string>();
        Walk(root);
        files.Sort(StringComparer.Ordinal);
        return files;

        void Walk(string folder)
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs"))
            {
                var rel = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
                if (!excluded.Any(x => x.IsMatch(rel))) files.Add(file);
            }

            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                var name = System.IO.Path.GetFileName(sub);
                if (name.StartsWith('.') || name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rel = System.IO.Path.GetRelativePath(root, sub).Replace('\\', '/') + "/";
                if (prunedFolders.Any(f => rel.StartsWith(f, StringComparison.OrdinalIgnoreCase))) continue;
                Walk(sub);
            }
        }
    }

    /// <summary>The globs of one MSBuild list value: split on ';', forward slashes, no <c>$(...)</c> reference.</summary>
    private static IEnumerable<string> Globs(string? list)
    {
        if (string.IsNullOrWhiteSpace(list)) yield break;
        foreach (var raw in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Contains("$(", StringComparison.Ordinal)) continue;
            var glob = Regex.Replace(raw.Replace('\\', '/'), "/+", "/");
            if (glob.Length > 0) yield return glob;
        }
    }

    /// <summary>An MSBuild glob as an anchored, case-insensitive pattern over a repo-relative path with forward slashes.</summary>
    private static Regex GlobToRegex(string glob)
    {
        var pattern = new System.Text.StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                var run = 1;
                while (i + 1 < glob.Length && glob[i + 1] == '*') { run++; i++; }
                pattern.Append(run >= 2 ? ".*" : "[^/]*");
            }
            else if (c == '?') pattern.Append("[^/]");
            else pattern.Append(Regex.Escape(c.ToString()));
        }

        return new Regex(pattern.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>
/// The catch-clause detector of <see cref="CancelledReadLoggedAsFailureCensusTests"/> (K5 and K6). It reads syntax
/// nodes and trivia only; what that cannot see is stated in the census class comment.
/// It reads STRUCTURE: Roslyn syntax trees (catch clauses, their filters and blocks, and the comment trivia inside
/// them). Where it matches a NAME, the census class comment calls that part a tripwire on names.
/// </summary>
internal static class CatchCensus
{
    // K5 classes.
    internal const string Guarded = "guarded";
    internal const string NoFailurePath = "no failure path";
    internal const string TimeoutBranch = "timeout branch";
    internal const string CancellationClause = "cancellation clause before a failure path";
    internal const string FailureUnguarded = "failure path with no guard";
    internal const string GuardDefect = "guard defect";

    // K6 classes.
    internal const string EmptyNoReason = "empty, no reason";
    internal const string EmptyWithReason = "empty, reason comment";
    internal const string SilentNonEmpty = "non-empty, silent, no reason (stage B)";
    internal const string Speaks = "logs, throws, reports or says why";

    internal sealed record CancelFinding(string File, int Line, string Member, string CaughtType, string FirstStatement, string Class, bool Red, string Detail)
    {
        public string Where => $"{File}:{Line} ({Member})";
        public string Key => CatchCensus.Key(File, Member, CaughtType, FirstStatement);
    }

    internal sealed record SilenceFinding(string File, int Line, string Member, string CaughtType, string FirstStatement, string Class)
    {
        public string Where => $"{File}:{Line} ({Member})";
        public string Key => CatchCensus.Key(File, Member, CaughtType, FirstStatement);
    }

    /// <summary>The exemption key: file, Type.Member, caught type (or site kind) and first statement text. Never an ordinal.</summary>
    internal static string Key(string file, string member, string caughtType, string firstStatement)
        => file + " | " + member + " | " + caughtType + " | " + firstStatement;

    // ── shared syntax helpers ────────────────────────────────────────────────────────────────────────

    internal static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    internal static string FirstStatementOf(BlockSyntax block)
        => block.Statements.Count == 0 ? "" : Normalize(block.Statements[0].ToString());

    internal static string SimpleName(TypeSyntax? type) => type switch
    {
        null => "",
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        NullableTypeSyntax n => SimpleName(n.ElementType),
        _ => type.ToString(),
    };

    internal static string CaughtTypeOf(CatchClauseSyntax c) => SimpleName(c.Declaration?.Type);

    /// <summary><c>Type.Member</c> of the declaration a node sits in (a lambda or local function reports its outer member).</summary>
    internal static string MemberOf(SyntaxNode node)
    {
        var member = "(top level)";
        foreach (var ancestor in node.Ancestors())
        {
            var name = ancestor switch
            {
                MethodDeclarationSyntax m => m.Identifier.ValueText,
                ConstructorDeclarationSyntax => ".ctor",
                DestructorDeclarationSyntax => "~dtor",
                PropertyDeclarationSyntax p => p.Identifier.ValueText,
                EventDeclarationSyntax e => e.Identifier.ValueText,
                IndexerDeclarationSyntax => "this[]",
                OperatorDeclarationSyntax => "operator",
                ConversionOperatorDeclarationSyntax => "operator",
                FieldDeclarationSyntax f => f.Declaration.Variables.Count > 0 ? f.Declaration.Variables[0].Identifier.ValueText : "(field)",
                _ => null,
            };
            if (name != null) { member = name; break; }
        }

        var type = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        return (type == null ? "(no type)" : type.Identifier.ValueText) + "." + member;
    }

    internal static string InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        _ => "",
    };

    /// <summary>The last identifier of the expression a member is invoked on: <c>_logger</c> for <c>_logger.LogError(..)</c>
    /// and for <c>_logger?.LogError(..)</c>, <c>Log</c> for <c>Serilog.Log.Warning(..)</c>; empty when there is none.</summary>
    internal static string ReceiverName(InvocationExpressionSyntax invocation)
    {
        ExpressionSyntax? receiver = invocation.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Expression,
            MemberBindingExpressionSyntax => invocation.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
            _ => null,
        };
        return LastIdentifier(receiver);
    }

    internal static string LastIdentifier(ExpressionSyntax? expression) => expression switch
    {
        null => "",
        ParenthesizedExpressionSyntax p => LastIdentifier(p.Expression),
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        ElementAccessExpressionSyntax e => LastIdentifier(e.Expression),
        PostfixUnaryExpressionSyntax u => LastIdentifier(u.Operand),
        ThisExpressionSyntax => "this",
        _ => "",
    };

    private static bool IsComment(SyntaxTrivia trivia)
        => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
        || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);

    // ── K5: tokens ───────────────────────────────────────────────────────────────────────────────────

    private sealed class TokenScope
    {
        /// <summary>Every parameter and local name of the enclosing member (the names a member OWNS).</summary>
        public HashSet<string> Locals { get; } = new(StringComparer.Ordinal);

        /// <summary>Names whose declaration says CancellationToken or CancellationTokenSource (locals, parameters, fields, properties).</summary>
        public HashSet<string> TokenNames { get; } = new(StringComparer.Ordinal);

        /// <summary>Fields of the enclosing type declaration in THIS file: name -> declared readonly.</summary>
        public Dictionary<string, bool> Fields { get; } = new(StringComparer.Ordinal);
    }

    private static bool NamesToken(string? text)
        => text != null && text.Contains("CancellationToken", StringComparison.Ordinal);

    private static TokenScope ScopeOf(SyntaxNode node)
    {
        var scope = new TokenScope();
        var type = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();

        // The outermost declaration inside the type (or the whole file for top-level statements).
        SyntaxNode top = node.SyntaxTree.GetRoot();
        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor == type) break;
            if (ancestor is MemberDeclarationSyntax) top = ancestor;
        }

        foreach (var parameter in top.DescendantNodes().OfType<ParameterSyntax>())
        {
            scope.Locals.Add(parameter.Identifier.ValueText);
            if (NamesToken(parameter.Type?.ToString())) scope.TokenNames.Add(parameter.Identifier.ValueText);
        }

        foreach (var declarator in top.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (declarator.Parent?.Parent is FieldDeclarationSyntax) continue;
            scope.Locals.Add(declarator.Identifier.ValueText);
            var declaredType = (declarator.Parent as VariableDeclarationSyntax)?.Type.ToString();
            var initializer = declarator.Initializer?.Value.ToString();
            if (NamesToken(declaredType) || NamesToken(initializer) || (initializer != null && initializer.EndsWith(".Token", StringComparison.Ordinal)))
                scope.TokenNames.Add(declarator.Identifier.ValueText);
        }

        foreach (var designation in top.DescendantNodes().OfType<SingleVariableDesignationSyntax>())
            scope.Locals.Add(designation.Identifier.ValueText);
        foreach (var each in top.DescendantNodes().OfType<ForEachStatementSyntax>())
            scope.Locals.Add(each.Identifier.ValueText);

        if (type != null)
        {
            if (type.ParameterList != null)
                foreach (var parameter in type.ParameterList.Parameters)
                {
                    scope.Locals.Add(parameter.Identifier.ValueText);
                    if (NamesToken(parameter.Type?.ToString())) scope.TokenNames.Add(parameter.Identifier.ValueText);
                }

            foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
            {
                var isReadonly = field.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword));
                foreach (var variable in field.Declaration.Variables)
                {
                    scope.Fields[variable.Identifier.ValueText] = isReadonly;
                    if (NamesToken(field.Declaration.Type.ToString())) scope.TokenNames.Add(variable.Identifier.ValueText);
                }
            }

            foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>())
                if (NamesToken(property.Type.ToString())) scope.TokenNames.Add(property.Identifier.ValueText);
        }

        return scope;
    }

    private static bool UsesToken(BlockSyntax block, TokenScope scope)
    {
        // A token is USED when it is handed to a call (an argument that is a token name or a .Token read) or asked to
        // throw. Cancelling or disposing a source (_cts.Cancel()) is not a use: nothing there can be cancelled.
        foreach (var node in block.DescendantNodes())
        {
            switch (node)
            {
                case ArgumentSyntax argument:
                {
                    var expression = argument.Expression;
                    while (expression is ParenthesizedExpressionSyntax p) expression = p.Expression;
                    if (expression is IdentifierNameSyntax id && scope.TokenNames.Contains(id.Identifier.ValueText)) return true;
                    if (expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Token" }) return true;
                    break;
                }

                case MemberAccessExpressionSyntax m when m.Name.Identifier.ValueText == "ThrowIfCancellationRequested":
                    return true;
                case MemberBindingExpressionSyntax b when b.Name.Identifier.ValueText == "ThrowIfCancellationRequested":
                    return true;
            }
        }

        return false;
    }

    /// <summary>Is <paramref name="token"/> a token the member owns: a parameter or local, a readonly field, or
    /// <c>X.Token</c> of one of those?</summary>
    private static bool IsMembersToken(ExpressionSyntax token, TokenScope scope)
    {
        while (token is ParenthesizedExpressionSyntax p) token = p.Expression;

        ExpressionSyntax owner = token;
        if (token is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Token" } tokenRead) owner = tokenRead.Expression;
        if (owner is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } thisField)
            return scope.Fields.TryGetValue(thisField.Name.Identifier.ValueText, out var ro) && ro;
        if (owner is not IdentifierNameSyntax name) return false;

        var text = name.Identifier.ValueText;
        if (scope.Locals.Contains(text)) return true;
        return scope.Fields.TryGetValue(text, out var isReadonly) && isReadonly;
    }

    // ── K5: clauses ──────────────────────────────────────────────────────────────────────────────────

    private static bool IsCancellationType(string caught)
        => caught is "OperationCanceledException" or "TaskCanceledException";

    private static bool CanReceiveCancellation(string caught)
        => caught is "" or "Exception" or "SqlException" or "DbException" or "InvalidOperationException"
            or "ObjectDisposedException" or "AggregateException";

    private static IEnumerable<InvocationExpressionSyntax> ClassifierCalls(SyntaxNode node)
        => node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .Where(i => InvokedName(i) == "IsCancelled" && ReceiverName(i) == "CancellationClassifier");

    private static bool IsNegated(InvocationExpressionSyntax call)
    {
        SyntaxNode? parent = call.Parent;
        while (parent is ParenthesizedExpressionSyntax) parent = parent.Parent;
        return parent is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.LogicalNotExpression);
    }

    private static bool CallsLogCoincident(BlockSyntax block)
        => block.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Any(i => InvokedName(i) == "LogCoincident" && ReceiverName(i) == "CancellationClassifier");

    private static readonly HashSet<string> LogReceivers = new(StringComparer.OrdinalIgnoreCase) { "log", "logger", "_log", "_logger" };

    /// <summary>
    /// Why a catch body is a FAILURE PATH, or null when it is quiet. Read from the NAMES of what the body calls and
    /// assigns (a tripwire on names over a structural walk; see the census class comment, limit 1).
    /// </summary>
    internal static string? FailureReason(BlockSyntax body)
    {
        // A body that records the word Cancelled (a trace or a run record: `trace.ErrorMessage = "Cancelled"`,
        // `run.State = RunState.Cancelled`) is recording the cancel, so its assignments to Error- and Success-named
        // members are not failure marks. A log at Warning or above, a toast, a Fail-named member or a retry still is.
        var recordsCancelled = body.DescendantTokens().Any(t =>
            (t.IsKind(SyntaxKind.StringLiteralToken) && t.ValueText.Contains("cancel", StringComparison.OrdinalIgnoreCase))
            || (t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText is "Cancelled" or "Canceled"));

        foreach (var node in body.DescendantNodes())
        {
            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                {
                    var name = InvokedName(invocation);
                    var receiver = ReceiverName(invocation);
                    if (name is "LogWarning" or "LogError" or "LogCritical") return "logs at Warning or above (" + name + ")";
                    if (name is "Warning" or "Error" or "Fatal" && LogReceivers.Contains(receiver)) return "logs at Warning or above (" + receiver + "." + name + ")";
                    if (name is "ShowError" or "ShowErrorDetail" or "ShowWarning") return "shows an error (" + name + ")";
                    if (receiver == "SafeErrorText") return "composes a failure sentence (SafeErrorText." + name + ")";
                    if (name is "Delay" && receiver == "Task" || name is "Sleep" && receiver == "Thread") return "retries (" + receiver + "." + name + ")";
                    break;
                }

                case AssignmentExpressionSyntax assignment:
                {
                    var target = LastIdentifier(assignment.Left);
                    if (!recordsCancelled && target.Contains("Error", StringComparison.OrdinalIgnoreCase)) return "records an error (" + target + ")";
                    if (!recordsCancelled && target.Contains("Succe", StringComparison.OrdinalIgnoreCase) && assignment.Right.IsKind(SyntaxKind.FalseLiteralExpression))
                        return "records a failure (" + target + " = false)";
                    if (IsRetryCounter(target)) return "retries (" + target + ")";
                    break;
                }

                case PostfixUnaryExpressionSyntax postfix when IsRetryCounter(LastIdentifier(postfix.Operand)):
                    return "retries (" + LastIdentifier(postfix.Operand) + ")";
                case PrefixUnaryExpressionSyntax prefix when IsRetryCounter(LastIdentifier(prefix.Operand)):
                    return "retries (" + LastIdentifier(prefix.Operand) + ")";

                case IdentifierNameSyntax id when MarksFailure(id.Identifier.ValueText):
                    return "marks a failure (" + id.Identifier.ValueText + ")";
            }
        }

        return null;
    }

    private static bool IsRetryCounter(string name)
        => name.Contains("retry", StringComparison.OrdinalIgnoreCase) || name.Contains("attempt", StringComparison.OrdinalIgnoreCase);

    private static bool MarksFailure(string name)
        => name.Contains("Fail", StringComparison.OrdinalIgnoreCase) || name.Contains("Faulted", StringComparison.OrdinalIgnoreCase);

    private static bool IsNestedFunction(SyntaxNode node)
        => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;

    /// <summary>
    /// A1-G01: why a catch HANDS BACK A FAILURE VALUE, or null. It does when its body returns a value built from the
    /// exception it caught, or assigns one to a name the enclosing function returns:
    /// <c>catch (SqlException ex) { var c = Classify(ex); return (c.Outcome, c.Reason); }</c>. "Built from the
    /// exception" is read from the tree: the expression names the catch's own exception variable, or a local declared
    /// in the catch body whose initialiser does (followed until no local is added). A return or an assignment inside
    /// a lambda or a local function of the catch is not the member's. A catch with no exception variable, a constant,
    /// and a value that does not use the exception (an empty list, a fixed "not supported") give null.
    /// </summary>
    internal static string? BuiltFailureValue(CatchClauseSyntax c)
    {
        var caught = c.Declaration?.Identifier.ValueText ?? "";
        if (caught.Length == 0) return null;

        var own = c.Block.DescendantNodes(node => !IsNestedFunction(node)).ToList();
        var carriers = new HashSet<string>(StringComparer.Ordinal) { caught };
        bool Uses(SyntaxNode node) => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Any(id => carriers.Contains(id.Identifier.ValueText));

        var declaredHere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declarator in own.OfType<VariableDeclaratorSyntax>()) declaredHere.Add(declarator.Identifier.ValueText);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var declarator in own.OfType<VariableDeclaratorSyntax>())
                if (declarator.Initializer != null && Uses(declarator.Initializer.Value) && carriers.Add(declarator.Identifier.ValueText))
                    grew = true;
        }

        // The names the enclosing function returns as they are (`return result;`).
        var function = c.Ancestors().FirstOrDefault(a => a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax || IsNestedFunction(a));
        var returnedNames = function == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : function.DescendantNodes().OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<IdentifierNameSyntax>()
                .Select(id => id.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);

        foreach (var node in own)
        {
            if (node is ReturnStatementSyntax { Expression: { } value } && Uses(value))
                return "returns a value built from the exception it caught (`" + Clip(value.ToString()) + "`)";
            if (node is AssignmentExpressionSyntax { Left: IdentifierNameSyntax target } assignment
                && returnedNames.Contains(target.Identifier.ValueText) && !declaredHere.Contains(target.Identifier.ValueText)
                && Uses(assignment.Right))
                return "assigns the member's result from the exception it caught (`" + Clip(assignment.ToString()) + "`)";
        }

        return null;
    }

    private static string Clip(string text)
    {
        var one = Normalize(text);
        return one.Length > 70 ? one.Substring(0, 70) + "..." : one;
    }

    /// <summary>Every clause of every try statement that can receive a cancellation, with its K5 class.</summary>
    internal static IEnumerable<CancelFinding> CancelFindings(ProductTree tree)
    {
        foreach (var statement in tree.Root.DescendantNodes().OfType<TryStatementSyntax>())
        {
            if (statement.Catches.Count == 0) continue;

            var scope = ScopeOf(statement);
            var hasCancellationClause = statement.Catches.Any(c => IsCancellationType(CaughtTypeOf(c)));
            if (!hasCancellationClause && !UsesToken(statement.Block, scope)) continue;

            var failureFollows = new bool[statement.Catches.Count];
            var anyFailure = false;
            for (var i = statement.Catches.Count - 1; i >= 0; i--)
            {
                failureFollows[i] = anyFailure;
                var c = statement.Catches[i];
                var caught = CaughtTypeOf(c);
                if (c.Filter != null && ClassifierCalls(c.Filter).Any()) continue;
                if (FailureReason(c.Block) != null && (CanReceiveCancellation(caught) || (IsCancellationType(caught) && c.Filter == null)))
                    anyFailure = true;
                else if (CanReceiveCancellation(caught) && BuiltFailureValue(c) != null)
                    anyFailure = true;   // A1-G01
            }

            var guardSeen = false;
            for (var i = 0; i < statement.Catches.Count; i++)
            {
                var c = statement.Catches[i];
                var caught = CaughtTypeOf(c);
                var member = MemberOf(c);
                var first = FirstStatementOf(c.Block);
                var line = tree.LineOf(c.CatchKeyword);
                CancelFinding Finding(string cls, bool red, string detail) => new(tree.Path, line, member, caught, first, cls, red, detail);

                var calls = c.Filter == null ? new List<InvocationExpressionSyntax>() : ClassifierCalls(c.Filter).ToList();
                var failure = FailureReason(c.Block);

                // The failure catch that carries the negated filter itself.
                if (calls.Count > 0 && calls.All(IsNegated))
                {
                    var defect = GuardCallDefect(c, calls, scope);
                    if (defect != null) yield return Finding(GuardDefect, true, "the negated filter is not a guard: " + defect);
                    else if (failure != null) yield return Finding(Guarded, false, "carries the negated filter itself");
                    continue;
                }

                // A classifier guard.
                if (calls.Count > 0)
                {
                    var defect = caught is "Exception" ? GuardCallDefect(c, calls, scope) : "a guard must catch Exception, this one catches '" + caught + "'";
                    if (defect == null && calls.Any(IsNegated)) defect = "the filter mixes a negated and a plain IsCancelled call";
                    if (defect == null && failure != null) defect = "the guard body is itself a failure path: it " + failure;
                    if (defect == null && !CallsLogCoincident(c.Block))
                        defect = "the guard body does not call CancellationClassifier.LogCoincident, so a real failure that coincided with the cancel leaves no Debug line";
                    if (defect != null) yield return Finding(GuardDefect, true, "this guard does not count: " + defect);
                    else { guardSeen = true; yield return Finding(Guarded, false, "classifier guard"); }
                    continue;
                }

                if (IsCancellationType(caught))
                {
                    if (c.Filter != null)
                    {
                        var filter = c.Filter.FilterExpression;
                        var timeout = filter.ToString().Contains("timeout", StringComparison.OrdinalIgnoreCase)
                            || filter.DescendantNodesAndSelf().OfType<PrefixUnaryExpressionSyntax>().Any(u => u.IsKind(SyntaxKind.LogicalNotExpression));
                        if (timeout) { yield return Finding(TimeoutBranch, false, "its filter tests a timeout source or negates a token"); continue; }
                    }
                    else if (failure != null && !guardSeen)
                    {
                        yield return Finding(FailureUnguarded, true,
                            "an unfiltered cancellation clause that " + failure + ": with the caller's token cancelled this is not a failure");
                        continue;
                    }

                    yield return failureFollows[i]
                        ? Finding(CancellationClause, false, "a failure path follows it")
                        : Finding(NoFailurePath, false, "no failure catch follows it");
                    continue;
                }

                if (!CanReceiveCancellation(caught)) continue;
                failure ??= BuiltFailureValue(c);   // A1-G01: a failure handed back as a value, with no log line
                if (failure == null) continue;

                if (guardSeen) yield return Finding(Guarded, false, "a classifier guard precedes it");
                else yield return Finding(FailureUnguarded, true, "it " + failure + " and no clause before it asks CancellationClassifier.IsCancelled");
            }
        }
    }

    private static string? GuardCallDefect(CatchClauseSyntax c, IReadOnlyList<InvocationExpressionSyntax> calls, TokenScope scope)
    {
        var own = c.Declaration?.Identifier.ValueText ?? "";
        foreach (var call in calls)
        {
            var arguments = call.ArgumentList.Arguments;
            if (arguments.Count != 2) return "IsCancelled takes (exception, token)";
            if (own.Length == 0 || arguments[0].Expression is not IdentifierNameSyntax ex || ex.Identifier.ValueText != own)
                return "the filter must classify its own exception variable, it passes '" + arguments[0].Expression + "'";
            if (!IsMembersToken(arguments[1].Expression, scope))
                return "'" + arguments[1].Expression + "' is not the member's token: pass a parameter, a local captured before the "
                    + "first await, or a readonly field (a field that a later call replaces answers for the wrong operation)";
        }

        return null;
    }

    // ── K6 ───────────────────────────────────────────────────────────────────────────────────────────

    private static bool LogsOrThrows(BlockSyntax body)
    {
        foreach (var node in body.DescendantNodes())
        {
            if (node is ThrowStatementSyntax or ThrowExpressionSyntax) return true;
            if (node is InvocationExpressionSyntax invocation)
            {
                var name = InvokedName(invocation);
                if (name.StartsWith("Log", StringComparison.Ordinal)) return true;
                if (name is "Verbose" or "Debug" or "Information" or "Warning" or "Error" or "Fatal" or "Trace" or "WriteLine") return true;
            }
        }

        return false;
    }

    /// <summary>Every catch clause, with its K6 class.</summary>
    internal static IEnumerable<SilenceFinding> SilenceFindings(ProductTree tree)
    {
        foreach (var c in tree.Root.DescendantNodes().OfType<CatchClauseSyntax>())
        {
            // The clause's own trivia: a comment inside the braces, after the closing brace on its line, between
            // 'catch' and the brace, or on the line(s) directly above 'catch'.
            var hasComment = c.DescendantTrivia().Any(IsComment);
            string cls;
            if (c.Block.Statements.Count == 0) cls = hasComment ? EmptyWithReason : EmptyNoReason;
            else if (LogsOrThrows(c.Block) || FailureReason(c.Block) != null || hasComment) cls = Speaks;
            else cls = SilentNonEmpty;

            yield return new SilenceFinding(tree.Path, tree.LineOf(c.CatchKeyword), MemberOf(c), CaughtTypeOf(c), FirstStatementOf(c.Block), cls);
        }
    }

    /// <summary>Every expression statement that calls <c>Wait</c> with a first argument that is not a token and drops the result.</summary>
    internal static IEnumerable<SilenceFinding> DiscardedWaits(ProductTree tree)
    {
        foreach (var statement in tree.Root.DescendantNodes().OfType<ExpressionStatementSyntax>())
        {
            ExpressionSyntax expression = statement.Expression;
            if (expression is ConditionalAccessExpressionSyntax conditional) expression = conditional.WhenNotNull;
            if (expression is not InvocationExpressionSyntax invocation || InvokedName(invocation) != "Wait") continue;

            var arguments = invocation.ArgumentList.Arguments;
            if (arguments.Count == 0) continue;
            var firstArgument = LastIdentifier(arguments[0].Expression);
            if (arguments.Count == 1 && (firstArgument.EndsWith("token", StringComparison.OrdinalIgnoreCase) || firstArgument is "ct")) continue;

            yield return new SilenceFinding(tree.Path, tree.LineOf(statement), MemberOf(statement), "Wait", Normalize(statement.ToString()), "discarded timed Wait");
        }
    }
}
