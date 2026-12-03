/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT: <b>every route a component can navigate to is declared by a page in the SAME
/// build.</b> An <c>href</c>, a <c>NavLink</c>, a <c>NavigateTo</c>, the MainLayout shortcut map, a
/// command-palette entry and every <c>RouteConstants</c> value they use. Deleting a page therefore
/// reddens every pointer to it, in the build that lost it.
///
/// <para><b>WHY.</b> The guard this replaces (<c>StaleMarkupReferenceTests</c>' quickcheck fact) scanned
/// source characters for ONE literal, <c>"/quickcheck"</c>, while its header claimed the set. It could
/// not see a route reached through a <c>RouteConstants</c> field, so four affordances pointed at
/// <c>/dashboard-editor</c> for three months after its page was deleted (2026-06-13), and a CIO
/// dashboard button pointed at <c>/governance-report</c>, which no page ever declared. Lane
/// sweep2-wp2c removed the first and repointed the second.</para>
///
/// <para><b>HOW.</b> <see cref="NavigationRouteAnalyzer"/> reads the compiled product assembly: every
/// string in every Razor component's IL, the <c>href</c> values inside its markup strings, and the
/// value after each <c>href</c> attribute name. The DECLARED set is the <c>RouteAttribute</c> metadata
/// on the same assembly, so each profile is checked against its own pages. The analyser's
/// declaration lists what it reads, what it sets aside by name, and what it cannot see (routes built
/// at run time, routes read from <c>dashboard-config.json</c>, JavaScript, services).</para>
///
/// <para><b>THE REGISTER.</b> Links the build renders to a page it does not declare, known and
/// deliberately left for a later lane, each keyed by (profile, component, target) with its reason. It
/// is a ratchet with two directions: a new dead link fails, and so does a registered one that has
/// been fixed, so the register can only shrink by an edit that says so.</para>
///
/// <para><b>Pins no number.</b> Every assertion is a set, a presence or an emptiness, measured in any
/// build configuration, which is why this class carries the <c>ProductCountGuardCensusTests</c> exemption mark.
/// It is NOT under <c>Gated\</c>, so it runs in the community build, which is what CI builds.</para>
/// </summary>
// Walks the product's Razor components' IL (on SessionSafetyAnalyzer's decoder) for every route
// they link, navigate or map a shortcut to, and checks each against the RouteAttribute set of
// the same build (lane sweep2-wp2c). Every assertion is a set, a presence or an emptiness: the
// declared set and the references are non-empty, known-live links are present, the
// unregistered-offender list and the fixed-but-registered list are empty, and each specimen is
// or is not flagged. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts the declared routes and the references found are non-empty, that "
    + "known-live links are present, that the offender lists are empty against a keyed register, "
    + "plus specimen presence checks. Counts are printed, never asserted. Nothing frozen, nothing to invalidate.")]
public sealed class NavigationRouteCensusTests
{
    private readonly ITestOutputHelper _out;

    public NavigationRouteCensusTests(ITestOutputHelper output) => _out = output;

    private const string RouteAttributeFullName = "Microsoft.AspNetCore.Components.RouteAttribute";

    private static Assembly Product => typeof(RouteConstants).Assembly;

    /// <summary>
    /// Rendered links to a route the build does not declare, keyed "profile|component|target", each
    /// with the reason it is here rather than fixed. See the class summary for why both directions fail.
    /// </summary>
    private static readonly Dictionary<string, string> Register = new(StringComparer.Ordinal)
    {
        // EMPTY, and that emptiness is the claim. Lane sweep2-wp2e (2026-09-23) gated the last 18
        // entries, every link the community build rendered to a page it does not compile, behind
        // BuildModules.Operations or BuildModules.LiveMonitoring in Guide, MainLayout, DynamicPanel,
        // FullAudit and CioDashboard. A const-false branch emits no IL, so those route literals no
        // longer reach the assembly this census walks.
        // The ratchet runs in BOTH directions: a new dead link fails the unregistered assertion
        // below, and an entry that no longer matches a dead link fails fixedButRegistered. So an
        // entry added here must be deleted by the lane that fixes it, in the same change.
        // Keys are "profile|component|target". All 18 removed keys began "community|", and
        // fixedButRegistered filters on edition + "|", so the COMMUNITY run is the only one that
        // can prove this register empty; a full-profile run cannot make the statement at all.
    };

    /// <summary>
    /// Product methods OUTSIDE the walked set that call <c>NavigationManager.NavigateTo</c>, each with where its
    /// routes come from. The census fails on a caller missing from here and on an entry that no longer calls it,
    /// so a new service that navigates cannot slip past the haystack's boundary unseen.
    /// </summary>
    private static readonly Dictionary<string, string> NavigatorsOutsideComponents = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.WelcomeTourService.GoToStop"] =
            "navigates to MarqueeRoutes.Default[i].Route; MarqueeRoutes is in the walked set, so every tour stop is checked",
    };

    // ── Fact 1: rendered links ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_link_button_and_shortcut_in_a_component_points_at_a_route_this_build_declares()
    {
        var edition = Edition();
        var declared = DeclaredHere();
        var components = NavigationRouteAnalyzer.ComponentTypes(Product);
        var walked = components.Concat(RouteHolders()).ToList();
        var report = NavigationRouteAnalyzer.Walk(walked);

        _out.WriteLine($"PRODUCT: {Product.Location}");
        _out.WriteLine($"EDITION: {edition}  CONFIGURATION: {ProductAssemblyBuildConfiguration.Describe(Product)}");
        _out.WriteLine($"DECLARED here: {declared.Count} template(s)");
        _out.WriteLine($"WALK: component types (with nested)={report.TypesWalked} methods with IL={report.MethodsWithIl} "
                     + $"strings read={report.StringsRead} references={report.References.Count} set aside={report.SetAsides.Count}");
        foreach (var r in report.References.OrderBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => r.Target, StringComparer.Ordinal))
            _out.WriteLine("    REF " + (IsDeclared(declared, r) ? "declared " : "UNDECLARED ") + r);
        foreach (var s in report.SetAsides.OrderBy(s => s.Rule, StringComparer.Ordinal))
            _out.WriteLine("    SET-ASIDE " + s);
        var walkedSet = new HashSet<Type>(walked);
        var outsideCallers = NavigationRouteAnalyzer.NavigateToCallers(SessionSafetyAnalyzer.TypesOf(Product).Where(t => !walkedSet.Contains(t)));
        foreach (var caller in outsideCallers)
            _out.WriteLine("    NOT WALKED (calls NavigateTo outside the walked set): " + caller);

        // The haystack, asserted before the needle.
        declared.Should().NotBeEmpty("the product assembly declared no routes, so every link would be undeclared "
            + "and every verdict below meaningless. WHAT TO CHECK: that " + RouteAttributeFullName + " is still the "
            + "attribute @page compiles to and that the product assembly loaded.");
        declared.Where(NavigationRouteAnalyzer.HasUnmodelledSegment).Should().BeEmpty(
            "these declared templates carry a route constraint or an optional parameter, which "
            + "NavigationRouteAnalyzer.Serves does not model, so a link could be matched to them loosely. "
            + "WHAT TO CHECK: teach Serves the constraint before trusting a verdict about these routes.");
        components.Should().NotBeEmpty("no component types were found in the product assembly. WHAT TO CHECK: "
            + "that Microsoft.AspNetCore.Components.IComponent resolves to the same type the product compiled against.");
        report.Unreadable.Should().BeEmpty("these method bodies or strings could not be read, and anything in them is "
            + "invisible to this census. WHAT TO CHECK: the named members and the assembly they load from.");
        report.References.Should().NotBeEmpty("the walk found no navigation target in any component, so no dead "
            + "link could be found either. WHAT TO CHECK: SessionSafetyAnalyzer.Decode and the shape rules in "
            + "NavigationRouteAnalyzer.Classify against this build.");
        report.References.Should().Contain(r => r.Type == "SQLTriage.Components.Layout.MainLayout" && r.Target == "/settings",
            "known-live control: MainLayout's two header Settings buttons navigate to /settings in every build (a lambda "
            + "in the markup, attributed to the outermost type). Until lane ui-kill-and-shortcuts removed it this control "
            + "read the Ctrl+6 entry of the layout's shortcut map. WHAT TO CHECK: whether the header buttons moved out of "
            + "MainLayout, or the walk stopped reading string literals inside markup lambdas.");
        report.References.Should().Contain(r => r.Type == "SQLTriage.Pages.CioDashboard" && r.Via == "markup-href" && r.Target == "/governance",
            "known-live control: the CIO dashboard's static 'Full breakdown' link to /governance compiles into a markup "
            + "string in every build. WHAT TO CHECK: whether the walk still reads href values inside AddMarkupContent strings.");
        report.References.Should().Contain(r => r.Type == "SQLTriage.Data.Services.MarqueeRoutes" && r.Target == "/cio",
            "known-live control: the welcome tour's first stop is /cio in every build. WHAT TO CHECK: whether "
            + "MarqueeRoutes still holds the tour's routes, and what WelcomeTourService navigates to now.");

        outsideCallers.Where(c => !NavigatorsOutsideComponents.ContainsKey(c)).Should().BeEmpty(
            "these product methods call NavigationManager.NavigateTo from outside the types this census walks, so the "
            + "routes they navigate to are invisible to it. WHAT TO CHECK, for each: where its route strings are "
            + "declared, and whether the type holding them belongs in RouteHolders().");
        NavigatorsOutsideComponents.Keys.Where(k => !outsideCallers.Contains(k)).Should().BeEmpty(
            "these entries no longer call NavigateTo from outside the walked set. WHAT TO CHECK: whether the method "
            + "was renamed, moved into a component, or stopped navigating; an entry that matches nothing is not coverage.");

        var offenders = report.References
            .Where(r => !IsDeclared(declared, r))
            .Select(r => Key(edition, r.Type, r.Target))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o + (Register.ContainsKey(o) ? "  (registered)" : ""));

        var unregistered = offenders.Where(o => !Register.ContainsKey(o)).ToList();
        var fixedButRegistered = Register.Keys
            .Where(k => k.StartsWith(edition + "|", StringComparison.Ordinal) && !offenders.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();

        // Both directions are reported together, so a run that adds one dead link and fixes another names both.
        using var both = new AssertionScope();
        unregistered.Should().BeEmpty(
            "these components link, navigate or map a shortcut to a route that no page in the " + edition + " build "
            + "declares, so the click lands on the not-found page: " + string.Join("; ", unregistered) + ". Each is "
            + "profile|component|target; the lines marked UNDECLARED in the test output say which method and how it "
            + "was read. WHAT TO CHECK, for each: whether the target page was deleted, renamed or moved to a module "
            + "this build does not compile (BuildModules), and which page the label beside the link describes. A "
            + "register entry is a decision to ship the dead link for now, not a fix.");
        fixedButRegistered.Should().BeEmpty(
            "these register entries no longer match a dead link in the " + edition + " build: "
            + string.Join("; ", fixedButRegistered) + ". Either the link was fixed or removed, or it moved to another "
            + "component or target. WHAT TO CHECK: which of those happened, in the test output's REF lines; an entry "
            + "that matches nothing is not coverage.");
    }

    // ── Fact 2: RouteConstants ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// A C# <c>const</c> compiles to an <c>ldstr</c> at every use, so a dead constant and a dead literal
    /// are the same thing in a component's IL and Fact 1 already sees both. This arm reads the constants
    /// themselves: each must name a route SOME build declares, which is the approved route table
    /// <c>RouteProfileCensusTests</c> holds (and checks against every build) plus this build's own
    /// routes. It is what catches a constant nothing uses yet.
    /// </summary>
    [Fact]
    public void Every_RouteConstants_route_is_declared_by_some_build()
    {
        var somewhere = new HashSet<string>(ApprovedRouteTemplates(), StringComparer.Ordinal);
        somewhere.Should().NotBeEmpty("RouteProfileCensusTests.ApprovedRouteTable read as empty. WHAT TO CHECK: "
            + "that the field still exists under that name and holds (Route, Group, File) tuples.");
        somewhere.UnionWith(DeclaredHere());

        var targets = new List<(string Name, string Value)>();
        foreach (var f in typeof(RouteConstants).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (f.IsLiteral && f.FieldType == typeof(string) && f.GetRawConstantValue() is string v)
                targets.Add(("RouteConstants." + f.Name, v));
        var helpers = NavigationRouteAnalyzer.Walk(new[] { typeof(RouteConstants) });
        foreach (var r in helpers.References) targets.Add(("RouteConstants." + r.Method + "()", r.Raw));

        foreach (var (name, value) in targets) _out.WriteLine($"    {name} = \"{value}\"");

        targets.Should().Contain(t => t.Name == "RouteConstants." + nameof(RouteConstants.Settings),
            "known control: the Settings constant must be read before an empty offender list means anything. "
            + "WHAT TO CHECK: the reflection over RouteConstants' literal fields.");
        targets.Should().Contain(t => t.Name == "RouteConstants.Dashboard()",
            "known control: RouteConstants.Dashboard(id) builds a route from the prefix /dashboard/. WHAT TO "
            + "CHECK: whether the helper was removed or the walk stopped reading RouteConstants' method bodies.");

        var dead = new List<string>();
        foreach (var (name, value) in targets)
        {
            if (!NavigationRouteAnalyzer.Classify(value, out var path, out var prefix, out var rule))
            {
                dead.Add($"{name} = \"{value}\" is not a route this census can read ({rule ?? "not path-shaped"})");
                continue;
            }
            if (!somewhere.Any(t => NavigationRouteAnalyzer.Serves(t, path!, prefix)))
                dead.Add($"{name} = \"{value}\"");
        }

        dead.Should().BeEmpty(
            "these RouteConstants values name a route that no page declares in ANY build (the approved route table "
            + "plus this build's own pages): " + string.Join("; ", dead) + ". A constant for a route nobody serves "
            + "is a dead link waiting for its first caller. WHAT TO CHECK: whether the page was deleted or renamed, "
            + "and every component that uses the constant.");
    }

    // ── Specimen controls ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Specimens_the_census_must_flag_are_flagged()
    {
        var declared = DeclaredHere();
        var report = NavigationRouteAnalyzer.Walk(SpecimenTypes());
        foreach (var r in report.References) _out.WriteLine("SPECIMEN " + (IsDeclared(declared, r) ? "declared " : "UNDECLARED ") + r);

        foreach (var (type, target) in new[]
        {
            (typeof(Specimens.DeadLiteral), "/quickcheck"),                 // the old guard's one literal
            (typeof(Specimens.DeadConstant), "/specimen-dead-constant"),    // a const compiles to ldstr
            (typeof(Specimens.Markup), "/specimen-dead-markup"),            // static <a href> in a markup string
            (typeof(Specimens.Markup), "/specimen-dead-relative-attr"),     // a relative href attribute value
            (typeof(Specimens.Prefixes), "/specimen-dead-prefix/"),         // an interpolation prefix no template continues
            (typeof(Specimens.Prefixes), "/specimen-dead-relative-nav"),    // a relative NavigateTo argument
        })
            report.References.Should().Contain(r => r.Type == type.FullName && r.Target == target && !IsDeclared(declared, r),
                $"specimen {type.Name} links to {target}, which no page declares, and the census must flag it. WHAT TO "
                + "CHECK: the reading rule for that shape in NavigationRouteAnalyzer.WalkMethod.");
    }

    [Fact]
    public void Specimens_the_census_must_pass_are_seen_and_passed_and_its_blind_spot_is_measured()
    {
        var declared = DeclaredHere();
        var report = NavigationRouteAnalyzer.Walk(SpecimenTypes());
        foreach (var r in report.References) _out.WriteLine("SPECIMEN " + (IsDeclared(declared, r) ? "declared " : "UNDECLARED ") + r);
        foreach (var s in report.SetAsides) _out.WriteLine("SPECIMEN " + s);

        foreach (var (type, target) in new[]
        {
            (typeof(Specimens.Live), "/settings"),
            (typeof(Specimens.Live), "/governance"),                        // a query string is not part of the path
            (typeof(Specimens.Markup), "/governance"),
            (typeof(Specimens.Prefixes), "/checks/trend/"),                 // continued by {CheckId}
        })
            report.References.Should().Contain(r => r.Type == type.FullName && r.Target == target && IsDeclared(declared, r),
                $"specimen {type.Name} links to {target}, which a Core page declares; the census must SEE it and pass "
                + "it. WHAT TO CHECK: the reading rule and NavigationRouteAnalyzer.Serves.");

        foreach (var (raw, rule) in new[]
        {
            ("/s", "NotNavigation"),
            ("/css/specimen.css", "FileExtension"),
            ("/api/specimen", "ServedOutsideTheRouter"),
            ("/_server/specimen", "ServedOutsideTheRouter"),
            ("/auth/specimen", "ServedOutsideTheRouter"),
        })
            report.SetAsides.Should().Contain(s => s.Type == typeof(Specimens.Exclusions).FullName && s.Raw == raw && s.Rule.StartsWith(rule, StringComparison.Ordinal),
                $"specimen Exclusions carries \"{raw}\", which the {rule} rule must set aside BY NAME rather than "
                + "report or drop silently. WHAT TO CHECK: NavigationRouteAnalyzer.Classify.");
        report.References.Should().NotContain(r => r.Type == typeof(Specimens.Exclusions).FullName,
            "specimen Exclusions holds only strings an exclusion rule sets aside. WHAT TO CHECK: the rule that let one through.");

        // THE BLIND SPOT, measured rather than recited: a route joined at run time from pieces none of
        // which is a route. If this ever goes red, the analyser learned to see it: update the list at
        // NavigationRouteAnalyzer's declaration.
        report.References.Should().NotContain(r => r.Type == typeof(Specimens.Blind).FullName && r.Raw.Contains("specimen-blind"),
            "specimen Blind builds its route with string.Join at run time, a shape the analyser's declaration says it "
            + "cannot see. WHAT TO CHECK: whether the analyser now reads that shape, and if so the blind-spot list.");
        report.References.Should().Contain(r => r.Type == typeof(Specimens.Blind).FullName && r.Raw == "/",
            "specimen Blind's only visible piece is the separator /, which reads as the root route. WHAT TO CHECK: the walk "
            + "saw the Blind specimen at all.");
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Non-component types whose strings are routes handed to NavigateTo by a caller in
    /// <see cref="NavigatorsOutsideComponents"/>, plus their nested types.</summary>
    private static IEnumerable<Type> RouteHolders()
    {
        var root = typeof(SQLTriage.Data.Services.MarqueeRoutes);
        return new[] { root }.Concat(root.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
    }

    private static string Key(string edition, string type, string target) => edition + "|" + type + "|" + target;

    private static bool IsDeclared(IReadOnlyCollection<string> templates, NavigationRouteAnalyzer.Reference r) =>
        templates.Any(t => NavigationRouteAnalyzer.Serves(t, r.Path, r.IsPrefix));

    /// <summary>The route templates in the loaded product assembly's RouteAttribute metadata.</summary>
    private static IReadOnlyCollection<string> DeclaredHere()
    {
        var templates = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in SessionSafetyAnalyzer.TypesOf(Product))
        {
            IList<CustomAttributeData> data;
            try { data = t.GetCustomAttributesData(); } catch { continue; }
            foreach (var a in data)
                if (a.AttributeType.FullName == RouteAttributeFullName && a.ConstructorArguments.Count == 1
                    && a.ConstructorArguments[0].Value is string template)
                    templates.Add(template);
        }
        return templates;
    }

    /// <summary>
    /// Every route any build declares, from the approved table <c>RouteProfileCensusTests</c> owns and
    /// verifies against each build. Read by reflection rather than copied, so there is one table.
    /// </summary>
    private static IEnumerable<string> ApprovedRouteTemplates()
    {
        var field = typeof(RouteProfileCensusTests).GetField("ApprovedRouteTable", BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("RouteProfileCensusTests.ApprovedRouteTable is the one list of every route any build "
            + "declares. WHAT TO CHECK: whether it was renamed, and point this census at its new name.");
        var rows = field!.GetValue(null) as Array;
        rows.Should().NotBeNull("RouteProfileCensusTests.ApprovedRouteTable is not an array.");
        foreach (var row in rows!)
            if (row?.GetType().GetField("Item1")?.GetValue(row) is string route) yield return route;
    }

    // The edition comes from the product's own AssemblyMetadata stamp (ProductBuildProfile), not from a module const
    // (lane bundle-private-tier-gating, 2026-10-27): "PerfReport is on" used to mean "full+private", which a plain full
    // build given -p:SQLTPerfReport=true also satisfied.
    private static string Edition() => ProductBuildProfile.Edition;

    private static IEnumerable<Type> SpecimenTypes()
    {
        var all = new List<Type>();
        void Add(Type t)
        {
            all.Add(t);
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) Add(n);
        }
        Add(typeof(Specimens));
        return all;
    }

    /// <summary>Hand-written components, compiled into the test assembly and never rendered. The test
    /// project cannot compile .razor, so each shape a page compiles to is written here in C#.</summary>
    private static class Specimens
    {
        internal sealed class DeadLiteral : ComponentBase
        {
            [Inject] private NavigationManager Nav { get; set; } = default!;
            internal void Go() => Nav.NavigateTo("/quickcheck");
        }

        internal sealed class DeadConstant : ComponentBase
        {
            private const string DeadRoute = "/specimen-dead-constant";
            [Inject] private NavigationManager Nav { get; set; } = default!;
            internal void Go() => Nav.NavigateTo(DeadRoute);
        }

        internal sealed class Live : ComponentBase
        {
            [Inject] private NavigationManager Nav { get; set; } = default!;
            internal void Go() => Nav.NavigateTo(RouteConstants.Settings);
            internal void GoIndicative() => Nav.NavigateTo(RouteConstants.GovernanceIndicative);
        }

        internal sealed class Markup : ComponentBase
        {
            protected override void BuildRenderTree(RenderTreeBuilder builder)
            {
                builder.AddMarkupContent(0, "<a href=\"/specimen-dead-markup\">x</a> <a href=\"/governance\">g</a> <a href=\"https://example.com/x\">e</a>");
                builder.OpenElement(1, "a");
                builder.AddAttribute(2, "href", "specimen-dead-relative-attr");
                builder.CloseElement();
            }
        }

        internal sealed class Prefixes : ComponentBase
        {
            [Inject] private NavigationManager Nav { get; set; } = default!;
            internal void GoLive(string id) => Nav.NavigateTo("/checks/trend/" + id);
            internal void GoDead(string id) => Nav.NavigateTo("/specimen-dead-prefix/" + id);
            internal void GoRelative() => Nav.NavigateTo("specimen-dead-relative-nav");
        }

        internal sealed class Exclusions : ComponentBase
        {
            internal static string Rate(double x) => x.ToString("N1") + "/s";
            internal static string Stylesheet() => "/css/specimen.css";
            internal static string Endpoint() => "/api/specimen";
            internal static string HostEndpoint(int port) => $"http://localhost:{port}/_server/specimen";
            internal static string SignIn() => "/auth/specimen";
        }

        internal sealed class Blind : ComponentBase
        {
            [Inject] private NavigationManager Nav { get; set; } = default!;
            internal void Go(string name) => Nav.NavigateTo(string.Join("/", "", "specimen-blind", name));
        }
    }
}
