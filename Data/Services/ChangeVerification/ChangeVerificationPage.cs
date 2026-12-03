/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>One stored plan as the /reports Change plan card lists it (R9): generated time, short id, status, capture states.</summary>
public sealed record PlanListRow(string PlanId, string ShortId, string Generated, string Status, string Checks, bool MayBaseline, bool MayApply);

/// <summary>
/// The Change plan card's stored-plan list and the change-time field (brief R9, R3), pure over the store so a test drives
/// it without a page. Every word comes from <see cref="ChangeVerificationText"/>. Guard: Gated/ChangeVerificationPageTests.
/// </summary>
public static class ChangeVerificationPage
{
    /// <summary>The server's stored plans, newest first, each with the newest capture of every kind.</summary>
    public static IReadOnlyList<PlanListRow> Rows(ChangeVerificationStore store, string server) =>
        store.GetPlans(server).OrderByDescending(p => p.Plan.GeneratedUtc).Select(p =>
        {
            var caps = store.GetCaptures(p.Plan.PlanId);
            var checks = caps.GroupBy(c => c.Kind).OrderBy(g => g.Key)
                .Select(g => g.OrderByDescending(c => c.Id).First())
                .Select(c => ChangeVerificationText.CaptureStateLine(c.Kind, c.State));
            var hasBaseline = ChangeVerificationReport.BaselineOf(caps) is not null;
            return new PlanListRow(p.Plan.PlanId, p.Plan.ShortId, ChangeVerificationText.Utc(p.Plan.GeneratedUtc),
                ChangeVerificationText.StatusName(p.Status), string.Join("; ", checks),
                p.Status == PlanStatus.Made, p.Status == PlanStatus.Made && hasBaseline);
        }).ToList();

    /// <summary>The DBA's change time (R3): empty = now (null); else yyyy-MM-dd HH:mm[:ss] as UTC; anything else is refused
    /// in words. The service refuses a future time and a time before the baseline.</summary>
    public static (DateTime? At, string? Refusal) ParseChangeTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        return DateTime.TryParseExact(text.Trim(), new[] { "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss" }, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? (DateTime.SpecifyKind(t, DateTimeKind.Utc), null)
            : (null, ChangeVerificationText.RefuseBadTime);
    }
}
