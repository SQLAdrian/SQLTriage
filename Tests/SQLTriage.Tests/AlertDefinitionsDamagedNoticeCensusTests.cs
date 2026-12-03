/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (K7, A3 gate finding UI-01, lane antigravity-waves-1-7-land): an alert-definitions.json that exists
    /// and did not load is never shown as "no alerts". Every page or component that injects
    /// <c>AlertDefinitionService</c> and LISTS alerts or definitions reads
    /// <c>AlertDefinitionService.IsStoreDamaged</c>, so it can say that no alert is in force and none can fire.
    ///
    /// <para><b>HOW THE SET IS FOUND: FROM SYNTAX TREES.</b> The C# the Razor generator wrote for every
    /// <c>.razor</c> file (<see cref="ProductSyntaxSources"/>, read from the product assembly's embedded PDB; no
    /// <c>.razor</c> text is read), plus the page's <c>.razor.cs</c> partial when it has one. A class is IN THE SET
    /// when it declares a property of type <c>AlertDefinitionService</c> (what <c>@inject</c> generates) and reads a
    /// listing member through it (<see cref="ListingMembers"/>), or reads <c>ActiveAlerts</c> through a property of
    /// type <c>AlertEvaluationService</c> it also declares. It PASSES when it reads <c>IsStoreDamaged</c> through
    /// the definitions property. No count is pinned. The set follows the build profile: a page a profile removes has
    /// no generated document in that profile's assembly.</para>
    ///
    /// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> It reads syntax and does not bind symbols. (1) It checks that
    /// the damaged state is READ, not that a notice is drawn from it: the rendered pages are held by
    /// A3FixAlertsTests. (2) A read through <c>this.</c>, through a local copy of the service, or through a helper
    /// class the page hands the service to is not seen. (3) A page that lists alerts through the engine alone, with
    /// no definitions service injected, is outside the set by the rule's own words. (4) A listing member added to
    /// AlertDefinitionService later must be added to <see cref="ListingMembers"/>; the liveness fact below fails if a
    /// public member that returns a list or the definitions file is missing from it.</para>
    /// </summary>
    public sealed class AlertDefinitionsDamagedNoticeCensusTests
    {
        private readonly ITestOutputHelper _out;

        public AlertDefinitionsDamagedNoticeCensusTests(ITestOutputHelper output) => _out = output;

        private const string DefinitionsType = "AlertDefinitionService";
        private const string EngineType = "AlertEvaluationService";
        private const string DamagedMember = "IsStoreDamaged";

        /// <summary>The members of AlertDefinitionService that hand back the alerts or the definitions as a set.</summary>
        internal static readonly string[] ListingMembers =
        {
            "GetAllAlerts", "GetEnabledAlerts", "GetAlertsByCategory", "GetDefinitions",
        };

        /// <summary>A component in the set that need not read the damaged state, keyed by its <c>.razor</c> path, with
        /// the reason. An entry the enumerator no longer finds, or one whose component now reads the state, fails.</summary>
        internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Components/Shared/AlertNotificationBanner.razor"] =
                "it shows no list: it COUNTS the enabled alerts whose route reaches no channel (CountReachingNowhere). With "
                + "a definitions file that did not load there is no enabled alert to count, and both of its writers refuse "
                + "with the store's own recovery sentence (AlertNotificationDefaults reads IsStoreDamaged before it writes)",
        };

        internal sealed record Site(string Path, string Class, bool ReadsDamaged, string FirstListing);

        private static string LastName(TypeSyntax type) => type switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            NullableTypeSyntax nullable => LastName(nullable.ElementType),
            _ => "",
        };

        /// <summary>Every component class in the Razor sources that injects the definitions service and lists alerts
        /// or definitions.</summary>
        internal static List<Site> Find(IReadOnlyList<ProductSyntaxSources.Source> sources)
        {
            var sites = new List<Site>();
            foreach (var source in sources.Where(s => s.IsRazor))
            {
                var codeBehind = sources.FirstOrDefault(s => !s.IsRazor && s.Path == source.Path + ".cs");
                foreach (var cls in source.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    var name = cls.Identifier.ValueText;
                    var parts = new List<(ProductSyntaxSources.Source Source, ClassDeclarationSyntax Class)> { (source, cls) };
                    if (codeBehind != null)
                        parts.AddRange(codeBehind.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
                            .Where(c => c.Identifier.ValueText == name).Select(c => (codeBehind, c)));

                    var properties = parts.SelectMany(p => p.Class.Members.OfType<PropertyDeclarationSyntax>()).ToList();
                    var definitions = properties.Where(p => LastName(p.Type) == DefinitionsType)
                        .Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
                    if (definitions.Count == 0) continue;
                    var engines = properties.Where(p => LastName(p.Type) == EngineType)
                        .Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);

                    string? firstListing = null;
                    var readsDamaged = false;
                    foreach (var (partSource, partClass) in parts)
                    {
                        foreach (var access in partClass.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                        {
                            if (access.Expression is not IdentifierNameSyntax target) continue;
                            var on = target.Identifier.ValueText;
                            var member = access.Name.Identifier.ValueText;

                            if (definitions.Contains(on) && member == DamagedMember) readsDamaged = true;

                            var lists = (definitions.Contains(on) && ListingMembers.Contains(member, StringComparer.Ordinal))
                                     || (engines.Contains(on) && member == "ActiveAlerts");
                            if (lists && firstListing == null)
                                firstListing = on + "." + member + " at " + ProductSyntaxSources.Where(partSource, access);
                        }
                    }

                    if (firstListing != null) sites.Add(new Site(source.Path, name, readsDamaged, firstListing));
                }
            }
            return sites.OrderBy(s => s.Path, StringComparer.Ordinal).ThenBy(s => s.Class, StringComparer.Ordinal).ToList();
        }

        [Fact]
        public void Every_page_that_injects_the_definitions_and_lists_alerts_reads_whether_they_loaded()
        {
            var sources = ProductSyntaxSources.Read(_out);
            var sites = Find(sources);
            var razorPaths = sources.Where(s => s.IsRazor).Select(s => s.Path).ToHashSet(StringComparer.Ordinal);

            foreach (var site in sites)
                _out.WriteLine($"LISTS ALERTS {site.Path} ({site.Class}): {site.FirstListing}; "
                    + (site.ReadsDamaged ? "reads IsStoreDamaged" : Exempt.ContainsKey(site.Path) ? "EXEMPT" : "DOES NOT READ IsStoreDamaged"));

            var problems = new List<string>();

            problems.AddRange(sites.Where(s => !s.ReadsDamaged && !Exempt.ContainsKey(s.Path))
                .Select(s => $"SILENT ON A DAMAGED STORE {s.Path} ({s.Class}): it lists alerts or definitions ({s.FirstListing}) and "
                           + "never reads AlertDefinitionService.IsStoreDamaged, so a definitions file that did not load looks like "
                           + "no alerts. Show a standing notice (Pages/Alerts.razor DefinitionsDamagedNotice), or add an Exempt row "
                           + "with the reason."));

            foreach (var kv in Exempt.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (kv.Value.Trim().Length < 20)
                    problems.Add($"EXEMPT ROW {kv.Key}: say why the component need not read the damaged state");

                var site = sites.FirstOrDefault(s => s.Path == kv.Key);
                if (site == null)
                {
                    // Round A3-6 (ruling A36C-3): excused ONLY on the community leg and only when THE ONE RULE
                    // (CommunityCompiledOut) proves the community build removes the component.
                    if (!razorPaths.Contains(kv.Key) && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(kv.Key, _out))
                        continue;
                    problems.Add($"STALE EXEMPT ROW {kv.Key}: the component no longer injects the definitions service and lists alerts. Remove the row.");
                }
                else if (site.ReadsDamaged)
                {
                    problems.Add($"STALE EXEMPT ROW {kv.Key}: the component now reads IsStoreDamaged. Remove the row.");
                }
            }

            // Liveness: the pages the finding names are in the set wherever the build compiles them. Pages/CheckValidator.razor
            // (ruling A3-2-R5) is a dev-tools page: buildprofile.targets removes it when SQLTExcludeDevTools is true, so it has
            // no generated document there and the loop says so and checks nothing of it. Round A3-6 (ruling A36C-3):
            // that is accepted ONLY on the community leg and only when THE ONE RULE proves the page removed; a page
            // with no generated document for any other reason is a LIVENESS failure.
            foreach (var page in new[] { "Pages/Alerts.razor", "Pages/AlertsNoc.razor", "Pages/CheckValidator.razor" })
            {
                if (!razorPaths.Contains(page))
                {
                    if (!(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(page, _out)))
                        problems.Add($"LIVENESS {page}: the page has no generated document in this build, and the community build is not what removes it");
                    continue;
                }
                if (!sites.Any(s => s.Path == page))
                    problems.Add($"LIVENESS {page}: the enumerator no longer finds this page as one that lists alerts; the census reads nothing of it");
            }

            Assert.True(problems.Count == 0,
                "Alert definitions damaged-notice census (K7, UI-01):\n" + string.Join("\n", problems));
        }

        /// <summary>Liveness of <see cref="ListingMembers"/>, from the product type itself (reflection over its
        /// declarations): every public instance method of AlertDefinitionService that returns a list or the
        /// definitions file is a listing member, and every listing member is still declared.</summary>
        [Fact]
        public void The_listing_members_are_the_services_public_methods_that_return_a_set()
        {
            var service = typeof(SQLTriage.Data.Services.AlertDefinitionService);
            var returnsSet = service.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                                                | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName)
                .Where(m => m.ReturnType == typeof(SQLTriage.Data.Models.AlertDefinitionsFile)
                         || (m.ReturnType.IsGenericType && m.ReturnType.GetGenericTypeDefinition() == typeof(List<>)
                             && m.ReturnType.GetGenericArguments()[0] == typeof(SQLTriage.Data.Models.AlertDefinition)))
                .Select(m => m.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

            Assert.Equal(ListingMembers.OrderBy(n => n, StringComparer.Ordinal).ToList(), returnsSet);
        }

        /// <summary>The enumerator on a fixture: a class that lists and does not read the state is found as silent, one
        /// that lists through the engine and reads the state passes, and a class that takes one alert by id, or that
        /// injects only the engine, is not in the set.</summary>
        [Fact]
        public void The_enumerator_finds_a_listing_component_and_tells_whether_it_reads_the_damaged_state()
        {
            const string code = @"
namespace N
{
    public partial class Silent : ComponentBase
    {
        [Inject] private AlertDefinitionService Definitions { get; set; } = default!;
        void Load() { var all = Definitions.GetAllAlerts(); }
    }
    public partial class Honest : ComponentBase
    {
        [global::Microsoft.AspNetCore.Components.InjectAttribute] private global::SQLTriage.Data.Services.AlertDefinitionService Defs { get; set; }
        [Inject] private AlertEvaluationService Engine { get; set; }
        void Load() { var active = Engine.ActiveAlerts; if (Defs.IsStoreDamaged) return; }
    }
    public partial class OneAlert : ComponentBase
    {
        [Inject] private AlertDefinitionService Definitions { get; set; }
        void Load() { var one = Definitions.GetAlert(""x""); }
    }
    public partial class EngineOnly : ComponentBase
    {
        [Inject] private AlertEvaluationService Engine { get; set; }
        void Load() { var active = Engine.ActiveAlerts; }
    }
}";
            var source = new ProductSyntaxSources.Source("Fixture.razor", CSharpSyntaxTree.ParseText(code, path: "Fixture.razor"), true);
            var found = Find(new[] { source }).Select(s => s.Class + " reads=" + s.ReadsDamaged).ToList();

            Assert.Equal(new[] { "Honest reads=True", "Silent reads=False" }, found);
        }
    }
}
