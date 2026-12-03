/* In the name of God, the Merciful, the Compassionate */

// ── ONE EXPORT PROJECTION OF A FINDING (lane bundle-export-deliverables, 2026-10-26) ────────────────────────────────
//
// INVARIANT I-E1. Every writer that emits a CheckResult to a client FILE (the portal Export Pack's check_results.csv,
// the CLI --format csv, the CLI --format json, the QuickCheck page's auto-export CSV) carries, per finding, the detail
// /audit shows, and takes it from For() below, never from a copy of its own: the cannot-see state and its reason, the
// why (Description), the fix text, the sources, the offender lines with their true total, and the unreadable-offender
// note. Each property of this record is one export field; its NAME is the column header (or JSON key) a writer emits,
// except where ExportFindingFieldsCensusTests declares an alias (the portal pack's fix text stays in its v1
// RecommendedAction column). Guard: ExportFindingFieldsCensusTests (IL over the product assembly: every owner that
// reads CheckResult.Message and writes a file, and every IExportDataset that reads a CheckResult, calls For(); plus each
// writer run on a fixture with every field set, Free and Full). Born from four writers each carrying a different subset.
//
// What is in, what is out, stated once:
//   * FixText goes ONLY through FixStepsPresenter.TextOrNotice (INV-U5a-3, FixTextCensusTests): Free shows the notice.
//   * Description ships RAW (corpus Markdown), as the result-store JSON already carries it (R-C13).
//   * Sources = every SqlCheck.Sources entry, URL or not, joined by " | " (R-C12). "Maps to" (framework mappings) is a
//     framework view, not finding detail, and is excluded this lane (R-C12). BusinessImpact is excluded: no corpus file
//     carries it (brief Q6).
//   * Offenders = OffenderLines.For(...).All() joined by " | " ("and N more" last); OffendersNote is the ONE fixed
//     sentence OffenderLines.UnreadableNoteText or empty (I-4, R-C2). OffendersTotal is the true total, empty when the
//     result has no offender column at all.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;

namespace SQLTriage.Data.Services;

/// <summary>A CheckId -> <see cref="SqlCheck"/> map built ONCE per export (R-C11: GetCheckById is a linear scan).</summary>
public sealed class ExportCheckLookup
{
    public static readonly ExportCheckLookup Empty = new(Array.Empty<SqlCheck>());

    private readonly Dictionary<string, SqlCheck> _byId = new(StringComparer.Ordinal);

    private ExportCheckLookup(IEnumerable<SqlCheck> checks)
    {
        // First wins, as CheckRepositoryService.GetCheckById (FirstOrDefault) resolves a duplicate id.
        foreach (var c in checks)
            if (c?.Id is { Length: > 0 } id && !_byId.ContainsKey(id)) _byId[id] = c;
    }

    /// <summary>A snapshot of <paramref name="checks"/> (null = no catalogue: every lookup misses).</summary>
    public static ExportCheckLookup From(IEnumerable<SqlCheck>? checks) =>
        checks is null ? Empty : new ExportCheckLookup(checks.ToList());

    public SqlCheck? Find(string? checkId) =>
        checkId is { Length: > 0 } && _byId.TryGetValue(checkId, out var c) ? c : null;
}

/// <summary>
/// The export fields of one finding (I-E1; ExportFindingFieldsCensusTests). Every property is a flat cell string; its
/// name is the header or JSON key the writers emit.
/// </summary>
public sealed record ExportFindingFields(
    string CannotSee,
    string CannotSeeReason,
    string Description,
    string FixText,
    string Sources,
    string Offenders,
    string OffendersTotal,
    string OffendersNote)
{
    /// <summary>The separator inside the Sources and Offenders cells (a CSV-quoted cell carries it safely).</summary>
    public const string Separator = " | ";

    /// <summary>
    /// THE projection (I-E1). <paramref name="e"/> null = not entitled (fail-closed): our fix text becomes the notice.
    /// <paramref name="checks"/> null = no catalogue: Sources is empty and Description/fix text come from the result.
    /// </summary>
    public static ExportFindingFields For(CheckResult r, IContentEntitlements? e, ExportCheckLookup? checks)
    {
        ArgumentNullException.ThrowIfNull(r);
        var check = checks?.Find(r.CheckId);
        return new ExportFindingFields(
            CannotSee: r.CannotSee?.ToString() ?? "",
            CannotSeeReason: r.CannotSeeReason ?? "",
            Description: !string.IsNullOrWhiteSpace(r.Description) ? r.Description! : (check?.Description ?? ""),
            FixText: FixStepsPresenter.TextOrNotice(
                !string.IsNullOrWhiteSpace(r.RecommendedAction) ? r.RecommendedAction : check?.RecommendedAction,
                r.CheckId, e),
            Sources: string.Join(Separator, SourceList(check)),
            Offenders: string.Join(Separator, OffenderLines.For(r.Offenders, r.OffendersTotal).All()),
            OffendersTotal: r.Offenders is { Count: > 0 } || r.OffendersTotal.HasValue
                ? OffenderLines.TrueTotal(r.Offenders, r.OffendersTotal).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "",
            OffendersNote: OffenderLines.UnreadableNote(r.OffendersUnreadable) ?? "");
    }

    /// <summary>Every non-blank SqlCheck.Sources entry, in catalogue order (the JSON export's Sources array).</summary>
    public static IReadOnlyList<string> SourceList(SqlCheck? check) =>
        check?.Sources is { Count: > 0 } s ? s.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() : Array.Empty<string>();

    /// <summary>RFC 4180 minimal quoting for a CSV cell: quoted iff it holds a comma, quote, CR or LF.</summary>
    public static string CsvField(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}
