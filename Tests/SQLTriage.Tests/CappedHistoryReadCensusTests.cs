/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The product's source as SYNTAX TREES, for the censuses of lane antigravity-waves-1-7-land group F-c
    /// (<see cref="CappedHistoryReadCensusTests"/>, and the nested-retry, held-lock and sync-in-async rules of
    /// <see cref="TransientHandleReplaceMoveCensusTests"/>): every product <c>.cs</c> file parsed from disk, and the C#
    /// the Razor generator wrote for every page, read from the embedded PDB through
    /// <see cref="RazorGeneratedSources"/> and parsed by <see cref="RazorGeneratedSources.Parse"/>. No <c>.razor</c>
    /// text is read. Parsed once per test process.
    /// </summary>
    internal static class ProductSyntaxSources
    {
        /// <summary>One parsed source. <c>Path</c> is repo-relative with forward slashes; a Razor page by its
        /// <c>.razor</c> path.</summary>
        internal sealed record Source(string Path, SyntaxTree Tree, bool IsRazor);

        private static readonly object Gate = new();
        private static IReadOnlyList<Source>? _all;

        internal static IReadOnlyList<Source> Read(ITestOutputHelper output)
        {
            var product = typeof(ConfigFileHelper).Assembly;
            // The Razor half is read from the embedded PDB, which a Debug build does not have: fail, never skip.
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                product, output,
                "the Razor-generated documents a syntax census parses (embedded in a Release build only)");

            lock (Gate)
            {
                if (_all != null) return _all;

                var list = new List<Source>();
                var root = RawPassedScan.RepoRoot().FullName;
                foreach (var file in ProductCsFiles(root))
                {
                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    list.Add(new Source(rel, CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: rel), false));
                }
                var disk = list.Count;

                // Generated Razor text is parsed with the symbols the build used: between markup, an #if region the
                // build did not compile is not valid C# (RazorGeneratedSources.PreprocessorSymbols).
                var symbols = RazorGeneratedSources.PreprocessorSymbols(product.Location);
                foreach (var doc in RazorGeneratedSources.Read(product.Location))
                    list.Add(new Source(doc.RazorPath, RazorGeneratedSources.Parse(doc, symbols), true));

                if (disk <= 100)
                    throw new InvalidOperationException($"liveness: only {disk} product .cs files were found under {root}");
                if (list.Count == disk)
                    throw new InvalidOperationException("liveness: no Razor-generated document was read from the product assembly");

                _all = list;
                return list;
            }
        }

        /// <summary>The product's own .cs files: the folders the product compiles from, never Tests, bin or obj.
        /// Data/Services/Analysis is removed from the compile (SQLTriage.csproj, Compile Remove), so it is not read.</summary>
        private static IEnumerable<string> ProductCsFiles(string root)
        {
            var sep = Path.DirectorySeparatorChar;
            var files = new List<string>(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly));
            foreach (var folder in new[] { "Data", "Pages", "Components", "Cli", "Mcp" })
            {
                var dir = Path.Combine(root, folder);
                if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories));
            }

            return files
                .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains($"{sep}Data{sep}Services{sep}Analysis{sep}", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal);
        }

        /// <summary><c>Type.Member</c> of the declaration a node sits in: the innermost type, and the method,
        /// constructor (<c>.ctor</c>), property or field around the node (a lambda or local function counts as the
        /// member it is written in). <c>?</c> where there is none.</summary>
        internal static string MemberOf(SyntaxNode node)
        {
            var type = node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "?";
            return type + "." + MemberNameOf(node);
        }

        private static string MemberNameOf(SyntaxNode node)
        {
            for (SyntaxNode? n = node; n != null; n = n.Parent)
            {
                if (n is MethodDeclarationSyntax m) return m.Identifier.ValueText;
                if (n is ConstructorDeclarationSyntax) return ".ctor";
                if (n is PropertyDeclarationSyntax p) return p.Identifier.ValueText;
                if (n is VariableDeclaratorSyntax v && v.Parent != null && v.Parent.Parent is FieldDeclarationSyntax)
                    return v.Identifier.ValueText;
                if (n is TypeDeclarationSyntax) return "?";
            }
            return "?";
        }

        /// <summary>Source text with every run of white space made one space.</summary>
        internal static string Collapse(string text) => Regex.Replace(text, @"\s+", " ").Trim();

        /// <summary><c>path:line</c> for a failure message. A Razor page's line is the <c>.razor</c> line the
        /// generator recorded in its #line directives, where it recorded one.</summary>
        internal static string Where(Source source, SyntaxNode node)
        {
            var span = node.GetLocation().GetMappedLineSpan();
            return source.Path + ":" + (span.StartLinePosition.Line + 1);
        }
    }

    /// <summary>
    /// INVARIANT (K14, brief ruling R16, lane antigravity-waves-1-7-land; meta defect class
    /// <c>capped-history-read-silent</c>): every read the product CAPS (a T-SQL <c>TOP (n)</c> or a SQLite
    /// <c>LIMIT n</c>, n not 1) says when the cap may have hidden rows (a NOTICE, naming the member that raises it),
    /// or is EXEMPT with the reason the cap cannot mislead (a ranked top-N the page labels as such, the newest N by
    /// design, a bound far above any real row count that is itself reported).
    ///
    /// <para><b>HOW THE SET IS FOUND.</b> From SYNTAX TREES (<see cref="ProductSyntaxSources"/>): every string
    /// literal and interpolated string in product code, with the pieces of one <c>+</c> concatenation read as one
    /// text. A text is a capped read when it holds a cap beside SELECT and FROM (or, for a LIMIT, beside an ORDER BY:
    /// a store passes that tail as its own literal). Each capped read must have a row in
    /// <see cref="Rows"/>, keyed <c>path::Type.Member | cap</c> (never an ordinal); each row must still be found.
    /// No count is pinned.</para>
    ///
    /// <para><b>TRIPWIRE, stated plainly.</b> The literals are enumerated from structure, but the SQL INSIDE a
    /// literal is matched by pattern (characters): this part is a TRIPWIRE, not a guarantee. It cannot see a cap
    /// built from a constant or a variable outside the literal (<c>"TOP (" + n + ")"</c>), a cap written as
    /// <c>OFFSET ... FETCH NEXT n ROWS ONLY</c>, a cap in a shipped <c>Config/*.json</c> query or a <c>.sql</c>
    /// file, or a cap the application applies after the read (a <c>Take(n)</c>). A NOTICE row is checked only as
    /// far as: the member it names is declared, and the file that holds the capped read calls it.</para>
    /// </summary>
    public sealed class CappedHistoryReadCensusTests
    {
        private readonly ITestOutputHelper _out;

        public CappedHistoryReadCensusTests(ITestOutputHelper output) => _out = output;

        internal enum Kind
        {
            /// <summary>The reader says when the cap may hide rows. The row's text starts with the member that
            /// raises the notice, as <c>Type.Member:</c>.</summary>
            Notice,

            /// <summary>The cap cannot mislead; the row says why.</summary>
            Exempt,
        }

        internal sealed record Row(Kind Kind, string Why);

        internal const string DeadlockXelKey =
            "Data/Services/BlockingForensicsService.cs::BlockingForensicsService.DeadlockXelFileSql | TOP (500)";

        internal const string DeadlockRingKey =
            "Data/Services/BlockingForensicsService.cs::BlockingForensicsService.DeadlockRingBufferSql | TOP (500)";

        /// <summary>ONE ROW PER CAPPED READ, keyed <c>path::Type.Member | cap</c>. The deadlock reader is the first
        /// row (K14). A capped read with no row fails the census; so does a row the enumerator no longer finds.</summary>
        internal static readonly IReadOnlyDictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.Ordinal)
        {
            [DeadlockXelKey] = new(Kind.Notice,
                "BlockingForensicsService.CapNoticeFor: the capture says the read reached its cap, and the Deadlocks "
                + "page shows that sentence (DeadlockCapture.CannotSee)"),
            [DeadlockRingKey] = new(Kind.Notice,
                "BlockingForensicsService.CapNoticeFor: joined to the ring buffer's own coverage sentence "
                + "(XeRingCoverage) when the fallback read reaches its cap"),

            // Stage A2 wave 1 (W1R3): the rows the Data owners returned, each read at its site by the registry builder.
            // A capped read with no row here is still owed a notice in product code (it stays red on purpose).
            ["Data/Services/AgentMailChainProbe.cs::AgentMailChainProbe.DeliveryItemsSql | TOP (@top)"] = new(Kind.Exempt,
                "the newest DisplayRowLimit (10) matching mail items, newest first (ORDER BY mailitem_id DESC), kept as RecentItems; the totals come from DeliveryAggregateSql, which counts every matching item (SentCount, FailedCount, MatchedCount), so the cap hides no count"),
            ["Data/Services/AgentMailChainProbe.cs::AgentMailChainProbe.EventLogSql | TOP (@top)"] = new(Kind.Exempt,
                "the newest DisplayRowLimit (10) Database Mail error-log lines, newest first (ORDER BY log_date DESC); the probe takes its last event-log error from the FIRST row, which a cap on a newest-first read cannot hide"),
            ["Data/Services/AlertSubjectResolver.cs::AlertSubjectResolver.PlanConvertSql | TOP (3)"] = new(Kind.Exempt,
                "the implicit_column_conversions alert subject: the three hottest plans of the alert's own sample that carry the seek-plan convert warning, read to name the subject; a sample by definition, not a history list"),
            ["Data/Services/AlertSubjectResolver.cs::AlertSubjectResolver.PlanConvertSql | TOP (50)"] = new(Kind.Exempt,
                "mirrors the alert definition's own sample (the TOP (50) plans by summed worker time in Config/alert-definitions.json), so the resolver looks where the alert looked; a sample by definition, not a history list"),
            ["Data/Services/BlockingForensicsService.cs::BlockingForensicsService.QueryStoreLockWaitsSql | TOP (@top)"] = new(Kind.Exempt,
                "a ranking: the top N Query Store queries of one database by total lock wait (ORDER BY total_lock_wait_ms DESC); the result is the top N by definition"),
            ["Data/Services/BlockingHistoryService.cs::BlockingHistoryService.GetTopOffendersAsync | LIMIT @topN"] = new(Kind.Exempt,
                "a ranking: the top N blockers by total blocked duration (GROUP BY, ORDER BY total_duration DESC); the result is the top N by definition"),
            ["Data/Services/ChangeVerification/ChangeVerificationStore.cs::ChangeVerificationStore.GetDue | LIMIT 200"] = new(Kind.Exempt,
                "a work batch, oldest due first (ORDER BY due_utc, id): a sweep takes at most 200 due captures, and the rest keep state Due and are returned by a later sweep"),
            ["Data/Services/CheckSearchService.cs::CheckSearchService.Search | LIMIT @topK"] = new(Kind.Exempt,
                "a ranked full-text search over the in-memory check index (ORDER BY rank): the best topK matches for a search box, not a history read"),
            ["Data/Services/CodeHotspotsCacheService.cs::CodeHotspotsCacheService.LoadLatestPair | LIMIT 2"] = new(Kind.Exempt,
                "picks the two newest capture times of a server on purpose: a delta is computed between exactly two captures"),
            ["Data/Services/CodeHotspotsCacheService.cs::CodeHotspotsCacheService.ReadCaptureTimes | LIMIT 2"] = new(Kind.Exempt,
                "returns the two newest capture times of a server on purpose (the pair a delta is computed between)"),
            ["Data/Services/CodeHotspotsCacheService.cs::CodeHotspotsCacheService.WriteSnapshot | LIMIT $keep"] = new(Kind.Exempt,
                "a retention DELETE, not a read: it keeps the newest KeepSnapshotsPerServer captures of a server and drops the rest; no row is shown through it"),
            ["Data/Services/CodeHotspotsSql.cs::CodeHotspotsSql.TopHashes | TOP (25)"] = new(Kind.Exempt,
                "a ranking: the top 25 query hashes by elapsed time (ORDER BY x.total_elapsed_ms DESC); the result is the top 25 by definition"),
            ["Data/Services/CodeHotspotsSql.cs::CodeHotspotsSql.TopStatements | TOP (25)"] = new(Kind.Exempt,
                "a ranking: the top 25 statements by the sort the caller chose (ORDER BY CASE @sort); the result is the top 25 by definition"),
            ["Data/Services/GuardedCapture/XeSessionSql.cs::XeSessionSql.ListSql | TOP (200)"] = new(Kind.Exempt,
                "the orphan sweep's list of this app's own event sessions (name prefix SQLTriage_cp4_), not a history a person reads: a sweep drops at most MaxOrphanDropsPerSweep of the expired ones and the next sweep lists again"),
            ["Data/Services/IndexAnalysisService.cs::IndexAnalysisService.DatabaseRankingSql | TOP (@skip_report_cap)"] = new(Kind.Exempt,
                "the cap on the NAMED passed-over databases: the same batch returns PassedOverDatabases and SkipReportCap, and IndexAnalysisScopeNarrative.UnlistedSentence says how many were passed over beyond the cap"),
            ["Data/Services/IndexAnalysisService.cs::IndexAnalysisService.DatabaseRankingSql | TOP (@top_n)"] = new(Kind.Exempt,
                "the sample of databases the run reads: the same batch returns the census (UserDatabases, SampledDatabases, PassedOverDatabases, RankedBelowCutDatabases), and IndexAnalysisScopeNarrative.SkippedHeadline says how many of the user databases were not read"),
            ["Data/Services/IndexAnalysisService.cs::IndexAnalysisService.MissingIndexSql | TOP (50)"] = new(Kind.Exempt,
                "the highest-impact suggestions (ORDER BY ImpactScore DESC): IndexAnalysisScopeNarrative.MissingSentence says the read is capped at the MissingIndexRowCap highest-impact suggestions"),
            ["Data/Services/IndexAnalysisService.cs::IndexAnalysisService.UnusedIndexSql | TOP (50)"] = new(Kind.Exempt,
                "a per-database cap: IndexAnalysisScopeNarrative.TableCoverage says each database contributes at most that many rows and the table is not a ranking across the instance (Pages/IndexAnalysis.razor UnusedCoverage)"),
            ["Data/Services/IndexAnalysisService.cs::IndexAnalysisService.FragIndexSql | TOP (30)"] = new(Kind.Exempt,
                "a per-database cap: IndexAnalysisScopeNarrative.TableCoverage says each database contributes at most that many rows and the table is not a ranking across the instance (Pages/IndexAnalysis.razor FragmentedCoverage)"),
            ["Data/Services/MissingIndexSnapshotReader.cs::MissingIndexSnapshotReader.Sql | TOP (@top)"] = new(Kind.Exempt,
                "the snapshot carries the rows read and the top it sent (RawRowCount, ReadTop): MissingIndexSnapshot.Complete is false when the read reached its top, so a capped read is never treated as the whole list"),
            ["Data/Services/PowerEstimateService.cs::PowerEstimateService.ProbeAsync | TOP (60)"] = new(Kind.Exempt,
                "the newest 60 scheduler-monitor ring records (ORDER BY [timestamp] DESC) are the CPU sampling window of the estimate, chosen on purpose; not a history list"),
            ["Data/Caching/SqliteCacheStore.cs::liveQueriesCacheStore.PruneMetricHistoryAsync | LIMIT @maxRows"] = new(Kind.Exempt,
                "a retention DELETE, not a read: it keeps the newest maxRows rows of the metric history and returns how many it removed"),
            ["Data/Caching/SqliteCacheStore.cs::liveQueriesCacheStore.UpsertTimeSeriesAsync | LIMIT 50000"] = new(Kind.Exempt,
                "a retention trim inside the cache write: it keeps the newest 50,000 cached points per query and instance and deletes older ones; nothing is read back through it"),

            // Stage A2 tail 3 (T3-R9; brief "A2 tail-3 rulings"): the rows tail 2 (W2R2) returned, each keyed by reading
            // the capped text at its site. Where T3-R6 names a caller, that caller shows CappedRows.NoteOf where the
            // list is shown, or carries a one-line exempt reason at the call that names this census. T3-R11 (builder T3F)
            // re-read every caller after the tail merged: each reason below says what its caller does now.
            ["Data/Services/AlertHistoryService.cs::AlertHistoryService.GetActiveAlerts | LIMIT @maxRows"] = new(Kind.Notice,
                CappedRowsNotice + "Pages/Alerts.razor LoadHistory and Pages/AlertsNoc.razor show it; the daily summary carries it in alertsNote (Data/Services/Portal/DailySummaryPublisher.cs); the /alerts API call carries its exempt reason at the call (Data/Services/ApiEndpoints.cs); AlertEvaluationService.ResolveStrandedCumulativeAlertsAsync reads past the cap when its list comes back cut (T3-R11), and its early-stop read carries its reason at the call"),
            ["Data/Services/AlertHistoryService.cs::AlertHistoryService.GetRecentHistory | LIMIT @maxRecords"] = new(Kind.Notice,
                CappedRowsNotice + "Pages/Alerts.razor LoadHistory shows it; T3-R6 caller: Pages/AlertsNoc.razor"),
            ["Data/Services/AlertHistoryService.cs::AlertHistoryService.GetHistoryByAlert | LIMIT @maxRecords"] = new(Kind.Notice,
                CappedRowsNotice + "no product code calls this read at stage A2 tail 3; a caller that shows its list shows CappedRows.NoteOf beside it"),
            ["Data/Services/ScheduledTaskHistoryService.cs::ScheduledTaskHistoryService.GetRecentExecutions | LIMIT @maxRecords"] = new(Kind.Notice,
                CappedRowsNotice + "T3-R6 caller: Pages/ScheduledTasks.razor (the run history list)"),
            ["Data/Services/ScheduledTaskHistoryService.cs::ScheduledTaskHistoryService.GetExecutionsByTask | LIMIT @maxRecords"] = new(Kind.Notice,
                CappedRowsNotice + "T3-R6 caller: Data/Services/HaDrPostureReportService.cs shows ONE run (the newest completed run for the server), not the list, and says so at the call; a cut list that holds no run for the server is answered could-not-read, never \"none\""),
            ["Data/Services/BlockingHistoryService.cs::BlockingHistoryService.ReadEventsInternalAsync | LIMIT @maxRows"] = new(Kind.Notice,
                CappedRowsNotice + "reached through GetEventsAsync and GetEventsWithStatusAsync. Pages/BlockingForensics.razor shows it; Pages/SessionsTimeline.razor says \"Some marks not shown.\" in its own words (reason at the call); QueryContextService carries it as TopQueriesResult.BlockingCapNote and Pages/TopQueries.razor shows it with \"at least N\" counts (T3-R11); PerformanceReportComposer carries it as BlockingSection.CapNote and the report PDF prints it with \"at least N\" (T3-R11, private build); HealthCheckService reads with a cap of 1 and carries its reason at the call"),
            ["Data/Services/BlockingHistoryService.cs::BlockingHistoryService.GetDeadlocksAsync | LIMIT @maxRows"] = new(Kind.Notice,
                CappedRowsNotice + "here the DataTable carries the notice (CappedRows.DataTableNoteKey). Pages/BlockingForensics.razor shows it; QueryContextService carries it as TopQueriesResult.DeadlockCapNote and Pages/TopQueries.razor shows it with \"at least N\" counts (T3-R11); HealthCheckService reads with a cap of 1 and carries its reason at the call"),
            ["Data/Services/ChangeVerification/ChangeVerificationReaders.cs::DefaultTraceAutogrowthReader.Sql | TOP (2000)"] = new(Kind.Notice, ReadCapStateNotice),
            ["Data/Services/ChangeVerification/ChangeVerificationReaders.cs::ChangeVerificationBackupReader.Sql | TOP (2000)"] = new(Kind.Notice, ReadCapStateNotice),
            ["Data/Services/ChangeVerification/ChangeVerificationReaders.cs::DiskHeadroomReader.Sql | TOP (4000)"] = new(Kind.Notice, ReadCapStateNotice),
            ["Data/Services/ChangeVerification/ChangeVerificationReaders.cs::ChangeVerificationDatabaseReader.Sql | TOP (32767)"] = new(Kind.Exempt,
                "the bound is the most databases one instance can hold (32,767; believed, not checked against a source), so the read cannot cut the list of sys.databases"),
            ["Data/Services/ChangeVerification/ChangeVerificationStore.cs::ChangeVerificationStore.NewestOrOpenPlansTail | LIMIT 500"] = new(Kind.Exempt,
                "the runner's read (GetPlans with no server): the newest 500 plans plus every plan that still has a Due or Running capture, so no due capture loses its plan to the cap"),
            ["Data/Services/ChangeVerification/ChangeVerificationStore.cs::ChangeVerificationStore.GetPlans | LIMIT 500"] = new(Kind.Exempt,
                "the Change plan card's list of ONE server (GetPlans with a server), the newest 500 by design; the runner does not read through this text"),
            ["Data/Services/LiveSessionSampler.cs::LiveSessionSampler.CardPlanSql | TOP (20)"] = new(Kind.Exempt,
                "mode 2: the first 20 statements of an idle holder's last batch by statement offset, one card's display bound (F8); T3-R8: when the list holds exactly 20 rows the card says \"first 20 statements shown; the batch may hold more\" (LiveCardText.IdlePlansCapNote)"),
            ["Data/Services/PainNowSampler.cs::PainNowSampler.Batch | TOP (50)"] = new(Kind.Exempt,
                "the failed-job read's TOP is PainNowSampler.JobFailureCap, and PainNowAnalyzer.Jobs words a list that reached it as \"At least 50\", never as the count"),
            // W1R3 follow-through (a census row the tail-3 brief did not name; T3-R2 carries the note to a person).
            ["Data/Caching/SqliteCacheStore.cs::liveQueriesCacheStore.GetTimeSeriesAsync | LIMIT @maxPoints"] = new(Kind.Notice,
                "CappedTimeSeries.TrimToCapNewestFirst: the read asks for one point past MaxChartDataPoints, drops it and returns a CappedTimeSeries whose CapNote is \"showing the newest N points\". T3-R2: the dashboard's \"Chart points\" line shows it for each panel and for the baseline (DynamicDashboard ChartCapNotice); ForecastService carries it as ForecastResult.CapNote, which Pages/CapacityPlanning.razor shows; the portal's days-until-full carries its exempt reason at the call (Data/Services/Portal/CapacityCollector.cs); AlertEvaluationService.GetBaselineAverageAsync does not read through this cap (A3 gate MUT-04): its 7-day baseline average is liveQueriesCacheStore.GetTimeSeriesAverageAsync, a store aggregate with no row cap and the series filter in SQL, so a cut chart read never feeds a verdict (The_alert_engine_never_takes_a_verdict_from_the_capped_chart_read holds it). Known limit (S4): a retained panel's merged list carries no note"),
        };

        /// <summary>The shared start of every CappedRows Notice row. The text before its first colon is the member the
        /// census checks is declared and called by the reader's file.</summary>
        private const string CappedRowsNotice =
            "CappedRows.TrimToCap: the reader asks the store for one row past the cap, drops that row and records the cut on "
            + "what it returns; CappedRows.NoteOf is the sentence a caller shows (\"Showing the newest N rows. Older rows were not read.\"). ";

        private const string ReadCapStateNotice =
            "ChangeVerificationReadCap.StateFor: a read that reaches its RowCap returns the named state \"not measured: the read "
            + "reached its limit of N rows, so it may not hold every row\" instead of the rows, and the capture shows that state";

        internal sealed record CappedRead(string Key, string Where, string Cap, string Sql);

        private static readonly Regex TopCap = new(
            @"\bTOP\s*\(\s*(\d+|@\w+)\s*\)|\bTOP\s+(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex LimitCap = new(
            @"\bLIMIT\s+(@\w+|\$\w+|\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex SelectWord = new(@"\bSELECT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex FromWord = new(@"\bFROM\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex OrderByWord = new(@"\bORDER\s+BY\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The caps a SQL text holds, as <c>TOP (n)</c> or <c>LIMIT n</c>. A cap of 1 picks one row and is
        /// not a cap on a set, so it is not returned.</summary>
        internal static List<string> CapsIn(string sql)
        {
            var caps = new List<string>();
            var isSelect = SelectWord.IsMatch(sql) && FromWord.IsMatch(sql);
            if (isSelect)
            {
                foreach (Match m in TopCap.Matches(sql))
                {
                    var n = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (n != "1") caps.Add("TOP (" + n + ")");
                }
            }

            // A store builds its SELECT once and passes the tail ("WHERE ... ORDER BY x DESC LIMIT @n") as its own
            // literal, so a LIMIT counts beside an ORDER BY too.
            if (isSelect || OrderByWord.IsMatch(sql))
            {
                foreach (Match m in LimitCap.Matches(sql))
                {
                    var n = m.Groups[1].Value;
                    if (n != "1") caps.Add("LIMIT " + n);
                }
            }
            return caps;
        }

        private static bool IsStringPiece(SyntaxNode n) =>
            n is InterpolatedStringExpressionSyntax
            || (n is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression));

        /// <summary>The text of a string expression: its literal pieces in order, each interpolation hole and each
        /// non-literal operand as <c>{}</c>.</summary>
        private static string TextOf(SyntaxNode expression)
        {
            var sb = new StringBuilder();
            foreach (var n in expression.DescendantNodesAndSelf(d => d is not InterpolationSyntax))
            {
                if (n is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                    sb.Append(literal.Token.ValueText);
                else if (n is InterpolatedStringTextSyntax text)
                    sb.Append(text.TextToken.ValueText);
                else if (n is InterpolationSyntax)
                    sb.Append("{}");
                else if (n is IdentifierNameSyntax && n.Parent is BinaryExpressionSyntax)
                    sb.Append("{}");
            }
            return sb.ToString();
        }

        /// <summary>Every capped read in the given trees.</summary>
        internal static List<CappedRead> Find(IEnumerable<ProductSyntaxSources.Source> sources)
        {
            var found = new List<CappedRead>();
            foreach (var s in sources)
            {
                var seen = new HashSet<SyntaxNode>();
                foreach (var node in s.Tree.GetRoot().DescendantNodes())
                {
                    if (!IsStringPiece(node)) continue;

                    // The pieces of one "a" + "b" + $"c" concatenation are one text.
                    var top = node;
                    while (top.Parent is BinaryExpressionSyntax parent && parent.IsKind(SyntaxKind.AddExpression))
                        top = parent;
                    if (!seen.Add(top)) continue;

                    var sql = TextOf(top);
                    foreach (var cap in CapsIn(sql))
                        found.Add(new CappedRead(
                            s.Path + "::" + ProductSyntaxSources.MemberOf(top) + " | " + cap,
                            ProductSyntaxSources.Where(s, top), cap, sql));
                }
            }
            return found;
        }

        [Fact]
        public void Every_capped_read_says_when_the_cap_may_hide_rows_or_is_exempt_with_a_reason()
        {
            var sources = ProductSyntaxSources.Read(_out);
            var found = Find(sources);
            var byKey = found.GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var razorPaths = sources.Where(s => s.IsRazor).Select(s => s.Path).ToHashSet(StringComparer.Ordinal);

            foreach (var kv in byKey.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                _out.WriteLine($"CAPPED READ {kv.Key}  at {string.Join(", ", kv.Value.Select(v => v.Where))}  "
                    + (Rows.TryGetValue(kv.Key, out var row) ? row.Kind + ": " + row.Why : "UNREGISTERED"));

            var problems = new List<string>();

            // 1. Every capped read has a row.
            problems.AddRange(byKey.Where(kv => !Rows.ContainsKey(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"UNREGISTERED CAPPED READ {kv.Key} at {string.Join(", ", kv.Value.Select(v => v.Where))}. Add a row to "
                            + "CappedHistoryReadCensusTests.Rows: Notice (start the text with the Type.Member that tells the "
                            + "user the cap may have hidden rows), or Exempt with the reason the cap cannot mislead."));

            // 2. Every row is still found. A Razor page the community build removes has no generated document in
            //    that assembly: its row is excused ONLY on the community leg and only when THE ONE RULE
            //    (CommunityCompiledOut) proves the page removed (round A3-6, ruling A36C-3).
            foreach (var key in Rows.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (byKey.ContainsKey(key)) continue;
                var path = key.Substring(0, key.IndexOf("::", StringComparison.Ordinal));
                if (!razorPaths.Contains(path) && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(path, _out))
                {
                    _out.WriteLine($"row {key}: the page is not in this build profile; checked on the full profile");
                    continue;
                }
                problems.Add($"STALE ROW {key}: the enumerator no longer finds this capped read (renamed, moved, or the cap changed). "
                           + "Remove the row or re-key it after reading the new text.");
            }

            // 3. A row says something; a Notice row names a declared member that the capped read's own file calls.
            var declared = sources.SelectMany(s => s.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                    .Select(m => ProductSyntaxSources.MemberOf(m)))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var kv in Rows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (kv.Value.Why.Trim().Length < 20)
                    problems.Add($"ROW {kv.Key}: say why (a notice names its member; an exemption says why the cap cannot mislead)");
                if (kv.Value.Kind != Kind.Notice) continue;

                var colon = kv.Value.Why.IndexOf(':');
                var member = colon > 0 ? kv.Value.Why.Substring(0, colon).Trim() : "";
                if (member.Length == 0 || !declared.Contains(member))
                {
                    problems.Add($"NOTICE ROW {kv.Key}: its text must start with a declared Type.Member and a colon; '{member}' is not declared");
                    continue;
                }
                var path = kv.Key.Substring(0, kv.Key.IndexOf("::", StringComparison.Ordinal));
                var simple = member.Substring(member.LastIndexOf('.') + 1);
                var file = sources.FirstOrDefault(s => s.Path == path);
                var called = file != null && file.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Any(i => SimpleNameOf(i.Expression) == simple);
                if (!called)
                    problems.Add($"NOTICE ROW {kv.Key}: {path} no longer calls {simple}, so nothing raises the notice the row claims");
            }

            Assert.True(problems.Count == 0, "Capped read census (K14, capped-history-read-silent):\n" + string.Join("\n", problems));
        }

        /// <summary>
        /// INVARIANT (A3 gate MUT-04): an alert baseline is never computed from a cut read. Read from the SYNTAX TREE
        /// of Data/Services/AlertEvaluationService.cs: the alert engine holds no call of the capped chart read
        /// (<c>GetTimeSeriesAsync</c>), and its baseline average calls the store aggregate
        /// (<c>GetTimeSeriesAverageAsync</c>), which has no row cap. It reads call NAMES and does not bind symbols:
        /// a capped read reached through another service's method is not seen. The behaviour is held by
        /// A2Tail3SiteTests (MUT04 facts).
        /// </summary>
        [Fact]
        public void The_alert_engine_never_takes_a_verdict_from_the_capped_chart_read()
        {
            const string path = "Data/Services/AlertEvaluationService.cs";
            var engine = ProductSyntaxSources.Read(_out).FirstOrDefault(s => s.Path == path);
            Assert.True(engine != null, "liveness: " + path + " was not read");

            var calls = engine!.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(i => (Name: SimpleNameOf(i.Expression), Node: i)).ToList();
            Assert.True(calls.Count > 100, $"liveness: only {calls.Count} calls were read from {path}");

            var capped = calls.Where(c => c.Name == "GetTimeSeriesAsync")
                .Select(c => ProductSyntaxSources.Where(engine, c.Node) + " in " + ProductSyntaxSources.MemberOf(c.Node)).ToList();
            Assert.True(capped.Count == 0,
                "MUT-04: the alert engine reads through the chart cap (liveQueriesCacheStore.GetTimeSeriesAsync returns only the "
                + "newest chart-cap points of all series), so a cut read changes what fires and nothing says so:\n" + string.Join("\n", capped));

            Assert.Contains(calls, c => c.Name == "GetTimeSeriesAverageAsync"
                && ProductSyntaxSources.MemberOf(c.Node) == "AlertEvaluationService.GetBaselineAverageAsync");
        }

        private static string SimpleNameOf(ExpressionSyntax expression) => expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => "",
        };

        /// <summary>
        /// Liveness, and the deadlock reader's own pin (this replaces the one-file regex count that
        /// DeadlockReadCapCensusTests held, W2-03): the enumerator finds both deadlock reads BY STRUCTURE, and the
        /// cap each SQL text carries is <see cref="BlockingForensicsService.DeadlockReadCap"/>, the number the
        /// notice compares the row count with.
        /// </summary>
        [Fact]
        public void Liveness_the_two_deadlock_reads_are_found_and_their_cap_is_DeadlockReadCap()
        {
            var found = Find(ProductSyntaxSources.Read(_out));
            var expected = "TOP (" + BlockingForensicsService.DeadlockReadCap.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";

            var forensics = found.Where(f => f.Key.StartsWith(
                "Data/Services/BlockingForensicsService.cs::BlockingForensicsService.Deadlock", StringComparison.Ordinal)).ToList();
            Assert.Contains(forensics, f => f.Key.Contains(".DeadlockXelFileSql | ", StringComparison.Ordinal));
            Assert.Contains(forensics, f => f.Key.Contains(".DeadlockRingBufferSql | ", StringComparison.Ordinal));
            Assert.All(forensics, f => Assert.Equal(expected, f.Cap));

            // A SQLite LIMIT read in a history store is found too (the other cap form).
            Assert.Contains(found, f => f.Cap.StartsWith("LIMIT ", StringComparison.Ordinal)
                                     && f.Key.StartsWith("Data/Services/AlertHistoryService.cs::", StringComparison.Ordinal));
        }

        /// <summary>
        /// The WIRING of the first row (W2-03). The behaviour tests in DeadlockReadCapCensusTests call the notice
        /// rule themselves, so deleting the rule's call from the capture would leave them green. This reads the
        /// capture's own body from the IL (STRUCTURE: decoded call instructions through <see cref="U3IlGraph"/>):
        /// <c>CaptureDeadlocksAsync</c> calls <c>CapNoticeFor</c> on the .xel path AND on the ring-buffer fallback,
        /// and builds its <c>DeadlockCapture</c> on both.
        /// </summary>
        [Fact]
        public void The_deadlock_capture_calls_the_cap_rule_on_the_xel_path_and_on_the_ring_fallback()
        {
            var product = typeof(BlockingForensicsService).Assembly;
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                product, _out, "the two CapNoticeFor call instructions in CaptureDeadlocksAsync's compiled body");

            var capture = typeof(BlockingForensicsService).GetMethod(
                "CaptureDeadlocksAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.True(capture != null, "BlockingForensicsService.CaptureDeadlocksAsync is not declared");

            var calls = U3IlGraph.For(product).BodyCalls(capture!).ToList();
            var ruleCalls = calls.Count(c => c.Callee.DeclaringType == typeof(BlockingForensicsService) && c.Callee.Name == "CapNoticeFor");
            var captures = calls.Count(c => c.Callee is System.Reflection.ConstructorInfo && c.Callee.DeclaringType == typeof(DeadlockCapture));

            Assert.True(ruleCalls >= 2,
                $"CaptureDeadlocksAsync calls CapNoticeFor {ruleCalls} time(s); both the .xel read and the ring-buffer fallback must");
            Assert.True(captures >= 2,
                $"CaptureDeadlocksAsync builds a DeadlockCapture {captures} time(s); both paths must return one carrying the notice");
        }

        /// <summary>The enumerator on a fixture: a concatenated text is one read, a cap of 1 is not a cap, prose that
        /// holds no SELECT is not a read, and the key is file, member and cap.</summary>
        [Fact]
        public void The_enumerator_reads_a_concatenation_as_one_text_and_keys_by_member_and_cap()
        {
            const string code = @"
class Fixture
{
    private const string History = ""SELECT TOP (250) a "" + ""FROM msdb.dbo.backupset ORDER BY a DESC"";
    private const string One = ""SELECT TOP (1) a FROM t"";
    private const string Prose = ""the TOP (500) cap was reached"";
    string Page(int n) => $""SELECT a FROM t ORDER BY a DESC LIMIT @max"";
    string Old() => ""SELECT TOP 30 a FROM t"";
}";
            var source = new ProductSyntaxSources.Source("Fixture.cs", CSharpSyntaxTree.ParseText(code, path: "Fixture.cs"), false);
            var keys = Find(new[] { source }).Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();

            Assert.Equal(new[]
            {
                "Fixture.cs::Fixture.History | TOP (250)",
                "Fixture.cs::Fixture.Old | TOP (30)",
                "Fixture.cs::Fixture.Page | LIMIT @max",
            }, keys);
        }
    }
}
