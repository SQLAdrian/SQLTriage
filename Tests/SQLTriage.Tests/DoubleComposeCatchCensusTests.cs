/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-RA (lane bundle-operator-error-text M1, 2026-11-14): a failure a page or component reports is composed ONCE, so
    /// one failure gives one sentence and one log reference. Until M1, Pages/ScheduledTasks.razor's deploy catch composed its
    /// exception with <c>SafeErrorText.For</c> for the journal AND handed the same exception to
    /// <c>Toast.ShowError(title, ex, ...)</c>, which composes and logs again: two log lines, two references, for one failure.
    /// The fix shape is ONE compose with an out-reference overload and <c>Toast.ShowLoggedError(title, ex, reference)</c>
    /// (ToastService; composes for the circuit, writes no log line).
    ///
    /// <para><b>The census (structure: a Roslyn syntax walk).</b> Every catch clause that declares a variable, in every .cs file
    /// under Pages/ and Components/ and every .razor file's @code blocks (ComposedTextNotRewrappedTests.Parse, which uses
    /// StateHasChangedOffDispatcherCensusTests' brace scan; Razor MARKUP is not parsed). A COMPOSER is a call whose argument is
    /// the catch variable itself: SafeErrorText.For / ForResult / ForOwnQuery / DetailFor / ForSharedStore, or
    /// ShowError / ShowWarning / ShowLoggedError / ShowLoggedWarning (a toast). A ShowLoggedError/ShowLoggedWarning whose
    /// reference argument is a variable another composer in the same catch declared with <c>out</c> is the fix shape (a reuse
    /// of that one reference) and does not count. A composer inside a lambda counts on its catch's path. Two composers are
    /// on ONE path unless they sit in mutually exclusive branches: the two arms of an if/else, of a ?: or of a ?? / ??=, or
    /// two sections of a switch statement or two arms of a switch expression. A catch with two composers on one path is red,
    /// unless it is listed in <see cref="ByDesign"/> with its reason; a catch whose composers are all exclusive is a
    /// branch catch, and <see cref="Branches"/> names every one (both tables are checked both ways: an entry the census no
    /// longer finds is stale).</para>
    ///
    /// <para><b>Declared blind spots.</b> Exclusive paths the syntax does not show (an early return between two composers:
    /// flagged, listed if by design); a composer called through a page's own helper method (the helper is a separate member);
    /// text a SERVICE already composed and passed to ShowErrorDetail or ComposeText (composed twice, class S9, critic C13:
    /// not seen here, filed as its own queue item); Razor markup expressions. Keys are "file | member | n", n the ordinal of
    /// the catch among that member's catches with two or more composers.</para>
    /// </summary>
    public sealed class DoubleComposeCatchCensusTests
    {
        private readonly ITestOutputHelper _out;
        public DoubleComposeCatchCensusTests(ITestOutputHelper output) => _out = output;

        private static readonly string Root = RawPassedScan.RepoRoot().FullName;

        private static readonly HashSet<string> SafeErrorTextComposers = new(StringComparer.Ordinal)
            { "For", "ForResult", "ForOwnQuery", "DetailFor", "ForSharedStore" };
        private static readonly HashSet<string> ToastComposers = new(StringComparer.Ordinal)
            { "ShowError", "ShowWarning", "ShowLoggedError", "ShowLoggedWarning" };

        /// <summary>Catches with two composers on one path that are right as they are, each with the reason.</summary>
        internal static readonly Dictionary<string, string> ByDesign = new(StringComparer.Ordinal)
        {
            ["Pages/EnvironmentView.razor | ExportPngAsync | 1"] =
                "by design (critic C12): ForResult logs once for the audit row; the page shows the desktop's full text through "
                + "For(ex, UserState, null), which has no logger and so writes no second log line, and only when ShowsFullText "
                + "(else the same ForResult sentence): one log line, one reference",
            ["Pages/BestPractice.razor | ExecuteScript | 1"] =
                "by design (critic C7, EnvironmentView's shape): ForResult logs once for the DDL journal's audit row; the page "
                + "line shows the desktop's full text through For(ex, UserState, null) (no logger, no second log line) only when "
                + "ShowsFullText, else the same journal text",
        };

        /// <summary>Catches whose composers all sit in mutually exclusive branches (one runs per failure): seen, not red.</summary>
        internal static readonly Dictionary<string, string> Branches = new(StringComparer.Ordinal)
        {
            ["Pages/Servers.razor | TestConnection | 1"] = "per-server catch: For (no FixHint) and DetailFor (beside the FixHint) in the two arms of a ?:",
            ["Pages/Servers.razor | TestConnection | 2"] = "outer catch: For and DetailFor in the two arms of a ?:",
            ["Components/Shared/ActivateFullAuditCard.razor | OnActivateClicked | 1"] = "if (activated) / else arms",
            ["Components/Shared/ActivateFullAuditCard.razor | OnInstallBundleClicked | 1"] = "if (installed) / else arms",
            ["Components/Shared/ActivateFullAuditCard.razor | OnDeactivateClicked | 1"] = "if / else arms",
        };

        internal sealed record Finding(string Key, string Location, bool OnePath, string Composers);

        internal static bool IsComposer(InvocationExpressionSyntax inv, string variable, out string name)
        {
            name = inv.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => "",
            };
            var receiver = (inv.Expression as MemberAccessExpressionSyntax)?.Expression.ToString() ?? "";
            var known = SafeErrorTextComposers.Contains(name) && receiver.Split('.').Last() == "SafeErrorText"
                        || ToastComposers.Contains(name);
            return known && inv.ArgumentList.Arguments.Any(a => a.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == variable);
        }

        /// <summary>The reference argument of a ShowLoggedError/ShowLoggedWarning call (named, else the third positional).</summary>
        private static string? ReferenceArgument(InvocationExpressionSyntax inv)
        {
            var args = inv.ArgumentList.Arguments;
            var named = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "reference");
            var arg = named ?? (args.Count > 2 && args[2].NameColon is null ? args[2] : null);
            return (arg?.Expression as IdentifierNameSyntax)?.Identifier.ValueText;
        }

        private static IEnumerable<string> OutVariables(InvocationExpressionSyntax inv)
            => inv.ArgumentList.Arguments.Where(a => a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)).Select(a => a.Expression switch
            {
                DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax d } => d.Identifier.ValueText,
                IdentifierNameSyntax id => id.Identifier.ValueText,
                _ => "",
            }).Where(n => n.Length > 0);

        /// <summary>True when the two nodes sit in mutually exclusive branches of their lowest common ancestor.</summary>
        internal static bool Exclusive(SyntaxNode a, SyntaxNode b)
        {
            var chainA = a.AncestorsAndSelf().ToList();
            var setB = b.AncestorsAndSelf().ToHashSet();
            var lcaIndex = chainA.FindIndex(n => setB.Contains(n));
            if (lcaIndex <= 0) return false;
            var lca = chainA[lcaIndex];
            var childA = chainA[lcaIndex - 1];
            var childB = b.AncestorsAndSelf().TakeWhile(n => n != lca).LastOrDefault();
            if (childB is null || childA == childB) return false;
            return lca switch
            {
                IfStatementSyntax ifs => (childA == ifs.Statement && childB == ifs.Else) || (childA == ifs.Else && childB == ifs.Statement),
                ConditionalExpressionSyntax c => (childA == c.WhenTrue && childB == c.WhenFalse) || (childA == c.WhenFalse && childB == c.WhenTrue),
                BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.CoalesceExpression) => true,
                AssignmentExpressionSyntax asg when asg.IsKind(SyntaxKind.CoalesceAssignmentExpression) => true,
                SwitchStatementSyntax => childA is SwitchSectionSyntax && childB is SwitchSectionSyntax,
                SwitchExpressionSyntax => childA is SwitchExpressionArmSyntax && childB is SwitchExpressionArmSyntax,
                _ => false,
            };
        }

        private static string MemberOf(SyntaxNode node)
        {
            foreach (var a in node.Ancestors())
            {
                switch (a)
                {
                    case MethodDeclarationSyntax m: return m.Identifier.ValueText;
                    case ConstructorDeclarationSyntax c: return c.Identifier.ValueText;
                    case PropertyDeclarationSyntax p: return p.Identifier.ValueText;
                    case AccessorDeclarationSyntax ac when ac.Parent?.Parent is PropertyDeclarationSyntax pp: return pp.Identifier.ValueText;
                }
            }
            return "(no member)";
        }

        /// <summary>Every catch in <paramref name="root"/> with two or more composers of its own variable.</summary>
        internal static List<Finding> Census(SyntaxNode root, string rel, int lineOffset)
        {
            var findings = new List<Finding>();
            var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var c in root.DescendantNodes().OfType<CatchClauseSyntax>())
            {
                var v = c.Declaration?.Identifier.ValueText;
                if (string.IsNullOrEmpty(v)) continue;
                var calls = new List<(InvocationExpressionSyntax Inv, string Name)>();
                foreach (var inv in c.Block.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    if (IsComposer(inv, v, out var name)) calls.Add((inv, name));
                var outs = calls.SelectMany(x => OutVariables(x.Inv)).ToHashSet(StringComparer.Ordinal);
                var counted = calls.Where(x => !(x.Name is "ShowLoggedError" or "ShowLoggedWarning"
                                                  && ReferenceArgument(x.Inv) is { } r && outs.Contains(r))).ToList();
                if (counted.Count < 2) continue;
                var onePath = false;
                for (var i = 0; i < counted.Count && !onePath; i++)
                    for (var j = i + 1; j < counted.Count && !onePath; j++)
                        if (!Exclusive(counted[i].Inv, counted[j].Inv)) onePath = true;
                var member = MemberOf(c);
                var mk = rel + " | " + member;
                ordinals[mk] = ordinals.TryGetValue(mk, out var n) ? n + 1 : 1;
                var line = c.GetLocation().GetLineSpan().StartLinePosition.Line + 1 - lineOffset;
                findings.Add(new Finding(mk + " | " + ordinals[mk], rel + ":" + line, onePath,
                    string.Join(", ", counted.Select(x => x.Name + "@" + (x.Inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1 - lineOffset)))));
            }
            return findings;
        }

        private static List<Finding> ScanRepo(out int filesWithCode)
        {
            var findings = new List<Finding>();
            filesWithCode = 0;
            foreach (var f in new[] { "Pages", "Components" }
                         .SelectMany(d => Directory.EnumerateFiles(Path.Combine(Root, d), "*.*", SearchOption.AllDirectories))
                         .Where(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var (root, blocks) = ComposedTextNotRewrappedTests.Parse(f);
                if (blocks > 0) filesWithCode++;
                var isRazor = f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
                findings.AddRange(Census(root, Path.GetRelativePath(Root, f).Replace('\\', '/'), isRazor ? 1 : 0));
            }
            return findings;
        }

        [Fact]
        public void No_page_or_component_catch_composes_its_exception_twice_on_one_path()
        {
            var findings = ScanRepo(out var withCode);
            foreach (var x in findings) _out.WriteLine((x.OnePath ? "ONE-PATH " : "BRANCHES ") + x.Key + "  @" + x.Location + "  [" + x.Composers + "]");
            withCode.Should().BeGreaterThan(100, "the census must read the pages' and components' code, or it passes over nothing");

            var unlisted = findings.Where(x => x.OnePath && !ByDesign.ContainsKey(x.Key)).Select(x => x.Key + " @" + x.Location + " [" + x.Composers + "]").ToList();
            unlisted.Should().BeEmpty("one failure must give one sentence and one log reference (INV-RA): compose once with an "
                + "out-reference overload (SafeErrorText.For(ex, UserState, Logger, out var reference) or ForResult(ex, Logger, out "
                + "var reference)) and toast with Toast.ShowLoggedError(title, ex, reference), or list the catch in ByDesign with "
                + "its reason: " + string.Join(" | ", unlisted));

            var staleByDesign = ByDesign.Keys.Where(k => !findings.Any(x => x.OnePath && x.Key == k)).ToList();
            staleByDesign.Should().BeEmpty("a ByDesign entry the census no longer finds as a one-path double compose is stale: " + string.Join(" | ", staleByDesign));
            var branchKeys = findings.Where(x => !x.OnePath).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            branchKeys.Except(Branches.Keys).Should().BeEmpty("a new branch catch is named in Branches (seen, so a change to its shape is noticed)");
            Branches.Keys.Except(branchKeys).Should().BeEmpty("a Branches entry the census no longer finds as a branch catch is stale");
        }

        [Fact]
        public void Specimens_prove_the_census_flags_each_double_shape_and_passes_each_single_one()
        {
            static List<Finding> Run(string body)
                => Census(CSharpSyntaxTree.ParseText("class P { async System.Threading.Tasks.Task M() { " + body + " } }",
                    DdlHoleProvenance.ParseOptions).GetRoot(), "specimen", 0);

            // S1: the ScheduledTasks shape (RED at the base).
            Run("try { } catch (Exception ex) { var e = SafeErrorText.For(ex, UserState, Logger); Toast.ShowError(\"T\", ex, context: e); }")
                .Should().ContainSingle(x => x.OnePath, "S1: For + ShowError(ex) on one path");
            // S7: a warning toast is a composer too.
            Run("try { } catch (Exception ex) { _f = SafeErrorText.ForResult(ex, Logger); Toast.ShowWarning(\"T\", ex); }")
                .Should().ContainSingle(x => x.OnePath, "S7");
            // A composer in a lambda counts on its catch's path.
            Run("try { } catch (Exception ex) { _f = SafeErrorText.For(ex, U, L); Notify(() => Toast.ShowError(\"T\", ex)); }")
                .Should().ContainSingle(x => x.OnePath, "lambda");
            // ShowLoggedError with a reference NOT from this catch's out variable is a second compose.
            Run("try { } catch (Exception ex) { _f = SafeErrorText.For(ex, U, L); Toast.ShowLoggedError(\"T\", ex, SafeErrorText.NewReference()); }")
                .Should().ContainSingle(x => x.OnePath, "a fresh reference is not the reuse shape");

            // S2: exclusive branches (if/else, ?:, ??, switch).
            Run("try { } catch (Exception ex) { if (a) _f = SafeErrorText.For(ex, U, L); else Toast.ShowError(\"T\", ex); }")
                .Should().ContainSingle(x => !x.OnePath, "S2 if/else");
            Run("try { } catch (Exception ex) { _f = h is null ? SafeErrorText.For(ex, U, L) : SafeErrorText.DetailFor(ex, U, L); }")
                .Should().ContainSingle(x => !x.OnePath, "S2 ?:");
            Run("try { } catch (Exception ex) { switch (k) { case 1: Toast.ShowError(\"T\", ex); break; default: _f = SafeErrorText.For(ex, U, L); break; } }")
                .Should().ContainSingle(x => !x.OnePath, "S2 switch");
            // S6: the fix shape (one compose, its reference reused) is not a finding at all.
            Run("try { } catch (Exception ex) { _f = SafeErrorText.ForResult(ex, Logger, out var reference); Toast.ShowLoggedError(\"T\", ex, reference, context: \"c\"); }")
                .Should().BeEmpty("S6: one compose and a reuse of its reference");
            // S3: a nested catch composing its own variable; S4: a composer on a different exception.
            Run("try { } catch (Exception ex) { _f = SafeErrorText.For(ex, U, L); try { } catch (Exception ex2) { Toast.ShowError(\"T\", ex2); } }")
                .Should().BeEmpty("S3: one composer per catch variable");
            Run("try { } catch (Exception ex) { _f = SafeErrorText.For(ex, U, L); Toast.ShowError(\"T\", other); }")
                .Should().BeEmpty("S4: a different exception");
        }
    }
}
