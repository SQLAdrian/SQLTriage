/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;

namespace SQLTriage.Tests;

/// <summary>
/// THE ONE READER of which edition the loaded PRODUCT assembly is (lane bundle-private-tier-gating, 2026-10-27). It reads the
/// two <see cref="AssemblyMetadataAttribute"/>s <c>SQLTriage.csproj</c> stamps from the build's own inputs
/// (<c>SQLTriageProfile</c>, <c>SQLTriagePrivate</c>; an unset property is stamped <c>(unset)</c>) and applies THE PRIVATE
/// CONDITION exactly as <c>buildprofile.targets</c> spells it:
/// <c>'$(SQLTriagePrivate)' == 'true' AND '$(SQLTriageProfile)' != 'community'</c>, case-insensitively, as MSBuild compares.
///
/// <para><b>Why not a BuildModules const.</b> The consts are what the profile censuses TEST. Until this lane three censuses
/// (RouteProfileCensusTests, NavigationRouteCensusTests, JsConfirmReadAsBoolCensusTests) named an edition "full+private"
/// whenever <c>BuildModules.PerfReport</c> was on, and ScriptAutoUpdateProfileCensusTests trusted
/// <c>BuildModules.ScriptUpdate</c>: so a plain full build that a <c>-p:SQLTPerfReport=true</c> leaked the module into
/// called itself private and passed. A census that takes its oracle from the leaky symbol cannot see the leak.</para>
///
/// <para><see cref="PrivateModuleConsts"/> maps each private-only DefineConstants symbol to the BuildModules const it drives;
/// <c>PrivateModuleBoundaryCensusTests</c> holds that map equal to the <c>_SQLTPrivateSymbol</c> list declared in
/// buildprofile.targets, so a fifth private module cannot be added without this oracle checking it.</para>
///
/// <para>Reflection only (custom attributes and literal fields): no IL, no PE metadata, no count, so nothing here is
/// configuration-specific (ProductCountGuardCensusTests' rule).</para>
/// </summary>
internal static class ProductBuildProfile
{
    internal const string Unset = "(unset)";

    internal static Assembly Product => typeof(BuildModules).Assembly;

    /// <summary>Private-only DefineConstants symbol -> the BuildModules const it drives.</summary>
    internal static readonly IReadOnlyDictionary<string, string> PrivateModuleConsts =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SQLT_PERFREPORT"] = "PerfReport",
            ["SQLT_SCRIPT_UPDATE"] = "ScriptUpdate",
            ["SQLT_CONSULTANT"] = "Consultant",
            ["SQLT_BOOSTER"] = "Booster",
        };

    /// <summary>The stamped value of one profile input. Throws when the stamp is missing: a census that cannot tell
    /// which edition it reads must fail, never guess.</summary>
    internal static string Metadata(string key)
    {
        var values = Product.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a => string.Equals(a.Key, key, StringComparison.Ordinal))
            .Select(a => a.Value)
            .ToList();
        if (values.Count != 1 || values[0] is null)
            throw new InvalidOperationException(
                $"The product assembly {Product.Location} carries {values.Count} AssemblyMetadata(\"{key}\") attribute(s); "
                + "exactly one is required. WHAT TO CHECK: the AssemblyMetadata items under the buildprofile.targets "
                + "import in SQLTriage.csproj, and that this SQLTriage.dll was built from that csproj (a stale bin/).");
        return values[0]!;
    }

    internal static string Profile => Metadata("SQLTriageProfile");

    internal static string PrivateInput => Metadata("SQLTriagePrivate");

    internal static bool IsCommunity => string.Equals(Profile, "community", StringComparison.OrdinalIgnoreCase);

    /// <summary>THE PRIVATE CONDITION, from the product's own stamp.</summary>
    internal static bool PrivateCondition =>
        string.Equals(PrivateInput, "true", StringComparison.OrdinalIgnoreCase) && !IsCommunity;

    /// <summary>"community", "full+private" or "full", the edition names the censuses' registers are keyed by.</summary>
    internal static string Edition => IsCommunity ? "community" : PrivateCondition ? "full+private" : "full";

    internal static string Describe() =>
        $"product stamp SQLTriageProfile='{Profile}' SQLTriagePrivate='{PrivateInput}' => private condition {PrivateCondition}";

    /// <summary>The literal value of a BuildModules bool const on the PRODUCT assembly, or null when it is missing or is
    /// not a literal bool.</summary>
    internal static bool? ConstOf(string name)
    {
        var f = typeof(BuildModules).GetField(name, BindingFlags.Public | BindingFlags.Static);
        return f is { IsLiteral: true } && f.GetRawConstantValue() is bool b ? b : null;
    }

    /// <summary>Every private module const that is missing or disagrees with <see cref="PrivateCondition"/>, as text.</summary>
    internal static IReadOnlyList<string> PrivateModuleMismatches()
    {
        var expected = PrivateCondition;
        var list = new List<string>();
        foreach (var (symbol, constName) in PrivateModuleConsts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var actual = ConstOf(constName);
            if (actual is null) list.Add($"BuildModules.{constName} ({symbol}) is missing or not a literal bool");
            else if (actual.Value != expected) list.Add($"BuildModules.{constName} ({symbol}) = {actual.Value}, expected {expected}");
        }
        return list;
    }
}
