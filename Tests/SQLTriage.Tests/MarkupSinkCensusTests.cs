/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// <b>I1 (lane bundle-code-hotspots-and-plan-viewer): server, user or SQL-derived text reaches the browser DOM only as
/// textContent or as an HTML-encoded string.</b> No such value reaches <c>innerHTML</c>, <c>outerHTML</c>,
/// <c>insertAdjacentHTML</c>, <c>document.write</c> or a Blazor <see cref="MarkupString"/> /
/// <c>AddMarkupContent</c> raw. Encoded means: <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>, <c>"</c> and <c>'</c> are encoded.
/// That is safe in element text and in a quoted NON-event, NON-URL attribute. Server text never goes into an on*=
/// event-handler attribute, a style attribute or an href/src URL, encoded or not. This class has two halves, and they
/// are NOT the same kind of guard.
/// <para>
/// <b>4a, the C# half, reads STRUCTURE.</b> It decodes the IL of every method in the product assembly with
/// <see cref="I1ConfigStoreAnalyzer.Decode"/> (whose <c>Targets</c> keep every branch and switch target) and finds every
/// call or newobj that builds a <see cref="MarkupString"/> from a string (its constructor or conversion operator) or
/// calls <c>RenderTreeBuilder.AddMarkupContent</c>. A site is CONSTANT only when the instruction immediately before it
/// is <c>ldstr</c> AND no instruction in the method branches to the site (<c>x ?? ""</c> and <c>c ? "lit" : x</c> put an
/// <c>ldstr</c> right before the call on one path only). A site is ENCODED when the instruction immediately before it
/// is a call to <c>SafeMarkdown.ToHtml</c>, <c>HttpUtility.HtmlEncode(string)</c> or <c>WebUtility.HtmlEncode(string)</c>
/// AND no instruction in the method branches to the site; an ENCODED site needs no row. Every site that is neither
/// CONSTANT nor ENCODED is counted against its outermost declaring type in <see cref="ReviewedMarkupSites"/>, whose
/// reason names the encoder or the safe source (a per-type count alone could not see an encoded site swapped for a
/// raw one in the same type).
/// </para>
/// <para>
/// <b>4b, the JavaScript half, is a TRIPWIRE, not the guarantee (generation rule 2(b)): it reads CHARACTERS.</b> It
/// tokenises every <c>.js</c> under <c>wwwroot/</c> (except <c>wwwroot/_framework/</c>), skipping comments and regex literals, finds every sink statement (a markup property
/// write, an assignment to a name ending in html/Html, or an assignment or return whose right side holds an
/// HTML-looking literal outside any nested function body), splits its right side into operands, and passes an operand
/// only when it is exactly one <c>escHtml(...)</c> / <c>esc(...)</c> call or a number. Every other operand needs a row in
/// <see cref="ReviewedJsOperands"/>, whose reason names the value's source. It trusts an encoder by NAME, so a file whose
/// sinks use one must declare exactly one function of that name (checked here), and what the two encoders DO is proved
/// by <c>MarkupEncodersScriptTests</c>, which runs their real bodies under Node.
/// </para>
/// <para>
/// <b>What this census cannot see:</b> HTML built in C# and handed to JavaScript through interop as a plain string (the
/// Code Hotspots tooltip is the known one, guarded instead by <c>CodeHotspotsTipEncodingTests</c>' tripwire on
/// <c>BuildNodes</c>); HTML put into the DOM through any DOM API other than the sinks above; a JS sink statement that
/// the character scan misreads; text/html endpoints (<c>SqlTriageAuth</c>, <c>ServerModeService</c>); and markup
/// rendered inside Blazor-ApexCharts and Radzen.Blazor; encoder context (the JS half passes <c>esc()</c>/<c>escHtml()</c>
/// wherever it stands, including on*=, style and URL attributes); JavaScript SOURCE built in C# and run through eval
/// (<c>VaPrintFooter.BuildInstallScript</c> sets innerHTML; its caller <c>VulnerabilityAssessment.razor.cs</c>
/// HtmlEncodes both labels; guarded by <c>JsEvalSourceCensusTests</c> and <c>VaPrintFooterTests</c>); and DOM writes
/// spelled without a sink name (<c>Object.assign(el, { innerHTML: ... })</c>, <c>el[name] = ...</c> with a computed name).
/// </para>
/// <para>
/// Gated pages: a row whose type is not compiled in this build (community removes AdvancedReporting, Remediation,
/// Alerts and ReplicationMap, buildprofile.targets) is not asserted on, either way. The 4a counts are measured off the
/// product assembly, so that fact calls <see cref="ProductAssemblyBuildConfiguration"/> first.
/// </para>
/// </summary>
public sealed class MarkupSinkCensusTests
{
    private readonly ITestOutputHelper _out;

    public MarkupSinkCensusTests(ITestOutputHelper output) => _out = output;

    // ───────────────────────────── 4a: the C# half (IL, structure) ─────────────────────────────

    /// <summary>
    /// Outermost declaring type FQN -> (non-constant markup sites in it, why each is safe). The count is asserted
    /// exactly (zero included) for every type compiled in this build. A failure prints the measured table as
    /// paste-ready rows; a new row needs a reason that names the encoder or the safe source, never "reviewed".
    /// </summary>
    internal static readonly Dictionary<string, (int Count, string Reason)> ReviewedMarkupSites = new(StringComparer.Ordinal)
    {
        ["SQLTriage.Components.Shared.CheckValidatorTable"] = (1, "row.SearchSnippet: CheckSearchService builds it with WebUtility.HtmlEncode, then adds its own <mark> tags"),
        ["SQLTriage.Components.Shared.DeadlockViewer"] = (1, "RenderGraphSvg: every text through H() (HttpUtility.HtmlEncode); coordinates are numbers, colours fixed"),
        ["SQLTriage.Components.Shared.SessionBubbleView"] = (2, "BuildTickLabels (fixed labels, numeric coordinates) and BuildBlockingLines (numeric coordinates, int SPIDs)"),
        ["SQLTriage.Pages.AdvancedReporting"] = (1, "_reportContent ?? \"\": a report asset read from the shipped bundle (Bundle.TryGetReportAsset), not server data"),
        ["SQLTriage.Pages.Playbooks"] = (1, "Pb() fallback: WebUtility.HtmlEncode(Markdown.ToPlainText(text)) inside a literal <pre> or with <br> (the SafeMarkdown.ToHtml arm reads ENCODED)"),
        ["SQLTriage.Pages.ReplicationMap"] = (6, "SVG rect/text: numbers through N(), fixed classes, text through Enc() (& < > encoded; element text, never an attribute)"),
    };

    internal sealed record MarkupSite(Type Owner, MethodBase Method, int Offset, string Target, bool IsConstant, bool IsEncoded);

    /// <summary>A site whose value comes straight from one of these needs no row (the ENCODED rule, class comment).</summary>
    internal static bool IsEncoder(MethodBase callee)
    {
        var dt = callee.DeclaringType?.FullName;
        if (dt is null) return false;
        var ps = callee.GetParameters();
        if (ps.Length != 1 || ps[0].ParameterType.FullName != "System.String") return false;
        return (dt == "SQLTriage.Data.Services.SafeMarkdown" && callee.Name == "ToHtml")
            || (dt is "System.Web.HttpUtility" or "System.Net.WebUtility" && callee.Name == "HtmlEncode");
    }

    /// <summary>Builds a MarkupString from a string (constructor, explicit or implicit operator), or AddMarkupContent.</summary>
    internal static bool IsMarkupBuilder(MethodBase callee)
    {
        var dt = callee.DeclaringType;
        if (dt is null) return false;
        if (dt.FullName == "Microsoft.AspNetCore.Components.MarkupString")
        {
            if (!(callee is ConstructorInfo || callee.Name is "op_Explicit" or "op_Implicit")) return false;
            var ps = callee.GetParameters();
            return ps.Length == 1 && ps[0].ParameterType.FullName == "System.String";
        }
        return dt.FullName == "Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder"
            && callee.Name == "AddMarkupContent";
    }

    internal static Type OutermostType(Type t)
    {
        while (t.DeclaringType is not null) t = t.DeclaringType;
        return t;
    }

    /// <summary>Every markup-building site in one method body, each judged constant or not by the rule in the class comment.</summary>
    internal static List<MarkupSite> ScanMethod(MethodBase m)
    {
        var sites = new List<MarkupSite>();
        if (m.DeclaringType is null) return sites;
        var il = I1ConfigStoreAnalyzer.IlOf(m);
        if (il is null || il.Length == 0) return sites;
        var ins = I1ConfigStoreAnalyzer.Decode(il);
        HashSet<int>? branchTargets = null;
        for (int i = 0; i < ins.Count; i++)
        {
            var op = ins[i].Op;
            if (op != OpCodes.Call && op != OpCodes.Callvirt && op != OpCodes.Newobj) continue;
            var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins[i].Token, m);
            if (callee is null || !IsMarkupBuilder(callee)) continue;
            branchTargets ??= new HashSet<int>(ins.SelectMany(x => x.Targets));
            bool reachedOnlyFromAbove = !branchTargets.Contains(ins[i].Offset);
            bool constant = i > 0 && ins[i - 1].Op == OpCodes.Ldstr && reachedOnlyFromAbove;
            bool encoded = false;
            if (!constant && i > 0 && reachedOnlyFromAbove && (ins[i - 1].Op == OpCodes.Call || ins[i - 1].Op == OpCodes.Callvirt))
            {
                var prev = I1ConfigStoreAnalyzer.Resolve(m.Module, ins[i - 1].Token, m);
                encoded = prev is not null && IsEncoder(prev);
            }
            sites.Add(new MarkupSite(OutermostType(m.DeclaringType), m, ins[i].Offset,
                                     $"{callee.DeclaringType!.Name}.{callee.Name}", constant, encoded));
        }
        return sites;
    }

    internal static List<MarkupSite> ScanProduct()
    {
        var sites = new List<MarkupSite>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
                sites.AddRange(ScanMethod(m));
        return sites;
    }

    // Plants (4c, C# half): the enumerator must read these six exactly so. They live in the TEST assembly, as
    // JsEvalSourceCensusTests' controls do.
    internal static MarkupString PlantCoalesce(string? s) => (MarkupString)(s ?? "");
    internal static MarkupString PlantTernary(bool c, string s) => (MarkupString)(c ? "<b>x</b>" : s);
    internal static MarkupString PlantConstantCast() => (MarkupString)"<b>x</b>";
    internal static MarkupString PlantConstantNew() => new MarkupString("<i></i>");
    internal static MarkupString PlantEncoded(string s) => (MarkupString)SQLTriage.Data.Services.SafeMarkdown.ToHtml(s);
    internal static MarkupString PlantEncodedOnOneArm(bool c, string s) => (MarkupString)(c ? SQLTriage.Data.Services.SafeMarkdown.ToHtml(s) : s);

    [Theory]
    [InlineData(nameof(PlantCoalesce), "raw")]
    [InlineData(nameof(PlantTernary), "raw")]
    [InlineData(nameof(PlantConstantCast), "constant")]
    [InlineData(nameof(PlantConstantNew), "constant")]
    [InlineData(nameof(PlantEncoded), "encoded")]
    [InlineData(nameof(PlantEncodedOnOneArm), "raw")]
    public void Plant_markup_sites_read_constant_encoded_or_raw(string method, string expected)
    {
        var m = typeof(MarkupSinkCensusTests).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!;
        var sites = ScanMethod(m);
        Assert.True(sites.Count == 1, $"{method}: expected one markup site, found {sites.Count}");
        var got = sites[0].IsConstant ? "constant" : sites[0].IsEncoded ? "encoded" : "raw";
        Assert.True(got == expected,
            $"{method}: read {got} ({sites[0].Target} at IL_{sites[0].Offset:X4}), expected {expected}");
    }

    [Fact]
    public void Every_non_constant_markup_site_is_reviewed_with_its_count_per_type()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "markup sink census (Release)");

        var sites = ScanProduct();
        int encodedCount = sites.Count(s => s.IsEncoded);
        var nonConstant = sites.Where(s => !s.IsConstant && !s.IsEncoded).ToList();
        var measured = nonConstant
            .GroupBy(s => s.Owner.FullName ?? s.Owner.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        _out.WriteLine($"markup sites: {sites.Count} (constant {sites.Count(s => s.IsConstant)}, encoded {encodedCount}, reviewable {nonConstant.Count} in {measured.Count} types)");
        foreach (var s in sites.Where(s => s.IsEncoded).OrderBy(s => s.Owner.FullName, StringComparer.Ordinal).ThenBy(s => s.Method.Name, StringComparer.Ordinal))
            _out.WriteLine($"  ENCODED {s.Owner.FullName} {s.Method.DeclaringType?.Name}.{s.Method.Name} IL_{s.Offset:X4} {s.Target}");
        foreach (var s in nonConstant.OrderBy(s => s.Owner.FullName, StringComparer.Ordinal).ThenBy(s => s.Method.Name, StringComparer.Ordinal))
            _out.WriteLine($"  NON-CONSTANT {s.Owner.FullName} {s.Method.DeclaringType?.Name}.{s.Method.Name} IL_{s.Offset:X4} {s.Target}");

        // Liveness: the enumerator must see the Razor compiler's constant markup and at least one real non-constant site.
        Assert.True(sites.Count(s => s.IsConstant) > 0 && encodedCount > 0 && nonConstant.Count > 0,
            $"Liveness: expected constant, encoded and reviewable markup sites in the product; saw {sites.Count} sites, {encodedCount} encoded, {nonConstant.Count} reviewable.");

        var failures = new List<string>();
        var compiled = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (fqn, row) in ReviewedMarkupSites)
        {
            bool isCompiled = ProductIl.Product.GetType(fqn) is not null;
            compiled[fqn] = isCompiled;
            if (!isCompiled) { _out.WriteLine($"  SKIPPED (not compiled in this build) {fqn}"); continue; }
            int got = measured.TryGetValue(fqn, out var n) ? n : 0;
            if (got != row.Count) failures.Add($"COUNT {fqn}: reviewed {row.Count}, measured {got} ("
                + string.Join(", ", nonConstant.Where(s => (s.Owner.FullName ?? s.Owner.Name) == fqn).Select(s => $"{s.Method.DeclaringType?.Name}.{s.Method.Name} IL_{s.Offset:X4}")) + ")");
        }
        foreach (var (fqn, n) in measured)
            if (!ReviewedMarkupSites.ContainsKey(fqn))
                failures.Add($"UNREVIEWED {fqn}: {n} non-constant, non-encoded markup site(s) and no row ("
                    + string.Join(", ", nonConstant.Where(s => (s.Owner.FullName ?? s.Owner.Name) == fqn).Select(s => $"{s.Method.DeclaringType?.Name}.{s.Method.Name} IL_{s.Offset:X4}")) + ")");

        if (failures.Count > 0)
        {
            var paste = new StringBuilder();
            foreach (var fqn in measured.Keys.Concat(ReviewedMarkupSites.Keys).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
            {
                bool hasRow = ReviewedMarkupSites.TryGetValue(fqn, out var row);
                if (hasRow && !compiled[fqn])
                {
                    paste.AppendLine($"        [{CsLiteral(fqn)}] = ({row.Count}, {CsLiteral(row.Reason)}), // not compiled in this build: kept as is");
                    continue;
                }
                int got = measured.TryGetValue(fqn, out var n) ? n : 0;
                if (got == 0) continue;
                paste.AppendLine($"        [{CsLiteral(fqn)}] = ({got}, {CsLiteral(hasRow ? row.Reason : "TODO: name the encoder or the safe source")}),");
            }
            Assert.Fail($"{failures.Count} markup census failure(s):\n  " + string.Join("\n  ", failures)
                + "\nMeasured table, paste-ready for ReviewedMarkupSites:\n" + paste);
        }
    }

    // ───────────────────────── 4b: the JavaScript half (TRIPWIRE: reads characters) ─────────────────────────

    /// <summary>
    /// (file under wwwroot/, operand text whitespace-collapsed) -> (sink statements in that file that use the operand,
    /// the value's source, and for a value that is MARKUP built by a named function or variable in the same file, that
    /// name). The count is asserted exactly; a row the scan no longer finds is stale and fails; a BuiltBy name must be
    /// the left side, or an enclosing function, of at least one sink statement in that file. Rows name no line
    /// numbers. An operand whose source is server TEXT and is not encoded never gets a row: encode it.
    /// </summary>
    internal sealed record JsRow(int Count, string Reason, string? BuiltBy = null);

    internal static readonly Dictionary<(string File, string Operand), JsRow> ReviewedJsOperands = new()
    {
        [("scripts/codeHotspots.js", "html")] = new(1, "tip markup built by C# CodeHotspots.razor DatabaseTip/ObjectTip/StatementTip; data encoded there; guard CodeHotspotsTipEncodingTests"),
        [("scripts/environmentView.js", "html")] = new(1, "tooltip markup built as `html` in the canvas mousemove handler: server text through esc(), counts are C# int properties (EnvironmentView.razor)", "html"),
        [("scripts/environmentView.js", "action")] = new(1, "btn() parameter: every btn() call in toolbarHtml passes a literal"),
        [("scripts/environmentView.js", "(title||'')")] = new(1, "btn() parameter: every btn() call in toolbarHtml passes a literal title"),
        [("scripts/environmentView.js", "(on ? 'env-fd-btn-active' : '')")] = new(1, "ternary of two literals"),
        [("scripts/environmentView.js", "(on ? 'color:#34D17A;border-color:#34D17A;' : '')")] = new(1, "ternary of two literals"),
        [("scripts/environmentView.js", "lbl")] = new(1, "btn() parameter: a literal label, or for the corral button literals plus the JS count standaloneNamesCount"),
        [("scripts/environmentView.js", "totalHosts > 0 ? '<span class=\"env-fd-grp-label\">Group</span>'")] = new(1, "ternary arm: JS count condition (totalHosts) and a literal"),
        [("scripts/environmentView.js", "btn('cm-all','All',clientMode==='all','Show every server individually')")] = new(1, "markup from btn(); every argument a literal or a JS boolean", "btn"),
        [("scripts/environmentView.js", "btn('cm-app','By app',clientMode==='app','Group servers by application')")] = new(1, "markup from btn(); every argument a literal or a JS boolean", "btn"),
        [("scripts/environmentView.js", "btn('cm-subnet','By subnet',clientMode==='subnet','Group servers by subnet') : ''")] = new(1, "ternary arm: markup from btn() with literal arguments, or a literal", "btn"),
        [("scripts/environmentView.js", "unreachCount > 0 ? '<span class=\"env-fd-grp-label\">Unreachable ('")] = new(1, "ternary arm: JS count condition (unreachCount) and a literal"),
        [("scripts/environmentView.js", "unreachCount")] = new(1, "JS count: servers.filter(...).length"),
        [("scripts/environmentView.js", "btn('rm-show','Show',reachMode==='show','Show unreachable servers')")] = new(1, "markup from btn(); every argument a literal or a JS boolean", "btn"),
        [("scripts/environmentView.js", "btn('rm-dim','Dim',reachMode==='dim','Dim unreachable servers')")] = new(1, "markup from btn(); every argument a literal or a JS boolean", "btn"),
        [("scripts/environmentView.js", "btn('rm-hide','Hide',reachMode==='hide','Hide unreachable servers') : ''")] = new(1, "ternary arm: markup from btn() with literal arguments, or a literal", "btn"),
        [("scripts/environmentView.js", "ek.color")] = new(1, "EDGE_KINDS constant table (environmentView.js)"),
        [("scripts/environmentView.js", "ek.label")] = new(1, "EDGE_KINDS constant table (environmentView.js)"),
        [("scripts/environmentView.js", "kindLegend")] = new(1, "markup built as `kindLegend` in legendHtml from EDGE_KINDS constants and literals", "kindLegend"),
        [("scripts/environmentView.js", "legendHtml()")] = new(1, "markup from legendHtml(): EDGE_KINDS constants and literals", "legendHtml"),
        [("scripts/environmentView.js", "toolbarHtml()")] = new(5, "markup from toolbarHtml(): literals, btn() with literal arguments, JS counts", "toolbarHtml"),
        [("scripts/environmentView.js", "c.hosts")] = new(2, "C# int? HostCount (EnvironmentView.razor counts.hosts)"),
        [("scripts/environmentView.js", "(hit.fromAd ? 'Found via Active Directory' : 'Found by topology crawl')")] = new(1, "ternary of two literals"),
        [("scripts/environmentView.js", "c.apps")] = new(1, "C# int AppCount (EnvironmentView.razor counts.apps)"),
        [("scripts/environmentView.js", "c.dbs")] = new(1, "C# int DbCount (EnvironmentView.razor counts.dbs)"),
        [("scripts/environmentView.js", "(hit.members||[]).slice(0, 10).map(function(m){ return esc(m.hostname); }).join('<br>')")] = new(1, "each element esc(m.hostname), joined by a literal"),
        [("scripts/environmentView.js", "hit.hostCount")] = new(1, "JS count: members.length"),
        [("scripts/environmentView.js", "hit.connCount")] = new(1, "JS sum of C# int ConnectionCount (EnvironmentView.razor hosts.connectionCount)"),
        [("scripts/environmentView.js", "names")] = new(1, "markup built as `names` from esc(m.hostname) and a literal separator", "names"),
        [("scripts/environmentView.js", "((hit.members||[]).length > 10 ? '<br><span style=\"color:#64748b\">+' + (hit.members.length-10) + ' more</span>' : '')")] = new(1, "literals and a JS count"),
        [("scripts/environmentView.js", "(hit.expanded ? 'collapse' : 'expand')")] = new(1, "ternary of two literals"),
        [("scripts/environmentView.js", "(hit.members||[]).slice(0, 14).map(function(m){ return esc(m.name) + (m.error ? ' <span style=\"color:#f87171\">\u00b7unreachable</span>' : ''); }).join('<br>')")] = new(1, "each element esc(m.name) plus a literal suffix, joined by a literal"),
        [("scripts/environmentView.js", "(m.error ? ' <span style=\"color:#f87171\">\u00b7unreachable</span>' : '')")] = new(1, "ternary of two literals"),
        [("scripts/environmentView.js", "hit.count")] = new(1, "JS count: standaloneNames.length"),
        [("scripts/environmentView.js", "snames")] = new(1, "markup built as `snames` from esc(m.name) and literals", "snames"),
        [("scripts/environmentView.js", "((hit.members||[]).length > 14 ? '<br><span style=\"color:#64748b\">+' + (hit.members.length-14) + ' more</span>' : '')")] = new(1, "literals and a JS count"),
        [("scripts/environmentView.js", "d.connectionCount")] = new(1, "C# int HostNode.ConnectionCount (EnvironmentView.razor hosts.connectionCount)"),
        [("scripts/environmentView.js", "d.uniqueApps")] = new(1, "C# int HostNode.UniqueApps (EnvironmentView.razor hosts.uniqueApps)"),
        [("scripts/environmentView.js", "d.uniqueUsers")] = new(1, "C# int HostNode.UniqueUsers (EnvironmentView.razor hosts.uniqueUsers)"),
        [("scripts/environmentView.js", "d.uniqueDbs")] = new(1, "C# int HostNode.UniqueDbs (EnvironmentView.razor hosts.uniqueDbs)"),
        [("scripts/environmentView.js", "(ek ? ek.label : 'Cross-server link')")] = new(1, "EDGE_KINDS constant table or a literal"),
        [("scripts/environmentView.js", "edgeHit.count")] = new(1, "C# int CrossLink.ConnectionCount (EnvironmentView.razor crossLinks.connectionCount)"),
        [("scripts/queryPlanV2.js", "iconClass")] = new(1, "makeSec() parameter: every makeSec() call passes a literal Font Awesome class"),
        [("scripts/queryPlanV2.js", "w.waitMs.toFixed(1)")] = new(1, "C# double WaitMs (ExecutionPlanParser.cs waitMs) through toFixed"),
        [("scripts/queryPlanV2.js", "w.waitCount")] = new(1, "C# long WaitCount (ExecutionPlanParser.cs waitCount)"),
        [("scripts/queryPlanV2.js", "(st.modCount != null ? st.modCount.toLocaleString() : '-')")] = new(1, "C# long? ModCount (ExecutionPlanParser.cs modCount) through toLocaleString, or a literal"),
        [("scripts/queryPlanV2.js", "(st.samplingPct != null ? st.samplingPct.toFixed(1) + '%' : '-')")] = new(1, "C# double? SamplingPct (ExecutionPlanParser.cs samplingPct) through toFixed, or a literal"),
        [("scripts/queryPlanV2.js", "fmt(estRows || rows)")] = new(1, "fmt() number formatter (queryPlanV2.js) of a row count"),
        [("scripts/queryPlanV2.js", "fmt(actRows)")] = new(1, "fmt() number formatter (queryPlanV2.js) of a row count"),
        [("scripts/queryPlanV2.js", "avgRowSize")] = new(1, "C# double AvgRowSize (ExecutionPlanParser.cs avgRowSize), or 0"),
        [("scripts/queryPlanV2.js", "dataSizeStr")] = new(1, "a number through toFixed plus a literal unit"),
        [("scripts/queryPlanV2.js", "mismatchTip")] = new(1, "template of fmt() numbers and toFixed ratios, or null"),
        [("scripts/queryPlanV2.js", "html")] = new(1, "edge tooltip markup built as `html`: plan text through escHtml, numbers through fmt()", "html"),
        [("scripts/queryPlanV2.js", "isCollapsed ? '\u2212' : '+'")] = new(1, "ternary of two literals"),
    };

    internal enum JsTok { Ws, Comment, Str, Tpl, Regex, Ident, Num, Punct }

    internal sealed record Tok(JsTok Kind, string Text, int Start, int End, IReadOnlyList<string> Interps);

    internal sealed record JsSink(char Kind, int Line, string? Lhs, IReadOnlyList<string> Enclosing, IReadOnlyList<string> Operands);

    private static readonly string[] Ops =
    {
        ">>>=", "===", "!==", ">>>", "<<=", ">>=", "**=", "&&=", "||=", "??=", "...", "==", "!=", "<=", ">=", "=>", "+=", "-=",
        "*=", "/=", "%=", "&=", "|=", "^=", "++", "--", "&&", "||", "??", "?.", "**", "<<", ">>",
    };

    // A `/` starts a regex literal when the previous token ends in one of these, or is one of the words below.
    private const string RegexAfterChars = "(,=:[!&|?{};+-*%<>~^";
    private static readonly HashSet<string> RegexAfterWords = new(StringComparer.Ordinal) { "return", "typeof", "case" };
    private static readonly Regex HtmlIsh = new("<[A-Za-z/]", RegexOptions.CultureInvariant);
    private static readonly Regex NumberLiteral = new(@"^-?\d+(\.\d+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly IReadOnlyList<string> NoInterps = Array.Empty<string>();

    internal static List<Tok> Lex(string src) => Lex(src, 0, false, out _);

    private static Tok? PrevSignificant(List<Tok> toks)
    {
        for (int k = toks.Count - 1; k >= 0; k--)
            if (toks[k].Kind is not (JsTok.Ws or JsTok.Comment)) return toks[k];
        return null;
    }

    private static List<Tok> Lex(string src, int i, bool stopBrace, out int stop)
    {
        var toks = new List<Tok>();
        int n = src.Length, depth = 0;
        Tok Add(JsTok kind, int a, int b, IReadOnlyList<string>? interps = null)
        {
            var t = new Tok(kind, src.Substring(a, b - a), a, b, interps ?? NoInterps);
            toks.Add(t);
            return t;
        }
        while (i < n)
        {
            char c = src[i];
            if (stopBrace && c == '}' && depth == 0) { stop = i; return toks; }
            if (char.IsWhiteSpace(c))
            {
                int j = i;
                while (j < n && char.IsWhiteSpace(src[j])) j++;
                Add(JsTok.Ws, i, j); i = j; continue;
            }
            if (string.CompareOrdinal(src, i, "//", 0, 2) == 0)
            {
                int j = src.IndexOf('\n', i);
                if (j < 0) j = n;
                Add(JsTok.Comment, i, j); i = j; continue;
            }
            if (string.CompareOrdinal(src, i, "/*", 0, 2) == 0)
            {
                int j = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                j = j < 0 ? n : j + 2;
                Add(JsTok.Comment, i, j); i = j; continue;
            }
            if (c == '\'' || c == '"')
            {
                int j = i + 1;
                while (j < n && src[j] != c && src[j] != '\n')
                {
                    if (src[j] == '\\') j++;
                    j++;
                }
                j = Math.Min(j + 1, n);
                Add(JsTok.Str, i, j); i = j; continue;
            }
            if (c == '`')
            {
                int j = i + 1;
                var interps = new List<string>();
                while (j < n && src[j] != '`')
                {
                    if (src[j] == '\\') { j += 2; continue; }
                    if (string.CompareOrdinal(src, j, "${", 0, 2) == 0)
                    {
                        int from = Math.Min(j + 2, n);
                        Lex(src, from, true, out int k);
                        k = Math.Min(k, n);
                        interps.Add(src.Substring(from, Math.Max(0, k - from)));
                        j = k + 1;
                        continue;
                    }
                    j++;
                }
                j = Math.Min(j + 1, n);
                Add(JsTok.Tpl, i, j, interps); i = j; continue;
            }
            if (c == '/')
            {
                var p = PrevSignificant(toks);
                bool isRegex = p is null
                    || (p.Kind == JsTok.Punct && RegexAfterChars.IndexOf(p.Text[^1]) >= 0)
                    || (p.Kind == JsTok.Ident && RegexAfterWords.Contains(p.Text));
                if (isRegex)
                {
                    int j = i + 1;
                    bool inClass = false;
                    while (j < n && src[j] != '\n')
                    {
                        if (src[j] == '\\') { j += 2; continue; }
                        if (src[j] == '[') inClass = true;
                        else if (src[j] == ']') inClass = false;
                        else if (src[j] == '/' && !inClass) break;
                        j++;
                    }
                    j = Math.Min(j + 1, n);
                    while (j < n && char.IsLetter(src[j])) j++;
                    Add(JsTok.Regex, i, j); i = j; continue;
                }
            }
            if (char.IsLetter(c) || c == '_' || c == '$')
            {
                int j = i;
                while (j < n && (char.IsLetterOrDigit(src[j]) || src[j] == '_' || src[j] == '$')) j++;
                Add(JsTok.Ident, i, j); i = j; continue;
            }
            if (char.IsDigit(c))
            {
                int j = i;
                while (j < n && (char.IsLetterOrDigit(src[j]) || src[j] == '.')) j++;
                Add(JsTok.Num, i, j); i = j; continue;
            }
            string? matched = null;
            foreach (var o in Ops)
                if (string.CompareOrdinal(src, i, o, 0, o.Length) == 0) { matched = o; break; }
            if (matched is not null) { Add(JsTok.Punct, i, i + matched.Length); i += matched.Length; continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            Add(JsTok.Punct, i, i + 1); i++;
        }
        stop = i;
        return toks;
    }

    private static string? AssignedName(List<Tok> sig, int k) =>
        k >= 2 && sig[k - 1].Kind == JsTok.Punct && sig[k - 1].Text is "=" or ":" && sig[k - 2].Kind == JsTok.Ident
            ? sig[k - 2].Text
            : null;

    /// <summary>Every function body (`function (...) { ... }` or `=> { ... }`): its span and, when it has one, its name.</summary>
    private static List<(int Start, int End, string? Name)> FunctionBodies(List<Tok> sig)
    {
        var bodies = new List<(int, int, string?)>();
        for (int k = 0; k < sig.Count; k++)
        {
            var t = sig[k];
            int j = -1;
            string? name = null;
            if (t.Kind == JsTok.Ident && t.Text == "function")
            {
                j = k + 1;
                if (j < sig.Count && sig[j].Kind == JsTok.Ident) name = sig[j].Text;
                while (j < sig.Count && sig[j].Text != "(") j++;
                int d = 0;
                while (j < sig.Count)
                {
                    if (sig[j].Text == "(") d++;
                    else if (sig[j].Text == ")") { d--; if (d == 0) break; }
                    j++;
                }
                j++;
                name ??= AssignedName(sig, k);
            }
            else if (t.Kind == JsTok.Punct && t.Text == "=>")
            {
                j = k + 1;
                int s = k - 1;
                if (s >= 0 && sig[s].Text == ")")
                {
                    int d = 0;
                    while (s >= 0)
                    {
                        if (sig[s].Text == ")") d++;
                        else if (sig[s].Text == "(") { d--; if (d == 0) break; }
                        s--;
                    }
                }
                if (s >= 1 && sig[s - 1].Kind == JsTok.Ident && sig[s - 1].Text == "async") s--;
                name = AssignedName(sig, s);
            }
            if (j < 0 || j >= sig.Count || sig[j].Text != "{") continue;
            int depth = 0, m = j;
            while (m < sig.Count)
            {
                if (sig[m].Kind == JsTok.Punct && sig[m].Text == "{") depth++;
                else if (sig[m].Kind == JsTok.Punct && sig[m].Text == "}") { depth--; if (depth == 0) break; }
                m++;
            }
            bodies.Add((sig[j].Start, sig[Math.Min(m, sig.Count - 1)].End, name));
        }
        return bodies;
    }

    /// <summary>The right side: to a `;` at depth 0, or to the bracket that closes the enclosing block. A newline never ends it.</summary>
    private static List<Tok> RightSide(List<Tok> sig, int k)
    {
        var r = new List<Tok>();
        int depth = 0;
        for (; k < sig.Count; k++)
        {
            var t = sig[k];
            if (t.Kind == JsTok.Punct && t.Text.Length == 1)
            {
                char c = t.Text[0];
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') { depth--; if (depth < 0) break; }
                else if (c == ';' && depth == 0) break;
            }
            r.Add(t);
        }
        return r;
    }

    /// <summary>Each `${...}` of a template literal, and each top-level `+` operand that is not a string literal. A ternary is not split.</summary>
    private static List<string> Operands(string src, List<Tok> r)
    {
        var raw = new List<string>();
        var cur = new List<Tok>();
        int depth = 0;
        void Flush()
        {
            if (cur.Count == 0) return;
            if (cur.Count == 1 && cur[0].Kind == JsTok.Str) { cur.Clear(); return; }
            if (cur.Count == 1 && cur[0].Kind == JsTok.Tpl) { raw.AddRange(cur[0].Interps); cur.Clear(); return; }
            raw.Add(src.Substring(cur[0].Start, cur[^1].End - cur[0].Start));
            cur.Clear();
        }
        foreach (var t in r)
        {
            if (t.Kind == JsTok.Punct && t.Text.Length == 1)
            {
                char c = t.Text[0];
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
                else if (c == '+' && depth == 0) { Flush(); continue; }
            }
            cur.Add(t);
        }
        Flush();
        return raw.Select(Collapse).Where(o => o.Length > 0).ToList();
    }

    internal static string Collapse(string s) => Spaces.Replace(s, " ").Trim();

    /// <summary>An operand passes when it IS one escHtml(...)/esc(...) call (the bracket matching the opening one is its last
    /// character) or a numeric literal.</summary>
    internal static bool Passes(string operand)
    {
        if (NumberLiteral.IsMatch(operand)) return true;
        foreach (var p in new[] { "escHtml(", "esc(" })
        {
            if (!operand.StartsWith(p, StringComparison.Ordinal)) continue;
            int d = 0;
            char quote = '\0';
            for (int k = p.Length - 1; k < operand.Length; k++)
            {
                char ch = operand[k];
                if (quote != '\0')
                {
                    if (ch == '\\') { k++; continue; }
                    if (ch == quote) quote = '\0';
                }
                else if (ch is '\'' or '"' or '`') quote = ch;
                else if (ch == '(') d++;
                else if (ch == ')') { d--; if (d == 0) return k == operand.Length - 1; }
            }
            return false;
        }
        return false;
    }

    private static bool IsHtmlName(string s) => s.EndsWith("html", StringComparison.Ordinal) || s.EndsWith("Html", StringComparison.Ordinal);

    /// <summary>Every sink statement in one JavaScript source, with its operands (passing ones included).</summary>
    internal static List<JsSink> ScanJs(string src)
    {
        var sig = Lex(src).Where(t => t.Kind is not (JsTok.Ws or JsTok.Comment)).ToList();
        var bodies = FunctionBodies(sig);
        var sinks = new List<JsSink>();
        for (int k = 0; k < sig.Count; k++)
        {
            var t = sig[k];
            var p = k > 0 ? sig[k - 1] : null;
            var nx = k + 1 < sig.Count ? sig[k + 1] : null;
            char kind = '\0';
            int start = 0;
            string? lhs = null;
            if (t.Kind == JsTok.Ident && t.Text is "innerHTML" or "outerHTML" && p?.Text == "." && nx?.Text is "=" or "+=")
            { kind = 'a'; start = k + 2; }
            else if (t.Kind == JsTok.Ident && t.Text == "insertAdjacentHTML" && nx?.Text == "(")
            { kind = 'a'; start = k + 2; }
            else if (t.Kind == JsTok.Ident && t.Text is "write" or "writeln" && p?.Text == "." && k >= 2 && sig[k - 2].Text == "document" && nx?.Text == "(")
            { kind = 'a'; start = k + 2; }
            else if (t.Kind == JsTok.Ident && IsHtmlName(t.Text) && nx?.Text is "=" or "+=")
            { kind = 'b'; start = k + 2; lhs = t.Text; }
            else if (t.Kind == JsTok.Punct && t.Text is "=" or "+="
                     && !(p is { Kind: JsTok.Ident } && (p.Text is "innerHTML" or "outerHTML" || IsHtmlName(p.Text))))
            { kind = 'c'; start = k + 1; lhs = p is { Kind: JsTok.Ident } ? p.Text : null; }
            else if (t.Kind == JsTok.Ident && t.Text == "return" && p?.Text != ".")
            { kind = 'c'; start = k + 1; }
            if (kind == '\0') continue;

            var r = RightSide(sig, start);
            if (r.Count == 0) continue;
            int lo = r[0].Start;
            if (kind == 'c' && !r.Any(x => x.Kind is JsTok.Str or JsTok.Tpl && HtmlIsh.IsMatch(x.Text)
                                          && !bodies.Any(b => b.Start <= x.Start && x.Start < b.End && b.Start >= lo)))
                continue;

            var enclosing = bodies.Where(b => b.Start <= t.Start && t.Start < b.End && b.Name is not null).Select(b => b.Name!).ToList();
            int line = 1;
            for (int q = 0; q < t.Start; q++) if (src[q] == '\n') line++;
            sinks.Add(new JsSink(kind, line, lhs, enclosing, Operands(src, r)));
        }
        return sinks;
    }

    /// <summary>The operands that neither pass nor are exempt by nature: what a row must cover.</summary>
    internal static List<string> Flagged(string src) =>
        ScanJs(src).SelectMany(s => s.Operands.Where(o => !Passes(o))).ToList();

    // 4c plants: the classifier run on in-memory strings.
    public static IEnumerable<object[]> JsPlants() => new[]
    {
        new object[] { "el.innerHTML = '<b>' + name + '</b>';", "name" },
        new object[] { "el.innerHTML = `<b>${name}</b>`;", "name" },
        new object[] { "html += '<i>' + row.kind;", "row.kind" },
        new object[] { "el.innerHTML =\n  '<p>' + e.message + '</p>';", "e.message" },
        new object[] { "html += '<td>' + escHtml(a) + '</td>' +\n  '<td>' + b + '</td>';", "b" },
        new object[] { "el.innerHTML = '<b>' + (escHtml(a) || b) + '</b>';", "(escHtml(a) || b)" },
        new object[] { "return '<b>' + lbl + '</b>';", "lbl" },
        new object[] { "var s = '<i>' + x;", "x" },
        new object[] { "var g = function () { el.innerHTML = '<i>' + x; };", "x" },
        new object[] { "function e(s) { return String(s).replace(/\"/g, '&quot;').replace(/'/g, '&#39;'); }\nel.innerHTML = '<b>' + raw;", "raw" },
        // Two more than the brief's list (builder, measured on a Python mirror of this scanner): with line comments
        // read as code, or with an encoder PREFIX counted as a pass, every brief plant still passed.
        new object[] { "// a stray ` in a comment\nel.innerHTML = '<b>' + raw;", "raw" },
        new object[] { "el.innerHTML = '<b>' + escHtml(a) || b;", "escHtml(a) || b" },
        new object[] { "el.innerHTML = '<b>' + escHtml(name) + '</b>';", "" },
        new object[] { "el.innerHTML = '';", "" },
        new object[] { "var f = function () { el.innerHTML = '<i>' + escHtml(x); };", "" },
        new object[] { "// don't read '<b>' + name here\nel.innerHTML = '<b>' + escHtml(name) + '</b>';", "" },
        new object[] { "/* '<i>' + raw */ el.innerHTML = '';", "" },
    };

    [Theory]
    [MemberData(nameof(JsPlants))]
    public void Plant_js_statement_flags_exactly_its_raw_operands(string source, string expectedFlagged)
    {
        var got = string.Join(" | ", Flagged(source));
        Assert.True(got == expectedFlagged, $"plant {source.Replace("\n", "\\n")}\n  flagged [{got}]\n  expected [{expectedFlagged}]");
    }

    [Fact]
    public void Every_js_sink_operand_is_encoded_a_number_or_reviewed_with_its_count()
    {
        var www = Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot");
        var files = Directory.EnumerateFiles(www, "*.js", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(www, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("_framework/", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var measured = new Dictionary<(string File, string Operand), List<int>>();
        var names = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        int sinkCount = 0, operandCount = 0, passCount = 0;
        foreach (var f in files)
        {
            var src = File.ReadAllText(Path.Combine(www, f));
            var seenNames = names[f] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in ScanJs(src))
            {
                sinkCount++;
                if (s.Lhs is not null) seenNames.Add(s.Lhs);
                foreach (var e in s.Enclosing) seenNames.Add(e);
                var inThisStatement = new HashSet<string>(StringComparer.Ordinal);
                foreach (var o in s.Operands)
                {
                    operandCount++;
                    if (Passes(o)) { passCount++; continue; }
                    if (!inThisStatement.Add(o)) continue;
                    if (!measured.TryGetValue((f, o), out var lines)) measured[(f, o)] = lines = new List<int>();
                    lines.Add(s.Line);
                }
            }
        }
        _out.WriteLine($"js files {files.Count}, sink statements {sinkCount}, operands {operandCount} (pass {passCount}), rows needed {measured.Count}");

        Assert.True(files.Count >= 10 && sinkCount >= 40,
            $"Liveness: expected at least 10 js files and 40 sink statements, saw {files.Count} files and {sinkCount} sinks.");

        var failures = new List<string>();
        foreach (var (key, lines) in measured)
        {
            if (!ReviewedJsOperands.TryGetValue(key, out var row))
                failures.Add($"UNREVIEWED {key.File}:{string.Join(",", lines)} operand `{key.Operand}`");
            else if (row.Count != lines.Count)
                failures.Add($"COUNT {key.File} `{key.Operand}`: reviewed {row.Count}, measured {lines.Count} (lines {string.Join(",", lines)})");
        }
        foreach (var (key, row) in ReviewedJsOperands)
        {
            if (!measured.ContainsKey(key)) failures.Add($"STALE {key.File} `{key.Operand}`: the scan no longer finds it");
            if (row.BuiltBy is not null && !(names.TryGetValue(key.File, out var ns) && ns.Contains(row.BuiltBy)))
                failures.Add($"BUILT-BY {key.File} `{key.Operand}`: `{row.BuiltBy}` is neither the left side nor an enclosing function of any sink statement in that file");
        }

        if (failures.Count > 0)
        {
            var paste = new StringBuilder();
            foreach (var (key, lines) in measured.OrderBy(kv => kv.Key.File, StringComparer.Ordinal).ThenBy(kv => kv.Value[0]))
            {
                ReviewedJsOperands.TryGetValue(key, out var row);
                paste.AppendLine($"        [({CsLiteral(key.File)}, {CsLiteral(key.Operand)})] = new({lines.Count}, "
                    + $"{CsLiteral(row?.Reason ?? "TODO: name the value's source")}"
                    + (row?.BuiltBy is null ? "" : $", {CsLiteral(row.BuiltBy)}") + $"), // lines {string.Join(",", lines)}");
            }
            Assert.Fail($"{failures.Count} JS sink census failure(s):\n  " + string.Join("\n  ", failures)
                + "\nMeasured table, paste-ready for ReviewedJsOperands:\n" + paste);
        }
    }

    /// <summary>
    /// The JS half trusts an encoder by NAME (<see cref="Passes"/>). So a file whose sink operands pass through
    /// <c>escHtml(</c> or <c>esc(</c> must declare exactly one <c>function escHtml(</c> / <c>function esc(</c> of its own:
    /// none means the call resolves to something this census never saw, two means the file can shadow the one that was
    /// proved (<c>MarkupEncodersScriptTests</c> runs the declared bodies). Returns one line per broken name.
    /// </summary>
    internal static List<string> EncoderDeclarationFailures(string file, string src)
    {
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var s in ScanJs(src))
            foreach (var o in s.Operands)
                if (Passes(o) && !NumberLiteral.IsMatch(o))
                    used.Add(o.StartsWith("escHtml(", StringComparison.Ordinal) ? "escHtml" : "esc");
        var sig = Lex(src).Where(t => t.Kind is not (JsTok.Ws or JsTok.Comment)).ToList();
        var failures = new List<string>();
        foreach (var name in used)
        {
            int declared = 0;
            for (int k = 0; k + 2 < sig.Count; k++)
                if (sig[k].Kind == JsTok.Ident && sig[k].Text == "function" && sig[k + 1].Kind == JsTok.Ident
                    && sig[k + 1].Text == name && sig[k + 2].Text == "(")
                    declared++;
            if (declared != 1)
                failures.Add($"ENCODER {file}: its sinks pass through {name}( and it declares {declared} `function {name}(` (expected exactly 1)");
        }
        return failures;
    }

    public static IEnumerable<object[]> EncoderDeclarationPlants() => new[]
    {
        new object[] { "el.innerHTML = '<b>' + escHtml(n);", 1 },
        new object[] { "function escHtml(s) { return String(s); }\nel.innerHTML = '<b>' + escHtml(n);", 0 },
        new object[] { "function esc(s) { return ''; }\nfunction esc(s) { return s; }\nel.innerHTML = '<b>' + esc(n);", 1 },
        new object[] { "el.innerHTML = '<b>' + n.length;", 0 },
    };

    [Theory]
    [MemberData(nameof(EncoderDeclarationPlants))]
    public void Plant_encoder_declaration_rule(string source, int expectedFailures)
    {
        var got = EncoderDeclarationFailures("plant.js", source);
        Assert.True(got.Count == expectedFailures, $"plant {source.Replace("\n", "\\n")}: {got.Count} failure(s), expected {expectedFailures}\n  " + string.Join("\n  ", got));
    }

    [Fact]
    public void Every_file_whose_sinks_use_an_encoder_declares_exactly_one_of_that_name()
    {
        var www = Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot");
        var failures = new List<string>();
        int filesUsing = 0;
        foreach (var f in Directory.EnumerateFiles(www, "*.js", SearchOption.AllDirectories)
                     .Select(f => Path.GetRelativePath(www, f).Replace('\\', '/'))
                     .Where(f => !f.StartsWith("_framework/", StringComparison.Ordinal))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var src = File.ReadAllText(Path.Combine(www, f));
            if (ScanJs(src).Any(s => s.Operands.Any(o => Passes(o) && !NumberLiteral.IsMatch(o)))) filesUsing++;
            failures.AddRange(EncoderDeclarationFailures(f, src));
        }
        _out.WriteLine($"files whose sinks use an encoder: {filesUsing}");
        // Liveness: queryPlanV2.js (escHtml) and environmentView.js (esc) use one each at this writing.
        Assert.True(filesUsing >= 2, $"Liveness: expected at least 2 files whose sinks use an encoder, saw {filesUsing}.");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>A C# string literal for a paste-ready row: quotes and backslashes escaped, non-ASCII as \uXXXX.</summary>
    internal static string CsLiteral(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char ch in s)
        {
            if (ch == '"') sb.Append("\\\"");
            else if (ch == '\\') sb.Append("\\\\");
            else if (ch < 0x20 || ch > 0x7E) sb.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }
}
