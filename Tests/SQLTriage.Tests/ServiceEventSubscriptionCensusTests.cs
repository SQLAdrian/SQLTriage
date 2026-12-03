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
    /// Structural Roslyn census for lane server-changed-unsubscribe (INV-1, INV-2):
    /// every page or component (<c>Pages/</c> and <c>Components/</c>, across both <c>*.razor.cs</c>
    /// and every <c>@code { ... }</c> block of <c>*.razor</c>) that subscribes (<c>+=</c>) to an event
    /// on an injected member (<c>@inject</c> directive name or <c>[Inject]</c> property) must subscribe
    /// a named method group, remove that same method group with the same receiver in its
    /// <c>Dispose</c> or <c>DisposeAsync</c> method, and implement the matching <c>IDisposable</c> or
    /// <c>IAsyncDisposable</c> interface; and no <c>-=</c> in component code may have a lambda or
    /// anonymous method on its right-hand side.
    ///
    /// <para><b>How injected names and interfaces are read.</b> <c>@inject &lt;Type&gt; &lt;Name&gt;</c> is
    /// the one line-anchored text step for injected names (scanned over comment-blanked Razor directive
    /// lines outside <c>@code</c> blocks, alongside <c>@implements</c> directives for <c>.razor</c> files).
    /// Everything inside C# code (<c>[Inject]</c> properties, <c>.razor.cs</c> partial-class base lists,
    /// <c>+=</c> subscriptions, <c>-=</c> removals, and <c>Dispose</c>/<c>DisposeAsync</c> bodies including
    /// explicit interface implementations and expression bodies) is read from the Roslyn syntax tree.</para>
    /// </summary>
    public class ServiceEventSubscriptionCensusTests
    {
        private readonly ITestOutputHelper _out;

        public ServiceEventSubscriptionCensusTests(ITestOutputHelper output) => _out = output;

        private static readonly TimeSpan RegexBudget = TimeSpan.FromSeconds(2);

        private static readonly Regex CodeBlockHeader =
            new(@"@code\s*\{", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexBudget);

        // The one line-anchored text step for injected names: @inject <Type> <Name> outside @code blocks.
        private static readonly Regex InjectDirectivePattern =
            new(@"^\s*@inject\s+(?<type>.+?)\s+(?<name>@?[A-Za-z_][A-Za-z0-9_]*)\s*;?\s*$",
                RegexOptions.Compiled,
                RegexBudget);

        // @implements <Interface> directive in .razor files (outside @code blocks).
        private static readonly Regex ImplementsDirectivePattern =
            new(@"^\s*@implements\s+(?<iface>\S.*?)\s*;?\s*$",
                RegexOptions.Compiled,
                RegexBudget);

        /// <summary>
        /// Reviewed debt list of INV-1/INV-2 offenders (Path, MemberName, one-line Reason, Owner or "fix later").
        /// Empty at tip: DiskIo is fixed and no other component fails INV-1 or INV-2.
        /// </summary>
        public sealed record DebtEntry(string Path, string MemberName, string Reason, string Owner);

        public static readonly DebtEntry[] Debt = Array.Empty<DebtEntry>();

        /// <summary>
        /// Reviewed list of files whose <c>@code</c> interior carries Razor markup that Roslyn's C# parser
        /// cannot parse without the Razor compiler (batch-12 gate finding S1). Asserted as an exact path-set
        /// match against <see cref="CensusSnapshot.ParseErrorFiles"/> so any new unparsable file goes red and
        /// any file whose <c>@code</c> markup is extracted out must be removed from this list.
        /// </summary>
        public sealed record UnparsedFileEntry(string Path, string Reason);

        public static readonly UnparsedFileEntry[] KnownUnparsedFiles =
        {
            new(
                "Components/Layout/MainLayout.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): AutoUpdate.OnUpdateAvailable += OnUpdateFound (:424, removed in Dispose :563) and Navigation.LocationChanged += OnLocationChanged (:436, removed in Dispose :564), @implements IDisposable (:14), 0 offenders"),
            new(
                "Components/Shared/PanelEditorModal.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): 0 injected-member subscriptions and 0 '-=' lambda sites"),
            new(
                "Components/Shared/SectionEditorModal.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): 0 injected-member subscriptions and 0 '-=' lambda sites"),
            new(
                "Pages/BaselineProgress.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): 0 injected-member subscriptions and 0 '-=' lambda sites"),
            new(
                "Pages/Checks.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): 0 injected-member subscriptions and 0 '-=' lambda sites"),
            new(
                "Pages/ComplianceTree.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): QcState.StateChanged += OnStateChanged (:230, above markup so also parsed, removed in Dispose :238), @implements IDisposable (:4), 0 offenders"),
            new(
                "Pages/ServerConfiguration.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): RunState.Changed += OnRunStateChanged (:710, above markup so also parsed, removed in Dispose :715), @implements IDisposable (:18), 0 offenders"),
            new(
                "Pages/TopQueries.razor",
                "Razor markup inside @code; Roslyn cannot parse it; injected-member subscriptions hand-checked in lane server-changed-unsubscribe (round 2; desk regex re-check 2026-10-28): 0 injected-member subscriptions and 0 '-=' lambda sites"),
        };

        internal sealed record EventSubscription(
            string Path,
            int Line,
            string Receiver,
            string EventName,
            string HandlerKind,
            bool IsOffender);

        internal sealed record Offender(
            string Path,
            int Line,
            string MemberName,
            string Rule,
            string Detail);

        internal sealed record RazorBlockMismatch(string Path, int ExpectedBlocks, int ExtractedBlocks);

        internal sealed record ParseErrorFile(string Path, int ErrorCount, string FirstError);

        internal sealed record ComponentFileInput(
            string RelPath,
            string ComponentStem,
            bool IsRazor,
            string RawText);

        internal sealed record CensusSnapshot(
            int ScannedRazorFiles,
            int ScannedRazorCsFiles,
            IReadOnlyList<EventSubscription> Subscriptions,
            IReadOnlyList<Offender> Offenders,
            IReadOnlyList<RazorBlockMismatch> RazorBlockMismatches,
            IReadOnlyList<ParseErrorFile> ParseErrorFiles);

        private sealed class StemMetadata
        {
            public HashSet<string> InjectedMembers { get; } = new(StringComparer.Ordinal);
            public bool ImplementsIDisposable { get; set; }
            public bool ImplementsIAsyncDisposable { get; set; }
            public HashSet<(string Receiver, string EventName, string HandlerName)> DisposeRemovals { get; } = new();
            public HashSet<(string Receiver, string EventName, string HandlerName)> DisposeAsyncRemovals { get; } = new();
        }

        private sealed record ParsedComponentFile(
            string RelPath,
            string ComponentStem,
            string ExpectedClassName,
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

        internal static string GetComponentStem(string relPath)
        {
            if (relPath.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase))
                return relPath[..^".razor.cs".Length];
            if (relPath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                return relPath[..^".razor".Length];
            return relPath;
        }

        private static int LineInSource(SyntaxNode node, bool isRazor) =>
            node.GetLocation().GetLineSpan().StartLinePosition.Line + (isRazor ? 0 : 1);

        private static bool IsIDisposableDirectiveName(string rawType)
        {
            var trimmed = rawType.Trim();
            if (trimmed.StartsWith("global::", StringComparison.Ordinal))
                trimmed = trimmed["global::".Length..].TrimStart();
            return string.Equals(trimmed, "IDisposable", StringComparison.Ordinal) ||
                   string.Equals(trimmed, "System.IDisposable", StringComparison.Ordinal);
        }

        private static bool IsIAsyncDisposableDirectiveName(string rawType)
        {
            var trimmed = rawType.Trim();
            if (trimmed.StartsWith("global::", StringComparison.Ordinal))
                trimmed = trimmed["global::".Length..].TrimStart();
            return string.Equals(trimmed, "IAsyncDisposable", StringComparison.Ordinal) ||
                   string.Equals(trimmed, "System.IAsyncDisposable", StringComparison.Ordinal);
        }

        private static string? TryGetRightmostTypeName(TypeSyntax typeSyntax)
        {
            return typeSyntax switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                QualifiedNameSyntax qn => TryGetRightmostTypeName(qn.Right),
                AliasQualifiedNameSyntax aqn => aqn.Name.Identifier.ValueText,
                GenericNameSyntax gn => gn.Identifier.ValueText,
                _ => null,
            };
        }

        private static bool HasInjectAttribute(PropertyDeclarationSyntax prop)
        {
            foreach (var attrList in prop.AttributeLists)
            {
                foreach (var attr in attrList.Attributes)
                {
                    var name = TryGetRightmostTypeName(attr.Name);
                    if (string.Equals(name, "Inject", StringComparison.Ordinal) ||
                        string.Equals(name, "InjectAttribute", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsDirectMemberOfComponentClass(SyntaxNode node, string expectedClassName)
        {
            var enclosingType = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
            return enclosingType is ClassDeclarationSyntax cls &&
                   string.Equals(cls.Identifier.ValueText, expectedClassName, StringComparison.Ordinal);
        }

        private static ExpressionSyntax UnwrapReceiverExpression(ExpressionSyntax expr)
        {
            while (true)
            {
                if (expr is ParenthesizedExpressionSyntax paren)
                {
                    expr = paren.Expression;
                    continue;
                }

                if (expr is PostfixUnaryExpressionSyntax post &&
                    post.IsKind(SyntaxKind.SuppressNullableWarningExpression))
                {
                    expr = post.Operand;
                    continue;
                }

                return expr;
            }
        }

        private static ExpressionSyntax UnwrapHandlerExpression(ExpressionSyntax expr)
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

                if (expr is PostfixUnaryExpressionSyntax post &&
                    post.IsKind(SyntaxKind.SuppressNullableWarningExpression))
                {
                    expr = post.Operand;
                    continue;
                }

                return expr;
            }
        }

        private static bool TryGetMemberEventTarget(
            ExpressionSyntax left,
            out string receiverName,
            out string eventName)
        {
            receiverName = string.Empty;
            eventName = string.Empty;

            if (left is not MemberAccessExpressionSyntax ma ||
                !ma.IsKind(SyntaxKind.SimpleMemberAccessExpression))
            {
                return false;
            }

            eventName = ma.Name.Identifier.ValueText;
            var recv = UnwrapReceiverExpression(ma.Expression);
            switch (recv)
            {
                case IdentifierNameSyntax id:
                    receiverName = id.Identifier.ValueText;
                    return true;
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax member }:
                    receiverName = member.Identifier.ValueText;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryGetNamedMethodGroup(ExpressionSyntax right, out string methodName)
        {
            var unwrapped = UnwrapHandlerExpression(right);
            switch (unwrapped)
            {
                case IdentifierNameSyntax id:
                    methodName = id.Identifier.ValueText;
                    return true;
                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax name }:
                    methodName = name.Identifier.ValueText;
                    return true;
                default:
                    methodName = string.Empty;
                    return false;
            }
        }

        private static bool IsDirectInDisposeBody(SyntaxNode node, SyntaxNode disposeBodyRoot)
        {
            var cur = node.Parent;
            while (cur != null && cur != disposeBodyRoot)
            {
                if (cur is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    return false;
                cur = cur.Parent;
            }

            return true;
        }

        private static void ScanRazorDirectivesOutsideCodeBlocks(
            string norm,
            IReadOnlyList<(int OpenBrace, int CloseBraceExclusive)> blocks,
            StemMetadata meta)
        {
            var masked = StateHasChangedOffDispatcherCensusTests.BlankCommentsPreservingOffsets(norm, isRazor: true);
            var chars = masked.ToCharArray();

            foreach (var (openBrace, closeBraceExclusive) in blocks)
            {
                for (var k = openBrace; k < closeBraceExclusive && k < chars.Length; k++)
                {
                    if (chars[k] != '\n')
                        chars[k] = ' ';
                }
            }

            var directiveText = new string(chars);
            foreach (var line in directiveText.Split('\n'))
            {
                var injectMatch = InjectDirectivePattern.Match(line);
                if (injectMatch.Success)
                {
                    var name = injectMatch.Groups["name"].Value.TrimStart('@');
                    if (name.Length > 0)
                        meta.InjectedMembers.Add(name);
                    continue;
                }

                var implMatch = ImplementsDirectivePattern.Match(line);
                if (implMatch.Success)
                {
                    var iface = implMatch.Groups["iface"].Value;
                    if (IsIDisposableDirectiveName(iface))
                        meta.ImplementsIDisposable = true;
                    else if (IsIAsyncDisposableDirectiveName(iface))
                        meta.ImplementsIAsyncDisposable = true;
                }
            }
        }

        internal static CensusSnapshot AnalyzeInputs(IReadOnlyList<ComponentFileInput> inputs)
        {
            var stemMap = new Dictionary<string, StemMetadata>(StringComparer.OrdinalIgnoreCase);
            var parsedFiles = new List<ParsedComponentFile>();
            var razorBlockMismatches = new List<RazorBlockMismatch>();
            var parseErrorFiles = new List<ParseErrorFile>();
            var scannedRazor = 0;
            var scannedRazorCs = 0;

            StemMetadata GetStemMeta(string stem)
            {
                if (!stemMap.TryGetValue(stem, out var m))
                {
                    m = new StemMetadata();
                    stemMap[stem] = m;
                }

                return m;
            }

            foreach (var input in inputs)
            {
                var norm = input.RawText.Replace("\r\n", "\n");
                var meta = GetStemMeta(input.ComponentStem);
                var componentClassName = Path.GetFileName(input.ComponentStem);
                var expectedClassName = input.IsRazor ? "__RazorComponent" : componentClassName;

                if (input.IsRazor)
                {
                    scannedRazor++;
                    var expectedBlocks = CodeBlockHeader.Matches(
                        StateHasChangedOffDispatcherCensusTests.BlankCommentsPreservingOffsets(norm, isRazor: true)).Count;
                    var blocks = StateHasChangedOffDispatcherCensusTests.ExtractRazorCodeBlocks(norm);
                    if (blocks.Count != expectedBlocks)
                        razorBlockMismatches.Add(new RazorBlockMismatch(input.RelPath, expectedBlocks, blocks.Count));

                    ScanRazorDirectivesOutsideCodeBlocks(norm, blocks, meta);

                    if (blocks.Count == 0)
                    {
                        parsedFiles.Add(new ParsedComponentFile(
                            input.RelPath,
                            input.ComponentStem,
                            expectedClassName,
                            IsRazor: true,
                            null,
                            null));
                        continue;
                    }

                    var interior = StateHasChangedOffDispatcherCensusTests.BuildLinePreservingRazorInterior(norm, blocks);
                    var syntheticCSharp = "partial class __RazorComponent {\n" + interior + "\n}";
                    var tree = CSharpSyntaxTree.ParseText(syntheticCSharp, DdlHoleProvenance.ParseOptions, input.RelPath);
                    var root = tree.GetRoot();

                    var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                    if (errors.Count > 0)
                        parseErrorFiles.Add(new ParseErrorFile(input.RelPath, errors.Count, errors[0].GetMessage()));

                    parsedFiles.Add(new ParsedComponentFile(
                        input.RelPath,
                        input.ComponentStem,
                        expectedClassName,
                        IsRazor: true,
                        tree,
                        root));
                }
                else
                {
                    scannedRazorCs++;
                    var tree = CSharpSyntaxTree.ParseText(norm, DdlHoleProvenance.ParseOptions, input.RelPath);
                    var root = tree.GetRoot();

                    var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                    if (errors.Count > 0)
                        parseErrorFiles.Add(new ParseErrorFile(input.RelPath, errors.Count, errors[0].GetMessage()));

                    parsedFiles.Add(new ParsedComponentFile(
                        input.RelPath,
                        input.ComponentStem,
                        expectedClassName,
                        IsRazor: false,
                        tree,
                        root));
                }
            }

            // Pass 1: collect [Inject] properties, partial-class base interfaces, and Dispose/DisposeAsync removals.
            var offenders = new List<Offender>();

            foreach (var pf in parsedFiles)
            {
                if (pf.Root is null) continue;
                var meta = GetStemMeta(pf.ComponentStem);

                var componentClasses = pf.Root
                    .DescendantNodes()
                    .OfType<ClassDeclarationSyntax>()
                    .Where(c => string.Equals(c.Identifier.ValueText, pf.ExpectedClassName, StringComparison.Ordinal))
                    .ToList();

                foreach (var cls in componentClasses)
                {
                    if (cls.BaseList is not null)
                    {
                        foreach (var bt in cls.BaseList.Types)
                        {
                            var baseName = TryGetRightmostTypeName(bt.Type);
                            if (string.Equals(baseName, "IDisposable", StringComparison.Ordinal))
                                meta.ImplementsIDisposable = true;
                            else if (string.Equals(baseName, "IAsyncDisposable", StringComparison.Ordinal))
                                meta.ImplementsIAsyncDisposable = true;
                        }
                    }

                    foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
                    {
                        if (HasInjectAttribute(prop))
                            meta.InjectedMembers.Add(prop.Identifier.ValueText);
                    }

                    foreach (var method in cls.Members.OfType<MethodDeclarationSyntax>())
                    {
                        if (method.Modifiers.Any(SyntaxKind.StaticKeyword))
                            continue;
                        if (method.ParameterList.Parameters.Count != 0)
                            continue;

                        var methodId = method.Identifier.ValueText;
                        var isSyncDispose = string.Equals(methodId, "Dispose", StringComparison.Ordinal);
                        var isAsyncDispose = string.Equals(methodId, "DisposeAsync", StringComparison.Ordinal);
                        if (!isSyncDispose && !isAsyncDispose)
                            continue;

                        var bodyNode = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                        if (bodyNode is null)
                            continue;

                        foreach (var assign in bodyNode.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
                        {
                            if (!assign.IsKind(SyntaxKind.SubtractAssignmentExpression))
                                continue;
                            if (!IsDirectInDisposeBody(assign, bodyNode))
                                continue;
                            if (!TryGetMemberEventTarget(assign.Left, out var recv, out var ev))
                                continue;
                            if (!TryGetNamedMethodGroup(assign.Right, out var handlerName))
                                continue;

                            if (isSyncDispose)
                                meta.DisposeRemovals.Add((recv, ev, handlerName));
                            else
                                meta.DisposeAsyncRemovals.Add((recv, ev, handlerName));
                        }
                    }
                }

                // INV-2: any -= in component code whose right side is a lambda or anonymous method removes nothing.
                foreach (var assign in pf.Root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (!assign.IsKind(SyntaxKind.SubtractAssignmentExpression))
                        continue;
                    if (!IsDirectMemberOfComponentClass(assign, pf.ExpectedClassName))
                        continue;

                    var rhs = UnwrapHandlerExpression(assign.Right);
                    if (rhs is AnonymousFunctionExpressionSyntax anon)
                    {
                        var line = LineInSource(assign, pf.IsRazor);
                        var memberName = TryGetMemberEventTarget(assign.Left, out var recv, out var ev)
                            ? $"{recv}.{ev}"
                            : assign.Left.ToString().Trim();
                        var kindLabel = anon is AnonymousMethodExpressionSyntax ? "anonymous method" : "lambda";
                        offenders.Add(new Offender(
                            pf.RelPath,
                            line,
                            memberName,
                            "INV-2",
                            $"'-=' right-hand side is a {kindLabel}, which removes nothing"));
                    }
                }
            }

            // Pass 2: inspect all += subscriptions on injected members across component classes (INV-1).
            var subscriptions = new List<EventSubscription>();

            foreach (var pf in parsedFiles)
            {
                if (pf.Root is null) continue;
                var meta = GetStemMeta(pf.ComponentStem);

                foreach (var assign in pf.Root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (!assign.IsKind(SyntaxKind.AddAssignmentExpression))
                        continue;
                    if (!IsDirectMemberOfComponentClass(assign, pf.ExpectedClassName))
                        continue;
                    if (!TryGetMemberEventTarget(assign.Left, out var recv, out var ev))
                        continue;
                    if (!meta.InjectedMembers.Contains(recv))
                        continue;

                    var line = LineInSource(assign, pf.IsRazor);
                    var rhs = UnwrapHandlerExpression(assign.Right);
                    string handlerKind;
                    var reasons = new List<string>();

                    if (rhs is AnonymousFunctionExpressionSyntax anon)
                    {
                        handlerKind = anon is AnonymousMethodExpressionSyntax ? "anonymous-method" : "lambda";
                        reasons.Add($"subscribes {handlerKind} instead of a named method group");
                    }
                    else if (TryGetNamedMethodGroup(rhs, out var handlerName))
                    {
                        handlerKind = handlerName;
                        var removedInDispose = meta.DisposeRemovals.Contains((recv, ev, handlerName));
                        var removedInDisposeAsync = meta.DisposeAsyncRemovals.Contains((recv, ev, handlerName));

                        if (!removedInDispose && !removedInDisposeAsync)
                        {
                            reasons.Add($"does not remove '{recv}.{ev} -= {handlerName}' in Dispose/DisposeAsync");
                        }

                        if (!meta.ImplementsIDisposable && !meta.ImplementsIAsyncDisposable)
                        {
                            reasons.Add("component implements neither IDisposable nor IAsyncDisposable");
                        }
                        else if (removedInDispose && !meta.ImplementsIDisposable &&
                                 !(removedInDisposeAsync && meta.ImplementsIAsyncDisposable))
                        {
                            reasons.Add("removes handler in Dispose() without implementing IDisposable");
                        }
                        else if (removedInDisposeAsync && !meta.ImplementsIAsyncDisposable &&
                                 !(removedInDispose && meta.ImplementsIDisposable))
                        {
                            reasons.Add("removes handler in DisposeAsync() without implementing IAsyncDisposable");
                        }
                    }
                    else
                    {
                        handlerKind = "non-method-group";
                        reasons.Add($"subscribes '{assign.Right.ToString().Trim()}' instead of a named method group");
                    }

                    var isOffender = reasons.Count > 0;
                    subscriptions.Add(new EventSubscription(
                        pf.RelPath,
                        line,
                        recv,
                        ev,
                        handlerKind,
                        isOffender));

                    if (isOffender)
                    {
                        offenders.Add(new Offender(
                            pf.RelPath,
                            line,
                            $"{recv}.{ev}",
                            "INV-1",
                            string.Join("; ", reasons)));
                    }
                }
            }

            subscriptions = subscriptions
                .OrderBy(s => s.Path, StringComparer.Ordinal)
                .ThenBy(s => s.Line)
                .ToList();

            offenders = offenders
                .OrderBy(o => o.Path, StringComparer.Ordinal)
                .ThenBy(o => o.Line)
                .ThenBy(o => o.Rule, StringComparer.Ordinal)
                .ToList();

            return new CensusSnapshot(
                scannedRazor,
                scannedRazorCs,
                subscriptions,
                offenders,
                razorBlockMismatches,
                parseErrorFiles);
        }

        private static CensusSnapshot BuildSnapshot()
        {
            var root = RawPassedScan.RepoRoot();
            var rootFull = root.FullName;

            var razorFiles = new List<string>();
            var razorCsFiles = new List<string>();

            foreach (var relRoot in StateHasChangedOffDispatcherCensusTests.ScanRoots)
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

            var inputs = new List<ComponentFileInput>(razorFiles.Count + razorCsFiles.Count);

            foreach (var file in razorCsFiles)
            {
                var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                inputs.Add(new ComponentFileInput(rel, GetComponentStem(rel), IsRazor: false, File.ReadAllText(file)));
            }

            foreach (var file in razorFiles)
            {
                var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                inputs.Add(new ComponentFileInput(rel, GetComponentStem(rel), IsRazor: true, File.ReadAllText(file)));
            }

            return AnalyzeInputs(inputs);
        }

        [Fact]
        public void No_Component_Subscribes_To_Injected_Event_Without_Matching_Unsubscribe_Outside_Reviewed_Debt()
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
                "ServiceEventSubscriptionCensusTests ParseErrorFiles set did not equal KnownUnparsedFiles.\n" +
                (unexpectedParseErrors.Count > 0
                    ? "New unparsable file(s) not in KnownUnparsedFiles:\n" + string.Join("\n", unexpectedParseErrors) + "\n"
                    : "") +
                (staleKnownUnparsed.Count > 0
                    ? "Stale KnownUnparsedFiles entry(ies) with 0 parse errors (remove from KnownUnparsedFiles):\n" + string.Join("\n", staleKnownUnparsed)
                    : ""));

            Assert.True(
                snap.RazorBlockMismatches.Count == 0,
                "Extracted @code block count did not equal comment-blanked @code\\s*\\{ count in:\n" +
                string.Join("\n", snap.RazorBlockMismatches.Select(m => $"  {m.Path}: expected {m.ExpectedBlocks}, extracted {m.ExtractedBlocks}")));

            foreach (var sub in snap.Subscriptions)
                _out.WriteLine($"{sub.Path}:{sub.Line} receiver={sub.Receiver} event={sub.EventName} handler={sub.HandlerKind}");

            foreach (var offender in snap.Offenders)
                _out.WriteLine($"OFFENDER [{offender.Rule}] {offender.Path}:{offender.Line} {offender.MemberName}: {offender.Detail}");

            Assert.True(
                snap.Subscriptions.Count >= 45,
                $"Expected at least 45 injected-member event subscriptions across Pages/ and Components/, but found {snap.Subscriptions.Count}.");

            var diskIoSub = snap.Subscriptions.SingleOrDefault(s =>
                s.Path == "Pages/DiskIo.razor" &&
                s.Receiver == "ServerContext" &&
                s.EventName == "OnServerChanged");
            Assert.NotNull(diskIoSub);
            Assert.Equal("OnServerChanged", diskIoSub!.HandlerKind);

            var diskIoOffenders = snap.Offenders.Where(o => o.Path == "Pages/DiskIo.razor").ToList();
            Assert.True(
                diskIoOffenders.Count == 0,
                "Expected Pages/DiskIo.razor to have 0 event-subscription offenders, but found:\n" +
                string.Join("\n", diskIoOffenders.Select(o => $"  [{o.Rule}] {o.Path}:{o.Line} {o.MemberName}: {o.Detail}")));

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
                .Select(o => $"  [{o.Rule}] {o.Path}:{o.Line} {o.MemberName} -> {o.Detail}")
                .ToList();

            var staleDebt = Debt
                .Where(d => !actualKeys.Contains((d.Path, d.MemberName)))
                .Select(d => $"  {d.Path} {d.MemberName} ({d.Owner}: {d.Reason})")
                .ToList();

            Assert.True(
                unreviewed.Count == 0 && staleDebt.Count == 0,
                "INV-1/INV-2 ServiceEventSubscriptionCensusTests failed.\n" +
                (unreviewed.Count > 0
                    ? "Offender(s) not in Debt:\n" + string.Join("\n", unreviewed) + "\n"
                    : "") +
                (staleDebt.Count > 0
                    ? "Stale Debt entry(ies) with 0 offenders (remove from Debt):\n" + string.Join("\n", staleDebt)
                    : ""));
        }

        [Fact]
        public void DiskIo_OnServerChanged_Carries_Census_Comment()
        {
            var diskIoFile = Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "DiskIo.razor");
            Assert.True(File.Exists(diskIoFile), $"Missing {diskIoFile}");

            var lines = File.ReadAllLines(diskIoFile);
            var declIndex = Array.FindIndex(lines, l =>
                l.Contains("private void OnServerChanged()", StringComparison.Ordinal));
            Assert.True(declIndex >= 0, "Could not locate 'private void OnServerChanged()' in Pages/DiskIo.razor.");

            var onDeclLine = lines[declIndex].Contains("//", StringComparison.Ordinal) &&
                             lines[declIndex].Contains(nameof(ServiceEventSubscriptionCensusTests), StringComparison.Ordinal);
            var onPrevLine = declIndex > 0 &&
                             lines[declIndex - 1].TrimStart().StartsWith("//", StringComparison.Ordinal) &&
                             lines[declIndex - 1].Contains(nameof(ServiceEventSubscriptionCensusTests), StringComparison.Ordinal);

            Assert.True(
                onDeclLine || onPrevLine,
                $"Expected Pages/DiskIo.razor OnServerChanged handler to carry a '//' comment naming {nameof(ServiceEventSubscriptionCensusTests)}.");
        }

        [Fact]
        public void Analyzer_SelfTest_Enforces_Inv1_And_Inv2_Across_Component_Shapes()
        {
            var inputs = new List<ComponentFileInput>
            {
                // 1. Valid expression-body Dispose (PowerChip shape).
                new(
                    "Components/ValidExprDispose.razor",
                    "Components/ValidExprDispose",
                    IsRazor: true,
                    "@inject IMyService Svc\n@implements IDisposable\n@code {\n" +
                    "    void Init() => Svc.Changed += OnChanged;\n" +
                    "    void OnChanged() { }\n" +
                    "    public void Dispose() => Svc.Changed -= OnChanged;\n" +
                    "}\n"),

                // 2. Valid explicit IAsyncDisposable.DisposeAsync (NavMenu shape, C5).
                new(
                    "Components/ValidExplicitAsyncDispose.razor",
                    "Components/ValidExplicitAsyncDispose",
                    IsRazor: true,
                    "@inject IMyService Svc\n@implements IAsyncDisposable\n@code {\n" +
                    "    void Init() => Svc.Changed += OnChanged;\n" +
                    "    void OnChanged() { }\n" +
                    "    async ValueTask IAsyncDisposable.DisposeAsync() { Svc.Changed -= OnChanged; await ValueTask.CompletedTask; }\n" +
                    "}\n"),

                // 3. Valid split partial component (.razor directives + .razor.cs code-behind).
                new(
                    "Pages/SplitValid.razor",
                    "Pages/SplitValid",
                    IsRazor: true,
                    "@inject IMyService State\n@implements IDisposable\n<div>ok</div>\n"),
                new(
                    "Pages/SplitValid.razor.cs",
                    "Pages/SplitValid",
                    IsRazor: false,
                    "public partial class SplitValid {\n" +
                    "    void Init() => State.Changed += OnChanged;\n" +
                    "    void OnChanged() { }\n" +
                    "    public void Dispose() { State.Changed -= OnChanged; }\n" +
                    "}\n"),

                // 4. Offender: lambda subscription on [Inject] property (INV-1).
                new(
                    "Pages/BadLambdaSub.razor",
                    "Pages/BadLambdaSub",
                    IsRazor: true,
                    "@implements IDisposable\n@code {\n" +
                    "    [Inject] private IMyService Svc { get; set; } = default!;\n" +
                    "    void Init() => Svc.Changed += () => { };\n" +
                    "    public void Dispose() { }\n" +
                    "}\n"),

                // 5. Offender: missing @implements IDisposable (Mutation 2 shape).
                new(
                    "Pages/BadNoImplements.razor",
                    "Pages/BadNoImplements",
                    IsRazor: true,
                    "@inject IMyService Svc\n@* no implements *@\n@code {\n" +
                    "    void Init() => Svc.Changed += OnChanged;\n" +
                    "    void OnChanged() { }\n" +
                    "    public void Dispose() => Svc.Changed -= OnChanged;\n" +
                    "}\n"),

                // 6. Offender: removed only outside Dispose/DisposeAsync (C5 + Mutation 3 shape).
                new(
                    "Pages/BadRemoveOutsideDispose.razor",
                    "Pages/BadRemoveOutsideDispose",
                    IsRazor: true,
                    "@inject IMyService Svc\n@implements IDisposable\n@code {\n" +
                    "    void Init() => Svc.Changed += OnChanged;\n" +
                    "    void OnChanged() { }\n" +
                    "    void Refresh() { Svc.Changed -= OnChanged; }\n" +
                    "    public void Dispose() { }\n" +
                    "}\n"),

                // 7. Offender: lambda on -= (Mutation 1 shape: fires both INV-1 and INV-2).
                new(
                    "Pages/BadLambdaUnsub.razor",
                    "Pages/BadLambdaUnsub",
                    IsRazor: true,
                    "@inject IMyService Svc\n@implements IDisposable\n@code {\n" +
                    "    void Init() => Svc.Changed += OnChanged;\n" +
                    "    void OnChanged() { }\n" +
                    "    public void Dispose() { Svc.Changed -= () => { }; }\n" +
                    "}\n"),

                // 8. Non-injected owned timer field lambda += is outside INV-1 (0 subscriptions, 0 offenders).
                new(
                    "Pages/OwnedTimerOnly.razor",
                    "Pages/OwnedTimerOnly",
                    IsRazor: true,
                    "@code {\n" +
                    "    private System.Timers.Timer _timer = new();\n" +
                    "    void Init() => _timer.Elapsed += (_, _) => { };\n" +
                    "}\n"),
            };

            var snap = AnalyzeInputs(inputs);

            Assert.Empty(snap.RazorBlockMismatches);
            Assert.Equal(7, snap.Subscriptions.Count);

            // Valid components produce 0 offenders.
            Assert.DoesNotContain(snap.Offenders, o => o.Path == "Components/ValidExprDispose.razor");
            Assert.DoesNotContain(snap.Offenders, o => o.Path == "Components/ValidExplicitAsyncDispose.razor");
            Assert.DoesNotContain(snap.Offenders, o => o.Path.StartsWith("Pages/SplitValid", StringComparison.Ordinal));
            Assert.DoesNotContain(snap.Offenders, o => o.Path == "Pages/OwnedTimerOnly.razor");

            // BadLambdaSub, BadNoImplements, BadRemoveOutsideDispose each fail INV-1 once.
            Assert.Single(snap.Offenders, o => o.Path == "Pages/BadLambdaSub.razor" && o.Rule == "INV-1");
            Assert.Single(snap.Offenders, o => o.Path == "Pages/BadNoImplements.razor" && o.Rule == "INV-1");
            Assert.Single(snap.Offenders, o => o.Path == "Pages/BadRemoveOutsideDispose.razor" && o.Rule == "INV-1");

            // BadLambdaUnsub fails both INV-1 (missing named removal) and INV-2 (lambda on -=).
            Assert.Single(snap.Offenders, o => o.Path == "Pages/BadLambdaUnsub.razor" && o.Rule == "INV-1");
            Assert.Single(snap.Offenders, o => o.Path == "Pages/BadLambdaUnsub.razor" && o.Rule == "INV-2");
            Assert.Equal(5, snap.Offenders.Count);
        }
    }
}
