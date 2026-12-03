/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The second layer of the DDL-hole guard
    /// (<see cref="LiveQueriesPanelProvisioningRemovedTests.NoProductSourceBuildsDdlFromAnIdentifierHoleOutsideTheAllowlist"/>).
    /// The guard's regex is a CHARACTER tripwire that SELECTS a line; this class JUDGES the selected line with a Roslyn
    /// semantic model and accepts it only when it can PROVE where every hole's value came from. Pinned by
    /// <c>DdlHoleProvenanceTests</c>.
    ///
    /// <para><b>What ACCEPTED means.</b> Every interpolated string on the line whose literal text holds CREATE TABLE,
    /// ALTER TABLE or INSERT INTO is used whole (a local's initialiser, an assignment's right side, or a return) as
    /// <c>System.String</c>, outside top-level statements, in a file with no conditional-compilation directives or
    /// disabled text, its literal text holds no brace, and every hole in it is either (rule 0, at the hole's top level
    /// only) a brace-free string literal or a conditional whose every arm is one, or a value PROVED to be the output
    /// of an accepted quoter (<see cref="AcceptedQuoters"/>, today only
    /// <c>SQLTriage.Data.Services.IndexDdl.QuoteName</c>, bound to the built product assembly, never to a same-named
    /// type in the analysed source). A value is proved by: (1) a call to an accepted quoter; (2) a string <c>+</c>
    /// chain whose leaves are proved values or the literal <c>"."</c>, with at least one proved leaf; (3) a conditional
    /// whose arms are proved values or <c>null</c>, with at least one proved arm; (4) a call to a non-virtual method
    /// declared on a non-partial type in the analysed file whose every return is proved; (5) a local written exactly
    /// once, by its initialiser or by the outermost designation of an <c>is</c> pattern over a proved value, and read
    /// everywhere else. Finally, neither the keyword regex nor <see cref="HoleOrConcat"/> (any <c>{</c>, <c>"</c> or
    /// <c>+</c>) may match the line once every proved string on it is blanked out, so no other hole, string or
    /// concatenation sits on the line.</para>
    ///
    /// <para><b>Fails closed.</b> Anything the proof does not recognise, an unbound symbol, a parse that does not
    /// line up with the guard's line, a depth over 16, a cycle, or any exception, is REFUSED with a reason.</para>
    /// </summary>
    internal static class DdlHoleProvenance
    {
        internal sealed record Verdict(bool Accepted, string Reason)
        {
            internal static Verdict Refused(string reason) => new(false, reason);
        }

        /// <summary>
        /// THE accepted-quoter list, one place, as full signatures (never names). A method is accepted only when its
        /// formatted signature is in this set AND it comes from the product assembly's metadata. Service-first U8c
        /// plans to absorb IndexDdl.QuoteName as the house identifier quoter; when that lands, its signature goes
        /// here and nowhere else.
        /// </summary>
        internal static readonly ImmutableHashSet<string> AcceptedQuoters = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "static string SQLTriage.Data.Services.IndexDdl.QuoteName(string)");

        /// <summary>The same parse options for the judge and for the parse-every-file control.</summary>
        internal static readonly CSharpParseOptions ParseOptions =
            new(LanguageVersion.CSharp14, DocumentationMode.Parse, SourceCodeKind.Regular, preprocessorSymbols: null);

        private const int MaxDepth = 16;

        private static readonly Regex DdlKeyword = new(
            @"\b(CREATE\s+TABLE|ALTER\s+TABLE|INSERT\s+INTO)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex HoleOrConcat = new(
            @"[{""+]", RegexOptions.CultureInvariant);

        private static readonly Lazy<(ImmutableArray<MetadataReference> All, MetadataReference Product)> References =
            new(BuildReferences);

        /// <summary>
        /// Judge one line the guard's regex flagged. <paramref name="lineNumber"/> is 1-based; <paramref name="lineText"/>
        /// is the guard's own text of that line and must equal the parser's, or the verdict is REFUSED.
        /// </summary>
        internal static Verdict Judge(string source, int lineNumber, string lineText, Regex selector)
        {
            try
            {
                return JudgeCore(source, lineNumber, lineText, selector);
            }
            catch (Exception ex)
            {
                return Verdict.Refused("analyser exception, so refused: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static Verdict JudgeCore(string source, int lineNumber, string lineText, Regex selector)
        {
            var tree = CSharpSyntaxTree.ParseText(source, ParseOptions);
            var text = tree.GetText();
            if (lineNumber < 1 || lineNumber > text.Lines.Count)
                return Verdict.Refused($"line {lineNumber} is outside the parsed file ({text.Lines.Count} lines)");

            var line = text.Lines[lineNumber - 1];
            var parsedLine = text.ToString(line.Span);
            if (!string.Equals(parsedLine, lineText, StringComparison.Ordinal))
                return Verdict.Refused($"the parser's line {lineNumber} is not the guard's line (line breaks disagree)");

            var root = tree.GetRoot();
            var ddlStrings = root.DescendantNodes()
                .OfType<InterpolatedStringExpressionSyntax>()
                .Where(s => s.Span.OverlapsWith(line.Span) || line.Span.Contains(s.Span))
                .Where(s => DdlKeyword.IsMatch(LiteralText(s)))
                .ToList();
            if (ddlStrings.Count == 0)
                return Verdict.Refused("no interpolated DDL string on this line (composite format, concatenation or disabled text)");

            if (HasConditionalDirectiveOrDisabledText(root))
                return Verdict.Refused("conditional compilation directive or disabled text in file, so one profile cannot prove every build");

            var references = References.Value;
            var compilation = CSharpCompilation.Create(
                "DdlHoleProvenance.Analysed",
                new[] { tree },
                references.All,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable,
                    allowUnsafe: true));
            if (string.Equals(compilation.AssemblyName, "SQLTriage", StringComparison.OrdinalIgnoreCase))
                return Verdict.Refused("the analysis compilation is named like the product assembly");

            if (compilation.GetAssemblyOrModuleSymbol(references.Product) is not IAssemblySymbol product)
                return Verdict.Refused("the product assembly did not load as metadata, so no quoter can bind");

            var proof = new Proof(compilation.GetSemanticModel(tree), product);

            foreach (var s in ddlStrings)
            {
                var verdict = proof.JudgeString(s);
                if (!verdict.Accepted) return verdict;
            }

            // C2 (iii): blank every proved string out of the line; neither the tripwire nor HoleOrConcat may see anything.
            var masked = parsedLine.ToCharArray();
            foreach (var s in ddlStrings)
            {
                var from = Math.Max(s.Span.Start, line.Start) - line.Start;
                var to = Math.Min(s.Span.End, line.End) - line.Start;
                for (var i = from; i < to; i++) masked[i] = ' ';
            }
            var maskedText = new string(masked);
            if (selector.IsMatch(maskedText) || HoleOrConcat.IsMatch(maskedText))
                return Verdict.Refused("a DDL hole sits outside the proved string on this line");

            return new Verdict(true, "every hole is proved IndexDdl-quoted or a literal");
        }

        private static bool HasConditionalDirectiveOrDisabledText(SyntaxNode root)
        {
            foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
            {
                switch (trivia.Kind())
                {
                    case SyntaxKind.DisabledTextTrivia:
                    case SyntaxKind.IfDirectiveTrivia:
                    case SyntaxKind.ElifDirectiveTrivia:
                    case SyntaxKind.ElseDirectiveTrivia:
                    case SyntaxKind.EndIfDirectiveTrivia:
                        return true;
                }
            }
            return false;
        }

        private static string LiteralText(InterpolatedStringExpressionSyntax s) =>
            string.Concat(s.Contents.OfType<InterpolatedStringTextSyntax>().Select(t => t.TextToken.ValueText));

        private static (ImmutableArray<MetadataReference>, MetadataReference) BuildReferences()
        {
            var productPath = typeof(SQLTriage.Data.Services.IndexDdl).Assembly.Location;
            var testPath = typeof(DdlHoleProvenance).Assembly.Location;
            if (string.IsNullOrEmpty(productPath))
                throw new InvalidOperationException("the product assembly has no file location");

            IEnumerable<string> candidates;
            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
            {
                candidates = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            }
            else
            {
                var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
                candidates = Directory.EnumerateFiles(runtimeDir, "*.dll")
                    .Concat(Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"));
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var all = ImmutableArray.CreateBuilder<MetadataReference>();
            MetadataReference? product = null;
            foreach (var path in candidates.Append(productPath))
            {
                var full = Path.GetFullPath(path);
                if (string.Equals(full, Path.GetFullPath(testPath), StringComparison.OrdinalIgnoreCase)) continue;
                if (!seen.Add(full)) continue;
                if (!IsManagedAssembly(full)) continue;
                var reference = MetadataReference.CreateFromFile(full);
                all.Add(reference);
                if (string.Equals(full, Path.GetFullPath(productPath), StringComparison.OrdinalIgnoreCase))
                    product = reference;
            }
            return (all.ToImmutable(), product ?? throw new InvalidOperationException("the product reference was not built"));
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

        /// <summary>One semantic model, one product assembly symbol, and the recursion state for one verdict.</summary>
        private sealed class Proof
        {
            private readonly SemanticModel _model;
            private readonly IAssemblySymbol _product;
            private readonly HashSet<ISymbol> _inProgress = new(SymbolEqualityComparer.Default);

            internal Proof(SemanticModel model, IAssemblySymbol product)
            {
                _model = model;
                _product = product;
            }

            internal Verdict JudgeString(InterpolatedStringExpressionSyntax s)
            {
                if (s.Ancestors().OfType<GlobalStatementSyntax>().Any())
                    return Verdict.Refused("DDL string inside a top-level global statement is refused");

                // C2 (ii): no brace survives in the literal text, so it cannot be a format template.
                if (LiteralText(s).IndexOfAny(new[] { '{', '}' }) >= 0)
                    return Verdict.Refused("the DDL string's literal text holds a brace, so it could be a format template");

                foreach (var hole in s.Contents.OfType<InterpolationSyntax>())
                {
                    var name = hole.Expression.ToString();
                    if (hole.AlignmentClause is not null || hole.FormatClause is not null)
                        return Verdict.Refused($"hole {{{name}}} has an alignment or format clause");

                    if (IsLiteralHole(hole.Expression)) continue;

                    var why = ProveQuoted(hole.Expression, 0);
                    if (why is not null)
                        return Verdict.Refused($"hole {{{name}}}: {why}");
                }
                // C2 (i): the string is used whole.
                SyntaxNode whole = s;
                while (whole.Parent is ParenthesizedExpressionSyntax) whole = whole.Parent;
                var use = whole.Parent;
                var usedWhole = use switch
                {
                    EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } } } => true,
                    AssignmentExpressionSyntax a when a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Right == whole => true,
                    ReturnStatementSyntax => true,
                    ArrowExpressionClauseSyntax => true,
                    _ => false,
                };
                if (!usedWhole)
                    return Verdict.Refused($"string not used whole (it is part of a {use?.Kind().ToString() ?? "nothing"})");

                if (!IsConvertedToSystemString(s, whole))
                    return Verdict.Refused("interpolated DDL string is not converted to System.String");

                return new Verdict(true, "proved");
            }

            private bool IsConvertedToSystemString(InterpolatedStringExpressionSyntax s, SyntaxNode whole) =>
                _model.GetTypeInfo(s).ConvertedType?.SpecialType == SpecialType.System_String
                && _model.GetTypeInfo((ExpressionSyntax)whole).ConvertedType?.SpecialType == SpecialType.System_String;

            /// <summary>Rule 0: at the hole's top level only, and a literal holding a brace is not one: it could be a format template.</summary>
            private static bool IsLiteralHole(ExpressionSyntax e)
            {
                var x = StripParens(e);
                if (IsBraceFreeLiteral(x)) return true;
                return x is ConditionalExpressionSyntax c
                    && IsBraceFreeLiteral(StripParens(c.WhenTrue))
                    && IsBraceFreeLiteral(StripParens(c.WhenFalse));
            }

            private static bool IsBraceFreeLiteral(ExpressionSyntax x) =>
                x is LiteralExpressionSyntax lit
                && lit.IsKind(SyntaxKind.StringLiteralExpression)
                && lit.Token.ValueText.IndexOfAny(new[] { '{', '}' }) < 0;

            /// <summary>Null when the value is proved quoted; otherwise the reason it is not.</summary>
            private string? ProveQuoted(ExpressionSyntax expression, int depth)
            {
                if (depth > MaxDepth) return "depth: the proof went deeper than " + MaxDepth;
                var e = StripParensAndBang(expression);

                switch (e)
                {
                    case InvocationExpressionSyntax inv:
                        return ProveInvocation(inv, depth);

                    case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression):
                        return ProveConcatenation(b, depth);

                    case ConditionalExpressionSyntax c:
                        {
                            var proved = 0;
                            foreach (var arm in new[] { c.WhenTrue, c.WhenFalse })
                            {
                                if (StripParensAndBang(arm).IsKind(SyntaxKind.NullLiteralExpression)) continue;
                                var why = ProveQuoted(arm, depth + 1);
                                if (why is not null) return "conditional arm '" + arm + "': " + why;
                                proved++;
                            }
                            return proved > 0 ? null : "a conditional with no quoted arm";
                        }

                    case IdentifierNameSyntax id:
                        return ProveIdentifier(id, depth);

                    case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.CoalesceExpression):
                        return "a ?? expression is refused (its fallback is not proved)";

                    case LiteralExpressionSyntax:
                        return "a literal is accepted only as a hole's whole expression and only without a brace, not through a variable, call or operand";

                    case InterpolatedStringExpressionSyntax:
                        return "a nested interpolated string is refused";

                    default:
                        return $"a {e.Kind()} is not a recognised quoted value";
                }
            }

            private string? ProveInvocation(InvocationExpressionSyntax inv, int depth)
            {
                if (_model.GetSymbolInfo(inv).Symbol is not IMethodSymbol bound)
                    return $"call '{inv.Expression}' does not bind to one method";

                var method = (bound.ReducedFrom ?? bound).OriginalDefinition;

                // Rule 1: an accepted quoter from the product's metadata.
                if (SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _product)
                    && AcceptedQuoters.Contains(Signature(method)))
                    return null;

                if (method.Name == "QuoteName" && method.ContainingType?.Name == "IndexDdl")
                    return "a QuoteName that is not the product assembly's IndexDdl.QuoteName(string)";

                // Rule 4: a method declared in this file.
                var refs = method.DeclaringSyntaxReferences;
                if (refs.Length == 0)
                    return $"'{method.ContainingType?.ToDisplayString()}.{method.Name}' is metadata, not an accepted quoter";
                if (!SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _model.Compilation.Assembly))
                    return $"'{method.Name}' is not declared in the analysed file";
                if (method.IsVirtual || method.IsAbstract || method.IsOverride || method.IsExtern
                    || method.ContainingType?.TypeKind == TypeKind.Interface)
                    return $"'{method.Name}' is virtual, abstract, override, extern or an interface member";
                if (IsInPartialType(method.ContainingType))
                    return $"'{method.Name}' is declared in a partial type, whose other parts could add an overload";
                if (method.IsPartialDefinition)
                {
                    if (method.PartialImplementationPart is not { } impl) return $"'{method.Name}' is a partial definition with no body";
                    method = impl;
                    refs = method.DeclaringSyntaxReferences;
                }
                if (refs.Length != 1 || refs[0].SyntaxTree != _model.SyntaxTree)
                    return $"'{method.Name}' does not have exactly one declaration in the analysed file";

                if (!_inProgress.Add(method)) return $"cycle: '{method.Name}' is already being proved";
                try
                {
                    var returns = ReturnExpressions(refs[0].GetSyntax());
                    if (returns is null) return $"'{method.Name}' has no body to prove";
                    if (returns.Count == 0) return $"'{method.Name}' returns nothing provable";
                    foreach (var r in returns)
                    {
                        if (r is null) return $"'{method.Name}' has a return with no value";
                        if (StripParensAndBang(r).IsKind(SyntaxKind.NullLiteralExpression)) continue;
                        var why = ProveQuoted(r, depth + 1);
                        if (why is not null) return $"'{method.Name}' returns '{r}': {why}";
                    }
                    return returns.Any(r => !StripParensAndBang(r!).IsKind(SyntaxKind.NullLiteralExpression))
                        ? null
                        : $"'{method.Name}' only returns null";
                }
                finally
                {
                    _inProgress.Remove(method);
                }
            }

            private static bool IsInPartialType(INamedTypeSymbol? type)
            {
                for (var t = type; t is not null; t = t.ContainingType)
                {
                    foreach (var r in t.DeclaringSyntaxReferences)
                    {
                        if (r.GetSyntax() is TypeDeclarationSyntax tds
                            && tds.Modifiers.Any(SyntaxKind.PartialKeyword))
                            return true;
                    }
                }
                return false;
            }

            /// <summary>Every return of the body, nested lambdas' returns included (fail-safe). Null: no body.</summary>
            private static List<ExpressionSyntax?>? ReturnExpressions(SyntaxNode declaration)
            {
                var (body, arrow) = declaration switch
                {
                    MethodDeclarationSyntax m => (m.Body, m.ExpressionBody),
                    LocalFunctionStatementSyntax f => (f.Body, f.ExpressionBody),
                    _ => (null, null),
                };
                if (arrow is not null) return new List<ExpressionSyntax?> { arrow.Expression };
                if (body is null) return null;
                if (body.DescendantNodes().OfType<YieldStatementSyntax>().Any()) return new List<ExpressionSyntax?> { null };
                return body.DescendantNodes().OfType<ReturnStatementSyntax>().Select(r => r.Expression).ToList();
            }

            private string? ProveConcatenation(BinaryExpressionSyntax b, int depth)
            {
                if (_model.GetTypeInfo(b).Type?.SpecialType != SpecialType.System_String)
                    return "a + whose result is not a string";

                var leaves = new List<ExpressionSyntax>();
                Flatten(b, leaves);
                var proved = 0;
                foreach (var leaf in leaves)
                {
                    var x = StripParensAndBang(leaf);
                    if (x is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
                    {
                        if (lit.Token.ValueText == ".") continue;
                        return $"concatenation with the literal {lit} (only \".\" may join quoted names)";
                    }
                    if (_model.GetTypeInfo(x).Type?.SpecialType != SpecialType.System_String)
                        return $"concatenation operand '{x}' is not a string";
                    var why = ProveQuoted(x, depth + 1);
                    if (why is not null) return $"concatenation operand '{x}': {why}";
                    proved++;
                }
                return proved > 0 ? null : "a concatenation with no quoted operand";
            }

            private static void Flatten(ExpressionSyntax e, List<ExpressionSyntax> leaves)
            {
                var x = StripParens(e);
                if (x is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression))
                {
                    Flatten(b.Left, leaves);
                    Flatten(b.Right, leaves);
                }
                else
                {
                    leaves.Add(x);
                }
            }

            private string? ProveIdentifier(IdentifierNameSyntax id, int depth)
            {
                var symbol = _model.GetSymbolInfo(id).Symbol;
                switch (symbol)
                {
                    case null: return $"'{id}' does not bind";
                    case IParameterSymbol p: return $"'{p.Name}' is a parameter";
                    case IFieldSymbol f: return $"'{f.Name}' is a field";
                    case IPropertySymbol pr: return $"'{pr.Name}' is a property";
                    case ILocalSymbol local: return ProveLocal(local, depth);
                    default: return $"'{id}' is a {symbol.Kind}";
                }
            }

            /// <summary>Rule 5: exactly one write, by the initialiser or the outermost pattern designation.</summary>
            private string? ProveLocal(ILocalSymbol local, int depth)
            {
                if (local.IsRef) return $"'{local.Name}' is a ref local";
                if (local.DeclaringSyntaxReferences.Length != 1) return $"'{local.Name}' has no single declaration";
                if (!_inProgress.Add(local)) return $"cycle: '{local.Name}' is already being proved";
                try
                {
                    var declaration = local.DeclaringSyntaxReferences[0].GetSyntax();
                    ExpressionSyntax source;
                    switch (declaration)
                    {
                        case VariableDeclaratorSyntax { Initializer: { } init, Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } }:
                            source = init.Value;
                            break;
                        case VariableDeclaratorSyntax:
                            return $"'{local.Name}' is declared without an initialiser, or outside a plain local declaration";
                        case SingleVariableDesignationSyntax designation:
                            if (OutermostPatternSubject(designation) is not { } subject)
                                return $"'{local.Name}' is designated somewhere other than an is-pattern's outermost designation";
                            source = subject;
                            break;
                        default:
                            return $"'{local.Name}' is declared by a {declaration.Kind()}";
                    }

                    if (declaration.Ancestors().OfType<GlobalStatementSyntax>().Any())
                        return $"'{local.Name}' is declared in a top-level statement";

                    var member = (SyntaxNode?)declaration.Ancestors()
                                     .FirstOrDefault(a => a is MemberDeclarationSyntax and not GlobalStatementSyntax)
                                 ?? declaration.SyntaxTree.GetRoot();
                    var write = FirstNonReadReference(local, member);
                    if (write is not null) return $"'{local.Name}' is written again: {write}";

                    var why = ProveQuoted(source, depth + 1);
                    return why is null ? null : $"'{local.Name}' comes from '{source}': {why}";
                }
                finally
                {
                    _inProgress.Remove(local);
                }
            }

            /// <summary>
            /// C3: the designation must be the OUTERMOST pattern's own: <c>T v</c>, top-level <c>var v</c>, or
            /// <c>{ } v</c> with no subpatterns, wrapped only in <c>not</c> and parentheses, directly under an
            /// <c>is</c>. Returns the <c>is</c> expression's subject, or null.
            /// </summary>
            private static ExpressionSyntax? OutermostPatternSubject(SingleVariableDesignationSyntax designation)
            {
                PatternSyntax pattern;
                switch (designation.Parent)
                {
                    case DeclarationPatternSyntax d:
                        pattern = d;
                        break;
                    case VarPatternSyntax v:
                        pattern = v;
                        break;
                    case RecursivePatternSyntax r when r.Designation == designation
                                                     && r.PositionalPatternClause is null
                                                     && (r.PropertyPatternClause is null || r.PropertyPatternClause.Subpatterns.Count == 0):
                        pattern = r;
                        break;
                    default:
                        return null;
                }

                SyntaxNode node = pattern;
                while (node.Parent is UnaryPatternSyntax or ParenthesizedPatternSyntax)
                    node = node.Parent;
                return node.Parent is IsPatternExpressionSyntax isp && isp.Pattern == node ? isp.Expression : null;
            }

            /// <summary>C6: every reference in the member, lambdas and local functions included, must be a pure read.</summary>
            private string? FirstNonReadReference(ILocalSymbol local, SyntaxNode member)
            {
                foreach (var id in member.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if (id.Identifier.ValueText != local.Name) continue;
                    var bound = _model.GetSymbolInfo(id).Symbol;
                    if (bound is null) return $"'{id}' at line {Line(id)} does not bind, so it could be a write";
                    if (!SymbolEqualityComparer.Default.Equals(bound, local)) continue;

                    var op = _model.GetOperation(id);
                    if (op is not ILocalReferenceOperation) return $"reference at line {Line(id)} has no local-reference operation";

                    var parent = op.Parent;
                    while (parent is IParenthesizedOperation) parent = parent.Parent;
                    switch (parent)
                    {
                        case IAssignmentOperation a when IsWithin(op, a.Target):
                            return $"assigned at line {Line(id)}";
                        case IIncrementOrDecrementOperation:
                            return $"incremented or decremented at line {Line(id)}";
                        case IArgumentOperation arg when arg.Parameter is null || arg.Parameter.RefKind != RefKind.None:
                            return $"passed by reference at line {Line(id)}";
                        case IAddressOfOperation:
                            return $"address taken at line {Line(id)}";
                    }
                    for (var p = op.Parent; p is not null; p = p.Parent)
                    {
                        if (p is IDeconstructionAssignmentOperation d && IsWithin(op, d.Target))
                            return $"a deconstruction target at line {Line(id)}";
                        if (p.Syntax is StatementSyntax) break;
                    }
                    for (SyntaxNode? n = id.Parent; n is not null and not StatementSyntax; n = n.Parent)
                    {
                        if (n is RefExpressionSyntax) return $"taken by ref at line {Line(id)}";
                        if (n is ArgumentSyntax a && !a.RefKindKeyword.IsKind(SyntaxKind.None)) return $"passed by reference at line {Line(id)}";
                    }
                }
                return null;
            }

            private static bool IsWithin(IOperation op, IOperation container) =>
                container.Syntax.Span.Contains(op.Syntax.Span);

            private static int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

            private static string Signature(IMethodSymbol m)
            {
                var type = m.ContainingType;
                if (type is null || type.ContainingType is not null || type.IsGenericType || m.IsGenericMethod) return "";
                var parameters = string.Join(",", m.Parameters.Select(p =>
                    (p.RefKind == RefKind.None ? "" : p.RefKind.ToString().ToLowerInvariant() + " ") + p.Type.ToDisplayString()));
                return (m.IsStatic ? "static " : "") + m.ReturnType.ToDisplayString() + " "
                    + type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName + "." + m.Name
                    + "(" + parameters + ")";
            }
        }

        private static ExpressionSyntax StripParens(ExpressionSyntax e)
        {
            while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
            return e;
        }

        private static ExpressionSyntax StripParensAndBang(ExpressionSyntax e)
        {
            while (true)
            {
                switch (e)
                {
                    case ParenthesizedExpressionSyntax p: e = p.Expression; continue;
                    case PostfixUnaryExpressionSyntax u when u.IsKind(SyntaxKind.SuppressNullableWarningExpression): e = u.Operand; continue;
                    default: return e;
                }
            }
        }
    }
}
