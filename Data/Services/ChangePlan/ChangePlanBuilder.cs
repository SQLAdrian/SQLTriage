/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangePlan;

/// <summary>A finding of the audit (section 3): the object, what to do, why.</summary>
public sealed record PlanFinding(string CheckId, string Title, string Object, string What, string Why);

/// <summary>One change in the script. <see cref="Statement"/> and <see cref="Cost"/> are the composer's, with the
/// backup path filled in (R5) when it is known; <see cref="BlockedReason"/> set = the step stays commented out.</summary>
public sealed record PlanStep(int Number, int Stage, string CheckId, ObjectFix Fix, string Statement, string Cost,
    string? BlockedReason, IReadOnlyList<PreCheckRead> PreChecks);

/// <summary>A finding the plan does not change, and why (I4).</summary>
public sealed record NotCoveredRow(string CheckId, string Title, int Objects, string Reason);

/// <summary>An instruction for the application owner (implicit conversion, query hints): no server change.</summary>
public sealed record AppOwnerChange(string CheckId, ObjectFix Fix);

/// <summary>The whole plan, ready to render.</summary>
public sealed record ChangePlanDocument(
    string Server,
    InstanceRead Instance,
    DateTime AuditUtc,
    DateTime GeneratedUtc,
    string RunFile,
    IReadOnlyList<PlanFinding> Findings,
    IReadOnlyList<PlanStep> Steps,
    IReadOnlyList<AppOwnerChange> AppOwner,
    IReadOnlyList<NotCoveredRow> NotCovered,
    BackupFolderRead? BackupFolder)
{
    /// <summary>The stored plan's id (lane change-plan-3-verification-loop, R1): set by ChangePlanService.GenerateAsync, which
    /// persists the plan under it; printed in the PDF and the .sql header. Null for a plan no service generated (tests).</summary>
    public string? PlanId { get; init; }
}

/// <summary>The fix-level inputs the probes need, decided before any SELECT runs.</summary>
public sealed record PlanDraft(string Server, DateTime AuditUtc, string RunFile,
    IReadOnlyList<PlanFinding> Findings, IReadOnlyList<(string CheckId, ObjectFix Fix)> ScriptFixes,
    IReadOnlyList<AppOwnerChange> AppOwner, IReadOnlyList<NotCoveredRow> NotCovered);

/// <summary>
/// The pure half of the change plan (lane change-plan-1): which findings are in it, which are not and why (I4), the
/// stage of each change (R4), the backup path (R5) and the refusals (R3). It never connects to anything; the reads come
/// from <see cref="IChangePlanProbeRunner"/> through <see cref="ChangePlanService"/>.
/// </summary>
public static class ChangePlanBuilder
{
    /// <summary>The R4 stage of one value: Low / Online = 1; Medium / OnlineEditionLimited = 2; High / QuietPeriod / Offline = 3.
    /// Unset has no stage (the composer never emits it; a run holding it is refused before this runs).</summary>
    public static int StageOf(FixRisk risk) => risk switch
    {
        FixRisk.Low => 1,
        FixRisk.Medium => 2,
        FixRisk.High => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(risk), risk, "Unset has no stage"),
    };

    public static int StageOf(FixDisruption d) => d switch
    {
        FixDisruption.Online => 1,
        FixDisruption.OnlineEditionLimited => 2,
        FixDisruption.QuietPeriod or FixDisruption.Offline => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(d), d, "Unset has no stage"),
    };

    /// <summary>R4: the stage of a change is the later of its risk's stage and its disruption's stage.</summary>
    public static int StageOf(FixRisk risk, FixDisruption disruption) => Math.Max(StageOf(risk), StageOf(disruption));

    /// <summary>A finding = CheckClassification says FAIL or WARN (I4), never the raw pass bit alone (RawPassedGuardTests).</summary>
    internal static bool IsFinding(CheckResult r) => CheckClassification.IsWarn(r) || (CheckClassification.IsScorable(r) && !r.Passed);

    /// <summary>
    /// Why the plan did not read this row, or null when it did (lane bundle-change-plan-residuals, I1 and M3). An ERROR row
    /// (<see cref="CheckResult.ErrorMessage"/> set: CheckOutcome.Error or CheckOutcome.Corrupted) says so with its stored
    /// failure text, read back through <see cref="SafeErrorText.ForExport"/> (INV-RA: a row written before that rule shows
    /// the stored sentence, never a driver's raw message). A row whose <see cref="CheckResult.CannotSee"/> is NotPermitted,
    /// NotReachable, NothingReturned or NotRun gives the cannot-see words from <see cref="CannotSeeText"/>. PartialCoverage
    /// is NOT here: the producer writes it for every corpus WARN (CheckExecutionService), so such a row stays a finding.
    /// Census: Gated/ChangePlanBuilderTests.Every_finding_is_in_the_plan_or_not_covered.
    /// </summary>
    internal static string? NotReadReason(CheckResult r)
    {
        if (r.ErrorMessage is { } error)
            return string.IsNullOrWhiteSpace(error)
                ? ChangePlanText.NotRead
                : ChangePlanText.CouldNotRead(SafeErrorText.ForExport(error, SafeErrorText.CheckPhrase(r.CheckId))!);
        if (r.CannotSee is { } state && state != CannotSeeState.PartialCoverage)
            return CannotSeeText.Describe(r);
        return null;
    }

    /// <summary>R3: why a stored run cannot become a plan, or null when it can. Reads fixes only through the presenter.
    /// A row the plan did not read (<see cref="NotReadReason"/>) is skipped: its fixes are never used, so they cannot refuse the plan.</summary>
    public static string? Refusal(IReadOnlyList<CheckResult> results, IContentEntitlements? entitlements)
    {
        var imported = results.FirstOrDefault(r => r.ImportedAtUtc != null);
        if (imported is not null) return ChangePlanText.RefuseImported(imported.ImportSourceFile);
        foreach (var r in results.Where(x => NotReadReason(x) is null))
            foreach (var f in FixStepsPresenter.ListFor(r.ObjectFixes, r.CheckId, entitlements))
                if (f.Rollback is null || f.Risk == FixRisk.Unset || f.Disruption == FixDisruption.Unset
                    || f.RollbackKind == FixRollbackKind.Unset || f.Preconditions.Count == 0
                    || f.Preconditions.Any(p => p.Kind == FixPreconditionKind.Unset))
                    return ChangePlanText.RefusePredates;
        return null;
    }

    /// <summary>
    /// Every finding goes into the plan (a script step or an application-owner change) or into "Not covered" with its
    /// reason (I4), and every row the plan did not read (<see cref="NotReadReason"/>) goes into "Not covered" with that
    /// reason and nowhere else. Census: Gated/ChangePlanBuilderTests.Every_finding_is_in_the_plan_or_not_covered.
    /// </summary>
    public static PlanDraft Draft(string server, DateTime auditUtc, string runFile, IReadOnlyList<CheckResult> results, IContentEntitlements? entitlements)
    {
        var findings = new List<PlanFinding>();
        var script = new List<(string, ObjectFix)>();
        var owner = new List<AppOwnerChange>();
        var notCovered = new List<NotCoveredRow>();
        // I1 and M3 (lane bundle-change-plan-residuals): a row the plan did not read (an ERROR, or a cannot-see state other
        // than PartialCoverage) goes to "Not covered" with NotReadReason and is never a finding, a step, an application-owner
        // change, a pre-check or a verification line. It wins over accepted and withheld: an accepted risk on a row nobody
        // could read is still unread. Census: Gated/ChangePlanBuilderTests.Every_finding_is_in_the_plan_or_not_covered.
        foreach (var r in results.Where(x => IsFinding(x) || NotReadReason(x) is not null).OrderBy(x => x.CheckId, StringComparer.Ordinal))
        {
            var title = string.IsNullOrWhiteSpace(r.CheckName) ? r.CheckId : r.CheckName;
            var objects = r.OffendersTotal ?? r.Offenders?.Count ?? 0;
            if (NotReadReason(r) is { } notRead) { notCovered.Add(new NotCoveredRow(r.CheckId, title, objects, notRead)); continue; }
            if (r.IsAccepted) { notCovered.Add(new NotCoveredRow(r.CheckId, title, objects, ChangePlanText.ReasonAccepted)); continue; }
            if (!FixStepsPresenter.Allows(r.CheckId, entitlements)) { notCovered.Add(new NotCoveredRow(r.CheckId, title, objects, ChangePlanText.ReasonWithheld)); continue; }
            var fixes = FixStepsPresenter.ListFor(r.ObjectFixes, r.CheckId, entitlements);
            var unavailable = FixStepsPresenter.ListFor(r.ObjectFixUnavailable, r.CheckId, entitlements);
            foreach (var line in unavailable) notCovered.Add(new NotCoveredRow(r.CheckId, title, 1, ChangePlanText.ReasonUnavailable(line)));
            if (fixes.Count == 0)
            {
                if (unavailable.Count == 0) notCovered.Add(new NotCoveredRow(r.CheckId, title, objects, ChangePlanText.ReasonNoComposedFix));
                continue;
            }
            foreach (var f in fixes)
            {
                findings.Add(new PlanFinding(r.CheckId, title, f.Target, f.Summary, f.Why));
                // One change per object across checks: several checks that compose the SAME change (three log checks on
                // one log, PROVED live on NEW2022 2026-10-15) make ONE step that names every check.
                if (f.Kind == FixKind.Instruction)
                {
                    var o = owner.FindIndex(x => SameChange(x.Fix, f));
                    if (o >= 0) owner[o] = owner[o] with { CheckId = owner[o].CheckId + ", " + r.CheckId };
                    else owner.Add(new AppOwnerChange(r.CheckId, f));
                }
                else
                {
                    var s = script.FindIndex(x => SameChange(x.Item2, f));
                    if (s >= 0) script[s] = (script[s].Item1 + ", " + r.CheckId, script[s].Item2);
                    else script.Add((r.CheckId, f));
                }
            }
        }
        return new PlanDraft(server, auditUtc, runFile, findings, script, owner, notCovered);
    }

    /// <summary>The same change: one target, one statement.</summary>
    internal static bool SameChange(ObjectFix a, ObjectFix b) =>
        string.Equals(a.Target, b.Target, StringComparison.Ordinal) && string.Equals(a.Statement, b.Statement, StringComparison.Ordinal);

    /// <summary>R4: by stage, then risk, class, database, object.</summary>
    public static IReadOnlyList<(string CheckId, ObjectFix Fix, int Stage)> Order(IEnumerable<(string CheckId, ObjectFix Fix)> fixes) =>
        fixes.Select(x => (x.CheckId, x.Fix, Stage: StageOf(x.Fix.Risk, x.Fix.Disruption)))
             .OrderBy(x => x.Stage).ThenBy(x => x.Fix.Risk).ThenBy(x => x.Fix.Class)
             .ThenBy(x => x.Fix.Database ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Fix.Target, StringComparer.Ordinal)
             .ToList();

    /// <summary>The composer's one placeholder (ObjectFixComposer, LogGrowth: the BACKUP LOG statement and its cost).</summary>
    public const string BackupPathToken = "<backup_path>";

    private static readonly Regex AnyToken = new(@"<[A-Za-z_]+>", RegexOptions.CultureInvariant);

    /// <summary>True when the text still holds an unfilled placeholder token.</summary>
    public static bool HasToken(string text) => AnyToken.IsMatch(text);

    /// <summary>
    /// R5, THE one function that fills &lt;backup_path&gt; (the composer stays pure): a FILE path
    /// &lt;folder&gt;\&lt;db&gt;_log_&lt;yyyyMMddHHmmss&gt;Z.trn (UTC, marked Z), the database name made safe for a file name. In the statement
    /// the value sits inside N'...' so every ' is doubled; in the cost text it is plain. No folder: both stay as they are
    /// and the step is BLOCKED with "backup folder unknown".
    /// </summary>
    public static (string Statement, string Cost, string? Blocked) FillBackupPath(string statement, string cost, string database, string? folder, DateTime stampUtc)
    {
        if (!statement.Contains(BackupPathToken, StringComparison.Ordinal) && !cost.Contains(BackupPathToken, StringComparison.Ordinal))
            return (statement, cost, null);
        if (string.IsNullOrWhiteSpace(folder)) return (statement, cost, ChangePlanText.BackupFolderUnknown);
        var invalid = Path.GetInvalidFileNameChars();
        var safeDb = new string(database.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        var file = folder.TrimEnd('\\', '/') + "\\" + safeDb + "_log_" + stampUtc.ToString("yyyyMMddHHmmss'Z'", CultureInfo.InvariantCulture) + ".trn";
        return (statement.Replace(BackupPathToken, file.Replace("'", "''", StringComparison.Ordinal), StringComparison.Ordinal),
                cost.Replace(BackupPathToken, file, StringComparison.Ordinal), null);
    }

    /// <summary>The identity of one pre-check read, so each is read ONCE per generation (R6).</summary>
    public static string KeyOf(FixClass cls, FixPrecondition p) =>
        string.Join("\u001f", p.Kind == FixPreconditionKind.CapturedValueStillCurrent ? cls.ToString() : "", p.Kind.ToString(),
            p.Database, p.Schema ?? "", p.Object ?? "", p.Name ?? "", p.Expected);

    /// <summary>Section 7's "Value before the change": the Expected value of the step's CapturedValueStillCurrent
    /// pre-check (the composer sets it from the measured subject), or the ChangePlanText phrase when the fix has none, or
    /// when the composer did not read the value (<see cref="ObjectFixComposer.AnyPercentGrowth"/>: a percent growth).</summary>
    public static string CapturedValue(PlanStep step)
    {
        var p = step.Fix.Preconditions.FirstOrDefault(x => x.Kind == FixPreconditionKind.CapturedValueStillCurrent);
        return p is null || string.IsNullOrWhiteSpace(p.Expected)
               || string.Equals(p.Expected, ObjectFixComposer.AnyPercentGrowth, StringComparison.Ordinal)
            ? ChangePlanText.NotCapturedByAudit : p.Expected;
    }

    /// <summary>The finished plan: steps numbered in stage order, each with its reads and its backup path.</summary>
    public static ChangePlanDocument Assemble(PlanDraft draft, InstanceRead instance, IReadOnlyDictionary<string, PreCheckRead> reads,
        IReadOnlyDictionary<string, BackupFolderRead> folders, DateTime generatedUtc)
    {
        var steps = new List<PlanStep>();
        var n = 0;
        BackupFolderRead? firstFolder = null;
        foreach (var (checkId, fix, stage) in Order(draft.ScriptFixes))
        {
            var db = fix.Database ?? "";
            string? folder = null;
            if (folders.TryGetValue(db, out var fr)) { folder = fr.Folder; firstFolder ??= fr; }
            var (statement, cost, blocked) = FillBackupPath(fix.Statement, fix.Cost, db, folder, generatedUtc);
            var pre = new List<PreCheckRead>();
            foreach (var p in fix.Preconditions)
            {
                if (p.Kind == FixPreconditionKind.BackupFolderKnown && fr is not null)
                {
                    pre.Add(fr.Folder is null
                        ? new PreCheckRead(fix.Class, p, "", fr.ReadAtUtc, false, fr.Failure is null ? ChangePlanText.BackupFolderUnknown : ChangePlanText.BackupFolderUnknown + ": " + fr.Failure)
                        : new PreCheckRead(fix.Class, p, fr.Folder + " (" + ChangePlanText.FolderSource(fr.FromMsdb) + ")", fr.ReadAtUtc, true, null));
                    continue;
                }
                pre.Add(reads.TryGetValue(KeyOf(fix.Class, p), out var read)
                    ? read
                    : new PreCheckRead(fix.Class, p, "", null, false, ChangePlanText.NotRead));
            }
            steps.Add(new PlanStep(++n, stage, checkId, fix, statement, cost, blocked, pre));
        }
        return new ChangePlanDocument(draft.Server, instance, draft.AuditUtc, generatedUtc, draft.RunFile, draft.Findings, steps,
            draft.AppOwner, draft.NotCovered, firstFolder);
    }
}
