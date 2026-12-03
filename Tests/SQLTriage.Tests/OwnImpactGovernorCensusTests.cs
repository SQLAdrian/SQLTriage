/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// 2b). <b>Invariant:</b> every class carrying a <c>[CollectorCadence(..., CostClass.Heavy, ...)]</c> declaration consults the
/// ONE shared <see cref="OwnImpactGovernor"/> for each server it is about to read.
///
/// <para><b>What it enumerates.</b> The Heavy set is read BY REFLECTION from the product assembly: every type whose
/// <see cref="CollectorCadenceAttribute"/> has <see cref="CostClass.Heavy"/> (never a typed list, never a regex). Each such
/// class's declaration is then found in <c>Data/**/*.cs</c> by parsing (Roslyn), and must (1) declare a field or constructor
/// parameter whose declared type is <c>OwnImpactGovernor</c> or <c>OwnImpactGovernor?</c>, and (2) contain an invocation whose
/// receiver is that identifier (plain, <c>this.</c> or <c>?.</c>) and whose member name starts with <c>ShouldSkip</c>. The
/// syntax tree's Heavy set must equal the reflection set, so a declaration the parse cannot see is a failure, not a pass.</para>
///
/// <para><b>What it cannot see.</b> That the call is made for EACH server BEFORE the read; the behaviour tests hold that
/// (OwnImpactSlowDownEngineTests, BlockingDeadlockReadGateTests.S33_a_slowed_server_reads_deadlocks_every_second_due_tick).
/// It fails when it finds no Heavy class (a blind enumerator) and has a planted negative control.</para>
/// </summary>
public sealed class OwnImpactGovernorCensusTests
{
    private readonly ITestOutputHelper _out;
    public OwnImpactGovernorCensusTests(ITestOutputHelper output) => _out = output;

    private const string GovernorType = "OwnImpactGovernor";

    /// <summary>The Heavy classes, by reflection over the attribute.</summary>
    internal static List<Type> HeavyTypes() =>
        typeof(OwnImpactGovernor).Assembly.GetTypes()
            .Where(t => t.GetCustomAttributes<CollectorCadenceAttribute>(inherit: false).Any(a => a.CostClass == CostClass.Heavy))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

    internal sealed record Verdict(string Class, bool HasGovernor, bool CallsShouldSkip, string Detail);

    private static bool IsHeavyAttribute(AttributeSyntax a)
    {
        var name = a.Name.ToString();
        if (name is not ("CollectorCadence" or "CollectorCadenceAttribute") && !name.EndsWith(".CollectorCadence", StringComparison.Ordinal)
            && !name.EndsWith(".CollectorCadenceAttribute", StringComparison.Ordinal)) return false;
        var args = a.ArgumentList?.Arguments;
        if (args is not { Count: >= 2 } list || list[1].NameEquals != null || list[1].NameColon != null) return false;
        return list[1].Expression is MemberAccessExpressionSyntax ma
               && ma.Name.Identifier.ValueText == "Heavy"
               && ma.Expression.ToString().EndsWith("CostClass", StringComparison.Ordinal);
    }

    private static bool IsGovernorType(TypeSyntax? t) => t switch
    {
        NullableTypeSyntax n => IsGovernorType(n.ElementType),
        IdentifierNameSyntax id => id.Identifier.ValueText == GovernorType,
        QualifiedNameSyntax q => q.Right.Identifier.ValueText == GovernorType,
        _ => false,
    };

    /// <summary>The receiver identifier of an invocation <c>x.ShouldSkip*(...)</c>, <c>this.x.ShouldSkip*(...)</c> or
    /// <c>x?.ShouldSkip*(...)</c>, or null.</summary>
    private static string? ShouldSkipReceiver(InvocationExpressionSyntax inv)
    {
        static string? Id(ExpressionSyntax e) => e switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => ma.Name.Identifier.ValueText,
            _ => null,
        };
        if (inv.Expression is MemberAccessExpressionSyntax m && m.Name.Identifier.ValueText.StartsWith("ShouldSkip", StringComparison.Ordinal))
            return Id(m.Expression);
        if (inv.Expression is MemberBindingExpressionSyntax b && b.Name.Identifier.ValueText.StartsWith("ShouldSkip", StringComparison.Ordinal)
            && inv.Parent is ConditionalAccessExpressionSyntax ca)
            return Id(ca.Expression);
        return null;
    }

    /// <summary>The Heavy classes declared in <paramref name="root"/>, each with its verdict.</summary>
    internal static List<Verdict> Judge(SyntaxNode root)
    {
        var verdicts = new List<Verdict>();
        foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (!cls.AttributeLists.SelectMany(l => l.Attributes).Any(IsHeavyAttribute)) continue;
            var holders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in cls.Members.OfType<FieldDeclarationSyntax>().Where(f => IsGovernorType(f.Declaration.Type)))
                foreach (var v in f.Declaration.Variables) holders.Add(v.Identifier.ValueText);
            foreach (var c in cls.Members.OfType<ConstructorDeclarationSyntax>())
                foreach (var p in c.ParameterList.Parameters.Where(p => IsGovernorType(p.Type))) holders.Add(p.Identifier.ValueText);
            var calls = cls.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(ShouldSkipReceiver).Where(r => r != null && holders.Contains(r)).Select(r => r!).ToList();
            verdicts.Add(new Verdict(cls.Identifier.ValueText, holders.Count > 0, calls.Count > 0,
                $"holders [{string.Join(", ", holders)}], ShouldSkip* calls on them: {calls.Count}"));
        }
        return verdicts;
    }

    [Fact]
    public void Every_Heavy_collector_consults_the_one_own_impact_governor()
    {
        var heavy = HeavyTypes();
        foreach (var t in heavy) _out.WriteLine("heavy by reflection: " + t.FullName);
        Assert.True(heavy.Count > 0, "reflection found NO CostClass.Heavy declaration: the census is blind, not clean");

        var data = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data");
        var verdicts = Directory.EnumerateFiles(data, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Judge(CSharpSyntaxTree.ParseText(File.ReadAllText(f), DdlHoleProvenance.ParseOptions).GetRoot()))
            .ToList();
        foreach (var v in verdicts) _out.WriteLine($"{v.Class}: governor {v.HasGovernor}, calls {v.CallsShouldSkip} ({v.Detail})");

        // The parse must see exactly the set reflection sees, or a Heavy class could hide from the call check.
        Assert.Equal(heavy.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal),
            verdicts.Select(v => v.Class).Distinct().OrderBy(n => n, StringComparer.Ordinal));

        var offenders = verdicts.Where(v => !v.HasGovernor || !v.CallsShouldSkip)
            .Select(v => $"{v.Class}: {v.Detail}").ToList();
        Assert.True(offenders.Count == 0,
            "these CostClass.Heavy collectors do not consult the one OwnImpactGovernor (a field or constructor parameter of that "
            + "type and a ShouldSkip* call on it), so SQLTriage cannot slow them on a server over its own-impact ceiling:\n"
            + string.Join("\n", offenders));
    }

    private const string Synthetic = @"
[CollectorCadence(""Good"", CostClass.Heavy, ""K"", 1, CadenceUnit.Seconds)]
class Good { private readonly OwnImpactGovernor? _g; void Read() { if (_g != null && _g.ShouldSkipPair(a, s, x, y)) return; } }
[CollectorCadence(""Conditional"", CostClass.Heavy, ""K"", 1, CadenceUnit.Seconds)]
class Conditional { Conditional(OwnImpactGovernor? g) { var skip = g?.ShouldSkipDeadlockRead(s, x, y); } }
[CollectorCadence(""FieldNoCall"", CostClass.Heavy, ""K"", 1, CadenceUnit.Seconds)]
class FieldNoCall { private readonly OwnImpactGovernor _g; void Read() { _g.IsSlowed(s); } }
[CollectorCadence(""CallOnAnother"", CostClass.Heavy, ""K"", 1, CadenceUnit.Seconds)]
class CallOnAnother { private readonly OwnImpactGovernor _g; private readonly Other _o; void Read() { _o.ShouldSkipPair(a, s, x, y); } }
[CollectorCadence(""LightOne"", CostClass.Light, ""K"", 1, CadenceUnit.Seconds)]
class LightOne { }
";

    /// <summary>Negative control: a Heavy class with the field and no ShouldSkip* call, and one whose call is on another
    /// object, are RED; a plain call and a <c>?.</c> call on a constructor parameter are green; a Light class is not
    /// enumerated.</summary>
    [Fact]
    public void Negative_control_a_Heavy_class_with_the_field_and_no_call_is_red()
    {
        var verdicts = Judge(CSharpSyntaxTree.ParseText(Synthetic, DdlHoleProvenance.ParseOptions).GetRoot());
        foreach (var v in verdicts) _out.WriteLine($"{v.Class}: {v.HasGovernor} {v.CallsShouldSkip} ({v.Detail})");
        Assert.Equal(new[] { "CallOnAnother", "Conditional", "FieldNoCall", "Good" }, verdicts.Select(v => v.Class).OrderBy(n => n, StringComparer.Ordinal));
        Assert.True(verdicts.Single(v => v.Class == "Good") is { HasGovernor: true, CallsShouldSkip: true });
        Assert.True(verdicts.Single(v => v.Class == "Conditional") is { HasGovernor: true, CallsShouldSkip: true });
        Assert.True(verdicts.Single(v => v.Class == "FieldNoCall") is { HasGovernor: true, CallsShouldSkip: false });
        Assert.True(verdicts.Single(v => v.Class == "CallOnAnother") is { HasGovernor: true, CallsShouldSkip: false });
    }

    /// <summary>
    /// FR-1 (rest gate F1): the census above reads the declarations, and every consumer takes the governor as an OPTIONAL
    /// constructor parameter, so a lost registration would leave each one holding null and slowing nothing, silently. This
    /// builds the REAL registration (<see cref="ServiceCollectionExtensions.AddSharedServices"/>), with the consumers' store and
    /// file dependencies replaced by scratch ones (the shipped ones read this PC's files) and the engine's other optional ones
    /// removed (the pattern of LicenceNoticeTests.The_real_registration_gives_the_engine_the_licence_status), resolves the ONE
    /// <see cref="OwnImpactGovernor"/>, and asserts AlertEvaluationService, BlockingForensicsService and
    /// OwnImpactCollectorService each hold THAT instance.
    /// </summary>
    [Fact]
    public void FR1_the_real_registration_gives_every_consumer_the_one_governor()
    {
        using var scratch = new U3EngineHarness(new SQLTriage.Data.Models.AlertGlobalDefaults());
        IConfiguration configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddSharedServices(configuration);

        // Last registration wins: scratch instances for every store and file the four types read.
        services.AddSingleton(new UserSettingsService(Path.Combine(scratch.Dir, "user-settings.json")));
        services.AddSingleton(new InstallProvenanceService(scratch.Dir));
        services.AddSingleton(scratch.Definitions);
        services.AddSingleton(scratch.History);
        services.AddSingleton(new AlertingService(NullLogger<AlertingService>.Instance, Path.Combine(scratch.Dir, "alert-thresholds.json")));
        services.AddSingleton(scratch.Connections);
        services.AddSingleton(scratch.Toast);
        services.AddSingleton(scratch.Channels);
        services.AddSingleton((SQLTriage.Data.Caching.liveQueriesCacheStore)typeof(U3EngineHarness)
            .GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scratch)!);
        services.AddSingleton<SQLTriage.Data.Scheduling.IQueryOrchestrator>(new U3InlineOrchestrator());
        var history = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(scratch.Dir, "gh.db"));
        var blocking = new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(scratch.Dir, "bh.db"));
        services.AddSingleton(history);
        services.AddSingleton(blocking);
        services.RemoveAll<AlertBaselineService>();
        services.RemoveAll<ConnectionHealthService>();
        services.RemoveAll<SqlConnectionPoolService>();
        services.RemoveAll<ServerCircuitBreakerService>();
        services.RemoveAll<AuditLogService>();
        services.RemoveAll<SQLTriage.Data.Services.Licensing.ILicenceLeaseStatus>();

        try
        {
            using var provider = services.BuildServiceProvider();
            var governor = provider.GetRequiredService<OwnImpactGovernor>();
            object? Held(Type type, string field) =>
                type.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(provider.GetRequiredService(type));
            Assert.Same(governor, Held(typeof(AlertEvaluationService), "_ownImpact"));
            Assert.Same(governor, Held(typeof(BlockingForensicsService), "_ownImpact"));
            Assert.Same(governor, Held(typeof(OwnImpactCollectorService), "_governor"));
        }
        finally
        {
            history.Dispose();
            blocking.Dispose();
        }
    }
}
