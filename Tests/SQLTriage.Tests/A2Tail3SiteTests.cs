/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Capacity;
using Xunit;
using QC = SQLTriage.Data.Services.QueryContext;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A2 TAIL 3, builder T3P (brief rulings T3-R2 to T3-R8): one fact per site
/// the tail changed. Each ruling has at least one fact that is RED at the base 61e9e05f and green after, and one mutant
/// at its call site (a2/t3p/mutations.json).
///
/// <para><b>Two kinds of fact, said plainly.</b> BEHAVIOUR facts drive product code: the chart cap line built from a
/// read a real store cut and a real hot tier handed on; the forecast fitted on a cut read; the collector's switch on
/// an unreadable store; the Pain Now judgement with the latency alerts' thresholds, through the analyser and through
/// the service; the card's words at the plan read's cap. New members are reached by REFLECTION so this file compiles
/// at the base, where they do not exist. SITE facts read the SOURCE of a named member and look for the call the
/// ruling asks for: that part is a TRIPWIRE on text, not a guarantee, and it exists because the member cannot be
/// driven here (a Blazor page handler, the collector's gated tick, a report that needs a live SQL Server). The
/// censuses own the sets: CappedHistoryReadCensusTests, SettingsSaveOutcomeCensusTests, FootprintClaimCensusTests,
/// LatencyThresholdCensusTests.</para>
/// </summary>
public sealed class A2Tail3SiteTests : IDisposable
{
    private static readonly Assembly Product = typeof(HistoryRead).Assembly;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a2t3p-" + Guid.NewGuid().ToString("N"));

    public A2Tail3SiteTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best effort: the temp folder is the test's own */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private static string Root => RawPassedScan.RepoRoot().FullName;

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ");

    /// <summary>The source of every method called <paramref name="method"/> in type <paramref name="type"/> of a .cs
    /// file, white space collapsed. Found through the syntax tree, so a comment elsewhere in the file cannot answer.</summary>
    private static string Method(string relative, string type, string method)
    {
        var root = CSharpSyntaxTree.ParseText(Read(relative)).GetRoot();
        var found = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText == method
                     && m.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == type)
            .Select(m => m.ToString())
            .ToList();
        Assert.True(found.Count > 0, $"{relative}: no method {type}.{method} was found");
        return Flat(string.Join("\n", found));
    }

    /// <summary>A member of a .razor @code block: from its signature to the next member at the same indent.</summary>
    private static string RazorMember(string relative, string signature)
    {
        var text = Read(relative);
        var start = text.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{relative}: '{signature}' was not found");
        var from = start + signature.Length;
        var ends = new[] { "\n    private ", "\n    public ", "\n    protected ", "\n    internal " }
            .Select(marker => text.IndexOf(marker, from, StringComparison.Ordinal))
            .Where(i => i >= 0)
            .ToList();
        var end = ends.Count == 0 ? text.Length : ends.Min();
        return Flat(text.Substring(start, end - start));
    }

    private static object? Property(object target, string name, string why)
    {
        var property = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(property != null, $"{target.GetType().Name}.{name} does not exist: {why}");
        return property!.GetValue(target);
    }

    // ── T3-R2 (item 1): the time-series cap note reaches a person ─────────────────────────────────────────────

    private const int ShippedPointCap = 2000;   // the store's default chart cap (TimeSeriesCapNoteTests)

    private liveQueriesCacheStore Store() => new(null, null, Path.Combine(_dir, $"cache-{Guid.NewGuid():N}.db"));

    /// <summary>Seeds <paramref name="count"/> one-minute points ending now and reads them back once the batch pump
    /// has written them (the seed is one transaction: a read sees none of it or all of it).</summary>
    private static async Task<List<TimeSeriesPoint>> SeedAndRead(liveQueriesCacheStore store, int count, int expected)
    {
        var first = DateTime.UtcNow.AddMinutes(-(count + 60));
        var points = Enumerable.Range(0, count)
            .Select(i => new TimeSeriesPoint { Time = first.AddMinutes(i), Series = "s", Value = i })
            .ToList();
        await store.UpsertTimeSeriesAsync("q", "SRV", points, DateTime.UtcNow);
        var from = first.AddHours(-1);
        List<TimeSeriesPoint> read = new();
        for (var attempt = 0; attempt < 400; attempt++)
        {
            read = await store.GetTimeSeriesAsync("q", "SRV", from, DateTime.UtcNow.AddHours(1));
            if (read.Count >= expected) return read;
            await Task.Delay(25);
        }
        Assert.True(read.Count >= expected, "fixture: the seed never reached disk");
        return read;
    }

    private static string ChartCapNotice(IEnumerable<(string Title, string? CapNote)> panels, IReadOnlyList<string> baseline)
    {
        var dashboard = Product.GetType("SQLTriage.Components.Shared.DynamicDashboard");
        Assert.True(dashboard != null, "fixture: DynamicDashboard is not in the product assembly");
        var build = dashboard!.GetMethod("BuildChartCapNotice", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.True(build != null,
            "DynamicDashboard.BuildChartCapNotice does not exist: no chart says 'showing the newest N points' when its read was cut (T3-R2)");
        return (string)build!.Invoke(null, new object[] { panels, baseline })!;
    }

    /// <summary>
    /// BEHAVIOUR, rows S1, S2, S3 and S5. A window one point past the cap, read from a real store, is a cut list with
    /// its note (the producer's own shape). A real hot tier hands the SAME list back, note included (S3, proved here
    /// and by reading CacheHotTier: it stores the reference). The dashboard's chart cap line names the panel with that
    /// note, says nothing for a whole read (S2), and adds the baseline's entry (S5).
    /// </summary>
    [Fact]
    public async Task T3R2_a_cut_read_keeps_its_note_through_the_hot_tier_and_the_chart_cap_line_names_the_panel()
    {
        using var store = Store();
        var cut = await SeedAndRead(store, ShippedPointCap + 1, ShippedPointCap);
        var note = string.Format(CultureInfo.CurrentCulture, "showing the newest {0:N0} points", ShippedPointCap);
        Assert.Equal(note, liveQueriesCacheStore.TimeSeriesCapNote(cut));

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var hot = new CacheHotTier(memory, NullLogger<CacheHotTier>.Instance);
        await hot.SetTimeSeriesAsync("q", "SRV", cut);
        var served = await hot.GetTimeSeriesAsync("q", "SRV");
        Assert.Same(cut, served);
        Assert.Equal(note, liveQueriesCacheStore.TimeSeriesCapNote(served));

        var panels = new List<(string Title, string? CapNote)>
        {
            ("CPU", liveQueriesCacheStore.TimeSeriesCapNote(served)),
            ("Memory", liveQueriesCacheStore.TimeSeriesCapNote(new List<TimeSeriesPoint>())),
        };
        Assert.Equal(
            "CPU: " + note + ". Older points in the range were not read. Select a shorter range to see every point.",
            ChartCapNotice(panels, Array.Empty<string>()));

        Assert.Equal("", ChartCapNotice(new List<(string Title, string? CapNote)> { ("Memory", null) }, Array.Empty<string>()));

        var withBaseline = ChartCapNotice(new List<(string Title, string? CapNote)> { ("Memory", null) },
            new[] { "CPU baseline: " + note });
        Assert.StartsWith("CPU baseline: " + note + ".", withBaseline, StringComparison.Ordinal);
    }

    /// <summary>SITE facts (tripwire on text): the dashboard draws the line, reads the note off each panel's list and
    /// takes the baseline's note before its shifted copy is made; the executor's cached paths return the store's own
    /// list (S1), which is what keeps the note on it.</summary>
    [Fact]
    public void T3R2_the_dashboard_shows_the_chart_cap_line_and_the_executor_hands_on_the_stores_own_list()
    {
        const string page = "Components/Shared/DynamicDashboard.razor";
        var text = Read(page);
        Assert.Contains("@if (ChartCapNotice is { Length: > 0 } chartCapNotice)", text);
        Assert.Contains("<strong>&#8505; Chart points:</strong> @chartCapNotice", text);
        Assert.Contains("(points as CappedTimeSeries)?.CapNote : null", RazorMember(page, "private string ChartCapNotice =>"));

        var baseline = RazorMember(page, "private async Task LoadBaselineDataAsync(DashboardFilter currentFilter)");
        Assert.Contains("if ((source as CappedTimeSeries)?.CapNote is { } baselineCapNote) baselineCapNotes.Add($\"{panel.Title} baseline: {baselineCapNote}\");", baseline);
        Assert.Contains("_baselineCapNotes = baselineCapNotes;", baseline);

        const string executor = "Data/Caching/CachingQueryExecutor.cs";
        Assert.Contains("await _hot.SetTimeSeriesAsync(queryId, instanceKey, cachedRows); return (List<T>)(object)cachedRows;",
            Method(executor, "CachingQueryExecutor", "DeltaFetchTimeSeriesAsync"));
        Assert.Contains("await _hot.SetTimeSeriesAsync(queryId, instanceKey, cached); return (List<T>)(object)cached;",
            Method(executor, "CachingQueryExecutor", "FullFetchTimeSeriesAsync"));
        Assert.Contains("?? await _cache.GetTimeSeriesAsync(panel.Id, instanceKey, from, to);",
            Method(executor, "CachingQueryExecutor", "PreloadFromCacheAsync"));
    }

    /// <summary>BEHAVIOUR, row S6: a forecast whose history read was cut says it was fitted on the newest points; a
    /// forecast over a whole read says nothing. The page shows the note (site fact, tripwire on text).</summary>
    [Fact]
    public async Task T3R2_a_forecast_fitted_on_a_cut_read_says_so_and_a_whole_read_does_not()
    {
        // The threshold is one the seeded line (one unit a minute) reaches within years. A threshold of 1e12 put the
        // breach past DateTime.MaxValue: CalculateLinearForecast's AddHours threw, ForecastAsync's catch returned null,
        // and this test failed on a fixture fault that has nothing to do with the cap note.
        const double threshold = 1e6;
        using (var store = Store())
        {
            await SeedAndRead(store, ShippedPointCap + 1, ShippedPointCap);
            var forecast = await new ForecastService(store, NullLogger<ForecastService>.Instance)
                .ForecastAsync("q", "SRV", "s", threshold, lookbackHours: 168);
            Assert.NotNull(forecast);
            Assert.Equal(
                string.Format(CultureInfo.CurrentCulture,
                    "fitted on the newest {0:N0} stored points of this panel; older points were not read", ShippedPointCap),
                Property(forecast!, "CapNote", "a forecast fitted on a cut history read cannot say so (T3-R2 row S6)") as string);
        }

        using (var store = Store())
        {
            await SeedAndRead(store, 10, 10);
            var forecast = await new ForecastService(store, NullLogger<ForecastService>.Instance)
                .ForecastAsync("q", "SRV", "s", threshold, lookbackHours: 168);
            Assert.NotNull(forecast);
            Assert.Null(Property(forecast!, "CapNote", "T3-R2 row S6"));
        }

        Assert.Contains("<span>@f.Result.CapNote</span>", Read("Pages/CapacityPlanning.razor"));
    }

    // ── T3-R3 (item 2): an unreadable switch store is never read as "on" ──────────────────────────────────────

    private sealed class LockedModel : IConsolidationModelProvider
    {
        public ConsolidationModel? Current => null;
        public bool IsUnlocked => false;
        public bool IsLicensed => false;
    }

    /// <summary>Runs SQL on the store file with the product key, outside the store object (the house pattern:
    /// ConsolidationCollectorConfigUnreadTests.Sql).</summary>
    private static void Sql(string path, string sql)
    {
        SqliteConnection.ClearAllPools();
        using (var conn = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWrite;Cache=Shared"))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// BEHAVIOUR, through a real store: read and listed gives the flag, read and not listed gives on (the default),
    /// and a store whose switch table cannot be read gives OFF for every server (it answered "on" at the base).
    /// </summary>
    [Fact]
    public void T3R3_an_unreadable_switch_store_is_never_read_as_on()
    {
        var path = Path.Combine(_dir, $"ch-{Guid.NewGuid():N}.db");
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, path);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"sc-{Guid.NewGuid():N}.json"));
        using var collector = new ConsolidationCollector(NullLogger<ConsolidationCollector>.Instance,
            new ConsolidationAnalysisService(manager, NullLogger<ConsolidationAnalysisService>.Instance), store, new LockedModel());

        store.SetServerCollection("OFFSRV", false);
        Assert.False(collector.IsServerEnabled("OFFSRV"));
        Assert.True(collector.IsServerEnabled("NEWSRV"), "a server with no row is on by default");

        Sql(path, "DROP TABLE consolidation_server_collection;");
        Assert.True(collector.GetServerFlags().CouldNotRead, "fixture: the switch read must fail");

        Assert.False(collector.IsServerEnabled("NEWSRV"), "an unreadable switch store must not be read as on (T3-R3)");
        Assert.False(collector.IsServerEnabled("OFFSRV"));
    }

    /// <summary>SITE facts (tripwire on text): the tick cannot be driven here (its gate needs the licensed model and
    /// the alert engine). It reads the switches once, skips every server and logs ONE Warning when the read failed,
    /// filters through the shared rule, and the state note carries the sentence the page shows.</summary>
    [Fact]
    public void T3R3_the_tick_skips_every_server_when_the_switches_could_not_be_read_and_says_so_once()
    {
        const string file = "Data/Services/Capacity/ConsolidationCollector.cs";
        var tick = Method(file, "ConsolidationCollector", "TickAsync");
        Assert.Contains("ServerFlagsCouldNotRead = flagsRead.CouldNotRead; if (flagsRead.CouldNotRead) { _logger.LogWarning(", tick);
        Assert.Contains("ServerFlagsUnreadText); return; }", tick);
        Assert.Contains(".Where(s => ServerIsOn(flagsRead, s.ServerName))", tick);
        Assert.DoesNotContain("defaulting enabled servers", tick);
        Assert.Equal(1, Regex.Matches(tick, Regex.Escape("ServerFlagsUnreadText")).Count);

        var source = Flat(Read(file));
        Assert.Contains("public string? StateNote => ConfigCouldNotRead ? ConfigUnreadNote : ServerFlagsCouldNotRead ? ServerFlagsUnreadNote : null;", source);
        Assert.Contains("=> ServerIsOn(_store.GetServerCollectionFlags(), serverName);", source);

        var note = typeof(ConsolidationCollector).GetField("ServerFlagsUnreadNote", BindingFlags.Public | BindingFlags.Static);
        Assert.True(note != null, "ConsolidationCollector.ServerFlagsUnreadNote does not exist");
        Assert.Equal(
            "At the last sample SQLTriage could not read which servers are switched on, so it sampled no server. It reads them again at the next sample.",
            note!.GetRawConstantValue() as string);
    }

    // ── T3-R5 (item 4): the K16 comments make no footprint claim ──────────────────────────────────────────────

    /// <summary>SITE facts (tripwire on text): FootprintClaimCensusTests reads "never writes" as a footprint claim. The
    /// three K16 comments say "does not write".</summary>
    [Theory]
    [InlineData("Pages/IndexAnalysis.razor", "superseded does not write its answer")]
    [InlineData("Pages/PerformanceTrends.razor", "superseded does not write its answer")]
    [InlineData("Pages/ServerConfigDiff.razor", "a read started for one server does not write its result")]
    public void T3R5_the_K16_comment_says_does_not_write(string file, string words)
    {
        var text = Read(file);
        Assert.Contains(words, text);
        Assert.DoesNotContain("never writes", text);
    }

    // ── T3-R6 (item 6): the capped-rows notice reaches a person, or the call says why not ─────────────────────

    /// <summary>SITE facts (tripwire on text): a page that lists capped rows keeps the notice and draws it.</summary>
    [Fact]
    public void T3R6_the_pages_that_list_capped_rows_show_the_cap_notice()
    {
        const string tasks = "Pages/ScheduledTasks.razor";
        Assert.Contains("_executionsCapNote = historyRead.CouldNotRead ? null : SQLTriage.Data.Services.CappedRows.NoteOf(historyRead.Value);",
            RazorMember(tasks, "private void LoadHistory()"));
        Assert.Contains(">@_executionsCapNote</p>", Read(tasks));

        const string blocking = "Pages/BlockingForensics.razor";
        var load = RazorMember(blocking, "private async Task<bool> LoadHistoryInternal(string server, long gen)");
        Assert.Contains("var eventsCapNote = SQLTriage.Data.Services.CappedRows.NoteOf(eventsRead.Value);", load);
        Assert.Contains("var deadlocksCapNote = SQLTriage.Data.Services.CappedRows.NoteOf(deadlocksRead.Value);", load);
        Assert.Contains("eventsCapNote == null ? null : \"Blocking events: \" + eventsCapNote,", load);
        Assert.Contains("deadlocksCapNote == null ? null : \"Deadlocks: \" + deadlocksCapNote,", load);
        Assert.Contains("<div class=\"bf-empty\">@_historyCapNote</div>", Read(blocking));
    }

    /// <summary>SITE facts (tripwire on text): a caller that shows no notice carries its reason at the call, on one
    /// line that names the census.</summary>
    [Theory]
    [InlineData("Pages/SessionsTimeline.razor", "await History.GetEventsWithStatusAsync(server, from, DateTime.UtcNow, LiveMarks.MaxRows);", "Some marks not shown.")]
    [InlineData("Data/Services/ApiEndpoints.cs", "var activeRead = alertHistory.GetActiveAlerts(maxCount ?? 50);", "the API caller sets the cap")]
    [InlineData("Data/Services/HaDrPostureReportService.cs", "var historyRead = _taskHistory.GetExecutionsByTask(taskId, maxRecords: 25);", "no list is shown")]
    // T3-R11 (builder T3F): the callers the tail's own twins lists named.
    [InlineData("Data/HealthCheckService.cs", "var eventsRead = await _blockingHistory.GetEventsAsync(serverName, fromUtc, toUtc, maxRows: 1);", "a cap of 1 asks for the newest row and cannot hide it")]
    [InlineData("Data/HealthCheckService.cs", "var deadlocksRead = await _blockingHistory.GetDeadlocksAsync(serverName, fromUtc, toUtc, maxRows: 1);", "a cap of 1 asks for the newest row and cannot hide it")]
    [InlineData("Data/Services/AlertEvaluationService.cs", "var afterPassRead = _history.GetActiveAlerts();", "cannot change what resolves")]
    [InlineData("Data/Services/Portal/CapacityCollector.cs", "var d = DaysUntilFullIfReliable(result);", "the portal payload's contract lives in another repo")]
    public void T3R6_a_caller_that_shows_no_notice_says_why_on_the_line_above_the_call(string file, string call, string reason)
    {
        var lines = Read(file).Split('\n').Select(l => l.Trim()).ToList();
        var at = lines.FindIndex(l => l.Contains(call, StringComparison.Ordinal));
        Assert.True(at > 0, $"{file}: the call '{call}' was not found");
        var above = lines[at - 1];
        Assert.StartsWith("//", above, StringComparison.Ordinal);
        Assert.Contains("CappedHistoryReadCensusTests", above);
        Assert.Contains(reason, above);
    }

    /// <summary>SITE fact (tripwire on text): the HA/DR report shows one run, not the list. When the newest 25 rows of
    /// a task hold no run for the server AND older rows were left unread, the answer is a could-not-read, never "none".</summary>
    [Fact]
    public void T3R6_the_hadr_report_never_reads_none_from_a_cut_list_that_holds_no_run_for_the_server()
    {
        var find = Method("Data/Services/HaDrPostureReportService.cs", "HaDrPostureReportService", "FindLatestRestoreVerifyExecution");
        Assert.Contains("if (candidate == null && CappedRows.NoteOf(historyRead.Value) != null)", find);
        Assert.Contains("anyCut = true;", find);
        Assert.Contains("return latest == null && (anyCouldNotRead || anyCut) ? HistoryRead<ScheduledTaskExecution?>.Failed(null, anyStoreRefused)", find);
    }

    // ── T3-R7 (item 7): Pain Now judges file latency with the latency alerts' thresholds ──────────────────────

    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
    private const string DefaultsNotice = "Storage latency is judged with default thresholds: the disk latency alerts could not be read.";

    /// <summary>One sample: a data file and a log file with cumulative counters, every section answered.</summary>
    private static PainNowSnapshot Sample(double atSeconds, long dataReads, long dataReadStallMs, long logWrites, long logWriteStallMs) => new()
    {
        Server = @"MSI\NEW2022",
        SampledUtc = T0.AddSeconds(atSeconds),
        SqlServerStartTime = T0.AddDays(-3),
        HadrEnabled = false,
        Workers = new WorkerRow(0, 8, 0),
        Tempdb = new TempdbRow(0),
        Files = new List<FileIoRow>
        {
            new(5, 1, "Sales", "Sales_data", false, dataReads, dataReadStallMs, 5_000, 20_000),
            new(5, 2, "Sales", "Sales_log", true, 100, 100, logWrites, logWriteStallMs),
        },
    };

    private static PainNowSnapshot First() => Sample(0, 10_000, 50_000, 9_000, 9_000);

    /// <summary>15 s later: 100 more data reads at <paramref name="readMs"/> each, 100 more log writes at <paramref name="logWriteMs"/> each.</summary>
    private static PainNowSnapshot Second(long readMs, long logWriteMs) =>
        Sample(15, 10_100, 50_000 + 100 * readMs, 9_100, 9_000 + 100 * logWriteMs);

    private static Type RulesType()
    {
        var type = Product.GetType("SQLTriage.Data.Services.PainLatencyRules");
        Assert.True(type != null,
            "SQLTriage.Data.Services.PainLatencyRules is not in the product: Pain Now cannot be given the latency alerts' thresholds (T3-R7)");
        return type!;
    }

    /// <summary>Both latency alerts at 30 / 50 ms, greater_than, and DISABLED (a disabled alert keeps its definition).</summary>
    private static object ReadableRules() => Activator.CreateInstance(RulesType(),
        new LiveTileAlert("disk_latency_read", "Disk read latency", false, 30, 50, "greater_than"),
        new LiveTileAlert("disk_latency_write", "Disk write latency", false, 30, 50, "greater_than"))!;

    private static object UnreadableRules()
    {
        var field = RulesType().GetField("Unreadable", BindingFlags.Public | BindingFlags.Static);
        Assert.True(field != null, "PainLatencyRules.Unreadable is missing");
        return field!.GetValue(null)!;
    }

    private static PainNowResult Analyze(PainNowSnapshot previous, PainNowSnapshot current, object? rules)
    {
        var analyze = typeof(PainNowAnalyzer).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "Analyze");
        Assert.True(analyze.GetParameters().Length == 4,
            "PainNowAnalyzer.Analyze takes no latency thresholds: Pain Now and the Live Timeline can colour the same drive differently (T3-R7)");
        return (PainNowResult)analyze.Invoke(null, new object?[] { previous, current, PainNowAnalyzer.MaxDeltaWindowSeconds, rules })!;
    }

    private static PainItem? Storage(PainNowResult result, string fileName) =>
        result.Items.SingleOrDefault(i => i.Signal == PainSignal.Storage && i.Title.EndsWith(fileName, StringComparison.Ordinal));

    /// <summary>
    /// BEHAVIOUR, the three rows of T3-R7 through the analyser. With the alerts read (30 / 50 ms, disabled): 25 ms of
    /// read latency raises nothing (the constants warn at 20), 40 ms warns, 60 ms is critical, a log file at 15 ms
    /// raises nothing (the constant warns at 10) and at 40 ms warns, and nothing is said about defaults. With the
    /// alerts unreadable: the constants judge (25 ms warns, the log's 15 ms warns) and the result says so.
    /// </summary>
    [Fact]
    public void T3R7_pain_now_judges_file_latency_with_the_latency_alerts_thresholds()
    {
        var quiet = Analyze(First(), Second(25, 15), ReadableRules());
        Assert.Contains(PainSignal.Storage, quiet.Checked);
        Assert.Null(Storage(quiet, "Sales_data"));
        Assert.Null(Storage(quiet, "Sales_log"));
        Assert.DoesNotContain(DefaultsNotice, quiet.Notices);

        var warned = Analyze(First(), Second(40, 40), ReadableRules());
        Assert.Equal(PainSeverity.Warning, Storage(warned, "Sales_data")!.Severity);
        Assert.Equal("reads 40 ms over 100 reads", Storage(warned, "Sales_data")!.Value);
        Assert.Equal(PainSeverity.Warning, Storage(warned, "Sales_log")!.Severity);
        Assert.DoesNotContain(DefaultsNotice, warned.Notices);

        var critical = Analyze(First(), Second(60, 0), ReadableRules());
        Assert.Equal(PainSeverity.Critical, Storage(critical, "Sales_data")!.Severity);

        var defaults = Analyze(First(), Second(25, 15), UnreadableRules());
        Assert.Equal(PainSeverity.Warning, Storage(defaults, "Sales_data")!.Severity);
        Assert.Equal(PainSeverity.Warning, Storage(defaults, "Sales_log")!.Severity);
        Assert.Single(defaults.Notices, n => n == DefaultsNotice);

        // A caller with no rules to pass (the pure-function tests): the constants judge and nothing is said.
        var legacy = Analyze(First(), Second(25, 15), null);
        Assert.Equal(PainSeverity.Warning, Storage(legacy, "Sales_data")!.Severity);
        Assert.DoesNotContain(DefaultsNotice, legacy.Notices);
    }

    /// <summary>BEHAVIOUR: the rules come from the alert store exactly as the Live Timeline reads them (the two
    /// latency alerts, a disabled one included), and a damaged store gives no rules.</summary>
    [Fact]
    public void T3R7_the_latency_rules_are_the_two_disk_latency_alerts_and_a_damaged_store_gives_none()
    {
        var from = RulesType().GetMethod("From", BindingFlags.Public | BindingFlags.Static);
        Assert.True(from != null, "PainLatencyRules.From is missing");
        Func<string, AlertDefinition?> get = id => new AlertDefinition
        {
            Id = id,
            Name = id,
            Enabled = false,
            Thresholds = new AlertThresholds { Warning = id == "disk_latency_read" ? 31 : 32, Critical = 50 },
            Operator = "greater_than",
        };

        var read = from!.Invoke(null, new object[] { get, false })!;
        var readAlert = (LiveTileAlert)Property(read, "Read", "T3-R7")!;
        var writeAlert = (LiveTileAlert)Property(read, "Write", "T3-R7")!;
        Assert.Equal(("disk_latency_read", 31d, false), (readAlert.Id, readAlert.Warning!.Value, readAlert.Enabled));
        Assert.Equal(("disk_latency_write", 32d), (writeAlert.Id, writeAlert.Warning!.Value));
        Assert.True((bool)Property(read, "Readable", "T3-R7")!);

        var damaged = from.Invoke(null, new object[] { get, true })!;
        Assert.False((bool)Property(damaged, "Readable", "T3-R7")!);
    }

    /// <summary>
    /// BEHAVIOUR, through the service (the call site at PainNowService.GetAsync): a service with no alert store cannot
    /// read the thresholds, so its second sample judges 25 ms with the constants AND says "judged with default
    /// thresholds". At the base the service passed no rules and nothing was said.
    /// </summary>
    [Fact]
    public async Task T3R7_the_service_passes_the_latency_rules_and_says_when_it_could_not_read_them()
    {
        var now = T0;
        var samples = new Queue<PainNowSnapshot>(new[] { First(), Second(25, 0) });
        var service = new PainNowService(
            () => new PainNowProbe(@"MSI\NEW2022", _ => Task.FromResult(samples.Dequeue())),
            () => now,
            NullLogger<PainNowService>.Instance);

        await service.GetAsync();
        now = now.AddSeconds(15);
        var second = await service.GetAsync();

        Assert.Equal(PainSeverity.Warning, Storage(second, "Sales_data")!.Severity);
        Assert.Single(second.Notices, n => n == DefaultsNotice);

        Assert.Contains("var result = PainNowAnalyzer.Analyze(state.Previous, snapshot, maxWindowSeconds, LatencyRules());",
            Method("Data/Services/PainNowService.cs", "PainNowService", "GetAsync"));
        Assert.Contains("return PainLatencyRules.From(_alertDefinitions.GetAlert, _alertDefinitions.IsStoreDamaged);",
            Method("Data/Services/PainNowService.cs", "PainNowService", "LatencyRules"));
    }

    // ── T3-R8 (item 8): the card says when the plan list reached the read's cap ───────────────────────────────

    private static LiveCardResult PlanRead(int plans) => new(LiveReadStatus.Read, LiveReadStatus.Read, null, null,
        Enumerable.Range(0, plans).Select(i => new LiveCardPlan(2, i * 10, i * 10 + 8, "<ShowPlanXML />", null)).ToList(), null);

    private static string CardCapNote(int plans, bool idleHolder) =>
        Property(LiveCardText.PlanResult(PlanRead(plans), idleHolder), "CapNote",
            "the card cannot say that an idle holder's plan list reached the read's cap (T3-R8)") as string ?? "(null)";

    /// <summary>BEHAVIOUR: an idle holder's list of exactly the read's cap says the batch may hold more; one row fewer,
    /// or a request's own plan read, says nothing. The number in the words, the sampler's cap and the SQL's TOP are one
    /// number.</summary>
    [Fact]
    public void T3R8_an_idle_holders_plan_list_at_the_reads_cap_says_the_batch_may_hold_more()
    {
        var capField = typeof(LiveSessionSampler).GetField("CardPlanStatementCap", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.True(capField != null, "LiveSessionSampler.CardPlanStatementCap does not exist: the card has no cap to compare its list with (T3-R8)");
        var cap = (int)capField!.GetRawConstantValue()!;
        Assert.Contains("SELECT TOP (" + cap.ToString(CultureInfo.InvariantCulture) + ") 2, qs.statement_start_offset", LiveSessionSampler.CardPlanSql);

        var words = "first " + cap.ToString(CultureInfo.InvariantCulture) + " statements shown; the batch may hold more";
        Assert.Equal(words, CardCapNote(cap, idleHolder: true));
        Assert.Equal("", CardCapNote(cap - 1, idleHolder: true));
        Assert.Equal("", CardCapNote(cap, idleHolder: false));

        // SITE fact (tripwire on text): the card draws the note.
        Assert.Contains("<div class=\"live-card-note\">@_plans.CapNote</div>", Read("Components/Shared/LiveSessionCard.razor"));
    }

    // ── T3-R11 (builder T3F): the tail's finish rows. Each fact is RED at 03bd9db6 (tails 2 and 3 merged) ─────
    //
    // The Performance Report row lives in Private/HistoryReadReportTrendTests.cs (PerformanceReportBlockingCapTests):
    // its types compile only in the full+private build. The AlertEvaluationService row lives in
    // AlertCumulativeRateTests (Stranded_rows_older_than_the_newest_thousand_active_rows_are_still_resolved), beside
    // the harness that builds the real service.

    private static QC.QueryJoin JoinWith(int deadlockParticipants, int sameTable, int blocking) => new()
    {
        Row = new QC.TopQueryRow("0x01", 5, "Sales", 1, 1, 0, 0, 0, 0, Array.Empty<byte>(), Array.Empty<byte>(), 0, -1,
            "SELECT 1", null),
        Deadlocks = Enumerable.Range(0, deadlockParticipants)
            .Select(_ => new QC.DeadlockInvolvement("2026-11-25T00:00:00Z", QC.InvolvementKind.Participant, QC.MatchedBy.Handle, false, Array.Empty<string>()))
            .Concat(Enumerable.Range(0, sameTable)
                .Select(_ => new QC.DeadlockInvolvement("2026-11-25T00:00:00Z", QC.InvolvementKind.SameTable, QC.MatchedBy.Table, false, Array.Empty<string>())))
            .ToList(),
        Blocking = Enumerable.Range(0, blocking).Select(_ => new QC.BlockingInvolvement(T0, true, 5, "LCK_M_X")).ToList(),
    };

    /// <summary>A page read's result whose stored-history reads carry the given cap notes (null: not cut). The two
    /// members are set by name so this file compiles where they do not exist yet.</summary>
    private static QC.TopQueriesResult PageRead(string? blockingCapNote, string? deadlockCapNote)
    {
        var result = new QC.TopQueriesResult { History = QC.HistoryState.Stored };
        foreach (var (name, value) in new[] { ("BlockingCapNote", blockingCapNote), ("DeadlockCapNote", deadlockCapNote) })
        {
            var property = typeof(QC.TopQueriesResult).GetProperty(name);
            Assert.True(property != null,
                $"TopQueriesResult.{name} does not exist: a cut stored-history read cannot reach the Query drill-down page (T3-R11)");
            property!.SetValue(result, value);
        }
        return result;
    }

    private static MethodInfo Render(string name)
    {
        var method = typeof(QC.QueryContextRender).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        Assert.True(method != null,
            $"QueryContextRender.{name} does not exist: the Query drill-down page cannot say that a stored-history read was cut (T3-R11)");
        return method!;
    }

    /// <summary>
    /// BEHAVIOUR, the two QueryContextService rows of T3-R11, from the producer's own shape (a list the shared rule
    /// cut). Not cut: the cell reads as it always did and no line is shown. Blocking read cut: participants read
    /// "at least N" (they count stored blocking) and the line names the blocking read. Deadlock read cut: both counts
    /// read "at least", and "none involved this query" is said of the rows read only. SITE facts (tripwire on text):
    /// the service hands both notes on, and the page draws the line and the counts in both views.
    /// </summary>
    [Fact]
    public void T3R11_a_cut_stored_history_read_reaches_the_query_drilldown_page_and_its_counts_read_at_least()
    {
        var cut = new CappedRows<BlockingEvent>(2) { new BlockingEvent(), new BlockingEvent(), new BlockingEvent() };
        CappedRows.TrimToCap(cut);
        var note = CappedRows.NoteOf(cut);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, CappedRows.CapNoteFormat, 2), note);

        var query = JoinWith(deadlockParticipants: 1, sameTable: 1, blocking: 2);
        var counts = Render("Counts");
        var line = Render("HistoryCapNote");

        var whole = PageRead(null, null);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, QC.QueryContextText.CountsFormat, 3, 1), counts.Invoke(null, new object[] { query, whole }));
        Assert.Null(line.Invoke(null, new object[] { whole }));

        var blockingCut = PageRead(note, null);
        Assert.Equal("at least 3 participant, 1 same table", counts.Invoke(null, new object[] { query, blockingCut }));
        Assert.Equal("Blocking events: " + note, line.Invoke(null, new object[] { blockingCut }));

        var deadlocksCut = PageRead(null, note);
        Assert.Equal("at least 3 participant, at least 1 same table", counts.Invoke(null, new object[] { query, deadlocksCut }));
        Assert.Equal("Deadlocks: " + note, line.Invoke(null, new object[] { deadlocksCut }));

        var bothCut = PageRead(note, note);
        Assert.Equal("Blocking events: " + note + " Deadlocks: " + note, line.Invoke(null, new object[] { bothCut }));

        var empty = Render("LockingEmptyNote");
        Assert.True(empty.GetParameters().Length == 5,
            "QueryContextRender.LockingEmptyNote cannot be told that a stored-history read was cut: it says 'none involved this query' of rows nobody read (T3-R11)");
        Assert.Equal(
            "Blocking or deadlocks were stored for this server in the last 7 days; none of the rows read involved this query or the tables it touches.",
            empty.Invoke(null, new object[] { QC.HistoryState.Stored, 0, 0, 0, true }));
        Assert.Equal(QC.QueryContextText.HistoryNoneForQuery, empty.Invoke(null, new object[] { QC.HistoryState.Stored, 0, 0, 0, false }));
        Assert.Null(empty.Invoke(null, new object[] { QC.HistoryState.Stored, 1, 0, 0, true }));

        var read = Method("Data/Services/QueryContext/QueryContextService.cs", "QueryContextService", "GetTopQueriesAsync");
        Assert.Contains("BlockingCapNote = CappedRows.NoteOf(events),", read);
        Assert.Contains("DeadlockCapNote = CappedRows.NoteOf(stored),", read);

        var page = Read("Pages/TopQueries.razor");
        Assert.Contains("<td>@QueryContextRender.Counts(q, _result)</td>", page);
        Assert.Contains("@if (QueryContextRender.HistoryCapNote(_result) is string capNote)", page);
        Assert.Contains("<p class=\"bf-count\">@capNote</p>", page);
        Assert.Contains("@if (QueryContextRender.HistoryCapNote(_result!) is string historyCapNote)", page);
        Assert.Contains("<p class=\"bf-count\">@historyCapNote</p>", page);
        Assert.Contains("q.BlockingNow.Count, _result.HistoryCut) is string note)", page);
    }

    /// <summary>
    /// BEHAVIOUR, the Retry row of T3-R11, through a real store. The tick cannot be driven here (its gate needs the
    /// licensed model and the alert engine), so the flag is set as a failed tick sets it. While the switches can be
    /// read, Retry reads them, clears the flag and the note, and raises StateChanged once (at 03bd9db6 Retry returned
    /// before it looked, so the note stayed until the next sample). While they cannot be read, Retry leaves both.
    /// </summary>
    [Fact]
    public void T3R11_retry_reads_the_switches_again_and_clears_the_note_only_when_the_read_works()
    {
        var path = Path.Combine(_dir, $"ch-{Guid.NewGuid():N}.db");
        var store = new ConsolidationHistoryStore(NullLogger<ConsolidationHistoryStore>.Instance, path);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, $"sc-{Guid.NewGuid():N}.json"));
        using var collector = new ConsolidationCollector(NullLogger<ConsolidationCollector>.Instance,
            new ConsolidationAnalysisService(manager, NullLogger<ConsolidationAnalysisService>.Instance), store, new LockedModel());

        var setter = typeof(ConsolidationCollector).GetProperty("ServerFlagsCouldNotRead")?.GetSetMethod(nonPublic: true);
        Assert.True(setter != null, "fixture: ConsolidationCollector.ServerFlagsCouldNotRead has no setter to stand in for a failed tick");
        void AFailedTick() => setter!.Invoke(collector, new object[] { true });

        var raised = 0;
        collector.StateChanged += (_, _) => raised++;

        AFailedTick();
        Assert.Equal(ConsolidationCollector.ServerFlagsUnreadNote, collector.StateNote);
        collector.RetryConfigRead();
        Assert.False(collector.ServerFlagsCouldNotRead, "Retry must read the switches again and clear the flag when the read works (T3-R11)");
        Assert.Null(collector.StateNote);
        Assert.Equal(1, raised);

        Sql(path, "DROP TABLE consolidation_server_collection;");
        Assert.True(collector.GetServerFlags().CouldNotRead, "fixture: the switch read must fail");
        AFailedTick();
        collector.RetryConfigRead();
        Assert.True(collector.ServerFlagsCouldNotRead, "a Retry whose read of the switches fails must not clear the flag");
        Assert.Equal(ConsolidationCollector.ServerFlagsUnreadNote, collector.StateNote);
        Assert.Equal(1, raised);
    }

    // ── T3-R13: a forecast whose breach lies past the last date is "no date", never a swallowed throw ─────────

    private static readonly DateTime ForecastFirstPoint = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Ten hourly points on a straight line: value = <paramref name="start"/> + <paramref name="perHour"/> x hour.</summary>
    private static List<TimeSeriesPoint> HourlyLine(double start, double perHour) =>
        Enumerable.Range(0, 10)
            .Select(i => new TimeSeriesPoint { Time = ForecastFirstPoint.AddHours(i), Series = "s", Value = start + perHour * i })
            .ToList();

    /// <summary>BEHAVIOUR, row 1: a breach inside the calendar keeps its days and its date. One unit an hour, last
    /// value 9, threshold 33: 24 hours after the last point.</summary>
    [Fact]
    public void T3R13_a_breach_inside_the_calendar_keeps_its_days_and_its_date()
    {
        var line = HourlyLine(0, 1);
        var forecast = ForecastService.CalculateLinearForecast(line, threshold: 33);

        Assert.True(forecast.SlopeFitted);
        Assert.NotNull(forecast.DaysUntilThreshold);
        Assert.Equal(1.0, forecast.DaysUntilThreshold!.Value, 6);
        Assert.NotNull(forecast.PredictedDate);
        Assert.True(Math.Abs((forecast.PredictedDate!.Value - line[^1].Time.AddHours(24)).TotalSeconds) < 1,
            $"the predicted date must be 24 hours after the last point, got {forecast.PredictedDate:o}");
    }

    /// <summary>BEHAVIOUR, row 2: a finite breach past DateTime.MaxValue. A slope of 1e-6 an hour against a threshold
    /// 1e12 above the last value is 1e18 hours away. At the base AddHours threw here and ForecastAsync turned the
    /// whole forecast into null.</summary>
    [Fact]
    public void T3R13_a_breach_past_the_last_date_is_no_date_and_no_exception()
    {
        var line = HourlyLine(0, 1e-6);
        var forecast = ForecastService.CalculateLinearForecast(line, threshold: line[^1].Value + 1e12);

        Assert.True(forecast.SlopeFitted, "a line was fitted: the slope is real even when the breach has no date");
        Assert.Null(forecast.DaysUntilThreshold);
        Assert.Null(forecast.PredictedDate);
        Assert.Equal(10, forecast.DataPointCount);

        // The nearest shape of the same row: a breach about 9,000 years out, on a line whose last point is in 2026.
        var near = ForecastService.CalculateLinearForecast(HourlyLine(0, 1), threshold: 9 + 9000d * 365 * 24);
        Assert.True(near.SlopeFitted);
        Assert.Null(near.DaysUntilThreshold);
        Assert.Null(near.PredictedDate);
    }

    /// <summary>BEHAVIOUR, row 3: hours that are not finite. An infinite threshold gives infinite hours (at the base
    /// AddHours threw); a NaN threshold and values near double.MaxValue give NaN, which no comparison passes.</summary>
    [Fact]
    public void T3R13_hours_that_are_not_finite_are_no_date_and_no_exception()
    {
        var cases = new (string Name, List<TimeSeriesPoint> Line, double Threshold)[]
        {
            ("infinite threshold", HourlyLine(0, 1), double.PositiveInfinity),
            ("NaN threshold", HourlyLine(0, 1), double.NaN),
            ("values near double.MaxValue", HourlyLine(1e308, 1e307), double.MaxValue),
        };
        foreach (var (name, line, threshold) in cases)
        {
            var forecast = ForecastService.CalculateLinearForecast(line, threshold);
            Assert.True(forecast.SlopeFitted, name);
            Assert.True(forecast.DaysUntilThreshold == null, $"{name}: DaysUntilThreshold must be null, got {forecast.DaysUntilThreshold}");
            Assert.True(forecast.PredictedDate == null, $"{name}: PredictedDate must be null, got {forecast.PredictedDate:o}");
        }
    }

    private sealed class ForecastLogCapture : Microsoft.Extensions.Logging.ILogger<ForecastService>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Error)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception), exception));
    }

    /// <summary>BEHAVIOUR, row 4: any other exception inside ForecastAsync is logged at Warning (it was Debug) with the
    /// query id and the series, and the answer is still null. The exception is a real one from the method's own first
    /// line: a lookback of int.MaxValue hours puts the window's start before year 1.</summary>
    [Fact]
    public async Task T3R13_a_forecast_that_throws_is_logged_at_warning_with_its_query_and_series()
    {
        using var store = Store();
        var log = new ForecastLogCapture();

        var forecast = await new ForecastService(store, log)
            .ForecastAsync("panel.t3r13", "SRV", "Series T3R13", threshold: 90, lookbackHours: int.MaxValue);

        Assert.Null(forecast);
        var line = Assert.Single(log.Lines);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, line.Level);
        Assert.Contains("panel.t3r13", line.Message, StringComparison.Ordinal);
        Assert.Contains("Series T3R13", line.Message, StringComparison.Ordinal);
        Assert.IsType<ArgumentOutOfRangeException>(line.Error);
    }

    // ── A3 gate MUT-04: an alert baseline is never computed from a cut read ───────────────────────────────────

    /// <summary>The alert engine's private GetBaselineAverageAsync, run on an engine that was never constructed: the
    /// method reads only the cache store and the logger, so those two fields are set and nothing else is needed. The
    /// window it reads is the engine's own: the seven days that end one hour ago.</summary>
    private static async Task<double?> BaselineAverage(liveQueriesCacheStore store, string? series)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var cache = typeof(AlertEvaluationService).GetField("_cache", flags);
        var logger = typeof(AlertEvaluationService).GetField("_logger", flags);
        var method = typeof(AlertEvaluationService).GetMethod("GetBaselineAverageAsync", flags);
        Assert.True(cache != null && logger != null && method != null,
            "fixture: AlertEvaluationService no longer has _cache, _logger or GetBaselineAverageAsync; point this helper at the baseline read");

        var engine = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AlertEvaluationService));
        cache!.SetValue(engine, store);
        logger!.SetValue(engine, NullLogger<AlertEvaluationService>.Instance);
        return await (Task<double?>)method!.Invoke(engine, new object?[] { "q", "SRV", series })!;
    }

    /// <summary>Seeds one-minute points that end two hours ago (inside the baseline window), NEWEST run first: each
    /// run is a series, a count and a value. Returns once the batch pump has written them (one transaction: a read
    /// sees none of it or all of it).</summary>
    private static async Task SeedBaselineWindow(liveQueriesCacheStore store, params (string Series, int Count, double Value)[] newestFirst)
    {
        var newest = DateTime.UtcNow.AddHours(-2);
        var points = new List<TimeSeriesPoint>();
        var minute = 0;
        foreach (var run in newestFirst)
            for (var i = 0; i < run.Count; i++)
                points.Add(new TimeSeriesPoint { Time = newest.AddMinutes(-minute++), Series = run.Series, Value = run.Value });
        await store.UpsertTimeSeriesAsync("q", "SRV", points, DateTime.UtcNow);

        var expected = Math.Min(points.Count, ShippedPointCap);
        var read = 0;
        for (var attempt = 0; attempt < 400; attempt++)
        {
            read = (await store.GetTimeSeriesAsync("q", "SRV", newest.AddDays(-6), newest.AddMinutes(1))).Count;
            if (read >= expected) return;
            await Task.Delay(25);
        }
        Assert.True(read >= expected, "fixture: the seed never reached disk");
    }

    /// <summary>BEHAVIOUR, row "baseline read not cut" (unchanged): the average of the series over the window, the
    /// series matched without regard to case, and of every series when no series is named.</summary>
    [Fact]
    public async Task MUT04_a_whole_window_gives_the_average_of_the_series()
    {
        using var store = Store();
        await SeedBaselineWindow(store, ("disk", 15, 20d), ("noise", 15, 40d));

        Assert.Equal(20d, (await BaselineAverage(store, "disk"))!.Value, 6);
        Assert.Equal(20d, (await BaselineAverage(store, "DISK"))!.Value, 6);
        Assert.Equal(30d, (await BaselineAverage(store, null))!.Value, 6);
    }

    /// <summary>BEHAVIOUR, row "baseline read cut" (RED at 3f2f263d). The window holds 100 points more than the chart
    /// cap; the newest cap points all belong to another series. The baseline of the older series is still its own
    /// average over the whole window. Until the fix the chart read handed back only the newest cap points of all
    /// series, the series filter ran after that cut, found none of its points, and the deviation arm was skipped
    /// with no word. With no series named the average is over every stored point, not over the newest cap points.</summary>
    [Fact]
    public async Task MUT04_a_window_past_the_chart_cap_still_gives_the_average_of_the_whole_window()
    {
        using var store = Store();
        await SeedBaselineWindow(store, ("noise", ShippedPointCap, 1000d), ("disk", 100, 10d));

        var disk = await BaselineAverage(store, "disk");
        Assert.True(disk.HasValue,
            "MUT-04: the series' 100 points lie behind the newest chart-cap points of another series, and the baseline came back empty: it was computed from a cut read");
        Assert.Equal(10d, disk!.Value, 6);

        var all = await BaselineAverage(store, null);
        Assert.Equal((ShippedPointCap * 1000d + 100 * 10d) / (ShippedPointCap + 100), all!.Value, 6);
    }

    /// <summary>BEHAVIOUR, row "uncut read, under 10 points for the series" (unchanged): no baseline, so no verdict.</summary>
    [Fact]
    public async Task MUT04_under_ten_points_of_the_series_give_no_baseline()
    {
        using (var store = Store())
        {
            await SeedBaselineWindow(store, ("disk", 9, 20d), ("noise", 15, 40d));
            Assert.Null(await BaselineAverage(store, "disk"));
            Assert.NotNull(await BaselineAverage(store, "noise"));
        }

        using (var store = Store())
        {
            await SeedBaselineWindow(store, ("disk", 9, 20d));
            Assert.Null(await BaselineAverage(store, null));
        }
    }

    /// <summary>SITE fact (tripwire on text): the baseline read is the store aggregate with the series passed on, and
    /// the comment at the call names the census that holds the invariant. The census itself reads the syntax tree
    /// (CappedHistoryReadCensusTests.The_alert_engine_never_takes_a_verdict_from_the_capped_chart_read).</summary>
    [Fact]
    public void MUT04_the_baseline_read_is_the_store_aggregate_and_its_comment_names_the_census()
    {
        var read = Method("Data/Services/AlertEvaluationService.cs", "AlertEvaluationService", "GetBaselineAverageAsync");
        Assert.Contains("await _cache.GetTimeSeriesAverageAsync(queryId, serverName, from, to, seriesFilter);", read);
        Assert.Contains("CappedHistoryReadCensusTests", read);
        Assert.DoesNotContain("_cache.GetTimeSeriesAsync(", read);

        var aggregate = Flat(Method("Data/Caching/SqliteCacheStore.cs", "liveQueriesCacheStore", "GetTimeSeriesAverageAsync"));
        Assert.Contains("SELECT AVG(value), COUNT(*) FROM cache_timeseries", aggregate);
        Assert.Contains("AND (@series IS NULL OR series = @series COLLATE NOCASE)", aggregate);
        Assert.DoesNotContain("LIMIT", aggregate);
    }
}
