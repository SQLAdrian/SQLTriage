/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane collector-cadence-and-report (2026-11-19; brief section 3 as replaced by critic ruling CC8). INVARIANT: every
/// query the service runs unattended declares a cost class and a default cadence (<see cref="CollectorCadenceAttribute"/>),
/// and no heavy one runs more often than its cadence says.
///
/// <para><b>STRUCTURE.</b> Roslyn syntax trees over every <c>Data/**/*.cs</c>. The ENUMERATED set is every key of
/// <see cref="CommunityBackgroundQueryCensusTests.Gated"/> (the IL-proved host-started services that reach a server) plus
/// every class whose base list names <c>IDeferrableEngine</c>. Each carries at least one <c>[CollectorCadence]</c> or sits
/// in <see cref="Exempt"/> with a reason. Each keyed declaration's default argument is ONE named const, and the class (or
/// its <see cref="CollectorCadenceAttribute.ReaderType"/>) passes that same const to <c>ConfigInt.Read(configuration, key,
/// TheConst)</c>; no reader reads the key with <c>GetValue</c>. A Light or Heavy declaration has a measured row
/// (<see cref="MeasuredRows"/>); an Unmeasured one names its queue item. The eight measured heavy alerts run no more often
/// than every 6 hours in the shipped file.</para>
///
/// <para><b>TRIPWIRE, not the guarantee</b> (<see cref="A_class_with_a_timer_that_opens_SqlConnection_is_declared_or_exempt"/>):
/// a class that constructs a PeriodicTimer or a Timer AND names <c>SqlConnection</c> must be declared or exempt. It sees
/// <c>SqlConnection</c> only: the app's other server executors (QueryExecutor, the pool, HealthCheckService's factory) are
/// reached through types this scan cannot follow, which is why the enumerated set above is the guard.</para>
///
/// <para>NOT checked, stated (CC14): the once-per-start runs (the first deadlock read, the first Code Hotspots capture,
/// the consolidation boot tick) and the baseline seeder's bounded runs (every 15 s, up to 12 attempts).</para>
/// </summary>
public sealed class CollectorCadenceCensusTests
{
    private readonly ITestOutputHelper _out;
    public CollectorCadenceCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>EXEMPT: an enumerated type that runs no cadence of its own, with the reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.SessionDataService"] = "no timer: one prefetch at desktop start and on each connection change "
            + "(App.TriggerPrefetch, gated); every other read is a page's",
    };

    /// <summary>The measured rows behind every Light or Heavy declaration (meta evidence/service-heavy-collectors-cadence-and-
    /// history-size-2026-11-17/README.md, section B, measured on `.`).</summary>
    internal static readonly IReadOnlyDictionary<string, string> MeasuredRows = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Deadlock read (system_health)"] = "531 ms CPU, 0 reads, 1,202 ms a read of the .xel files",
        ["Health metrics"] = "16 ms CPU, 2,358 reads, 14 ms a run",
        ["Code Hotspots capture"] = "16 ms CPU, 192 reads, 10 ms a capture",
        ["Wait stats snapshot"] = "0 ms CPU, 0 reads, 1 ms a run",
        ["Alert engine base tick"] = "job_duration_unusual 235 ms CPU and 47,535 reads a run",
        // Lane resource-history-capture, acceptance 4 (meta evidence/live-sessions-timeline-2026-11-19): the collector's
        // whole batch (prefix, sys_info, the SystemHealth ring records), 1 warm-up then the median of 3, 2026-11-20 03:1x
        // NZDT (two earlier runs the same night agree: 0 ms CPU and 0 reads every median, 3 to 19 ms a run).
        // Gate round 1 (G7): the CPU figure is the server's own sys.dm_exec_query_stats mean, about 5 ms a run; the
        // sys.dm_exec_sessions median reads 0 because that counter moves in 16 ms steps.
        ["CPU history"] = "about 5 ms CPU (mean from sys.dm_exec_query_stats), 0 reads, 4 to 6 ms a run on `.`, OLD2017 and NEW2022 (256, 202 and 202 ring records)",
        // Lane live-timeline-drive-capture-4c (step 4c, B-3), measured 2026-12-03 on NEW2022 (read-only): the collector's
        // whole drive batch (the prefix + DriveReadSql.DriveBatchSql, @vol_skip 0, @vol_max 8) with the own-cost row
        // (sys.dm_exec_requests, @@SPID) appended, sqlcmd, 1 warm-up then 3 runs of 30: mean CPU 24.50, 22.50 and 23.30 ms
        // (median 23.30; single runs 16 to 33), about 2,380 logical reads, 24 ms elapsed. NEW2022 held 45 database files in
        // 3 folders, so the read made 3 volume calls: the 8-call cap was NOT reached and the cost at the cap is UNTESTED
        // (4a measured 6.10 ms a call, LiveTileMath.VolCallsMax). At the 5-minute default: 288 x 23.3 ms = 6.7 CPU-s a day.
        ["Drive activity"] = "23 ms CPU (median of 3 runs of 30, the batch's own sys.dm_exec_requests row), about 2,380 reads, 24 ms a run on NEW2022 (45 files in 3 folders: 3 volume calls, the 8-call cap not reached)",
        // Lane service-heavy-collectors-cadence-and-history-size, Part G (GR-1, FR-7), measured 2026-11-24 on `.` (SQL 2025,
        // 22 CPUs) with the BUILT collector at the 10 s default for one hour (OwnImpactLiveTests, SQLTRIAGE_OWN_IMPACT_LIVE_SECONDS
        // 3700; meta evidence/own-impact-part-g-2026-11-23/rest/run2/liveb): the sampler's own held session (method_cpu_ms, exact:
        // it matched XE to 1 ms on NEW2022, small/live/c) used 1,487 ms over 3,290 s covered = 39.05 CPU-s a day, under the 60 CPU-s
        // line; 4 of 360 attempts timed out on the busy shared box. Per run (C2-12 d, median of 10 on `.`): sample batch 0 ms CPU
        // (16 ms timer steps), 3 ms elapsed; statement-stats read (7 handles) 16 ms CPU, 16.5 ms elapsed.
        ["Own impact sample"] = "built collector at 10 s for an hour on `.`: 39 CPU-s a day (the held session's own counter); per run the sample batch 0 ms CPU, 3 ms elapsed, the statement-stats read 16 ms CPU",
    };

    /// <summary>The eight measured heavy alerts (the C5 six, C6, and index_fragmentation).</summary>
    internal static readonly string[] HeavyAlerts =
    {
        "job_duration_unusual", "filegroup_space", "database_space_full", "tempdb_autogrow", "log_file_autogrow",
        "data_file_autogrow", "low_compression_success_rates", "index_fragmentation",
    };

    // ── the syntax model ───────────────────────────────────────────────────────────────────────────────────

    internal sealed record Declared(string TypeFullName, string File, string Name, string ConfigKey, string? DefaultIdentifier,
        string DefaultText, string? ReaderType, string CostClass);

    internal sealed record SourceClass(string FullName, string File, ClassDeclarationSyntax Node);

    private static readonly Lazy<List<(string Rel, SyntaxNode Root)>> Trees = new(() =>
    {
        var root = RawPassedScan.RepoRoot().FullName;
        return Directory.EnumerateFiles(Path.Combine(root, "Data"), "*.cs", SearchOption.AllDirectories)
            .Select(f => (Rel: Path.GetRelativePath(root, f).Replace('\\', '/'), Full: f))
            .Where(f => !f.Rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase) && !f.Rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Rel, StringComparer.Ordinal)
            .Select(f => (f.Rel, (SyntaxNode)CSharpSyntaxTree.ParseText(File.ReadAllText(f.Full), DdlHoleProvenance.ParseOptions, f.Full).GetRoot()))
            .ToList();
    });

    private static string FullName(ClassDeclarationSyntax c)
    {
        var parts = new List<string> { c.Identifier.Text };
        for (var p = c.Parent; p != null; p = p.Parent)
        {
            if (p is ClassDeclarationSyntax outer) parts.Insert(0, outer.Identifier.Text);
            else if (p is BaseNamespaceDeclarationSyntax ns) parts.Insert(0, ns.Name.ToString());
        }
        return string.Join(".", parts);
    }

    internal static List<SourceClass> Classes() =>
        Trees.Value.SelectMany(t => t.Root.DescendantNodes().OfType<ClassDeclarationSyntax>().Select(c => new SourceClass(FullName(c), t.Rel, c))).ToList();

    private static bool IsCadenceAttribute(AttributeSyntax a)
    {
        var name = a.Name switch { QualifiedNameSyntax q => q.Right.Identifier.Text, SimpleNameSyntax s => s.Identifier.Text, _ => a.Name.ToString() };
        return name is "CollectorCadence" or "CollectorCadenceAttribute";
    }

    private static string? LastIdentifier(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax i => i.Identifier.Text,
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        _ => null,
    };

    private static string? StringLiteral(ExpressionSyntax e) =>
        e is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression) ? l.Token.ValueText : null;

    internal static List<Declared> Declarations(IEnumerable<SourceClass> classes)
    {
        var list = new List<Declared>();
        foreach (var c in classes)
            foreach (var a in c.Node.AttributeLists.SelectMany(l => l.Attributes).Where(IsCadenceAttribute))
            {
                var args = a.ArgumentList?.Arguments.ToList() ?? new List<AttributeArgumentSyntax>();
                var positional = args.Where(x => x.NameEquals == null && x.NameColon == null).ToList();
                var named = args.Where(x => x.NameEquals != null).ToDictionary(x => x.NameEquals!.Name.Identifier.Text, x => x.Expression);
                string? reader = named.TryGetValue("ReaderType", out var rt) && rt is TypeOfExpressionSyntax t ? t.Type.ToString() : null;
                list.Add(new Declared(
                    c.FullName, c.File,
                    positional.Count > 0 ? StringLiteral(positional[0].Expression) ?? positional[0].ToString() : "",
                    positional.Count > 2 ? StringLiteral(positional[2].Expression) ?? "<not a literal>" : "<missing>",
                    positional.Count > 3 ? LastIdentifier(positional[3].Expression) : null,
                    positional.Count > 3 ? positional[3].Expression.ToString() : "<missing>",
                    reader,
                    positional.Count > 1 ? LastIdentifier(positional[1].Expression) ?? "" : ""));
            }
        return list;
    }

    private static IEnumerable<InvocationExpressionSyntax> Invocations(SyntaxNode root, string method) =>
        root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(i => i.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.Text == method,
            MemberBindingExpressionSyntax b => b.Name.Identifier.Text == method,
            SimpleNameSyntax s => s.Identifier.Text == method,
            _ => false,
        });

    /// <summary>The enumerated set: Gated's keys plus every IDeferrableEngine class, by full name.</summary>
    internal static SortedSet<string> Enumerated(IEnumerable<SourceClass> classes)
    {
        var set = new SortedSet<string>(CommunityBackgroundQueryCensusTests.Gated.Keys, StringComparer.Ordinal);
        foreach (var c in classes)
            if (c.Node.BaseList?.Types.Any(t => t.Type.ToString().Split('.').Last() == "IDeferrableEngine") == true)
                set.Add(c.FullName);
        return set;
    }

    /// <summary>The problems of one source set, so the rule is testable on a planted class (the red specimens below).</summary>
    internal static List<string> DeclarationProblems(List<SourceClass> classes)
    {
        var problems = new List<string>();
        var byName = classes.GroupBy(c => c.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var declared = Declarations(classes).Select(d => d.TypeFullName).ToHashSet(StringComparer.Ordinal);
        foreach (var type in Enumerated(classes))
        {
            if (!byName.ContainsKey(type)) { problems.Add($"{type}: enumerated (Gated) but no class of that name under Data/"); continue; }
            var isDeclared = declared.Contains(type);
            var isExempt = Exempt.ContainsKey(type);
            if (!isDeclared && !isExempt)
                problems.Add($"{type}: an unattended collector with no [CollectorCadence] and no EXEMPT row ({byName[type].File})");
            if (isDeclared && isExempt)
                problems.Add($"{type}: declared AND exempt; remove its EXEMPT row");
        }
        return problems;
    }

    internal static List<string> TieProblems(List<SourceClass> classes, IEnumerable<(string Rel, SyntaxNode Root)> trees)
    {
        var problems = new List<string>();
        var treeList = trees.ToList();
        foreach (var d in Declarations(classes))
        {
            if (d.DefaultIdentifier is null)
            {
                problems.Add($"{d.TypeFullName} \"{d.Name}\": the default {d.DefaultText} is not a named const");
                continue;
            }
            if (d.ConfigKey.Length == 0 || d.ConfigKey.Contains(".db:", StringComparison.Ordinal)) continue;

            var readerFiles = new HashSet<string>(StringComparer.Ordinal) { d.File };
            if (d.ReaderType is { } reader)
                foreach (var c in classes.Where(c => c.Node.Identifier.Text == reader.Split('.').Last())) readerFiles.Add(c.File);

            var tied = treeList.Where(t => readerFiles.Contains(t.Rel))
                .SelectMany(t => Invocations(t.Root, "Read"))
                .Where(i => i.Expression is MemberAccessExpressionSyntax m && m.Expression.ToString().Split('.').Last() == "ConfigInt")
                .Any(i => i.ArgumentList.Arguments.Count >= 3
                          && StringLiteral(i.ArgumentList.Arguments[1].Expression) == d.ConfigKey
                          && LastIdentifier(i.ArgumentList.Arguments[2].Expression) == d.DefaultIdentifier);
            if (!tied)
                problems.Add($"{d.TypeFullName} \"{d.Name}\": no ConfigInt.Read(configuration, \"{d.ConfigKey}\", {d.DefaultIdentifier}) in "
                    + string.Join(", ", readerFiles.OrderBy(f => f, StringComparer.Ordinal))
                    + ": the declared default and the reader's default can drift apart");

            foreach (var t in treeList)
                foreach (var g in Invocations(t.Root, "GetValue"))
                    if (g.ArgumentList.Arguments.Any(a => StringLiteral(a.Expression) == d.ConfigKey))
                        problems.Add($"{t.Rel}: reads \"{d.ConfigKey}\" with GetValue ({g}); read it through ConfigInt.Read with {d.DefaultIdentifier}");

            // Gate G-9: EVERY reader of a declared key, anywhere under Data/, passes the declared const as its default (a
            // second reader with its own literal would run at another cadence than the declaration says).
            foreach (var t in treeList)
                foreach (var r in Invocations(t.Root, "Read"))
                    if (r.Expression is MemberAccessExpressionSyntax m && m.Expression.ToString().Split('.').Last() == "ConfigInt"
                        && r.ArgumentList.Arguments.Count >= 3
                        && StringLiteral(r.ArgumentList.Arguments[1].Expression) == d.ConfigKey
                        && LastIdentifier(r.ArgumentList.Arguments[2].Expression) != d.DefaultIdentifier)
                        problems.Add($"{t.Rel}: reads \"{d.ConfigKey}\" with the default {r.ArgumentList.Arguments[2]}, not the declared const {d.DefaultIdentifier}");
        }
        return problems;
    }

    // ── the facts ──────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Every_unattended_collector_declares_a_cadence_or_is_exempt()
    {
        var classes = Classes();
        var enumerated = Enumerated(classes);
        _out.WriteLine($"enumerated: {string.Join(", ", enumerated)}");
        Assert.Contains("SQLTriage.Data.Services.BlockingForensicsService", enumerated);
        foreach (var type in Exempt.Keys) Assert.True(enumerated.Contains(type), $"EXEMPT row {type} names no enumerated type");
        var problems = DeclarationProblems(classes);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Every_declared_key_is_read_through_ConfigInt_with_the_declared_const()
    {
        var classes = Classes();
        foreach (var d in Declarations(classes))
            _out.WriteLine($"{d.TypeFullName}\t{d.Name}\t{(d.ConfigKey.Length == 0 ? "(const)" : d.ConfigKey)}\t{d.DefaultText}\t{d.CostClass}");
        var problems = TieProblems(classes, Trees.Value);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void A_Light_or_Heavy_declaration_has_a_measured_row_and_an_Unmeasured_one_names_its_queue_item()
    {
        var problems = new List<string>();
        foreach (var e in CollectorCadenceRegistry.All)
        {
            var c = e.Cadence;
            if (c.CostClass == CostClass.Unmeasured)
            {
                if (string.IsNullOrWhiteSpace(c.MeasureItem) || !c.MeasureItem.StartsWith("queue/", StringComparison.Ordinal))
                    problems.Add($"{e.Type.Name} \"{c.Name}\": Unmeasured without a queue item");
            }
            else if (!MeasuredRows.ContainsKey(c.Name))
                problems.Add($"{e.Type.Name} \"{c.Name}\": {c.CostClass} with no measured row (never Light without one)");
            if (e.Type.GetProperty(c.EffectiveMember, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.PropertyType != typeof(TimeSpan))
                problems.Add($"{e.Type.Name} \"{c.Name}\": EffectiveMember {c.EffectiveMember} is not a TimeSpan property");
        }
        foreach (var name in MeasuredRows.Keys)
            if (!CollectorCadenceRegistry.All.Any(e => e.Cadence.Name == name)) problems.Add($"measured row {name} names no declaration");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void The_registry_holds_every_declaration_in_the_source()
    {
        var fromSource = Declarations(Classes()).Select(d => $"{d.TypeFullName}|{d.Name}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        var fromRegistry = CollectorCadenceRegistry.All.Select(e => $"{e.Type.FullName}|{e.Cadence.Name}").OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.NotEmpty(fromSource);
        Assert.Equal(fromSource, fromRegistry);
    }

    [Fact]
    public void The_eight_measured_heavy_alerts_run_no_more_often_than_the_hygiene_tier()
    {
        using var doc = JsonDocument.Parse(AlertDefinitionMigrator.ReadShippedDefaults()!);
        var alerts = doc.RootElement.GetProperty("alerts").EnumerateArray()
            .ToDictionary(a => a.GetProperty("id").GetString()!, a => a.GetProperty("frequencySeconds").GetInt32(), StringComparer.OrdinalIgnoreCase);
        var floor = AlertCadence.TierPeriodSeconds[AlertCadence.Hygiene];
        var problems = new List<string>();
        foreach (var id in HeavyAlerts)
        {
            if (!alerts.TryGetValue(id, out var frequency)) { problems.Add($"{id}: not in the shipped file"); continue; }
            _out.WriteLine($"{id}\t{frequency}");
            if (frequency < floor) problems.Add($"{id}: frequencySeconds {frequency} runs more often than every {floor} s");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>TRIPWIRE (a scan of names, see the class summary): a class that builds a timer and names SqlConnection is
    /// declared or exempt.</summary>
    [Fact]
    public void A_class_with_a_timer_that_opens_SqlConnection_is_declared_or_exempt()
    {
        var classes = Classes();
        var declared = Declarations(classes).Select(d => d.TypeFullName).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var c in classes)
        {
            var timer = c.Node.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>().Any(o => o switch
            {
                ObjectCreationExpressionSyntax n => n.Type.ToString().Split('.').Last() is "PeriodicTimer" or "Timer",
                _ => false,
            });
            if (!timer) continue;
            var sql = c.Node.DescendantNodes().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.Text == "SqlConnection");
            if (!sql) continue;
            _out.WriteLine($"timer+SqlConnection: {c.FullName}");
            if (!declared.Contains(c.FullName) && !Exempt.ContainsKey(c.FullName))
                problems.Add($"{c.FullName} ({c.File}): builds a timer and opens SqlConnection, with no [CollectorCadence] and no EXEMPT row");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // ── red specimens: the rule goes red on the shapes it exists for ──────────────────────────────────────

    private static List<SourceClass> Planted(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, DdlHoleProvenance.ParseOptions).GetRoot();
        return root.DescendantNodes().OfType<ClassDeclarationSyntax>().Select(c => new SourceClass(FullName(c), "Data/Planted.cs", c)).ToList();
    }

    [Fact]
    public void A_planted_engine_with_no_declaration_is_red()
    {
        var classes = Classes().Concat(Planted("namespace SQLTriage.Data.Services { public class PlantedEngine : IDisposable, IDeferrableEngine { } }")).ToList();
        Assert.Contains(DeclarationProblems(classes), p => p.StartsWith("SQLTriage.Data.Services.PlantedEngine:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_planted_reader_whose_default_is_a_literal_is_red()
    {
        const string source = """
            namespace SQLTriage.Data.Services {
              [CollectorCadence("Planted", CostClass.Light, "Planted:Seconds", DefaultSeconds, CadenceUnit.Seconds)]
              public class PlantedReader : IDeferrableEngine {
                internal const int DefaultSeconds = 60;
                public PlantedReader(IConfiguration c) { var s = ConfigInt.Read(c, "Planted:Seconds", 60); }
              } }
            """;
        var classes = Planted(source);
        var tree = classes[0].Node.SyntaxTree.GetRoot();
        var problems = TieProblems(classes, new[] { ("Data/Planted.cs", tree) });
        Assert.Contains(problems, p => p.Contains("no ConfigInt.Read(configuration, \"Planted:Seconds\", DefaultSeconds)", StringComparison.Ordinal));

        var fixedTree = CSharpSyntaxTree.ParseText(source.Replace("\"Planted:Seconds\", 60)", "\"Planted:Seconds\", DefaultSeconds)"), DdlHoleProvenance.ParseOptions).GetRoot();
        var fixedClasses = fixedTree.DescendantNodes().OfType<ClassDeclarationSyntax>().Select(c => new SourceClass(FullName(c), "Data/Planted.cs", c)).ToList();
        Assert.Empty(TieProblems(fixedClasses, new[] { ("Data/Planted.cs", fixedTree) }));
    }

    /// <summary>Gate G-9: a SECOND reader of a declared key, in another file, with its own literal default is red, and the
    /// same reader passing the declared const (qualified) is green.</summary>
    [Fact]
    public void A_planted_second_reader_with_a_literal_default_is_red()
    {
        const string declaring = """
            namespace SQLTriage.Data.Services {
              [CollectorCadence("Planted", CostClass.Light, "Planted:Seconds", DefaultSeconds, CadenceUnit.Seconds)]
              public class PlantedReader : IDeferrableEngine {
                internal const int DefaultSeconds = 60;
                public PlantedReader(IConfiguration c) { var s = ConfigInt.Read(c, "Planted:Seconds", DefaultSeconds); }
              } }
            """;
        const string second = """
            namespace SQLTriage.Data.Services {
              public class PlantedHistory { public PlantedHistory(IConfiguration c) { var s = ConfigInt.Read(c, "Planted:Seconds", 45); } } }
            """;
        var declaringTree = CSharpSyntaxTree.ParseText(declaring, DdlHoleProvenance.ParseOptions).GetRoot();
        var classes = declaringTree.DescendantNodes().OfType<ClassDeclarationSyntax>().Select(c => new SourceClass(FullName(c), "Data/Planted.cs", c)).ToList();
        var secondTree = CSharpSyntaxTree.ParseText(second, DdlHoleProvenance.ParseOptions).GetRoot();
        var problems = TieProblems(classes, new[] { ("Data/Planted.cs", declaringTree), ("Data/PlantedHistory.cs", secondTree) });
        Assert.Contains(problems, p => p.StartsWith("Data/PlantedHistory.cs: reads \"Planted:Seconds\" with the default 45", StringComparison.Ordinal));

        var fixedSecond = CSharpSyntaxTree.ParseText(second.Replace("\"Planted:Seconds\", 45)", "\"Planted:Seconds\", PlantedReader.DefaultSeconds)"), DdlHoleProvenance.ParseOptions).GetRoot();
        Assert.Empty(TieProblems(classes, new[] { ("Data/Planted.cs", declaringTree), ("Data/PlantedHistory.cs", fixedSecond) }));
    }
}
