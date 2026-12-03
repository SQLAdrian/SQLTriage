/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L1, STRUCTURAL (IL over the built product assembly via ProductIl, like
/// BundleActivationCensusTests.Replace_and_Clear_have_one_caller). (1) SafeReplace's callers are exactly UnlockPass
/// (Initialize's gated pass; the brief named Initialize, which now only takes the gate), TryUnlockFull and
/// TryUnlockFree; (2) TryUnlockFull calls LeaseGate.Evaluate; (3) SafeReplace reads LeaseDecision.Granted.
/// ⚠ IL is configuration-specific: this pins a set and presences, never a count.
/// </summary>
// Lane licence-leases-and-revocation (INV-L1): the IL census of SafeReplace's callers and reads.
[PinsNoProductNumber("pins no number: asserts a SET (SafeReplace's callers are exactly UnlockPass, TryUnlockFull, TryUnlockFree) "
    + "and PRESENCES (TryUnlockFull calls LeaseGate.Evaluate; SafeReplace reads LeaseDecision.Granted).")]
public sealed class FullUnlockLeaseCensusTests
{
    private readonly ITestOutputHelper _out;
    public FullUnlockLeaseCensusTests(ITestOutputHelper output) => _out = output;

    private static MethodInfo SafeReplace => typeof(LicenseService).GetMethods(ProductIl.All)
        .Single(m => m.Name == "SafeReplace");

    [Fact]
    public void SafeReplace_takes_the_lease_decision_and_has_three_callers()
    {
        Assert.Equal(new[] { typeof(VerifiedBundle), typeof(LeaseDecision) },
            SafeReplace.GetParameters().Select(p => p.ParameterType).ToArray());
        var callers = ProductIl.AllCalls().Where(c => c.Callee == SafeReplace)
            .Select(c => ProductIl.OwnerOf(c.Caller).Key).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        _out.WriteLine("SafeReplace callers: " + string.Join(", ", callers));
        var ls = typeof(LicenseService).FullName;
        Assert.Equal(new[] { $"{ls}.TryUnlockFree", $"{ls}.TryUnlockFull", $"{ls}.UnlockPass" }, callers.ToArray());
    }

    [Fact]
    public void TryUnlockFull_calls_LeaseGate_Evaluate()
    {
        var ls = typeof(LicenseService).FullName;
        var owners = ProductIl.AllCalls()
            .Where(c => ProductIl.Is(c.Callee, typeof(LeaseGate), nameof(LeaseGate.Evaluate)))
            .Select(c => ProductIl.OwnerOf(c.Caller).Key).Distinct().ToList();
        _out.WriteLine("LeaseGate.Evaluate callers: " + string.Join(", ", owners));
        Assert.Contains($"{ls}.TryUnlockFull", owners);
    }

    [Fact]
    public void SafeReplace_reads_LeaseDecision_Granted()
    {
        var granted = typeof(LeaseDecision).GetProperty(nameof(LeaseDecision.Granted))!.GetMethod!;
        Assert.Contains(ProductIl.Callees(SafeReplace), c => c == granted);
    }
}
