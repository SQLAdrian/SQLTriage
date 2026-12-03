/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT I4, compile-time half (lane bundle-private-tier-gating M1, 2026-10-27): Engine Booster's types, page, route
/// and route constant exist in the PRODUCT assembly exactly when the build is private
/// (<c>'$(SQLTriagePrivate)' == 'true' AND '$(SQLTriageProfile)' != 'community'</c>), so they are ABSENT from community and
/// from plain full (the client build) and PRESENT in full+private. The oracle is the product's own AssemblyMetadata stamp
/// (<see cref="ProductBuildProfile"/>), never <c>BuildModules.Booster</c>, which is one of the things under test.
///
/// <para>Reflection over the LOADED product assembly (types, RouteAttribute metadata, literal fields): structural, no IL,
/// no character scan, no count. Every Booster name is a STRING here on purpose: this file compiles in every profile, and
/// <c>ProfileGatedTestSyncTests</c> refuses a community-compiled test that binds a gated symbol.</para>
///
/// <para>Runs in community and full (lane-check) and in full+private (the packet's private leg). Its full-profile run is the
/// mutation target for "remove the Booster page's Content Remove": the page body is fenced on SQLT_BOOSTER, so that build
/// still compiles, with the page's TYPE and ROUTE present, and this class goes RED. The DLL string scan of the packet
/// (ruling R-B) is the corroboration outside the test host.</para>
/// </summary>
public sealed class EngineBoosterProfileCensusTests
{
    private readonly ITestOutputHelper _out;
    public EngineBoosterProfileCensusTests(ITestOutputHelper output) => _out = output;

    private const string RouteAttributeFullName = "Microsoft.AspNetCore.Components.RouteAttribute";
    private const string BoosterNamespace = "SQLTriage.Data.Services.EngineBooster";
    private const string BoosterPageType = "SQLTriage.Pages.EngineBooster";
    private const string BoosterRoute = "/engine-booster";
    private const string BoosterRouteConst = "EngineBooster";

    private static readonly string[] BoosterTypeNames = { "EngineBoosterMap", "EngineBoosterAccess", "EngineBoosterView" };

    private static Assembly Product => ProductBuildProfile.Product;

    private static IReadOnlyList<Type> ProductTypes()
    {
        try { return Product.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null).Select(t => t!).ToList(); }
    }

    private static List<(string Route, string Type)> Routes(IEnumerable<Type> types)
    {
        var rows = new List<(string, string)>();
        foreach (var t in types)
            foreach (var a in t.GetCustomAttributesData())
                if (a.AttributeType.FullName == RouteAttributeFullName
                    && a.ConstructorArguments.Count == 1 && a.ConstructorArguments[0].Value is string r)
                    rows.Add((r, t.FullName ?? t.Name));
        return rows;
    }

    [Fact]
    public void Booster_const_follows_the_private_condition_read_off_the_product_stamp()
    {
        var expected = ProductBuildProfile.PrivateCondition;
        _out.WriteLine(ProductBuildProfile.Describe() + "; edition " + ProductBuildProfile.Edition);
        var actual = ProductBuildProfile.ConstOf("Booster");
        Assert.True(actual.HasValue, "BuildModules.Booster is missing or not a literal bool on the product assembly");
        Assert.True(actual!.Value == expected,
            $"BuildModules.Booster = {actual.Value} but the product's own stamp says the private condition is {expected} ("
            + ProductBuildProfile.Describe() + "). WHAT TO CHECK: the booster module of buildprofile.targets' PRIVATE "
            + "MODULES block, and how this build was invoked.");
    }

    [Fact]
    public void Booster_types_page_route_and_route_constant_exist_only_in_a_private_build()
    {
        var expected = ProductBuildProfile.PrivateCondition;
        var types = ProductTypes();
        var routes = Routes(types);

        // Haystack before needle: the reader must see the product's types and a route every build declares.
        Assert.True(types.Count > 100, "the product assembly yielded almost no types; nothing below would mean anything");
        Assert.Contains(routes, r => r.Route == "/settings");

        var inNamespace = types
            .Where(t => t.Namespace != null
                        && (t.Namespace == BoosterNamespace || t.Namespace.StartsWith(BoosterNamespace + ".", StringComparison.Ordinal)))
            .Select(t => t.FullName!).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var byName = types.Where(t => BoosterTypeNames.Contains(t.Name, StringComparer.Ordinal))
            .Select(t => t.FullName!).ToList();
        var page = Product.GetType(BoosterPageType, throwOnError: false);
        var routeRows = routes.Where(r => r.Route == BoosterRoute).Select(r => r.Type).ToList();
        var routeConst = typeof(RouteConstants).GetField(BoosterRouteConst, BindingFlags.Public | BindingFlags.Static);

        _out.WriteLine($"{ProductBuildProfile.Describe()}: namespace types [{string.Join(", ", inNamespace)}]; "
                       + $"by name [{string.Join(", ", byName)}]; page {(page != null)}; route by [{string.Join(", ", routeRows)}]; "
                       + $"RouteConstants.{BoosterRouteConst} {(routeConst != null)}");

        if (expected)
        {
            foreach (var n in BoosterTypeNames)
                Assert.Contains($"{BoosterNamespace}.{n}", inNamespace);
            Assert.NotNull(page);
            Assert.Equal(new[] { BoosterPageType }, routeRows);
            Assert.NotNull(routeConst);
            Assert.Equal(BoosterRoute, routeConst!.GetRawConstantValue() as string);
        }
        else
        {
            var leaked = new List<string>();
            leaked.AddRange(inNamespace.Select(n => "type " + n));
            leaked.AddRange(byName.Where(n => !inNamespace.Contains(n)).Select(n => "type " + n));
            if (page != null) leaked.Add("page type " + BoosterPageType);
            leaked.AddRange(routeRows.Select(t => "route " + BoosterRoute + " on " + t));
            if (routeConst != null) leaked.Add("RouteConstants." + BoosterRouteConst);
            Assert.True(leaked.Count == 0,
                "INVARIANT I4: this build is NOT private (" + ProductBuildProfile.Describe() + ") but the product assembly "
                + "carries Engine Booster: " + string.Join("; ", leaked) + ". WHAT TO CHECK: the booster module's Content "
                + "Remove / Compile Remove in buildprofile.targets (keyed on the negated private condition) and the "
                + "#if SQLT_BOOSTER fences in Data/RouteConstants.cs and Pages/EngineBooster.razor.");
        }
    }
}
