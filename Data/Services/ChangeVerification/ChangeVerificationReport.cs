/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>One cell of a check column: the value or the named state, and its verdict against the baseline.</summary>
public sealed record CheckCell(string Text, Verdict Verdict);

/// <summary>One metric row of the Before/after report (R8 b).</summary>
public sealed record MetricRow(MetricFamily Family, string? Database, string? Object, string Name, string Before,
    IReadOnlyDictionary<CaptureKind, CheckCell> Checks, string Rule, Verdict Latest, CaptureKind? LatestKind, bool? IsLogFile = null,
    string? Explanation = null);

/// <summary>One regressed metric and every plan step that watches it (I3).</summary>
public sealed record RegressionBlock(string Heading, string Values, IReadOnlyList<string> StepLines, string Attribution);

/// <summary>One capture as the report shows it: when it was due, when it ran, its state (I5).</summary>
public sealed record CaptureLine(CaptureKind Kind, DateTime DueUtc, DateTime? RanUtc, CaptureState State, string? Failure);

public sealed class VerificationReport
{
    public required PlanRow Plan { get; init; }
    public CaptureRow? Baseline { get; init; }
    public IReadOnlyList<CaptureLine> Captures { get; init; } = Array.Empty<CaptureLine>();
    public IReadOnlyList<MetricRow> Rows { get; init; } = Array.Empty<MetricRow>();
    public IReadOnlyList<RegressionBlock> Regressions { get; init; } = Array.Empty<RegressionBlock>();
    /// <summary>One line per capture whose disk read left out files that are not online (gate A3, finding F4): the
    /// baseline first, then the checks. Empty when every capture read every file.</summary>
    public IReadOnlyList<string> DiskNotes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The comparison (R5, R8 b, I3, I4): each metric's baseline against each check under its rule from
/// <see cref="ChangeVerificationRules"/>, and the regressions with the steps that watch them. Pure: reads only the store's
/// rows. Fix text (summary, rollback) is shown ONLY through <see cref="FixStepsPresenter.TextOrNotice"/>.
/// </summary>
public static class ChangeVerificationReport
{
    private static readonly CaptureKind[] CheckKinds = { CaptureKind.H1, CaptureKind.H24, CaptureKind.W1 };

    /// <summary>The newest completed Before capture: the baseline (R2).</summary>
    public static CaptureRow? BaselineOf(IEnumerable<CaptureRow> captures) =>
        captures.Where(c => c.Kind == CaptureKind.Before && c.State == CaptureState.Done && c.Metrics is not null)
                .OrderByDescending(c => c.ServerUtcEnd).ThenByDescending(c => c.Id).FirstOrDefault();

    /// <summary>A reading's text: its named state, or its value with its unit (I4: a state is never shown as a number). A
    /// profiled reading also says its method ("120 characters, exact", "at least 200 characters, from statistics").</summary>
    public static string Cell(MetricReading r) => r.State is { } s ? s
        : IsProfiled(r.Family) ? GuardedCaptureText.ProfiledValue(r.Family == MetricFamily.ProfiledMaxLength, r.Value!.Value, r.Method, r.Bytes == true)
        : IsXe(r.Family) && XeSampleMethod.SampleEveryOf(r.Method) is { } k
            ? GuardedCaptureText.XeSampledValue(ChangeVerificationText.Value(r.Family, r.Value!.Value, null), r.Executions ?? 0, k)
        : ChangeVerificationText.Value(r.Family, r.Value!.Value, r.Executions);

    public static VerificationReport Build(PlanRow plan, IReadOnlyList<CaptureRow> captures, IContentEntitlements? entitlements)
    {
        var baseline = BaselineOf(captures);
        var checks = CheckKinds.ToDictionary(k => k, k => captures.Where(c => c.Kind == k).OrderByDescending(c => c.Id).FirstOrDefault());
        var lines = captures.Select(c => new CaptureLine(c.Kind, c.DueUtc, c.RanUtc, c.State, c.Failure)).ToList();
        if (baseline?.Metrics is not { } b)
            return new VerificationReport { Plan = plan, Captures = lines };

        var rows = new List<MetricRow>();
        foreach (var key in Keys(b, checks.Values))
            rows.Add(Row(key, b, checks));
        foreach (var db in b.FrozenQueries.Select(q => q.Database).Distinct(StringComparer.OrdinalIgnoreCase))
            rows.Add(RegressedQueriesRow(db, b, checks));

        var regressions = new List<RegressionBlock>();
        foreach (var row in rows.Where(r => r.Latest == Verdict.Regressed && r.LatestKind is not null))
            regressions.Add(Block(row, plan.Plan.Steps, entitlements));
        return new VerificationReport
        {
            Plan = plan, Baseline = baseline, Captures = lines, Rows = rows, Regressions = regressions,
            DiskNotes = DiskNotes(new[] { baseline }.Concat(CheckKinds.Select(k => checks[k]))),
        };
    }

    /// <summary>Gate A3, finding F4 (ruling A3-2-R4): for each capture whose disk read left out data or log files that
    /// are not online (CaptureMetrics.DiskNotOnlineFiles above 0), the capture's name and THE ONE SENTENCE. A capture
    /// that is missing, has no metrics, or left nothing out adds no line. Test: A3FixSqlTests.</summary>
    internal static IReadOnlyList<string> DiskNotes(IEnumerable<CaptureRow?> captures) =>
        captures.Where(c => c?.Metrics is { DiskNotOnlineFiles: > 0 })
                .Select(c => ChangeVerificationText.DiskNotOnlineLine(c!.Kind, c.Metrics!.DiskNotOnlineFiles))
                .ToList();

    private sealed record MetricKey(MetricFamily Family, string? Database, string? Object, bool? IsLogFile = null);

    /// <summary>Every metric of the baseline in order; autogrowth also takes every file a check saw (a file with no events
    /// in the baseline's covered window had 0).</summary>
    private static IEnumerable<MetricKey> Keys(CaptureMetrics b, IEnumerable<CaptureRow?> checks)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in b.Readings.Where(r => r.Family != MetricFamily.AutogrowthPerHour))
            if (seen.Add(r.Key)) yield return new MetricKey(r.Family, r.Database, r.Object);
        var files = b.Readings.Concat(checks.Where(c => c?.Metrics is not null).SelectMany(c => c!.Metrics!.Readings))
            .Where(r => r.Family == MetricFamily.AutogrowthPerHour && r.Database is not null).ToList();
        foreach (var r in files)
            if (seen.Add(r.Key)) yield return new MetricKey(r.Family, r.Database, r.Object, r.IsLogFile);
        // No file grew anywhere: the one all-files row carries the total (0) or the named state.
        if (files.Count == 0) yield return new MetricKey(MetricFamily.AutogrowthPerHour, null, null);
    }

    /// <summary>The reading for a key in one capture. Autogrowth: when the capture's trace covered its window (the marker
    /// reading has a value) a file it did not list had 0 events; when it did not, the marker's named state.</summary>
    private static MetricReading? Find(CaptureMetrics m, MetricKey k)
    {
        var hit = m.Readings.FirstOrDefault(r => r.Family == k.Family && Eq(r.Database, k.Database) && Eq(r.Object, k.Object));
        if (hit is null && (IsXe(k.Family) || IsProfiled(k.Family)))
        {
            // Lane change-plan-4: a capture whose Extended Events half or data profiling did not run (not opted in, No-Pants
            // off, the guard refused) holds ONE capture-wide named state per family; every per-query, per-database or
            // per-column row shows it. Stage B1b: a database-wide state (Object null, e.g. its column list was refused)
            // shows on that database's column rows.
            var state = m.Readings.FirstOrDefault(r => r.Family == k.Family && r.Database is null && r.Object is null && r.State is not null)
                        ?? (k.Object is null ? null : m.Readings.FirstOrDefault(r => r.Family == k.Family && Eq(r.Database, k.Database) && r.Object is null && r.State is not null));
            return state is null ? null : MetricReading.Missing(k.Family, state.State!, k.Database, k.Object);
        }
        if (hit is not null || k.Family != MetricFamily.AutogrowthPerHour) return hit;
        var marker = m.Readings.FirstOrDefault(r => r.Family == MetricFamily.AutogrowthPerHour && r.Database is null);
        if (marker is null) return null;
        return marker.State is { } s ? MetricReading.Missing(k.Family, s, k.Database, k.Object) : MetricReading.Of(k.Family, 0, k.Database, k.Object);
    }

    private static bool Eq(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    internal static bool IsXe(MetricFamily f) =>
        f is MetricFamily.XeQueryAvgDurationMs or MetricFamily.XeQueryAvgCpuMs or MetricFamily.XeSpillsPerMin or MetricFamily.XeRecompilesPerMin;

    /// <summary>Lane change-plan-4 stage B1b: the two opt-in data profiling families.</summary>
    internal static bool IsProfiled(MetricFamily f) => f is MetricFamily.ProfiledMaxLength or MetricFamily.ProfiledNullPercent;

    /// <summary>Lane change-plan-4 (Q3): the one-sentence explanation under a Regressed Extended Events row; null for every
    /// other family (their block keeps "Baseline x; now y.").</summary>
    internal static string? Explain(MetricReading before, MetricReading after)
    {
        if (before.Value is not double b || after.Value is not double a) return null;
        return before.Family switch
        {
            MetricFamily.XeQueryAvgDurationMs => GuardedCaptureText.XeDurationLine(after.Database, b > 0 ? a / b : 0, b, a, after.Executions ?? 0),
            MetricFamily.XeQueryAvgCpuMs => GuardedCaptureText.XeCpuLine(after.Database, b > 0 ? a / b : 0, b, a, after.Executions ?? 0),
            MetricFamily.XeSpillsPerMin => GuardedCaptureText.XeSpillsLine(after.Database, b, a),
            MetricFamily.XeRecompilesPerMin => GuardedCaptureText.XeRecompilesLine(after.Database, b, a),
            MetricFamily.ProfiledMaxLength => GuardedCaptureText.ProfiledShorterLine(after.Object, b, a, after.Bytes == true),
            MetricFamily.ProfiledNullPercent => GuardedCaptureText.ProfiledEmptierLine(after.Object, b, a),
            _ => null,
        };
    }

    internal static (Verdict, string?) Judge(MetricRule rule, MetricReading before, MetricReading after)
    {
        if (after.State == ChangeVerificationText.Restarted) return (Verdict.NotComparable, null);
        if (before.State is not null || after.State is not null) return (Verdict.NotMeasured, null);
        if (rule.MinExecutions > 0 && ((before.Executions ?? 0) < rule.MinExecutions || (after.Executions ?? 0) < rule.MinExecutions))
            return (Verdict.NotMeasured, ChangeVerificationText.FewRuns(rule.MinExecutions));
        // Stage B1b (critic H9): a profiled pair is judged ONLY when both readings are exact scans; a statistics or sample
        // reading on either side is shown with its method and never judged (mutation m12 judges a sample-vs-scan pair).
        if (IsProfiled(rule.Family) && (before.Method != ProfileMethod.Scan || after.Method != ProfileMethod.Scan))
            return (Verdict.NotComparable, GuardedCaptureText.EstimatedNotCompared);
        // Lane bundle-xe-ring-buffer-panels (R2, the switch in XeSampleMethod.Judging): a 1-in-k sampled XE average on either side.
        if (IsXe(rule.Family) && XeSampleMethod.Judging == XeSampledJudging.EstimatedNotCompared
            && (XeSampleMethod.SampleEveryOf(before.Method) is not null || XeSampleMethod.SampleEveryOf(after.Method) is not null))
            return (Verdict.NotComparable, GuardedCaptureText.EstimatedNotCompared);
        return (ChangeVerificationRules.Judge(rule, before.Value, after.Value), null);
    }

    private static MetricRow Row(MetricKey key, CaptureMetrics b, IReadOnlyDictionary<CaptureKind, CaptureRow?> checks)
    {
        var (family, db, obj) = (key.Family, key.Database, key.Object);
        var rule = ChangeVerificationRules.For(family);
        var before = Find(b, key) ?? MetricReading.Missing(family, ChangeVerificationText.NotInThisCheck, db, obj);
        var cells = new Dictionary<CaptureKind, CheckCell>();
        Verdict latest = Verdict.NotMeasured;
        CaptureKind? latestKind = null;
        string? explanation = null;
        foreach (var (kind, cap) in checks)
        {
            if (cap is null) continue;
            if (cap.State != CaptureState.Done || cap.Metrics is null)
            {
                explanation = null;
                var text = ChangeVerificationText.StateName(cap.State) + (cap.Failure is { } f ? ": " + f : "");
                cells[kind] = new CheckCell(text, Verdict.NotMeasured);
                continue;
            }
            var after = Find(cap.Metrics, key) ?? MetricReading.Missing(family, ChangeVerificationText.NotInThisCheck, db, obj);
            var (v, why) = Judge(rule, before, after);
            cells[kind] = new CheckCell(why is null ? Cell(after) : Cell(after) + "; " + why, v);
            latest = v;
            latestKind = kind;
            explanation = v == Verdict.Regressed ? Explain(before, after) : null;
        }
        return new MetricRow(family, db, obj, ChangeVerificationText.MetricName(family, db, obj), Cell(before), cells, rule.Words, latest, latestKind, key.IsLogFile,
            explanation);
    }

    /// <summary>The regressed-queries flag per database (the twin panel's rule, R5): how many frozen statements run more
    /// than twice their baseline average with at least 5 runs in the check window.</summary>
    private static MetricRow RegressedQueriesRow(string db, CaptureMetrics b, IReadOnlyDictionary<CaptureKind, CaptureRow?> checks)
    {
        var rule = ChangeVerificationRules.For(MetricFamily.QsRegressedQueries);
        var baseRows = b.Readings.Where(r => r.Family == MetricFamily.QsAvgDurationMs && Eq(r.Database, db) && r.Value is not null).ToList();
        var cells = new Dictionary<CaptureKind, CheckCell>();
        Verdict latest = Verdict.NotMeasured;
        CaptureKind? latestKind = null;
        foreach (var (kind, cap) in checks)
        {
            if (cap is null) continue;
            if (cap.State != CaptureState.Done || cap.Metrics is null)
            {
                cells[kind] = new CheckCell(ChangeVerificationText.StateName(cap.State), Verdict.NotMeasured);
                continue;
            }
            var after = cap.Metrics.Readings.Where(r => r.Family == MetricFamily.QsAvgDurationMs && Eq(r.Database, db)).ToList();
            var measured = after.Where(r => r.Value is not null).ToList();
            if (measured.Count == 0 || baseRows.Count == 0)
            {
                var state = after.FirstOrDefault(r => r.State is not null)?.State ?? ChangeVerificationText.NotInThisCheck;
                cells[kind] = new CheckCell(state, Verdict.NotMeasured);
                latest = Verdict.NotMeasured;
                latestKind = kind;
                continue;
            }
            var flagged = measured.Count(a => baseRows.FirstOrDefault(x => Eq(x.Object, a.Object)) is { } x
                                              && ChangeVerificationRules.IsRegressedQuery(x.Value!.Value, a.Value!.Value, a.Executions ?? 0));
            var v = ChangeVerificationRules.Judge(rule, 0, flagged);
            cells[kind] = new CheckCell(ChangeVerificationText.Value(MetricFamily.QsRegressedQueries, flagged, null), v);
            latest = v;
            latestKind = kind;
        }
        var beforeText = baseRows.Count == 0 ? ChangeVerificationText.QueryNotInStore : ChangeVerificationText.Value(MetricFamily.QsRegressedQueries, 0, null);
        return new MetricRow(MetricFamily.QsRegressedQueries, db, null, ChangeVerificationText.MetricName(MetricFamily.QsRegressedQueries, db, null),
            beforeText, cells, rule.Words, latest, latestKind);
    }

    /// <summary>I3: the regressed metric, its values, and EVERY step that watches it, each with its number, object, change
    /// and rollback line verbatim; one step = that change; several = all of them and "cannot single one out".</summary>
    private static RegressionBlock Block(MetricRow row, IReadOnlyList<StoredStep> steps, IContentEntitlements? e)
    {
        var at = row.LatestKind!.Value;
        var watching = ChangeVerificationAttribution.StepsWatching(row.Family, row.Database, steps, row.Object, row.IsLogFile);
        var lines = new List<string>();
        foreach (var s in watching)
        {
            var summary = FixStepsPresenter.TextOrNotice(s.Summary, s.CheckId, e);
            lines.Add(s.AppOwner ? ChangeVerificationText.AppOwnerLine(s.Target, summary) : ChangeVerificationText.StepLine(s.Number, s.Target, summary));
            lines.Add(RollbackText(s, e));
        }
        var attribution = watching.Count switch
        {
            // Stage B1b (M13): no fix class changes a column's contents, so a profiled row names no step and says why.
            0 when IsProfiled(row.Family) => GuardedCaptureText.NoStepChangesColumn,
            0 => ChangeVerificationText.NoStepWatches,
            1 => ChangeVerificationText.OneStepWatches,
            var n => ChangeVerificationText.SeveralStepsWatch(n),
        };
        return new RegressionBlock(ChangeVerificationText.RegressionHeading(row.Name, at),
            row.Explanation ?? ChangeVerificationText.RegressionValues(row.Before, row.Checks[at].Text), lines, attribution);
    }

    /// <summary>
    /// R8 a: section 8's "Measured after" cell per plan step number: the verdicts, at the latest completed check, of every
    /// metric row that step watches (<see cref="ChangeVerificationAttribution.StepsWatching"/>, the same attribution the
    /// regression blocks use); the named state when no check completed; no entry for a step with no capture at all. The
    /// change plan PDF is written once, when the plan is made, so today it never receives this map: its section 8 prints
    /// <see cref="ChangeVerificationText.SeeBeforeAfter"/> for a stored plan. This path is kept for a re-render of the plan.
    /// Guard: Gated/ChangeVerificationPageTests.
    /// </summary>
    public static IReadOnlyDictionary<int, string> MeasuredAfter(VerificationReport report)
    {
        var map = new Dictionary<int, string>();
        if (report.Captures.Count == 0) return map;
        var latest = report.Captures.Where(c => c.Kind != CaptureKind.Before && c.State == CaptureState.Done).OrderByDescending(c => c.Kind).FirstOrDefault();
        var pending = report.Captures.Where(c => c.Kind != CaptureKind.Before && c.State != CaptureState.Done).OrderBy(c => c.Kind).FirstOrDefault();
        foreach (var step in report.Plan.Plan.Steps.Where(s => !s.AppOwner))
        {
            if (latest is null)
            {
                map[step.Number] = pending is null ? ChangeVerificationText.NoCheckYet : ChangeVerificationText.MeasuredState(pending.Kind, pending.State, pending.Failure);
                continue;
            }
            var watched = report.Rows.Where(r => r.Checks.ContainsKey(latest.Kind)
                    && ChangeVerificationAttribution.StepsWatching(r.Family, r.Database, new[] { step }, r.Object, r.IsLogFile).Count > 0)
                .GroupBy(r => r.Family).OrderBy(g => g.Key)
                .Select(g => ChangeVerificationText.FamilyVerdicts(g.Key, g.Select(r => r.Checks[latest.Kind].Verdict).ToList())).ToList();
            map[step.Number] = watched.Count == 0
                ? ChangeVerificationText.MeasuredAt(latest.Kind, ChangeVerificationText.NothingWatched)
                : ChangeVerificationText.MeasuredAt(latest.Kind, string.Join("; ", watched));
        }
        return map;
    }

    /// <summary>The step's rollback line: the statement verbatim; NotReversible and NoServerChange each say so in words.</summary>
    internal static string RollbackText(StoredStep s, IContentEntitlements? e) => s.RollbackKind switch
    {
        FixRollbackKind.NoServerChange => ChangeVerificationText.NoServerChangeLine,
        FixRollbackKind.NotReversible => ChangeVerificationText.NotReversibleLine(FixStepsPresenter.TextOrNotice(s.Rollback, s.CheckId, e)),
        _ => ChangeVerificationText.RollbackLine(FixStepsPresenter.TextOrNotice(s.Rollback, s.CheckId, e)),
    };
}
