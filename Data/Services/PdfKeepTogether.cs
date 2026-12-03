/* In the name of God, the Merciful, the Compassionate */

using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace SQLTriage.Data.Services;

/// <summary>
/// THE keep-together helper for table data cells and finding cards in SQLTriage PDFs (lane gemini-pdf, INV-PDF-1,
/// 2026-10-07; moved out of AssessmentPdf.cs by lane change-plan-1 so ChangePlanPdf uses the same one).
/// Guards: <c>PdfKeepTogetherCensusTests</c> (every <c>table.Cell()</c> in every PDF builder is the receiver
/// of <see cref="KeepTogether"/>, read from the IL), <c>PdfPageIntegrityTests</c> and
/// <c>PdfPageIntegrityGatedTests</c>.
/// </summary>
internal static class PdfKeepTogether
{
    /// <summary>
    /// Keep-together height for table rows and finding cards: a row or card no taller than this never splits across a
    /// page; a taller one moves to the next page when less than KeepTogetherPt remains, then splits; it never throws.
    /// <para><b>Why 400.</b> Lower bound: the tallest CLAMPED row that must stay whole is an AssessmentPdf
    /// BundleFindingsTable message at the 1500-character clamp in the narrowest message column (Audit Evidence,
    /// portrait: 539pt minus 300pt of fixed columns, 3/5 of the rest, about 142pt): about 293pt of text, about 300pt row
    /// pitch, in the gemini-pdf re-gate's 1,486-character render (the round-1 verifier measured 310-319pt on its own
    /// fixture). A RecommendationCard clamps its texts at 320 and 200 characters (its Name is unclamped), so a card is
    /// normally far shorter (about 80pt in the round-1 gate's card fixture); a card taller than KeepTogetherPt splits
    /// like a row. Upper bound: <c>EnsureSpace</c> moves an element that does not fit to the next page, so the height
    /// must fit on a FRESH page or the row never places. The smallest fresh-page room for a table row is landscape (A4
    /// 595pt, margin 28, footer about 15pt, content padding 12, the HA/DR section block's border and padding 20, the
    /// repeated table header about 16): about 477pt. A4 portrait offers about 740pt. 400 sits inside both bounds with
    /// room either side.</para>
    /// <para>Guards on the bounds: <c>PdfPageIntegrityTests</c> (rows stay whole across a forced page boundary; an
    /// over-tall row splits without throwing; <c>Audit_evidence_rows_at_the_1500_character_clamp_stay_whole</c> sweeps
    /// the boundary through clamp-height rows and goes RED at 300, which pins the lower bound) and
    /// <c>PdfPageIntegrityGatedTests</c> (the Briefing and CIO card sweeps;
    /// <c>HaDr_over_tall_row_in_the_bordered_section_renders_without_throwing</c> throws at 490, which pins the upper
    /// bound).</para>
    /// </summary>
    internal const float KeepTogetherPt = 400f;

    /// <summary>Never QuestPDF's ShowEntire: it throws DocumentLayoutException when its content is taller than a page.</summary>
    internal static IContainer KeepTogether(this IContainer c) => c.EnsureSpace(KeepTogetherPt);
}
