/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INVARIANT I4 (lane consultant-tier): ONE shared gate decides the Consultant licence level.
/// STRUCTURAL: IL over the built PRODUCT assembly via <see cref="ProductIl"/> (call, callvirt, newobj,
/// ldftn operands resolved from metadata tokens, so a .razor reader compiled into BuildRenderTree is
/// seen exactly like a .cs one; PLUS ldtoken method tokens, so an expression-tree reader is seen too).
/// Not a character scan. Clauses:
/// (1) the only product readers of <c>BundleFeatures.get_ConsultantClaim</c> are
///     <c>ConsultantTierGate.Decide</c> and BundleFeatures' own compiler-generated record members
///     (Equals, GetHashCode, PrintMembers, Deconstruct, &lt;Clone&gt;$); a product call to
///     <c>BundleFeatures.Deconstruct</c> counts as a read, because it hands the claim out;
/// (2) the only product reader of <c>ManifestFeatures.get_Consultant</c> is <c>BundleAccessor.get_Features</c>,
///     and NO product member calls <c>ManifestFeatures.set_Consultant</c> (I1: only the signed wire sets it);
/// (3) the only product caller of <c>ConsultantTierGate.Decide</c> is <c>ConsultantTierGate.Evaluate</c>, so
///     no product code can feed the decision core a literal compiledIn = true (C-1);
/// (4a) the only product type implementing <see cref="IBundleAccessor"/> is <see cref="BundleAccessor"/>;
/// (4b) no product member except <c>BundleAccessor.get_Features</c> constructs a <see cref="BundleFeatures"/>
///     (newobj) or calls its <c>&lt;Clone&gt;$</c> (a <c>with</c> expression), so no product code can
///     hand the gate a features record with the claim set by hand.
/// ⚠ IL is configuration-specific (Release vs Debug, community vs full vs full+private): this pins ZERO
/// offenders and a liveness floor of at least one per clause, never a count.
/// ⚠ BLIND SPOTS, stated: reflection (GetProperty("ConsultantClaim").GetValue, or a property NAME passed as a
/// string to Expression.Property) and the JSON deserialiser's
/// reflection-based setter are invisible to IL; the deserialiser is the intended writer, and a reflection
/// reader would still have to come from a signed bundle's features to see a true.
/// </summary>
// Lane consultant-tier (2026-10-20, gate F1): the IL census of the Consultant claim readers (calls + ldtoken).
[PinsNoProductNumber("pins no number: asserts EMPTINESSES (claim readers other than ConsultantTierGate.Decide and the record's own members; "
    + "manifest-claim readers other than BundleAccessor.get_Features and any writer; Decide callers other than Evaluate; a "
    + "second IBundleAccessor; BundleFeatures built or cloned outside get_Features) and PRESENCES as liveness floors "
    + "(each named owner is seen); the sites it prints are information.")]
public sealed class ConsultantClaimReaderCensusTests
{
    private readonly ITestOutputHelper _out;
    public ConsultantClaimReaderCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly HashSet<string> RecordGenerated = new(StringComparer.Ordinal)
    {
        "Equals", "GetHashCode", "PrintMembers", "Deconstruct", "<Clone>$", "ToString",
    };

    // Calls PLUS method tokens taken by ldtoken (gate F1, lane consultant-tier): an expression tree such as
    // Expression<Func<BundleFeatures,bool>> e = f => f.ConsultantClaim, or a Blazor @bind/ValueExpression/For= lambda,
    // compiles to ldtoken <getter> + Expression.Property, never a call, so ProductIl.Callees (InlineMethod only) cannot
    // see it. Census-local on purpose: widening ProductIl.Callees would change every other census that uses it.
    // Proved by the gate's mutation g2 (an expression-tree reader), RED with this pass and GREEN without it.
    private static List<(MethodBase Caller, MethodBase Callee)> Calls() => ProductIl.AllCalls().Concat(TokenRefs()).ToList();

    private static IEnumerable<(MethodBase Caller, MethodBase Callee)> TokenRefs()
    {
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
            {
                byte[]? il = null;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
                if (il is not { Length: > 0 }) continue;
                foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                {
                    if (ins.Op.OperandType != System.Reflection.Emit.OperandType.InlineTok) continue;
                    // A type or field token does not resolve as a method: Resolve returns null and it is skipped.
                    var target = SessionSafetyAnalyzer.Resolve(m.Module, ins.Token, m);
                    if (target is not null) yield return (m, target);
                }
            }
    }

    private static string Key(MethodBase caller) => ProductIl.OwnerOf(caller).Key;

    private static string Gate(string member) => $"{typeof(ConsultantTierGate).FullName}.{member}";

    private static readonly string FeaturesGetter = $"{typeof(BundleAccessor).FullName}.get_Features";

    [Fact]
    public void Only_the_gate_reads_the_ConsultantClaim()
    {
        var readers = Calls()
            // Deconstruct hands the claim to its caller as an out value, so calling it IS a read.
            .Where(c => ProductIl.Is(c.Callee, typeof(BundleFeatures), "get_ConsultantClaim")
                        || ProductIl.Is(c.Callee, typeof(BundleFeatures), "Deconstruct"))
            .Select(c => c.Caller).Distinct().ToList();
        var keys = readers.Select(Key).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        _out.WriteLine("BundleFeatures.get_ConsultantClaim readers: " + string.Join(", ", keys));

        Assert.True(keys.Contains(Gate("Decide")), "liveness: ConsultantTierGate.Decide no longer reads the claim; the census reads nothing");
        var offenders = readers
            .Where(m => !(m.DeclaringType == typeof(BundleFeatures) && RecordGenerated.Contains(m.Name)))
            .Select(Key).Where(k => k != Gate("Decide"))
            .Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0,
            "BundleFeatures.ConsultantClaim read outside ConsultantTierGate.Decide (ask ConsultantTierGate instead): " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_the_accessor_reads_the_manifest_claim_and_nothing_writes_it()
    {
        var calls = Calls();
        var readers = calls.Where(c => ProductIl.Is(c.Callee, typeof(ManifestFeatures), "get_Consultant"))
            .Select(c => Key(c.Caller)).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        var writers = calls.Where(c => ProductIl.Is(c.Callee, typeof(ManifestFeatures), "set_Consultant"))
            .Select(c => Key(c.Caller)).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        _out.WriteLine("ManifestFeatures.get_Consultant readers: " + string.Join(", ", readers));
        _out.WriteLine("ManifestFeatures.set_Consultant writers: " + string.Join(", ", writers));

        // Liveness: the member exists under the contract wire name, and the accessor maps it.
        var prop = typeof(ManifestFeatures).GetProperty(nameof(ManifestFeatures.Consultant));
        Assert.NotNull(prop);
        Assert.Equal("consultant", prop!.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name);
        Assert.True(readers.Contains(FeaturesGetter), "liveness: BundleAccessor.get_Features no longer reads ManifestFeatures.Consultant");

        var offenders = readers.Where(k => k != FeaturesGetter).ToList();
        Assert.True(offenders.Count == 0, "ManifestFeatures.Consultant read outside BundleAccessor.get_Features: " + string.Join(", ", offenders));
        Assert.True(writers.Count == 0, "product code sets ManifestFeatures.Consultant (I1: only the signed wire may): " + string.Join(", ", writers));
    }

    [Fact]
    public void Only_Evaluate_calls_the_decision_core()
    {
        var callers = Calls()
            .Where(c => ProductIl.Is(c.Callee, typeof(ConsultantTierGate), "Decide"))
            .Select(c => Key(c.Caller)).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        _out.WriteLine("ConsultantTierGate.Decide callers: " + string.Join(", ", callers));
        Assert.True(callers.Contains(Gate("Evaluate")), "liveness: ConsultantTierGate.Evaluate no longer calls Decide");
        var offenders = callers.Where(k => k != Gate("Evaluate")).ToList();
        Assert.True(offenders.Count == 0, "ConsultantTierGate.Decide called outside ConsultantTierGate.Evaluate: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_BundleAccessor_implements_the_accessor()
    {
        var impls = ProductIl.Types(ProductIl.Product)
            .Where(t => !t.IsInterface && typeof(IBundleAccessor).IsAssignableFrom(t))
            .Select(t => t.FullName!).OrderBy(n => n, StringComparer.Ordinal).ToList();
        _out.WriteLine("IBundleAccessor implementations: " + string.Join(", ", impls));
        Assert.Contains(typeof(BundleAccessor).FullName!, impls);   // liveness
        var offenders = impls.Where(n => n != typeof(BundleAccessor).FullName).ToList();
        Assert.True(offenders.Count == 0, "a second product IBundleAccessor could invent a ConsultantClaim: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_the_accessor_builds_a_BundleFeatures()
    {
        var calls = Calls();
        var builders = calls
            .Where(c => (c.Callee is ConstructorInfo && c.Callee.DeclaringType == typeof(BundleFeatures))
                        || ProductIl.Is(c.Callee, typeof(BundleFeatures), "<Clone>$"))
            .Select(c => c.Caller).Distinct().ToList();
        var keys = builders.Select(Key).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        _out.WriteLine("BundleFeatures constructors/<Clone>$ callers: " + string.Join(", ", keys));
        Assert.True(keys.Contains(FeaturesGetter), "liveness: BundleAccessor.get_Features no longer constructs BundleFeatures");
        var offenders = builders
            // The record's own <Clone>$ calls its copy constructor: compiler-generated, allowed.
            .Where(m => !(m.DeclaringType == typeof(BundleFeatures) && m.Name == "<Clone>$"))
            .Select(Key).Where(k => k != FeaturesGetter)
            .Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0,
            "BundleFeatures constructed or cloned (with) outside BundleAccessor.get_Features: " + string.Join(", ", offenders));
    }
}
