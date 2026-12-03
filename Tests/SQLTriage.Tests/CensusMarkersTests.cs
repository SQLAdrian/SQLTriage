/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Reflection;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Pins <see cref="CensusMarkers"/>, the one reader of census site marks, on specimen marks in this (test) assembly:
/// every site shape a census marks (class, nested class, method, constructor, type initializer via a static
/// constructor, property) is returned as itself, with its constructor and named arguments readable, and a type's
/// derived marker family is found by base type. Reads no product assembly.
/// </summary>
public sealed class CensusMarkersTests
{
    private static readonly string SpecimenName = typeof(CensusMarkersSpecimenAttribute).FullName!;

    [Fact]
    public void Every_marked_site_shape_is_returned_as_itself()
    {
        var unreadable = new System.Collections.Generic.List<string>();
        var marks = CensusMarkers.Find(typeof(CensusMarkersTests).Assembly, SpecimenName, unreadable);
        Assert.Empty(unreadable);

        var outer = typeof(MarkedSpecimen);
        var nested = typeof(MarkedSpecimen.NestedSpecimen);
        Assert.Contains(marks, m => m.Site == outer && (string?)CensusMarkers.Arg(m.Data, 0) == "class");
        Assert.Contains(marks, m => m.Site == nested && (string?)CensusMarkers.Arg(m.Data, 0) == "nested class");
        Assert.Contains(marks, m => m.Site is MethodInfo mi && mi.DeclaringType == outer && mi.Name == nameof(MarkedSpecimen.Method));
        Assert.Contains(marks, m => m.Site is ConstructorInfo ci && ci.DeclaringType == outer && !ci.IsStatic);
        Assert.Contains(marks, m => m.Site is ConstructorInfo ci && ci.DeclaringType == outer && ci.IsStatic);
        Assert.Contains(marks, m => m.Site is PropertyInfo pi && pi.DeclaringType == outer && pi.Name == nameof(MarkedSpecimen.Property));

        // Named arguments: an enum comes back as its underlying value; an unset one is null.
        var withTarget = marks.Single(m => m.Site == outer);
        Assert.True(Equals(CensusMarkers.Named(withTarget.Data, nameof(CensusMarkersSpecimenAttribute.Target)), (int)AttributeTargets.Method));
        var method = marks.Single(m => m.Site is MethodInfo);
        Assert.Null(CensusMarkers.Named(method.Data, nameof(CensusMarkersSpecimenAttribute.Target)));
        Assert.Contains("method", CensusMarkers.StringArgs(method.Data));

        // Nothing unmarked is returned.
        Assert.DoesNotContain(marks, m => m.Site is MethodInfo mi && mi.Name == nameof(MarkedSpecimen.Unmarked));
    }

    [Fact]
    public void A_marker_family_is_found_by_its_base_type()
    {
        var names = CensusMarkers.DerivedTypeNames(typeof(CensusMarkersTests).Assembly, typeof(CensusMarkersSpecimenBaseAttribute).FullName!);
        Assert.Contains(SpecimenName, names);
        Assert.DoesNotContain(typeof(CensusMarkersSpecimenBaseAttribute).FullName!, names);
    }

    [CensusMarkersSpecimen("class", Target = AttributeTargets.Method)]
    private sealed class MarkedSpecimen
    {
        [CensusMarkersSpecimen("type initializer")]
        static MarkedSpecimen() { }

        [CensusMarkersSpecimen("constructor")]
        public MarkedSpecimen() { }

        [CensusMarkersSpecimen("property")]
        public static string Property => "x";

        [CensusMarkersSpecimen("method")]
        public static void Method() { }

        public static void Unmarked() { }

        [CensusMarkersSpecimen("nested class")]
        public sealed class NestedSpecimen { }
    }
}

/// <summary>Specimen marker family base for <see cref="CensusMarkersTests"/>.</summary>
internal abstract class CensusMarkersSpecimenBaseAttribute : Attribute
{
}

/// <summary>Specimen marker for <see cref="CensusMarkersTests"/>.</summary>
[AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
internal sealed class CensusMarkersSpecimenAttribute : CensusMarkersSpecimenBaseAttribute
{
    public CensusMarkersSpecimenAttribute(string why) => Why = why;

    public string Why { get; }

    public AttributeTargets Target { get; set; }
}
