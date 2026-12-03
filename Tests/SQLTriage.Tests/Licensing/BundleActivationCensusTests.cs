/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-U4b-1, STRUCTURAL (IL over the built product assembly, both profiles; built on ProductIl, as FixTextCensusTests
/// is). Five clauses:
/// (1) every owning member whose body (lambdas, display classes and state machines mapped back to it) calls
///     BundleCrypto.DecryptManifest or FreeBundleCodec.Unpack is FreeBundleCodec.Unpack itself or ALSO calls
///     BundleEnvelope.TryOpenVerified;
/// (2) the only caller of BundleAccessor.Replace and BundleAccessor.Clear is LicenseService.SafeReplace;
/// (3) no product member calls VerifiedBundle.ForTests, LicenseService.set_SigningKeysForTests or
///     LicenseService.set_CommunityBuildForTests (lane bundle-community-public-download A3: the build decides);
/// (4) every delegate a member hands to VerifiedBundle.Open (an ldftn of a Func&lt;byte[], BundleManifest&gt;-shaped
///     method in the same body as the Open call) LOADS its byte[] parameter, so the decrypt runs on the verified bytes;
/// (5) the only product method whose body constructs a VerifiedEnvelope is the verifying overload
///     BundleEnvelope.TryOpenVerified(byte[], BundleKind, IReadOnlyList&lt;BundleSigningKey&gt;?, out, out).
/// ⚠ IL is configuration-specific: this pins ZERO offenders and a liveness floor per clause, never a count.
/// ⚠ BLIND SPOTS, stated: clause 1 is per owning MEMBER, so a member that verifies one file and decrypts another
/// passes it. Clauses 4 and 5 are what close that: VerifiedEnvelope's constructor is only INTERNAL, so the compiler
/// lets any product code build one over unsigned bytes (verifier F1, mutation V1: a hand-made envelope in
/// TryUnlockFree kept clauses 1-4 green); clause 5 makes that red. Clause 4 proves the parameter is LOADED, not that
/// it reaches the decrypt. Test code (InternalsVisibleTo) can still build one: clause 5 reads the product assembly only.
/// </summary>
// Lane licence-bundle-signing (2026-10-15): the IL census of the bundle activation path.
[PinsNoProductNumber("pins no number: asserts four EMPTINESSES (decrypt owners that never verify; Replace/Clear callers other than "
    + "LicenseService.SafeReplace; product calls to the two test seams; delegates given to VerifiedBundle.Open that never "
    + "load their byte[] parameter) and PRESENCES as liveness floors (at least one decrypt owner, SafeReplace among the "
    + "callers, at least one delegate checked); the counts it prints are information.")]
public sealed class BundleActivationCensusTests
{
    private readonly ITestOutputHelper _out;
    public BundleActivationCensusTests(ITestOutputHelper output) => _out = output;

    private static bool IsDecrypt(MethodBase c) =>
        ProductIl.Is(c, typeof(BundleCrypto), nameof(BundleCrypto.DecryptManifest)) ||
        ProductIl.Is(c, typeof(FreeBundleCodec), nameof(FreeBundleCodec.Unpack));

    private static bool IsVerify(MethodBase c) =>
        ProductIl.Is(c, typeof(BundleEnvelope), nameof(BundleEnvelope.TryOpenVerified));

    private static List<(MethodBase Caller, MethodBase Callee)> Calls() => ProductIl.AllCalls().ToList();

    [Fact]
    public void Every_decrypt_sits_in_a_member_that_verifies_first()
    {
        var calls = Calls();
        var byOwner = calls.GroupBy(c => ProductIl.OwnerOf(c.Caller).Key).ToDictionary(g => g.Key, g => g.ToList());
        var decryptOwners = byOwner.Where(kv => kv.Value.Any(c => IsDecrypt(c.Callee))).Select(kv => kv.Key).ToList();
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            // The free codec decrypts its own inner SLBN; it is reached only through VerifiedBundle.Open's delegate.
            $"{typeof(FreeBundleCodec).FullName}.{nameof(FreeBundleCodec.Unpack)}",
        };
        var offenders = decryptOwners
            .Where(o => !allowed.Contains(o) && !byOwner[o].Any(c => IsVerify(c.Callee)))
            .OrderBy(o => o, StringComparer.Ordinal).ToList();
        _out.WriteLine("decrypt owners: " + string.Join(", ", decryptOwners));
        Assert.True(decryptOwners.Count(o => !allowed.Contains(o)) >= 1, "liveness: no product decrypt found; the census reads nothing");
        Assert.True(offenders.Count == 0, "decrypt without BundleEnvelope.TryOpenVerified in: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Replace_and_Clear_have_one_caller()
    {
        var safeReplace = $"{typeof(LicenseService).FullName}.SafeReplace";
        var callers = Calls()
            .Where(c => ProductIl.Is(c.Callee, typeof(BundleAccessor), nameof(BundleAccessor.Replace)) ||
                        ProductIl.Is(c.Callee, typeof(BundleAccessor), nameof(BundleAccessor.Clear)))
            .Select(c => ProductIl.OwnerOf(c.Caller).Key).Distinct().ToList();
        _out.WriteLine("Replace/Clear callers: " + string.Join(", ", callers));
        Assert.Contains(safeReplace, callers);   // liveness
        var offenders = callers.Where(k => k != safeReplace).ToList();
        Assert.True(offenders.Count == 0, "BundleAccessor.Replace/Clear called outside SafeReplace: " + string.Join(", ", offenders));
    }

    [Fact]
    public void No_product_member_calls_a_test_seam()
    {
        var seams = Calls()
            .Where(c => ProductIl.Is(c.Callee, typeof(VerifiedBundle), "ForTests") ||
                        ProductIl.Is(c.Callee, typeof(LicenseService), "set_SigningKeysForTests") ||
                        ProductIl.Is(c.Callee, typeof(LicenseService), "set_CommunityBuildForTests"))
            .Select(c => $"{ProductIl.OwnerOf(c.Caller).Key} -> {c.Callee.Name}").Distinct().ToList();
        // Liveness: the seams exist, so this census is not reading names that went away.
        Assert.NotNull(typeof(VerifiedBundle).GetMethod("ForTests", ProductIl.All));
        Assert.NotNull(typeof(LicenseService).GetProperty("SigningKeysForTests", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(typeof(LicenseService).GetProperty("CommunityBuildForTests", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.True(seams.Count == 0, "product code calls a test seam: " + string.Join(", ", seams));
    }

    [Fact]
    public void Every_delegate_given_to_Open_reads_the_verified_bytes()
    {
        var checkedDelegates = 0;
        var offenders = new List<string>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
        foreach (var m in ProductIl.Methods(t))
        {
            var callees = ProductIl.Callees(m);
            if (!callees.Any(c => ProductIl.Is(c, typeof(VerifiedBundle), nameof(VerifiedBundle.Open)))) continue;
            foreach (var target in callees.OfType<MethodInfo>().Where(IsDecryptShaped).Distinct())
            {
                checkedDelegates++;
                if (!LoadsArgument(target, target.IsStatic ? 0 : 1))
                    offenders.Add($"{ProductIl.OwnerOf(m).Key}: {target.DeclaringType?.Name}.{target.Name}");
            }
        }
        _out.WriteLine($"delegates checked: {checkedDelegates}");
        Assert.True(checkedDelegates >= 1, "liveness: no delegate given to VerifiedBundle.Open was found");
        Assert.True(offenders.Count == 0, "a delegate given to VerifiedBundle.Open never reads its bytes: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_TryOpenVerified_constructs_a_VerifiedEnvelope()
    {
        // The verifying overload: the one that calls Check before it builds the envelope (the 5-parameter one).
        var verifying = typeof(BundleEnvelope).GetMethods(ProductIl.All)
            .Single(m => m.Name == nameof(BundleEnvelope.TryOpenVerified) && m.GetParameters().Length == 5);
        var callers = Calls()
            .Where(c => c.Callee is ConstructorInfo && c.Callee.DeclaringType == typeof(VerifiedEnvelope))
            .Select(c => c.Caller).Distinct().ToList();
        _out.WriteLine("VerifiedEnvelope..ctor callers: " + string.Join(", ", callers.Select(Describe)));
        Assert.True(callers.Contains(verifying), "liveness: BundleEnvelope.TryOpenVerified no longer constructs a VerifiedEnvelope; the census reads nothing");
        var offenders = callers.Where(c => !c.Equals(verifying)).Select(Describe).OrderBy(s => s, StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0, "VerifiedEnvelope constructed outside the verifying TryOpenVerified: " + string.Join(", ", offenders));
    }

    private static string Describe(MethodBase m) =>
        $"{ProductIl.OwnerOf(m).Key}[{m.DeclaringType?.Name}.{m.Name}({m.GetParameters().Length})]";

    private static bool IsDecryptShaped(MethodInfo mi)
    {
        if (mi.ReturnType != typeof(BundleManifest)) return false;
        var ps = mi.GetParameters();
        return ps.Length == 1 && ps[0].ParameterType == typeof(byte[]);
    }

    /// <summary>True when the body loads argument <paramref name="index"/> (ldarg.N, ldarg.s, ldarg, ldarga.s, ldarga).</summary>
    private static bool LoadsArgument(MethodBase m, int index)
    {
        byte[]? il = null;
        try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
        if (il is not { Length: > 0 }) return false;
        foreach (var ins in SessionSafetyAnalyzer.Decode(il))
        {
            var op = ins.Op;
            if (op == OpCodes.Ldarg_0 && index == 0) return true;
            if (op == OpCodes.Ldarg_1 && index == 1) return true;
            if (op == OpCodes.Ldarg_2 && index == 2) return true;
            if (op == OpCodes.Ldarg_3 && index == 3) return true;
            if ((op == OpCodes.Ldarg_S || op == OpCodes.Ldarg || op == OpCodes.Ldarga_S || op == OpCodes.Ldarga)
                && ins.Operand == index) return true;
        }
        return false;
    }
}
