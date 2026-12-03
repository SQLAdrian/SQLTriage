/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.Editions;

/// <summary>
/// The status copy for a run the gate refused (INV-U5a-12). A refused run is not a run: the Audit Assessment status
/// line and empty state, and the Full Diagnostics toasts and auto-export, show the refusal instead of a completion.
/// Census: ExecuteChecksCapGateCensusTests.Refused_run_copy_is_wired. Behaviour: RefusedRunCopyTests.
/// </summary>
public static class RefusedRunCopy
{
    public static string? StatusLine(IReadOnlyCollection<string> refusals) =>
        refusals.Count == 0 ? null : "Nothing was audited. " + string.Join(" ", refusals.Distinct(StringComparer.Ordinal));

    public static string? RefusalOf(IEnumerable<ScriptExecutionResult> results) =>
        results.Select(r => r.NotRunReason).FirstOrDefault(r => r is not null);
}
