/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (queue item bestpractice-and-scheduledtasks-rewrap-composed-text, 2026-11-11): text that SafeErrorText already
    /// composed is shown as-is; a caller never re-wraps it in a new exception. Until 2026-11-11 Pages/BestPractice.razor and
    /// Pages/ScheduledTasks.razor caught a batch's SqlException, composed it, and threw
    /// <c>new InvalidOperationException($"Batch n of N failed: {SafeErrorText.For(...)}")</c>; the outer catch composed THAT
    /// exception again, so a browser caller saw a second house sentence (a new log reference) in place of the first, and a
    /// full-text caller saw composed text inside a second composition. Both now rethrow the SqlException and compose it once.
    ///
    /// <para>The census parses with Roslyn: every .cs file under Pages/ and Components/, and every .razor file's @code
    /// blocks (extracted by <see cref="StateHasChangedOffDispatcherCensusTests.ExtractRazorCodeBlocks"/>, a brace scan;
    /// Razor MARKUP is not parsed, so an exception built inside a markup expression is not seen). It is red when an
    /// object creation of a type named *Exception has an argument that mentions <c>SafeErrorText</c>.</para>
    /// </summary>
    public class ComposedTextNotRewrappedTests
    {
        private static readonly string Root = RawPassedScan.RepoRoot().FullName;

        internal static IEnumerable<string> Offenders(SyntaxNode root, string rel) =>
            root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>()
                .Where(o => o is ObjectCreationExpressionSyntax oc
                    && oc.Type.ToString().Split('.').Last().EndsWith("Exception", StringComparison.Ordinal)
                    && oc.ArgumentList is { } args
                    && args.DescendantNodes().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.Text == "SafeErrorText"))
                .Select(o => $"{rel}:{o.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");

        /// <summary>One source file as a Roslyn tree: a .cs file whole, a .razor file's @code blocks (shared with DoubleComposeCatchCensusTests and XEventsActionResultTests).</summary>
        internal static (SyntaxNode Root, int Blocks) Parse(string file)
        {
            var norm = File.ReadAllText(file).Replace("\r\n", "\n");
            if (!file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                return (CSharpSyntaxTree.ParseText(norm, DdlHoleProvenance.ParseOptions).GetRoot(), 1);
            var blocks = StateHasChangedOffDispatcherCensusTests.ExtractRazorCodeBlocks(norm);
            var interior = StateHasChangedOffDispatcherCensusTests.BuildLinePreservingRazorInterior(norm, blocks);
            return (CSharpSyntaxTree.ParseText("partial class __RazorComponent {\n" + interior + "\n}", DdlHoleProvenance.ParseOptions).GetRoot(),
                blocks.Count);
        }

        [Fact]
        public void No_page_or_component_wraps_SafeErrorText_output_in_a_new_exception()
        {
            var files = new[] { "Pages", "Components" }
                .SelectMany(d => Directory.EnumerateFiles(Path.Combine(Root, d), "*.*", SearchOption.AllDirectories))
                .Where(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var offenders = new List<string>();
            var withCode = 0;
            foreach (var f in files)
            {
                var (root, blocks) = Parse(f);
                if (blocks > 0) withCode++;
                offenders.AddRange(Offenders(root, Path.GetRelativePath(Root, f).Replace('\\', '/')));
            }
            Assert.True(withCode > 100, $"census read only {withCode} files with code: the enumeration is broken");
            Assert.Empty(offenders);
        }

        [Theory]
        [InlineData("Pages/BestPractice.razor")]
        [InlineData("Pages/ScheduledTasks.razor")]
        public void The_batch_catch_rethrows_the_SqlException_and_names_the_batch(string rel)
        {
            var (root, _) = Parse(Path.Combine(Root, rel));
            var sqlCatches = root.DescendantNodes().OfType<CatchClauseSyntax>()
                .Where(c => c.Declaration?.Type.ToString() == "SqlException" && c.Filter is null)
                .Where(c => c.Block.ToString().Contains("failedBatch", StringComparison.Ordinal))
                .ToList();
            var only = Assert.Single(sqlCatches);
            Assert.Equal("", only.Declaration!.Identifier.ValueText);   // catch (SqlException): nothing of it is composed here
            Assert.Contains(only.Block.Statements, s => s is ThrowStatementSyntax { Expression: null });
            Assert.Empty(only.Block.DescendantNodes().OfType<ObjectCreationExpressionSyntax>());
        }

        [Fact]
        public void The_census_goes_red_on_the_old_shape()
        {
            const string old = "class P { void M() { try { } catch (SqlException ex) { "
                + "throw new InvalidOperationException($\"Batch {n} of {c} failed: {SafeErrorText.For(ex, UserState, Logger)}\", ex); } } }";
            Assert.Single(Offenders(CSharpSyntaxTree.ParseText(old, DdlHoleProvenance.ParseOptions).GetRoot(), "sample"));
            const string ok = "class P { void M() { var t = SafeErrorText.For(ex, u, l); throw new InvalidOperationException(\"constant\"); } }";
            Assert.Empty(Offenders(CSharpSyntaxTree.ParseText(ok, DdlHoleProvenance.ParseOptions).GetRoot(), "sample"));
        }
    }
}
