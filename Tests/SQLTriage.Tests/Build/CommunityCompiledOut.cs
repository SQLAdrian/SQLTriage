/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Build
{
    /// <summary>
    /// THE ONE RULE for "this name is compiled out of the community build" (lane community-ci-red-five-census-tests,
    /// 2026-11-04). INVARIANT: on the community leg a census entry that names a symbol is excused ONLY when this rule
    /// PROVES the symbol is declared in a source the plain full build compiles (under the full profile's symbols) and is
    /// declared in no source the community build compiles (under the community profile's symbols), and says which
    /// removal does it. Every other unresolved name still fails its census on community; the full leg excuses nothing.
    /// A census never keeps its own list of community-removed names: it calls <see cref="Excuse"/>, guarded by
    /// <c>SQLTriage.Data.BuildModules.Community</c>.
    ///
    /// <para>It decides from STRUCTURE only: the compile and page sets come from <see cref="ProfileGateModel"/>'s one
    /// evaluator (<c>ProductItemsFor</c>, <c>TestItemsFor</c>: the MSBuild XML item trees), and the declarations from
    /// Roslyn syntax trees parsed once per leg with that leg's preprocessor symbols (namespaces, block and
    /// file-scoped, and nesting from the syntax nodes). It never reads a loaded assembly, so it answers the same on
    /// both legs and its own tests run on full.</para>
    ///
    /// <para>Tested by <c>SQLTriage.Tests.Build.CommunityCompiledOutTests</c> (one specimen per input shape, positive
    /// and negative). Applied by DataExceptionTextCensusTests, ResultTextTests and
    /// SharedStoreTextTests. (AssessmentResultStatusReadCensusTests and ProductCountGuardCensusTests read marks on the
    /// sites instead, so a compiled-out site is absent with its mark and needs no excuse.)</para>
    ///
    /// <para>Not modelled, stated: a member declared only in a .razor <c>@code</c> block is not parsed (a member of a
    /// compiled-out page is excused BY THE PAGE, and of a kept page is never excused); generic arity (<c>Foo`1</c>) is
    /// not in the names; Razor <c>@namespace</c> overrides are not read (page names are path-derived, as
    /// <c>ProfileGateModel.QualifiedTypeNamesFromRemovedPages</c> derives them). Each of those fails CLOSED: the name
    /// is not excused.</para>
    /// </summary>
    internal static class CommunityCompiledOut
    {
        internal sealed record Source(string Rel, string Text, bool InFull, bool InCommunity, bool IsTest, string? RemovedBy);

        internal sealed record Page(string Rel, bool InFull, bool InCommunity, string? RemovedBy);

        internal sealed record Inputs(
            IReadOnlyList<Source> Sources,
            IReadOnlyList<Page> Pages,
            IReadOnlyCollection<string> FullSymbols,
            IReadOnlyCollection<string> CommunitySymbols,
            IReadOnlyCollection<string> TestSymbols);

        /// <summary>The non-profile symbols a Release build defines; both product legs and the test project carry the
        /// SAME set, so only the SQLT_ profile symbols differ between legs. The sources test only DEBUG outside SQLT_
        /// (measured 2026-11-04), and DEBUG is not defined here, so a DEBUG-fenced member is declared on neither leg.</summary>
        internal static readonly IReadOnlyCollection<string> ReleaseSymbols =
            new[] { "TRACE", "RELEASE", "NET", "NETCOREAPP", "NET10_0", "NET10_0_OR_GREATER", "WINDOWS" };

        private static readonly Lazy<Model> Repo =
            new(() => new Model(InputsFromRepo(RawPassedScan.RepoRoot())), LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>True when <paramref name="name"/> (a product type, a product <c>Type.Member</c>, a test type,
        /// <c>Type.*</c>, or a bare page name) is compiled out of the community build; <paramref name="reason"/> names
        /// the removal when true and why not when false. '+' is accepted for nesting.</summary>
        internal static bool IsCompiledOutOfCommunity(string name, out string reason) =>
            Repo.Value.IsCompiledOut(name, out reason);

        /// <summary>The census call site: asks the rule and, when it excuses, writes ONE
        /// <c>COMMUNITY-REMOVED: name (reason)</c> line to <paramref name="output"/>. Callers guard it with
        /// <c>SQLTriage.Data.BuildModules.Community</c>, so the full leg never asks.</summary>
        internal static bool Excuse(string name, ITestOutputHelper output)
        {
            if (!IsCompiledOutOfCommunity(name, out var reason)) return false;
            output.WriteLine("COMMUNITY-REMOVED: " + name + " (" + reason + ")");
            return true;
        }

        /// <summary>The census call site for a row keyed by a <c>.razor</c> PATH (lane antigravity-waves-1-7-land,
        /// round A3-6, ruling A36C-1): the page's path-derived type name, asked of <see cref="Excuse"/>. An ADAPTER:
        /// it decides nothing itself, so a kept, renamed, deleted, mis-cased or full-removed page is not excused, by
        /// the rule above. False for every path that does not end <c>.razor</c>: a <c>.razor.cs</c> or <c>.cs</c> path
        /// is read from disk on every profile and needs no excuse. Callers guard it with
        /// <c>SQLTriage.Data.BuildModules.Community</c>. Specimens: rows Q to Y of
        /// <c>SQLTriage.Tests.Build.CommunityCompiledOutTests</c>.</summary>
        internal static bool ExcuseRazorPath(string razorPath, ITestOutputHelper output)
        {
            if (!razorPath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) return false;
            return Excuse(ProfileGateModel.QualifiedTypeNamesFromRemovedPages(new[] { razorPath }).Single(), output);
        }

        internal static Inputs InputsFromRepo(DirectoryInfo root)
        {
            var full = ProfileGateModel.ProductItemsFor(root, ProfileGateModel.FullSeed);
            var community = ProfileGateModel.ProductItemsFor(root, ProfileGateModel.CommunitySeed);
            var testFull = ProfileGateModel.TestItemsFor(root, ProfileGateModel.FullSeed);
            var testCommunity = ProfileGateModel.TestItemsFor(root, ProfileGateModel.CommunitySeed);

            string Read(string rel) => File.ReadAllText(Path.Combine(root.FullName, rel.Replace('/', Path.DirectorySeparatorChar)));

            var sources = new List<Source>();
            foreach (var rel in full.CompileFiles.Union(community.CompileFiles, StringComparer.OrdinalIgnoreCase))
                sources.Add(new Source(rel, Read(rel), full.CompileFiles.Contains(rel), community.CompileFiles.Contains(rel),
                    IsTest: false, community.RemovedBy.TryGetValue(rel, out var why) ? why : null));
            foreach (var rel in testFull.CompileFiles.Union(testCommunity.CompileFiles, StringComparer.OrdinalIgnoreCase))
                sources.Add(new Source(rel, Read(rel), testFull.CompileFiles.Contains(rel), testCommunity.CompileFiles.Contains(rel),
                    IsTest: true, testCommunity.RemovedBy.TryGetValue(rel, out var why) ? why : null));

            var pages = full.CandidatePages
                .Select(rel => new Page(rel, full.Pages.Contains(rel), community.Pages.Contains(rel),
                    community.RemovedBy.TryGetValue(rel, out var why) ? why : null))
                .ToList();

            return new Inputs(sources, pages,
                full.DefinedSymbols.Concat(ReleaseSymbols).ToList(),
                community.DefinedSymbols.Concat(ReleaseSymbols).ToList(),
                ReleaseSymbols);
        }

        internal sealed class Model
        {
            private readonly record struct Site(string Rel, int Position);

            private sealed class Decls
            {
                public readonly Dictionary<string, List<Site>> Types = new(StringComparer.Ordinal);
                public readonly Dictionary<string, List<Site>> Members = new(StringComparer.Ordinal);
            }

            private readonly Decls _full = new();
            private readonly Decls _community = new();
            private readonly Dictionary<string, Source> _sources = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, SyntaxTree> _communityTrees = new(StringComparer.OrdinalIgnoreCase);
            private readonly IReadOnlyList<Page> _pages;
            private readonly Dictionary<string, Page> _pageByType = new(StringComparer.Ordinal);

            internal Model(Inputs inputs)
            {
                _pages = inputs.Pages;
                foreach (var p in inputs.Pages) _pageByType.TryAdd(PageType(p.Rel), p);
                foreach (var s in inputs.Sources)
                {
                    _sources[s.Rel] = s;
                    if (s.IsTest)
                    {
                        var tree = Parse(s.Text, inputs.TestSymbols);
                        if (s.InFull) Collect(tree, s.Rel, _full);
                        if (s.InCommunity) { Collect(tree, s.Rel, _community); _communityTrees[s.Rel] = tree; }
                        continue;
                    }
                    if (s.InFull) Collect(Parse(s.Text, inputs.FullSymbols), s.Rel, _full);
                    if (s.InCommunity)
                    {
                        var tree = Parse(s.Text, inputs.CommunitySymbols);
                        Collect(tree, s.Rel, _community);
                        _communityTrees[s.Rel] = tree;
                    }
                }
            }

            private static SyntaxTree Parse(string text, IReadOnlyCollection<string> symbols) =>
                CSharpSyntaxTree.ParseText(text, CSharpParseOptions.Default
                    .WithLanguageVersion(LanguageVersion.Preview)
                    .WithPreprocessorSymbols(symbols));

            // ── Declarations from the syntax tree ───────────────────────────────────────────────────

            private static void Collect(SyntaxTree tree, string rel, Decls into) =>
                Walk(tree.GetRoot(), "", "", rel, into);

            private static void Add(Dictionary<string, List<Site>> map, string key, string rel, int position)
            {
                if (!map.TryGetValue(key, out var list)) map[key] = list = new List<Site>();
                list.Add(new Site(rel, position));
            }

            private static void Walk(SyntaxNode node, string ns, string type, string rel, Decls into)
            {
                foreach (var child in node.ChildNodes())
                {
                    switch (child)
                    {
                        case BaseNamespaceDeclarationSyntax n:
                            Walk(n, ns.Length == 0 ? n.Name.ToString() : ns + "." + n.Name, "", rel, into);
                            break;
                        case BaseTypeDeclarationSyntax t:
                        {
                            var name = type.Length > 0 ? type + "." + t.Identifier.Text
                                : ns.Length > 0 ? ns + "." + t.Identifier.Text : t.Identifier.Text;
                            Add(into.Types, name, rel, t.SpanStart);
                            if (t is TypeDeclarationSyntax { ParameterList: { } ps })
                                foreach (var p in ps.Parameters) Add(into.Members, name + "." + p.Identifier.Text, rel, p.SpanStart);
                            if (t is EnumDeclarationSyntax e)
                                foreach (var m in e.Members) Add(into.Members, name + "." + m.Identifier.Text, rel, m.SpanStart);
                            Walk(t, ns, name, rel, into);
                            break;
                        }
                        case DelegateDeclarationSyntax d:
                            Add(into.Types, type.Length > 0 ? type + "." + d.Identifier.Text
                                : ns.Length > 0 ? ns + "." + d.Identifier.Text : d.Identifier.Text, rel, d.SpanStart);
                            break;
                        case MethodDeclarationSyntax m when type.Length > 0:
                            Add(into.Members, type + "." + m.Identifier.Text, rel, m.SpanStart);
                            break;
                        case PropertyDeclarationSyntax p when type.Length > 0:
                            Add(into.Members, type + "." + p.Identifier.Text, rel, p.SpanStart);
                            break;
                        case EventDeclarationSyntax ev when type.Length > 0:
                            Add(into.Members, type + "." + ev.Identifier.Text, rel, ev.SpanStart);
                            break;
                        case IndexerDeclarationSyntax ix when type.Length > 0:
                            Add(into.Members, type + ".Item", rel, ix.SpanStart);
                            break;
                        case ConstructorDeclarationSyntax c when type.Length > 0:
                            Add(into.Members, type + (c.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor"), rel, c.SpanStart);
                            break;
                        case BaseFieldDeclarationSyntax f when type.Length > 0:
                            foreach (var v in f.Declaration.Variables) Add(into.Members, type + "." + v.Identifier.Text, rel, v.SpanStart);
                            break;
                    }
                }
            }

            // ── The verdict ─────────────────────────────────────────────────────────────────────────

            internal bool IsCompiledOut(string name, out string reason)
            {
                var n = (name ?? "").Trim().Replace('+', '.');
                if (n.Length == 0) { reason = "not excused: an empty name"; return false; }
                if (n.IndexOf('.') < 0) return BarePageIsOut(n, out reason);
                if (n.EndsWith(".*", StringComparison.Ordinal))
                {
                    var owner = n.Substring(0, n.Length - 2);
                    if (!IsKnownType(owner)) { reason = "not excused: the wildcard's type " + owner + " is declared in no source the full build compiles"; return false; }
                    var outNow = TypeIsOut(owner, out var why);
                    reason = outNow ? "every member of " + owner + ": " + why : why;
                    return outNow;
                }
                if (IsKnownType(n)) return TypeIsOut(n, out reason);
                var dot = n.LastIndexOf('.');
                return MemberIsOut(n.Substring(0, dot), n.Substring(dot + 1), out reason);
            }

            private bool IsKnownType(string type) =>
                _full.Types.ContainsKey(type) || _community.Types.ContainsKey(type) || PageNamed(type) is not null;

            private Page? PageNamed(string qualifiedType) =>
                _pageByType.TryGetValue(qualifiedType, out var p) ? p : null;

            private static string PageType(string rel) =>
                ProfileGateModel.QualifiedTypeNamesFromRemovedPages(new[] { rel }).Single();

            private bool BarePageIsOut(string name, out string reason)
            {
                var matches = _pages.Where(p => string.Equals(Path.GetFileNameWithoutExtension(p.Rel), name, StringComparison.Ordinal)).ToList();
                if (matches.Count != 1)
                {
                    reason = matches.Count == 0
                        ? "not excused: no .razor page is named " + name
                        : "not excused: the bare name " + name + " is ambiguous: " + string.Join(", ", matches.Select(p => p.Rel));
                    return false;
                }
                return TypeIsOut(PageType(matches[0].Rel), out reason);
            }

            private bool TypeIsOut(string type, out string reason)
            {
                if (PageNamed(type) is { } page)
                {
                    if (!page.InFull) { reason = "not excused: page " + page.Rel + " is removed from the full build too"; return false; }
                    if (page.InCommunity) { reason = "not excused: present in community: page " + page.Rel; return false; }
                    if (_community.Types.TryGetValue(type, out var behind))
                    {
                        reason = "not excused: present in community: declared in " + string.Join(", ", behind.Select(s => s.Rel).Distinct());
                        return false;
                    }
                    reason = "page " + page.Rel + " removed by " + (page.RemovedBy ?? "the community profile");
                    return true;
                }
                return OutByDeclarations(_full.Types, _community.Types, type, out reason);
            }

            private bool MemberIsOut(string owner, string member, out string reason)
            {
                if (PageNamed(owner) is { } page)
                {
                    if (TypeIsOut(owner, out var why)) { reason = "member not checked: page removed (" + why + ")"; return true; }
                    reason = "not excused: " + member + " is a member of page " + page.Rel
                        + ", which this rule does not prove compiled out (" + why + ")";
                    return false;
                }
                return OutByDeclarations(_full.Members, _community.Members, owner + "." + member, out reason);
            }

            private bool OutByDeclarations(Dictionary<string, List<Site>> full, Dictionary<string, List<Site>> community, string key, out string reason)
            {
                if (!full.TryGetValue(key, out var fullSites)) { reason = "not excused: " + key + " is declared in no source the full build compiles"; return false; }
                if (community.TryGetValue(key, out var kept))
                {
                    reason = "not excused: present in community: declared in " + string.Join(", ", kept.Select(s => s.Rel).Distinct());
                    return false;
                }
                reason = string.Join("; ", fullSites.Select(Why).Distinct());
                return true;
            }

            /// <summary>Why the declaration at <paramref name="site"/> is absent from community: its file's Remove, or
            /// the <c>#if</c> branch the community parse does not take.</summary>
            private string Why(Site site)
            {
                var src = _sources[site.Rel];
                if (!src.InCommunity) return (src.RemovedBy ?? "removed from the community build") + " removes " + site.Rel;
                return FenceAt(_communityTrees[site.Rel], site.Position) + " in " + site.Rel;
            }

            private static string FenceAt(SyntaxTree tree, int position)
            {
                var stack = new List<(DirectiveTriviaSyntax Branch, string IfText)>();
                // Every directive, in document order, active or not: each is a structured trivia of the tree.
                foreach (var trivia in tree.GetRoot().DescendantTrivia())
                {
                    if (!trivia.IsDirective || trivia.GetStructure() is not DirectiveTriviaSyntax d) continue;
                    if (d.SpanStart > position) break;
                    switch (d)
                    {
                        case IfDirectiveTriviaSyntax:
                            stack.Add((d, Text(d)));
                            break;
                        case ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax when stack.Count > 0:
                            stack[stack.Count - 1] = (d, stack[stack.Count - 1].IfText);
                            break;
                        case EndIfDirectiveTriviaSyntax when stack.Count > 0:
                            stack.RemoveAt(stack.Count - 1);
                            break;
                    }
                }
                foreach (var (branch, ifText) in stack)
                    if (branch is BranchingDirectiveTriviaSyntax { BranchTaken: false })
                        return branch is IfDirectiveTriviaSyntax ? Text(branch) : Text(branch) + " (of " + ifText + ")";
                return "not declared under the community symbols";
            }

            private static string Text(DirectiveTriviaSyntax d) => d.ToString().Trim();
        }
    }
}
