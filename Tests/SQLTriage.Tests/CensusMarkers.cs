/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace SQLTriage.Tests;

/// <summary>
/// THE ONE READER of census site marks (CLAUDE.md generation rule 2(a)): given an assembly and an attribute's full
/// type name, it returns every (site, attribute data) pair, where the site is the <see cref="Type"/>, method,
/// constructor or property that carries the mark. It reads STRUCTURE: reflection over custom attribute data
/// (<see cref="CustomAttributeData"/>), never source characters, so a reformat, a rename or a move cannot hide a mark.
///
/// <para>CALLERS (real class names): <see cref="ProductCountGuardCensusTests"/> (test-side
/// <see cref="PinsNoProductNumberAttribute"/> over the test assembly), <see cref="SpConfigureNameCensusTests"/>
/// (<c>SQLTriage.Data.SpConfigureSiteAttribute</c>), <see cref="AssessmentResultStatusReadCensusTests"/>
/// (<c>SQLTriage.Data.ReadsAssessmentStatusAttribute</c>) and <see cref="CensusMarkerWhyTextTests"/> (every type
/// derived from <c>SQLTriage.Data.CensusSiteMarkAttribute</c>). Pinned by <see cref="CensusMarkersTests"/>.</para>
///
/// <para>EACH CENSUS KEEPS ITS OWN KEY FUNCTION. This class never composes a census key: the SpConfigure census keeps
/// '+' for a nested type, the Assessment census turns '+' into '.', ProductCountGuard keys the outermost type. A
/// caller maps the returned site to its own key.</para>
///
/// <para>⚠ TWO CONSTRAINTS, because <see cref="ProductCountGuardReachAnalyzer"/> follows call edges transitively from
/// every caller into this class. (1) It names NO product type: the product assembly and the attribute name come in as
/// arguments. A product type token here would put ProductCountGuardCensusTests into its own population (its exclusion
/// control goes red). (2) It calls NO assertion API (no xunit Assert, no FluentAssertions): a numeric assertion here
/// would count as a pinned number for every caller, and the marked censuses would lose their exemption. Callers
/// assert; this class only reads.</para>
/// </summary>
internal static class CensusMarkers
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
                                        | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>Every (site, attribute data) pair for the attribute whose full type name is
    /// <paramref name="attributeFullName"/>, in a stable order (type full name, then member name). A site is a
    /// <see cref="Type"/> (nested types included, each as itself), a <see cref="MethodInfo"/>, a
    /// <see cref="ConstructorInfo"/> or a <see cref="PropertyInfo"/>.
    ///
    /// <para>FAILS CLOSED, not loud: a type that cannot load is skipped the way the census enumerators skip it (they use
    /// the same <see cref="ReflectionTypeLoadException.Types"/> fallback), and a site whose attributes cannot be read is
    /// named in <paramref name="unreadable"/> for the caller to print. Either way a mark that is not read leaves its
    /// site UNMARKED, which every caller reports RED; it can never turn a red green.</para></summary>
    internal static List<(MemberInfo Site, CustomAttributeData Data)> Find(
        Assembly assembly, string attributeFullName, List<string>? unreadable = null)
    {
        var found = new List<(MemberInfo Site, CustomAttributeData Data)>();
        foreach (var type in LoadableTypes(assembly).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            Collect(type, attributeFullName, found, unreadable);
            MemberInfo[] members;
            try
            {
                members = type.GetMembers(Declared);
            }
            catch (Exception ex) when (ex is TypeLoadException or System.IO.FileNotFoundException or NotSupportedException)
            {
                unreadable?.Add($"{type.FullName}: members unreadable ({ex.GetType().Name})");
                continue;
            }

            foreach (var member in members.OrderBy(m => m.Name, StringComparer.Ordinal))
            {
                if (member is MethodBase or PropertyInfo)
                    Collect(member, attributeFullName, found, unreadable);
            }
        }

        return found;
    }

    private static Type[] LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Select(t => t!).ToArray();
        }
    }

    /// <summary>The full names of every type in <paramref name="assembly"/> that derives, at any depth, from the
    /// type named <paramref name="baseFullName"/>.</summary>
    internal static List<string> DerivedTypeNames(Assembly assembly, string baseFullName)
    {
        var names = new List<string>();
        foreach (var type in LoadableTypes(assembly))
        {
            for (var b = type.BaseType; b is not null; b = b.BaseType)
            {
                if (b.FullName == baseFullName)
                {
                    names.Add(type.FullName!);
                    break;
                }
            }
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>The constructor argument at <paramref name="index"/>; enums come back as their underlying value.</summary>
    internal static object? Arg(CustomAttributeData data, int index) =>
        index < data.ConstructorArguments.Count ? data.ConstructorArguments[index].Value : null;

    /// <summary>The named argument <paramref name="name"/> (a property set in the attribute), or null when unset.</summary>
    internal static object? Named(CustomAttributeData data, string name)
    {
        foreach (var a in data.NamedArguments)
        {
            if (a.MemberName == name)
                return a.TypedValue.Value;
        }

        return null;
    }

    /// <summary>Every string constructor argument (the "why" of a marker).</summary>
    internal static IEnumerable<string> StringArgs(CustomAttributeData data) =>
        data.ConstructorArguments.Where(a => a.ArgumentType == typeof(string) && a.Value is string)
            .Select(a => (string)a.Value!);

    /// <summary>A readable name for a site, for failure text and the MARK lines.</summary>
    internal static string Describe(MemberInfo site) => site switch
    {
        Type t => t.FullName ?? t.Name,
        _ => (site.DeclaringType?.FullName ?? "?") + "." + site.Name,
    };

    private static void Collect(
        MemberInfo site, string attributeFullName, List<(MemberInfo, CustomAttributeData)> into, List<string>? unreadable)
    {
        IList<CustomAttributeData> all;
        try
        {
            all = site.GetCustomAttributesData();
        }
        catch (Exception ex) when (ex is TypeLoadException or System.IO.FileNotFoundException or NotSupportedException)
        {
            unreadable?.Add($"{Describe(site)}: attributes unreadable ({ex.GetType().Name})");
            return;
        }

        foreach (var data in all)
        {
            if (data.AttributeType.FullName == attributeFullName)
                into.Add((site, data));
        }
    }
}
