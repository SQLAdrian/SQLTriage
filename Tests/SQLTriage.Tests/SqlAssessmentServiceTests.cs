/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Unit tests for the <see cref="SqlAssessmentService"/> bundle-accessor integration.
/// Full assessment runs require a live SQL Server — those are integration-test scope.
/// These tests exercise the bundle-driven initialisation path only, PLUS (below) the
/// auto-save-CSV gate in isolation — the one piece of the CLI --report path's fix that does
/// not itself need a live server.
/// </summary>
public class SqlAssessmentServiceTests
{
    // ── Bundle-locked / empty-bundle tests ───────────────────────────────────

    [Fact]
    public void Returns_Empty_When_Bundle_Locked()
    {
        // When ruleset.json is absent from the bundle the service falls back to
        // the built-in comprehensive checks — it must never throw.
        var bundle = new FakeBundleAccessor().SetLocked();
        // SqlAssessmentService requires ServerConnectionManager which requires DI.
        // We can only smoke-test construction here; full run tests need SQL Server.
        // Construction must succeed without throwing.
        var exception = Record.Exception(() =>
            new SqlAssessmentService(
                NullLogger<SqlAssessmentService>.Instance,
                connectionManager: null!,   // not used in construction
                bundle: bundle));
        Assert.Null(exception);
    }

    [Fact]
    public void Construction_WithBundleContainingRuleset_DoesNotThrow()
    {
        // A minimal, empty ruleset JSON — no rules, no probes. Must not throw.
        const string minimalRuleset = """{ "rules": [], "probes": {} }""";
        var bundle = new FakeBundleAccessor()
            .PutFile("Config/ruleset.json", minimalRuleset);
        var exception = Record.Exception(() =>
            new SqlAssessmentService(
                NullLogger<SqlAssessmentService>.Instance,
                connectionManager: null!,
                bundle: bundle));
        Assert.Null(exception);
    }

    [Fact]
    public void Construction_WithMalformedRulesetJson_DoesNotThrow()
    {
        // Malformed JSON in the bundle must trigger the error-log path, not a crash.
        var bundle = new FakeBundleAccessor()
            .PutFile("Config/ruleset.json", "{ not valid json }}}");
        var exception = Record.Exception(() =>
            new SqlAssessmentService(
                NullLogger<SqlAssessmentService>.Instance,
                connectionManager: null!,
                bundle: bundle));
        Assert.Null(exception);
    }

    [Fact]
    public void BundleStateChanged_DoesNotThrow()
    {
        var bundle = new FakeBundleAccessor()
            .PutFile("Config/ruleset.json", """{ "rules": [], "probes": {} }""");
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: bundle);

        // Raise state-changed; the service must invalidate its cache without throwing.
        var exception = Record.Exception(() => bundle.RaiseStateChanged());
        Assert.Null(exception);
    }

    // ── CLI --report audit-evidence, item 2: the unrequested VA CSV ─────────────────────────
    //
    // RunServerAssessmentAsync itself needs a live SQL Server to reach the point where it plants
    // its per-server CSV (the assessment engine runs first), so the CLI opt-out cannot be proven
    // end-to-end here — that is what the verify round's live .\new2022 run is for (does the file
    // land under --out or beside the exe, on an actual --report audit-evidence invocation).
    // What IS provable without a live server is the gate itself:
    // MaybeSaveCsvToOutputFolderAsync(autoSaveCsv) is the exact branch RunServerAssessmentAsync
    // calls, and CliAuditHost passes autoSaveCsv: false there — these two tests drive that real
    // method with both values and check the real filesystem location
    // (Pages/VulnerabilityAssessment.razor.cs's Import modal and VA File Browser glob the same
    // path/pattern), rather than reading the branch off the source.

    [Fact]
    public async Task MaybeSaveCsvToOutputFolderAsync_AutoSaveCsvFalse_PlantsNoFile()
    {
        var bundle = new FakeBundleAccessor()
            .PutFile("Config/ruleset.json", """{ "rules": [], "probes": {} }""");
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: bundle);

        // Alphanumeric-only so SqlAssessmentService's own SanitizeFileName (strip invalid
        // chars, collapse whitespace/underscore runs) cannot alter it — the glob below has to
        // match exactly what the writer would have produced.
        var serverName = "TESTSRV" + Guid.NewGuid().ToString("N");
        var outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output");
        var pattern = $"VulnerabilityAssessment_{serverName}_*.csv";

        await svc.MaybeSaveCsvToOutputFolderAsync(new AssessmentSummary(), serverName, autoSaveCsv: false);

        var matches = Directory.Exists(outputDir) ? Directory.GetFiles(outputDir, pattern) : Array.Empty<string>();
        Assert.Empty(matches);
    }

    // ── lane9-05 (2026-08-28): "never attest nothing", enforced where every caller passes ───────
    //
    // The Vulnerability Assessment page refuses to auto-export a run that measured nothing. The
    // multi-server runner then called the writer unconditionally anyway, so a four-target run in
    // which EVERY target failed still produced
    // output\VulnerabilityAssessment_MultiServer_4_<stamp>.csv - 202 bytes, one header row, no data
    // - for a run that contacted nothing successfully. That file lands in the directory the page's
    // own Import modal and File Browser glob, so it is offerable to a client as an assessment of
    // the servers its filename names. The refusal is now in the writer, which is the one place
    // every path goes through.

    [Fact]
    public async Task SaveCsv_PlantsNothingForARunThatProducedNoResults()
    {
        var bundle = new FakeBundleAccessor()
            .PutFile("Config/ruleset.json", """{ "rules": [], "probes": {} }""");
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: bundle);

        // The label the multi-server runner composes for the proved case: four targets, all failed.
        var serverName = "MultiServer4TESTSRV" + Guid.NewGuid().ToString("N");
        var outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output");
        var pattern = $"VulnerabilityAssessment_{serverName}_*.csv";

        await svc.MaybeSaveCsvToOutputFolderAsync(new AssessmentSummary(), serverName, autoSaveCsv: true);

        var matches = Directory.Exists(outputDir) ? Directory.GetFiles(outputDir, pattern) : Array.Empty<string>();
        Assert.Empty(matches);
    }

    [Fact]
    public async Task MaybeSaveCsvToOutputFolderAsync_AutoSaveCsvTrue_PlantsTheFileTheDesktopPageGlobsFor()
    {
        var bundle = new FakeBundleAccessor()
            .PutFile("Config/ruleset.json", """{ "rules": [], "probes": {} }""");
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: bundle);

        var serverName = "TESTSRV" + Guid.NewGuid().ToString("N");
        var outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output");
        var pattern = $"VulnerabilityAssessment_{serverName}_*.csv";

        // One real result row. This test used to pass an EMPTY summary, which is now refused
        // (lane9-05, 2026-08-28: "never attest nothing" - a header-only CSV in this folder is
        // globbed by the page's Import modal and offerable as an assessment). What the test is
        // FOR is unchanged: it measures the directory and filename shape those globs expect, so
        // it just needs a summary that has something to export.
        var summary = new AssessmentSummary
        {
            Results = { new AssessmentResult { CheckId = "ZZ-PLANT-1", DisplayName = "plant" } },
        };
        await svc.MaybeSaveCsvToOutputFolderAsync(summary, serverName, autoSaveCsv: true);

        try
        {
            // Exactly the directory + filename shape OpenImportModal (:689-691) and
            // ScanVaOutputFolder (:1320) in Pages/VulnerabilityAssessment.razor.cs glob for —
            // proof that autoSaveCsv: true (the default, i.e. every caller except the CLI
            // --report path) leaves the desktop's own behaviour exactly as it was.
            var matches = Directory.Exists(outputDir) ? Directory.GetFiles(outputDir, pattern) : Array.Empty<string>();
            Assert.Single(matches);
        }
        finally
        {
            // Best-effort cleanup — MaybeSaveCsvToOutputFolderAsync writes to a real,
            // unparameterized location (AppDomain.CurrentDomain.BaseDirectory\output) by design
            // (that IS the behaviour under test), so there is no fixture directory to redirect
            // it to without changing what this proves.
            if (Directory.Exists(outputDir))
                foreach (var f in Directory.GetFiles(outputDir, pattern))
                {
                    try { File.Delete(f); } catch { /* best-effort */ }
                }
        }
    }

    // -- Missing-index remediation builder and commented script export (lane sqlassessment-missing-index-ddl) --

    [Fact]
    public void BuildMissingIndexRemediation_FormatsEscapedThreePartTargetAndPlainAdvice_WithoutDboOrCommentLines()
    {
        var target = new IndexTarget("Sales]Db", "Sales.Reporting", "Order]Lines");
        var keys = new[] { "Tenant,Id", "Order Date" };
        var includes = new[] { "Amount]USD" };

        var expected = IndexDdl.FormatCreateIndex(target, keys, includes);
        Assert.True(expected.Ok, expected.RefusalText);

        var actual = SqlAssessmentService.BuildMissingIndexRemediation(target, keys, includes);
        var repeat = SqlAssessmentService.BuildMissingIndexRemediation(target, keys, includes);

        Assert.Equal($"{expected.Script!.Statement}\n\n{expected.Script.AdviceText}", actual);
        Assert.Equal(actual, repeat);
        Assert.Contains("[Sales]]Db].[Sales.Reporting].[Order]]Lines]", actual, StringComparison.Ordinal);
        Assert.Contains("([Tenant,Id], [Order Date])", actual, StringComparison.Ordinal);
        Assert.Contains("INCLUDE ([Amount]]USD])", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("[dbo]", actual, StringComparison.OrdinalIgnoreCase);

        foreach (var line in actual.Replace("\r\n", "\n").Split('\n'))
        {
            Assert.False(line.TrimStart().StartsWith("--", StringComparison.Ordinal), $"Unexpected T-SQL comment prefix in cell remediation text: {line}");
        }
    }

    [Fact]
    public void BuildMissingIndexRemediation_WhenRefused_ReturnsScriptNotOfferedWithoutCreate()
    {
        var missingSchemaTarget = new IndexTarget("SalesDb", null, "Orders");
        var missingSchemaKeys = new[] { "CustomerId" };
        var expectedMissingSchema = IndexDdl.FormatCreateIndex(missingSchemaTarget, missingSchemaKeys);
        Assert.False(expectedMissingSchema.Ok);
        var missingSchema = SqlAssessmentService.BuildMissingIndexRemediation(missingSchemaTarget, missingSchemaKeys);
        Assert.Equal("Script not offered: " + expectedMissingSchema.RefusalText, missingSchema);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", missingSchema, StringComparison.OrdinalIgnoreCase);

        var emptyKeysTarget = new IndexTarget("SalesDb", "dbo", "Orders");
        var expectedEmptyKeys = IndexDdl.FormatCreateIndex(emptyKeysTarget, Array.Empty<string>());
        Assert.False(expectedEmptyKeys.Ok);
        var emptyKeys = SqlAssessmentService.BuildMissingIndexRemediation(emptyKeysTarget, Array.Empty<string>());
        Assert.Equal("Script not offered: " + expectedEmptyKeys.RefusalText, emptyKeys);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", emptyKeys, StringComparison.OrdinalIgnoreCase);

        var overlongTarget = new IndexTarget("SalesDb", "dbo", new string('T', 129));
        var overlongKeys = new[] { "CustomerId" };
        var expectedOverlong = IndexDdl.FormatCreateIndex(overlongTarget, overlongKeys);
        Assert.False(expectedOverlong.Ok);
        var overlongIdentifier = SqlAssessmentService.BuildMissingIndexRemediation(overlongTarget, overlongKeys);
        Assert.Equal("Script not offered: " + expectedOverlong.RefusalText, overlongIdentifier);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", overlongIdentifier, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppendCommentedAction_CommentsEveryContinuationAndBlankLine()
    {
        var sb = new StringBuilder();
        SqlAssessmentService.AppendCommentedAction(sb, "Line one\r\n\r\nLine three");

        var lines = sb.ToString().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        Assert.Equal(new[] { "-- Action : Line one", "-- ", "--          Line three" }, lines);
        Assert.All(lines, l => Assert.StartsWith("--", l, StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRemediationScript_LineBreaksInServerText_StayCommentedInEveryField()
    {
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());

        foreach (var lineBreak in new[] { "\n", "\r\n", "\r", "\v", "\f", "\u0085", "\u2028", "\u2029" })
        {
            string Live(string tag) => $"{tag}{lineBreak}DROP TABLE dbo.{tag};";

            var rows = new List<AssessmentResult>
            {
                new()
                {
                    CheckId = Live("HighCheckId"),
                    DisplayId = "VA1234",
                    DisplayName = Live("HighName"),
                    TargetName = Live("HighTarget"),
                    TargetType = Live("HighType"),
                    Message = Live("HighMessage"),
                    Description = Live("HighDetail"),
                    Remediation = Live("HighAction"),
                    HelpLink = Live("HighRef"),
                    Severity = "Error",
                    RawSeverity = "High",
                    Status = "Failed",
                },
                new()
                {
                    CheckId = "MissingIndex",
                    DisplayId = "MissingIndex",
                    DisplayName = Live("IndexName"),
                    TargetName = Live("IndexTarget"),
                    TargetType = Live("IndexType"),
                    Message = Live("IndexMessage"),
                    Description = Live("IndexDetail"),
                    Remediation = Live("IndexAction"),
                    HelpLink = Live("IndexRef"),
                    Severity = AssessmentResultClassifier.MapNoteSeverity("High"),
                    RawSeverity = "High",
                    Status = "Failed",
                },
            };

            var script = svc.GenerateRemediationScript(AssessmentSummary.FromResults(rows));
            var lines = System.Text.RegularExpressions.Regex.Split(script, "\r\n|[\r\n\v\f\u0085\u2028\u2029]");

            Assert.All(lines, line => Assert.True(
                line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal),
                $"A live T-SQL line in the exported script: {line}"));

            foreach (var tag in new[]
            {
                "HighCheckId", "HighName", "HighTarget", "HighType", "HighMessage", "HighDetail", "HighAction", "HighRef",
                "IndexName", "IndexTarget", "IndexType", "IndexMessage", "IndexDetail", "IndexAction", "IndexRef",
            })
            {
                Assert.Contains(lines, line => line.Contains($"DROP TABLE dbo.{tag};", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void GenerateRemediationScript_CommentsEveryLine_WritesGuardrailHeaderOnce_AndParsesCleanly()
    {
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());

        var targetHigh = new IndexTarget("Sales]Db", "Sales.Reporting", "Order]Lines");
        var keysHigh = new[] { "Tenant,Id", "Order Date" };
        var includesHigh = new[] { "Amount]USD" };
        var builtHigh = IndexDdl.FormatCreateIndex(targetHigh, keysHigh, includesHigh);
        Assert.True(builtHigh.Ok);

        var targetMed = new IndexTarget("BillingDb", "acct", "Invoices");
        var keysMed = new[] { "AccountId", "IssuedAt" };
        var builtMed = IndexDdl.FormatCreateIndex(targetMed, keysMed);
        Assert.True(builtMed.Ok);

        var targetLow = new IndexTarget("WarehouseDb", "inv", "StockLevels");
        var keysLow = new[] { "SkuId" };
        var builtLow = IndexDdl.FormatCreateIndex(targetLow, keysLow);
        Assert.True(builtLow.Ok);

        var rows = new List<AssessmentResult>
        {
            new()
            {
                CheckId = "VA1234",
                DisplayId = "VA1234",
                DisplayName = "Multi-line prose check",
                TargetName = "Server[@Name='SRV']",
                TargetType = "Server",
                Message = "High severity finding",
                Description = "Detailed prose",
                Remediation = "Line one\r\n\r\nLine three",
                Severity = "Error",
                RawSeverity = "High",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on Sales]Db.Order]Lines",
                TargetName = "Database[@Name='Sales]Db']/Table[@Name='Order]Lines']",
                TargetType = "Table",
                Message = "Missing index on Sales]Db.Order]Lines (Impact: 91.2500%, Usage: 420)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(targetHigh, keysHigh, includesHigh),
                Severity = AssessmentResultClassifier.MapNoteSeverity("High"),
                RawSeverity = "High",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on BillingDb.Invoices",
                TargetName = "Database[@Name='BillingDb']/Table[@Name='Invoices']",
                TargetType = "Table",
                Message = "Missing index on BillingDb.Invoices (Impact: 55.0000%, Usage: 120)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(targetMed, keysMed),
                Severity = AssessmentResultClassifier.MapNoteSeverity("Medium"),
                RawSeverity = "Medium",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on WarehouseDb.StockLevels",
                TargetName = "Database[@Name='WarehouseDb']/Table[@Name='StockLevels']",
                TargetType = "Table",
                Message = "Missing index on WarehouseDb.StockLevels (Impact: 25.0000%, Usage: 15)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(targetLow, keysLow),
                Severity = AssessmentResultClassifier.MapNoteSeverity("Low"),
                RawSeverity = "Low",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayId = "MissingIndex",
                DisplayName = "Missing Index on Sales]Db.HiddenTable",
                TargetName = "Database[@Name='Sales]Db']/Table[@Name='HiddenTable']",
                TargetType = "Table",
                Message = "Missing index on Sales]Db.HiddenTable (Impact: 19.0000%, Usage: 9)",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(
                    new IndexTarget("Sales]Db", null, "HiddenTable"),
                    new[] { "HiddenId" }),
                Severity = AssessmentResultClassifier.MapNoteSeverity("Low"),
                RawSeverity = "Low",
                Status = "Failed",
            },
        };

        var summary = AssessmentSummary.FromResults(rows);
        var script = svc.GenerateRemediationScript(summary);
        var normalized = script.Replace("\r\n", "\n");

        var nonEmptyLines = normalized.Split('\n').Where(l => l.Length > 0).ToList();
        Assert.NotEmpty(nonEmptyLines);
        Assert.All(nonEmptyLines, line => Assert.StartsWith("--", line, StringComparison.Ordinal));

        Assert.Contains("-- Action : Line one\n-- \n--          Line three\n", normalized, StringComparison.Ordinal);

        var expectedHeader = IndexDdlGuardrails.FormatHeader(IndexDdlOperation.Create, "each table below").Replace("\r\n", "\n");
        var headerOccurrences = normalized.Split(new[] { expectedHeader }, StringSplitOptions.None).Length - 1;
        Assert.Equal(1, headerOccurrences);

        var missingSectionPos = normalized.IndexOf("-- MISSING INDEX SUGGESTIONS", StringComparison.Ordinal);
        Assert.True(missingSectionPos > 0);
        Assert.True(normalized.IndexOf(builtHigh.Script!.Statement, StringComparison.Ordinal) > missingSectionPos);
        Assert.True(normalized.IndexOf(builtMed.Script!.Statement, StringComparison.Ordinal) > missingSectionPos);
        Assert.True(normalized.IndexOf(builtLow.Script!.Statement, StringComparison.Ordinal) > missingSectionPos);
        Assert.True(normalized.IndexOf("Script not offered: ", StringComparison.Ordinal) > missingSectionPos);
        Assert.DoesNotContain("HiddenTable] (", normalized, StringComparison.Ordinal);

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(script);
        parser.Parse(reader, out var parseErrors);
        Assert.Empty(parseErrors);
    }

    private const string EveryStatementCommentedLine =
        "-- Every statement below is commented out. Nothing here runs until you choose to uncomment it.";

    [Fact]
    public void GenerateRemediationScript_SaysEveryStatementIsCommentedOut_OnceInTheMissingIndexSectionOnly()
    {
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());

        AssessmentResult Row(string checkId) => new()
        {
            CheckId = checkId,
            DisplayId = checkId,
            DisplayName = "Row",
            TargetName = "Target",
            TargetType = "Table",
            Message = "Message",
            Severity = AssessmentResultClassifier.MapNoteSeverity("High"),
            RawSeverity = "High",
            Status = "Failed",
        };

        var withIndexes = svc.GenerateRemediationScript(AssessmentSummary.FromResults(
            new List<AssessmentResult> { Row("MissingIndex"), Row("MissingIndex"), Row("VA1234") }));
        Assert.Equal(2, withIndexes.Split(new[] { EveryStatementCommentedLine }, StringSplitOptions.None).Length);
        Assert.True(withIndexes.IndexOf(EveryStatementCommentedLine, StringComparison.Ordinal)
            > withIndexes.IndexOf("-- MISSING INDEX SUGGESTIONS", StringComparison.Ordinal));

        var without = svc.GenerateRemediationScript(AssessmentSummary.FromResults(new List<AssessmentResult> { Row("VA1234") }));
        Assert.DoesNotContain(EveryStatementCommentedLine, without, StringComparison.Ordinal);
    }

    // -- D1: the second read (the column lists) fails. These pin the rule with a fake delegate; a live second-read failure, its timing under load and its warning are untested (phase B only renders the pages). --

    private sealed class WarningCounter : ILogger
    {
        public int Warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings++;
        }
    }

    private static Dictionary<int, (List<string> Keys, List<string> Includes)> TwoHandles() => new()
    {
        [1] = (new List<string>(), new List<string>()),
        [2] = (new List<string>(), new List<string>()),
    };

    [Fact]
    public async Task ReadMissingIndexColumnsOrClear_ReadThrowsAfterAKey_ClearsEveryListAndDoesNotRethrow()
    {
        var columns = TwoHandles();
        var logger = new WarningCounter();

        await SqlAssessmentService.ReadMissingIndexColumnsOrClearAsync(async () =>
        {
            columns[1].Keys.Add("CustomerId");
            columns[1].Includes.Add("Amount");
            columns[2].Keys.Add("OrderDate");
            await Task.Yield();
            throw new InvalidOperationException("the read failed at this row");
        }, columns, logger);

        Assert.All(columns.Values, c =>
        {
            Assert.Empty(c.Keys);
            Assert.Empty(c.Includes);
        });
        Assert.Equal(1, logger.Warnings);

        var remediation = SqlAssessmentService.BuildMissingIndexRemediation(
            new IndexTarget("SalesDb", "dbo", "Orders"), columns[1].Keys, columns[1].Includes);
        Assert.StartsWith("Script not offered", remediation, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", remediation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadMissingIndexColumnsOrClear_Cancellation_GoesOnToTheAuditsOwnCatch()
    {
        var columns = TwoHandles();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SqlAssessmentService.ReadMissingIndexColumnsOrClearAsync(
                () => throw new OperationCanceledException(), columns, NullLogger.Instance));
    }

    [Fact]
    public async Task ReadMissingIndexColumnsOrClear_ReadSucceeds_KeepsTheLists()
    {
        var columns = TwoHandles();

        await SqlAssessmentService.ReadMissingIndexColumnsOrClearAsync(() =>
        {
            columns[1].Keys.Add("CustomerId");
            columns[2].Includes.Add("Amount");
            return Task.CompletedTask;
        }, columns, NullLogger.Instance);

        Assert.Equal(new[] { "CustomerId" }, columns[1].Keys);
        Assert.Equal(new[] { "Amount" }, columns[2].Includes);
    }

    // -- A2, A3: a name the DMV returned NULL --

    [Fact]
    public void MissingIndexDisplayNames_UsesTheIdWhenANameIsNull_NeverTheDatabaseForTheTable()
    {
        Assert.Equal(("SalesDb", "Orders"), SqlAssessmentService.MissingIndexDisplayNames("SalesDb", "Orders", 7, 99));
        Assert.Equal(("SalesDb", "object id 99"), SqlAssessmentService.MissingIndexDisplayNames("SalesDb", null, 7, 99));
        Assert.Equal(("database id 7", "Orders"), SqlAssessmentService.MissingIndexDisplayNames(null, "Orders", 7, 99));
        Assert.Equal(("database id 7", "object id 99"), SqlAssessmentService.MissingIndexDisplayNames(null, null, 7, 99));
        Assert.Equal(("SalesDb", "object id unknown"), SqlAssessmentService.MissingIndexDisplayNames("SalesDb", null, 7, null));
    }

    // -- C2: a short client display shows the statement or the refusal whole --

    [Fact]
    public void MissingIndexFirstParagraph_ReturnsTheStatementOrRefusalWhole()
    {
        var target = new IndexTarget("SalesDb", "dbo", "Orders");
        var built = IndexDdl.FormatCreateIndex(target, new[] { "CustomerId" });
        Assert.True(built.Ok, built.RefusalText);

        var offered = SqlAssessmentService.BuildMissingIndexRemediation(target, new[] { "CustomerId" });
        Assert.Equal(built.Script!.Statement, SqlAssessmentService.MissingIndexFirstParagraph(offered));

        var refused = SqlAssessmentService.BuildMissingIndexRemediation(target, Array.Empty<string>());
        Assert.StartsWith("Script not offered", refused, StringComparison.Ordinal);
        Assert.Equal(refused, SqlAssessmentService.MissingIndexFirstParagraph(refused));

        Assert.Equal("One", SqlAssessmentService.MissingIndexFirstParagraph("One\r\n\r\nTwo"));
        Assert.Equal("One\nTwo", SqlAssessmentService.MissingIndexFirstParagraph("One\nTwo"));
    }

    [Fact]
    public void BriefingRecommendation_MissingIndexRowShowsTheFirstParagraph_OtherRowsUnchanged()
    {
        var target = new IndexTarget("SalesDb", "dbo", "Orders");
        var built = IndexDdl.FormatCreateIndex(target, new[] { "CustomerId" });
        Assert.True(built.Ok, built.RefusalText);
        var remediation = SqlAssessmentService.BuildMissingIndexRemediation(target, new[] { "CustomerId" });

        Assert.Equal(built.Script!.Statement, SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "MissingIndex", Remediation = remediation }));

        Assert.Equal("One\n\nTwo", SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "VA1234", Remediation = "One\n\nTwo" }));
        Assert.Equal("Described", SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "MissingIndex", Remediation = " ", Description = "Described", Message = "Said" }));
        Assert.Equal("Said", SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "VA1234", Message = "Said" }));
    }

    // -- C2a: past the PDF's tighter clamp, one sentence and never a cut statement --

    [Fact]
    public void BriefingRecommendation_AStatementPastTheCap_IsNeverCut()
    {
        const string tooLong = "The suggested index statement is too long for this page. Read it whole in the CSV export or the remediation script.";
        Assert.Equal(240, SqlAssessmentService.BriefingStatementCap);
        Assert.True(tooLong.Length <= SqlAssessmentService.BriefingStatementCap, "the sentence itself must pass the clamp whole");

        var atTheCap = new string('x', 240);
        Assert.Equal(atTheCap, SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "MissingIndex", Remediation = atTheCap + "\n\nAdvice." }));

        var pastTheCap = new string('x', 241);
        Assert.Equal(tooLong, SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "MissingIndex", Remediation = pastTheCap + "\n\nAdvice." }));

        Assert.Equal(pastTheCap, SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "VA1234", Remediation = pastTheCap }));
    }

    // -- C2b: a row imported from the audit's own CSV, read back as the page reads it --

    [Fact]
    public void BriefingRecommendation_ARowImportedFromTheCsv_ShowsTheStatementAlone()
    {
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());
        var target = new IndexTarget("SalesDb", "dbo", "Orders");
        var built = IndexDdl.FormatCreateIndex(target, new[] { "CustomerId" });
        Assert.True(built.Ok, built.RefusalText);

        var csv = svc.ExportToCsv(AssessmentSummary.FromResults(new List<AssessmentResult>
        {
            new()
            {
                CheckId = "MissingIndex",
                DisplayName = "Offered",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(target, new[] { "CustomerId" }),
                Status = "Failed",
            },
        }));
        var row = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1].TrimEnd('\r');
        var imported = SQLTriage.Data.CsvParser.ParseLine(row)[9];

        Assert.DoesNotContain("\n", imported, StringComparison.Ordinal);
        Assert.Contains(";  Prerequisites: ", imported, StringComparison.Ordinal);
        Assert.Equal(built.Script!.Statement, SqlAssessmentService.BriefingRecommendation(
            new AssessmentResult { CheckId = "MissingIndex", Remediation = imported }));
    }

    [Fact]
    public void MissingIndexFirstParagraph_ANameHoldingTheCollapsedShape_DoesNotCutAFreshStatement()
    {
        var target = new IndexTarget("SalesDb", "dbo", "Orders");
        var keys = new[] { "a;  Prerequisites: b" };
        var built = IndexDdl.FormatCreateIndex(target, keys);
        Assert.True(built.Ok, built.RefusalText);

        Assert.Equal(built.Script!.Statement, SqlAssessmentService.MissingIndexFirstParagraph(
            SqlAssessmentService.BuildMissingIndexRemediation(target, keys)));
    }

    // -- A18: a column row the read cannot place --

    [Fact]
    public void AddMissingIndexColumn_ARowItCannotPlace_Throws()
    {
        var keys = new List<string>();
        var includes = new List<string>();

        IndexAnalysisService.AddMissingIndexColumn("Eq", "EQUALITY", keys, includes);
        IndexAnalysisService.AddMissingIndexColumn("Ineq", "inequality", keys, includes);
        IndexAnalysisService.AddMissingIndexColumn("Inc", "INCLUDE", keys, includes);
        Assert.Equal(new[] { "Eq", "Ineq" }, keys);
        Assert.Equal(new[] { "Inc" }, includes);

        Assert.Throws<InvalidDataException>(() => IndexAnalysisService.AddMissingIndexColumn(null, "EQUALITY", keys, includes));
        Assert.Throws<InvalidDataException>(() => IndexAnalysisService.AddMissingIndexColumn("New", null, keys, includes));
        Assert.Throws<InvalidDataException>(() => IndexAnalysisService.AddMissingIndexColumn("New", "", keys, includes));
        Assert.Throws<InvalidDataException>(() => IndexAnalysisService.AddMissingIndexColumn("New", "SOMETHING", keys, includes));
        Assert.Equal(new[] { "Eq", "Ineq" }, keys);
        Assert.Equal(new[] { "Inc" }, includes);
    }

    [Fact]
    public async Task ARowItCannotPlace_ReachesTheFailurePath_ThatClearsEveryList()
    {
        foreach (var (name, usage) in new[] { ((string?)null, (string?)"EQUALITY"), ("New", (string?)"SOMETHING") })
        {
            var columns = TwoHandles();
            await SqlAssessmentService.ReadMissingIndexColumnsOrClearAsync(() =>
            {
                IndexAnalysisService.AddMissingIndexColumn("CustomerId", "EQUALITY", columns[1].Keys, columns[1].Includes);
                IndexAnalysisService.AddMissingIndexColumn(name, usage, columns[1].Keys, columns[1].Includes);
                return Task.CompletedTask;
            }, columns, NullLogger.Instance);

            Assert.Empty(columns[1].Keys);
        }
    }

    /// <summary>The rule above is pinned on the helper; this pins that both readers of the column query call it. STRUCTURE: Roslyn syntax trees.</summary>
    [Fact]
    public void BothColumnReadersGoThroughTheOneRowRule()
    {
        var root = RawPassedScan.RepoRoot().FullName;

        var service = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "Data", "Services", "SqlAssessmentService.cs"))).GetRoot();
        var audit = service.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == nameof(SqlAssessmentService.RunMissingIndexAuditAsync));
        Assert.Contains(audit.DescendantNodes().OfType<InvocationExpressionSyntax>(), i =>
            i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: nameof(IndexAnalysisService.AddMissingIndexColumn) });

        var analysis = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "Data", "Services", "IndexAnalysisService.cs"))).GetRoot();
        var reader = analysis.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == "ReadMissingIndexesAsync");
        Assert.Contains(reader.DescendantNodes().OfType<InvocationExpressionSyntax>(), i =>
            i.Expression is IdentifierNameSyntax { Identifier.Text: nameof(IndexAnalysisService.AddMissingIndexColumn) });
    }

    /// <summary>The unit tests above pin the helpers; this pins that the code really calls them. STRUCTURE: Roslyn syntax trees.</summary>
    [Fact]
    public void TheAuditAndTheBriefingGoThroughTheHelpers()
    {
        var root = RawPassedScan.RepoRoot().FullName;

        var service = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "Data", "Services", "SqlAssessmentService.cs"))).GetRoot();
        var audit = service.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == nameof(SqlAssessmentService.RunMissingIndexAuditAsync));
        var calls = audit.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        var columnRead = calls.Single(i => i.Expression is IdentifierNameSyntax { Identifier.Text: nameof(SqlAssessmentService.ReadMissingIndexColumnsOrClearAsync) });
        Assert.Contains(columnRead.ArgumentList.Arguments[0].DescendantNodes().OfType<MemberAccessExpressionSyntax>(),
            m => m.Name.Identifier.Text == "MissingIndexColumnsSql");
        Assert.Contains(calls, i => i.Expression is IdentifierNameSyntax { Identifier.Text: nameof(SqlAssessmentService.MissingIndexDisplayNames) });

        // The display names may reach the row's text, never the statement: the target takes the raw names.
        var target = audit.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single(o => o.Type.ToString() == "IndexTarget");
        Assert.Equal(new[] { "p.RawDb", "p.RawSchema", "p.RawTable" }, target.ArgumentList!.Arguments.Select(a => a.ToString()).ToArray());
        Assert.Contains(calls, i => i.Expression is IdentifierNameSyntax { Identifier.Text: nameof(SqlAssessmentService.BuildMissingIndexRemediation) });

        var page = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "Pages", "VulnerabilityAssessment.razor.cs"))).GetRoot();
        var accesses = page.DescendantNodes().OfType<MemberAccessExpressionSyntax>().ToList();
        Assert.DoesNotContain(accesses, m => m.Name.Identifier.Text == nameof(AssessmentResult.Remediation));
        Assert.Contains(accesses, m => m.Name.Identifier.Text == nameof(SqlAssessmentService.BriefingRecommendation));
    }

    // -- B8: what the script writes, read from the syntax tree --

    private static readonly HashSet<string> ScriptCommentingHelpers = new(StringComparer.Ordinal)
    {
        nameof(SqlAssessmentService.AppendCommentedField),
        nameof(SqlAssessmentService.AppendCommentedAction),
        "AppendFindingFields",
    };

    /// <summary>
    /// The census walk. STRUCTURE, not characters: every mention of the local <c>sb</c> in <paramref name="method"/> must be
    /// an un-chained Append or AppendLine of safe text, the one returned ToString, or an argument to a commenting helper.
    /// Safe text is a literal, an interpolation whose holes are a count or the clock, or the guardrail header built from
    /// constants. It reads no server text as safe unless that text passes through AppendCommentedField.
    /// </summary>
    private static List<string> ScriptLineOffenders(MethodDeclarationSyntax method)
    {
        var offenders = new List<string>();
        foreach (var sb in method.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.Text == "sb"))
        {
            switch (sb.Parent)
            {
                case MemberAccessExpressionSyntax { Name.Identifier.Text: "ToString", Parent: InvocationExpressionSyntax { Parent: ReturnStatementSyntax } } toString when toString.Expression == sb:
                    break;
                case MemberAccessExpressionSyntax { Name.Identifier.Text: "Append" or "AppendLine", Parent: InvocationExpressionSyntax append } member when member.Expression == sb:
                    if (append.Parent is not ExpressionStatementSyntax)
                        offenders.Add($"chained or nested, so its other parts are not read: {append}");
                    foreach (var argument in append.ArgumentList.Arguments)
                        if (!IsSafeScriptText(argument.Expression, method))
                            offenders.Add($"server text may reach the script: {append}");
                    break;
                case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax callee } helper } }
                    when ScriptCommentingHelpers.Contains(callee.Identifier.Text):
                    if (callee.Identifier.Text == nameof(SqlAssessmentService.AppendCommentedField)
                        && !(helper.ArgumentList.Arguments[1].Expression is LiteralExpressionSyntax prefix && prefix.Token.ValueText.StartsWith("--", StringComparison.Ordinal)))
                        offenders.Add($"the comment prefix is not a literal comment: {helper}");
                    break;
                default:
                    offenders.Add($"the script builder is used another way: {sb.Parent}");
                    break;
            }
        }
        return offenders;
    }

    private static bool IsSafeScriptText(ExpressionSyntax text, MethodDeclarationSyntax method) => text switch
    {
        LiteralExpressionSyntax => true,
        InterpolatedStringExpressionSyntax interpolated => interpolated.Contents.OfType<InterpolationSyntax>().All(hole => IsCountOrClock(hole.Expression, method)),
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: nameof(IndexDdlGuardrails) }, Name.Identifier.Text: nameof(IndexDdlGuardrails.FormatHeader) } } header
            => header.ArgumentList.Arguments.All(a => a.Expression is LiteralExpressionSyntax
                || a.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: nameof(IndexDdlOperation) } }),
        _ => false,
    };

    private static bool IsCountOrClock(ExpressionSyntax hole, MethodDeclarationSyntax method) => hole switch
    {
        MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "DateTime" }, Name.Identifier.Text: "Now" } => true,
        MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "summary" } } count
            => typeof(AssessmentSummary).GetProperty(count.Name.Identifier.Text)?.PropertyType == typeof(int),
        IdentifierNameSyntax name => IsLocalParameterOnlyEverGivenLiterals(name, method),
        _ => false,
    };

    /// <summary>A section title: a parameter of a local function whose every call passes a literal there, and never reassigned.</summary>
    private static bool IsLocalParameterOnlyEverGivenLiterals(IdentifierNameSyntax name, MethodDeclarationSyntax method)
    {
        var function = name.Ancestors().OfType<LocalFunctionStatementSyntax>().FirstOrDefault();
        if (function is null) return false;
        var index = function.ParameterList.Parameters.IndexOf(p => p.Identifier.Text == name.Identifier.Text);
        if (index < 0) return false;
        if (function.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left.ToString() == name.Identifier.Text)) return false;
        var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(c => c.Expression is IdentifierNameSyntax callee && callee.Identifier.Text == function.Identifier.Text)
            .ToList();
        return calls.Count > 0 && calls.All(c => c.ArgumentList.Arguments[index].Expression is LiteralExpressionSyntax);
    }

    [Fact]
    public void GenerateRemediationScript_EveryLineIsAConstantACountTheClockOrCommented()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var service = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, "Data", "Services", "SqlAssessmentService.cs"))).GetRoot();

        // The script's own method and the two helpers it writes through. AppendCommentedField is the one exempt: it is the rule.
        var methods = new[] { nameof(SqlAssessmentService.GenerateRemediationScript), "AppendFindingFields", nameof(SqlAssessmentService.AppendCommentedAction) }
            .Select(n => service.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == n))
            .ToList();

        Assert.Contains(methods[0].DescendantNodes().OfType<IdentifierNameSyntax>(), i => i.Identifier.Text == "sb"); // haystack
        var offenders = methods.SelectMany(m => ScriptLineOffenders(m)).ToList();
        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
    }

    /// <summary>Positive control: the walk must see every way past the rule, and pass the shapes the real method uses.</summary>
    [Theory]
    [InlineData("sb.AppendLine(result.Message);", true)]
    [InlineData("sb.AppendLine(\"-- \" + result.Message);", true)]
    [InlineData("sb.AppendLine($\"-- {result.Message}\");", true)]
    [InlineData("sb.AppendLine($\"-- {summary.NotRunReason}\");", true)]
    [InlineData("sb.Append(\"-- \").AppendLine(result.Message);", true)]
    [InlineData("sb.Insert(0, result.Message);", true)]
    [InlineData("var alias = sb; alias.AppendLine(result.Message);", true)]
    [InlineData("WriteRaw(sb, result.Message);", true)]
    [InlineData("AppendCommentedField(sb, result.Message, \"x\");", true)]
    [InlineData("return sb.ToString() + result.Message;", true)]
    [InlineData("void W(string title) { sb.AppendLine($\"-- {title}\"); } W(result.Message);", true)]
    [InlineData("void W(string title) { title = result.Message; sb.AppendLine($\"-- {title}\"); } W(\"HIGH\");", true)]
    [InlineData("sb.AppendLine(\"-- constant\");", false)]
    [InlineData("sb.AppendLine();", false)]
    [InlineData("sb.AppendLine($\"-- {DateTime.Now:yyyy}\");", false)]
    [InlineData("sb.AppendLine($\"-- {summary.TotalChecks}\");", false)]
    [InlineData("sb.AppendLine(IndexDdlGuardrails.FormatHeader(IndexDdlOperation.Create, \"each table below\"));", false)]
    [InlineData("AppendCommentedField(sb, \"-- Ref    : \", result.HelpLink);", false)]
    [InlineData("void W(string title) { sb.AppendLine($\"-- {title}\"); } W(\"HIGH\");", false)]
    public void ScriptLineCensus_Control_SeesEveryWayPastTheRule(string body, bool offends)
    {
        var method = CSharpSyntaxTree.ParseText($"class C {{ string M() {{ {body} return \"\"; }} }}").GetRoot()
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single();

        Assert.Equal(offends, ScriptLineOffenders(method).Count > 0);
    }

    // -- C1: the CSV export --

    [Fact]
    public void ExportToCsv_EscapesHelpLinkLikeItsNeighbours_AndAMissingIndexRowLeadsWithItsStatement()
    {
        var svc = new SqlAssessmentService(
            NullLogger<SqlAssessmentService>.Instance,
            connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked());
        var target = new IndexTarget("SalesDb", "dbo", "Orders");

        var csv = svc.ExportToCsv(AssessmentSummary.FromResults(new List<AssessmentResult>
        {
            new()
            {
                CheckId = "VA1234",
                DisplayName = "Row",
                HelpLink = "https://example.invalid/a\"b\r\nc",
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayName = "Offered",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(target, new[] { "CustomerId" }),
                Status = "Failed",
            },
            new()
            {
                CheckId = "MissingIndex",
                DisplayName = "Refused",
                Remediation = SqlAssessmentService.BuildMissingIndexRemediation(target, Array.Empty<string>()),
                Status = "Failed",
            },
        }));

        Assert.Contains(",\"https://example.invalid/a\"\"b c\",", csv, StringComparison.Ordinal);
        Assert.Contains(",\"CREATE NONCLUSTERED INDEX ", csv, StringComparison.Ordinal);
        Assert.Contains(",\"Script not offered: ", csv, StringComparison.Ordinal);
    }
}
