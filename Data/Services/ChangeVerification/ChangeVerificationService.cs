/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using SQLTriage.Data.Services.ChangePlan;
using SQLTriage.Data.Services.Editions;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>
/// The DBA's actions on a stored plan (brief R2, R3, R8 b): take a fresh baseline, mark the change applied, write the
/// Before/after PDF. The page's buttons (stage B2) call these; the live harness calls them directly. The PDF follows
/// FixSteps like the Change plan card (ruling C6); running due checks does not (that is the runner's job).
/// </summary>
public sealed class ChangeVerificationService
{
    private readonly ChangeVerificationStore _store;
    private readonly IContentEntitlements _entitlements;
    private readonly TimeProvider _clock;

    public ChangeVerificationService(ChangeVerificationStore store, IContentEntitlements entitlements, TimeProvider? clock = null)
    {
        _store = store;
        _entitlements = entitlements;
        _clock = clock ?? TimeProvider.System;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>R2: another Before capture, due now; refused once the plan is marked applied. Null = done.</summary>
    public string? TakeFreshBaseline(string planId)
    {
        var plan = _store.GetPlan(planId);
        if (plan is null) return ChangeVerificationText.RefuseNoPlan;
        if (plan.Status != PlanStatus.Made) return ChangeVerificationText.RefuseAlreadyApplied;
        _store.AddBefore(planId, Now);
        return null;
    }

    /// <summary>
    /// R3: the change was made at <paramref name="appliedUtc"/> (default now): not in the future, not before the newest
    /// completed baseline finished; refused with no completed baseline (R2). The app-clock time is converted to server
    /// time with the offset measured at that baseline (server UTC at its start minus the app clock at its start, I5),
    /// and both are stored. H1, H24 and W1 fall due at applied + 1 h, 24 h and 7 d. Null = done.
    /// </summary>
    public string? MarkApplied(string planId, DateTime? appliedUtc = null, string? by = null)
    {
        var plan = _store.GetPlan(planId);
        if (plan is null) return ChangeVerificationText.RefuseNoPlan;
        if (plan.Status != PlanStatus.Made) return ChangeVerificationText.RefuseAppliedTwice;
        var baseline = ChangeVerificationReport.BaselineOf(_store.GetCaptures(planId));
        if (baseline?.RanUtc is not { } baselineEnd || baseline.AppUtcStart is not { } appStart || baseline.ServerUtcStart is not { } serverStart)
            return ChangeVerificationText.RefuseNoBaseline;
        var now = Now;
        var applied = DateTime.SpecifyKind(appliedUtc ?? now, DateTimeKind.Utc);
        if (applied > now) return ChangeVerificationText.RefuseFuture;
        if (applied < baselineEnd) return ChangeVerificationText.RefuseBeforeBaseline(baselineEnd);
        var appliedServer = applied + (serverStart - appStart);
        return _store.MarkApplied(planId, applied, appliedServer, now, by) ? null : ChangeVerificationText.RefuseAppliedTwice;
    }

    /// <summary>The comparison as the report shows it, or null for an unknown plan.</summary>
    public VerificationReport? Report(string planId)
    {
        var plan = _store.GetPlan(planId);
        return plan is null ? null : ChangeVerificationReport.Build(plan, _store.GetCaptures(planId), _entitlements);
    }

    /// <summary>R8 b: writes <c>&lt;server&gt;_before-after_&lt;plan-id-short&gt;_&lt;yyyy-MM-dd-HHmmss&gt;Z.pdf</c> into
    /// <paramref name="outputDir"/> (default: the change plan's folder). Follows FixSteps (C6).</summary>
    public (string? Refusal, string? Path) WriteBeforeAfterPdf(string planId, string? outputDir = null)
    {
        if (!_entitlements.Has(ContentKind.FixSteps)) return (EditionCopy.For(ContentKind.FixSteps), null);
        var report = Report(planId);
        if (report is null) return (ChangeVerificationText.RefuseNoPlan, null);
        var dir = outputDir ?? ChangePlanService.DefaultOutputDir;
        Directory.CreateDirectory(dir);
        var now = Now;
        var server = report.Plan.Plan.Server;
        var safe = string.Concat(server.Select(c => c is '\\' or '/' or ':' || System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var stamp = now.ToString("yyyy-MM-dd-HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var path = System.IO.Path.Combine(dir, ChangeVerificationText.BeforeAndAfterFileName(safe, report.Plan.Plan.ShortId, stamp));
        File.WriteAllBytes(path, ChangeVerificationPdf.Build(report, now));
        return (null, path);
    }
}
