/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L4, STRUCTURAL (Roslyn syntax tree, not a regex): every DateTime.UtcNow / DateTimeOffset.UtcNow read in
/// Data/Services/Licensing/**/*.cs AND Data/Services/Editions/**/*.cs must go through the licence clock (LicenceClock, a
/// TimeProvider seam; IBundleAccessor.LicenceNowUtc / LicenceHighWaterUtc outside LicenseService), except the allow-list
/// below, BY MEMBER NAME, each with its reason. A fixed member must leave the list (a stale entry is red). M1 (lane
/// bundle-licence-seats) widened the root to Editions and moved the seat grace and the demo throttle onto the licence
/// clock: the list now holds only pure stamps that are never read back to decide.
/// </summary>
public sealed class LicenceClockReadCensusTests
{
    private readonly ITestOutputHelper _out;
    public LicenceClockReadCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["DemoRunLedger.Save"] = "a stamp on the ledger file (LastUpdatedUtc), never read back",
        ["LicenseService.PublishKeyFileScan"] = "a stamp on the key-file scan, not a decision",
        ["LicenseService.Build"] = "a stamp on a key-file pickup outcome, not a decision",
    };

    internal static List<string> UtcNowReaders(SyntaxNode root)
    {
        var found = new List<string>();
        foreach (var ma in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            if (ma.Name.Identifier.ValueText != "UtcNow") continue;
            var target = ma.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                QualifiedNameSyntax q => q.Right.Identifier.ValueText,
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                PredefinedTypeSyntax p => p.Keyword.ValueText,
                _ => "",
            };
            if (target is not ("DateTime" or "DateTimeOffset")) continue;
            var type = ma.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "?";
            var member = ma.Ancestors().Select(a => a switch
            {
                MethodDeclarationSyntax md => md.Identifier.ValueText,
                ConstructorDeclarationSyntax => ".ctor",
                PropertyDeclarationSyntax pd => pd.Identifier.ValueText,
                IndexerDeclarationSyntax => "this[]",
                FieldDeclarationSyntax fd => fd.Declaration.Variables.First().Identifier.ValueText,
                _ => null,
            }).FirstOrDefault(n => n is not null) ?? "?";
            found.Add($"{type}.{member}");
        }
        return found;
    }

    /// <summary>The roots the census reads (M1 widened it from Licensing alone).</summary>
    internal static readonly string[] Roots = { "Licensing", "Editions" };

    [Fact]
    public void Every_licence_time_read_goes_through_the_licence_clock()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var perRoot = Roots.Select(r => Directory.GetFiles(Path.Combine(root, "Data", "Services", r), "*.cs", SearchOption.AllDirectories)).ToList();
        Assert.True(perRoot[0].Length >= 10, "liveness: the licensing folder was not found");
        Assert.True(perRoot[1].Length >= 5, "liveness: the editions folder was not found");
        Assert.Contains(perRoot[1], f => Path.GetFileName(f) == "SeatRunGate.cs");   // CommunityCapTransition.cs is deleted (A7)
        var files = perRoot.SelectMany(f => f).ToArray();
        var readers = files.SelectMany(f => UtcNowReaders(
            CSharpSyntaxTree.ParseText(File.ReadAllText(f), DdlHoleProvenance.ParseOptions).GetRoot())).ToList();
        foreach (var r in readers.Distinct()) _out.WriteLine("UtcNow read: " + r);

        var offenders = readers.Where(r => !Allowed.ContainsKey(r)).Distinct().ToList();
        Assert.True(offenders.Count == 0, "a licence-folder UtcNow read outside the licence clock: " + string.Join(", ", offenders));
        var stale = Allowed.Keys.Where(k => !readers.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "allow-list entries that read nothing any more (remove them): " + string.Join(", ", stale));
    }

    [Fact]
    public void The_census_flags_a_specimen()
    {
        const string specimen = "class X { bool M(System.DateTime e) => System.DateTime.UtcNow >= e; System.DateTimeOffset P => DateTimeOffset.UtcNow; }";
        var found = UtcNowReaders(CSharpSyntaxTree.ParseText(specimen, DdlHoleProvenance.ParseOptions).GetRoot());
        Assert.Equal(new[] { "X.M", "X.P" }, found.ToArray());
    }

    [Fact]
    public void No_product_member_sets_the_time_seam()
    {
        var seams = ProductIl.AllCalls()
            .Where(c => ProductIl.Is(c.Callee, typeof(LicenseService), "set_TimeProviderForTests")
                     || ProductIl.Is(c.Callee, typeof(LicenseService), "set_InsideUnlockPassForTests"))
            .Select(c => ProductIl.OwnerOf(c.Caller).Key).Distinct().ToList();
        Assert.NotNull(typeof(LicenseService).GetProperty("TimeProviderForTests",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
        Assert.True(seams.Count == 0, "product code sets a licence-clock test seam: " + string.Join(", ", seams));
    }
}
