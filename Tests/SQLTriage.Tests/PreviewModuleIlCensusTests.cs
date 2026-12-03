/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (INV-U5b-4, lane service-first-U5b): <b>a page whose service throws NotImplementedException
/// compiles only when a build opts in with <c>-p:SQLTPreview=true</c>.</b> The opt-in is the preview module in
/// buildprofile.targets (SQLTExcludePreview, symbol SQLT_NO_PREVIEW), and <see cref="BuildModules.Preview"/>
/// records it in the product.
///
/// <para><b>STRUCTURAL, read off the product IL.</b> Every method body of every type in the loaded SQLTriage
/// assembly is decoded (constructors, and the compiler-generated closures and state machines, which are types of
/// that assembly too), and every <c>newobj</c> whose resolved constructor is declared by
/// <see cref="NotImplementedException"/> is an offender. The SET is enumerated from the code, not from a list of
/// files, so a new unfinished service added anywhere outside the preview module goes red here.</para>
///
/// <para><b>PINS NO NUMBER</b>, and carries <see cref="PinsNoProductNumberAttribute"/> (read by <c>ProductCountGuardCensusTests</c>) for that reason: it
/// asserts presence and emptiness only. Counts are printed, never asserted. When <see cref="BuildModules.Preview"/>
/// is true (a dev build that passed <c>-p:SQLTPreview=true</c>) the offenders are printed and nothing is refused.</para>
/// </summary>
// Walks every product method body (on SessionSafetyAnalyzer's decoder) for a newobj of
// System.NotImplementedException (lane service-first-U5b, INV-U5b-4, FC5-01). Every assertion is a presence or an
// emptiness: BuildModules.Preview reads as a literal bool, the exception constructors seen include a known one, the
// unresolved-token list is empty and, unless Preview is true, the offender list is empty. Counts are printed, never
// asserted. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that no product method body constructs NotImplementedException unless BuildModules.Preview is true")]
public sealed class PreviewModuleIlCensusTests
{
    private readonly ITestOutputHelper _out;
    public PreviewModuleIlCensusTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void No_default_build_type_throws_NotImplemented()
    {
        var product = typeof(BuildModules).Assembly;
        var field = typeof(BuildModules).GetField("Preview", BindingFlags.Public | BindingFlags.Static);
        (field is { IsLiteral: true } && field.GetRawConstantValue() is bool).Should().BeTrue(
            "BuildModules.Preview must be a literal bool on the loaded product assembly, or this census cannot say "
            + "whether a NotImplementedException is allowed. WHAT TO CHECK: Data/BuildModules.cs.");
        var preview = (bool)field!.GetRawConstantValue()!;

        var offenders = new SortedSet<string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var exceptionTypesConstructed = new SortedSet<string>(StringComparer.Ordinal);
        var walked = new List<string>();
        foreach (var type in ProductIl.Types(product))
        {
            foreach (var method in ProductIl.Methods(type))
            {
                byte[]? il = null;
                try { il = method.GetMethodBody()?.GetILAsByteArray(); } catch { }
                if (il is not { Length: > 0 }) continue;
                walked.Add(type.FullName + "::" + method.Name);
                foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                {
                    if (ins.Op != OpCodes.Newobj) continue;
                    var ctor = SessionSafetyAnalyzer.Resolve(method.Module, ins.Token, method);
                    if (ctor is null)
                    {
                        unresolved.Add($"{type.FullName}::{method.Name} newobj token 0x{ins.Token:X8}");
                        continue;
                    }
                    var declaring = ctor.DeclaringType;
                    if (declaring is not null && typeof(Exception).IsAssignableFrom(declaring))
                        exceptionTypesConstructed.Add(declaring.FullName ?? declaring.Name);
                    if (declaring == typeof(NotImplementedException))
                        offenders.Add($"{type.FullName}::{method.Name}");
                }
            }
        }

        _out.WriteLine($"product {product.GetName().Name} at {product.Location}: Preview={preview}");
        _out.WriteLine($"method bodies walked: {walked.Count}; exception types constructed: {exceptionTypesConstructed.Count}");
        foreach (var o in offenders) _out.WriteLine("  newobj NotImplementedException in " + o);

        // Haystack and needle-detector controls first: an empty walk, or a decoder that no longer resolves newobj
        // to exception constructors, would make the emptiness below vacuous.
        walked.Should().NotBeEmpty("the census must decode product method bodies before an empty offender list means anything");
        exceptionTypesConstructed.Should().Contain("System.InvalidOperationException",
            "the product constructs InvalidOperationException in many places; if the walk cannot see one, it cannot see "
            + "a NotImplementedException either. WHAT TO CHECK: SessionSafetyAnalyzer.Decode and Resolve.");
        unresolved.Should().BeEmpty("an unresolved newobj could be a NotImplementedException this census cannot see: "
                                    + string.Join(" | ", unresolved));

        if (preview)
        {
            _out.WriteLine("Preview=true (a -p:SQLTPreview=true build): offenders are allowed and only printed.");
            return;
        }

        offenders.Should().BeEmpty(
            "no default build may carry a page whose service still throws NotImplementedException (INV-U5b-4). Move "
            + "the unit into the preview module in buildprofile.targets (SQLTExcludePreview) or finish it. Offenders: "
            + string.Join(", ", offenders));
    }
}
