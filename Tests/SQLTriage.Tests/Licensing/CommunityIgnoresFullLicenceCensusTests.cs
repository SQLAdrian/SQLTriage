/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INVARIANT (Adrian 2026-12-02, lane bundle-community-public-download A3): <b>the Community build ignores any Full
/// licence at ONE shared check</b>. STRUCTURAL, IL over the built product assembly (ProductIl, like
/// FullUnlockLeaseCensusTests): (1) SafeReplace, the one writer of the active bundle (BundleActivationCensusTests), reads
/// the build switch <c>IsCommunityBuild</c> BEFORE its first BundleAccessor.Replace or Clear; (2) RunKeyFilePickupCore
/// reads it BEFORE PickUpKeyFile, so no key file is opened, stored or removed in that build; (3) HostRole.DecideBorrow
/// reads its own switch before anything else it calls, so the Community build borrows no label from a Full host.
/// <c>BuildModules.Community</c> is a const and the compiler folds it, so the switch is read through the seam
/// properties, which return <c>seam ?? BuildModules.Community</c>. Behaviour: CommunityIgnoresFullLicenceTests.
/// ⚠ IL is configuration-specific: this pins an ORDER of presences, never a count.
/// </summary>
[PinsNoProductNumber("pins no number: asserts that a call is PRESENT and comes BEFORE another call in three named bodies.")]
public sealed class CommunityIgnoresFullLicenceCensusTests
{
    private readonly ITestOutputHelper _out;
    public CommunityIgnoresFullLicenceCensusTests(ITestOutputHelper output) => _out = output;

    private static MethodInfo Method(Type t, string name) => t.GetMethods(ProductIl.All).Single(m => m.Name == name);

    private static int FirstIndex(IReadOnlyList<MethodBase> callees, Func<MethodBase, bool> match)
    {
        for (var i = 0; i < callees.Count; i++) if (match(callees[i])) return i;
        return -1;
    }

    private void AssertReadBefore(MethodBase body, Func<MethodBase, bool> switchRead, string switchName, Func<MethodBase, bool> act, string actName)
    {
        var callees = ProductIl.Callees(body);
        _out.WriteLine($"{body.DeclaringType!.Name}.{body.Name}: " + string.Join(", ", callees.Select(c => c.Name)));
        var s = FirstIndex(callees, switchRead);
        var a = FirstIndex(callees, act);
        Assert.True(a >= 0, $"liveness: {body.DeclaringType!.Name}.{body.Name} no longer calls {actName}; the census reads nothing");
        Assert.True(s >= 0, $"{body.DeclaringType!.Name}.{body.Name} does not read {switchName}: the Community build would act on a Full licence");
        Assert.True(s < a, $"{body.DeclaringType!.Name}.{body.Name} reads {switchName} only AFTER {actName}: the check must come first");
    }

    [Fact]
    public void SafeReplace_reads_the_build_switch_before_it_writes_the_active_bundle()
    {
        var getter = typeof(LicenseService).GetProperty("IsCommunityBuild", ProductIl.All)!.GetMethod!;
        AssertReadBefore(Method(typeof(LicenseService), "SafeReplace"),
            c => c == getter, "IsCommunityBuild",
            c => ProductIl.Is(c, typeof(BundleAccessor), nameof(BundleAccessor.Replace)) || ProductIl.Is(c, typeof(BundleAccessor), nameof(BundleAccessor.Clear)),
            "BundleAccessor.Replace or Clear");
    }

    /// <summary>(4) A3 early refusal (dev gate F1): TryUnlockFull reads the build switch before the saved licence, any lease
    /// observation and any key wipe, so the Community build never reaches the lease or expiry judgement that acts on a
    /// saved Full licence before SafeReplace.</summary>
    [Fact]
    public void TryUnlockFull_reads_the_build_switch_before_it_reads_or_observes_anything()
    {
        var getter = typeof(LicenseService).GetProperty("IsCommunityBuild", ProductIl.All)!.GetMethod!;
        var body = Method(typeof(LicenseService), "TryUnlockFull");
        foreach (var act in new[] { "GetSavedLicense", "Observe", "WipeSavedKey" })
            AssertReadBefore(body, c => c == getter, "IsCommunityBuild", c => c.Name == act, act);
    }

    /// <summary>(5) dev gate F5: no product method sets HostRole.CommunityBuildForTests, the AsyncLocal seam DecideBorrow
    /// reads. STRUCTURAL: a product body that loads the seam field AND calls AsyncLocal&lt;bool?&gt;.set_Value is an offender
    /// (stricter than "loads then sets": any order).</summary>
    [Fact]
    public void No_product_member_sets_the_HostRole_build_seam()
    {
        var seam = typeof(HostRole).GetField(nameof(HostRole.CommunityBuildForTests), ProductIl.All)!;
        var loaders = new List<string>();
        var offenders = new List<string>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
        foreach (var m in ProductIl.Methods(t))
        {
            if (!ProductIl.Fields(m).Any(f => f.Field == seam)) continue;
            loaders.Add($"{t.Name}.{m.Name}");
            if (ProductIl.Callees(m).Any(c => c.Name == "set_Value" && c.DeclaringType is { IsGenericType: true } d
                    && d.GetGenericTypeDefinition() == typeof(System.Threading.AsyncLocal<>)
                    && d.GetGenericArguments()[0] == typeof(bool?)))
                offenders.Add($"{t.Name}.{m.Name}");
        }
        _out.WriteLine("HostRole.CommunityBuildForTests loaded by: " + string.Join(", ", loaders));
        Assert.Contains($"{nameof(HostRole)}.{nameof(HostRole.DecideBorrow)}", loaders);   // liveness
        Assert.True(offenders.Count == 0, "product code sets HostRole.CommunityBuildForTests: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Key_file_pickup_reads_the_build_switch_before_it_opens_anything()
    {
        var getter = typeof(LicenseService).GetProperty("IsCommunityBuild", ProductIl.All)!.GetMethod!;
        AssertReadBefore(Method(typeof(LicenseService), "RunKeyFilePickupCore"),
            c => c == getter, "IsCommunityBuild",
            c => c.DeclaringType == typeof(LicenseService) && c.Name == "PickUpKeyFile", "PickUpKeyFile");
    }

    [Fact]
    public void The_borrow_reads_the_build_switch_first()
    {
        var body = Method(typeof(HostRole), nameof(HostRole.DecideBorrow));
        var callees = ProductIl.Callees(body);
        _out.WriteLine("DecideBorrow: " + string.Join(", ", callees.Select(c => c.DeclaringType?.Name + "." + c.Name)));
        var fields = ProductIl.Fields(body).Select(f => f.Field.Name).ToList();
        Assert.Contains(nameof(HostRole.CommunityBuildForTests), fields);
        var seamRead = FirstIndex(callees, c => c.Name == "get_Value" && c.DeclaringType?.IsGenericType == true
            && c.DeclaringType.GetGenericTypeDefinition() == typeof(System.Threading.AsyncLocal<>));
        var beat = FirstIndex(callees, c => c.DeclaringType == typeof(HostRole) && c.Name == nameof(HostRole.BeatFresh));
        Assert.True(beat >= 0, "liveness: DecideBorrow no longer calls BeatFresh; the census reads nothing");
        Assert.True(seamRead >= 0 && seamRead < beat, "DecideBorrow must read its build switch before it judges the host");
    }
}
