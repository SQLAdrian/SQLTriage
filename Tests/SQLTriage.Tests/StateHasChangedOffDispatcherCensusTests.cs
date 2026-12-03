/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Structural Roslyn census for lane shc-off-dispatcher (INV-1, INV-2):
    /// code that runs on a thread-pool thread via <c>Task.Run(...)</c> in any page or component
    /// (<c>Pages/</c> and <c>Components/</c>, both <c>*.razor.cs</c> and every <c>@code { ... }</c> block
    /// of <c>*.razor</c>) never calls <c>StateHasChanged()</c> directly; it hops through
    /// <c>InvokeAsync(StateHasChanged)</c> or <c>InvokeAsync(() =&gt; { ...; StateHasChanged(); })</c>.
    ///
    /// <para><b>Scope of INV-1.</b> An INV-1 body is (a) the body of an anonymous function passed directly
    /// to <c>Task.Run(...)</c>, or (b) the body of a method of the same component class passed to
    /// <c>Task.Run</c> as a method group (for example <c>Task.Run(RefreshCacheMetrics)</c>), including
    /// nested lambdas inside that body. Other off-thread entry points (timers, <c>ContinueWith</c>,
    /// event handlers on injected singletons) are outside INV-1.</para>
    /// </summary>
    public class StateHasChangedOffDispatcherCensusTests
    {
        private readonly ITestOutputHelper _out;

        public StateHasChangedOffDispatcherCensusTests(ITestOutputHelper output) => _out = output;

        internal static readonly string[] ScanRoots = { "Pages", "Components" };

        private static readonly TimeSpan RegexBudget = TimeSpan.FromSeconds(2);

        private static readonly Regex CodeBlockHeader =
            new(@"@code\s*\{", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexBudget);

        private static readonly Regex TaskRunTextPattern =
            new(@"\bTask\s*\.\s*Run\s*(?:<[^>;()]+>)?\s*\(", RegexOptions.Compiled, RegexBudget);

        /// <summary>
        /// Reviewed debt list of INV-1 offenders (Path, MemberName, one-line Reason, OwningLane or "fix later").
        /// Empty at tip: Settings is fixed and no other INV-1 body calls bare StateHasChanged.
        /// </summary>
        public sealed record DebtEntry(string Path, string MemberName, string Reason, string Owner);

        public static readonly DebtEntry[] Debt = Array.Empty<DebtEntry>();

        /// <summary>
        /// Reviewed list of files whose <c>@code</c> interior carries Razor markup that Roslyn's C# parser
        /// cannot parse without the Razor compiler (batch-12 gate finding S1 class fix). Asserted as an exact
        /// path-set match against <see cref="CensusSnapshot.ParseErrorFiles"/> so any new unparsable file goes
        /// red and any file whose <c>@code</c> markup is extracted out must be removed from this list.
        /// </summary>
        public sealed record UnparsedFileEntry(string Path, string Reason);

        public static readonly UnparsedFileEntry[] KnownUnparsedFiles =
        {
            new(
                "Components/Layout/MainLayout.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls (C26 syntax=0, text=0)"),
            new(
                "Components/Shared/PanelEditorModal.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 2 Task.Run lambdas (:446, :530, above markup so also parsed; C26 syntax=2, text=2), 0 StateHasChanged calls inside either"),
            new(
                "Components/Shared/SectionEditorModal.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls and 0 StateHasChanged calls"),
            new(
                "Pages/BaselineProgress.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls and 0 StateHasChanged calls"),
            new(
                "Pages/Checks.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls and 0 StateHasChanged calls"),
            new(
                "Pages/ComplianceTree.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls (C26 syntax=0, text=0)"),
            new(
                "Pages/ServerConfiguration.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls (C26 syntax=0, text=0)"),
            new(
                "Pages/TopQueries.razor",
                "Razor markup inside @code; Roslyn cannot parse it; INV-1 Task.Run bodies hand-checked in lane server-changed-unsubscribe: 0 Task.Run calls (C26 syntax=0, text=0)"),
        };

        internal sealed record Inv1Body(
            string Path,
            int Line,
            string KindOrMethod,
            string EnclosingMember,
            int OffenderCount);

        internal sealed record Offender(
            string Path,
            int Line,
            string MemberName,
            string BodyKind,
            string CallText);

        internal sealed record RazorBlockMismatch(string Path, int ExpectedBlocks, int ExtractedBlocks);

        internal sealed record TaskRunCountMismatch(string Path, int SyntaxCount, int TextCount);

        internal sealed record ParseErrorFile(string Path, int ErrorCount, string FirstError);

        internal sealed record CensusSnapshot(
            int ScannedRazorFiles,
            int ScannedRazorCsFiles,
            IReadOnlyList<Inv1Body> Bodies,
            IReadOnlyList<Offender> Offenders,
            IReadOnlyList<RazorBlockMismatch> RazorBlockMismatches,
            IReadOnlyList<TaskRunCountMismatch> TaskRunMismatches,
            IReadOnlyList<ParseErrorFile> ParseErrorFiles);

        internal sealed record ParsedFile(
            string RelPath,
            string ComponentStem,
            bool IsRazor,
            SyntaxTree? Tree,
            SyntaxNode? Root);

        private static readonly Lazy<CensusSnapshot> CachedSnapshot = new(BuildSnapshot);

        private static bool HasBuildOutputSegment(string fullPath, string rootFullName)
        {
            var rel = Path.GetRelativePath(rootFullName, fullPath);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Any(p =>
                string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
        }

        private static string GetComponentStem(string relPath)
        {
            if (relPath.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase))
                return relPath[..^".razor.cs".Length];
            if (relPath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                return relPath[..^".razor".Length];
            return relPath;
        }

        /// <summary>
        /// Replaces C# and Razor comments (<c>//</c>, <c>/* ... */</c>, <c>@* ... *@</c>) with spaces while
        /// preserving every newline and character index, mirroring <see cref="RawPassedScan.StripComments"/>
        /// so a brace inside a comment (such as <c>Pages/Guide.razor:417</c>) never skews brace matching.
        /// </summary>
        internal static string BlankCommentsPreservingOffsets(string norm, bool isRazor)
        {
            var chars = norm.ToCharArray();
            var inBlockComment = false;
            var inRazorComment = false;
            var inString = false;
            var inChar = false;
            var n = chars.Length;
            var i = 0;

            while (i < n)
            {
                var c = chars[i];
                if (c == '\n')
                {
                    inString = false;
                    inChar = false;
                    i++;
                    continue;
                }

                if (inRazorComment)
                {
                    if (c == '*' && i + 1 < n && chars[i + 1] == '@')
                    {
                        chars[i] = ' ';
                        chars[i + 1] = ' ';
                        inRazorComment = false;
                        i += 2;
                        continue;
                    }
                    chars[i] = ' ';
                    i++;
                    continue;
                }

                if (inBlockComment)
                {
                    if (c == '*' && i + 1 < n && chars[i + 1] == '/')
                    {
                        chars[i] = ' ';
                        chars[i + 1] = ' ';
                        inBlockComment = false;
                        i += 2;
                        continue;
                    }
                    chars[i] = ' ';
                    i++;
                    continue;
                }

                if (inString || inChar)
                {
                    if (c == '\\' && i + 1 < n && chars[i + 1] != '\n')
                    {
                        i += 2;
                        continue;
                    }
                    if (inString && c == '"') inString = false;
                    else if (inChar && c == '\'') inChar = false;
                    i++;
                    continue;
                }

                if (isRazor && c == '@' && i + 1 < n && chars[i + 1] == '*')
                {
                    chars[i] = ' ';
                    chars[i + 1] = ' ';
                    inRazorComment = true;
                    i += 2;
                    continue;
                }

                if (c == '/' && i + 1 < n && chars[i + 1] == '/')
                {
                    while (i < n && chars[i] != '\n')
                    {
                        chars[i] = ' ';
                        i++;
                    }
                    continue;
                }

                if (c == '/' && i + 1 < n && chars[i + 1] == '*')
                {
                    chars[i] = ' ';
                    chars[i + 1] = ' ';
                    inBlockComment = true;
                    i += 2;
                    continue;
                }

                if (c == '"') { inString = true; i++; continue; }
                if (c == '\'') { inChar = true; i++; continue; }

                i++;
            }

            return new string(chars);
        }

        /// <summary>
        /// Extracts every <c>@code { ... }</c> block in <paramref name="norm"/> by brace depth (C22),
        /// returning the index of the opening <c>{</c> and the index one past the matching <c>}</c>.
        /// </summary>
        internal static List<(int OpenBrace, int CloseBraceExclusive)> ExtractRazorCodeBlocks(string norm)
        {
            var masked = BlankCommentsPreservingOffsets(norm, isRazor: true);
            var blocks = new List<(int OpenBrace, int CloseBraceExclusive)>();
            var searchFrom = 0;

            while (searchFrom < masked.Length)
            {
                var start = CodeBlockHeader.Match(masked, searchFrom);
                if (!start.Success) break;

                var openBrace = start.Index + start.Length - 1;
                var depth = 0;
                var closedEnd = -1;
                for (var p = openBrace; p < masked.Length; p++)
                {
                    if (masked[p] == '{') depth++;
                    else if (masked[p] == '}' && --depth == 0)
                    {
                        closedEnd = p + 1;
                        break;
                    }
                }

                if (closedEnd < 0)
                    break;

                blocks.Add((openBrace, closedEnd));
                searchFrom = closedEnd;
            }

            return blocks;
        }

        internal static string BuildLinePreservingRazorInterior(
            string norm,
            IReadOnlyList<(int OpenBrace, int CloseBraceExclusive)> blocks)
        {
            var chars = new char[norm.Length];
            for (var i = 0; i < norm.Length; i++)
                chars[i] = norm[i] == '\n' ? '\n' : ' ';

            foreach (var (openBrace, closeBraceExclusive) in blocks)
            {
                for (var k = openBrace + 1; k < closeBraceExclusive - 1; k++)
                    chars[k] = norm[k];
            }

            return new string(chars);
        }

        private static int LineInSource(SyntaxNode node, bool isRazor) =>
            node.GetLocation().GetLineSpan().StartLinePosition.Line + (isRazor ? 0 : 1);

        internal static bool IsTaskRunInvocation(InvocationExpressionSyntax inv)
        {
            if (inv.Expression is not MemberAccessExpressionSyntax ma)
                return false;
            if (ma.Name.Identifier.ValueText != "Run")
                return false;

            return ma.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText == "Task",
                MemberAccessExpressionSyntax target => target.Name.Identifier.ValueText == "Task",
                _ => false,
            };
        }

        internal static bool IsStateHasChangedInvocation(InvocationExpressionSyntax inv)
        {
            return inv.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText == "StateHasChanged",
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: var name } =>
                    name.Identifier.ValueText == "StateHasChanged",
                _ => false,
            };
        }

        internal static bool IsInvokeAsyncInvocation(InvocationExpressionSyntax inv)
        {
            return inv.Expression switch
            {
                SimpleNameSyntax s => s.Identifier.ValueText == "InvokeAsync",
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax, Name: var name } =>
                    name.Identifier.ValueText == "InvokeAsync",
                _ => false,
            };
        }

        private static ExpressionSyntax UnwrapDelegateArgument(ExpressionSyntax expr)
        {
            while (true)
            {
                if (expr is ParenthesizedExpressionSyntax paren)
                {
                    expr = paren.Expression;
                    continue;
                }
                if (expr is CastExpressionSyntax cast)
                {
                    expr = cast.Expression;
                    continue;
                }
                return expr;
            }
        }

        private static ExpressionSyntax? FirstWorkArgument(InvocationExpressionSyntax taskRunCall)
        {
            var args = taskRunCall.ArgumentList.Arguments;
            if (args.Count == 0) return null;

            foreach (var arg in args)
            {
                if (arg.NameColon is { Name.Identifier.ValueText: "function" or "action" })
                    return UnwrapDelegateArgument(arg.Expression);
            }

            return UnwrapDelegateArgument(args[0].Expression);
        }

        private static bool TryGetSameClassMethodGroupName(ExpressionSyntax expr, out string methodName)
        {
            switch (expr)
            {
                case IdentifierNameSyntax id:
                    methodName = id.Identifier.ValueText;
                    return true;
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: var name }:
                    methodName = name.Identifier.ValueText;
                    return true;
                default:
                    methodName = string.Empty;
                    return false;
            }
        }

        private static string EnclosingMemberName(SyntaxNode node)
        {
            foreach (var anc in node.AncestorsAndSelf())
            {
                switch (anc)
                {
                    case MethodDeclarationSyntax m:
                        return m.Identifier.ValueText;
                    case PropertyDeclarationSyntax p:
                        return p.Identifier.ValueText;
                    case ConstructorDeclarationSyntax c:
                        return c.Identifier.ValueText;
                }
            }
            return "<top>";
        }

        /// <summary>
        /// True when <paramref name="shcCall"/> sits anywhere inside an argument of a component
        /// <c>InvokeAsync(...)</c> call within <paramref name="bodyRoot"/>, with no intervening nested
        /// <c>Task.Run(...)</c> lambda hopping back off the dispatcher (INV-2, C24).
        /// </summary>
        internal static bool IsGuardedByInvokeAsync(InvocationExpressionSyntax shcCall, SyntaxNode bodyRoot)
        {
            var cur = shcCall.Parent;
            while (cur != null && cur != bodyRoot)
            {
                if (cur is AnonymousFunctionExpressionSyntax innerAnon &&
                    innerAnon.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax nestedCall } } &&
                    IsTaskRunInvocation(nestedCall))
                {
                    return false;
                }

                if (cur is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invokeCall } } &&
                    IsInvokeAsyncInvocation(invokeCall))
                {
                    return true;
                }

                cur = cur.Parent;
            }

            return false;
        }

        private static List<InvocationExpressionSyntax> FindUnwrappedStateHasChangedCalls(SyntaxNode bodyRoot)
        {
            var hits = new List<InvocationExpressionSyntax>();
            foreach (var inv in bodyRoot.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (!IsStateHasChangedInvocation(inv))
                    continue;
                if (IsGuardedByInvokeAsync(inv, bodyRoot))
                    continue;
                hits.Add(inv);
            }
            return hits;
        }

        internal static (List<Inv1Body> Bodies, List<Offender> Offenders) AnalyzeParsedFiles(
            IReadOnlyList<ParsedFile> parsedFiles)
        {
            var byStem = parsedFiles
                .GroupBy(f => f.ComponentStem, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var bodies = new List<Inv1Body>();
            var offenders = new List<Offender>();
            var seenMethodBodies = new HashSet<(string Path, int SpanStart)>();

            foreach (var pf in parsedFiles)
            {
                if (pf.Root is null) continue;

                var taskRuns = pf.Root
                    .DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Where(IsTaskRunInvocation)
                    .ToList();

                foreach (var tr in taskRuns)
                {
                    var workExpr = FirstWorkArgument(tr);
                    if (workExpr is null) continue;

                    if (workExpr is AnonymousFunctionExpressionSyntax anon)
                    {
                        var bodyLine = LineInSource(tr, pf.IsRazor);
                        var enclosing = EnclosingMemberName(tr);
                        var badCalls = FindUnwrappedStateHasChangedCalls(anon);
                        bodies.Add(new Inv1Body(pf.RelPath, bodyLine, "lambda", enclosing, badCalls.Count));

                        foreach (var bad in badCalls)
                        {
                            var badLine = LineInSource(bad, pf.IsRazor);
                            offenders.Add(new Offender(pf.RelPath, badLine, enclosing, "lambda", bad.ToString().Trim()));
                        }
                    }
                    else if (TryGetSameClassMethodGroupName(workExpr, out var methodName))
                    {
                        var groupFiles = byStem[pf.ComponentStem];
                        foreach (var targetFile in groupFiles)
                        {
                            if (targetFile.Root is null) continue;
                            var methods = targetFile.Root
                                .DescendantNodes()
                                .OfType<MethodDeclarationSyntax>()
                                .Where(m => m.Identifier.ValueText == methodName);

                            foreach (var method in methods)
                            {
                                var bodyNode = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                                if (bodyNode is null) continue;
                                if (!seenMethodBodies.Add((targetFile.RelPath, method.SpanStart)))
                                    continue;

                                var methodLine = LineInSource(method, targetFile.IsRazor);
                                var badCalls = FindUnwrappedStateHasChangedCalls(bodyNode);
                                bodies.Add(new Inv1Body(
                                    targetFile.RelPath,
                                    methodLine,
                                    methodName,
                                    methodName,
                                    badCalls.Count));

                                foreach (var bad in badCalls)
                                {
                                    var badLine = LineInSource(bad, targetFile.IsRazor);
                                    offenders.Add(new Offender(
                                        targetFile.RelPath,
                                        badLine,
                                        methodName,
                                        methodName,
                                        bad.ToString().Trim()));
                                }
                            }
                        }
                    }
                }
            }

            bodies = bodies
                .OrderBy(b => b.Path, StringComparer.Ordinal)
                .ThenBy(b => b.Line)
                .ToList();

            offenders = offenders
                .OrderBy(o => o.Path, StringComparer.Ordinal)
                .ThenBy(o => o.Line)
                .ToList();

            return (bodies, offenders);
        }

        private static CensusSnapshot BuildSnapshot()
        {
            var root = RawPassedScan.RepoRoot();
            var rootFull = root.FullName;

            var razorFiles = new List<string>();
            var razorCsFiles = new List<string>();

            foreach (var relRoot in ScanRoots)
            {
                var dirPath = Path.Combine(rootFull, relRoot);
                Assert.True(Directory.Exists(dirPath), $"Expected scan root '{relRoot}' to exist at {dirPath}");

                foreach (var f in Directory.EnumerateFiles(dirPath, "*.*", SearchOption.AllDirectories))
                {
                    if (HasBuildOutputSegment(f, rootFull)) continue;
                    if (f.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase))
                        razorCsFiles.Add(f);
                    else if (f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                        razorFiles.Add(f);
                }
            }

            razorFiles = razorFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.Ordinal).ToList();
            razorCsFiles = razorCsFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.Ordinal).ToList();

            var parsedFiles = new List<ParsedFile>();
            var razorBlockMismatches = new List<RazorBlockMismatch>();
            var taskRunMismatches = new List<TaskRunCountMismatch>();
            var parseErrorFiles = new List<ParseErrorFile>();

            foreach (var file in razorCsFiles)
            {
                var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                var norm = File.ReadAllText(file).Replace("\r\n", "\n");
                var tree = CSharpSyntaxTree.ParseText(norm, DdlHoleProvenance.ParseOptions, file);
                var syntaxRoot = tree.GetRoot();

                var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                if (errors.Count > 0)
                    parseErrorFiles.Add(new ParseErrorFile(rel, errors.Count, errors[0].GetMessage()));

                var syntaxTaskRuns = syntaxRoot.DescendantNodes().OfType<InvocationExpressionSyntax>().Count(IsTaskRunInvocation);
                var stripped = BlankCommentsPreservingOffsets(norm, isRazor: false);
                var textTaskRuns = TaskRunTextPattern.Matches(stripped).Count;
                if (syntaxTaskRuns != textTaskRuns)
                    taskRunMismatches.Add(new TaskRunCountMismatch(rel, syntaxTaskRuns, textTaskRuns));

                parsedFiles.Add(new ParsedFile(rel, GetComponentStem(rel), IsRazor: false, tree, syntaxRoot));
            }

            foreach (var file in razorFiles)
            {
                var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                var norm = File.ReadAllText(file).Replace("\r\n", "\n");

                var expectedBlocks = CodeBlockHeader.Matches(norm).Count;
                var blocks = ExtractRazorCodeBlocks(norm);
                if (blocks.Count != expectedBlocks)
                    razorBlockMismatches.Add(new RazorBlockMismatch(rel, expectedBlocks, blocks.Count));

                if (blocks.Count == 0)
                {
                    parsedFiles.Add(new ParsedFile(rel, GetComponentStem(rel), IsRazor: true, null, null));
                    continue;
                }

                var interior = BuildLinePreservingRazorInterior(norm, blocks);
                var syntheticCSharp = "partial class __RazorComponent {\n" + interior + "\n}";
                var tree = CSharpSyntaxTree.ParseText(syntheticCSharp, DdlHoleProvenance.ParseOptions, file);
                var syntaxRoot = tree.GetRoot();

                var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                if (errors.Count > 0)
                    parseErrorFiles.Add(new ParseErrorFile(rel, errors.Count, errors[0].GetMessage()));

                var syntaxTaskRuns = syntaxRoot.DescendantNodes().OfType<InvocationExpressionSyntax>().Count(IsTaskRunInvocation);
                var stripped = BlankCommentsPreservingOffsets(interior, isRazor: true);
                var textTaskRuns = TaskRunTextPattern.Matches(stripped).Count;
                if (syntaxTaskRuns != textTaskRuns)
                    taskRunMismatches.Add(new TaskRunCountMismatch(rel, syntaxTaskRuns, textTaskRuns));

                parsedFiles.Add(new ParsedFile(rel, GetComponentStem(rel), IsRazor: true, tree, syntaxRoot));
            }

            var (bodies, offenders) = AnalyzeParsedFiles(parsedFiles);

            return new CensusSnapshot(
                razorFiles.Count,
                razorCsFiles.Count,
                bodies,
                offenders,
                razorBlockMismatches,
                taskRunMismatches,
                parseErrorFiles);
        }

        [Fact]
        public void No_Off_Dispatcher_TaskRun_Body_Calls_Bare_StateHasChanged_Outside_Reviewed_Debt()
        {
            var snap = CachedSnapshot.Value;

            _out.WriteLine($"Scanned {snap.ScannedRazorFiles} .razor files and {snap.ScannedRazorCsFiles} .razor.cs files.");

            foreach (var pe in snap.ParseErrorFiles)
                _out.WriteLine($"parse-errors: {pe.Path} ({pe.ErrorCount}: {pe.FirstError})");

            var blankKnownUnparsed = KnownUnparsedFiles
                .Where(k => string.IsNullOrWhiteSpace(k.Path) || string.IsNullOrWhiteSpace(k.Reason))
                .Select(k => k.Path ?? "<null>")
                .ToList();
            Assert.True(blankKnownUnparsed.Count == 0, "KnownUnparsedFiles entries with blank fields: " + string.Join(", ", blankKnownUnparsed));

            var duplicateKnownUnparsed = KnownUnparsedFiles
                .GroupBy(k => k.Path, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            Assert.True(duplicateKnownUnparsed.Count == 0, "Duplicate KnownUnparsedFiles entries: " + string.Join(", ", duplicateKnownUnparsed));

            var knownUnparsedPaths = new HashSet<string>(KnownUnparsedFiles.Select(k => k.Path), StringComparer.Ordinal);
            var actualParseErrorPaths = new HashSet<string>(snap.ParseErrorFiles.Select(pe => pe.Path), StringComparer.Ordinal);

            var unexpectedParseErrors = snap.ParseErrorFiles
                .Where(pe => !knownUnparsedPaths.Contains(pe.Path))
                .Select(pe => $"  {pe.Path} ({pe.ErrorCount}: {pe.FirstError})")
                .ToList();

            var staleKnownUnparsed = KnownUnparsedFiles
                .Where(k => !actualParseErrorPaths.Contains(k.Path))
                .Select(k => $"  {k.Path} ({k.Reason})")
                .ToList();

            Assert.True(
                unexpectedParseErrors.Count == 0 && staleKnownUnparsed.Count == 0,
                "StateHasChangedOffDispatcherCensusTests ParseErrorFiles set did not equal KnownUnparsedFiles.\n" +
                (unexpectedParseErrors.Count > 0
                    ? "New unparsable file(s) not in KnownUnparsedFiles:\n" + string.Join("\n", unexpectedParseErrors) + "\n"
                    : "") +
                (staleKnownUnparsed.Count > 0
                    ? "Stale KnownUnparsedFiles entry(ies) with 0 parse errors (remove from KnownUnparsedFiles):\n" + string.Join("\n", staleKnownUnparsed)
                    : ""));

            Assert.True(
                snap.RazorBlockMismatches.Count == 0,
                "C22 failed: extracted @code block count did not equal @code\\s*\\{ count in:\n" +
                string.Join("\n", snap.RazorBlockMismatches.Select(m => $"  {m.Path}: expected {m.ExpectedBlocks}, extracted {m.ExtractedBlocks}")));

            Assert.True(
                snap.TaskRunMismatches.Count == 0,
                "C26 failed: syntax-tree Task.Run( count did not equal comment-stripped text Task.Run( count in:\n" +
                string.Join("\n", snap.TaskRunMismatches.Select(m => $"  {m.Path}: syntax={m.SyntaxCount}, text={m.TextCount}")));

            foreach (var body in snap.Bodies)
                _out.WriteLine($"{body.Path}:{body.Line} {body.KindOrMethod}");

            foreach (var offender in snap.Offenders)
                _out.WriteLine($"OFFENDER {offender.Path}:{offender.Line} {offender.MemberName} ({offender.BodyKind}): {offender.CallText}");

            Assert.True(
                snap.Bodies.Count >= 10,
                $"Expected at least 10 INV-1 Task.Run bodies across Pages/ and Components/, but found {snap.Bodies.Count}.");

            var settingsBody = snap.Bodies.SingleOrDefault(b =>
                b.Path == "Pages/Settings.razor.cs" && b.KindOrMethod == "RefreshCacheMetrics");
            Assert.NotNull(settingsBody);
            Assert.True(
                settingsBody!.OffenderCount == 0,
                $"Expected Pages/Settings.razor.cs RefreshCacheMetrics to have 0 bare StateHasChanged() offenders, but found {settingsBody.OffenderCount}.");

            var blankDebt = Debt
                .Where(d => string.IsNullOrWhiteSpace(d.Path)
                         || string.IsNullOrWhiteSpace(d.MemberName)
                         || string.IsNullOrWhiteSpace(d.Reason)
                         || string.IsNullOrWhiteSpace(d.Owner))
                .Select(d => $"{d.Path}:{d.MemberName}")
                .ToList();
            Assert.True(blankDebt.Count == 0, "Debt entries with blank fields: " + string.Join(", ", blankDebt));

            var duplicateDebt = Debt
                .GroupBy(d => (d.Path, d.MemberName))
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key.Path}:{g.Key.MemberName}")
                .ToList();
            Assert.True(duplicateDebt.Count == 0, "Duplicate Debt entries: " + string.Join(", ", duplicateDebt));

            var debtKeys = new HashSet<(string Path, string MemberName)>(Debt.Select(d => (d.Path, d.MemberName)));
            var actualKeys = new HashSet<(string Path, string MemberName)>(snap.Offenders.Select(o => (o.Path, o.MemberName)));

            var unreviewed = snap.Offenders
                .Where(o => !debtKeys.Contains((o.Path, o.MemberName)))
                .Select(o => $"  {o.Path}:{o.Line} {o.MemberName} ({o.BodyKind}) -> {o.CallText}")
                .ToList();

            var staleDebt = Debt
                .Where(d => !actualKeys.Contains((d.Path, d.MemberName)))
                .Select(d => $"  {d.Path} {d.MemberName} ({d.Owner}: {d.Reason})")
                .ToList();

            Assert.True(
                unreviewed.Count == 0 && staleDebt.Count == 0,
                "INV-1/INV-2 StateHasChangedOffDispatcherCensusTests failed.\n" +
                (unreviewed.Count > 0
                    ? "Bare StateHasChanged() off-dispatcher offender(s) not in Debt (use await InvokeAsync(StateHasChanged)):\n" + string.Join("\n", unreviewed) + "\n"
                    : "") +
                (staleDebt.Count > 0
                    ? "Stale Debt entry(ies) with 0 offenders (remove from Debt):\n" + string.Join("\n", staleDebt)
                    : ""));
        }

        [Fact]
        public void Settings_RefreshCacheMetrics_Carries_Census_Comment_Above_Declaration()
        {
            var settingsFile = Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Settings.razor.cs");
            Assert.True(File.Exists(settingsFile), $"Missing {settingsFile}");

            var lines = File.ReadAllLines(settingsFile);
            var declIndex = Array.FindIndex(lines, l => l.Contains("Task RefreshCacheMetrics()", StringComparison.Ordinal));
            Assert.True(declIndex > 0, "Could not locate RefreshCacheMetrics declaration in Pages/Settings.razor.cs.");

            var commentAbove = lines[declIndex - 1].Trim();
            Assert.True(
                commentAbove.StartsWith("//", StringComparison.Ordinal) &&
                commentAbove.Contains(nameof(StateHasChangedOffDispatcherCensusTests), StringComparison.Ordinal),
                $"Expected one-line comment above RefreshCacheMetrics naming {nameof(StateHasChangedOffDispatcherCensusTests)}, found: '{commentAbove}'");
        }

        [Fact]
        public void Analyzer_SelfTest_Detects_Bare_Calls_And_Accepts_InvokeAsync_Forms()
        {
            const string sample = @"
using System.Threading.Tasks;
class SamplePage
{
    void Entry()
    {
        _ = Task.Run(() => StateHasChanged());
        _ = Task.Run(() => { this.StateHasChanged(); });
        _ = Task.Run(BackgroundMethod);
        _ = Task.Run(async () => await InvokeAsync(StateHasChanged));
        _ = Task.Run(async () => await InvokeAsync(() => { var x = 1; StateHasChanged(); }));
        _ = InvokeAsync(() => Task.Run(() => StateHasChanged()));
    }

    async Task BackgroundMethod()
    {
        StateHasChanged();
        var nested = () => { StateHasChanged(); };
        await InvokeAsync(() => StateHasChanged());
    }

    void StateHasChanged() { }
    Task InvokeAsync(System.Action a) => Task.CompletedTask;
}";
            var tree = CSharpSyntaxTree.ParseText(sample, DdlHoleProvenance.ParseOptions, "Pages/Sample.razor.cs");
            var parsed = new List<ParsedFile>
            {
                new("Pages/Sample.razor.cs", "Pages/Sample", IsRazor: false, tree, tree.GetRoot()),
            };

            var (bodies, offenders) = AnalyzeParsedFiles(parsed);

            // 5 lambda Task.Run calls + 1 same-class method group = 6 INV-1 bodies.
            Assert.Equal(6, bodies.Count);

            // Offenders: lambda #1 (1), lambda #2 (1), BackgroundMethod direct + nested lambda (2), nested Task.Run inside InvokeAsync (1) = 5.
            Assert.Equal(5, offenders.Count);
            Assert.Contains(offenders, o => o.MemberName == "BackgroundMethod" && o.BodyKind == "BackgroundMethod");
            Assert.Equal(3, offenders.Count(o => o.MemberName == "Entry" && o.BodyKind == "lambda"));
        }

        [Fact]
        public void Extractor_SelfTest_Reads_Multiple_Code_Blocks_And_Ignores_Comment_Braces()
        {
            const string razorSample =
                "<div>hello</div>\n" +
                "@code {\n" +
                "    // unbalanced brace in comment: {\n" +
                "    void First() => _ = Task.Run(Second);\n" +
                "}\n" +
                "@code {\n" +
                "    void Second() { StateHasChanged(); }\n" +
                "}\n";

            var blocks = ExtractRazorCodeBlocks(razorSample);
            Assert.Equal(2, blocks.Count);
            Assert.Equal(CodeBlockHeader.Matches(razorSample).Count, blocks.Count);

            var interior = BuildLinePreservingRazorInterior(razorSample, blocks);
            var synthetic = "partial class __RazorComponent {\n" + interior + "\n}";
            var tree = CSharpSyntaxTree.ParseText(synthetic, DdlHoleProvenance.ParseOptions, "Pages/TwoBlocks.razor");
            var parsed = new List<ParsedFile>
            {
                new("Pages/TwoBlocks.razor", "Pages/TwoBlocks", IsRazor: true, tree, tree.GetRoot()),
            };

            var (bodies, offenders) = AnalyzeParsedFiles(parsed);
            Assert.Single(bodies);
            Assert.Equal("Second", bodies[0].KindOrMethod);
            Assert.Equal(7, bodies[0].Line);
            Assert.Single(offenders);
            Assert.Equal(7, offenders[0].Line);
        }
    }
}
