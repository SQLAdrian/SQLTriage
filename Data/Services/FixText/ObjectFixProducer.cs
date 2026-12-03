/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;

namespace SQLTriage.Data.Services.FixText;

/// <summary>
/// Fills <see cref="CheckResult.ObjectFixes"/> and <see cref="CheckResult.ObjectFixUnavailable"/> from a check's
/// offenders (I-1). Two rules hold here for every producer:
/// <list type="bullet">
/// <item>I-6, gate at the SOURCE: nothing is composed unless <see cref="FixStepsPresenter.Allows"/> is true for the
/// check id under the current entitlements, so an unentitled run carries no fix text anywhere, the per-run JSON
/// included (QuickCheckResultStore serialises results by reflection and strips nothing). Guard: FixTextProducerTests.</item>
/// <item>I-7, never silent and never the verdict: an offender the app cannot map is logged and becomes a "Fix text
/// unavailable for &lt;object&gt;: &lt;reason&gt;" line; this class writes ONLY the two fix-text properties (the plain
/// rows are FindingRows', called first and ungated), and any exception stays inside it. Guard: OffenderReaderTests.</item>
/// </list>
/// </summary>
public static class ObjectFixProducer
{
    /// <summary>From the verdict row's <c>offenders</c> column (null = the column is absent or NULL: nothing changes).
    /// framework-m1: the column is parsed ONCE, BEFORE and OUTSIDE the fix-steps gate, by <see cref="SQLTriage.Data.Findings.FindingRows"/>
    /// (the plain rows, every edition); only the fix half of that parse passes the gate below.
    /// Guard: FindingRowsTests.The_parse_is_outside_the_gate_and_I6_still_holds.</summary>
    public static void ApplyOffenders(CheckResult result, string? offendersXml, IContentEntitlements? entitlements,
        ServerTraits traits, ILogger logger)
    {
        if (result is null || string.IsNullOrWhiteSpace(offendersXml)) return;
        var set = SQLTriage.Data.Findings.FindingRows.Apply(result, offendersXml, logger);
        ApplyOffenders(result, set, entitlements, traits, logger);
    }

    /// <summary>The fix half of an already-read column. Only rows that carry <c>fix_class</c> produce a fix or an I-7
    /// line; a named object with no fix template adds nothing here (it is a plain row only).</summary>
    public static void ApplyOffenders(CheckResult result, OffenderSet? set, IContentEntitlements? entitlements,
        ServerTraits traits, ILogger logger)
    {
        if (result is null || set is null) return;
        try
        {
            var allowed = FixStepsPresenter.Allows(result.CheckId, entitlements);
            if (!allowed) return;
            var reads = set.Rows;
            var errors = reads.Where(r => r.Error != null).Select(r => $"Fix text unavailable for {r.ObjectLabel}: {r.Error}").ToList();
            Fill(result, reads.Where(r => r.Subject != null).Select(r => r.Subject!), errors, traits, logger);
        }
        catch (Exception ex)
        {
            Unavailable(result, new List<string> { "Fix text unavailable for this finding: the offenders could not be read (" + SafeErrorText.ForResult(ex, logger) + ")" }, logger);
        }
    }

    /// <summary>From subjects a C# producer already holds (the plan-probe's implicit conversions).</summary>
    public static void ApplySubjects(CheckResult result, IEnumerable<FixSubject>? subjects, IContentEntitlements? entitlements,
        ServerTraits traits, ILogger logger)
    {
        if (result is null || subjects is null) return;
        try
        {
            if (!FixStepsPresenter.Allows(result.CheckId, entitlements)) return;
            Fill(result, subjects.Take(OffenderContract.MaxOffenders), new List<string>(), traits, logger);
        }
        catch (Exception ex)
        {
            Unavailable(result, new List<string> { "Fix text unavailable for this finding: the fix text could not be composed (" + SafeErrorText.ForResult(ex, logger) + ")" }, logger);
        }
    }

    private static void Fill(CheckResult result, IEnumerable<FixSubject> subjects, List<string> unavailable,
        ServerTraits traits, ILogger logger)
    {
        var fixes = new List<ObjectFix>();
        foreach (var subject in subjects)
        {
            var outcome = ObjectFixComposer.Compose(subject, traits);
            // One change per object: several offenders that compose the SAME change (three sessions waiting on one
            // statement, PROVED live on NEW2022 2026-10-14) show it once.
            if (outcome.Fix != null)
            {
                if (!fixes.Any(f => f.Target == outcome.Fix.Target && f.Statement == outcome.Fix.Statement)) fixes.Add(outcome.Fix);
            }
            else if (outcome.Unavailable != null && !unavailable.Contains(outcome.Unavailable)) unavailable.Add(outcome.Unavailable);
        }
        if (fixes.Count > 0) result.ObjectFixes = fixes;
        Unavailable(result, unavailable, logger);
    }

    private static void Unavailable(CheckResult result, List<string> lines, ILogger logger)
    {
        if (lines.Count == 0) return;
        foreach (var line in lines)
            logger.LogWarning("[fix-text] {CheckId}: {Line}", result.CheckId, line);
        result.ObjectFixUnavailable = lines;
    }
}
