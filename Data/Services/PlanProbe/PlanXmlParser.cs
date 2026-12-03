/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SQLTriage.Data.Services.PlanProbe;

/// <summary>A column implicitly converted inside a scan/seek predicate of a statement whose plan says the conversion
/// cost a seek. <see cref="Column"/> is <c>db.schema.table.column</c>; <see cref="TargetType"/> the type the column was
/// converted TO (<c>DataType</c> with its length in characters; showplan's <c>Length</c> is BYTES).</summary>
public sealed record ImplicitConversionFinding(string Column, string TargetType)
{
    /// <summary>The column's parts as the plan names them, brackets removed (null when the plan leaves a part out).
    /// Lane sqltriage-fix-text-for-named-objects: the fix composer needs the parts, not the dotted string, because a
    /// name may itself hold a dot.</summary>
    public string? Database { get; init; }
    public string? Schema { get; init; }
    public string? Table { get; init; }
    public string? ColumnName { get; init; }
    public string? StatementText { get; init; }
}

/// <summary>A function or arithmetic over a column of the scanned object, inside a scan's predicate. <see cref="Function"/>
/// is the ENGINE's name for it (<c>datepart</c>, <c>substring</c>, an arithmetic operation, a UDF's name), never the
/// name the query was written with.</summary>
public sealed record NonSargableFinding(string Column, string Function);

/// <summary>The two plan warnings of SQLT-CUSTOM-PLAN-WARNINGS (lane bundle-our-own-footprint-on-the-client-s-server,
/// 2026-11-25), read ANYWHERE in the document as the check's T-SQL reads them: a <c>Warnings</c> element whose
/// <c>NoJoinPredicate</c> is true (an accidental cross join), and any <c>ColumnsWithNoStatistics</c> element, with the
/// columns it names (<c>db.schema.table.column</c>, brackets removed).</summary>
public sealed record PlanWarningFindings(bool NoJoinPredicate, bool ColumnsWithNoStatistics, IReadOnlyList<string> NoStatisticsColumns)
{
    public static readonly PlanWarningFindings None = new(false, false, Array.Empty<string>());

    /// <summary>True when the plan carries either warning.</summary>
    public bool Any => NoJoinPredicate || ColumnsWithNoStatistics;
}

/// <summary>A RID or key lookup in one statement's plan (sp_Blitz 118's signal, SQLT-BLITZ-KEY-RID-LOOKUP-IN-CACHED-PLAN; lane
/// bundle-our-own-footprint-on-the-client-s-server, 2026-11-25): a RelOp whose <c>IndexScan</c> has <c>Lookup</c> true (a
/// showplan boolean, read through <see cref="PlanXmlParser.IsShowplanTrue"/>). <see cref="Operator"/> is <c>RID Lookup</c> or
/// <c>Key Lookup</c> (the server writes a key lookup as a Clustered Index Seek with Lookup true); the object is the one looked up,
/// brackets removed (null when the plan leaves a part out).</summary>
public sealed record LookupFinding(string Operator, string? Database, string? Schema, string? Table);

/// <summary>One <c>MissingIndexGroup</c> of one statement's plan (sp_Blitz 65's signal, SQLT-BLITZ-MISSING-INDEX-IN-CACHED-PLAN),
/// read structurally: <c>@Impact</c>, the <c>MissingIndex</c>'s <c>@Database/@Schema/@Table</c> (brackets removed), and its
/// columns in plan order with their <c>ColumnGroup/@Usage</c> (EQUALITY, INEQUALITY, INCLUDE; another usage is not read).</summary>
public sealed record MissingIndexGroupFinding(decimal? Impact, string? Database, string? Schema, string? Table,
    IReadOnlyList<SQLTriage.Data.Services.FixText.MissingIndexColumn> Columns);

/// <summary>The lookups and missing-index groups of ONE statement of a plan: one <c>QueryPlan</c> element (each statement that
/// has a plan has one), <see cref="Ordinal"/> its 0-based place among the document's QueryPlans (document order, which is the
/// batch's statement order). Only statements with at least one lookup or group are listed. A nested QueryPlan (a function
/// body) is its own statement: a statement's lookups are its OWN RelOps' and its groups its own <c>MissingIndexes</c>.</summary>
public sealed record StatementPlanFindings(int Ordinal, string? StatementText,
    IReadOnlyList<LookupFinding> Lookups, IReadOnlyList<MissingIndexGroupFinding> MissingIndexGroups);

/// <summary>Everything the plan-probe classes read from ONE plan document.</summary>
public sealed record PlanFindings(
    IReadOnlyList<ImplicitConversionFinding> Conversions,
    IReadOnlyList<NonSargableFinding> NonSargable,
    IReadOnlyList<string> Functions,
    IReadOnlyList<string> CursorTypes)
{
    public static readonly PlanFindings None = new(
        Array.Empty<ImplicitConversionFinding>(), Array.Empty<NonSargableFinding>(), Array.Empty<string>(), Array.Empty<string>());

    /// <summary>The plan.warnings class (an init property, so every older construction still compiles).</summary>
    public PlanWarningFindings Warnings { get; init; } = PlanWarningFindings.None;

    /// <summary>The plan.key-lookup and plan.missing-index classes, per statement (an init property, so every older
    /// construction still compiles). Empty when no statement has a lookup or a missing-index group.</summary>
    public IReadOnlyList<StatementPlanFindings> StatementPlans { get; init; } = Array.Empty<StatementPlanFindings>();
}

/// <summary>A plan that could not be read as a showplan document. Counted as a coverage gap, never dropped.</summary>
///
/// <para><b>INV-AUTH (lane handled-exception-text-in-results-and-api, build round 2, 2026-10-27).</b> The message is
/// CONSTANT text and reaches the plan-probe result ("plan not parseable: ...") unchanged
/// (<see cref="SafeErrorText.AuthoredRefusals"/>, <c>AuthoredRefusalCensusTests</c>). The XML parser's own message is the
/// inner exception and the document's root name is <see cref="AuthoredRefusalException.LogDetail"/>: the log only.</para>
public sealed class PlanParseException : AuthoredRefusalException
{
    /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
    public PlanParseException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Reads a showplan XML document STRUCTURALLY (lane plan-warnings-per-query, invariant S1-I2): an <see cref="XmlReader"/>
/// with DTD processing prohibited and no resolver, element and attribute names in the showplan namespace. It never
/// searches plan text and never parses an <c>@Expression</c> or <c>@ScalarString</c> attribute. It has no nesting limit
/// of its own: the walk is iterative, so the plans T-SQL cannot cast to xml (over 128 levels) parse here.
/// Guard: PlanXmlParserTests (fixtures P02, P06, P07, P12a, P12b, P13, P14 and a deep synthetic plan).
/// <para>It does NOT reuse <c>ExecutionPlanParser</c>'s warning code, which reads RelOp-level warnings only and the
/// attributes <c>FromType</c>/<c>ToType</c> that no showplan schema declares.</para>
/// </summary>
public static class PlanXmlParser
{
    public static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly XName QueryPlan = Ns + "QueryPlan";
    private static readonly XName RelOp = Ns + "RelOp";
    private static readonly XName Convert = Ns + "Convert";
    private static readonly XName ColumnReference = Ns + "ColumnReference";
    private static readonly XName ObjectName = Ns + "Object";
    private static readonly XName UserDefinedFunction = Ns + "UserDefinedFunction";
    private static readonly XName Intrinsic = Ns + "Intrinsic";
    private static readonly XName Arithmetic = Ns + "Arithmetic";

    /// <summary>The RelOps whose predicate can hold the implicit conversion that cost a seek.</summary>
    private static readonly HashSet<string> ScanOrSeek = new(StringComparer.OrdinalIgnoreCase)
    {
        "Index Scan", "Clustered Index Scan", "Table Scan", "Index Seek", "Clustered Index Seek", "Columnstore Index Scan",
    };

    /// <summary>The RelOps that read every row they are given a predicate for (non-SARGable class).</summary>
    private static readonly HashSet<string> Scans = new(StringComparer.OrdinalIgnoreCase)
    {
        "Index Scan", "Clustered Index Scan", "Table Scan",
    };

    private static XmlReaderSettings Settings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
    };

    /// <summary>Parses one showplan document. Throws <see cref="PlanParseException"/> when it is not one.</summary>
    public static PlanFindings Parse(string planXml)
    {
        if (string.IsNullOrWhiteSpace(planXml)) throw new PlanParseException("the plan is empty");
        XDocument doc;
        try
        {
            using var sr = new StringReader(planXml);
            using var xr = XmlReader.Create(sr, Settings());
            doc = XDocument.Load(xr, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new PlanParseException("the plan is not well-formed XML", ex);   // the parser's message stays on the inner exception: the log only
        }
        if (doc.Root is null || doc.Root.Name != Ns + "ShowPlanXML")
            throw new PlanParseException("the document is not a showplan") { LogDetail = "root " + (doc.Root?.Name.ToString() ?? "none") };

        var conversions = new List<ImplicitConversionFinding>();
        var nonSargable = new List<NonSargableFinding>();
        foreach (var qp in doc.Root.Descendants(QueryPlan))
        {
            conversions.AddRange(ConversionsOf(qp));
            nonSargable.AddRange(NonSargableOf(qp));
        }

        var functions = doc.Root.Descendants(UserDefinedFunction)
            .Select(f => (string?)f.Attribute("FunctionName"))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => Unbracket(n!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cursorTypes = new List<string>();
        foreach (var sc in doc.Root.Descendants(Ns + "StmtCursor"))
        {
            var type = sc.Elements(Ns + "CursorPlan")
                .Select(cp => (string?)cp.Attribute("CursorActualType"))
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (type != null && !cursorTypes.Contains(type, StringComparer.OrdinalIgnoreCase)) cursorTypes.Add(type);
        }
        if (cursorTypes.Count == 0 && doc.Root.Descendants(Ns + "StmtCursor").Any()) cursorTypes.Add("cursor");

        return new PlanFindings(
            conversions.DistinctBy(c => c with { StatementText = null }).ToList(), nonSargable.Distinct().ToList(), functions, cursorTypes)
        {
            Warnings = WarningsOf(doc.Root),
            StatementPlans = StatementPlansOf(doc.Root),
        };
    }

    // ───────── lookups and missing-index groups, per statement (plan.key-lookup, plan.missing-index) ─────────

    /// <summary>
    /// One entry per statement (QueryPlan) that holds a RID/key lookup or a missing-index group. The checks' T-SQL matches
    /// <c>Lookup="1"</c> and counts <c>&lt;MissingIndexGroup </c> in each statement's text plan; here the same two signals are
    /// read as elements and attributes (shape rows T3-1, T3-9, T3-12): text inside a <c>StatementText</c> attribute is never
    /// an element, so a statement whose own text holds those strings is not a finding (fixture KL-decoy).
    /// </summary>
    private static IReadOnlyList<StatementPlanFindings> StatementPlansOf(XElement root)
    {
        var list = new List<StatementPlanFindings>();
        var ordinal = 0;
        foreach (var qp in root.Descendants(QueryPlan))
        {
            var lookups = LookupsOf(qp);
            var groups = MissingIndexGroupsOf(qp);
            if (lookups.Count > 0 || groups.Count > 0)
                list.Add(new StatementPlanFindings(ordinal, StatementTextOf(qp), lookups, groups));
            ordinal++;
        }
        return list.Count == 0 ? Array.Empty<StatementPlanFindings>() : list;
    }

    /// <summary>Each own RelOp's <c>IndexScan</c> with <c>Lookup</c> true (a showplan boolean: <see cref="IsShowplanTrue"/>),
    /// named by the RelOp's LogicalOp and the IndexScan's <c>Object</c>.</summary>
    private static List<LookupFinding> LookupsOf(XElement qp)
    {
        var found = new List<LookupFinding>();
        foreach (var rel in OwnRelOps(qp))
            foreach (var scan in rel.Elements(Ns + "IndexScan"))
            {
                if (!IsShowplanTrue(scan, "Lookup")) continue;
                var obj = scan.Element(ObjectName);
                // The server writes a RID lookup as LogicalOp "RID Lookup" and a KEY lookup as a "Clustered Index Seek"
                // whose IndexScan has Lookup true (captured on NEW2022 and OLD2017, fixtures KL-two and KL-two-2017).
                var logical = (string?)rel.Attribute("LogicalOp");
                found.Add(new LookupFinding(
                    logical != null && logical.Contains("Lookup", StringComparison.OrdinalIgnoreCase) ? logical : "Key Lookup",
                    obj is null ? null : Part(obj, "Database"), obj is null ? null : Part(obj, "Schema"), obj is null ? null : Part(obj, "Table")));
            }
        return found;
    }

    /// <summary>The statement's own <c>MissingIndexes/MissingIndexGroup</c> elements (a direct child of its QueryPlan), each
    /// with its columns in plan order (ColumnGroup by ColumnGroup, Column by Column: shape row T3-9).</summary>
    private static List<MissingIndexGroupFinding> MissingIndexGroupsOf(XElement qp)
    {
        var found = new List<MissingIndexGroupFinding>();
        foreach (var g in qp.Elements(Ns + "MissingIndexes").Elements(Ns + "MissingIndexGroup"))
        {
            var mi = g.Element(Ns + "MissingIndex");
            var columns = new List<SQLTriage.Data.Services.FixText.MissingIndexColumn>();
            if (mi != null)
                foreach (var cg in mi.Elements(Ns + "ColumnGroup"))
                {
                    if (UsageOf(cg) is not { } usage) continue;
                    foreach (var c in cg.Elements(Ns + "Column"))
                        if ((string?)c.Attribute("Name") is { } name && !string.IsNullOrWhiteSpace(name))
                            columns.Add(new SQLTriage.Data.Services.FixText.MissingIndexColumn(Unbracket(name), usage));
                }
            found.Add(new MissingIndexGroupFinding(ImpactOf(g),
                mi is null ? null : Part(mi, "Database"), mi is null ? null : Part(mi, "Schema"), mi is null ? null : Part(mi, "Table"),
                columns));
        }
        return found;
    }

    private static SQLTriage.Data.Services.FixText.IndexColumnUsage? UsageOf(XElement columnGroup) =>
        ((string?)columnGroup.Attribute("Usage"))?.Trim().ToUpperInvariant() switch
        {
            "EQUALITY" => SQLTriage.Data.Services.FixText.IndexColumnUsage.Equality,
            "INEQUALITY" => SQLTriage.Data.Services.FixText.IndexColumnUsage.Inequality,
            "INCLUDE" => SQLTriage.Data.Services.FixText.IndexColumnUsage.Include,
            _ => null,
        };

    private static decimal? ImpactOf(XElement group) =>
        decimal.TryParse((string?)group.Attribute("Impact"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var impact) ? impact : null;

    /// <summary>The text of the statement that owns <paramref name="qp"/>: the nearest ancestor carrying <c>StatementText</c>.</summary>
    private static string? StatementTextOf(XElement qp) =>
        qp.Ancestors().Select(a => (string?)a.Attribute("StatementText")).FirstOrDefault(t => t != null)?.Trim();

    // ───────── plan warnings (plan.warnings) ─────────

    /// <summary>
    /// The check's two XPaths, structurally: <c>//Warnings[@NoJoinPredicate = true]</c> and <c>//ColumnsWithNoStatistics</c>
    /// (the T-SQL fallback matches the same two in the plan text). A ColumnsWithNoStatistics element with no column still
    /// counts, as it does for the T-SQL.
    /// </summary>
    private static PlanWarningFindings WarningsOf(XElement root)
    {
        var noJoin = root.Descendants(Ns + "Warnings").Any(w => IsShowplanTrue(w, "NoJoinPredicate"));
        var noStats = root.Descendants(Ns + "ColumnsWithNoStatistics").ToList();
        if (!noJoin && noStats.Count == 0) return PlanWarningFindings.None;
        var columns = noStats.SelectMany(e => e.Elements(ColumnReference)).Select(ColumnName)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new PlanWarningFindings(noJoin, noStats.Count > 0, columns);
    }

    /// <summary>
    /// THE one reading of a showplan boolean attribute (lane bundle-our-own-footprint-on-the-client-s-server, ruling C3-05).
    /// Showplan declares these attributes xsd:boolean: the server writes <c>1</c> (measured on NEW2022 2026-11-25:
    /// <c>NoJoinPredicate="1"</c>) and the schema also allows <c>true</c>. <c>1</c> and <c>true</c> (case-insensitive) are
    /// true; anything else (<c>0</c>, <c>false</c>, absent) is false. Guard:
    /// PlanXmlParserTests.Every_showplan_boolean_is_read_through_IsShowplanTrue (a syntax tree of this file: no other
    /// comparison with "1" or "true").
    /// </summary>
    public static bool IsShowplanTrue(XElement e, string attribute)
    {
        var v = (string?)e.Attribute(attribute);
        return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    }

    // ───────── implicit conversion ─────────

    /// <summary>
    /// The statement-level gate first: <c>QueryPlan/Warnings/PlanAffectingConvert[@ConvertIssue='Seek Plan']</c>
    /// ("Cardinality Estimate" is not a finding). Then the column comes ONLY from a <c>Convert[@Implicit=1]</c> inside a
    /// Predicate or SeekPredicates of a scan or seek RelOp of THIS statement, never from the first convert in the
    /// statement (a statement may hold harmless implicit converts elsewhere, fixture P13).
    /// </summary>
    private static IEnumerable<ImplicitConversionFinding> ConversionsOf(XElement qp)
    {
        if (!HasSeekPlanConvert(qp)) yield break;

        var predicateConverts = PredicateConverts(qp);
        var converts = predicateConverts;
        foreach (var conv in converts)
        {
            var col = conv.Descendants(ColumnReference).FirstOrDefault(c => c.Attribute("Table") != null
                                                                          && NearestAncestor(c, RelOp) == NearestAncestor(conv, RelOp));
            if (col is null) continue;
            yield return new ImplicitConversionFinding(ColumnName(col), TypeOf(conv))
            {
                Database = Part(col, "Database"),
                Schema = Part(col, "Schema"),
                Table = Part(col, "Table"),
                ColumnName = Part(col, "Column"),
                StatementText = qp.Parent?.Name == Ns + "StmtSimple" ? ((string?)qp.Parent.Attribute("StatementText"))?.Trim() : null,
            };
        }
    }

    private static bool HasSeekPlanConvert(XElement qp) =>
        qp.Elements(Ns + "Warnings").Elements(Ns + "PlanAffectingConvert")
          .Any(w => string.Equals((string?)w.Attribute("ConvertIssue"), "Seek Plan", StringComparison.OrdinalIgnoreCase));

    /// <summary>Every implicit Convert in a Predicate/SeekPredicates owned by a scan or seek RelOp of this QueryPlan.</summary>
    private static List<XElement> PredicateConverts(XElement qp)
    {
        var found = new List<XElement>();
        foreach (var rel in OwnRelOps(qp))
        {
            if (!ScanOrSeek.Contains((string?)rel.Attribute("PhysicalOp") ?? string.Empty)) continue;
            foreach (var pred in OwnPredicates(rel, includeSeek: true))
                foreach (var conv in pred.Descendants(Convert))
                    if (IsImplicit(conv) && NearestAncestor(conv, RelOp) == rel) found.Add(conv);
        }
        return found;
    }

    private static bool IsImplicit(XElement conv) => IsShowplanTrue(conv, "Implicit");

    /// <summary>"nvarchar(20)" from DataType + Length (bytes; halved for the n-types). No length: the type alone.</summary>
    private static string TypeOf(XElement conv)
    {
        var type = (string?)conv.Attribute("DataType") ?? "unknown type";
        var lenText = (string?)conv.Attribute("Length");
        if (!int.TryParse(lenText, out var len) || len <= 0) return type;
        var chars = type.StartsWith("n", StringComparison.OrdinalIgnoreCase) && (type.EndsWith("char", StringComparison.OrdinalIgnoreCase))
            ? len / 2 : len;
        return $"{type}({chars})";
    }

    // ───────── non-SARGable ─────────

    /// <summary>
    /// A scan RelOp whose Predicate holds an Intrinsic, Arithmetic or UserDefinedFunction over a ColumnReference of the
    /// scanned object. The column's NEAREST function ancestor decides (so <c>YEAR(c)+1</c> is one finding, datepart);
    /// an implicit Convert nearer the column than any function leaves it to the implicit-conversion class (one finding
    /// per cause); an explicit Convert is looked through.
    /// </summary>
    private static IEnumerable<NonSargableFinding> NonSargableOf(XElement qp)
    {
        foreach (var rel in OwnRelOps(qp))
        {
            if (!Scans.Contains((string?)rel.Attribute("PhysicalOp") ?? string.Empty)) continue;
            var obj = rel.Elements().Elements(ObjectName).FirstOrDefault();
            if (obj is null) continue;
            foreach (var pred in OwnPredicates(rel, includeSeek: false))
            {
                foreach (var col in pred.Descendants(ColumnReference))
                {
                    if (NearestAncestor(col, RelOp) != rel || !SameObject(col, obj)) continue;
                    var fn = NearestFunction(col, pred);
                    if (fn is null) continue;
                    yield return new NonSargableFinding(ColumnName(col), FunctionNameOf(fn));
                }
            }
        }
    }

    /// <summary>The nearest Intrinsic/Arithmetic/UDF above <paramref name="col"/> inside <paramref name="stop"/>; null when
    /// none, or when an implicit Convert comes first.</summary>
    private static XElement? NearestFunction(XElement col, XElement stop)
    {
        for (var p = col.Parent; p != null && p != stop; p = p.Parent)
        {
            if (p.Name == Convert) { if (IsImplicit(p)) return null; continue; }
            if (p.Name == Intrinsic || p.Name == Arithmetic || p.Name == UserDefinedFunction) return p;
            if (p.Name == RelOp) return null;
        }
        return null;
    }

    private static string FunctionNameOf(XElement fn)
    {
        if (fn.Name == Arithmetic) return "arithmetic " + ((string?)fn.Attribute("Operation") ?? "operation").ToLowerInvariant();
        var name = (string?)fn.Attribute("FunctionName") ?? "function";
        return fn.Name == UserDefinedFunction ? Unbracket(name) : name;
    }

    private static bool SameObject(XElement col, XElement obj) =>
        Eq(col, obj, "Database") && Eq(col, obj, "Schema") && Eq(col, obj, "Table")
        && (string?)col.Attribute("Table") != null;

    private static bool Eq(XElement a, XElement b, string attr) =>
        string.Equals((string?)a.Attribute(attr), (string?)b.Attribute(attr), StringComparison.OrdinalIgnoreCase);

    // ───────── shared structure helpers ─────────

    /// <summary>The RelOps of THIS QueryPlan: a nested statement (a UDF body) has its own QueryPlan and is not included.</summary>
    private static IEnumerable<XElement> OwnRelOps(XElement qp) =>
        qp.Descendants(RelOp).Where(r => NearestAncestor(r, QueryPlan) == qp);

    /// <summary>The Predicate (and, when asked, SeekPredicates) elements a RelOp owns: those whose nearest RelOp is it.</summary>
    private static IEnumerable<XElement> OwnPredicates(XElement rel, bool includeSeek) =>
        rel.Descendants().Where(e => (e.Name == Ns + "Predicate" || (includeSeek && e.Name == Ns + "SeekPredicates"))
                                     && NearestAncestor(e, RelOp) == rel);

    private static XElement? NearestAncestor(XElement e, XName name)
    {
        for (var p = e.Parent; p != null; p = p.Parent) if (p.Name == name) return p;
        return null;
    }

    private static string? Part(XElement col, string attribute) =>
        (string?)col.Attribute(attribute) is { } v && !string.IsNullOrWhiteSpace(v) ? Unbracket(v) : null;

    /// <summary>"db.schema.table.column" from a ColumnReference, brackets removed; absent parts are left out.</summary>
    private static string ColumnName(XElement col)
    {
        var parts = new[] { "Database", "Schema", "Table" }
            .Select(a => (string?)col.Attribute(a))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => Unbracket(v!))
            .ToList();
        parts.Add(Unbracket((string?)col.Attribute("Column") ?? "?"));
        return string.Join(".", parts);
    }

    /// <summary>Removes T-SQL brackets from a (multi-part) name: <c>[a].[b]]c]</c> -> <c>a.b]c</c>.</summary>
    public static string Unbracket(string name)
    {
        var sb = new StringBuilder(name.Length);
        var inBracket = false;
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (!inBracket && ch == '[') { inBracket = true; continue; }
            if (inBracket && ch == ']')
            {
                if (i + 1 < name.Length && name[i + 1] == ']') { sb.Append(']'); i++; continue; }
                inBracket = false; continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
