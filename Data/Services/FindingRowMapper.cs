/* In the name of God, the Merciful, the Compassionate */

// ── ONE CheckResult -> FindingRow MAPPER (lane report-bundles-preserve-measured-message-and-offenders, 2026-10-23) ──
//
// INVARIANT I-1. Every CheckResult -> FindingRow construction in the product goes through From() below. Before this
// there were five hand-built copies (QuickCheck findings PDF, QuickCheck Executive Briefing, ScheduledReportService,
// the CLI findings PDF, HaDrPostureReportService), and each carried a different subset of the result: only one set
// BusinessImpact, none carried the offending objects. Guard: DeliverableMapperCensusTests (IL over the product
// assembly: every method that constructs a FindingRow is this one or a named exemption whose source is not a
// CheckResult).
// INVARIANT I-3. The row carries CheckResult.Offenders / OffendersTotal in EVERY edition (ruling R9: plain facts, not
// fix steps); fix text stays gated through FixStepsPresenter (INV-U5a-3, FixTextCensusTests). Guard:
// FindingRowMapperTests.

#nullable enable

using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;

namespace SQLTriage.Data.Services;

/// <summary>The one CheckResult -> <see cref="FindingRow"/> mapper (I-1; DeliverableMapperCensusTests,
/// FindingRowMapperTests).</summary>
public static class FindingRowMapper
{
    /// <summary>
    /// Maps one result. State is <see cref="CheckClassification.FindingStateOf"/> unless <paramref name="state"/> overrides
    /// it (HaDrPostureReportService keeps its open-findings list Fail, see its call); Detail is
    /// <see cref="CheckClassification.FindingDetail"/> (cannot-see text, error, message, description); Server is
    /// <paramref name="server"/> or the result's instance. Withheld fix text prints the notice, never the Description
    /// fallback (INV-U5a-3).
    /// </summary>
    public static FindingRow From(CheckResult r, IContentEntitlements? e, string? server = null, FindingState? state = null) => new()
    {
        State          = state ?? CheckClassification.FindingStateOf(r),
        Name           = string.IsNullOrWhiteSpace(r.CheckName) ? (r.CheckId ?? "") : r.CheckName,
        Category       = r.Category ?? "",
        Severity       = r.Severity ?? "",
        Server         = server ?? r.InstanceName ?? "",
        Detail         = CheckClassification.FindingDetail(r),
        CannotSee      = r.CannotSee,
        Recommendation = FixStepsPresenter.For(r.RecommendedAction, r.CheckId, e) is { Withheld: true } w
                            ? w.Notice
                            : !string.IsNullOrWhiteSpace(r.RecommendedAction)
                            ? r.RecommendedAction!
                            : (r.Description ?? ""),
        BusinessImpact = r.BusinessImpact ?? "",
        Offenders      = r.Offenders,
        OffendersTotal = r.OffendersTotal,
        // I-4 (bundle-export-deliverables): the unreadable note's switch; the reason lines never reach the row.
        OffendersIncomplete = OffenderLines.IsIncomplete(r.OffendersUnreadable),
    };
}
