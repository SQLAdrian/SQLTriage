/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT: <b>no app build contains a surface that edits what ships, or that flips a feature
/// gate at runtime.</b> In the compiled app assembly there is no routable component for
/// <c>/build-profile</c>, no type named <c>BuildProfileStore</c> or <c>BuildProfile</c>, and on
/// <see cref="IFeatureGate"/> / <see cref="FeatureGate"/> no soft-state member: no
/// <c>SetSoftEnabled</c>, no <c>IsSoftEnabled</c>, no <c>_soft</c> field, no <c>Changed</c> event.
/// Build-time authoring of buildprofile.json lives in the operator console (internal tooling).
///
/// <para><b>STRUCTURE, not text.</b> Every verdict reads REFLECTION over the compiled assembly
/// (RouteAttribute metadata, type names, declared members), never source characters, so a reformat
/// or a file rename cannot move it. It runs on whichever profile the suite was built for; a gate can
/// repeat the same reflection over each profile's build output.</para>
///
/// <para><b>POSITIVE CONTROLS.</b> An absence check is vacuously green over an empty or unreadable
/// assembly, so each fact first proves its instrument sees: <c>/settings</c> must be found by
/// RouteAttribute, <see cref="IFeatureGate"/> must resolve by name, and the gate's <c>IsEnabled</c> and
/// <c>IsLicensed</c> members must be found by the same lookup that finds no soft member.</para>
/// </summary>
public sealed class BuildProfileSurfaceAbsenceCensusTests
{
    private const string RouteAttributeFullName = "Microsoft.AspNetCore.Components.RouteAttribute";
    private const string BannedRoute = "/build-profile";

    private const BindingFlags Every = BindingFlags.Public | BindingFlags.NonPublic
                                     | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static Assembly Product => typeof(IFeatureGate).Assembly;

    private static IReadOnlyList<Type> ProductTypes()
    {
        Type?[] types;
        try
        {
            types = Product.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // An unloadable type is invisible to every absence verdict below, so it FAILS the census.
            throw new InvalidOperationException(
                "The product assembly did not load whole, so this census would pass over what it cannot see: "
                + string.Join("; ", ex.LoaderExceptions.Where(e => e != null).Select(e => e!.Message).Distinct().Take(5)));
        }

        var list = types.Where(t => t != null).Select(t => t!).ToList();
        Assert.True(list.Count > 1000,
            "the product assembly yielded only " + list.Count + " types; a real SQLTriage.dll carries thousands, "
            + "so this census would be measuring an empty haystack. Assembly: " + Product.Location);
        return list;
    }

    private static string Norm(string route) => route.Trim().TrimEnd('/').ToLowerInvariant();

    [Fact]
    public void No_component_routes_to_build_profile()
    {
        var rows = new List<(string Route, string Type)>();
        foreach (var type in ProductTypes())
            foreach (var attribute in type.GetCustomAttributesData())
                if (string.Equals(attribute.AttributeType.FullName, RouteAttributeFullName, StringComparison.Ordinal)
                    && attribute.ConstructorArguments.Count == 1
                    && attribute.ConstructorArguments[0].Value is string template)
                    rows.Add((template, type.FullName ?? type.Name));

        // Positive control: the instrument must see a route every build ships.
        Assert.True(rows.Any(r => Norm(r.Route) == "/settings"),
            "the RouteAttribute walk did not find /settings, so it cannot be trusted to find /build-profile either. "
            + "Routes read: " + rows.Count);

        var offenders = rows
            .Where(r => Norm(r.Route) == BannedRoute || Norm(r.Route).StartsWith(BannedRoute + "/", StringComparison.Ordinal))
            .Select(r => r.Type + " -> " + r.Route)
            .ToList();
        Assert.True(offenders.Count == 0,
            "A component in the app assembly routes to " + BannedRoute + ". No app build may carry a surface that "
            + "edits what ships; build-time authoring lives in the operator console (internal tooling). Offenders:\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void No_build_profile_authoring_type_is_compiled_in()
    {
        var types = ProductTypes();

        // Positive control: the same name lookup must resolve a type that does exist.
        Assert.NotNull(Product.GetType("SQLTriage.Data.Services.IFeatureGate", throwOnError: false));
        Assert.Contains(types, t => t.Name == "IFeatureGate");

        var banned = new[] { "BuildProfileStore", "BuildProfile" };
        var offenders = types
            .Where(t => banned.Contains(t.Name, StringComparer.Ordinal))
            .Select(t => t.FullName ?? t.Name)
            .ToList();
        Assert.True(offenders.Count == 0,
            "The app assembly carries a build-profile authoring type. No app build may edit what ships. Offenders:\n  "
            + string.Join("\n  ", offenders));
    }

    [Theory]
    [InlineData("SQLTriage.Data.Services.IFeatureGate")]
    [InlineData("SQLTriage.Data.Services.FeatureGate")]
    public void The_feature_gate_carries_no_soft_state(string typeName)
    {
        var type = Product.GetType(typeName, throwOnError: false);
        Assert.True(type != null, typeName + " no longer resolves in the app assembly, so this census has nothing to read.");

        // Positive control: the lookup that finds no soft member must find the members that do exist.
        Assert.NotEmpty(type!.GetMember("IsEnabled", Every));
        Assert.NotEmpty(type.GetMember("IsLicensed", Every));

        var offenders = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "SetSoftEnabled", "IsSoftEnabled" })
            foreach (var m in type.GetMember(name, Every))
                offenders.Add(m.MemberType + " " + m.Name);
        if (type.GetField("_soft", Every) is { } field)
            offenders.Add("Field " + field.Name);
        if (type.GetEvent("Changed", Every) is { } evt)
            offenders.Add("Event " + evt.Name);
        foreach (var m in type.GetMembers(Every).Where(m => m.Name.Contains("Soft", StringComparison.OrdinalIgnoreCase)))
            offenders.Add(m.MemberType + " " + m.Name);

        Assert.True(offenders.Count == 0,
            typeName + " carries runtime soft-toggle state. No app build may flip a feature gate at runtime; "
            + "IsEnabled is the HARD (licence) gate. Offenders:\n  " + string.Join("\n  ", offenders));
    }
}
