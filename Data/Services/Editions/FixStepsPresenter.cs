/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services.Editions;

/// <summary>A fix text as a surface may show it: the text, or the notice when it is withheld.</summary>
public readonly record struct FixText(string? Text, bool Withheld, string Notice);

/// <summary>
/// Every display or export of SQLTriage fix text calls this (INV-U5a-3), so no page, report, CSV, API
/// or CLI output shows a blank, a zero or a fallback description where withheld fix text would be.
/// Third-party text (Microsoft Assessment, VA, sp_Blitz's own) is not ours and is never withheld.
/// Census: FixTextCensusTests (IL).
/// </summary>
public static class FixStepsPresenter
{
    /// <summary>Ours = a SQLTriage corpus check: every corpus id starts "SQLT-".</summary>
    public static bool IsOurs(string? checkId) => checkId?.StartsWith("SQLT-", StringComparison.Ordinal) == true;

    public static FixText For(string? text, string? checkId, IContentEntitlements? e)
    {
        // Withheld is decided by the licence state and the check's origin, never by whether text is
        // present (Adrian, 2026-09-30: hide old results too). Persisted, rehydrated and imported
        // results carry fix text from earlier runs (QuickCheckResultStore, ImportResultsService),
        // and they must not bypass the gate (INV-U5a-3).
        // A null entitlements = not entitled (fail-closed), never a throw.
        bool withheld = !Allows(checkId, e);
        return new FixText(withheld ? null : text, withheld, withheld ? EditionCopy.For(ContentKind.FixSteps) : "");
    }

    /// <summary>
    /// True when fix text for <paramref name="checkId"/> may be shown under <paramref name="e"/>: THE rule behind
    /// <see cref="For"/>, also used at the SOURCE by ObjectFixProducer, which composes per-object fixes only when this
    /// is true (lane sqltriage-fix-text-for-named-objects, I-6). A null entitlements = not entitled (fail-closed).
    /// </summary>
    public static bool Allows(string? checkId, IContentEntitlements? e) =>
        !IsOurs(checkId) || e?.Has(ContentKind.FixSteps) == true;

    /// <summary>Per-object fix content (ObjectFixes, ObjectFixUnavailable) as a surface may show it: the items, or none
    /// when withheld. The surface shows <see cref="For"/>'s notice in that case.</summary>
    public static IReadOnlyList<T> ListFor<T>(IReadOnlyList<T>? items, string? checkId, IContentEntitlements? e) =>
        items is { Count: > 0 } && Allows(checkId, e) ? items : Array.Empty<T>();

    /// <summary>For reports, CSV, API, CLI: the text, or the notice sentence when withheld, or "" when genuinely absent.</summary>
    public static string TextOrNotice(string? text, string? checkId, IContentEntitlements? e)
    {
        var f = For(text, checkId, e);
        return f.Withheld ? f.Notice : f.Text ?? "";
    }
}
