/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-1 / INV-2 / INV-3 guards for <see cref="ExecutionPlanParser"/> (lane plan-parser-schema-names):
/// every element name and attribute name read from showplan XML by <c>Data/Services/ExecutionPlanParser.cs</c>
/// must be declared in <c>Tests/SQLTriage.Tests/Fixtures/showplan-declared-names.json</c> (extracted from SSMS 21
/// <c>showplanxml.xsd</c> version 1.599), unless explicitly listed in <see cref="AllowList"/> with a reason.
///
/// <para><b>Shapes collected structurally with Roslyn:</b>
/// (a) string literal compared via <c>==</c> or <c>!=</c> with <c>.Name.LocalName</c> (either side, including
/// conditional access such as <c>e.Parent?.Name.LocalName</c>);
/// (a2) string literal in an <c>is</c> pattern on <c>.Name.LocalName</c> (for example <c>is "X" or "Y"</c>);
/// (b) string-literal first argument of <c>.Attribute("X")</c> or <c>?.Attribute("X")</c>;
/// (c) <c>Ns + "X"</c> or <c>XName.Get("X", ...)</c> (shape (c) has 0 uses at the base; kept so any future
/// XName read in <c>ExecutionPlanParser.cs</c> is checked automatically);
/// (d) string-literal entries of <c>MetaElementNames</c>;
/// (e) string-literal argument passed to any parser-local helper method or local function whose corresponding
/// parameter flows into <c>.Attribute(param)</c> (attribute kind, e.g. <c>Attr</c>) or <c>.Name.LocalName == param</c>
/// (element kind, e.g. <c>ExtractColumnList</c>).</para>
/// </summary>
public sealed class ExecutionPlanParserSchemaNamesTests
{
    private readonly ITestOutputHelper _out;

    public ExecutionPlanParserSchemaNamesTests(ITestOutputHelper output) => _out = output;

    public enum SchemaNameKind
    {
        Element,
        Attribute,
    }

    public sealed record SchemaRead(int Line, SchemaNameKind Kind, string Shape, string Name);

    public sealed record AllowListEntry(string Name, SchemaNameKind Kind, string Reason);

    /// <summary>
    /// Undeclared showplan reads that are allowed, each with a one-line reason. EMPTY since lane
    /// bundle-code-hotspots-and-plan-viewer (I3): the five pre-existing entries (MemoryGrant, BuildColumn,
    /// EstimateExecutions, ActualReadAheadReads, CreationTime) were deleted or renamed to their declared twins.
    /// Keep it empty: a new undeclared read is a defect, not a row.
    /// </summary>
    public static readonly AllowListEntry[] AllowList = [];

    private sealed class ShowplanDeclaredNamesFixture
    {
        [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
        [JsonPropertyName("xsdVersion")] public string XsdVersion { get; set; } = string.Empty;
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
        [JsonPropertyName("elements")] public List<string> Elements { get; set; } = [];
        [JsonPropertyName("attributes")] public List<string> Attributes { get; set; } = [];
    }

    private static ShowplanDeclaredNamesFixture LoadFixture()
    {
        var repoRoot = RawPassedScan.RepoRoot().FullName;
        var path = Path.Combine(repoRoot, "Tests", "SQLTriage.Tests", "Fixtures", "showplan-declared-names.json");
        Assert.True(File.Exists(path), $"Declared showplan names fixture not found at {path}");
        var fixture = JsonSerializer.Deserialize<ShowplanDeclaredNamesFixture>(File.ReadAllText(path));
        Assert.NotNull(fixture);
        return fixture!;
    }

    internal static List<SchemaRead> CollectReads(string csharpSource, string filePath = "")
    {
        var tree = CSharpSyntaxTree.ParseText(csharpSource, DdlHoleProvenance.ParseOptions, filePath);
        var root = tree.GetRoot();
        var reads = new List<SchemaRead>();

        // Discover shape (e) parser-local helpers whose parameter reaches .Attribute(param) or .Name.LocalName == param.
        var helperParamRules = DiscoverHelperParameterRules(root);

        // (d) MetaElementNames initializer entries.
        foreach (var declarator in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (declarator.Identifier.ValueText != "MetaElementNames" || declarator.Initializer?.Value is not { } initVal)
                continue;

            if (initVal is CollectionExpressionSyntax coll)
            {
                foreach (var el in coll.Elements.OfType<ExpressionElementSyntax>())
                {
                    if (TryGetStringLiteral(el.Expression, out var name))
                        reads.Add(new SchemaRead(LineNumber(el.Expression), SchemaNameKind.Element, "d:MetaElementNames", name));
                }
            }
            else
            {
                foreach (var init in initVal.DescendantNodesAndSelf().OfType<InitializerExpressionSyntax>())
                {
                    foreach (var expr in init.Expressions)
                    {
                        if (TryGetStringLiteral(expr, out var name))
                            reads.Add(new SchemaRead(LineNumber(expr), SchemaNameKind.Element, "d:MetaElementNames", name));
                    }
                }
            }
        }

        // Walk syntax nodes in source order for shapes (a), (a2), (b), (c), (e).
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                // (a) Binary == or != with .Name.LocalName on either side, and (c) Ns + "X".
                case BinaryExpressionSyntax bin:
                {
                    if (bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression))
                    {
                        if (IsNameLocalNameAccess(bin.Left) && TryGetStringLiteral(bin.Right, out var rightName))
                            reads.Add(new SchemaRead(LineNumber(bin.Right), SchemaNameKind.Element, "a:LocalName==", rightName));
                        else if (IsNameLocalNameAccess(bin.Right) && TryGetStringLiteral(bin.Left, out var leftName))
                            reads.Add(new SchemaRead(LineNumber(bin.Left), SchemaNameKind.Element, "a:==LocalName", leftName));
                    }
                    else if (bin.IsKind(SyntaxKind.AddExpression))
                    {
                        // Shape (c): Ns + "X" (0 uses at the base; kept to guard future XName reads).
                        if (IsNsIdentifier(bin.Left) && TryGetStringLiteral(bin.Right, out var nsElName))
                            reads.Add(new SchemaRead(LineNumber(bin.Right), SchemaNameKind.Element, "c:Ns+", nsElName));
                    }
                    break;
                }

                // (a2) .Name.LocalName is "X" or "Y".
                case IsPatternExpressionSyntax isPat when IsNameLocalNameAccess(isPat.Expression):
                {
                    foreach (var cp in isPat.Pattern.DescendantNodesAndSelf().OfType<ConstantPatternSyntax>())
                    {
                        if (TryGetStringLiteral(cp.Expression, out var patName))
                            reads.Add(new SchemaRead(LineNumber(cp), SchemaNameKind.Element, "a2:LocalName_is", patName));
                    }
                    break;
                }

                // (b) .Attribute("X"), (c) XName.Get("X", ...), and (e) calls to parser-local helpers.
                case InvocationExpressionSyntax inv:
                {
                    var args = inv.ArgumentList.Arguments;
                    if (IsAttributeInvocation(inv) && args.Count >= 1 && TryGetStringLiteral(args[0].Expression, out var attrName))
                    {
                        reads.Add(new SchemaRead(LineNumber(args[0]), SchemaNameKind.Attribute, "b:Attribute", attrName));
                    }
                    else if (IsXNameGetInvocation(inv) && args.Count >= 1 && TryGetStringLiteral(args[0].Expression, out var xnameEl))
                    {
                        // Shape (c): XName.Get("X", ...) (0 uses at the base; kept to guard future XName reads).
                        reads.Add(new SchemaRead(LineNumber(args[0]), SchemaNameKind.Element, "c:XName.Get", xnameEl));
                    }
                    else if (InvokedSimpleName(inv) is { } invokedName
                             && helperParamRules.TryGetValue(invokedName, out var rules))
                    {
                        foreach (var rule in rules)
                        {
                            var arg = ResolveArgument(args, rule.ParamIndex, rule.ParamName);
                            if (arg is not null && TryGetStringLiteral(arg.Expression, out var helperArgValue))
                            {
                                reads.Add(new SchemaRead(LineNumber(arg), rule.Kind, $"e:{invokedName}", helperArgValue));
                            }
                        }
                    }
                    break;
                }
            }
        }

        return reads
            .OrderBy(r => r.Line)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
    }

    private sealed record HelperParamRule(int ParamIndex, string ParamName, SchemaNameKind Kind);

    private static Dictionary<string, List<HelperParamRule>> DiscoverHelperParameterRules(SyntaxNode root)
    {
        var result = new Dictionary<string, List<HelperParamRule>>(StringComparer.Ordinal);

        foreach (var fn in root.DescendantNodes().Where(n => n is MethodDeclarationSyntax or LocalFunctionStatementSyntax))
        {
            var (fnName, paramList) = fn switch
            {
                MethodDeclarationSyntax m => (m.Identifier.ValueText, (ParameterListSyntax?)m.ParameterList),
                LocalFunctionStatementSyntax lf => (lf.Identifier.ValueText, (ParameterListSyntax?)lf.ParameterList),
                _ => (string.Empty, (ParameterListSyntax?)null),
            };
            if (string.IsNullOrEmpty(fnName) || paramList is null || paramList.Parameters.Count == 0)
                continue;

            var paramIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < paramList.Parameters.Count; i++)
                paramIndexByName[paramList.Parameters[i].Identifier.ValueText] = i;

            var ownedNodes = fn.DescendantNodes()
                .Where(n => NearestFunctionAncestor(n) == fn);

            foreach (var n in ownedNodes)
            {
                if (n is InvocationExpressionSyntax inv
                    && IsAttributeInvocation(inv)
                    && inv.ArgumentList.Arguments.Count >= 1
                    && UnwrapParens(inv.ArgumentList.Arguments[0].Expression) is IdentifierNameSyntax attrId
                    && paramIndexByName.TryGetValue(attrId.Identifier.ValueText, out var attrIdx)
                    && !IsShadowedByLambda(attrId, fn, attrId.Identifier.ValueText))
                {
                    AddRule(result, fnName, new HelperParamRule(attrIdx, attrId.Identifier.ValueText, SchemaNameKind.Attribute));
                }
                else if (n is BinaryExpressionSyntax bin
                         && (bin.IsKind(SyntaxKind.EqualsExpression) || bin.IsKind(SyntaxKind.NotEqualsExpression)))
                {
                    IdentifierNameSyntax? elId = null;
                    if (IsNameLocalNameAccess(bin.Left) && UnwrapParens(bin.Right) is IdentifierNameSyntax rightId)
                        elId = rightId;
                    else if (IsNameLocalNameAccess(bin.Right) && UnwrapParens(bin.Left) is IdentifierNameSyntax leftId)
                        elId = leftId;

                    if (elId is not null
                        && paramIndexByName.TryGetValue(elId.Identifier.ValueText, out var elIdx)
                        && !IsShadowedByLambda(elId, fn, elId.Identifier.ValueText))
                    {
                        AddRule(result, fnName, new HelperParamRule(elIdx, elId.Identifier.ValueText, SchemaNameKind.Element));
                    }
                }
            }
        }

        return result;
    }

    private static void AddRule(Dictionary<string, List<HelperParamRule>> map, string fnName, HelperParamRule rule)
    {
        if (!map.TryGetValue(fnName, out var list))
        {
            list = new List<HelperParamRule>();
            map[fnName] = list;
        }
        if (!list.Contains(rule))
            list.Add(rule);
    }

    private static SyntaxNode? NearestFunctionAncestor(SyntaxNode node)
    {
        for (var p = node.Parent; p is not null; p = p.Parent)
        {
            if (p is MethodDeclarationSyntax or LocalFunctionStatementSyntax)
                return p;
        }
        return null;
    }

    private static bool IsShadowedByLambda(SyntaxNode node, SyntaxNode stopAt, string identifier)
    {
        for (var p = node.Parent; p is not null && p != stopAt; p = p.Parent)
        {
            switch (p)
            {
                case SimpleLambdaExpressionSyntax sl when sl.Parameter.Identifier.ValueText == identifier:
                    return true;
                case ParenthesizedLambdaExpressionSyntax pl when pl.ParameterList.Parameters.Any(x => x.Identifier.ValueText == identifier):
                    return true;
            }
        }
        return false;
    }

    private static ArgumentSyntax? ResolveArgument(SeparatedSyntaxList<ArgumentSyntax> args, int paramIndex, string paramName)
    {
        foreach (var arg in args)
        {
            if (arg.NameColon?.Name.Identifier.ValueText == paramName)
                return arg;
        }
        if (paramIndex < args.Count && args[paramIndex].NameColon is null)
            return args[paramIndex];
        return null;
    }

    private static ExpressionSyntax UnwrapParens(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax p)
            expr = p.Expression;
        return expr;
    }

    private static bool TryGetStringLiteral(ExpressionSyntax expr, out string value)
    {
        expr = UnwrapParens(expr);
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            value = lit.Token.ValueText;
            return true;
        }
        if (expr is InterpolatedStringExpressionSyntax interp
            && interp.Contents.Count > 0
            && interp.Contents.All(c => c is InterpolatedStringTextSyntax))
        {
            value = string.Concat(interp.Contents.Cast<InterpolatedStringTextSyntax>().Select(t => t.TextToken.ValueText));
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool EndsWithMemberName(ExpressionSyntax expr, string memberName)
    {
        expr = UnwrapParens(expr);
        return expr switch
        {
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText == memberName,
            MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText == memberName,
            ConditionalAccessExpressionSyntax ca => EndsWithMemberName(ca.WhenNotNull, memberName),
            _ => false,
        };
    }

    private static bool IsNameLocalNameAccess(ExpressionSyntax expr)
    {
        expr = UnwrapParens(expr);
        return expr switch
        {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "LocalName" } ma
                => EndsWithMemberName(ma.Expression, "Name"),
            ConditionalAccessExpressionSyntax ca => ca.WhenNotNull switch
            {
                MemberBindingExpressionSyntax { Name.Identifier.ValueText: "LocalName" }
                    => EndsWithMemberName(ca.Expression, "Name"),
                _ => IsNameLocalNameAccess(ca.WhenNotNull),
            },
            _ => false,
        };
    }

    private static bool IsNsIdentifier(ExpressionSyntax expr)
    {
        expr = UnwrapParens(expr);
        return expr switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "Ns" } => true,
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Ns" } => true,
            _ => false,
        };
    }

    private static bool IsAttributeInvocation(InvocationExpressionSyntax inv) =>
        inv.Expression switch
        {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Attribute" } => true,
            MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Attribute" } => true,
            _ => false,
        };

    private static bool IsXNameGetInvocation(InvocationExpressionSyntax inv)
    {
        if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Get" } ma)
            return false;
        var target = UnwrapParens(ma.Expression);
        return target switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "XName" } => true,
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "XName" } => true,
            _ => false,
        };
    }

    private static string? InvokedSimpleName(InvocationExpressionSyntax inv)
    {
        SimpleNameSyntax? name = inv.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name,
            MemberBindingExpressionSyntax b => b.Name,
            SimpleNameSyntax s => s,
            _ => null,
        };
        return name?.Identifier.ValueText;
    }

    private static int LineNumber(SyntaxNode node) =>
        node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    [Fact]
    public void Fixture_Declares_Showplan_Elements_And_Attributes()
    {
        var fixture = LoadFixture();

        Assert.Equal("showplanxml.xsd", fixture.Source);
        Assert.Equal("1.599", fixture.XsdVersion);
        Assert.False(string.IsNullOrWhiteSpace(fixture.Sha256));

        Assert.Contains("PlanAffectingConvert", fixture.Elements);
        Assert.Contains("RelOp", fixture.Elements);
        Assert.Contains("ConvertIssue", fixture.Attributes);
        Assert.Contains("NoJoinPredicate", fixture.Attributes);

        Assert.DoesNotContain("NonSARGableReason", fixture.Elements);
        Assert.DoesNotContain("FromType", fixture.Attributes);
        Assert.DoesNotContain("ToType", fixture.Attributes);
    }

    [Fact]
    public void Collector_SelfTest_Finds_Every_Shape_A_Through_E()
    {
        const string probe = @"
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
class Probe
{
    private static readonly XNamespace Ns = ""http://schemas.microsoft.com/sqlserver/2004/07/showplan"";
    private static readonly HashSet<string> MetaElementNames = [""ElMeta1"", ""ElMeta2""];

    static void Run(XElement e)
    {
        static string? Attr(XElement x, string name) => x.Attribute(name)?.Value;
        _ = e.Name.LocalName == ""ElEqLeft"";
        _ = ""ElEqRight"" == e.Parent?.Name.LocalName;
        _ = e.Name.LocalName != ""ElNeq"";
        _ = e.Name.LocalName is ""ElPat1"" or ""ElPat2"";
        _ = e.Attribute(""AttrDirect"");
        _ = e?.Attribute(""AttrCond"");
        _ = Ns + ""ElNsPlus"";
        _ = XName.Get(""ElXNameGet"", ""http://schemas.microsoft.com/sqlserver/2004/07/showplan"");
        _ = Attr(e, ""AttrViaHelper"");
        ExtractColumnList(e, ""ElViaHelper"", ""IgnoredPropertyLabel"");
    }

    static void ExtractColumnList(XElement opEl, string elementName, string label)
    {
        _ = opEl.Elements().FirstOrDefault(c => c.Name.LocalName == elementName);
    }
}";

        var reads = CollectReads(probe, "Probe.cs");
        var actual = reads.Select(r => (r.Name, r.Kind)).ToList();

        Assert.Contains(("ElMeta1", SchemaNameKind.Element), actual);
        Assert.Contains(("ElMeta2", SchemaNameKind.Element), actual);
        Assert.Contains(("ElEqLeft", SchemaNameKind.Element), actual);
        Assert.Contains(("ElEqRight", SchemaNameKind.Element), actual);
        Assert.Contains(("ElNeq", SchemaNameKind.Element), actual);
        Assert.Contains(("ElPat1", SchemaNameKind.Element), actual);
        Assert.Contains(("ElPat2", SchemaNameKind.Element), actual);
        Assert.Contains(("AttrDirect", SchemaNameKind.Attribute), actual);
        Assert.Contains(("AttrCond", SchemaNameKind.Attribute), actual);
        Assert.Contains(("ElNsPlus", SchemaNameKind.Element), actual);
        Assert.Contains(("ElXNameGet", SchemaNameKind.Element), actual);
        Assert.Contains(("AttrViaHelper", SchemaNameKind.Attribute), actual);
        Assert.Contains(("ElViaHelper", SchemaNameKind.Element), actual);
        Assert.DoesNotContain(reads, r => r.Name == "IgnoredPropertyLabel");
    }

    [Fact]
    public void Every_Name_ExecutionPlanParser_Reads_Is_Declared_In_Showplan_Schema_Or_AllowListed()
    {
        var repoRoot = RawPassedScan.RepoRoot().FullName;
        var parserPath = Path.Combine(repoRoot, "Data", "Services", "ExecutionPlanParser.cs");
        Assert.True(File.Exists(parserPath), $"ExecutionPlanParser.cs not found at {parserPath}");

        var fixture = LoadFixture();
        var declaredElements = new HashSet<string>(fixture.Elements, StringComparer.Ordinal);
        var declaredAttributes = new HashSet<string>(fixture.Attributes, StringComparer.Ordinal);

        var reads = CollectReads(File.ReadAllText(parserPath), parserPath);
        _out.WriteLine($"ExecutionPlanParser.cs showplan reads collected: {reads.Count}");
        foreach (var r in reads)
            _out.WriteLine($"  line {r.Line,4}: [{r.Kind,-9}] {r.Name} ({r.Shape})");

        Assert.True(reads.Count >= 60,
            $"Expected Roslyn census over ExecutionPlanParser.cs to collect at least 60 showplan reads, but found {reads.Count}.");

        // Allow-list hygiene: unique (Name, Kind), single-line non-blank reason, still read and still undeclared.
        var duplicateAllow = AllowList
            .GroupBy(a => (a.Name, a.Kind))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key.Kind}:{g.Key.Name}")
            .ToList();
        Assert.True(duplicateAllow.Count == 0,
            "Duplicate entries in AllowList: " + string.Join(", ", duplicateAllow));

        var badReasons = AllowList
            .Where(a => string.IsNullOrWhiteSpace(a.Reason) || a.Reason.Contains('\n') || a.Reason.Contains('\r'))
            .Select(a => $"{a.Kind}:{a.Name}")
            .ToList();
        Assert.True(badReasons.Count == 0,
            "AllowList entries must have a single-line non-blank reason: " + string.Join(", ", badReasons));

        var allowSet = AllowList.Select(a => (a.Name, a.Kind)).ToHashSet();

        bool IsDeclared(string name, SchemaNameKind kind) =>
            kind == SchemaNameKind.Element ? declaredElements.Contains(name) : declaredAttributes.Contains(name);

        var staleAllow = AllowList
            .Where(a => IsDeclared(a.Name, a.Kind) || !reads.Any(r => r.Name == a.Name && r.Kind == a.Kind))
            .Select(a => $"{a.Kind}:{a.Name}")
            .ToList();
        Assert.True(staleAllow.Count == 0,
            "Stale AllowList entry (now declared in fixture or no longer read by ExecutionPlanParser.cs): " + string.Join(", ", staleAllow));

        var undeclared = reads
            .Where(r => !IsDeclared(r.Name, r.Kind) && !allowSet.Contains((r.Name, r.Kind)))
            .Select(r => $"Data/Services/ExecutionPlanParser.cs:{r.Line} [{r.Kind}] \"{r.Name}\" ({r.Shape})")
            .ToList();

        Assert.True(undeclared.Count == 0,
            "INV-1 failed: ExecutionPlanParser.cs reads element or attribute names not declared in showplanxml.xsd (version " +
            fixture.XsdVersion + "):\n  " + string.Join("\n  ", undeclared));
    }

    [Fact]
    public void P02_Fixture_Surfaces_Statement_Level_Implicit_Convert_Warning_On_StatementSignals()
    {
        var repoRoot = RawPassedScan.RepoRoot().FullName;
        var p02Path = Path.Combine(repoRoot, "Tests", "SQLTriage.Tests", "Fixtures", "PlanProbe", "P02.sqlplan");
        Assert.True(File.Exists(p02Path), $"P02.sqlplan not found at {p02Path}");

        var xml = File.ReadAllText(p02Path);

        var graph = ExecutionPlanParser.Parse(xml);
        Assert.NotNull(graph.StatementSignals);
        Assert.Contains(graph.StatementSignals!.Warnings, w => w.Contains("Implicit Convert", StringComparison.Ordinal));

        var graphs = ExecutionPlanParser.ParseStatements(xml);
        var single = Assert.Single(graphs);
        Assert.NotNull(single.StatementSignals);
        Assert.Contains(single.StatementSignals!.Warnings, w => w.Contains("Implicit Convert", StringComparison.Ordinal));

        using var doc = JsonDocument.Parse(ExecutionPlanParser.ParseToJson(xml));
        var jsonWarnings = doc.RootElement[0]
            .GetProperty("statementSignals")
            .GetProperty("warnings")
            .EnumerateArray()
            .Select(e => e.GetString() ?? string.Empty)
            .ToList();
        Assert.Contains(jsonWarnings, w => w.Contains("Implicit Convert", StringComparison.Ordinal));
    }

    [Fact]
    public void Synthetic_RelOp_NoJoinPredicate_Warning_Still_Populates_Node_Warnings()
    {
        const string xml = @"<?xml version=""1.0"" encoding=""utf-16""?>
<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"" Version=""1.5"" Build=""16.0.4275.2"">
  <BatchSequence><Batch><Statements>
    <StmtSimple StatementText=""SELECT 1"" StatementId=""1"" StatementCompId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""0.5"">
      <QueryPlan CachedPlanSize=""16"">
        <RelOp NodeId=""0"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.5"">
          <Warnings NoJoinPredicate=""true"" />
          <NestedLoops Optimized=""0"" />
        </RelOp>
      </QueryPlan>
    </StmtSimple>
  </Statements></Batch></BatchSequence>
</ShowPlanXML>";

        var graph = ExecutionPlanParser.Parse(xml);
        var relOpNode = Assert.Single(graph.Nodes.Where(n => n.Id == 0));
        Assert.Contains("No Join Predicate", relOpNode.Warnings);
        Assert.Equal("No Join Predicate", relOpNode.Properties["Warning Details"]);
        Assert.NotNull(graph.StatementSignals);
        Assert.Empty(graph.StatementSignals!.Warnings);
    }
}
