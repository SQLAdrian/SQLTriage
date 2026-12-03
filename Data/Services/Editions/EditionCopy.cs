/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SQLTriage.Data.Services.Editions;

/// <summary>
/// The community edition's copy for paid content (INV-U5a-7; the instance cap and its sentences are gone, lane
/// bundle-community-public-download A7: the free edition is unlimited). It names what
/// Full Audit adds and never asks for payment. The alert switch copy lives in AlertEngineGate.
/// Census: EditionNoticeRenderTests.Copy_passes_the_language_gate.
/// </summary>
public static class EditionCopy
{
    /// <summary>The page is docs/editions.md in the public repo; the link resolves only after the public publish.</summary>
    public const string WhatFullAuditAddsUrl = "https://sqladrian.github.io/SQLTriage/editions";
    public const string WhatFullAuditAddsText = "What Full Audit adds";

    public static string For(ContentKind kind) => kind switch
    {
        ContentKind.FixSteps => "Fix steps are part of Full Audit.",
        ContentKind.Costing => "Cost estimates are part of Full Audit.",
        ContentKind.PeerBenchmark => "Peer benchmarks are part of Full Audit.",
        ContentKind.ConsolidationModel => "Consolidation planning is part of Full Audit.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    // ── Lane bundle-licence-seats: the six licence-request / coverage lines, APPROVED VERBATIM by Adrian on 2026-10-27
    //    for word by LicenceCoverageTests.The_six_approved_lines_are_verbatim. ──

    public const string LicenceRequestButton = "Create licence request";

    public const string LicenceRequestHelp =
        "Downloads a small file with your company name, this server's domain and host name, and the SQL Server instances you tick. "
        + "Send it to SQLDBA. Your licence will cover those instances. For an availability group, tick every replica.";

    public const string LicenceRequestDownloaded = "Licence request downloaded. Send it to SQLDBA.";

    /// <summary>Line 4 (ruling 2026-10-27-2023): a paid install's probed instance that the deciding v2 lease does not list.
    /// A FLAG only: the instance is still monitored and audited (D1, INV-U5a-10).</summary>
    public const string NotCoveredByLicence = "Not covered by your licence. Add it with a new licence request.";

    public static string LicenceHostDiffers(string host) =>
        $"This licence was issued for {host}. It still works here. Tell SQLDBA if you moved SQLTriage.";

    // Line 6 ("Not monitored on the free edition ...") is deleted: the free edition works on every server (lane
    // bundle-community-public-download A7).

    /// <summary>R10 (orchestrator ruling, evidence/bundle-licence-seats-2026-10-27/orchestrator-rulings-1.md): the server
    /// selector's one line: a count, then <paramref name="approvedLine"/> (line 4 on paid) VERBATIM. The count
    /// prefix is the orchestrator's wording, not one of Adrian's six lines. Guard: ServerSelectorRenderTests.</summary>
    public static string SelectorFlagLine(int count, string approvedLine) =>
        (count == 1 ? "1 registered server: " : $"{count} registered servers: ") + approvedLine;

    /// <summary>Line 5's rule: the warning when the deciding lease names an install host that differs (case-insensitive) from this
    /// computer's name; null when there is no host or it matches. Never a refusal.</summary>
    public static string? LicenceHostWarning(string? leaseInstallHost, string machineName) =>
        string.IsNullOrWhiteSpace(leaseInstallHost)
        || string.Equals(leaseInstallHost.Trim(), (machineName ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
            ? null
            : LicenceHostDiffers(leaseInstallHost.Trim());
}
