/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (K15, findings W3-01 and W3-08, lane antigravity-waves-1-7-land): the shell header wraps instead of
/// overflowing, and the shell's one scroll container, <c>.app-content</c>, never hides horizontal overflow: with
/// <c>overflow-y: auto</c> its overflow-x computes to auto, so a page wider than the box (a wide grid with no
/// scroll wrapper of its own) can be scrolled sideways. <c>overflow-x: hidden</c> there clipped that content out
/// of reach, and hid the header overflow instead of fixing it.
///
/// <para><b>PER RULE BLOCK, not per file.</b> The declarations are read from the rule whose selector is exactly the
/// one named, by <see cref="CssRules.Parse"/>: comments stripped, braces matched, one level of <c>@media</c>
/// followed. The old test asked whether <c>min-width: 0;</c>, <c>overflow-x: hidden;</c> and <c>flex-wrap: wrap;</c>
/// appear ANYWHERE in app.css (4, 3 and 33 times at the base), so it passed whatever the header rules said.
/// This is a small parser written here, not a CSS engine: it does not resolve the cascade or specificity, so a
/// later rule with another selector that undoes these declarations is outside it. The render proof (the header at
/// 1000 px on three pages) is the gate's.</para>
/// </summary>
public class ShellHeaderOverflowCssTests
{
    private static IReadOnlyList<CssRules.Rule> AppCss() =>
        CssRules.Parse(File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot", "css", "app.css")));

    private static Dictionary<string, string> Block(IReadOnlyList<CssRules.Rule> rules, string selector, string media = "")
    {
        var blocks = rules.Where(r => r.Selector == selector && r.Media == media).ToList();
        Assert.True(blocks.Count > 0, $"app.css has no rule block for `{selector}`" + (media.Length > 0 ? " inside " + media : ""));
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var block in blocks)
            foreach (var kv in block.Declarations) merged[kv.Key] = kv.Value;
        return merged;
    }

    private static void Has(Dictionary<string, string> block, string selector, string property, string value) =>
        Assert.True(block.TryGetValue(property, out var actual) && actual == value,
            $"`{selector}` must declare `{property}: {value}`; it declares " + (actual == null ? "nothing for it" : "`" + actual + "`"));

    /// <summary>W3-01. Red at 1e948d59: the block declared <c>overflow-x: hidden</c>.</summary>
    [Fact]
    public void App_content_scrolls_and_never_hides_horizontal_overflow()
    {
        var rules = AppCss();
        var block = Block(rules, ".app-content");
        Has(block, ".app-content", "min-width", "0");
        Has(block, ".app-content", "overflow-y", "auto");

        // In EVERY rule for .app-content, at any width: a hidden or clipped x axis puts wide content out of reach.
        var hiding = rules.Where(r => r.Selector == ".app-content")
            .SelectMany(r => r.Declarations.Where(d =>
                    (d.Key == "overflow-x" || d.Key == "overflow") && Regex.IsMatch(d.Value, @"\b(hidden|clip)\b"))
                .Select(d => (r.Media.Length > 0 ? r.Media + " " : "") + ".app-content { " + d.Key + ": " + d.Value + " }"))
            .ToList();
        Assert.True(hiding.Count == 0,
            ".app-content is the shell's one scroll container and must not hide horizontal overflow (W3-01): " + string.Join("; ", hiding));
    }

    /// <summary>W3-08: each header rule block carries its own wrapping declarations.</summary>
    [Fact]
    public void The_header_rule_blocks_wrap_and_may_shrink()
    {
        var rules = AppCss();
        foreach (var selector in new[] { ".global-toolbar", ".global-toolbar-left", ".global-user-actions" })
        {
            var block = Block(rules, selector);
            Has(block, selector, "display", "flex");
            Has(block, selector, "flex-wrap", "wrap");
            Has(block, selector, "min-width", "0");
        }

        const string narrow = "@media (max-width: 1150px)";
        Has(Block(rules, ".global-toolbar-left", narrow), ".global-toolbar-left in " + narrow, "margin-left", "0");
        Has(Block(rules, ".global-user-actions", narrow), ".global-user-actions in " + narrow, "margin-right", "0");
        Assert.True(Block(rules, ".global-toolbar", narrow).ContainsKey("padding"), ".global-toolbar must tighten its padding in " + narrow);
    }

    /// <summary>TRIPWIRE (a character scan of the layout's markup, not a parse): the three header containers the rule
    /// blocks above style are still in the layout. The render proof is the gate's.</summary>
    [Fact]
    public void The_layout_still_uses_the_three_header_containers_tripwire()
    {
        var layout = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Components", "Layout", "MainLayout.razor"));
        Assert.Contains("<div class=\"global-toolbar\">", layout, StringComparison.Ordinal);
        Assert.Contains("<div class=\"global-toolbar-left\">", layout, StringComparison.Ordinal);
        Assert.Contains("<div class=\"global-user-actions\">", layout, StringComparison.Ordinal);
    }

    [Fact]
    public void Control_the_rule_parser_reads_blocks_media_and_comments()
    {
        var rules = CssRules.Parse(@"
/* .ghost { overflow-x: hidden; } */
.a, .b > .c { min-width: 0; overflow-x: hidden }
@media (max-width: 10px) { .a { min-width: 1px; } }
@keyframes spin { from { top: 0; } to { top: 1px; } }
.a { Overflow-Y : auto; }");

        Assert.DoesNotContain(rules, r => r.Selector == ".ghost");
        Assert.Equal("hidden", Block(rules, ".b > .c")["overflow-x"]);
        var a = Block(rules, ".a");
        Assert.Equal("0", a["min-width"]);
        Assert.Equal("auto", a["overflow-y"]);
        Assert.Equal("1px", Block(rules, ".a", "@media (max-width: 10px)")["min-width"]);
        Assert.DoesNotContain(rules, r => r.Selector == "from" || r.Selector == "to");
    }
}

/// <summary>A small CSS rule-block reader for tests: comments stripped, braces matched, <c>@media</c> and
/// <c>@supports</c> followed one level at a time, other at-rules skipped. Not a CSS engine: no cascade.</summary>
internal static class CssRules
{
    internal sealed record Rule(string Media, string Selector, IReadOnlyDictionary<string, string> Declarations);

    internal static IReadOnlyList<Rule> Parse(string css)
    {
        var rules = new List<Rule>();
        Read(Regex.Replace(css, @"/\*.*?\*/", " ", RegexOptions.Singleline), "", rules);
        return rules;
    }

    private static string OneSpace(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static void Read(string text, string media, List<Rule> rules)
    {
        var at = 0;
        while (at < text.Length)
        {
            var open = text.IndexOf('{', at);
            if (open < 0) break;

            var depth = 1;
            var close = open + 1;
            while (close < text.Length && depth > 0)
            {
                if (text[close] == '{') depth++;
                else if (text[close] == '}') depth--;
                close++;
            }
            if (depth != 0) throw new InvalidOperationException("CSS braces do not match after: " + OneSpace(text.Substring(at, Math.Min(80, text.Length - at))));

            var prelude = text.Substring(at, open - at);
            var statementEnd = prelude.LastIndexOf(';');            // an @import or @charset before the rule
            if (statementEnd >= 0) prelude = prelude.Substring(statementEnd + 1);
            prelude = OneSpace(prelude);
            var body = text.Substring(open + 1, close - open - 2);

            if (prelude.StartsWith("@media", StringComparison.OrdinalIgnoreCase) || prelude.StartsWith("@supports", StringComparison.OrdinalIgnoreCase))
                Read(body, media.Length > 0 ? media + " " + prelude : prelude, rules);
            else if (!prelude.StartsWith("@", StringComparison.Ordinal))
            {
                var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var declaration in body.Split(';'))
                {
                    var colon = declaration.IndexOf(':');
                    if (colon <= 0) continue;
                    declarations[declaration.Substring(0, colon).Trim().ToLowerInvariant()] = OneSpace(declaration.Substring(colon + 1));
                }
                foreach (var selector in prelude.Split(','))
                    rules.Add(new Rule(media, OneSpace(selector), declarations));
            }

            at = close;
        }
    }
}

/// <summary>
/// INVARIANT (K15, finding W3-07; queue item latency-colours-disagree-across-pages): every page that colours a file
/// or drive latency reads the threshold from the ALERT DEFINITION (disk_latency_read, disk_latency_write) and
/// compares it through <c>LiveTileLayout.Level</c> (which calls <c>AlertEvaluationService.IsThresholdBreached</c>),
/// and every reader that turns two <c>sys.dm_io_virtual_file_stats</c> reads into a latency uses the shared delta
/// <c>LiveTileMath.Deltas</c>. No product file and no Config panel adds a latency threshold of its own.
///
/// <para><b>HOW THE SET IS FOUND.</b> A LATENCY READER is a SQL text that calls <c>dm_io_virtual_file_stats(</c>
/// and names an <c>io_stall</c> column (latency is stall time over a count; a reader of the counts alone computes none).
/// Code: the string-literal TOKENS of each member, from the syntax tree of every product <c>.cs</c> file and of the
/// Razor-generated C# (<see cref="PageCsvCellCensusTests.ProductSources"/>; a comment is not a token, so a file that
/// only mentions the view in prose is not a reader). Config: every string value of Config/alert-definitions.json
/// and Config/dashboard-config.json, read with a JSON parser, keyed by the id of the object that holds it.</para>
///
/// <para><b>THREE ARMS.</b> (1) Every code file that holds a reader is registered in <see cref="Readers"/> as the
/// source or as a user of the shared functions (asserted from its own syntax tree); an unregistered one is red.
/// (2) No reader JUDGES the latency inside its SQL (a stall-derived value compared with a number): this test of a
/// SQL text is a regular expression over characters, so arm 2 is a TRIPWIRE, not a guarantee; an alert definition's
/// own query is the source and is not judged. (3) No product code compares a value whose NAME holds Latency or
/// StallMs with a numeric literal of 1 or more (a symbol-name test on the syntax tree).</para>
///
/// <para><b>PREMISE MEASURED (rule 4).</b> W3-07 names IndexAnalysisService, ConsolidationAnalysisService,
/// CodeHotspots.razor, CapacityConsolidation.razor and AlertEvaluationService as twins. At 1e948d59 none of the
/// five holds a latency reader: the first two read counts with no io_stall column, CodeHotspots holds the view's
/// name in a sample snippet, CapacityConsolidation in prose, AlertEvaluationService in comments. The readers the
/// rule does find are LiveSessionSampler and DiskIoService (registered), PainNowSampler and DefaultConfigGenerator
/// (red at that tip; stage A2 registered both in <see cref="Readers"/>: rulings W1R4 and T3-R7), and the panel
/// bp.io_stall (red in arm 2 at that tip, with DefaultConfigGenerator: both carry <c>&gt;= 50</c> and <c>&gt;= 20</c>
/// in their SQL; stage A2 listed both in <see cref="MayJudge"/> with the reason, ruling W1R4).</para>
/// </summary>
public sealed class LatencyThresholdCensusTests
{
    private const string View = "dm_io_virtual_file_stats";
    private const string StallColumn = "io_stall";

    private readonly ITestOutputHelper _out;

    public LatencyThresholdCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>ONE ROW PER CODE FILE that holds a latency reader: what it is, and the shared call the census
    /// asserts in that file (null: none to assert, the reason says why).</summary>
    internal static readonly IReadOnlyDictionary<string, (string Why, string? MustCall)> Readers =
        new Dictionary<string, (string Why, string? MustCall)>(StringComparer.Ordinal)
        {
            ["Data/Services/LiveSessionSampler.cs"] =
                ("the Live Timeline's own reader, the reference: it hands raw counters to LiveTileMath, and the tiles are "
                 + "coloured by LiveTileLayout.Level from the alert's thresholds", null),
            ["Data/Services/DiskIoService.cs"] =
                ("the /disk-io reader: its deltas come from the shared LiveTileMath.Deltas; Pages/DiskIo.razor colours them "
                 + "through LiveTileLayout.Level", "LiveTileMath.Deltas"),
            // W1R4 (lane antigravity-waves-1-7-land, brief "A2 wave 1 rulings").
            ["Data/DefaultConfigGenerator.cs"] =
                ("the generator's copy of panel bp.io_stall: a fixed panel SQL that shows the average latency since restart "
                 + "with the panel's own legend (MayJudge holds the reason); it computes no deltas and colours no tile", null),
            // T3-R7 (lane antigravity-waves-1-7-land, brief "A2 tail-3 rulings").
            ["Data/Services/PainNowSampler.cs"] =
                ("the Pain Now reader (PainNowSampler.Batch): it returns raw read and write stall counters per file and judges "
                 + "nothing in its SQL; PainNowAnalyzer computes the deltas between two samples and judges them with the disk "
                 + "latency alerts' thresholds through LiveTileLayout.Level (PainLatencyRules, which PainNowService reads "
                 + "through LiveTileRules.From and passes to Analyze, T3-R7); the analyser's constants are the fallback when "
                 + "an alert could not be read, and the result then says so", null),
        };

    /// <summary>Readers allowed to judge in their own SQL, by key, with the reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> MayJudge = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // W1R4 (lane antigravity-waves-1-7-land, brief "A2 wave 1 rulings"): the two copies of panel bp.io_stall.
        ["Config/dashboard-config.json#bp.io_stall"] = PanelOwnLegend,
        ["Data/DefaultConfigGenerator.cs::BuildBpCheckDashboard"] = PanelOwnLegend,
    };

    private const string PanelOwnLegend =
        "W1R4: panel thresholds are the panel's own legend. The panel's SQL is a fixed shipped text that names no parameter, "
        + "and every panel run binds only the five dashboard filter parameters, so the latency alerts' per-install thresholds "
        + "cannot reach it; its measure is an average since restart, not the alerts' window. Proof: "
        + "PanelSqlTakesNoAlertThresholdTests.";

    /// <summary>TRIPWIRE (characters): a stall-derived expression, or a latency_ms alias, compared with a number of 1
    /// or more. The run between the column and the comparison holds arithmetic only, never a SQL keyword or a comma,
    /// so <c>io_stall_write_ms FROM t WHERE database_id &gt; 4</c> is not a judgement.</summary>
    internal static readonly Regex Judges = new(
        @"(io_stall(?:(?!\b(?:FROM|WHERE|AS|END|THEN|ELSE|AND|OR|JOIN|ON|SELECT|GROUP|ORDER)\b)[\w\s.\[\]()*/+-]){0,90}?|latency_ms\w*\]?\s*)(>=|<=|>|<)\s*[1-9]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal sealed record Reader(string Key, string File, string Text);

    /// <summary>The view CALLED (its name, then a parenthesis) and a stall column, in one text. A sentence that only
    /// names the view (AlertSubjectCatalogue's "file resolver not built" reason) is not a reader.</summary>
    private static bool IsReader(string text) =>
        Regex.IsMatch(text, View + @"\s*\(", RegexOptions.IgnoreCase) && text.Contains(StallColumn, StringComparison.OrdinalIgnoreCase);

    private static string MemberName(SyntaxNode member) => member switch
    {
        MethodDeclarationSyntax m => m.Identifier.ValueText,
        ConstructorDeclarationSyntax c => c.Identifier.ValueText,
        PropertyDeclarationSyntax p => p.Identifier.ValueText,
        FieldDeclarationSyntax f => string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText)),
        _ => member.Kind().ToString(),
    };

    /// <summary>The latency readers in one syntax root: per member, the text of all its string-literal tokens joined
    /// (a SQL batch is often built from several literals).</summary>
    internal static IEnumerable<Reader> CodeReaders(string path, SyntaxNode root)
    {
        var perMember = new Dictionary<SyntaxNode, StringBuilder>();
        foreach (var token in root.DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.StringLiteralToken) && !token.IsKind(SyntaxKind.InterpolatedStringTextToken)
                && !token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) && !token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken))
                continue;
            var member = token.Parent?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>()
                .FirstOrDefault(m => m is not BaseTypeDeclarationSyntax && m is not BaseNamespaceDeclarationSyntax);
            if (member == null) continue;
            if (!perMember.TryGetValue(member, out var text)) perMember[member] = text = new StringBuilder();
            text.Append(token.ValueText).Append('\n');
        }

        foreach (var kv in perMember)
        {
            var text = kv.Value.ToString();
            if (IsReader(text)) yield return new Reader(path + "::" + MemberName(kv.Key), path, text);
        }
    }

    /// <summary>The latency readers in one Config JSON file: every string value, keyed by the nearest enclosing
    /// object's <c>id</c>.</summary>
    internal static IEnumerable<Reader> JsonReaders(string file, JsonElement element, string id = "")
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("id", out var own) && own.ValueKind == JsonValueKind.String) id = own.GetString() ?? id;
                foreach (var property in element.EnumerateObject())
                    foreach (var reader in JsonReaders(file, property.Value, id)) yield return reader;
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    foreach (var reader in JsonReaders(file, item, id)) yield return reader;
                break;
            case JsonValueKind.String:
                var text = element.GetString() ?? "";
                if (IsReader(text)) yield return new Reader(file + "#" + id, file, text);
                break;
        }
    }

    private static List<Reader> ConfigReaders(string file)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, file.Replace('/', Path.DirectorySeparatorChar));
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return JsonReaders(file, doc.RootElement).ToList();
    }

    private (List<Reader> Readers, List<(string Path, SyntaxNode Root)> Roots) ReadCode()
    {
        var roots = new List<(string Path, SyntaxNode Root)>();
        var readers = new Dictionary<string, Reader>(StringComparer.Ordinal);
        foreach (var (path, text, symbols) in PageCsvCellCensusTests.ProductSources(_out, out _))
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
            {
                roots.Add((path, root));
                foreach (var reader in CodeReaders(path, root)) readers[reader.Key] = reader;
            }
        foreach (var reader in readers.Values.OrderBy(r => r.Key, StringComparer.Ordinal)) _out.WriteLine("READER " + reader.Key);
        return (readers.Values.OrderBy(r => r.Key, StringComparer.Ordinal).ToList(), roots);
    }

    private static bool Calls(IEnumerable<(string Path, SyntaxNode Root)> roots, string path, string qualifiedCall) =>
        roots.Where(r => r.Path == path).Any(r => r.Root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Any(i => i.Expression.ToString().Replace(" ", "").EndsWith(qualifiedCall, StringComparison.Ordinal)));

    /// <summary>Arm 1. EXPECTED RED at the A1 tip on Data/Services/PainNowSampler.cs and Data/DefaultConfigGenerator.cs.</summary>
    [Fact]
    public void Every_code_file_that_reads_file_latency_is_the_source_or_uses_the_shared_functions()
    {
        var (readers, roots) = ReadCode();
        var problems = new List<string>();

        foreach (var file in readers.Select(r => r.File).Distinct().OrderBy(f => f, StringComparer.Ordinal))
            if (!Readers.ContainsKey(file))
                problems.Add($"UNREGISTERED LATENCY READER {file} ({string.Join(", ", readers.Where(r => r.File == file).Select(r => r.Key))}): "
                    + "it reads io_stall from sys.dm_io_virtual_file_stats. Compute its deltas with LiveTileMath.Deltas and colour through "
                    + "LiveTileLayout.Level, then register it in LatencyThresholdCensusTests.Readers; or register it with the reason it shows no judged latency.");

        foreach (var kv in Readers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (readers.All(r => r.File != kv.Key))
                problems.Add($"STALE ROW {kv.Key}: the census finds no latency reader in this file any more. Remove the row.");
            if (kv.Value.Why.Trim().Length < 10) problems.Add($"ROW {kv.Key}: say what the reader is");
            if (kv.Value.MustCall != null && !Calls(roots, kv.Key, kv.Value.MustCall))
                problems.Add($"ROW {kv.Key}: the file no longer calls {kv.Value.MustCall}, the shared function its row names.");
        }

        Assert.True(problems.Count == 0, "latency reader census (K15, W3-07):\n" + string.Join("\n", problems));
    }

    /// <summary>Arm 2, a TRIPWIRE on the SQL text. EXPECTED RED at the A1 tip on Data/DefaultConfigGenerator.cs and on
    /// Config/dashboard-config.json panel bp.io_stall (the same SQL: <c>&gt;= 50</c> WARNING, <c>&gt;= 20</c> CAUTION).</summary>
    [Fact]
    public void No_latency_reader_judges_the_latency_inside_its_own_sql_tripwire()
    {
        var (readers, _) = ReadCode();
        // An alert definition's query IS the source of the thresholds: alert-definitions.json is read for liveness only.
        var all = readers.Concat(ConfigReaders("Config/dashboard-config.json")).ToList();

        var problems = new List<string>();
        foreach (var reader in all.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var match = Judges.Match(reader.Text);
            if (!match.Success || MayJudge.ContainsKey(reader.Key)) continue;
            var judged = string.Join(" ", match.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            problems.Add($"OWN LATENCY THRESHOLD in {reader.Key}: `{judged}`. A latency is judged by the "
                + "alert definition's threshold through LiveTileLayout.Level, never by a number in the reader's SQL.");
        }
        problems.AddRange(MayJudge.Keys.Where(k => all.All(r => r.Key != k)).Select(k => "STALE EXEMPTION " + k));
        problems.AddRange(MayJudge.Where(kv => kv.Value.Trim().Length < 10).Select(kv => "EXEMPTION " + kv.Key + ": say why"));

        Assert.True(problems.Count == 0, "latency threshold census, SQL arm (K15, W3-07):\n" + string.Join("\n", problems));
    }

    /// <summary>The files where a latency may meet a number: the comparator itself.</summary>
    private static readonly HashSet<string> Comparators = new(StringComparer.Ordinal)
    {
        "Components/Shared/LiveTileLayout.cs",
        "Data/Services/AlertEvaluationService.cs",
    };

    /// <summary>One comparison of a Latency- or StallMs-named value with a number. Its exemption key is the file and
    /// the member (never a line).</summary>
    internal sealed record Comparison(string Path, int Line, string Member, string Text)
    {
        public string Key => Path + "::" + Member;

        public override string ToString() => $"{Path}:{Line} `{Text}`";
    }

    /// <summary>Members whose Latency-named value is NOT a file or drive latency, by <see cref="Comparison.Key"/>,
    /// with what it is (A1-G08: arm 3 tests a NAME, and a query round trip is called latency too).</summary>
    internal static readonly IReadOnlyDictionary<string, string> NotAFileLatency = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Data/Scheduling/QueryRegistry.cs::FindOrCreateGroupByLatency"] =
            "latencyMs is the observed round trip of a scheduled query (it picks the fast, medium, slow or very_slow batch "
            + "group), not a file or drive stall; no alert threshold describes it and nothing is coloured by it",
    };

    internal static IEnumerable<Comparison> OwnComparisons(string path, SyntaxNode root)
    {
        foreach (var compare in root.DescendantNodes().OfType<BinaryExpressionSyntax>())
        {
            if (!compare.IsKind(SyntaxKind.GreaterThanExpression) && !compare.IsKind(SyntaxKind.GreaterThanOrEqualExpression)
                && !compare.IsKind(SyntaxKind.LessThanExpression) && !compare.IsKind(SyntaxKind.LessThanOrEqualExpression)) continue;

            foreach (var (number, other) in new[] { (compare.Left, compare.Right), (compare.Right, compare.Left) })
            {
                if (number is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.NumericLiteralExpression)) continue;
                if (Convert.ToDouble(literal.Token.Value, System.Globalization.CultureInfo.InvariantCulture) < 1) continue;
                var named = other.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Select(n => n.Identifier.ValueText)
                    .FirstOrDefault(n => n.Contains("Latency", StringComparison.OrdinalIgnoreCase) || n.Contains("StallMs", StringComparison.OrdinalIgnoreCase));
                if (named == null) continue;
                var line = compare.SyntaxTree.GetMappedLineSpan(compare.Span).StartLinePosition.Line + 1;
                var member = compare.Ancestors().OfType<MemberDeclarationSyntax>()
                    .FirstOrDefault(m => m is not BaseTypeDeclarationSyntax && m is not BaseNamespaceDeclarationSyntax);
                yield return new Comparison(path, line, member == null ? "?" : MemberName(member),
                    string.Join(" ", compare.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            }
        }
    }

    /// <summary>Arm 3. Green at the A1 tip; the queue item's mutant (a page hard-codes <c>AvgReadStallMs &gt; 20</c>) turns it red.</summary>
    [Fact]
    public void No_product_code_compares_a_latency_with_a_number_of_its_own()
    {
        var (_, roots) = ReadCode();
        var all = roots.Where(r => !Comparators.Contains(r.Path)).SelectMany(r => OwnComparisons(r.Path, r.Root)).Distinct().ToList();
        foreach (var c in all.Where(c => NotAFileLatency.ContainsKey(c.Key))) _out.WriteLine("NOT A FILE LATENCY " + c);
        var found = all.Where(c => !NotAFileLatency.ContainsKey(c.Key)).Select(c => c.ToString())
            .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        found.AddRange(NotAFileLatency.Keys.Where(k => all.All(c => c.Key != k)).OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => "STALE ROW " + k + ": that member compares no Latency- or StallMs-named value with a number any more. Remove the row."));
        found.AddRange(NotAFileLatency.Where(kv => kv.Value.Trim().Length < 20).Select(kv => "ROW " + kv.Key + ": say what the value is"));
        Assert.True(found.Count == 0,
            "latency threshold census, code arm (K15, W3-07): a latency is compared with a literal. Read the alert's threshold and "
            + "compare through LiveTileLayout.Level; a value that is not a file or drive latency gets a row in NotAFileLatency.\n"
            + string.Join("\n", found));
    }

    [Fact]
    public void Liveness_the_census_finds_the_reference_readers_the_source_alerts_and_the_page_comparator()
    {
        var (readers, roots) = ReadCode();
        Assert.Contains(readers, r => r.File == "Data/Services/LiveSessionSampler.cs");
        Assert.Contains(readers, r => r.File == "Data/Services/DiskIoService.cs");

        var alerts = ConfigReaders("Config/alert-definitions.json").Select(r => r.Key).ToList();
        Assert.Contains("Config/alert-definitions.json#disk_latency_read", alerts);
        Assert.Contains("Config/alert-definitions.json#disk_latency_write", alerts);
        Assert.NotEmpty(ConfigReaders("Config/dashboard-config.json"));

        // The page that colours: /disk-io judges through the shared comparator (a full-profile page).
        if (roots.Any(r => r.Path == "Pages/DiskIo.razor"))
            Assert.True(Calls(roots, "Pages/DiskIo.razor", "LiveTileLayout.Level"), "Pages/DiskIo.razor no longer colours through LiveTileLayout.Level");
    }

    [Fact]
    public void Control_the_three_arms_report_a_reader_a_judging_sql_and_an_own_comparison()
    {
        const string source = @"
namespace Fx
{
    public class Svc
    {
        // sys.dm_io_virtual_file_stats io_stall in a comment is not a reader
        private const string Counts = ""SELECT num_of_reads FROM sys.dm_io_virtual_file_stats(NULL, NULL)"";
        private const string Plain = ""SELECT io_stall_read_ms, io_stall_write_ms FROM sys.dm_io_virtual_file_stats(NULL, NULL) WHERE database_id > 4"";
        private string Judging() => ""SELECT CASE WHEN io_stall_read_ms / (1.0 + num_of_reads) >= 50 THEN 'bad' END "" + ""FROM sys.dm_io_virtual_file_stats(NULL, NULL)"";
        private bool Own(Row f) => f.AvgReadStallMs > 20 || 30 <= f.WriteLatency.Value;
        private bool Fine(Row f) => f.AvgReadStallMs + f.AvgWriteStallMs > 0 && f.Count > 20;
    }
}";
        var root = PageCsvCellCensusTests.SyntaxRoots("Fx/Svc.cs", source, null).First();
        var readers = CodeReaders("Fx/Svc.cs", root).OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "Fx/Svc.cs::Judging", "Fx/Svc.cs::Plain" }, readers.Select(r => r.Key).ToArray());
        Assert.True(Judges.IsMatch(readers[0].Text));
        Assert.False(Judges.IsMatch(readers[1].Text));
        Assert.True(Judges.IsMatch("WHERE [avg_read_latency_ms] > 20"));
        Assert.Equal(2, OwnComparisons("Fx/Svc.cs", root).Count());
        Assert.All(OwnComparisons("Fx/Svc.cs", root), c => Assert.Equal("Fx/Svc.cs::Own", c.Key));   // the exemption key: file and member

        using var doc = JsonDocument.Parse(@"{ ""panels"": [ { ""id"": ""p1"", ""query"": { ""sqlServer"": ""SELECT io_stall FROM sys.dm_io_virtual_file_stats(NULL,NULL)"" } }, { ""id"": ""p2"", ""query"": { ""sqlServer"": ""SELECT 1"" } } ] }");
        Assert.Equal(new[] { "cfg.json#p1" }, JsonReaders("cfg.json", doc.RootElement).Select(r => r.Key).ToArray());
    }
}
