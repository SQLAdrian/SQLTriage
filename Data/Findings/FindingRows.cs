/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Findings;

/// <summary>
/// Fills <see cref="CheckResult.Offenders"/>, <see cref="CheckResult.OffendersTotal"/> and
/// <see cref="CheckResult.OffendersUnreadable"/> from the verdict row's <c>offenders</c> column, parsing it ONCE
/// (<see cref="OffenderContract.Read"/>). NOT edition-gated (ruling R9): a plain row names the object, its measure
/// and the reason, facts the community-visible message already states. The fix half of the same parse is handed to
/// <see cref="ObjectFixProducer"/>, which alone applies the fix-steps gate (I-6).
/// Fail-open, never the verdict: this writes only the three properties above, and any exception stays inside it.
/// Guards: FindingRowsTests (the parse is outside the gate; I-6 still holds; the NEW2022 planted case).
/// </summary>
public static class FindingRows
{
    public static OffenderSet? Apply(CheckResult result, string? offendersXml, ILogger logger)
    {
        if (result is null || string.IsNullOrWhiteSpace(offendersXml)) return null;
        try
        {
            var set = OffenderContract.Read(offendersXml);
            var objects = set.Rows.Where(r => r.Object != null).Select(r => r.Object!).ToList();
            var lines = set.Rows.Where(r => r.RowError != null)
                .Select(r => $"Offender unreadable: {r.ObjectLabel}: {r.RowError}").Distinct().ToList();
            if (set.TotalError != null) lines.Add("Offender count unreadable: " + set.TotalError);
            if (objects.Count > 0) result.Offenders = objects;
            result.OffendersTotal = set.Total;
            Unreadable(result, lines, logger);
            return set;
        }
        catch (Exception ex)
        {
            Unreadable(result, new List<string> { "Offenders unreadable for this finding (" + Services.SafeErrorText.ForResult(ex, logger) + ")" }, logger);
            return null;
        }
    }

    private static void Unreadable(CheckResult result, List<string> lines, ILogger logger)
    {
        if (lines.Count == 0) return;
        foreach (var line in lines)
            logger.LogWarning("[finding-rows] {CheckId}: {Line}", result.CheckId, line);
        result.OffendersUnreadable = lines;
    }
}
