/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using SQLTriage.Data.Services.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (INV-U5b-1, lane service-first-U5b, fix round 1, finding V5-01): <b>no paid config file is
/// compiled INTO the product assembly, and no explicit MSBuild item puts one back after its Remove.</b>
///
/// <para>PaidConfigsNeverShipTests proves each paid name has its csproj <c>Content Remove</c> and <c>None Remove</c>,
/// which keep the SDK's implicit globs from shipping it as a loose file. It did not see two other doors, and the
/// verifier proved both open: an <c>EmbeddedResource</c> carries the file inside SQLTriage.dll, where every
/// file-name check downstream is blind, and an explicit <c>Include</c> written AFTER the Remove adds the item again.
/// This class closes both.</para>
///
/// <para>The SET is <see cref="EditionContent.PaidConfigPaths"/>, the same embedded list PaidConfigsNeverShipTests
/// iterates. No paid name is spelled here. Wildcard semantics are PaidConfigsNeverShipTests.MsBuildCovers, so the two
/// classes cannot disagree about what a pattern covers.</para>
///
/// <para>Two checks, each closing what the other misses. (1) STRUCTURE OF THE BUILT ASSEMBLY: the manifest resource
/// names of the product assembly this run was built against, on whichever profile built it. A <c>LogicalName</c>
/// that hides the file name defeats this check. (2) STRUCTURE OF THE PROJECT: SQLTriage.csproj read as an XML item
/// tree, in document order, which catches the renamed resource and the loose file alike. Check (2) does not evaluate
/// MSBuild properties (a <c>$(...)</c> pattern covers nothing here) and does not read imported files such as
/// buildprofile.targets, so it is the guarantee only for literal patterns in SQLTriage.csproj.</para>
///
/// <para>RED CONTROLS (lane-check mutations, recorded in the fix-round evidence): V-M1 adds
/// <c>&lt;EmbeddedResource Include="Config\health-benchmark.json" /&gt;</c> to SQLTriage.csproj (community build:
/// both facts go red); V-M2 adds a <c>&lt;Content Include&gt;</c> of <c>Config\sql-licensing-pricing.json</c> after
/// its Remove (full build: the item-tree fact goes red). The specimen theory below holds the same shapes in memory,
/// so the evaluator's own logic is proved on every run.</para>
///
/// <para>Pins no number: every assertion is an emptiness or a presence. It reads manifest resource names through
/// <c>System.Reflection.Assembly</c>, not IL or PE metadata, so ProductCountGuardCensusTests does not count it among
/// the types that read the product's IL or PE metadata.</para>
/// </summary>
public sealed class PaidConfigResourceCensusTests
{
    private readonly ITestOutputHelper _out;
    public PaidConfigResourceCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>The item types an explicit Include can use to put a file into the build or its output.</summary>
    private static readonly string[] ItemTypes = { "EmbeddedResource", "Content", "None", "Compile" };

    /// <summary>The paid paths as SQLTriage.csproj spells them: <c>Config\&lt;name&gt;</c>.</summary>
    private static IReadOnlyList<string> PaidCsprojPaths()
    {
        var paths = EditionContent.PaidConfigPaths.Keys.Select(k => k.Replace('/', '\\')).ToList();
        paths.Should().NotBeEmpty("the paid config list must parse to at least one name, or every check below is vacuous");
        return paths;
    }

    // -- (1) the built product assembly ----------------------------------------------------------------

    [Fact]
    public void No_manifest_resource_of_the_product_assembly_names_a_paid_config()
    {
        var product = typeof(EditionContent).Assembly;
        var names = product.GetManifestResourceNames();
        _out.WriteLine($"{product.Location}: {names.Length} manifest resource(s)");
        foreach (var n in names.OrderBy(n => n, StringComparer.Ordinal)) _out.WriteLine("    " + n);

        // Liveness: the paid list itself is an embedded resource, so an empty or unread list is not a clean result.
        names.Should().Contain(EditionContent.ResourceName,
            "the product embeds the paid config list under that LogicalName; not finding it means the resource names were not read");

        var fileNames = PaidCsprojPaths().Select(p => p.Split('\\').Last()).ToList();
        var offenders = (from n in names
                         from f in fileNames
                         where n.Equals(f, StringComparison.OrdinalIgnoreCase)
                               || n.EndsWith("." + f, StringComparison.OrdinalIgnoreCase)
                               || n.EndsWith("/" + f, StringComparison.OrdinalIgnoreCase)
                               || n.EndsWith("\\" + f, StringComparison.OrdinalIgnoreCase)
                         select $"{n} (paid file {f})").ToList();

        offenders.Should().BeEmpty("a paid config file is read only from the bundle, so the product assembly embeds no copy "
                                   + "of it. Offenders:\n" + string.Join("\n", offenders));
    }

    // -- (2) SQLTriage.csproj as an MSBuild item tree --------------------------------------------------

    /// <summary>
    /// Every explicit Include item (<see cref="ItemTypes"/>) in <paramref name="project"/> that covers a path in
    /// <paramref name="paidPaths"/> and is not removed after it. An Include counts even when conditioned (it ships in
    /// the builds its condition selects). A Remove counts only when it is unconditional (neither it nor its ItemGroup
    /// has a Condition), comes AFTER the Include in document order, has the same item type, and sits in the same
    /// scope: both static, or both inside the same Target (target items run after static evaluation, so a static
    /// Remove cannot undo them). An <c>Exclude</c> on the Include that covers the path means the Include does not.
    /// </summary>
    internal static IReadOnlyList<string> UnremovedPaidIncludes(XDocument project, IReadOnlyList<string> paidPaths)
    {
        static IEnumerable<string> Parts(string? value) =>
            string.IsNullOrWhiteSpace(value)
                ? Enumerable.Empty<string>()
                : value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static bool Covers(IEnumerable<string> patterns, string path) =>
            patterns.Any(p => PaidConfigsNeverShipTests.MsBuildCovers(p, path));
        static XElement? TargetOf(XElement e) => e.Ancestors().FirstOrDefault(a => a.Name.LocalName == "Target");
        static bool Unconditional(XElement e) =>
            e.Attribute("Condition") is null && e.Parent!.Attribute("Condition") is null;

        var items = project.Descendants()
            .Where(e => ItemTypes.Contains(e.Name.LocalName) && e.Parent?.Name.LocalName == "ItemGroup")
            .ToList();

        var offenders = new List<string>();
        for (int i = 0; i < items.Count; i++)
        {
            var inc = items[i];
            var include = Parts(inc.Attribute("Include")?.Value).ToList();
            if (include.Count == 0) continue;
            var exclude = Parts(inc.Attribute("Exclude")?.Value).ToList();
            var type = inc.Name.LocalName;
            var scope = TargetOf(inc);

            foreach (var path in paidPaths)
            {
                if (!Covers(include, path) || Covers(exclude, path)) continue;
                bool removedAfter = items.Skip(i + 1).Any(r =>
                    r.Name.LocalName == type
                    && Unconditional(r)
                    && ReferenceEquals(TargetOf(r), scope)
                    && Covers(Parts(r.Attribute("Remove")?.Value), path));
                if (!removedAfter)
                {
                    var line = ((System.Xml.IXmlLineInfo)inc).HasLineInfo() ? $"line {((System.Xml.IXmlLineInfo)inc).LineNumber}: " : "";
                    offenders.Add($"{line}<{type} Include=\"{inc.Attribute("Include")!.Value}\"> covers {path} and no "
                                  + $"unconditional <{type} Remove> after it in the same scope removes it");
                }
            }
        }
        return offenders;
    }

    [Fact]
    public void No_csproj_include_item_puts_a_paid_config_back_after_its_remove()
    {
        var path = Path.Combine(FrkContractTests.RepoRoot(), "SQLTriage.csproj");
        var project = XDocument.Load(path, LoadOptions.SetLineInfo);

        // Liveness: the item tree must parse to explicit Include items, or an empty offender list means nothing.
        project.Descendants()
            .Where(e => ItemTypes.Contains(e.Name.LocalName) && e.Attribute("Include") is not null)
            .Should().NotBeEmpty("SQLTriage.csproj declares explicit Include items (the embedded paid config list at least)");

        var offenders = UnremovedPaidIncludes(project, PaidCsprojPaths());
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o);

        offenders.Should().BeEmpty("an explicit Include of a paid config file puts it into the assembly or the payload "
                                   + "unless a later Remove takes it out again. Offenders:\n" + string.Join("\n", offenders));
    }

    // -- the evaluator's own controls ------------------------------------------------------------------

    private const string Specimen = @"Config\specimen-paid.json";

    [Theory]
    [InlineData("<ItemGroup><EmbeddedResource Include='Config\\specimen-paid.json' /></ItemGroup>", true)]                                   // V-M1 shape
    [InlineData("<ItemGroup><EmbeddedResource Include='Config\\specimen-paid.json' LogicalName='Hidden' /></ItemGroup>", true)]             // renamed resource
    [InlineData("<ItemGroup><Content Remove='Config\\specimen-paid.json' /><Content Include='Config\\specimen-paid.json' /></ItemGroup>", true)] // V-M2 shape
    [InlineData("<ItemGroup><None Include='Config\\*.json' /></ItemGroup>", true)]                                                          // wildcard
    [InlineData("<ItemGroup><Compile Include='Config\\specimen-paid.json' /></ItemGroup><ItemGroup Condition=\"'a'=='a'\"><Compile Remove='Config\\specimen-paid.json' /></ItemGroup>", true)] // conditioned Remove
    [InlineData("<ItemGroup><Content Include='Config\\specimen-paid.json' /></ItemGroup><ItemGroup><None Remove='Config\\specimen-paid.json' /></ItemGroup>", true)]  // Remove of another type
    [InlineData("<Target Name='T'><ItemGroup><Content Include='Config\\specimen-paid.json' /></ItemGroup></Target><ItemGroup><Content Remove='Config\\specimen-paid.json' /></ItemGroup>", true)] // target item, static Remove
    [InlineData("<ItemGroup><Content Include='Config\\specimen-paid.json' /><Content Remove='Config\\specimen-paid.json' /></ItemGroup>", false)] // removed after
    [InlineData("<ItemGroup><Content Include='Config\\*.json' Exclude='Config\\specimen-paid.json' /></ItemGroup>", false)]                // excluded
    [InlineData("<ItemGroup><EmbeddedResource Include='Config\\other.json' /></ItemGroup>", false)]                                       // another file
    public void Specimen_item_trees_are_classified_correctly(string body, bool offends)
    {
        var project = XDocument.Parse("<Project>" + body + "</Project>", LoadOptions.SetLineInfo);
        var offenders = UnremovedPaidIncludes(project, new[] { Specimen });
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o);
        offenders.Any().Should().Be(offends, "the evaluator must classify this specimen: " + body);
    }
}
