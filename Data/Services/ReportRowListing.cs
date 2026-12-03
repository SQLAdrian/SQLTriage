/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Data.Services;

/// <summary>Which check rows a rendered Audit Assessment table lists. Chosen once per document by
/// <see cref="ReportRowListing.Resolve(IBundleAccessor?)"/>; see <see cref="ReportRowListing"/> for the
/// invariant.</summary>
public enum RowListing
{
    /// <summary>Failed checks (<see cref="FindingState.Fail"/>) only. No licence, a Free licence or a demo mint.</summary>
    FailedOnly,

    /// <summary>Failed and partial checks (<see cref="FindingState.Fail"/> and <see cref="FindingState.Warn"/>,
    /// which the PDF labels "Partial"). A customer Full licence. Error and Accepted rows are NOT listed here:
    /// they are counted, by kind, in the not-listed sentence (ruling C7, 2026-10-19).</summary>
    FailedAndPartial,

    /// <summary>Every row, every state. The Consultant listing.</summary>
    All,
}

/// <summary>
/// INVARIANT (lane assessment-pdf-rows-by-tier, 2026-10-19): this type is the ONLY place a licence tier
/// hides check rows from a rendered client document. Every construction of <see cref="FindingsReport"/>
/// must choose a <see cref="RowListing"/> explicitly (<see cref="FindingsReport.Listing"/> is
/// <c>required</c>, so the COMPILER refuses a construction without one: that is the census of every
/// caller). Every summary number in the document stays the TRUE total of ALL rows: only the list handed
/// to the findings table is filtered, at its one call site in <c>AssessmentPdf.BuildFindingsReport</c>.
/// Every listing that hides at least one row prints ONE sentence (<see cref="NotListedNote"/>) naming how
/// many rows of which kind are not listed. A report never looks better or worse than the server is.
///
/// <para>Guarded by <c>SQLTriage.Tests.Findings.ReportRowListingTests</c> (the state table, the pure
/// resolution table, the licence resolution and the note text; runs on every profile, CI included) and
/// <c>SQLTriage.Tests.Gated.AssessmentPdfRowListingTests</c> (the rendered PDF bytes per listing: hidden
/// rows absent, listed rows present, totals identical across listings, the note present exactly when rows
/// are hidden; full profiles only, because the findings PDF is compiled out of community).
/// <c>SQLTriage.Tests.Gated.AssessmentPdfRowListingLiveTests</c> re-renders a real audit run's rows per
/// listing when <c>SQLTRIAGE_ROWLISTING_LIVE_JSON</c> names that run's JSON (skipped otherwise).</para>
///
/// <para>Compiled OUTSIDE every <c>#if</c> on purpose, so the policy and its unit tests exist in the
/// community build too; only the PDF wiring sits behind <c>SQLT_NO_REPORT_FINDINGS_PDF</c>.</para>
/// </summary>
public static class ReportRowListing
{
    /// <summary>
    /// THE decision table, pure. Only a customer licence (<see cref="FullTierState.Available"/>) widens
    /// the listing; every other state, a demo mint included (ruling 2026-08-05: a demo is not a customer
    /// licence), lists failed checks only. <paramref name="consultant"/> matters only on a customer
    /// licence: a consultant claim on anything else fails closed to <see cref="RowListing.FailedOnly"/>.
    /// </summary>
    public static RowListing Resolve(FullTierState state, bool consultant) => state switch
    {
        FullTierState.Available => consultant ? RowListing.All : RowListing.FailedAndPartial,
        _ => RowListing.FailedOnly,
    };

    /// <summary>The listing for this licence. Composition only: the decisions live in
    /// <see cref="Resolve(FullTierState, bool)"/>.</summary>
    public static RowListing Resolve(IBundleAccessor? bundle) =>
        Resolve(FullTierGate.Evaluate(bundle), IsConsultant(bundle));

    /// <summary>
    /// The Consultant seam: asks the ONE shared gate, never decides itself (lane consultant-tier I4). A
    /// Consultant licence is a Full bundle plus the signed <c>features.consultant</c> claim, so
    /// <see cref="FullTierGate.Evaluate"/> returns Available for it; <see cref="ConsultantTierGate.IsAvailable"/>
    /// adds the private-build symbol (SQLT_CONSULTANT) and the claim. Census: ConsultantClaimReaderCensusTests.
    /// (The interim body <c>BuildModules.PerfReport &amp;&amp; FullTierGate.IsAvailable</c> granted it to every
    /// Full licence on a private build; swapped by the second-landing lane, hub ruling 2026-10-20.)
    /// </summary>
    public static bool IsConsultant(IBundleAccessor? bundle) =>
        ConsultantTierGate.IsAvailable(bundle);

    /// <summary>THE state table: does <paramref name="listing"/> list a row in <paramref name="state"/>?
    /// An undefined listing throws rather than silently hiding or showing rows.</summary>
    public static bool Lists(RowListing listing, FindingState state) => listing switch
    {
        RowListing.All => true,
        RowListing.FailedAndPartial => state is FindingState.Fail or FindingState.Warn,
        RowListing.FailedOnly => state == FindingState.Fail,
        _ => throw new ArgumentOutOfRangeException(nameof(listing), listing, "Unknown row listing."),
    };

    /// <summary>The rows <paramref name="listing"/> lists, in their incoming order. Hand ONLY the findings
    /// table this list; every total keeps reading the unfiltered rows.</summary>
    public static List<FindingRow> Apply(IEnumerable<FindingRow> rows, RowListing listing) =>
        rows.Where(r => Lists(listing, r.State)).ToList();

    // Order the hidden kinds are named in, and the words the sentence uses for each. The words follow the
    // PDF's own state labels (AssessmentPdf Table: Pass, Finding, Error, Skip, Accepted, Partial, Info).
    // Every FindingState is here, so a kind the table ever hides is named, never folded into "other".
    private static readonly (FindingState State, string One, string Many, string Adjective)[] Kinds =
    {
        (FindingState.Pass,     "passed",   "passed",   "passed"),
        (FindingState.Error,    "error",    "errors",   "error"),
        (FindingState.Accepted, "accepted", "accepted", "accepted"),
        (FindingState.Skipped,  "skipped",  "skipped",  "skipped"),
        (FindingState.Info,     "info",     "info",     "info"),
        (FindingState.Warn,     "partial",  "partial",  "partial"),
        (FindingState.Fail,     "failed",   "failed",   "failed"),
    };

    // The listed kinds, in the order a reader names them ("failed and partial"), derived from Lists so
    // the sentence cannot disagree with the table.
    private static readonly FindingState[] ListedOrder =
    {
        FindingState.Fail, FindingState.Warn, FindingState.Error, FindingState.Accepted,
        FindingState.Pass, FindingState.Skipped, FindingState.Info,
    };

    private static string ListedKinds(RowListing listing, string conjunction)
    {
        var words = ListedOrder.Where(s => Lists(listing, s))
                               .Select(s => Kinds.First(k => k.State == s).Adjective)
                               .ToList();
        return words.Count switch
        {
            0 => "no",
            1 => words[0],
            _ => string.Join(", ", words.Take(words.Count - 1)) + $" {conjunction} " + words[^1],
        };
    }

    /// <summary>
    /// The one sentence naming every hidden kind with its count, counted from the UNFILTERED
    /// <paramref name="allRows"/>, e.g. <c>This report lists failed checks only. Not listed: 412 passed,
    /// 5 errors, 3 accepted, 2 skipped, 1 info.</c> Empty when the listing hides nothing. Never says
    /// "this edition": a full build with a Free licence lists failed checks only too.
    /// </summary>
    public static string NotListedNote(IEnumerable<FindingRow> allRows, RowListing listing)
    {
        var hidden = allRows.Where(r => !Lists(listing, r.State))
                            .GroupBy(r => r.State)
                            .ToDictionary(g => g.Key, g => g.Count());
        if (hidden.Count == 0) return "";

        var parts = Kinds.Where(k => hidden.ContainsKey(k.State))
                         .Select(k => $"{hidden[k.State]} {(hidden[k.State] == 1 ? k.One : k.Many)}");
        return $"This report lists {ListedKinds(listing, "and")} checks only. Not listed: {string.Join(", ", parts)}.";
    }

    /// <summary>The line printed in place of an empty filtered table, e.g. <c>No failed checks to
    /// list.</c> The not-listed sentence is still printed, so a run of errors is never read as a clean
    /// server.</summary>
    public static string NothingListedLine(RowListing listing) =>
        $"No {ListedKinds(listing, "or")} checks to list.";
}
