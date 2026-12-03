/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-8j (U8 C13): script auto-update code exists only in a private build. Community and plain full
/// builds carry no script-update type, method or UI; only <c>-p:SQLTriagePrivate=true</c> on a
/// non-community profile defines <c>SQLT_SCRIPT_UPDATE</c> and compiles
/// <c>Data/Services/Updates/ScriptUpdateService.cs</c>, <c>ScriptUpdateManifest.cs</c> and
/// <c>Components/Shared/ScriptUpdatePanel.razor</c> (buildprofile.targets, the script-update module).
///
/// <para><b>Reads the PRODUCT assembly, not this one</b> (U8 SA-05 / SB-23). A bare
/// <c>Type.GetType("SQLTriage.Data.Services.Updates.ScriptUpdateService")</c> called from the test assembly
/// searches only the test assembly and CoreLib, so it is null in every build and a census built on it is
/// green whatever the profile does. Every lookup here goes through <c>typeof(BuildModules).Assembly</c>, and
/// the type and method arms enumerate EVERY type in it by name, so a move to another namespace is caught.</para>
///
/// <para><b>The oracle</b> is THE PRIVATE CONDITION read off the product's own AssemblyMetadata stamp
/// (<see cref="ProductBuildProfile"/>; lane bundle-private-tier-gating, 2026-10-27), NOT the module's const. Until then it
/// was <c>BuildModules.ScriptUpdate</c> itself, cross-checked against <c>BuildModules.PerfReport</c>, and both consts leaked
/// together under a global <c>-p:</c>, so the census agreed with the leak. The const is now the thing under test:
/// <c>BuildModules.ScriptUpdate</c> must equal the private condition, and the type, method and literal arms follow the
/// condition, never the const. The names below are STRINGS on purpose: this file compiles in every profile, and
/// <c>ProfileGatedTestSyncTests</c> refuses a community-compiled test that binds a gated symbol.</para>
///
/// <para>The private leg (present) runs only when the test project is built with
/// <c>-p:SQLTriageProfile=full -p:SQLTriagePrivate=true</c>; CI and lane-check never build that, so the
/// builder and the gate run it by hand (U8 stage-3 ruling R15).</para>
/// </summary>
// Lane service-first-u8-stage3 (C13, INV-8j): reflection + user-string heap, presences and absences only.
[PinsNoProductNumber("pins no number: asserts that the script-update types, methods and literals are ABSENT from a non-private "
    + "product assembly and PRESENT in a private one (sets and booleans), keyed on the private condition read off "
    + "the product's AssemblyMetadata stamp (ProductBuildProfile, 2026-10-27; it was BuildModules.ScriptUpdate); the "
    + "user-string read is a tripwire for two literals with a positive control.")]
public sealed class ScriptAutoUpdateProfileCensusTests
{
    private static Assembly Product => typeof(BuildModules).Assembly;

    /// <summary>Every type the script-update module owns, by simple name.</summary>
    private static readonly string[] ModuleTypeNames =
    {
        "ScriptUpdateService",
        "ScriptUpdateInfo",
        "ScriptUpdateManifest",
        "ScriptUpdateManifestFile",
        "ScriptUpdatePanel",
    };

    /// <summary>Methods only the script-update module may declare, anywhere in the product.</summary>
    private static readonly string[] ModuleMethodNames =
    {
        "CheckForScriptUpdatesAsync",
        "DownloadScriptUpdatesAsync",
    };

    /// <summary>
    /// String literals only the module carries: the Contents API path and the panel's button text.
    /// ⚠ THIS ARM IS A TRIPWIRE, NOT THE GUARANTEE: it matches characters in the user-string heap, so a
    /// reworded literal walks past it. The type and method arms above are the structural guard.
    /// </summary>
    private static readonly string[] ModuleLiterals =
    {
        "/contents/scripts",
        "Check for Script Updates",
    };

    private static bool ConstOf(string name) =>
        (bool)typeof(BuildModules).GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue()!;

    /// <summary>Whether this build is private, from the product's stamp (never from the const under test).</summary>
    private static bool ScriptUpdateBuild => ProductBuildProfile.PrivateCondition;

    private static IReadOnlyList<Type> ProductTypes()
    {
        try { return Product.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null).Select(t => t!).ToList(); }
    }

    private static List<string> UserStrings()
    {
        var result = new List<string>();
        using var fs = File.OpenRead(Product.Location);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();
        var h = MetadataTokens.UserStringHandle(1);
        while (!h.IsNil)
        {
            result.Add(md.GetUserString(h));
            h = md.GetNextHandle(h);
        }
        return result;
    }

    [Fact]
    public void The_oracle_agrees_with_the_other_private_only_module_and_never_holds_in_community()
    {
        // Every private module const, this one included, equals the private condition read off the product's stamp.
        var mismatches = ProductBuildProfile.PrivateModuleMismatches();
        Assert.True(mismatches.Count == 0,
            "a private module const disagrees with the build's own profile inputs (" + ProductBuildProfile.Describe() + "): "
            + string.Join("; ", mismatches));
        Assert.True(ConstOf("ScriptUpdate") == ScriptUpdateBuild,
            "BuildModules.ScriptUpdate must equal the private condition (" + ProductBuildProfile.Describe() + ")");
        if (ConstOf("Community"))
            Assert.False(ConstOf("ScriptUpdate"), "a community build must never define SQLT_SCRIPT_UPDATE");
    }

    [Fact]
    public void Script_update_types_exist_only_in_a_private_build()
    {
        var found = ProductTypes()
            .Where(t => ModuleTypeNames.Contains(t.Name, StringComparer.Ordinal))
            .Select(t => t.FullName!)
            .ToList();

        // Direct lookups by the exact names the module uses, through the PRODUCT assembly (SA-05).
        var service = Product.GetType("SQLTriage.Data.Services.Updates.ScriptUpdateService", throwOnError: false);
        var manifest = Product.GetType("SQLTriage.Data.Services.Updates.ScriptUpdateManifest", throwOnError: false);
        var panel = Product.GetType("SQLTriage.Components.Shared.ScriptUpdatePanel", throwOnError: false);

        if (ScriptUpdateBuild)
        {
            Assert.NotNull(service);
            Assert.NotNull(manifest);
            Assert.NotNull(panel);
        }
        else
        {
            Assert.True(found.Count == 0,
                "INV-8j: this build is not private (BuildModules.ScriptUpdate is false) but the product assembly "
                + "carries script-update types: " + string.Join(", ", found)
                + ". Check the script-update module's Compile Remove / Content Remove lines in buildprofile.targets.");
            Assert.Null(service);
            Assert.Null(manifest);
            Assert.Null(panel);
        }
    }

    [Fact]
    public void Script_update_methods_are_declared_only_in_a_private_build_and_only_by_the_updater()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                 | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var declared = ProductTypes()
            .SelectMany(t => t.GetMethods(all).Select(m => (Type: t, Method: m)))
            .Where(x => ModuleMethodNames.Contains(x.Method.Name, StringComparer.Ordinal))
            .ToList();

        // AutoUpdateService gave these methods up in the move (C13.1) in every build.
        Assert.DoesNotContain(declared, x => x.Type == typeof(AutoUpdateService));

        if (ScriptUpdateBuild)
        {
            foreach (var name in ModuleMethodNames)
                Assert.Contains(declared, x => x.Method.Name == name);
            Assert.All(declared, x => Assert.True(x.Type.Name == "ScriptUpdateService", x.Type.FullName));
        }
        else
        {
            Assert.True(declared.Count == 0,
                "INV-8j: a non-private build declares script-update methods: "
                + string.Join(", ", declared.Select(x => x.Type.FullName + "." + x.Method.Name)));
        }
    }

    [Fact]
    public void Script_update_literals_are_absent_outside_a_private_build_tripwire()
    {
        var strings = UserStrings();

        // Instrument control: the reader must see a literal every build carries (the pinned release URL
        // that AutoUpdateService assigns), or an empty heap read would pass this test over nothing.
        Assert.Contains(strings, s => s.Contains("api.github.com/repos/", StringComparison.Ordinal));

        var hits = ModuleLiterals
            .Where(l => strings.Any(s => s.Contains(l, StringComparison.Ordinal)))
            .ToList();

        if (ScriptUpdateBuild)
            Assert.Empty(ModuleLiterals.Except(hits));
        else
            Assert.True(hits.Count == 0,
                "INV-8j tripwire: a non-private build carries script-update literals: " + string.Join(", ", hits));
    }
}
