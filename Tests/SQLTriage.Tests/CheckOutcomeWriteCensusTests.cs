/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane framework-m5 census 1 (M3): CheckOutcome is the ONE writer of a check result's outcome, and a ReadProof is built
/// only from an executed read.
///
/// <para><b>What it reads: STRUCTURE.</b> Every app <c>.cs</c> file (the repo minus Tests/, tools/, obj/, bin/) is parsed by
/// Roslyn and bound in its own compilation against the BUILT product assembly as metadata (DdlHoleProvenance's pattern), so
/// a write is identified by the SYMBOL it binds to, not by its spelling. It enumerates every assignment (simple, compound,
/// object-initializer) whose target is <c>CheckResult.Passed</c>, <c>CheckResult.Verdict</c> or <c>CheckResult.CannotSee</c>,
/// every <c>new ReadProof</c>, and every call of a ReadProof factory. RED when one sits outside the mechanism: writes only
/// inside <c>CheckOutcome</c> (allow-list: the two GovernanceHistoryService rehydrations, which replay a stored row);
/// <c>new ReadProof</c> only inside ReadProof; factory calls only in the three readers of CheckExecutionService.</para>
///
/// <para><b>What it cannot see</b> (stated so nobody reads more into a green run): reflection writes, chiefly JSON
/// deserialization of a stored RunPayload, which replays stored results; razor <c>@code</c> blocks and markup (it reads .cs
/// files only; none write these properties today, BELIEVED from a text search, not proved); code inside an <c>#if</c> branch
/// that is inactive in a parse with NO preprocessor symbols; a file the prefilter skips because it never spells one of the
/// four names (a write must spell the property or type name, so the prefilter is a speed step, not a hole, except through
/// reflection or <c>dynamic</c>). The Assessment engine's executors (<c>CheckExecutionResult.Passed</c>) are NOT in this
/// census: that subsystem is a queue item of this lane (M5/O5).</para>
///
/// <para>A second fact, pinned by syntax: the <c>TryMapExpectedConditionSkip</c> exception filter sits on a catch of the
/// <c>try</c> in ExecuteSingleCheckAsync whose body runs the check's reads. It reads source placement, not the compiled
/// method; see the comment at that method in CheckExecutionService.</para>
/// </summary>
public class CheckOutcomeWriteCensusTests
{
    private const string CheckResultType = "SQLTriage.Data.Models.CheckResult";
    private const string MechanismType = "SQLTriage.Data.Services.CheckOutcome";
    private const string ReadProofType = "SQLTriage.Data.Services.ReadProof";
    private static readonly HashSet<string> CensusedProperties = new(StringComparer.Ordinal) { "Passed", "Verdict", "CannotSee" };

    /// <summary>Writes outside CheckOutcome that are allowed, each with its reason (file|type|method).</summary>
    private static readonly Dictionary<string, string> AllowedWriters = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.GovernanceHistoryService.LoadLatestCheckResults"] =
            "rehydration: replays a STORED row's outcome (passed, verdict, cannot_see) exactly as it was recorded; it decides nothing",
        ["SQLTriage.Data.Services.GovernanceHistoryService.LoadLastKnownResults"] =
            "rehydration: replays a STORED row's outcome (passed, verdict, cannot_see) exactly as it was recorded; it decides nothing",
    };

    /// <summary>The readers that may turn evidence of a completed read into a ReadProof.</summary>
    private static readonly HashSet<string> ProofReaders = new(StringComparer.Ordinal)
    {
        "SQLTriage.Data.CheckExecutionService.ExecuteSingleCheckAsync",
        "SQLTriage.Data.CheckExecutionService.ExecutePlanProbeAsync",
        "SQLTriage.Data.CheckExecutionService.ExecuteHostProbeAsync",
    };

    internal sealed record Site(string File, int Line, string Kind, string Owner);

    private static readonly Lazy<List<Site>> Sites = new(Enumerate);

    private readonly ITestOutputHelper _out;
    public CheckOutcomeWriteCensusTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Outcome_writes_and_ReadProof_creations_sit_only_inside_the_mechanism()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SQLTriage.Data.Models.CheckResult).Assembly, _out, "the census binds app source against the built product as metadata; its write sites are a set, its controls floors (>= 15 mechanism writes, >= 5 reader factory calls)");
        var sites = Sites.Value;
        var bad = new List<string>();
        foreach (var s in sites)
        {
            var ok = s.Kind switch
            {
                "write" => s.Owner.StartsWith(MechanismType + ".", StringComparison.Ordinal) || AllowedWriters.ContainsKey(s.Owner),
                "new ReadProof" => s.Owner.StartsWith(ReadProofType + ".", StringComparison.Ordinal),
                "ReadProof factory" => ProofReaders.Contains(s.Owner) || s.Owner.StartsWith(ReadProofType + ".", StringComparison.Ordinal),
                _ => false,
            };
            if (!ok) bad.Add($"{s.File}:{s.Line} {s.Kind} in {s.Owner}");
        }
        Assert.True(bad.Count == 0,
            "A check outcome (CheckResult.Passed / Verdict / CannotSee) is written, or a ReadProof is made, outside the one " +
            "mechanism (CheckOutcome / ReadProof / the three readers). Route it through CheckOutcome:\n  " + string.Join("\n  ", bad));
    }

    /// <summary>Controls: the enumerator must actually SEE the mechanism, or a broken binder would make the census vacuously green.</summary>
    [Fact]
    public void The_census_sees_the_mechanism_and_the_allowed_rehydrations()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SQLTriage.Data.Models.CheckResult).Assembly, _out, "the floors >= 15 CheckOutcome writes and >= 5 ReadProof factory calls in the readers");
        var sites = Sites.Value;
        var inMechanism = sites.Count(s => s.Kind == "write" && s.Owner.StartsWith(MechanismType + ".", StringComparison.Ordinal));
        Assert.True(inMechanism >= 15, $"expected the CheckOutcome writes (>= 15), saw {inMechanism}: the binder is not resolving CheckResult");
        foreach (var owner in AllowedWriters.Keys)
            Assert.True(sites.Count(s => s.Owner == owner) >= 2, $"expected the allowed rehydration writes in {owner}; the allow-list is stale");
        var factories = sites.Count(s => s.Kind == "ReadProof factory" && ProofReaders.Contains(s.Owner));
        Assert.True(factories >= 5, $"expected the readers' ReadProof factory calls (>= 5), saw {factories}");
        Assert.Contains(sites, s => s.Kind == "new ReadProof");
    }

    [Fact]
    public void TryMapExpectedConditionSkip_filter_sits_on_the_verdict_bearing_try()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "CheckExecutionService.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), DdlHoleProvenance.ParseOptions).GetRoot();
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "ExecuteSingleCheckAsync");
        var filtered = method.DescendantNodes().OfType<CatchClauseSyntax>()
            .Where(c => c.Filter != null && c.Filter.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Any(i => i.Identifier.ValueText == "TryMapExpectedConditionSkip"))
            .ToList();
        Assert.Single(filtered);
        var tryStatement = Assert.IsType<TryStatementSyntax>(filtered[0].Parent);
        var called = tryStatement.Block.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(i => i.Expression is MemberAccessExpressionSyntax ma ? ma.Name.Identifier.ValueText : i.Expression.ToString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("ExecuteReaderAsync", called);
        Assert.Contains("ExecuteScalarAsync", called);
        // And the filter's handler hands the outcome to the mechanism, not to a hand-written SKIP.
        Assert.Contains(filtered[0].Block.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            i => i.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "CheckOutcome" }, Name.Identifier.ValueText: "CannotSee" });
    }

    // ───────── the enumerator ─────────

    private static List<Site> Enumerate()
    {
        var repo = RawPassedScan.RepoRoot().FullName;
        var refs = BuildReferences();
        var sites = new List<Site>();
        foreach (var file in AppFiles(repo))
        {
            var text = File.ReadAllText(file);
            if (!(text.Contains("Passed") || text.Contains("Verdict") || text.Contains("CannotSee") || text.Contains("ReadProof")))
                continue;
            var tree = CSharpSyntaxTree.ParseText(text, DdlHoleProvenance.ParseOptions, path: file);
            var compilation = CSharpCompilation.Create("CheckOutcomeCensus.Analysed", new[] { tree }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));
            var model = compilation.GetSemanticModel(tree);
            var rel = Path.GetRelativePath(repo, file).Replace('\\', '/');
            var root = tree.GetRoot();

            foreach (var a in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (Bind(model, a.Left) is IPropertySymbol p && CensusedProperties.Contains(p.Name)
                    && p.ContainingType?.ToDisplayString() == CheckResultType)
                    sites.Add(new Site(rel, Line(a), "write", OwnerOf(model, a)));
            }
            foreach (var c in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
            {
                if (model.GetTypeInfo(c).Type?.ToDisplayString() == ReadProofType)
                    sites.Add(new Site(rel, Line(c), "new ReadProof", OwnerOf(model, c)));
            }
            foreach (var i in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (Bind(model, i.Expression) is IMethodSymbol m && m.IsStatic
                    && m.ContainingType?.ToDisplayString() == ReadProofType)
                    sites.Add(new Site(rel, Line(i), "ReadProof factory", OwnerOf(model, i)));
            }
        }
        return sites;
    }

    private static ISymbol? Bind(SemanticModel model, SyntaxNode node)
    {
        var info = model.GetSymbolInfo(node);
        return info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
    }

    private static int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>"Namespace.Type.Member" of the member that contains the node (a lambda or local function folds to its member).</summary>
    private static string OwnerOf(SemanticModel model, SyntaxNode node)
    {
        var member = node.Ancestors().FirstOrDefault(a => a is BaseMethodDeclarationSyntax or PropertyDeclarationSyntax
            or FieldDeclarationSyntax or AccessorDeclarationSyntax or IndexerDeclarationSyntax);
        if (member is AccessorDeclarationSyntax) member = member.Ancestors().First(a => a is BasePropertyDeclarationSyntax);
        var type = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        var typeName = type != null ? model.GetDeclaredSymbol(type)?.ToDisplayString() ?? "?" : "?";
        var memberName = member switch
        {
            MethodDeclarationSyntax m => m.Identifier.ValueText,
            ConstructorDeclarationSyntax => ".ctor",
            PropertyDeclarationSyntax p => p.Identifier.ValueText,
            FieldDeclarationSyntax f => f.Declaration.Variables.First().Identifier.ValueText,
            _ => "?",
        };
        return typeName + "." + memberName;
    }

    private static IEnumerable<string> AppFiles(string repo)
    {
        var skip = new[] { "/Tests/", "/tools/", "/obj/", "/bin/", "/.git/", "/node_modules/", "/.claude/" };
        return Directory.EnumerateFiles(repo, "*.cs", SearchOption.AllDirectories)
            .Where(f => { var n = "/" + Path.GetRelativePath(repo, f).Replace('\\', '/'); return !skip.Any(s => n.Contains(s, StringComparison.OrdinalIgnoreCase)); })
            .OrderBy(f => f, StringComparer.Ordinal);
    }

    private static ImmutableArray<MetadataReference> BuildReferences()
    {
        var productPath = typeof(SQLTriage.Data.Models.CheckResult).Assembly.Location;
        var testPath = typeof(CheckOutcomeWriteCensusTests).Assembly.Location;
        var candidates = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
            .Append(productPath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = ImmutableArray.CreateBuilder<MetadataReference>();
        foreach (var path in candidates)
        {
            var full = Path.GetFullPath(path);
            if (string.Equals(full, Path.GetFullPath(testPath), StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(Path.GetFileName(full))) continue;
            if (!IsManagedAssembly(full)) continue;
            all.Add(MetadataReference.CreateFromFile(full));
        }
        return all.ToImmutable();
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
            return pe.HasMetadata && System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe).IsAssembly;
        }
        catch
        {
            return false;
        }
    }
}
