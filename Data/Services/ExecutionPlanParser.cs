/* In the name of God, the Merciful, the Compassionate */

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace SQLTriage.Data.Services;

public class PlanGraph
{
    [JsonPropertyName("nodes")] public List<PlanNode> Nodes { get; set; } = [];
    [JsonPropertyName("edges")] public List<PlanEdge> Edges { get; set; } = [];
    [JsonPropertyName("query")] public string? Query { get; set; }
    [JsonPropertyName("recommendations")] public List<string> Recommendations { get; set; } = [];

    /// <summary>
    /// One kind per <see cref="Recommendations"/> entry: "summary", "ddl" or "advice". Only a "ddl"
    /// entry is an {OPTION} template the plan viewer substitutes; the rest are rendered as plain text
    /// (critic C2: the substitution deletes every '--' line and appends ';').
    /// </summary>
    [JsonPropertyName("recommendationKinds")] public List<string> RecommendationKinds { get; set; } = [];
    [JsonPropertyName("summary")] public PlanSummary? Summary { get; set; }
    /// <summary>1-based index within the batch (for multi-statement plans).</summary>
    [JsonPropertyName("statementNumber")] public int StatementNumber { get; set; } = 1;
    /// <summary>This statement's cost as a % of the total batch cost.</summary>
    [JsonPropertyName("batchPct")] public double BatchPct { get; set; } = 100.0;
    /// <summary>Statement-level signals the viewer shows in ONE banner under the statement header (plan guide,
    /// Query Store hint, row goal). A later statement-level signal joins this object rather than adding another
    /// banner. Pinned by ExecutionPlanStatementSignalsTests.</summary>
    [JsonPropertyName("statementSignals")] public PlanStatementSignals? StatementSignals { get; set; }

    /// <summary>The statement's MissingIndexGroup elements, read ONCE by <see cref="ExecutionPlanParser.ReadMissingIndexes"/>;
    /// <see cref="Recommendations"/> is built from this same list, so the plan viewer and the query-context service
    /// (lane query-centric-drilldown, QC-2) share one walk. Not serialized: the viewer's JSON contract is unchanged.</summary>
    [JsonIgnore] public IReadOnlyList<PlanMissingIndex> MissingIndexes { get; set; } = Array.Empty<PlanMissingIndex>();
}

/// <summary>One MissingIndexGroup of a statement plan, names unquoted exactly once. <see cref="Impact"/> is the raw
/// <c>@Impact</c> attribute text (the plan viewer prints it as written).</summary>
public sealed record PlanMissingIndex(string? Impact, string? Database, string? Schema, string? Table,
    IReadOnlyList<string> Equality, IReadOnlyList<string> Inequality, IReadOnlyList<string> Include)
{
    /// <summary>The impact as a number, or null when the attribute is absent or not a number.</summary>
    public double? ImpactPercent => double.TryParse(Impact, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>
/// Whether the optimizer planned a statement under a row goal. A row goal comes from TOP, EXISTS, IN or a FAST n
/// hint. I-7: an attribute a build does not emit reads <see cref="Unknown"/>, never <see cref="NotApplied"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RowGoalState>))]
public enum RowGoalState
{
    Unknown,
    Applied,
    NotApplied,
}

public class PlanStatementSignals
{
    [JsonPropertyName("planGuideName")] public string? PlanGuideName { get; set; }
    [JsonPropertyName("planGuideDb")] public string? PlanGuideDb { get; set; }
    [JsonPropertyName("queryStoreHintId")] public string? QueryStoreHintId { get; set; }
    [JsonPropertyName("queryStoreHintText")] public string? QueryStoreHintText { get; set; }
    [JsonPropertyName("queryStoreHintSource")] public string? QueryStoreHintSource { get; set; }
    [JsonPropertyName("rowGoal")] public RowGoalState RowGoal { get; set; } = RowGoalState.Unknown;
    /// <summary><c>ShowPlanXML/@Build</c>, the SQL Server build that compiled the plan.</summary>
    [JsonPropertyName("build")] public string? Build { get; set; }
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = [];
}

public class PlanSummary
{
    [JsonPropertyName("ceVersion")] public string? CeVersion { get; set; }
    [JsonPropertyName("compileTimeMs")] public double? CompileTimeMs { get; set; }
    [JsonPropertyName("compileMemoryKB")] public double? CompileMemoryKB { get; set; }
    [JsonPropertyName("compileCpuMs")] public double? CompileCpuMs { get; set; }
    [JsonPropertyName("optimizationLevel")] public string? OptimizationLevel { get; set; }
    [JsonPropertyName("earlyAbortReason")] public string? EarlyAbortReason { get; set; }
    [JsonPropertyName("nonParallelReason")] public string? NonParallelReason { get; set; }
    [JsonPropertyName("queryHash")] public string? QueryHash { get; set; }
    [JsonPropertyName("planHash")] public string? PlanHash { get; set; }
    [JsonPropertyName("cachedPlanSizeKB")] public double? CachedPlanSizeKB { get; set; }
    [JsonPropertyName("dop")] public int? Dop { get; set; }
    [JsonPropertyName("memoryGrantKB")] public double? MemoryGrantKB { get; set; }
    [JsonPropertyName("parameterization")] public string? Parameterization { get; set; }
    [JsonPropertyName("setOptions")] public Dictionary<string, bool>? SetOptions { get; set; }
    [JsonPropertyName("parameters")] public List<PlanParameter>? Parameters { get; set; }
    [JsonPropertyName("statsUsed")] public List<PlanStatistic>? StatsUsed { get; set; }
    [JsonPropertyName("waitStats")] public List<PlanWaitStat>? WaitStats { get; set; }
    [JsonPropertyName("traceFlags")] public List<string>? TraceFlags { get; set; }
    [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
}

public class PlanParameter
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("dataType")] public string? DataType { get; set; }
    [JsonPropertyName("compiledValue")] public string? CompiledValue { get; set; }
    [JsonPropertyName("runtimeValue")] public string? RuntimeValue { get; set; }
}

public class PlanStatistic
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("table")] public string? Table { get; set; }
    [JsonPropertyName("modCount")] public long? ModCount { get; set; }
    [JsonPropertyName("samplingPct")] public double? SamplingPct { get; set; }
    [JsonPropertyName("lastUpdate")] public string? LastUpdate { get; set; }
}

public class PlanWaitStat
{
    [JsonPropertyName("waitType")] public string WaitType { get; set; } = "";
    [JsonPropertyName("waitMs")] public double WaitMs { get; set; }
    [JsonPropertyName("waitCount")] public long WaitCount { get; set; }
}

public class PlanNode
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("physicalType")] public string PhysicalType { get; set; } = "";
    [JsonPropertyName("cost")] public double Cost { get; set; }
    [JsonPropertyName("subTreeCost")] public double SubTreeCost { get; set; }
    [JsonPropertyName("relativeCost")] public double RelativeCost { get; set; }
    [JsonPropertyName("localCost")] public double LocalCost { get; set; }
    [JsonPropertyName("localCostPercentage")] public double LocalCostPercentage { get; set; }
    [JsonPropertyName("estimateRows")] public double EstimateRows { get; set; }
    [JsonPropertyName("actualRows")] public double? ActualRows { get; set; }
    [JsonPropertyName("estimateCPU")] public double EstimateCPU { get; set; }
    [JsonPropertyName("estimateIO")] public double EstimateIO { get; set; }
    [JsonPropertyName("avgRowSize")] public double AvgRowSize { get; set; }
    [JsonPropertyName("isParallel")] public bool IsParallel { get; set; }
    [JsonPropertyName("estimateExecutions")] public double EstimateExecutions { get; set; } = 1;
    [JsonPropertyName("objectDb")] public string? ObjectDb { get; set; }
    [JsonPropertyName("objectSchema")] public string? ObjectSchema { get; set; }
    [JsonPropertyName("predicate")] public string? Predicate { get; set; }
    [JsonPropertyName("badges")] public List<string> Badges { get; set; } = [];
    [JsonPropertyName("subtext")] public string[] Subtext { get; set; } = [];
    [JsonPropertyName("properties")] public Dictionary<string, string> Properties { get; set; } = [];
    /// <summary>This operator's warnings, one entry each, the same list "Warning Details" is joined from (lane
    /// query-centric-drilldown, QC-1: the query-context service reads the list, never the joined string).
    /// Not serialized.</summary>
    [JsonIgnore] public List<string> Warnings { get; set; } = [];
    /// <summary>The table of this operator's Object element, unquoted once (beside <see cref="ObjectDb"/> and
    /// <see cref="ObjectSchema"/>), so a caller lists the tables a plan touches without reading <see cref="Properties"/>.
    /// Not serialized.</summary>
    [JsonIgnore] public string? ObjectTable { get; set; }
}

public class PlanEdge
{
    [JsonPropertyName("source")] public int Source { get; set; }
    [JsonPropertyName("target")] public int Target { get; set; }
    [JsonPropertyName("rowCount")] public double RowCount { get; set; }
    [JsonPropertyName("rowSize")] public double RowSize { get; set; }
}

// ── Parser ────────────────────────────────────────────────────────────────────

public static class ExecutionPlanParser
{
    // GenerateUniqueIndexName lived here until 2026-10-07. It put the RAW table and column names into
    // the index name and then bracketed it unescaped, so a name holding ']' broke the statement. The
    // name now comes from IndexDdl.FormatIndexName (ASCII, <= 128, deterministic), the one builder.

    /// <summary>A plan attribute's identifier, unquoted exactly once (null stays null). See IndexDdl.UnquoteIdentifier.</summary>
    private static string? Unquote(string? value) => value is null ? null : IndexDdl.UnquoteIdentifier(value);

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> MetaElementNames =
    [
        "OutputList", "RunTimeInformation", "Warnings",
        "MemoryFractions", "InternalInfo",
        "RunTimePartitionSummary", "SeekPredicateNew", "SeekPredicates",
        "ParameterList"
    ];

    /// <summary>
    /// Parse showplan XML and return a JSON array string — one graph per statement in the batch.
    /// Multi-statement batches produce multiple entries; single-statement plans produce a 1-element array.
    /// </summary>
    public static string ParseToJson(string xml)
    {
        // Handle UTF-16 encoded plans
        if (xml.Length > 3 && xml[0] == '\uFEFF')
        {
            xml = xml.TrimStart('\uFEFF');
        }
        var graphs = ParseAll(xml);
        return JsonSerializer.Serialize(graphs, JsonOpts);
    }

    public static PlanGraph Parse(string xml)
    {
        try
        {
            // Handle UTF-16 encoded plans
            if (xml.Length > 3 && xml[0] == '\uFEFF')
            {
                xml = xml.TrimStart('\uFEFF');
            }
            var graphs = ParseAll(xml);

            Serilog.Log.Debug("Parsed execution plan successfully: {NodeCount} nodes, {EdgeCount} edges",
                graphs.FirstOrDefault()?.Nodes.Count ?? 0,
                graphs.FirstOrDefault()?.Edges.Count ?? 0);

            return graphs.FirstOrDefault() ?? new PlanGraph();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Execution plan parsing failed. XML length: {XmlLength} chars", xml?.Length ?? 0);

            // Log first 1000 chars of XML for diagnostics
            if (!string.IsNullOrWhiteSpace(xml))
            {
                var preview = xml.Length > 1000 ? xml.Substring(0, 1000) + "..." : xml;
                Serilog.Log.Debug("Plan XML preview: {PlanPreview}", preview);
            }

            return new PlanGraph();
        }
    }

    private static List<PlanGraph> ParseAll(string xml)
    {
        // Strip BOM and handle encoding mismatches
        xml = xml.TrimStart('\uFEFF', '\uFFFE', '\u0000');
        var doc = XDocument.Parse(xml);

        // VSCode-mssql / SSMS compatible selection - ignore namespaces completely.
        // Works across ALL showplan schema versions 2005 -> 2022, including stored
        // procedure plans with StmtCond (WHILE/IF) and deeply nested bodies.
        //
        // Strategy: collect every Stmt* element that owns a QueryPlan as a
        // direct/near-direct descendant (i.e. before the next nested Stmt*).
        // A StmtCond "owns" the condition QueryPlan (inside <Condition>).
        // The body statements inside <Then><Statements> and <Else><Statements>
        // are their own Stmt* elements and handled independently.
        // We exclude a StmtCond that has NO QueryPlan within itself before
        // the first nested Stmt* child (pure control-flow wrapper with no condition query).
        var stmts = doc.Descendants()
            .Where(e => e.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal))
            .Where(e =>
            {
                // Does this Stmt* element directly contain a QueryPlan before any nested Stmt*?
                foreach (var desc in e.Descendants())
                {
                    if (desc.Name.LocalName == "QueryPlan") return true;
                    // Stop if we hit a nested Stmt* — it owns everything below it
                    if (desc.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal) && desc != e) return false;
                }
                return false;
            })
            .ToList();

        // Handle cursor plans where QueryPlan is nested inside CursorPlan > Operation
        if (stmts.Count == 0)
        {
            stmts = doc.Descendants()
                .Where(e =>
                    e.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal) &&
                    e.Descendants().Any(c => c.Name.LocalName == "Operation"))
                .ToList();
        }

        // Final fallback: find any QueryPlan elements anywhere in the document
        if (stmts.Count == 0)
        {
            stmts = doc.Descendants()
                .Where(e => e.Name.LocalName == "QueryPlan")
                .Select(e => e.Parent)
                .Where(e => e != null)
                .ToList()!;
        }

        if (stmts.Count == 0) return [new PlanGraph()];

        // Total batch cost = sum of all statement costs (for per-statement % of batch)
        double batchTotal = stmts.Sum(s => ParseDouble(s.Attribute("StatementSubTreeCost")?.Value));
        if (batchTotal <= 0) batchTotal = 1.0;

        // The build that compiled the plan decides what an ABSENT attribute means (I-7).
        var build = doc.Root?.Attribute("Build")?.Value;

        var result = new List<PlanGraph>();
        for (int i = 0; i < stmts.Count; i++)
            result.Add(ParseStatement(stmts[i], stmtNumber: i + 1, batchTotal, build));
        return result;
    }

    /// <summary>
    /// The first SQL Server major version PROVED to write <c>EstimateRowsWithoutRowGoal</c> on a row-goal plan:
    /// 16.0.4275.2 under FAST 10 (meta evidence fast-n-override-2026-09-29, probe-2022/fast10-probe.out:7).
    /// 14.0.2130.4 omits it under the same plan shape (probe-2017/fast10-probe-2017.out:7), and 15.x is untested,
    /// so below this major an absent attribute reads <see cref="RowGoalState.Unknown"/>. Pinned by
    /// ExecutionPlanStatementSignalsTests.G5_a_2017_plan_without_the_attribute_reads_unknown_not_not_applied.
    /// </summary>
    internal const int RowGoalAttributeMinMajor = 16;

    private static PlanStatementSignals ReadStatementSignals(XElement stmt, XElement? queryPlan, string? build)
    {
        static string? Attr(XElement e, string name)
        {
            var v = e.Attribute(name)?.Value;
            return string.IsNullOrEmpty(v) ? null : v;
        }

        var rowGoalPresent = queryPlan?.Descendants()
            .Any(e => e.Name.LocalName == "RelOp" && e.Attribute("EstimateRowsWithoutRowGoal") != null) ?? false;
        return new PlanStatementSignals
        {
            PlanGuideName = Attr(stmt, "PlanGuideName"),
            PlanGuideDb = Attr(stmt, "PlanGuideDB"),
            QueryStoreHintId = Attr(stmt, "QueryStoreStatementHintId"),
            QueryStoreHintText = Attr(stmt, "QueryStoreStatementHintText"),
            QueryStoreHintSource = Attr(stmt, "QueryStoreStatementHintSource"),
            RowGoal = ClassifyRowGoal(rowGoalPresent, queryPlan != null, build),
            Build = build,
            Warnings = queryPlan?.Elements().FirstOrDefault(e => e.Name.LocalName == "Warnings") is { } stmtWarnings ? ReadWarningParts(stmtWarnings) : [],
        };
    }

    private static List<string> ReadWarningParts(XElement warningsEl)
    {
        var warningParts = new List<string>();
        if (warningsEl.Attribute("NoJoinPredicate")?.Value is "true" or "1")
            warningParts.Add("No Join Predicate");
        foreach (var spill in warningsEl.Descendants()
            .Where(e => e.Name.LocalName == "SpillToTempDb"))
        {
            var spillLevel = spill.Attribute("SpillLevel")?.Value;
            warningParts.Add(spillLevel != null ? $"Spill (Level {spillLevel})" : "Spill to TempDb");
        }
        foreach (var wait in warningsEl.Descendants()
            .Where(e => e.Name.LocalName == "Wait"))
        {
            var waitType = wait.Attribute("WaitType")?.Value;
            if (waitType != null) warningParts.Add($"Wait: {waitType}");
        }
        if (warningsEl.Descendants().Any(e => e.Name.LocalName == "ColumnsWithNoStatistics"))
            warningParts.Add("Missing Column Statistics");
        if (warningsEl.Descendants().Any(e => e.Name.LocalName == "UnmatchedIndexes"))
            warningParts.Add("Unmatched Indexes");
        foreach (var conv in warningsEl.Descendants()
            .Where(e => e.Name.LocalName == "PlanAffectingConvert"))
        {
            // #4 Column-level implicit conversion detail
            var expr = conv.Attribute("Expression")?.Value;
            var convertIssue = conv.Attribute("ConvertIssue")?.Value; // "Seek Plan" or "Cardinality Estimate"

            var convMsg = "Implicit Convert";
            if (expr != null) convMsg += $": {expr}";
            if (convertIssue != null) convMsg += $" — affects {convertIssue}"; // voice-lint:allow pre-existing wording moved unchanged into ReadWarningParts
            warningParts.Add(convMsg);
        }
        if (warningsEl.Descendants().Any(e => e.Name.LocalName == "SortSpillDetails"))
            warningParts.Add("Sort Spill");
        if (warningsEl.Descendants().Any(e => e.Name.LocalName == "HashSpillDetails"))
            warningParts.Add("Hash Spill");
        var memoryGrant = warningsEl.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "MemoryGrantWarning");
        if (memoryGrant != null)
        {
            var grantKind = memoryGrant.Attribute("GrantWarningKind")?.Value;
            warningParts.Add(grantKind != null ? $"Memory Grant: {grantKind}" : "Memory Grant Warning");
        }
        return warningParts;
    }

    /// <summary>I-7: present = applied on any build; absent = not applied ONLY on a build known to emit the
    /// attribute (<see cref="RowGoalAttributeMinMajor"/>); everything else is unknown.</summary>
    internal static RowGoalState ClassifyRowGoal(bool attributePresent, bool hasQueryPlan, string? build)
    {
        if (attributePresent) return RowGoalState.Applied;
        if (!hasQueryPlan) return RowGoalState.Unknown;
        return MajorOf(build) >= RowGoalAttributeMinMajor ? RowGoalState.NotApplied : RowGoalState.Unknown;
    }

    private static int MajorOf(string? build)
    {
        if (string.IsNullOrEmpty(build)) return 0;
        var dot = build.IndexOf('.');
        return int.TryParse(dot < 0 ? build : build[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            ? major : 0;
    }

    /// <summary>
    /// THE ONE READ of a statement plan's <c>MissingIndexGroup</c> elements (lane query-centric-drilldown, QC-2, moved
    /// here from <see cref="ParseStatement"/>). The plan viewer's Recommendations and
    /// <c>QueryContextService</c> both come from this list; a second walk of the element is the defect this exists to
    /// prevent. Guard: QueryContextJoinTests (both fixture plans) and the plan viewer's own tests.
    /// </summary>
    internal static IReadOnlyList<PlanMissingIndex> ReadMissingIndexes(XElement queryPlan)
    {
        var result = new List<PlanMissingIndex>();
        foreach (var mig in queryPlan.Descendants()
                                     .Where(e => e.Name.LocalName == "MissingIndexGroup"))
        {
            var impact = mig.Attribute("Impact")?.Value;
            var mi = mig.Elements().FirstOrDefault(e => e.Name.LocalName == "MissingIndex");
            if (mi == null) continue;

            // Unquoted EXACTLY once: Trim('[', ']') stripped every edge bracket, so a name ending in ']'
            // lost characters and a doubled ']]' stayed doubled.
            var table = Unquote(mi.Attribute("Table")?.Value);
            var schema = Unquote(mi.Attribute("Schema")?.Value);
            var db = Unquote(mi.Attribute("Database")?.Value);

            // Extract columns by usage type
            var equality = new List<string>();
            var inequality = new List<string>();
            var include = new List<string>();
            foreach (var cg in mi.Elements().Where(e => e.Name.LocalName == "ColumnGroup"))
            {
                var usage = cg.Attribute("Usage")?.Value;
                var cols = cg.Elements()
                    .Where(e => e.Name.LocalName == "Column")
                    .Select(c => Unquote(c.Attribute("Name")?.Value))
                    .Where(c => c != null)
                    .ToList();
                switch (usage)
                {
                    case "EQUALITY": equality.AddRange(cols!); break;
                    case "INEQUALITY": inequality.AddRange(cols!); break;
                    case "INCLUDE": include.AddRange(cols!); break;
                }
            }
            result.Add(new PlanMissingIndex(impact, db, schema, table, equality, inequality, include));
        }
        return result;
    }

    /// <summary>Every statement graph of one plan document. Unlike <see cref="Parse"/> it THROWS on a document it
    /// cannot read, so a caller that must name an unreadable plan (the query-context service) can.</summary>
    internal static List<PlanGraph> ParseStatements(string xml) => ParseAll(xml);

    private static PlanGraph ParseStatement(XElement? stmtSimple, int stmtNumber, double batchTotal, string? build)
    {
        var graph = new PlanGraph();
        if (stmtSimple == null) return graph;
        graph.StatementNumber = stmtNumber;

        graph.Query = stmtSimple.Attribute("StatementText")?.Value;

        double rootCost = ParseDouble(stmtSimple.Attribute("StatementSubTreeCost")?.Value);
        graph.BatchPct = batchTotal > 0 ? rootCost / batchTotal * 100.0 : 100.0;
        if (rootCost <= 0) rootCost = 1.0;

        // Find the QueryPlan for this statement:
        // 1. Direct child (StmtSimple normal case)
        // 2. Under <Condition> (StmtCond WHILE/IF with condition query)
        // 3. Any descendant before the first nested Stmt* (cursor plans, unusual shapes)
        var queryPlan = stmtSimple.Elements()
                            .FirstOrDefault(e => e.Name.LocalName == "QueryPlan")
                        ?? stmtSimple.Elements()
                            .FirstOrDefault(e => e.Name.LocalName == "Condition")
                            ?.Elements()
                            .FirstOrDefault(e => e.Name.LocalName == "QueryPlan")
                        ?? FindQueryPlanBeforeNestedStmt(stmtSimple);

        graph.StatementSignals = ReadStatementSignals(stmtSimple, queryPlan, build);

        if (queryPlan == null)
            return graph;   // no operators — return empty graph, caller skips it

        // Missing index recommendations: ONE read of the MissingIndexGroup elements (ReadMissingIndexes), shared
        // with the query-context service through graph.MissingIndexes (lane query-centric-drilldown, QC-2).
        graph.MissingIndexes = ReadMissingIndexes(queryPlan);
        foreach (var found in graph.MissingIndexes)
        {
            var impact = found.Impact;
            var table = found.Table;
            var schema = found.Schema;
            var db = found.Database;
            var include = found.Include;

            // Equality columns first, then inequality: the DMV's own key order.
            var keyCols = found.Equality.Concat(found.Inequality).ToList();

            // Built by IndexDdl (I-0): three-part target, every name quoted, a generated ASCII name, and
            // the {OPTION} template the plan viewer's IndexOptionSubstitution fills. The guardrail is its
            // OWN entry (kind "advice"), never '--' lines inside the template (critic C2). An index DDL
            // literal written here instead fails IndexDdlEmissionCensusTests.
            var built = IndexDdl.FormatCreateIndex(new IndexTarget(db, schema, table), keyCols, include,
                                                   indexName: null, withOptionsTemplate: true);
            var shownTarget = built.Ok ? built.Script!.Target : string.Join(".", new[] { db, schema, table }.Where(p => !string.IsNullOrEmpty(p)));
            graph.Recommendations.Add($"Missing index on {shownTarget} (Impact: {impact}%)");
            graph.RecommendationKinds.Add("summary");
            if (built.Ok)
            {
                graph.Recommendations.Add(built.Script!.Statement);
                graph.RecommendationKinds.Add("ddl");
                graph.Recommendations.Add(built.Script.AdviceText);
                graph.RecommendationKinds.Add("advice");
            }
            else
            {
                graph.Recommendations.Add("No index script is offered for this suggestion. " + built.RefusalText);
                graph.RecommendationKinds.Add("advice");
            }
        }

        // ── Plan Summary (statement-level metadata) ────────────────────────────
        graph.Summary = ExtractSummary(stmtSimple, queryPlan);

        // Synthetic SELECT root node — SSMS always renders the statement wrapper as the
        // leftmost box (Cost: 0 %). NodeId = -1 so it never collides with XML NodeIds (≥ 0).
        const int selectNodeId = -1;
        var selectNode = new PlanNode
        {
            Id = selectNodeId,
            Type = "Select",
            PhysicalType = "Select",
            SubTreeCost = rootCost,
            RelativeCost = 100.0,
        };
        // Surface plan-level metadata on the root node so the detail pane can show it
        if (graph.Summary?.CachedPlanSizeKB > 0)
            selectNode.Properties["Cached Plan Size"] = $"{graph.Summary.CachedPlanSizeKB:N0} KB";
        if (graph.Summary?.MemoryGrantKB > 0)
            selectNode.Properties["Memory Grant (KB)"] = $"{graph.Summary.MemoryGrantKB:N0}";
        if (graph.Summary?.Dop > 0)
            selectNode.Properties["Degree of Parallelism"] = graph.Summary.Dop.ToString();
        if (!string.IsNullOrEmpty(graph.Summary?.OptimizationLevel))
            selectNode.Properties["Optimization Level"] = graph.Summary.OptimizationLevel;
        graph.Nodes.Add(selectNode);

        // Parse operator tree from first RelOp under QueryPlan, wired as child of SELECT.
        var rootRelOp = queryPlan.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "RelOp");
        if (rootRelOp != null)
            ParseRelOpTree(rootRelOp, parentId: selectNodeId, graph, rootCost);

        // Post-order traversal to calculate local node costs (vscode-mssql algorithm)
        // Process children first, then parent - bottom up. The children are looked up by Source and the nodes by Id
        // once, before the loop (G8, lane bundle-code-hotspots-and-plan-viewer): a scan of every edge and node per node
        // was quadratic in the plan's size. Same edges in the same order, and the FIRST node of a repeated Id, as the
        // scans gave. Guard: ExecutionPlanParserDepthTests (costs equal to the scan on every fixture plan).
        var childEdgesBySource = graph.Edges.ToLookup(e => e.Source);
        var nodeById = new Dictionary<int, PlanNode>();
        foreach (var n in graph.Nodes) nodeById.TryAdd(n.Id, n);
        foreach (var node in graph.Nodes.OrderByDescending(n => n.Id))
        {
            double childCostSum = 0.0;
            foreach (var edge in childEdgesBySource[node.Id])
            {
                if (nodeById.TryGetValue(edge.Target, out var childNode))
                {
                    childCostSum += childNode.SubTreeCost;
                }
            }
            // Local cost = this node's subtree cost minus sum of all children subtree costs
            node.LocalCost = Math.Max(node.SubTreeCost - childCostSum, 0.0);
            node.LocalCostPercentage = rootCost > 0 ? node.LocalCost / rootCost * 100.0 : 0.0;
        }

        return graph;
    }

    /// <summary>
    /// Walks the operator tree under <paramref name="rootRelOp"/> with a loop and an explicit stack: pre-order, children
    /// in document order (pushed in reverse), so the nodes, their order, the edges and every property are the ones the
    /// recursive walk it replaced produced (T2, lane bundle-code-hotspots-and-plan-viewer). The recursive walk took one
    /// stack frame per plan level and overflowed on a deep plan, and a .NET stack overflow cannot be caught: it ends the
    /// whole process. Invariant: no method of ExecutionPlanParser calls itself. Guard: ExecutionPlanParserDepthTests.
    /// </summary>
    private static void ParseRelOpTree(XElement rootRelOp, int parentId, PlanGraph graph, double rootCost)
    {
        var stack = new Stack<(XElement RelOp, int ParentId)>();
        stack.Push((rootRelOp, parentId));
        while (stack.Count > 0)
        {
            var (relOp, parent) = stack.Pop();
            var nodeId = ParseRelOpNode(relOp, parent, graph, rootCost);
            var children = GetDirectRelOpChildren(relOp).ToList();
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push((children[i], nodeId));
        }
    }

    /// <summary>One operator: adds its node and the edge from <paramref name="parentId"/>, returns its node id. Its child
    /// operators are walked by <see cref="ParseRelOpTree"/>, never from here.</summary>
    private static int ParseRelOpNode(XElement relOp, int parentId, PlanGraph graph, double rootCost)
    {
        // Fallback ids go negative (below the -1 SELECT root) so they can never
        // collide with a real XML NodeId (>= 0) parsed later in the same graph.
        int nodeId = int.TryParse(relOp.Attribute("NodeId")?.Value, out var nid)
            ? nid
            : -2 - graph.Nodes.Count;

        double subTreeCost = ParseDouble(relOp.Attribute("EstimatedTotalSubtreeCost")?.Value);
        // Showplan 1.599 declares no EstimateExecutions attribute (I3: ExecutionPlanParserSchemaNamesTests). An
        // operator's estimated executions are 1 + EstimateRebinds + EstimateRewinds (missing = 0): on a nested loop's
        // inner side that is about the outer input's EstimateRows. Guard: ExecutionPlanParserDeclaredReadsTests.
        var rebinds = ParseDouble(relOp.Attribute("EstimateRebinds")?.Value);
        var rewinds = ParseDouble(relOp.Attribute("EstimateRewinds")?.Value);

        var node = new PlanNode
        {
            Id = nodeId,
            Type = relOp.Attribute("LogicalOp")?.Value
                        ?? relOp.Attribute("PhysicalOp")?.Value
                        ?? "Unknown",
            PhysicalType = relOp.Attribute("PhysicalOp")?.Value ?? "",
            EstimateRows = ParseDouble(relOp.Attribute("EstimateRows")?.Value),
            EstimateCPU = ParseDouble(relOp.Attribute("EstimateCPU")?.Value),
            EstimateIO = ParseDouble(relOp.Attribute("EstimateIO")?.Value),
            AvgRowSize = ParseDouble(relOp.Attribute("AvgRowSize")?.Value),
            SubTreeCost = subTreeCost,
            RelativeCost = rootCost > 0 ? subTreeCost / rootCost * 100.0 : 0,
            IsParallel = relOp.Attribute("Parallel")?.Value is "1" or "true",
            EstimateExecutions = 1.0 + rebinds + rewinds,
        };

        node.Cost = node.EstimateCPU + node.EstimateIO;

        // Badges. The operator's OWN Warnings only (T3): a Descendants() read badged every parent of a warned operator.
        bool hasWarnings = OwnElements(relOp, "Warnings").Any();
        if (hasWarnings) node.Badges.Add("Warning");
        if (node.IsParallel) node.Badges.Add("Parallelism");
        if (node.RelativeCost > 50) node.Badges.Add("High Cost");

        // Runtime counters (actual plan): an operator's actual figures come from its OWN RunTimeInformation, the direct
        // child of its RelOp, only. A Descendants() read here also summed every operator below it (T1, lane
        // bundle-code-hotspots-and-plan-viewer). Guard: ExecutionPlanParserDeclaredReadsTests.
        var rtCounters = relOp.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "RunTimeInformation")
            ?.Elements()
            .Where(e => e.Name.LocalName == "RunTimeCountersPerThread")
            .ToList() ?? new List<XElement>();

        // Actual rows: the SUM of ActualRows over the operator's own threads (T4, lane bundle-code-hotspots-and-plan-viewer).
        // A parallel operator lists its highest worker thread first and thread 0 last, so the first element alone was one
        // worker's share. Guard: ExecutionPlanParserDeclaredReadsTests.
        if (rtCounters.Count > 0)
        {
            double ar = 0;
            foreach (var rt in rtCounters) ar += ParseDouble(rt.Attribute("ActualRows")?.Value);
            if (ar > 0) node.ActualRows = ar;

            // Best practice: Flag large discrepancies between estimated and actual rows. ActualRows is the total over
            // ALL executions and EstimateRows is PER execution, so the comparison is with EstimateRows x
            // EstimateExecutions (G3): per execution, every inner side of a nested loop read as a mismatch. The plan
            // viewer's edge colour (queryPlanV2.js rowEstimateMismatch) applies the same rule.
            // Guard: ExecutionPlanParserDeclaredReadsTests.
            if (node.ActualRows.HasValue && node.EstimateRows > 0)
            {
                double ratio = node.ActualRows.Value / (node.EstimateRows * node.EstimateExecutions);
                if (ratio > 10 || ratio < 0.1) node.Badges.Add("Row Estimate Mismatch");
            }
        }

        // ── Additional RelOp attributes ─────────────────────────────────────────
        var rowsRead = ParseDouble(relOp.Attribute("EstimatedRowsRead")?.Value);
        var tableCard = ParseDouble(relOp.Attribute("TableCardinality")?.Value);
        var ordered = relOp.Attribute("Ordered")?.Value;

        if (rebinds > 0) node.Properties["Estimated Rebinds"] = rebinds.ToString("N0");
        if (rewinds > 0) node.Properties["Estimated Rewinds"] = rewinds.ToString("N0");
        if (rowsRead > 0) node.Properties["Est. Rows Read"] = rowsRead.ToString("N0");
        if (tableCard > 0) node.Properties["Table Cardinality"] = tableCard.ToString("N0");
        if (ordered != null) node.Properties["Ordered"] = ordered;

        // ── Runtime counters (actual execution plan; the operator's own threads, read above) ──
        if (rtCounters.Count > 0)
        {
            double totalActualExec = 0, totalElapsedMs = 0, totalCpuMs = 0;
            double totalActualRowsRead = 0, totalScans = 0, totalLogicalReads = 0;
            double totalPhysicalReads = 0, totalReadAheadReads = 0;
            int threadCount = 0;
            foreach (var rt in rtCounters)
            {
                totalActualExec += ParseDouble(rt.Attribute("ActualExecutions")?.Value);
                totalElapsedMs += ParseDouble(rt.Attribute("ActualElapsedms")?.Value);
                totalCpuMs += ParseDouble(rt.Attribute("ActualCPUms")?.Value);
                totalActualRowsRead += ParseDouble(rt.Attribute("ActualRowsRead")?.Value);
                totalScans += ParseDouble(rt.Attribute("ActualScans")?.Value);
                totalLogicalReads += ParseDouble(rt.Attribute("ActualLogicalReads")?.Value);
                totalPhysicalReads += ParseDouble(rt.Attribute("ActualPhysicalReads")?.Value);
                totalReadAheadReads += ParseDouble(rt.Attribute("ActualReadAheads")?.Value);
                threadCount++;
            }
            if (totalActualExec > 0) node.Properties["Actual Executions"] = totalActualExec.ToString("N0");
            if (totalElapsedMs > 0) node.Properties["Actual Elapsed (ms)"] = totalElapsedMs.ToString("N1");
            if (totalCpuMs > 0) node.Properties["Actual CPU (ms)"] = totalCpuMs.ToString("N1");
            if (totalActualRowsRead > 0) node.Properties["Actual Rows Read"] = totalActualRowsRead.ToString("N0");
            if (totalScans > 0) node.Properties["Actual Scans"] = totalScans.ToString("N0");
            if (totalLogicalReads > 0) node.Properties["Actual Logical Reads"] = totalLogicalReads.ToString("N0");
            if (totalPhysicalReads > 0) node.Properties["Actual Physical Reads"] = totalPhysicalReads.ToString("N0");
            if (totalReadAheadReads > 0) node.Properties["Actual Read-Ahead"] = totalReadAheadReads.ToString("N0");
            if (threadCount > 1) node.Properties["Thread Count"] = threadCount.ToString();
        }

        // ── Warnings detail ──────────────────────────────────────────────────────
        var warningsEl = relOp.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Warnings");
        if (warningsEl != null)
        {
            var warningParts = ReadWarningParts(warningsEl);
            if (warningParts.Count > 0)
                node.Properties["Warning Details"] = string.Join("; ", warningParts);
            node.Warnings = warningParts;
        }

        // ── OutputList ───────────────────────────────────────────────────────────
        var outputList = relOp.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "OutputList");
        if (outputList != null)
        {
            var cols = outputList.Elements()
                .Where(e => e.Name.LocalName == "ColumnReference")
                .Select(c =>
                {
                    var col = c.Attribute("Column")?.Value;
                    var table = c.Attribute("Table")?.Value?.Trim('[', ']');
                    return table != null ? $"{table}.{col}" : col;
                })
                .Where(c => c != null)
                .ToList();
            if (cols.Count > 0)
                node.Properties["Output"] = string.Join(", ", cols);
        }

        // Object subtext (table / index name) and full path from operator element
        var opEl = GetOperatorElement(relOp);
        if (opEl != null)
        {
            // ── Operator-specific attributes ─────────────────────────────────────
            var opOrdered = opEl.Attribute("Ordered")?.Value;
            var opLookup = opEl.Attribute("Lookup")?.Value;
            var forcedIndex = opEl.Attribute("ForcedIndex")?.Value;
            var forceScan = opEl.Attribute("ForceScan")?.Value;
            var noExpand = opEl.Attribute("NoExpandHint")?.Value;
            var storage = opEl.Attribute("Storage")?.Value;
            var scanDir = opEl.Attribute("ScanDirection")?.Value;

            if (opOrdered is "true" or "1") node.Properties["Scan Ordered"] = "True";
            if (opLookup is "true" or "1") node.Properties["Lookup"] = "True";
            if (forcedIndex is "true" or "1") node.Properties["Forced Index"] = "True";
            if (forceScan is "true" or "1") node.Properties["Force Scan"] = "True";
            if (noExpand is "true" or "1") node.Properties["NOEXPAND Hint"] = "True";
            if (storage != null) node.Properties["Storage"] = storage;
            if (scanDir != null) node.Properties["Scan Direction"] = scanDir;

            // Only search within this operator's own XML — stop at nested RelOp boundaries
            // so Compute Scalar doesn't inherit the Object/Predicate from a child TVF or scan.
            // OwnElements is that rule, once (T3); the Ancestors() filter it replaced cost a walk to the
            // operator per match, quadratic in plan depth.
            var objEl = OwnElements(opEl, "Object").FirstOrDefault();
            if (objEl != null)
            {
                var items = new List<string>(2);
                // Unquoted exactly once (2026-10-07): these feed the plan viewer's index spec, and
                // Trim('[', ']') mangled a name ending in ']' and kept a doubled ']]'.
                var table = Unquote(objEl.Attribute("Table")?.Value);
                var index = Unquote(objEl.Attribute("Index")?.Value);
                if (table != null) items.Add(table);
                if (index != null) items.Add(index);
                // Add concise cost info like SSMS
                items.Add($"Cost: {node.RelativeCost:F1}%");
                if (node.EstimateRows > 0) items.Add($"Rows: {node.EstimateRows:N0}");
                if (node.EstimateIO > 0) items.Add($"I/O: {node.EstimateIO:F2}");
                node.Subtext = [.. items];
                node.ObjectDb = Unquote(objEl.Attribute("Database")?.Value);
                node.ObjectSchema = Unquote(objEl.Attribute("Schema")?.Value);
                node.ObjectTable = table;
                if (index != null) node.Properties["Index"] = index;
                if (table != null) node.Properties["Table"] = table;
            }

            // ── Predicate ────────────────────────────────────────────────────────
            var predEl = OwnElements(opEl, "Predicate").FirstOrDefault();
            if (predEl != null)
            {
                var scalar = predEl.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "ScalarOperator");
                node.Predicate = scalar?.Attribute("ScalarString")?.Value;
            }

            // ── Seek Predicates (separate from Predicate) ────────────────────────
            var seekEl = OwnDescendants(opEl)
                .FirstOrDefault(e => e.Name.LocalName is "SeekPredicateNew" or "SeekPredicates");
            if (seekEl != null)
            {
                var seekScalars = OwnElements(seekEl, "ScalarOperator")
                    .Select(s => s.Attribute("ScalarString")?.Value)
                    .Where(v => v != null)
                    .ToList();
                if (seekScalars.Count > 0)
                    node.Properties["Seek Predicate"] = string.Join(" AND ", seekScalars);
            }

            // ── DefinedValues (computed columns) ─────────────────────────────────
            var defVals = OwnElements(opEl, "DefinedValue").ToList();
            if (defVals.Count > 0)
            {
                var defs = new List<string>();
                foreach (var dv in defVals)
                {
                    var colRef = dv.Elements()
                        .FirstOrDefault(e => e.Name.LocalName == "ColumnReference");
                    var scalarOp = dv.Descendants()
                        .FirstOrDefault(e => e.Name.LocalName == "ScalarOperator");
                    var colName = colRef?.Attribute("Column")?.Value;
                    var expr = scalarOp?.Attribute("ScalarString")?.Value;
                    if (colName != null && expr != null)
                        defs.Add($"{colName} = {expr}");
                    else if (colName != null)
                        defs.Add(colName);
                }
                if (defs.Count > 0)
                    node.Properties["Defined Values"] = string.Join("; ", defs);
            }

            // ── Hash Keys / Order By / Group By ──────────────────────────────────
            ExtractColumnList(opEl, "HashKeysProbe", "Hash Keys (Probe)", node);
            ExtractColumnList(opEl, "HashKeysBuild", "Hash Keys (Build)", node);
            ExtractColumnList(opEl, "ProbeColumn", "Probe Column", node);
            ExtractColumnList(opEl, "OrderBy", "Order By", node);
            ExtractColumnList(opEl, "GroupBy", "Group By", node);
            ExtractColumnList(opEl, "PartitionColumns", "Partition Columns", node);

            // ── Nested Loops outer references ────────────────────────────────────
            var outerRefs = opEl.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "OuterReferences");
            if (outerRefs != null)
            {
                var refs = outerRefs.Elements()
                    .Where(e => e.Name.LocalName == "ColumnReference")
                    .Select(c => c.Attribute("Column")?.Value)
                    .Where(v => v != null)
                    .ToList();
                if (refs.Count > 0)
                    node.Properties["Outer References"] = string.Join(", ", refs);
            }
        }

        graph.Nodes.Add(node);

        if (parentId != int.MinValue)   // int.MinValue = "no parent" sentinel; -1 is valid (SELECT root)
            graph.Edges.Add(new PlanEdge
            {
                Source = parentId,
                Target = nodeId,
                RowCount = node.EstimateRows,
                RowSize = node.AvgRowSize
            });

        return nodeId;
    }

    /// <summary>
    /// Walks descendants of <paramref name="stmt"/> in document order and returns the first
    /// QueryPlan element found before any nested Stmt* element.  Used as a fallback for
    /// unusual plan shapes (cursor plans, nested CursorPlan wrappers, etc.).
    /// Returns null when no QueryPlan exists before the first nested Stmt*.
    /// </summary>
    private static XElement? FindQueryPlanBeforeNestedStmt(XElement stmt)
    {
        foreach (var desc in stmt.Descendants())
        {
            if (desc.Name.LocalName == "QueryPlan") return desc;
            if (desc.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal) && desc != stmt)
                return null; // hit a nested statement before finding a QueryPlan
        }
        return null;
    }

    /// <summary>
    /// Returns the first child of relOp that is not a metadata element
    /// (OutputList, Warnings, RunTimeInformation, etc.).
    /// This is the operator-specific element (e.g. NestedLoops, IndexScan).
    /// </summary>
    private static XElement? GetOperatorElement(XElement relOp) =>
        relOp.Elements()
             .FirstOrDefault(e => !MetaElementNames.Contains(e.Name.LocalName));

    /// <summary>
    /// Returns RelOp elements whose nearest RelOp ancestor is <paramref name="relOp"/>.
    /// This correctly identifies direct children regardless of nesting depth inside
    /// operator-specific wrapper elements (e.g. NestedLoops, HashMatch).
    /// </summary>
    private static IEnumerable<XElement> GetDirectRelOpChildren(XElement relOp) => OwnElements(relOp, "RelOp");

    /// <summary>
    /// The elements under <paramref name="scope"/> that belong to it and not to an operator below it, in document order:
    /// a <c>RelOp</c> below <paramref name="scope"/> is yielded but never entered. THE ONE RULE for a per-operator read
    /// (T1/T3, lane bundle-code-hotspots-and-plan-viewer): a <c>Descendants()</c> read on a RelOp or its operator element
    /// sees every operator under it, so a figure read that way can come from a child. A loop with an explicit stack,
    /// linear in the scope's own XML (no recursion: ExecutionPlanParserDepthTests). Guards: ExecutionPlanParserDepthTests
    /// (node order against a recursive oracle), ExecutionPlanParserDeclaredReadsTests (own runtime counters).
    /// </summary>
    private static IEnumerable<XElement> OwnDescendants(XElement scope)
    {
        var stack = new Stack<XElement>();
        PushChildrenInReverse(stack, scope);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            yield return e;
            if (e.Name.LocalName != "RelOp")
                PushChildrenInReverse(stack, e);
        }
    }

    /// <summary><see cref="OwnDescendants"/> named <paramref name="localName"/> (any namespace, as every read here).</summary>
    private static IEnumerable<XElement> OwnElements(XElement scope, string localName)
    {
        foreach (var e in OwnDescendants(scope))
            if (e.Name.LocalName == localName)
                yield return e;
    }

    /// <summary>Pushes <paramref name="parent"/>'s child elements so the first child is popped first.</summary>
    private static void PushChildrenInReverse(Stack<XElement> stack, XElement parent)
    {
        var children = parent.Elements().ToList();
        for (var i = children.Count - 1; i >= 0; i--)
            stack.Push(children[i]);
    }

    private static void ExtractColumnList(XElement opEl, string elementName, string label, PlanNode node)
    {
        var el = opEl.Elements()
            .FirstOrDefault(e => e.Name.LocalName == elementName);
        if (el == null) return;

        // Some elements (OrderBy) wrap columns in OrderByColumn elements. OwnElements: never a column of an operator
        // nested below (T3).
        var colRefs = OwnElements(el, "ColumnReference").ToList();
        if (colRefs.Count == 0) return;

        var cols = colRefs.Select(c =>
        {
            var col = c.Attribute("Column")?.Value;
            var table = c.Attribute("Table")?.Value?.Trim('[', ']');
            var asc = c.Parent?.Attribute("Ascending")?.Value;
            var name = table != null ? $"{table}.{col}" : col;
            if (asc != null) name += asc is "true" or "1" ? " ASC" : " DESC";
            return name;
        })
        .Where(c => c != null)
        .ToList();

        if (cols.Count > 0)
            node.Properties[label] = string.Join(", ", cols);
    }

    private static PlanSummary ExtractSummary(XElement stmt, XElement queryPlan)
    {
        var summary = new PlanSummary();

        // ── Statement-level attributes ──────────────────────────────────────────
        summary.CeVersion = stmt.Attribute("CardinalityEstimationModelVersion")?.Value;
        summary.OptimizationLevel = stmt.Attribute("StatementOptmLevel")?.Value;
        summary.EarlyAbortReason = stmt.Attribute("StatementOptmEarlyAbortReason")?.Value;
        summary.QueryHash = stmt.Attribute("QueryHash")?.Value;
        summary.PlanHash = stmt.Attribute("QueryPlanHash")?.Value;
        summary.Parameterization = stmt.Attribute("StatementParameterizationType")?.Value;

        var compileTimeAttr = stmt.Attribute("CompileTime")?.Value;
        if (compileTimeAttr != null) summary.CompileTimeMs = ParseDouble(compileTimeAttr);

        var compileMemAttr = stmt.Attribute("CompileMemory")?.Value;
        if (compileMemAttr != null) summary.CompileMemoryKB = ParseDouble(compileMemAttr);

        var compileCpuAttr = stmt.Attribute("CompileCPU")?.Value;
        if (compileCpuAttr != null) summary.CompileCpuMs = ParseDouble(compileCpuAttr);

        // ── QueryPlan-level attributes ──────────────────────────────────────────
        var dopAttr = queryPlan.Attribute("DegreeOfParallelism")?.Value;
        if (dopAttr != null && int.TryParse(dopAttr, out var dop)) summary.Dop = dop;

        var nonParallelAttr = queryPlan.Attribute("NonParallelPlanReason")?.Value;
        if (nonParallelAttr != null) summary.NonParallelReason = nonParallelAttr;

        var cachedPlanAttr = queryPlan.Attribute("CachedPlanSize")?.Value;
        if (cachedPlanAttr != null) summary.CachedPlanSizeKB = ParseDouble(cachedPlanAttr);

        // Memory grant at statement level
        var memGrantEl = queryPlan.Elements().FirstOrDefault(e => e.Name.LocalName == "MemoryGrantInfo");
        if (memGrantEl != null)
        {
            var grantedKB = memGrantEl.Attribute("GrantedMemory")?.Value
                         ?? memGrantEl.Attribute("SerialDesiredMemory")?.Value;
            if (grantedKB != null) summary.MemoryGrantKB = ParseDouble(grantedKB);
        }

        // ── Parameters (compiled vs runtime values) ─────────────────────────────
        var paramList = queryPlan.Descendants()
            .Where(e => e.Name.LocalName == "ColumnReference"
                     && e.Parent?.Name.LocalName == "ParameterList")
            .ToList();
        if (paramList.Count > 0)
        {
            summary.Parameters = paramList.Select(p => new PlanParameter
            {
                Name = p.Attribute("Column")?.Value ?? "",
                DataType = p.Attribute("ParameterDataType")?.Value,
                CompiledValue = p.Attribute("ParameterCompiledValue")?.Value,
                RuntimeValue = p.Attribute("ParameterRuntimeValue")?.Value
            }).ToList();
        }

        // ── Statistics used ─────────────────────────────────────────────────────
        var statsUsed = queryPlan.Descendants()
            .Where(e => e.Name.LocalName == "StatisticsInfo")
            .ToList();
        if (statsUsed.Count > 0)
        {
            summary.StatsUsed = statsUsed.Select(s =>
            {
                var stat = new PlanStatistic
                {
                    Name = s.Attribute("Statistics")?.Value ?? "",
                    Table = s.Attribute("Table")?.Value?.Trim('[', ']'),
                    LastUpdate = s.Attribute("LastUpdate")?.Value
                };
                var modCount = s.Attribute("ModificationCount")?.Value;
                if (modCount != null && long.TryParse(modCount, out var mc)) stat.ModCount = mc;
                var sampling = s.Attribute("SamplingPercent")?.Value;
                if (sampling != null) stat.SamplingPct = ParseDouble(sampling);
                return stat;
            }).ToList();
        }

        // ── Wait stats ──────────────────────────────────────────────────────────
        var waitStats = queryPlan.Descendants()
            .Where(e => e.Name.LocalName == "WaitStats")
            .SelectMany(ws => ws.Elements().Where(e => e.Name.LocalName == "Wait"))
            .ToList();
        if (waitStats.Count > 0)
        {
            summary.WaitStats = waitStats.Select(w => new PlanWaitStat
            {
                WaitType = w.Attribute("WaitType")?.Value ?? "",
                WaitMs = ParseDouble(w.Attribute("WaitTimeMs")?.Value),
                WaitCount = long.TryParse(w.Attribute("WaitCount")?.Value, out var wc) ? wc : 0
            }).ToList();
        }

        // ── Trace flags ─────────────────────────────────────────────────────────
        var traceFlags = queryPlan.Descendants()
            .Where(e => e.Name.LocalName == "TraceFlag")
            .Select(tf =>
            {
                var val = tf.Attribute("Value")?.Value;
                var scope = tf.Attribute("Scope")?.Value;
                return scope != null ? $"TF {val} ({scope})" : $"TF {val}";
            })
            .Distinct()
            .ToList();
        if (traceFlags.Count > 0) summary.TraceFlags = traceFlags;

        // ── SET options ─────────────────────────────────────────────────────────
        var setOptsEl = stmt.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "StatementSetOptions");
        if (setOptsEl != null)
        {
            var opts = new Dictionary<string, bool>();
            foreach (var attr in setOptsEl.Attributes())
            {
                opts[attr.Name.LocalName] = attr.Value is "true" or "1";
            }
            if (opts.Count > 0) summary.SetOptions = opts;
        }

        // ── Statement-level warnings ────────────────────────────────────────────
        var warnings = new List<string>();

        // GoodEnoughPlanFound is the optimizer's NORMAL end state — only warn on
        // genuine aborts (TimeOut, MemoryLimitExceeded).
        if (summary.EarlyAbortReason != null
            && !summary.EarlyAbortReason.Equals("GoodEnoughPlanFound", StringComparison.OrdinalIgnoreCase))
            warnings.Add($"Optimization aborted: {summary.EarlyAbortReason}");

        if (summary.NonParallelReason != null)
            warnings.Add($"Serial plan: {summary.NonParallelReason}");

        if (summary.Parameters != null)
        {
            foreach (var p in summary.Parameters)
            {
                if (p.CompiledValue != null && p.RuntimeValue != null
                    && p.CompiledValue != p.RuntimeValue)
                {
                    warnings.Add($"Parameter sniffing: {p.Name} compiled={p.CompiledValue}, runtime={p.RuntimeValue}");
                }
            }
        }

        if (summary.StatsUsed != null)
        {
            foreach (var s in summary.StatsUsed)
            {
                if (s.ModCount > 1000)
                    warnings.Add($"Stale stats: {s.Table}.{s.Name} — {s.ModCount:N0} modifications since last update");
            }
        }

        if (summary.SetOptions != null)
        {
            if (summary.SetOptions.TryGetValue("ARITHABORT", out var aa) && !aa)
                warnings.Add("ARITHABORT is OFF — can cause plan cache issues");
            if (summary.SetOptions.TryGetValue("ANSI_NULLS", out var an) && !an)
                warnings.Add("ANSI_NULLS is OFF — may cause unexpected NULL comparison behavior");
        }

        if (warnings.Count > 0) summary.Warnings = warnings;

        return summary;
    }

    private static double ParseDouble(string? s)
    {
        if (s == null) return 0;
        return double.TryParse(s,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var v) ? v : 0;
    }
}
