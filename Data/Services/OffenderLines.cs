/* In the name of God, the Merciful, the Compassionate */

// ── ONE OFFENDER FORMATTER FOR DELIVERABLES (lane report-bundles-preserve-measured-message-and-offenders, 2026-10-23) ─
//
// INVARIANT I-3. Every deliverable that shows a finding's offending objects (the findings table, the DBA Handoff
// Package, the Risk Register and the Risk Acknowledgement Sheet, HTML and PDF) builds its lines HERE, never with a loop
// of its own: each line is FindingObject.ToString() (the plain row every surface renders), prefixed "[server] " on an
// estate row, at most MaxLines lines, then "and N more" when the true total exceeds what is shown. Guard:
// ReportBundleMeasuredMessageTests (the rendered HTML) and FindingRowMapperTests (the line shape and the count).
//
// INVARIANT I-4 (lane bundle-export-deliverables, 2026-10-26, R-C1/R-C2). When the app could not read some of a finding's
// offender rows (CheckResult.OffendersUnreadable non-empty), every surface that shows the offender list says so with
// ONE fixed sentence, UnreadableNoteText, built HERE: the block's Note, rendered as its last line by All(), and kept by
// Fit() whatever the budget. No count, no reason text, no exception text reaches a client file through this formatter
// or the export projection (OffendersUnreadable mixes per-object, count-error and ex.Message lines; they go to the log,
// FindingRows). ONE EXCEPTION, pre-existing: the CLI --format json export is a superset of the result-store file, so it
// keeps the store's own OffendersUnreadable key verbatim (CliJsonEnricher never removes a non-fix key); dropping that key
// is a client JSON contract change, filed as its own queue item (fix round 1, G4). Exports carry the same
// sentence in their own OffendersNote cell (ExportFindingFields). Guards: OffenderNoteTests (the line, Fit, each of the
// five render sites) and ExportFindingFieldsCensusTests (every export writer carries OffendersNote).

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Findings;

namespace SQLTriage.Data.Services;

/// <summary>One offending object of an estate (or single-server) bundle row, with the server it was measured on.</summary>
public sealed record ReportOffender(string Server, FindingObject Object);

/// <summary>The display lines of a row's offenders: <see cref="Lines"/>, then "and <see cref="More"/> more".</summary>
public sealed class OffenderBlock
{
    public static readonly OffenderBlock Empty = new(Array.Empty<string>(), 0);

    public OffenderBlock(IReadOnlyList<string> lines, int more, string? note = null)
    {
        Lines = lines;
        More = more < 0 ? 0 : more;
        Note = string.IsNullOrEmpty(note) ? null : note;
    }

    public IReadOnlyList<string> Lines { get; }

    /// <summary>Offenders the row has and does not show (the true total minus the lines shown).</summary>
    public int More { get; }

    /// <summary>I-4: <see cref="OffenderLines.UnreadableNoteText"/> when some offender rows could not be read, else null.</summary>
    public string? Note { get; }

    public bool IsEmpty => Lines.Count == 0 && More == 0 && Note == null;

    /// <summary>Every line to render, the "and N more" line after the objects and the I-4 note last.</summary>
    public IReadOnlyList<string> All()
    {
        if (More == 0 && Note == null) return Lines;
        var all = new List<string>(Lines);
        if (More > 0) all.Add($"and {More} more");
        if (Note != null) all.Add(Note);
        return all;
    }

    /// <summary>Characters the block renders (for a PDF cell that must stay inside its existing ceiling).</summary>
    public int CharCount => All().Sum(l => l.Length);

    /// <summary>
    /// For a PDF cell: each line clamped to <paramref name="lineMax"/>, and only as many lines as fit in
    /// <paramref name="charBudget"/> characters (the "and N more" line included); a dropped line is counted into
    /// <see cref="More"/>, so the count stays true. The I-4 note is never dropped: its characters are reserved first.
    /// </summary>
    public OffenderBlock Fit(int lineMax, int charBudget)
    {
        if (IsEmpty) return this;
        var kept = new List<string>();
        int used = Note?.Length ?? 0;
        for (int i = 0; i < Lines.Count; i++)
        {
            var line = Clamp(Lines[i], lineMax);
            int moreAfter = More + (Lines.Count - i - 1);
            int moreLen = moreAfter > 0 ? $"and {moreAfter} more".Length : 0;
            if (used + line.Length + moreLen > charBudget) break;
            kept.Add(line);
            used += line.Length;
        }
        return new OffenderBlock(kept, More + (Lines.Count - kept.Count), Note);
    }

    private static string Clamp(string s, int max) =>
        max <= 1 || s.Length <= max ? s : s.Substring(0, max - 1).TrimEnd() + "…"; // voice-lint:allow the clamp ellipsis, as AssessmentPdf.Clamp
}

/// <summary>The one offender formatter for deliverables (I-3; ReportBundleMeasuredMessageTests, FindingRowMapperTests).</summary>
public static class OffenderLines
{
    /// <summary>At most this many offender lines per row; the rest is "and N more".</summary>
    public const int MaxLines = 5;

    /// <summary>I-4 (R-C2): THE sentence every surface prints when some offender rows could not be read. Client-visible;
    /// it carries no count, reason or exception text by design.</summary>
    public const string UnreadableNoteText = "Some affected objects could not be read, so this list may be incomplete.";

    /// <summary>I-4: true when the result has at least one unreadable-offender line (CheckResult.OffendersUnreadable).</summary>
    public static bool IsIncomplete(IReadOnlyList<string>? unreadable) => unreadable is { Count: > 0 };

    /// <summary>I-4: <see cref="UnreadableNoteText"/> when <paramref name="unreadable"/> has any line, else null.</summary>
    public static string? UnreadableNote(IReadOnlyList<string>? unreadable) =>
        IsIncomplete(unreadable) ? UnreadableNoteText : null;

    /// <summary>A single-server row: <paramref name="total"/> is the true count (CheckResult.OffendersTotal), which may
    /// exceed the list. <paramref name="incomplete"/> (I-4) adds the unreadable note as the last line.</summary>
    public static OffenderBlock For(IReadOnlyList<FindingObject>? offenders, int? total, bool incomplete = false)
    {
        var note = incomplete ? UnreadableNoteText : null;
        if (offenders is not { Count: > 0 }) return note == null ? OffenderBlock.Empty : new OffenderBlock(Array.Empty<string>(), 0, note);
        var lines = offenders.Take(MaxLines).Select(o => o.ToString()).ToList();
        return new OffenderBlock(lines, Math.Max(total ?? 0, offenders.Count) - lines.Count, note);
    }

    /// <summary>A bundle row: <paramref name="total"/> is the merged true count; <paramref name="prefixServer"/> (estate
    /// rows) puts "[server] " before each line. <paramref name="incomplete"/> (I-4) adds the unreadable note last.</summary>
    public static OffenderBlock For(IReadOnlyList<ReportOffender>? offenders, int total, bool prefixServer, bool incomplete = false)
    {
        var note = incomplete ? UnreadableNoteText : null;
        if (offenders is not { Count: > 0 }) return note == null ? OffenderBlock.Empty : new OffenderBlock(Array.Empty<string>(), 0, note);
        var lines = offenders.Take(MaxLines)
            .Select(o => prefixServer ? $"[{o.Server}] {o.Object}" : o.Object.ToString())
            .ToList();
        return new OffenderBlock(lines, Math.Max(total, offenders.Count) - lines.Count, note);
    }

    /// <summary>The true offender count of one result: its root total, or the list when that is larger or absent.</summary>
    public static int TrueTotal(IReadOnlyList<FindingObject>? offenders, int? total) =>
        Math.Max(total ?? 0, offenders?.Count ?? 0);
}
