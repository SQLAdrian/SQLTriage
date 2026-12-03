/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services.WaitAnalysis;

public sealed record WaitNoteSource(string Title, string Url);

/// <summary>
/// One curated note: what the wait means, when it is a problem, what to check next, its sources, and the corpus
/// check that relates to it. <see cref="CorpusRelation"/> is "Tested by" only when the check's SQL judges this wait
/// or the same resource directly, else "Related check" (brief C5).
/// </summary>
public sealed record WaitNote(
    string Key,
    bool IsPrefix,
    string Meaning,
    string ProblemWhen,
    string CheckNext,
    IReadOnlyList<WaitNoteSource> Sources,
    string? CorpusCheckId,
    string? CorpusRelation);

/// <summary>
/// Lookup over the generated table in WaitNotesTable.cs. An exact key wins; otherwise the LONGEST prefix key that
/// the wait type starts with. A wait with no note gets <see cref="NoNoteText"/> and its SQLskills library page.
/// Corpus check ids render as text, not links: /checks/trend/{id} shows only this install's audit history for the
/// id, and a corpus check outside the licensed bundle has none there on either profile (lane live-wait-stats R7).
/// </summary>
public static partial class WaitNotes
{
    public const string NoNoteText = "No SQLTriage note yet";

    public static WaitNote? For(string waitType)
    {
        if (string.IsNullOrEmpty(waitType)) return null;
        var exact = All.FirstOrDefault(n => !n.IsPrefix && string.Equals(n.Key, waitType, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        return All.Where(n => n.IsPrefix && waitType.StartsWith(n.Key, StringComparison.OrdinalIgnoreCase))
                  .OrderByDescending(n => n.Key.Length)
                  .FirstOrDefault();
    }

    /// <summary>The SQLskills waits library page for any wait type.</summary>
    public static string LibraryUrl(string waitType) =>
        "https://www.sqlskills.com/help/waits/" + Uri.EscapeDataString((waitType ?? "").ToLowerInvariant()) + "/";
}
