/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Invariant I4 (lane server-capture-nopants-gate, R4, 2026-10-09): Snapshot Diff's capture is read-only. Capture and
/// Compare both enter <c>ServerConfigBaselineService.FetchLiveConfigAsync</c>, which used to run
/// <c>EXEC sp_configure 'show advanced options', 1; RECONFIGURE;</c> and restore it after. That toggle was deleted.
///
/// <para><b>This is a TRIPWIRE, not a proof</b> (ruled 2026-09-11): it reads the string literals (ldstr) of the method's
/// async state machine and of its kickoff, so SQL assembled from a resource or another method would pass it. No
/// connection seam exists in the service (critic C16), so no recorded-command test is possible without adding one.
/// The structural guard is <c>NoPantsGateIlCensusTests</c>, which classifies this row as Read; a write here
/// reachable from Snapshot Diff (which ships in the free edition) needs that row reclassified.</para>
/// </summary>
[PinsNoProductNumber("pins no number: asserts that no ldstr in the baseline capture path holds sp_configure or RECONFIGURE (an absence; a tripwire).")]
public class ServerConfigBaselineNoWriteTests
{
    private readonly ITestOutputHelper _out;
    public ServerConfigBaselineNoWriteTests(ITestOutputHelper output) => _out = output;

    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void FetchLiveConfigAsync_holds_no_sp_configure_or_RECONFIGURE_literal()
    {
        var kick = typeof(ServerConfigBaselineService).GetMethod("FetchLiveConfigAsync", All);
        Assert.True(kick != null, "ServerConfigBaselineService.FetchLiveConfigAsync was not found by name: update this test, never delete it.");
        var sm = kick!.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        Assert.True(sm != null, "FetchLiveConfigAsync is no longer async, so its body is not where this test looks.");

        var literals = new List<string>();
        foreach (var m in new MethodBase[] { kick }.Concat(I1ConfigStoreAnalyzer.DeclaredMethods(sm!)))
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null) continue;
            foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
                if (x.Op == OpCodes.Ldstr) literals.Add(m.Module.ResolveString(x.Token));
        }
        foreach (var l in literals) _out.WriteLine("LITERAL " + l.Replace("\r", " ").Replace("\n", " "));

        // Haystack: the test must be reading the method that runs the configuration read.
        Assert.Contains(literals, l => l.Contains("sys.configurations", StringComparison.OrdinalIgnoreCase));
        var bad = literals.Where(l => l.Contains("sp_configure", StringComparison.OrdinalIgnoreCase)
                                   || l.Contains("RECONFIGURE", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(bad.Count == 0, "The Snapshot Diff capture must not change server configuration (R4):\n" + string.Join("\n", bad));
    }
}
