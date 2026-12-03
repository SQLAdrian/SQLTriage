/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-1 census for live test classes that create databases (lane live-tests-sweep-a-shared-prefix):
/// every live test class that creates a database names it with a per-run token and drops only the names
/// its own run made, or prefix matches whose <c>create_date</c> is more than 6 hours old.
/// Checks 2 and 3 are structural; check 3's <c>LIKE</c> and <c>create_date</c> and check 4's
/// <c>Guid.NewGuid()</c> are text inside tokens, so the census is a TRIPWIRE for those; the guarantee is
/// the desk's concurrent live run.
/// <para>The census keeps NO list of creators: the Roslyn scan below IS the population, and checks 2-4 carry the
/// invariant for every class it finds, so a new compliant creator needs no edit here. A liveness floor (the scan finds
/// someone, including two named creators that exist today) keeps the scan from going blind, and
/// <see cref="Specimen_creators_are_judged_by_the_same_checks_with_no_list_edit"/> proves on fixed source text that a
/// compliant creator is clean and a const-interpolating one is flagged.</para>
/// </summary>
public sealed class LiveTestDatabaseNamesCensusTests
{
    private readonly ITestOutputHelper _out;

    public LiveTestDatabaseNamesCensusTests(ITestOutputHelper output) => _out = output;

    // Liveness floor only, NOT a list of the population: two creators that exist today. If the scan stops finding
    // them, it has gone blind (a parse or filter change), and the census must say so rather than pass on nothing.
    private static readonly string[] KnownLiveCreators =
    {
        "BackupOverdueLiveTests",
        "IndexDdlExecuteLiveTests",
    };

    private sealed class ScanResult
    {
        public List<(string ClassName, string RelPath)> Creators { get; } = new();
        public List<string> ConstViolations { get; } = new();
        public List<string> SweepWithoutAgeViolations { get; } = new();
        public List<string> FieldWithoutTokenViolations { get; } = new();
    }

    private static bool HasBuildOutputSegment(string fullPath, string rootFullName)
    {
        var rel = Path.GetRelativePath(rootFullName, fullPath);
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p =>
            string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsStringLiteralOrInterpolatedText(SyntaxToken token)
    {
        var kind = token.Kind();
        return kind == SyntaxKind.StringLiteralToken
            || kind == SyntaxKind.SingleLineRawStringLiteralToken
            || kind == SyntaxKind.MultiLineRawStringLiteralToken
            || kind == SyntaxKind.InterpolatedStringTextToken;
    }

    private static string? AttributeSimpleName(NameSyntax name) => name switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        QualifiedNameSyntax qn => qn.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax aqn => aqn.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool HasLiveFactMethod(ClassDeclarationSyntax cls) =>
        cls.Members.OfType<MethodDeclarationSyntax>().Any(m =>
            m.AttributeLists.SelectMany(al => al.Attributes).Any(a =>
                AttributeSimpleName(a.Name) is "LiveFact" or "LiveFactAttribute"));

    private static bool HasCreateDatabaseStringToken(ClassDeclarationSyntax cls) =>
        cls.DescendantTokens().Any(t =>
            IsStringLiteralOrInterpolatedText(t)
            && t.ValueText.Contains("CREATE DATABASE", StringComparison.OrdinalIgnoreCase));

    private static bool InterpolatedStringContainsCreateDatabase(InterpolatedStringExpressionSyntax interp) =>
        interp.Contents.OfType<InterpolatedStringTextSyntax>().Any(t =>
            t.TextToken.ValueText.Contains("CREATE DATABASE", StringComparison.OrdinalIgnoreCase));

    private static int LineNumber(SyntaxNode node) =>
        node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static int LineNumber(SyntaxToken token) =>
        token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    [Fact]
    public void Every_Live_Test_Database_Creator_Uses_Per_Run_Tokens_And_Aged_Sweeps()
    {
        var repoRoot = RawPassedScan.RepoRoot();
        var testsDir = Path.Combine(repoRoot.FullName, "Tests", "SQLTriage.Tests");
        Assert.True(Directory.Exists(testsDir), $"Tests directory not found: {testsDir}");

        var files = Directory
            .EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !HasBuildOutputSegment(f, testsDir))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = Scan(files.Select(f =>
            (Path.GetRelativePath(repoRoot.FullName, f).Replace('\\', '/'), File.ReadAllText(f))));

        foreach (var c in result.Creators.OrderBy(c => c.ClassName, StringComparer.Ordinal))
        {
            _out.WriteLine($"CREATOR {c.ClassName} ({c.RelPath})");
        }

        // 1. Liveness floor: the scan finds creators, including the two named ones. No list of the population.
        Assert.True(result.Creators.Count > 0,
            "The creator scan found no live test class that creates a database: it has gone blind.");
        var missing = KnownLiveCreators.Where(k => !result.Creators.Any(c => c.ClassName == k)).ToList();
        Assert.True(missing.Count == 0,
            "The creator scan no longer finds these known live creators (the scan has gone blind, or the class was "
            + "renamed: if renamed, name a creator that exists today in KnownLiveCreators):\n  "
            + string.Join("\n  ", missing));

        AssertNoViolations(result);
    }

    [Fact]
    public void Specimen_creators_are_judged_by_the_same_checks_with_no_list_edit()
    {
        const string compliant = """
            public sealed class SpecimenCompliantLiveTests
            {
                private static readonly string RunToken = System.Guid.NewGuid().ToString("N");
                private readonly string _dbName = "Specimen_" + RunToken;

                [LiveFact]
                public void Creates()
                {
                    var sql = $"CREATE DATABASE [{_dbName}]";
                }
            }
            """;
        const string constInterpolating = """
            public sealed class SpecimenConstNameLiveTests
            {
                private const string FixedDbName = "Specimen_Fixed";

                [LiveFact]
                public void Creates()
                {
                    var sql = $"CREATE DATABASE [{FixedDbName}]";
                }
            }
            """;

        var clean = Scan(new[] { ("specimen/Compliant.cs", compliant) });
        Assert.Contains(clean.Creators, c => c.ClassName == "SpecimenCompliantLiveTests");
        Assert.Empty(clean.ConstViolations);
        Assert.Empty(clean.SweepWithoutAgeViolations);
        Assert.Empty(clean.FieldWithoutTokenViolations);

        var bad = Scan(new[] { ("specimen/ConstName.cs", constInterpolating) });
        Assert.Contains(bad.Creators, c => c.ClassName == "SpecimenConstNameLiveTests");
        Assert.Contains(bad.ConstViolations,
            v => v.Contains("SpecimenConstNameLiveTests.FixedDbName is const", StringComparison.Ordinal));
    }

    private static ScanResult Scan(IEnumerable<(string RelPath, string Text)> sources)
    {
        var result = new ScanResult();
        var constViolations = result.ConstViolations;
        var sweepWithoutAgeViolations = result.SweepWithoutAgeViolations;
        var fieldWithoutTokenViolations = result.FieldWithoutTokenViolations;

        foreach (var (relPath, text) in sources)
        {
            var tree = CSharpSyntaxTree.ParseText(text, DdlHoleProvenance.ParseOptions, relPath);
            var root = tree.GetRoot();

            foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (!HasLiveFactMethod(cls) || !HasCreateDatabaseStringToken(cls))
                {
                    continue;
                }

                var className = cls.Identifier.ValueText;
                result.Creators.Add((className, relPath));

                var fields = new Dictionary<string, (FieldDeclarationSyntax Field, VariableDeclaratorSyntax Declarator)>(StringComparer.Ordinal);
                foreach (var fieldDecl in cls.Members.OfType<FieldDeclarationSyntax>())
                {
                    foreach (var v in fieldDecl.Declaration.Variables)
                    {
                        fields[v.Identifier.ValueText] = (fieldDecl, v);
                    }
                }

                // Check 2 & Check 4: interpolated strings containing CREATE DATABASE.
                foreach (var interp in cls.DescendantNodes().OfType<InterpolatedStringExpressionSyntax>())
                {
                    if (!InterpolatedStringContainsCreateDatabase(interp))
                    {
                        continue;
                    }

                    foreach (var hole in interp.Contents.OfType<InterpolationSyntax>())
                    {
                        foreach (var id in hole.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                        {
                            var name = id.Identifier.ValueText;
                            if (!fields.TryGetValue(name, out var entry))
                            {
                                continue;
                            }

                            if (entry.Field.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword)))
                            {
                                constViolations.Add($"{relPath}:{LineNumber(interp)} ({className}.{name} is const)");
                            }

                            var init = entry.Declarator.Initializer?.Value;
                            var hasRunToken = init != null
                                && init.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(x => x.Identifier.ValueText == "RunToken");
                            var hasNewGuid = init != null
                                && init.ToString().Contains("Guid.NewGuid()", StringComparison.Ordinal);

                            if (!hasRunToken && !hasNewGuid)
                            {
                                fieldWithoutTokenViolations.Add(
                                    $"{relPath}:{LineNumber(entry.Declarator)} ({className}.{name} initializer lacks RunToken or Guid.NewGuid())");
                            }
                        }
                    }
                }

                // Check 3: every string literal in a creator that contains both DROP DATABASE and LIKE also contains create_date.
                foreach (var token in cls.DescendantTokens())
                {
                    if (!IsStringLiteralOrInterpolatedText(token))
                    {
                        continue;
                    }

                    var literal = token.ValueText;
                    if (literal.Contains("DROP DATABASE", StringComparison.OrdinalIgnoreCase)
                        && literal.Contains("LIKE", StringComparison.OrdinalIgnoreCase)
                        && !literal.Contains("create_date", StringComparison.OrdinalIgnoreCase))
                    {
                        sweepWithoutAgeViolations.Add(
                            $"{relPath}:{LineNumber(token)} ({className} has DROP DATABASE + LIKE string literal without create_date)");
                    }
                }
            }
        }

        return result;
    }

    private static void AssertNoViolations(ScanResult result)
    {
        // 2. No interpolated string that contains CREATE DATABASE interpolates a const field of the same class.
        Assert.True(result.ConstViolations.Count == 0,
            "Interpolated CREATE DATABASE strings must not interpolate a const field of the same class:\n  "
            + string.Join("\n  ", result.ConstViolations));

        // 3. Every string literal in a creator that contains both DROP DATABASE and LIKE also contains create_date.
        Assert.True(result.SweepWithoutAgeViolations.Count == 0,
            "Every string literal in a creator that contains both DROP DATABASE and LIKE must also contain create_date:\n  "
            + string.Join("\n  ", result.SweepWithoutAgeViolations));

        // 4. Every same-class field interpolated into a CREATE DATABASE string has RunToken or Guid.NewGuid() in its initializer.
        Assert.True(result.FieldWithoutTokenViolations.Count == 0,
            "Every same-class field interpolated into a CREATE DATABASE string must contain RunToken or Guid.NewGuid() in its initializer:\n  "
            + string.Join("\n  ", result.FieldWithoutTokenViolations));
    }
}
