/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The ONE label rule (<see cref="DatabaseLabel"/>; lane code-hotspots-unknown-database, 2026-10-12, invariant I1):
/// each arm of the mapping, pinned.
/// </summary>
public sealed class DatabaseLabelTests
{
    [Theory]
    [InlineData(5, "appdb", false, "appdb")]
    [InlineData(1, null, false, "master")]
    [InlineData(2, null, false, "tempdb")]
    [InlineData(3, null, false, "model")]
    [InlineData(4, null, false, "msdb")]
    [InlineData(32767, null, true, "the resource database")]
    [InlineData(7, null, false, "database id 7: this login cannot see its name (needs VIEW ANY DATABASE)")]
    [InlineData(7, "", false, "database id 7: this login cannot see its name (needs VIEW ANY DATABASE)")]
    [InlineData(7, null, true, "database id 7: no longer on the server (dropped or detached since capture)")]
    [InlineData(-1, null, true, "database not recorded")]
    [InlineData(null, null, false, "database not recorded")]
    public void The_label_rule_maps_each_case(int? id, string? name, bool vad, string expected)
        => DatabaseLabel.For(id, name, vad).Should().Be(expected);

    [Fact]
    public void A_reason_is_given_exactly_when_there_is_no_name()
    {
        DatabaseLabel.Reason(5, "appdb", false).Should().BeNull();
        DatabaseLabel.Reason(4, null, false).Should().BeNull("a fixed system id is a name, not a reason");
        DatabaseLabel.Reason(7, null, false).Should().Be(DatabaseLabel.For(7, null, false));
        DatabaseLabel.Reason(7, null, true).Should().Be(DatabaseLabel.For(7, null, true));
    }

    [Fact]
    public void No_label_is_a_bare_unknown_or_carries_an_em_dash()
    {
        foreach (var id in new int?[] { null, -1, 1, 2, 3, 4, 5, 7, 32767 })
            foreach (var vad in new[] { false, true })
            {
                var label = DatabaseLabel.For(id, null, vad);
                label.Should().NotBe("(unknown)");
                label.Should().NotContain("—");
            }
    }
}

/// <summary>
/// I4 (lane code-hotspots-unknown-database): the live view (<see cref="CodeHotspotsService"/>) and the delta view
/// (<see cref="CodeHotspotsCacheService"/>) share ONE rule for which statements count, which database id they count
/// under, and how a database is labelled. Proved BY CONSTRUCTION from the compiled IL: every query-stats literal
/// either type loads is one of the <see cref="CodeHotspotsSql"/> constants, each of which holds
/// <see cref="CodeHotspotsSql.Rows"/> exactly once and reads no DMV and no dbid outside it; and both types call
/// <see cref="DatabaseLabel.For"/> and load no bare "(unknown)".
/// </summary>
// Lane code-hotspots-unknown-database (2026-10-12, I4): IL reads that assert sets and presences only.
[PinsNoProductNumber("pins no number: asserts that each Code Hotspots reader loads exactly the set of shared CodeHotspotsSql queries "
    + "(a set), that it loads no bare \"(unknown)\" (an absence), that it calls DatabaseLabel.For (a presence), and that "
    + "the IL reader read the type at all (a liveness presence), and that the page calls both reveal readers and holds the "
    + "rule's own text (presences); the method and literal counts it prints are information.")]
public sealed class CodeHotspotsSharedRuleTests
{
    private readonly ITestOutputHelper _out;
    public CodeHotspotsSharedRuleTests(ITestOutputHelper output) => _out = output;

    private static readonly Regex OutsideRowsForbidden = new(
        @"dm_exec_|\bt\.dbid\b|\bdbid\s*[<>]|\bdb_id\s*[<>]|\bdbid\s*IS\s+NOT\s+NULL", RegexOptions.IgnoreCase);

    internal static readonly string[] Shared =
        { CodeHotspotsSql.DatabasesAndLeftOut, CodeHotspotsSql.Objects, CodeHotspotsSql.Statements, CodeHotspotsSql.Capture,
          CodeHotspotsSql.TopStatements, CodeHotspotsSql.TopHashes };

    /// <summary>Why <paramref name="sql"/> breaks the shared rule, or null. Pure, so a control can feed it text.</summary>
    internal static string? Breach(string sql)
    {
        var at = sql.IndexOf(CodeHotspotsSql.Rows, StringComparison.Ordinal);
        if (at < 0) return "does not read statements through CodeHotspotsSql.Rows";
        if (sql.IndexOf(CodeHotspotsSql.Rows, at + 1, StringComparison.Ordinal) >= 0) return "holds CodeHotspotsSql.Rows twice";
        var rest = sql.Remove(at, CodeHotspotsSql.Rows.Length);
        var m = OutsideRowsForbidden.Match(rest);
        return m.Success ? $"reads '{m.Value}' outside CodeHotspotsSql.Rows" : null;
    }

    [Fact]
    public void Each_shared_query_reads_statements_only_through_the_one_source()
    {
        foreach (var sql in Shared) Breach(sql).Should().BeNull();
        Breach("SELECT 1 FROM sys.dm_exec_query_stats qs WHERE t.dbid > 4").Should().NotBeNull("control: an inline copy is a breach");
        Breach(CodeHotspotsSql.DatabasesAndLeftOut + " WHERE s.db_id > 4").Should().NotBeNull("control: a database filter outside the source is a breach");
    }

    private static List<MethodBase> MethodsOf(Type outer)
        => ProductIl.Types(ProductIl.Product)
            .Where(t => ProductIl.OuterType(t) == outer)
            .SelectMany(ProductIl.Methods)
            .ToList();

    [Fact]
    public void Both_views_load_only_the_shared_queries_and_call_the_one_label_rule()
    {
        var forMethod = typeof(DatabaseLabel).GetMethod(nameof(DatabaseLabel.For))!;
        foreach (var (outer, expected) in new[]
                 {
                     // Lane bundle-hotspots-collector (Work 3): the database grain and the reveal are one pass.
                     (typeof(CodeHotspotsService), new[] { CodeHotspotsSql.DatabasesAndLeftOut, CodeHotspotsSql.Objects, CodeHotspotsSql.Statements }),
                     (typeof(CodeHotspotsCacheService), new[] { CodeHotspotsSql.Capture }),
                     // Lane query-centric-drilldown (QC-6): the Top queries reader reads the plan cache only through the
                     // shared TopStatements grain, and labels databases through DatabaseLabel.For. Lane change-plan-4 fix
                     // round 1 (G-H1): plus the hash-only TopHashes grain the verification loop and the XE capture freeze from.
                     (typeof(SQLTriage.Data.Services.QueryContext.QueryContextService), new[] { CodeHotspotsSql.TopStatements, CodeHotspotsSql.TopHashes }),
                 })
        {
            var methods = MethodsOf(outer);
            var literals = methods.SelectMany(IndexDdlEmissionCensusTests.LiteralsOf).ToList();
            _out.WriteLine($"{outer.Name}: {methods.Count} methods, {literals.Count} literals");
            literals.Should().NotBeEmpty("the IL reader must have read the type before an empty result means anything");

            var dmv = literals.Where(l => l.Contains("dm_exec_query_stats", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
            dmv.Should().BeEquivalentTo(expected,
                $"{outer.Name} must read query stats only through the CodeHotspotsSql constants, so both views count the same statements under the same database id");
            literals.Should().NotContain("(unknown)");

            methods.SelectMany(ProductIl.Callees).Should().Contain(m => m == forMethod,
                $"{outer.Name} must label databases through DatabaseLabel.For");
        }
    }

    /// <summary>Nothing silent on the PAGE (gate finding F2, 2026-10-13): the Code Hotspots page reads the reveal from
    /// BOTH views (<see cref="CodeHotspotsService.GetDatabasesAndLeftOutAsync"/>, <see cref="CodeHotspotsCacheService.ComputeDeltaLeftOut"/>)
    /// and holds the rule's own headline, definition and not-caught text. It reads STRUCTURE: the page's compiled methods
    /// (its render method and its async state machines), their callees, and their ldstr operands (the
    /// <see cref="MonitoringStatementRule"/> constants fold into ldstr). What it does NOT see: which branch renders them,
    /// or whether the figures shown belong to the server selected (that reset is read, not tested).</summary>
    [Fact]
    public void The_page_reads_the_reveal_from_both_views_and_holds_the_rule_text()
    {
        var page = typeof(SQLTriage.Pages.CodeHotspots);
        var methods = ProductIl.Types(ProductIl.Product).Where(t => ProductIl.OuterType(t) == page)
            .SelectMany(ProductIl.Methods).ToList();
        methods.Should().NotBeEmpty("the IL reader must have read the page before an absence means anything");

        var callees = methods.SelectMany(ProductIl.Callees).ToList();
        // Lane bundle-hotspots-collector (Work 3): the live view reads the reveal in the same pass as the database grain.
        var live = typeof(CodeHotspotsService).GetMethod(nameof(CodeHotspotsService.GetDatabasesAndLeftOutAsync))!;
        var delta = typeof(CodeHotspotsCacheService).GetMethod(nameof(CodeHotspotsCacheService.ComputeDeltaLeftOut))!;
        callees.Should().Contain(m => m == live, "the live view must read what the rule left out");
        callees.Should().Contain(m => m == delta, "the delta view must read what the rule left out");

        var literals = methods.SelectMany(IndexDdlEmissionCensusTests.LiteralsOf).ToList();
        literals.Should().Contain(new[] { MonitoringStatementRule.Headline, MonitoringStatementRule.Definition, MonitoringStatementRule.NotCaught });
    }
}

/// <summary>
/// I1's census (lane code-hotspots-unknown-database, 2026-10-12, ruling R4): no product method loads the bare
/// literal "(unknown)" unless it is on the reviewed list below, each entry with the reason it is not a database label.
///
/// <para>It reads STRUCTURE, not characters: every method body of the compiled SQLTriage assembly is decoded and each
/// <c>ldstr</c> operand resolved (<see cref="IndexDdlEmissionCensusTests.LiteralsOf"/>), with the owning method named by
/// <see cref="ProductIl.OwnerOf"/>. IL is configuration-specific, so it runs on both build profiles.</para>
///
/// <para>What it does NOT catch: it is keyed on that one exact literal. A blank label, a dash, a raw NULL rendered as
/// nothing, or any other spelling ("unknown", "(none)") passes it; that blank/dash class is a separate queue item.
/// A label built at run time from pieces that are not constants also passes. The allow-list is keyed by Type.Method only,
/// so a NEW database label inside a method already on the list passes too. It sees the Performance Report tree
/// (Data/Services/PerformanceReport) only in a full+private build, the only build that compiles it.</para>
/// </summary>
public sealed class UnknownDatabaseLabelIlCensusTests
{
    private readonly ITestOutputHelper _out;
    public UnknownDatabaseLabelIlCensusTests(ITestOutputHelper output) => _out = output;

    internal const string Bare = "(unknown)";

    /// <summary>Reviewed owners ("Type.Method", outer type) that load the literal for something that is NOT a database.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>
    {
        ["AuditLogService.SafeIdentityName"] = "the Windows identity name of the process when it cannot be read; not a database",
        ["AccessSurfaceCollector.ReadOnlineDatabaseAsync"] = "an IMPERSONATE grant's target principal name; a principal, not a database",
        ["SodMatrixService.Flatten"] = "a database OWNER's login name when blank; a principal, not a database",
        ["HostProbeService.ProbePowerPlanAsync"] = "the host's active power plan when the probe returns none",
        ["BundleAccessor.Swap"] = "the type name of an event handler in a log line (moved from Replace by lane licence-bundle-signing)",
        ["LocalLoginThrottle.KeyFor"] = "the throttle key for a request with no remote address",
        ["PerformanceReportComposer.BuildBlockingSectionAsync"] = "a blocking session's login name when blank; a principal, not a database",
        ["EnvironmentView.ScanServerAsync"] = "a server's host name when the row has none",
    };

    internal sealed record Hit(string Owner, string Short);

    /// <summary>The owners that break the census. Pure, so a control can feed it hits.</summary>
    internal static List<Hit> Offenders(IEnumerable<Hit> hits) => hits.Where(h => !Allowed.ContainsKey(h.Short)).ToList();

    internal static List<Hit> ProductHits()
    {
        var hits = new List<Hit>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                foreach (var lit in IndexDdlEmissionCensusTests.LiteralsOf(m))
                {
                    if (lit != Bare) continue;
                    var owner = ProductIl.OwnerOf(m);
                    var shortName = owner.Type.Name + "." + owner.Name;
                    if (!hits.Any(h => h.Owner == owner.Key)) hits.Add(new Hit(owner.Key, shortName));
                }
        return hits;
    }

    [Fact]
    public void No_product_method_labels_a_database_with_a_bare_unknown()
    {
        var hits = ProductHits();
        foreach (var h in hits) _out.WriteLine($"{h.Owner}  ({h.Short})");
        hits.Should().NotBeEmpty("positive control: the reviewed non-database sites load the literal, so a reader that finds none read nothing");

        Offenders(hits).Should().BeEmpty(
            "a database row with no name must show its id and the reason (DatabaseLabel.For), never a bare \"(unknown)\". "
            + "If the new site is not a database label, add it to Allowed with the reason.");
    }

    [Fact]
    public void Control_a_database_reader_loading_the_literal_is_an_offender()
        => Offenders(new[] { new Hit("SQLTriage.Data.Services.CodeHotspotsService.GetDatabasesAsync", "CodeHotspotsService.GetDatabasesAsync") })
            .Should().ContainSingle();
}
