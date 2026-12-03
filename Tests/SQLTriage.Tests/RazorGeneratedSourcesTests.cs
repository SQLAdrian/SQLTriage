/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Liveness of <see cref="RazorGeneratedSources"/> (lane antigravity-waves-1-7-land, brief section 3): the helper
/// every Razor-reading census of that lane stands on really returns the generated C# of the pages, as text Roslyn can
/// parse. If this class is red, every census that reads Razor through the helper has nothing to say.
/// </summary>
public sealed class RazorGeneratedSourcesTests
{
    private readonly ITestOutputHelper _out;

    public RazorGeneratedSourcesTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void The_generated_source_of_the_pages_is_readable_and_parses()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(PageCsv).Assembly, _out,
            "the Razor-generated documents in the embedded portable PDB (Release only; the floor of 100 on a full build)");

        var docs = RazorGeneratedSources.Read(typeof(PageCsv).Assembly.Location);
        _out.WriteLine($"Razor-generated documents with text: {docs.Count} (community build: {BuildModules.Community})");

        Assert.All(docs, d => Assert.EndsWith(".razor", d.RazorPath, StringComparison.Ordinal));
        Assert.Equal(docs.Count, docs.Select(d => d.NormalizedPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        if (!BuildModules.Community)
        {
            // A FLOOR, not a pinned count: 155 were measured on a full build on 2026-09-14 and pages are added over time.
            Assert.True(docs.Count >= 100, $"a full build embeds at least 100 Razor-generated documents; this one has {docs.Count}.");

            var expected = EmbeddedSourceAnalyzer.GeneratedDocumentPathForRazorPage("Pages/DiskIo.razor");
            var diskIo = docs.Where(d => d.NormalizedPath.EndsWith("/" + expected, StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.True(diskIo.Count == 1,
                $"expected exactly one document ending /{expected}; found {diskIo.Count}. First paths:\n"
                + string.Join("\n", docs.Take(5).Select(d => d.NormalizedPath)));
            Assert.Equal("Pages/DiskIo.razor", diskIo[0].RazorPath);
        }

        // The build's own symbols, from the PDB's record of the compilation.
        var symbols = RazorGeneratedSources.PreprocessorSymbols(typeof(PageCsv).Assembly.Location);
        _out.WriteLine("preprocessor symbols of the build: " + string.Join(",", symbols));
        Assert.Contains("RELEASE", symbols);
        Assert.Equal(BuildModules.Community, symbols.Contains("SQLT_COMMUNITY"));
        Assert.Equal(!BuildModules.Preview, symbols.Contains("SQLT_NO_PREVIEW"));

        // The text is real C#: parsed the way it was compiled, every document declares a class and has no syntax error.
        foreach (var d in docs)
        {
            var tree = RazorGeneratedSources.Parse(d, symbols);
            var root = tree.GetRoot();
            Assert.True(root.DescendantNodes().OfType<ClassDeclarationSyntax>().Any(), d.RazorPath + ": the generated text declares no class.");
            var errors = tree.GetDiagnostics().Where(x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
            Assert.True(errors.Count == 0, d.RazorPath + ": the generated text does not parse: " + string.Join("; ", errors.Take(3)));
        }
    }

    [Fact]
    public void An_assembly_that_cannot_be_read_is_an_exception_never_an_empty_set()
    {
        Assert.Throws<InvalidOperationException>(() => RazorGeneratedSources.Read(""));
        Assert.Throws<System.IO.FileNotFoundException>(() =>
            RazorGeneratedSources.Read(System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".dll")));
        // The TEST assembly embeds no Razor-generated document (it has no .razor file): that is refused too.
        Assert.Throws<InvalidOperationException>(() => RazorGeneratedSources.Read(typeof(RazorGeneratedSourcesTests).Assembly.Location));
    }
}
